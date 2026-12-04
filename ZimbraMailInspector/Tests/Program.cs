using System.IO.Compression;
using System.Text;
using ZimbraInspector;

static void Check(bool success, string label)
{
    if (!success) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}
static async Task Reject<T>(Func<Task> run, string label, string? message = null) where T : Exception
{
    try { await run(); }
    catch (T e) when (message is null || e.Message.Contains(message, StringComparison.Ordinal))
    { Check(true, label); return; }
    throw new Exception(label);
}

const string postfix = """
Dec 31 23:59:58 host postfix/qmgr[1]: AAA1: from=<source@example.invalid>
Dec 31 23:59:59 host postfix/cleanup[1]: AAA1: message-id=<duplicate@example.invalid>
Jan  1 00:00:01 host postfix/cleanup[1]: BBB1: message-id=<duplicate@example.invalid>
Jan  1 00:00:02 host postfix/smtp[1]: AAA1: to=<local@example.invalid>, relay=localhost[127.0.0.1]:10024, status=sent (250 queued as BBB1)
Jan  1 00:00:03 host postfix/qmgr[1]: AAA1: removed
Jan  1 00:00:04 host postfix/lmtp[1]: BBB1: to=<local@example.invalid>, relay=host[192.0.2.1], status=deferred (451 timeout)
Jan  1 00:00:05 host postfix/lmtp[1]: BBB1: to=<local@example.invalid>, relay=host[192.0.2.1], status=sent (250 ok)
Jan  1 00:00:05 host postfix/smtp[1]: BBB1: to=<remote@example.invalid>, relay=mx[192.0.2.2]:25, status=sent (250 queued as REMOTE1)
Jan  1 00:00:06 host postfix/smtp[1]: BBB1: to=<bad@example.invalid>, relay=mx[192.0.2.2]:25, status=deferred (451 timeout)
Jan  1 00:00:07 host postfix/smtp[1]: BBB1: to=<bad@example.invalid>, relay=mx[192.0.2.2]:25, status=bounced (550 unknown recipient)
Jan  1 00:00:08 host postfix/qmgr[1]: BBB1: removed
Jan  1 00:00:09 host postfix/cleanup[1]: AAA1: message-id=<duplicate@example.invalid>
Jan  1 00:00:10 host postfix/smtp[1]: AAA1: to=<discard@example.invalid>, relay=localhost[127.0.0.1], status=sent (250 2.7.0 Ok, discarded)
Jan  1 00:00:11 host amavis[1]: (001-1) Blocked BANNED (archive.zip, file.exe), <source@example.invalid> -> <quarantine@example.invalid>, Queue-ID: CCC1, quarantine: q1
Jan  1 00:00:12 host amavis[1]: (001-2) Blocked SPAM, <source@example.invalid> -> <cutoff@example.invalid>, Queue-ID: DDD1, Hits: 50
Jan  1 00:00:13 host amavis[1]: (001-3) Passed SPAMMY, <source@example.invalid> -> <pass@example.invalid>, Queue-ID: EEE1, Hits: 7
Jan  1 00:00:14 host postfix/smtp[1]: FFF1: to=<wait@example.invalid>, relay=none, status=deferred (connection refused)
Jan  1 00:00:15 host postfix/smtp[1]: GGG1: to=<pending@example.invalid>, relay=localhost[127.0.0.1], status=sent (250 accepted)
""";
var start = new DateTimeOffset(2025, 12, 31, 23, 59, 58, TimeSpan.FromHours(3));
var end = start.AddSeconds(5);
var modified = new DateTime(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc);
var zone = TimeZoneInfo.CreateCustomTimeZone("Fixture", TimeSpan.FromHours(3), "Fixture", "Fixture");
var query = new SearchOptions(start, end);
var current = new RemoteLog("/var/log/zimbra.log", modified, 42);
var rotated = new RemoteLog("/var/log/maillog.1.gz", modified, 42);
var mailbox = new RemoteLog("/opt/zimbra/log/mailbox.log.1", modified, 42);
var bad = new RemoteLog("/var/log/zimbra.log.2.gz", modified, 42);
static byte[] Compress(byte[] data)
{
    using var output = new MemoryStream();
    using (var zip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true)) zip.Write(data);
    return output.ToArray();
}
var data = Encoding.UTF8.GetBytes(postfix + "\n");
var withNul = Encoding.UTF8.GetBytes(postfix.Replace("queue", "que\0ue") + "\n");
var truncated = bad with { Path = "/var/log/zimbra.log.3.gz" };
var byPath = new Dictionary<string, byte[]>
{
    [current.Path] = data,
    [rotated.Path] = Compress(withNul),
    [mailbox.Path] = [..Encoding.UTF8.GetBytes("2026-01-01 00:00:08,001 WARN imap FETCH cid=1 invalid message sequence number\n  at synthetic\n"), 255, 10],
    [bad.Path] = [1, 2, 3, 4],
    [truncated.Path] = Compress(data)[..^5]
};
Task<Stream> Open(RemoteLog f, CancellationToken _) => Task.FromResult<Stream>(new MemoryStream(byPath[f.Path]));
var scan = await Logs.ScanAsync([current, rotated, mailbox, bad, truncated], Open, query, zone, [], _ => { }, default);
Check(scan.Events[0].Time == start && scan.Events[2].Time.Year == 2026, "syslog year and zone across midnight");
Check(scan.Events[0].Sources.Any(s => s.StartsWith(rotated.Path)) && scan.Events[0].Sources.Any(s => s.StartsWith(current.Path)), "gzip, NUL and duplicate evidence");
Check(scan.Warnings.Any(w => w.Contains("UTF-8")) && scan.Warnings.Any(w => w.Contains("повреждённый")), "corruption and encoding reported");
Check(scan.Warnings.Any(w => w.Contains("Размер в gzip")), "truncated gzip trailer reported");
var imap = scan.Events.Single(e => e.Component == "mailbox");
Check(imap.Context.Contains("at synthetic") && Delivery.DescribeLog(imap).Contains("порядковый"), "IMAP neighbour and interpretation");
DateTimeOffset? previous = null;
var nginx = Logs.Parse("192.0.2.1 - - [01/Jan/2026:00:00:01 +0300] GET /", mailbox, zone, ref previous, _ => { });
Check(nginx?.Time == start.AddSeconds(3), "nginx explicit offset");

