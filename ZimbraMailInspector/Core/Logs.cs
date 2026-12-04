using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ZimbraInspector;

public sealed record SearchOptions(DateTimeOffset Start, DateTimeOffset End, string Sender = "",
    string Recipient = "", string MessageId = "", string QueueId = "", bool Raw = false,
    string Filter = "", string Subject = "", int SkipFiles = 0);
public sealed record LogEvent(DateTimeOffset Time, string Host, string Component, string Queue,
    string MessageId, string Sender, string Recipient, string NextQueue, string Raw, string Context,
    IReadOnlyList<string> Sources)
{
    public string Source => string.Join(", ", Sources);
    public string MailId => Regex.Match(Raw, @"\bmail_id[=:]\s*(?<id>[A-Za-z0-9_-]+)",
        RegexOptions.IgnoreCase).Groups["id"].Value;
    public string OriginalRecipient => Regex.Match(Raw, @"\borig_to=<(?<id>[^<>]+)>",
        RegexOptions.IgnoreCase).Groups["id"].Value;
    public IEnumerable<string> EnvelopeRecipients
    {
        get
        {
            if (Recipient.Length == 0) yield break;
            yield return Recipient;
            if (!Component.Contains("amavis", StringComparison.OrdinalIgnoreCase)) yield break;
            var addresses = Regex.Match(Raw, @"->\s*(?<list><[^<>]+>(?:\s*,\s*<[^<>]+>)*)").Groups["list"].Value;
            foreach (Match match in Regex.Matches(addresses, @"<([^<>]+)>").Skip(1))
                yield return match.Groups[1].Value;
        }
    }
}
public sealed record ScanResult(IReadOnlyList<LogEvent> Events, IReadOnlyList<string> Warnings,
    int ReadFiles, int NextFile, DateTimeOffset? First, DateTimeOffset? Last);

public static partial class Logs
{
    private static readonly CultureInfo English = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex Postfix = new(@"^(?<date>[A-Z][a-z]{2}\s+\d{1,2} \d\d:\d\d:\d\d)\s+(?<host>\S+)\s+(?<component>[^\s:\[]+)(?:\[\d+\])?:\s+(?<text>.*)$");
    private static readonly Regex IsoSyslog = new(
        @"^(?<date>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2}))\s+(?<host>\S+)\s+(?<component>[^\s:\[]+)(?:\[\d+\])?:\s+(?<text>.*)$");
    private static readonly Regex Mailbox = new(@"^(?<date>\d{4}-\d\d-\d\d[ T]\d\d:\d\d:\d\d(?:[,.]\d+)?)\s+(?<text>.*)$");
    private static readonly Regex NginxError = new(@"^(?<date>\d{4}/\d\d/\d\d \d\d:\d\d:\d\d)\s+(?<text>.*)$");
    private static readonly Regex NginxAccess = new(@"\[(?<date>\d\d/[A-Za-z]{3}/\d{4}:\d\d:\d\d:\d\d [+-]\d{4})\]");
    private static readonly Regex Queue = new(@"^(?<id>[A-Za-z0-9]{3,32}):|\bQueue-ID:\s*(?<id>[A-Za-z0-9]{3,32})", RegexOptions.IgnoreCase);
    private static readonly Regex Next = new(@"\bqueued(?:\s+as|_as[:=]?)\s*(?<id>[A-Za-z0-9]{3,32})", RegexOptions.IgnoreCase);
    private static readonly Regex Id = new(@"\bmessage-id[=:]\s*<?(?<id>[^<>\s,;]+)", RegexOptions.IgnoreCase);
    private static readonly Regex From = new(@"(?:\bfrom=|\s)<(?<id>[^<>]*)>(?=\s*->)|\bfrom=<(?<id>[^<>]*)>", RegexOptions.IgnoreCase);
    private static readonly Regex To = new(@"(?:\bto=|->\s*)<(?<id>[^<>]+)>", RegexOptions.IgnoreCase);