var earlier = scan with { Events = scan.Events.Take(3).ToArray(), ReadFiles = 1 };
var later = scan with { Events = scan.Events.Skip(2).ToArray(), ReadFiles = 1 };
var continued = Logs.Combine(earlier, later);
Check(continued.Events.Count == scan.Events.Count && continued.ReadFiles == 2 &&
    Delivery.Trace(continued, query).Single().Events.Any(e => e.Queue == "BBB1"), "continuation retains cross-file chain");
var trace = Delivery.Trace(scan, query).Single();
Check(trace.Events.Any(e => e.Queue == "BBB1"), "queue ID transition and extended search");
Check(trace.Outcomes.Any(o => o.Status == "Доставлено локально"), "final LMTP");
Check(trace.Outcomes.Any(o => o.Status == "Передано следующему серверу"), "external SMTP acceptance");
Check(trace.Outcomes.Any(o => o.Status == "Отклонено" && o.Evidence!.Raw.Contains("unknown recipient")), "deferred then bounce");
var all = query with { End = end.AddMinutes(1) };
var queued = "FFF1* 42 Thu Jan 1 00:00:14 envelope@example.invalid\n(connection refused)\n wait@example.invalid\n\n";
var timelines = Delivery.Trace(scan, all, queued);
Check(Delivery.Trace(scan, all with { MessageId = "duplicate@example.invalid" }).Count == 2, "repeat queue ID and Message-ID");
Check(timelines.SelectMany(e => e.Outcomes).Any(o => o.Recipient.StartsWith("discard") && o.Status == "Отброшено фильтром"), "250 discarded");
Check(timelines.SelectMany(e => e.Outcomes).Any(o => o.Status == "В карантине" && o.Explanation.Contains("запрещённое")), "BANNED zip and quarantine");
Check(timelines.SelectMany(e => e.Outcomes).Any(o => o.Recipient.StartsWith("cutoff") && o.Status == "Отброшено фильтром"), "spam cutoff");
Check(timelines.SelectMany(e => e.Outcomes).Where(o => o.Recipient.StartsWith("pass") || o.Recipient.StartsWith("pending"))
    .All(o => o.Status == "Дальнейший результат неизвестен"), "spam pass and local filter SMTP are not terminal");
Check(timelines.SelectMany(e => e.Outcomes).Any(o => o.Status == "В очереди"), "current queue and recipient evidence");
Check(Delivery.Trace(scan, all).SelectMany(e => e.Outcomes).Any(o => o.Status == "Доставка отложена"), "historical deferred without current queue");
var limited = await Logs.ScanAsync([current, rotated], Open, query, zone, ["Недоступный архив"], _ => { }, default, 550);
Check(limited.NextFile > 0 && limited.Warnings.Count >= 2, "partial coverage and continuation");
using var canceled = new CancellationTokenSource();
canceled.Cancel();
await Reject<OperationCanceledException>(() => Logs.ScanAsync([current], Open, query, zone, [], _ => { }, canceled.Token), "cancel log scan");

await Reject<ArgumentException>(() => Task.FromResult(Transport.Address("bad;value@example.invalid")), "reject address metacharacters");
await Reject<ArgumentException>(() => Task.FromResult(Transport.MessageId("bad|value@example.invalid")), "reject Message-ID metacharacters");
await Reject<ArgumentException>(() => Task.FromResult(Transport.QueueId("../bad")), "reject queue path");
var quotedSubject = Mail.Query("", "тема ' \" ; |", "");
Check(quotedSubject.Contains("\\\"") && quotedSubject.StartsWith("in:anywhere subject:\""), "subject query escaping");
var mail = Mail.Parse(Encoding.ASCII.GetBytes("From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: =?windows-1251?B?z/Do4uXy?=\r\nContent-Type: text/html; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n<img src=3D\"https://example.invalid/a\"><script>alert(1)</script>"));
var rendered = Mail.Show(mail);
Check(rendered.Contains("Привет") && rendered.Contains("<script>") && rendered.Contains("исходный текст HTML"), "MIME charset and inert HTML presentation");
Check(Mail.Anonymize("a@example.invalid 192.0.2.1 a@example.invalid") == "email-1 ip-2 email-1", "consistent export redaction");

// A rotated file named for the next day and a current multi-day file both contain evidence.
var moscow = SearchPeriod.Zone("");
var day = new DateTime(2026, 12, 1);
var from = SearchPeriod.Read(day, "00:00", moscow, false);
var to = SearchPeriod.Read(day, "23:59", moscow, true);
Check(from.Offset == TimeSpan.FromHours(3) && to.TimeOfDay == TimeSpan.FromDays(1) - TimeSpan.FromTicks(1),
    "Moscow default and inclusive calendar day");
Check(Mail.PeriodFilter(from, to) ==
    $" after:{from.ToUnixTimeMilliseconds() - 1000} before:{to.ToUnixTimeMilliseconds() + 1}",
    "mailbox filter uses interval boundaries in UTC milliseconds");
await Reject<ArgumentException>(() => Task.FromResult(SearchPeriod.Read(day, "25:01", moscow, false)),
    "invalid time", "Введите корректную дату и время");
await Reject<ArgumentException>(() => Task.Run(() => SearchPeriod.Validate(to, from)),
    "reversed period", "Конец периода раньше начала");
await Reject<ArgumentException>(() => Task.Run(() => SearchPeriod.Validate(from, to.AddDays(31))),
    "period limit", "Период поиска не должен превышать 31 день");
var deliveryFixture = """
Dec  1 13:45:17 mail postfix/qmgr[1]: ROOT123: from=<source@example.invalid>
Dec  1 13:45:17 mail postfix/cleanup[1]: ROOT123: message-id=<unique@example.invalid>
Dec  1 13:45:22 mail amavis[1]: (001-1) Passed SPAMMY, <source@example.invalid> -> <group@example.invalid>, Queue-ID: ROOT123, Hits: 7.707, queued_as: LOCAL123
Dec  1 13:45:23 mail postfix/smtp[1]: ROOT123: to=<group@example.invalid>, relay=localhost[127.0.0.1]:10024, status=sent (250 queued as REMOTE123)
Dec  1 13:45:24 mail postfix/qmgr[1]: ROOT123: removed
""";
var branchFixture = """
Nov 30 18:00:00 mail postfix/qmgr[1]: OLD123: from=<old@example.invalid>
Dec  1 13:45:21 mail postfix/cleanup[1]: LOCAL123: message-id=<unique@example.invalid>
Dec  1 13:45:24 mail postfix/cleanup[1]: REMOTE123: message-id=<unique@example.invalid>
Dec  1 13:45:31 mail postfix/lmtp[1]: LOCAL123: to=<local@example.invalid>, orig_to=<group@example.invalid>, relay=mail[192.0.2.1], status=sent (250 2.1.5 Delivery OK)
Dec  1 13:45:32 mail postfix/smtp[1]: REMOTE123: to=<external@example.invalid>, orig_to=<group@example.invalid>, relay=mx[192.0.2.2]:25, status=sent (250 accepted)
Dec  1 13:45:32 mail postfix/smtp[1]: REMOTE123: to=<unknown@example.invalid>, orig_to=<group@example.invalid>, relay=localhost[127.0.0.1]:10024, status=sent (250 accepted)
Dec  1 13:45:32 mail postfix/qmgr[1]: LOCAL123: removed
Dec  1 13:47:32 mail postfix/cleanup[1]: LOCAL123: message-id=<unrelated@example.invalid>
Dec  1 13:47:34 mail postfix/lmtp[1]: LOCAL123: to=<noise@example.invalid>, relay=mail[192.0.2.1], status=sent (250 ok)
Dec  2 00:00:00 mail postfix/qmgr[1]: NEXT123: from=<next@example.invalid>
""";
var noise = string.Concat(Enumerable.Range(0, 31001).Select(index =>
    $"Dec  1 08:00:00 mail postfix/qmgr[1]: NOISE{index:D5}: from=<other@example.invalid>\n"));