    public static LogEvent? Parse(string line, RemoteLog file, TimeZoneInfo zone, ref DateTimeOffset? previous,
        Action<string> warning, int number = 1)
    {
        var match = Postfix.Match(line);
        DateTimeOffset time;
        var component = "";
        var host = "";
        var body = line;
        if (match.Success)
        {
            var date = Regex.Replace(match.Groups["date"].Value, @"\s+", " ");
            var anchor = TimeZoneInfo.ConvertTime(previous ?? new DateTimeOffset(file.ModifiedUtc, TimeSpan.Zero), zone);
            var candidates = Enumerable.Range(Math.Max(1, anchor.Year - 1), 3)
                .Select(year => DateTime.TryParseExact(year + " " + date, "yyyy MMM d HH:mm:ss", English,
                    DateTimeStyles.None, out var value) ? (DateTime?)value : null)
                .Where(value => value.HasValue).Select(value => value!.Value)
                .OrderBy(value => Math.Abs((value - anchor.DateTime).TotalDays)).ToArray();
            if (candidates.Length == 0) return null;
            if (Math.Abs((candidates[0] - anchor.DateTime).TotalDays) > 150)
                warning("Неоднозначный год syslog: " + file.Path);
            time = InZone(candidates[0]);
            component = match.Groups["component"].Value;
            host = match.Groups["host"].Value;
            body = match.Groups["text"].Value;
        }
        else if ((match = IsoSyslog.Match(line)).Success)
        {
            if (!DateTimeOffset.TryParse(match.Groups["date"].Value, English, DateTimeStyles.None, out time))
                return null;
            host = match.Groups["host"].Value;
            component = match.Groups["component"].Value;
            body = match.Groups["text"].Value;
        }
        else if ((match = Mailbox.Match(line)).Success || (match = NginxError.Match(line)).Success)
        {
            var date = match.Groups["date"].Value.Replace(',', '.').Replace('/', '-');
            if (!DateTime.TryParse(date, English, DateTimeStyles.None, out var value)) return null;
            time = InZone(value);
            component = Path.GetFileName(file.Path).StartsWith("nginx") ? "nginx" : "mailbox";
        }
        else if ((match = NginxAccess.Match(line)).Success)
        {
            var date = match.Groups["date"].Value.Insert(match.Groups["date"].Value.Length - 2, ":");
            if (!DateTimeOffset.TryParseExact(date, "dd/MMM/yyyy:HH:mm:ss zzz", English,
                DateTimeStyles.None, out time)) return null;
            component = "nginx";
        }
        else return null;

        previous = time;
        return new(time, host, component, Queue.Match(body).Groups["id"].Value,
            Id.Match(body).Groups["id"].Value, From.Match(body).Groups["id"].Value,
            To.Match(body).Groups["id"].Value, Next.Match(body).Groups["id"].Value,
            line, "", [file.Path + ":" + number]);

        DateTimeOffset InZone(DateTime local)
        {
            if (zone.IsAmbiguousTime(local) || zone.IsInvalidTime(local))
                warning("Неоднозначное местное время: " + file.Path);
            return new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(local));
        }
    }

    public static ScanResult Combine(ScanResult previous, ScanResult current)
    {
        const int maxRetained = 30000;
        var warnings = previous.Warnings.Concat(current.Warnings).ToHashSet();
        var events = previous.Events.Concat(current.Events)
            .GroupBy(e => (e.Time, e.Host, e.Raw))
            .OrderBy(group => group.Key.Time).Take(maxRetained + 1)
            .Select(group => group.First() with
            { Sources = group.SelectMany(e => e.Sources).Distinct().ToArray() }).ToArray();
        if (events.Length > maxRetained) warnings.Add("Цепочки ограничены 30 000 объединённых записей.");
        var first = new[] { previous.First, current.First }.Min();
        var last = new[] { previous.Last, current.Last }.Max();
        return new(events.Take(maxRetained).ToArray(), warnings.Order().ToArray(),
            previous.ReadFiles + current.ReadFiles, current.NextFile, first, last);
    }

    public static async Task<ScanResult> ScanAsync(IEnumerable<RemoteLog> logs,
        Func<RemoteLog, CancellationToken, Task<Stream>> open, SearchOptions query, TimeZoneInfo zone,
        IEnumerable<string> initialWarnings, Action<int> progress, CancellationToken token,
        long byteLimit = 96 * 1024 * 1024)
    {
        if (query.End < query.Start || query.End - query.Start > TimeSpan.FromDays(31))
            throw new ArgumentException("Укажите период до 31 дня.");
        if (query.Sender.Length > 0) Transport.Address(query.Sender);
        if (query.Recipient.Length > 0) Transport.Address(query.Recipient);
        if (query.MessageId.Length > 0) Transport.MessageId(query.MessageId);
        if (query.QueueId.Length > 0) Transport.QueueId(query.QueueId);
        if (query.Filter.Length > 512 || query.Subject.Length > 512) throw new ArgumentException("Слишком длинный фильтр.");
        if (byteLimit <= 0 || query.SkipFiles < 0) throw new ArgumentException("Недопустимый лимит.");
        var warnings = initialWarnings.ToHashSet();
        if (query.Subject.Length > 0 && !query.Raw)
            warnings.Add("Тема ищется во вкладке ящика. В журналах она может отсутствовать.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var events = new Dictionary<(DateTimeOffset, string, string), LogEvent>();
        var candidates = logs.OrderByDescending(log => log.ModifiedUtc).ThenBy(log => log.Path, StringComparer.Ordinal).ToArray();
        var read = 0;
        var next = 0;
        DateTimeOffset? first = null, last = null;
        var remaining = byteLimit;
        for (var index = query.SkipFiles; index < candidates.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var log = candidates[index];
            if (read >= 40 || deadline.IsCancellationRequested || remaining <= 0)
            {
                warnings.Add("Поиск усечён по времени, объёму или числу файлов.");
                next = index;
                break;
            }
            try
            {
                using var input = await open(log, deadline.Token);
                using var gzip = log.Path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true) : null;
                var stream = (Stream?)gzip ?? input;
                long expanded = 0;
                var buffer = new byte[32768];
                var line = new List<byte>();
                var number = 0;
                DateTimeOffset? previous = null;
                LogEvent? pending = null;
                var context = new StringBuilder();
                int count;
                var longLine = false;
                while ((count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), deadline.Token)) > 0)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    remaining -= count;
                    expanded += count;
                    for (var i = 0; i < count; i++)
                    {
                        var b = buffer[i];
                        if (b == (byte)'\n') FlushLine();
                        else if (line.Count < 16384) line.Add(b);
                        else longLine = true;
                    }
                    if (remaining == 0)
                    {
                        warnings.Add("Достигнут лимит распакованных байтов: " + log.Path);
                        break;
                    }
                }
                if (line.Count > 0 && remaining > 0) FlushLine();
                Commit();
                if (gzip is not null && remaining > 0 && input.CanSeek)
                {
                    if (input.Length < 18)
                        warnings.Add("Неполный gzip: " + log.Path);
                    else
                    {
                        input.Seek(-4, SeekOrigin.End);
                        var footerSize = new byte[4];
                        await input.ReadExactlyAsync(footerSize, deadline.Token);
                        if (BinaryPrimitives.ReadUInt32LittleEndian(footerSize) != (uint)expanded)
                            warnings.Add("Размер в gzip не совпал: проверьте усечение или составной архив: " + log.Path);
                    }
                }
                if (events.Count >= 30000)
                {
                    warnings.Add("Достигнут лимит событий (30 000).");
                    next = index + 1 < candidates.Length ? index + 1 : 0;
                    progress(++read);
                    break;
                }

                void FlushLine()
                {
                    number++;
                    if (longLine) warnings.Add("Слишком длинная строка усечена: " + log.Path);
                    string raw;
                    var bytes = line.ToArray();
                    try { raw = StrictUtf8.GetString(bytes); }
                    catch (DecoderFallbackException)
                    {
                        warnings.Add("Журнал содержит байты вне UTF-8: " + log.Path);
                        raw = Encoding.UTF8.GetString(bytes);
                    }
                    raw = raw.TrimEnd('\r').Replace("\0", "");
                    line.Clear();
                    longLine = false;
                    var entry = Parse(raw, log, zone, ref previous, warning => warnings.Add(warning), number);
                    if (entry is null)
                    {
                        if (context.Length + raw.Length < 4096) context.AppendLine(raw);
                        return;
                    }
                    Commit();
                    context.Clear();
                    pending = entry;
                    if (first is null || entry.Time < first) first = entry.Time;
                    if (last is null || entry.Time > last) last = entry.Time;
                }

                void Commit()
                {
                    var extension = query.Raw ? TimeSpan.Zero : TimeSpan.FromDays(2);
                    if (pending is null || pending.Time < query.Start - extension || pending.Time > query.End + extension)
                        return;
                    var entry = pending with { Context = context.ToString() };
                    var key = (entry.Time, entry.Host, entry.Raw);
                    if (events.TryGetValue(key, out var existing))
                    {
                        if (!existing.Sources.Any(source => source.StartsWith(log.Path + ":", StringComparison.Ordinal)))
                            events[key] = existing with { Sources = [..existing.Sources, ..entry.Sources] };
                    }
                    else if (events.Count < 30000) events.Add(key, entry);
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or Renci.SshNet.Common.SshException)
            { warnings.Add("Ошибка чтения или повреждённый архив: " + log.Path); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                warnings.Add("Достигнут лимит времени поиска: " + log.Path);
                next = index + 1 < candidates.Length ? index + 1 : 0;
                break;
            }
            progress(++read);
        }
        if (first is null || first > query.Start || last < query.End)
            warnings.Add("Прочитанные записи не покрывают весь запрошенный период.");
        var sorted = events.Values.OrderBy(e => e.Time).ToArray();
        if (query.Raw && query.Filter.Length > 0)
            sorted = sorted.Where(e => e.Raw.Contains(query.Filter, StringComparison.OrdinalIgnoreCase) ||
                e.Context.Contains(query.Filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        return new(sorted, warnings.Order().ToArray(), read, next, first, last);
    }
}