var nextDay = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
var archive = new RemoteLog("/var/log/zimbra.log-20261202.gz", nextDay, 0);
var plain = new RemoteLog("/var/log/maillog", nextDay.AddDays(-4), 0);
var archiveOpens = 0;
var archiveBytes = Compress(Encoding.UTF8.GetBytes(noise + deliveryFixture + "\n"));
var plainBytes = Encoding.UTF8.GetBytes(branchFixture + "\n" + deliveryFixture + "\n");
Task<Stream> OpenDelivery(RemoteLog f, CancellationToken _)
{
    if (f == archive) archiveOpens++;
    return Task.FromResult<Stream>(new MemoryStream(f == archive ? archiveBytes : plainBytes));
}
var deliveryOptions = new SearchOptions(from, to, Sender: "source@example.invalid");
var isoSource = new RemoteLog("/var/log/zimbra.log", nextDay, 0);
using var explicitOffset = new DeliverySearch([isoSource], deliveryOptions, []);
await explicitOffset.ReadAsync((_, _) => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(
    "2026-12-01T10:45:17+00:00 mail postfix/qmgr[1]: EXPLICIT1: from=<source@example.invalid>\n"))),
    moscow, _ => { }, default);
Check(explicitOffset.Results().Single().Start is { Hour: 13, Minute: 45, Offset: var isoOffset } &&
    isoOffset == TimeSpan.FromHours(3), "explicit UTC syslog displayed in Moscow time");
foreach (var criterion in new[]
{
    deliveryOptions, deliveryOptions with { Sender = "", Recipient = "group@example.invalid" },
    deliveryOptions with { Sender = "", QueueId = "ROOT123" },
    deliveryOptions with { Sender = "", MessageId = "unique@example.invalid" }
})
{
    using var search = new DeliverySearch([archive, plain], criterion, []);
    if (criterion == deliveryOptions)
    {
        await search.ReadAsync(OpenDelivery, moscow, _ => { }, default, byteLimit: 700000);
        Check(search.CanContinue && search.Incomplete && search.Results().Count == 0,
            "paused inside gzip before late match stays incomplete");
        var iterations = 0;
        while (search.CanContinue && ++iterations < 20)
            await search.ReadAsync(OpenDelivery, moscow, _ => { }, default, byteLimit: 700000);
        Check(archiveOpens <= 4 && iterations > archiveOpens, "gzip decoder survives clean continuation without replay");
    }
    else
        await search.ReadAsync(OpenDelivery, moscow, _ => { }, default);
    var found = search.Results().Single();
    Check(!search.Incomplete && found.Events.Count(e => e.Raw.Contains("ROOT123: from=")) == 1 &&
        found.Events.Single(e => e.Raw.Contains("ROOT123: from=")).Sources.Count == 2,
        "late match retained and deduplicated across ordinary and gzip sources");
    Check(found.Outcomes.Any(output => output.Recipient == "local@example.invalid" &&
        output.Status == "Доставлено локально" && output.SpamEvidence is not null) &&
        found.Outcomes.Any(output => output.Recipient == "external@example.invalid" &&
        output.Status == "Передано следующему серверу") &&
        found.Outcomes.Any(output => output.Recipient == "unknown@example.invalid" &&
        output.Status == "Дальнейший результат неизвестен") &&
        found.Outcomes.All(output => output.Recipient != "noise@example.invalid"),
        "branch, orig_to, LMTP plus spam and reused queue ID");
    Check(found.Start?.Offset == TimeSpan.FromHours(3), "delivery results in Moscow time");
}
var unavailable = new DeliverySearch([archive], deliveryOptions, ["Источник недоступен"]);
await unavailable.ReadAsync((_, _) => throw new IOException("fixture"), moscow, _ => { }, default);
Check(unavailable.Incomplete && unavailable.ReadErrorCount == 1 && unavailable.Results().Count == 0,
    "read error is not a completed negative");
var internallyCancelled = new DeliverySearch([archive], deliveryOptions, []);
await Reject<OperationCanceledException>(() => internallyCancelled.ReadAsync(OpenDelivery, moscow, _ => { }, canceled.Token),
    "canceled delivery scan retains continuation");

if (args is ["ssh", var keyPath, var portText])
{
    var profile = new Profile("fixture", "127.0.0.1", int.Parse(portText), "fixture", keyPath, "fixture", "UTC");
    await Reject<ArgumentException>(() => Task.FromResult(new Transport(profile, "incorrect", (_, _) => true)),
        "SSH encrypted key wrong password");
    var pin = "";
    using (var client = new Transport(profile, "fixture-passphrase",
        (algorithm, fingerprint) =>
        {
            Check(algorithm.Length > 0 && fingerprint.StartsWith("SHA256:"), "SSH first-use fingerprint");
            pin = fingerprint;
            return true;
        }))
    {
        var access = await client.ConnectAsync(_ => { }, default);
        Check(access.Host == "fixture" && access.Mailbox && access.Directory && access.Queue, "SSH capabilities");
        var (logs, _) = await client.LogsAsync(Transport.DefaultPatterns, default);
        Check(logs.Count == 1, "SFTP excludes unrelated files and symlinks");
        using var remote = await client.OpenLogAsync(logs[0], default);
        Check(new StreamReader(remote).ReadToEnd().Contains("postfix"), "SFTP read");
        var items = await client.SearchMailboxAsync("mail@example.invalid", quotedSubject, 0, default);
        Check(items is [{ Id: 41 }], "SSH quoted mailbox search arguments");
        var structured = await client.SearchMailboxAsync("mail@example.invalid", "in:anywhere", 0, default, structured: true);
        Check(structured is [{ Id: 41, From: "test@example.invalid", Subject: "Fixture", Date: not null }],
            "SSH structured mailbox columns");
        Check((await client.MessageFolderAsync("mail@example.invalid", 41, default)) == "/Inbox", "SOAP read=0 and current folder");
        Check(Mail.Parse(await client.MessageAsync("mail@example.invalid", 41, default)).Subject == "Fixture", "SSH EML");
        await Reject<IOException>(() => client.AccountAsync("denied@example.invalid", default), "SSH sudo denied", "Sudo");
        await Reject<IOException>(() => client.AccountAsync("missing@example.invalid", default), "SSH missing command", "отсутствует");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Reject<OperationCanceledException>(() => client.AccountAsync("slow@example.invalid", cancel.Token), "SSH command cancellation");
        await Reject<Renci.SshNet.Common.SshConnectionException>(() => client.AccountAsync("drop@example.invalid", default), "SSH transport drop");
    }
    using var verified = new Transport(profile with { Fingerprint = pin }, "fixture-passphrase",
        (_, _) => throw new Exception("Already pinned."), "fixture-sudo");
    Check((await verified.ConnectAsync(_ => { }, default)).Mailbox, "SSH reconnect with pin and sudo password on stdin");
    await Reject<IOException>(() => verified.ElevateAsync("wrong-password", default), "sudo wrong password", "Неверный пароль sudo");
    Check(!verified.IsElevated, "failed elevation does not enable privileged log access");
    var elevated = await verified.ElevateAsync("fixture-sudo", default);
    Check(verified.IsElevated && elevated.Mailbox && elevated.Directory && elevated.Queue, "sudo elevation refreshes capabilities");
    var (protectedLogs, _) = await verified.LogsAsync(Transport.DefaultPatterns, default);
    Check(protectedLogs.Any(log => log.Path == "/var/log/maillog") &&
        protectedLogs.Any(log => log.Path == "/opt/zimbra/log/mailbox.log"), "sudo lists protected logs");
    using (var stream = await verified.OpenLogAsync(protectedLogs[0], default))
        Check((await new StreamReader(stream).ReadToEndAsync()).Contains("postfix"), "sudo streams protected log");
    await Reject<ArgumentException>(() => verified.OpenLogAsync(new RemoteLog("/etc/shadow", DateTime.UtcNow, 1), default),
        "sudo rejects arbitrary paths");
    await Reject<IOException>(() => verified.ElevateAsync("wrong-password", default), "failed retry restores verified credentials", "Неверный пароль sudo");
    Check(verified.IsElevated && (await verified.QueueAsync(default)).Contains("empty"), "previous sudo session remains usable");
    using var mismatch = new Transport(profile with { Fingerprint = "SHA256:wrong" }, "fixture-passphrase", (_, _) => true);
    await Reject<IOException>(() => mismatch.ConnectAsync(_ => { }, default), "SSH host-key mismatch", "SSH-сервера");
}
