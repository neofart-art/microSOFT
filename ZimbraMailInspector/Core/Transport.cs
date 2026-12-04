using System.Text.Json;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ZimbraInspector;

public sealed record Profile(string Name, string Host, int Port, string User, string KeyPath,
    string ExpectedHost, string Zone, string Fingerprint = "");
public sealed record RemoteLog(string Path, DateTime ModifiedUtc, long Size);
public sealed record Capabilities(string Host, string OS, bool Mailbox, bool Directory, bool Queue);
public sealed record MailItem(int Id, string Summary, string Folder = "", string From = "", string Subject = "", DateTimeOffset? Date = null)
{
    public string DateText => Date?.ToString("dd.MM.yyyy HH:mm:ss zzz") ?? "";
}

public sealed class Transport : IDisposable
{
    private readonly SshClient ssh;
    private readonly SftpClient sftp;
    private readonly PrivateKeyFile key;
    private readonly Profile profile;
    private bool hostRejected;
    private string? sudoPassword;
    private bool disposed;
    public string Fingerprint { get; private set; } = "";
    public string HostKeyAlgorithm { get; private set; } = "";
    public bool IsElevated { get; private set; }
    public bool IsConnected => !disposed && ssh.IsConnected;

    public Transport(Profile profile, string passphrase, Func<string, string, bool> trust, string? sudoPassword = null)
    {
        this.profile = profile;
        if (sudoPassword?.Any(char.IsControl) == true)
            throw new ArgumentException("Пароль sudo содержит недопустимый перевод строки или управляющий символ.");
        this.sudoPassword = sudoPassword;
        if (profile.Port is < 1 or > 65535 || Uri.CheckHostName(profile.Host) == UriHostNameType.Unknown ||
            !Regex.IsMatch(profile.User, @"^[A-Za-z_][A-Za-z0-9_.-]{0,63}$"))
            throw new ArgumentException("Проверьте адрес, порт и пользователя SSH.");
        if (Path.GetExtension(profile.KeyPath).Equals(".ppk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Экспортируйте PPK локально в PuTTYgen (Conversions → Export OpenSSH key).");
        try { key = new PrivateKeyFile(profile.KeyPath, passphrase); }
        catch (SshPassPhraseNullOrEmptyException) { throw new ArgumentException("Требуется пароль ключа."); }
        catch (SshException) { throw new ArgumentException("Неверный пароль ключа или неподдерживаемый формат."); }
        ConnectionInfo Info() => new(profile.Host, profile.Port, profile.User,
            new PrivateKeyAuthenticationMethod(profile.User, key)) { Timeout = TimeSpan.FromSeconds(15) };
        ssh = new SshClient(Info());
        sftp = new SftpClient(Info()) { OperationTimeout = TimeSpan.FromSeconds(12) };
        ssh.HostKeyReceived += (_, e) =>
        {
            HostKeyAlgorithm = e.HostKeyName;
            Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            e.CanTrust = string.IsNullOrEmpty(profile.Fingerprint)
                ? trust(HostKeyAlgorithm, Fingerprint)
                : profile.Fingerprint == Fingerprint;
            hostRejected = !e.CanTrust;
        };
        sftp.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = Fingerprint == "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            hostRejected = !e.CanTrust;
        };
    }

    public async Task<Capabilities> ConnectAsync(Action<string> progress, CancellationToken token)
    {
        progress("SSH, ключ сервера и аутентификация");
        try { await ssh.ConnectAsync(token); }
        catch (SshAuthenticationException) { throw new IOException("Сервер отклонил SSH-аутентификацию."); }
        catch (Exception) when (hostRejected) { throw new IOException("Ключ SSH-сервера отклонён или изменился."); }

        progress("Проверка имени и ОС сервера");
        var host = (await RunAsync("hostname -f", token)).Trim();
        if (!string.IsNullOrWhiteSpace(profile.ExpectedHost) &&
            !host.Equals(profile.ExpectedHost.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Имя сервера отличается от ожидаемого.");
        var os = (await RunAsync("uname -sr", token)).Trim();
        progress("Проверка прав на журналы и команды Zimbra");
        try { await sftp.ConnectAsync(token); }
        catch (Exception) when (hostRejected) { throw new IOException("Ключ SFTP-сервера изменился."); }
        catch (SshException) when (!token.IsCancellationRequested) { progress("SFTP недоступен."); }
        var mailbox = await ProbeAsync(Zimbra("/opt/zimbra/bin/zmmailbox") + " help", token);
        var directory = await ProbeAsync(Zimbra("/opt/zimbra/bin/zmprov") + " -l gad", token);
        var queue = await ProbeAsync(QueueCommand, token);
        return new(host, os, mailbox, directory, queue);
    }

    public async Task<Capabilities> ElevateAsync(string password, CancellationToken token)
    {
        if (!IsConnected) throw new InvalidOperationException("Сначала подключитесь по SSH.");
        if (password.Any(char.IsControl)) throw new ArgumentException("Недопустимый символ в пароле sudo.");
        var previous = sudoPassword;
        sudoPassword = password.Length == 0 ? null : password;
        try
        {
            // -k prevents a cached sudo timestamp from accepting an incorrect password.
            var uid = await RunAsync(Sudo("root", "/usr/bin/id -u", fresh: true), token);
            if (uid.Trim() != "0") throw new IOException("Sudo не подтвердил права root.");
            IsElevated = true;
        }
        catch { sudoPassword = previous; throw; }
        return await CheckCapabilitiesAsync(token);
    }

    public async Task<Capabilities> CheckCapabilitiesAsync(CancellationToken token)
    {
        var host = (await RunAsync("hostname -f", token)).Trim();
        var os = (await RunAsync("uname -sr", token)).Trim();
        return new(host, os,
            await ProbeAsync(Zimbra("/opt/zimbra/bin/zmmailbox") + " help", token),
            await ProbeAsync(Zimbra("/opt/zimbra/bin/zmprov") + " -l gad", token),
            await ProbeAsync(QueueCommand, token));
    }

    private string Sudo(string user, string command, bool fresh = false) =>
        (sudoPassword is null ? "/usr/bin/sudo -n " : "/usr/bin/sudo -S -p '' ") +
        (fresh ? "-k " : "") + "-u " + user + " -- " + command;

    private async Task<bool> ProbeAsync(string command, CancellationToken token, string? expectedError = null)
    {
        try { await RunAsync(command, token, acceptedError: expectedError); return true; }
        catch (Exception e) when (e is IOException or TimeoutException) { return false; }
    }

    private string Zimbra(string executable) => profile.User == "zimbra"
        ? executable : Sudo("zimbra", executable);

    private string QueueCommand => Zimbra("/opt/zimbra/common/sbin/postqueue") + " -p";
    public Task<string> QueueAsync(CancellationToken token) => RunAsync(QueueCommand, token);

    public Task<string> QueueMessageAsync(string id, CancellationToken token) =>
        RunAsync(Zimbra("/opt/zimbra/common/sbin/postcat") + " -q -h -b " + Quote(QueueId(id)), token);

    public static string Address(string value)
    {
        if (value.Length > 254 || !Regex.IsMatch(value, @"^[A-Za-z0-9._+%-]+@[A-Za-z0-9.-]+$") ||
            !MailAddress.TryCreate(value, out var address) || address.Address != value)
            throw new ArgumentException("Недопустимый email.");
        return value;
    }

    public static string MessageId(string value)
    {
        if (!Regex.IsMatch(value, @"^<?[A-Za-z0-9._+%@=:/-]{1,250}>?$") ||
            value.StartsWith('<') != value.EndsWith('>'))
            throw new ArgumentException("Недопустимый Message-ID.");
        return value.Trim('<', '>');
    }

    public static string QueueId(string value)
    {
        if (!Regex.IsMatch(value, @"^[A-Za-z0-9]{3,32}$"))
            throw new ArgumentException("Недопустимый queue ID.");
        return value;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    public Task<string> AccountAsync(string address, CancellationToken token) =>
        RunAsync(Zimbra("/opt/zimbra/bin/zmprov") + " -l ga " + Quote(Address(address)) +
            " mail zimbraMailDeliveryAddress zimbraMailAlias zimbraId", token);

    public Task<string> GroupAsync(string address, CancellationToken token) =>
        RunAsync(Zimbra("/opt/zimbra/bin/zmprov") + " -l gdl " + Quote(Address(address)) +
            " mail zimbraMailForwardingAddress", token);

    public async Task<IReadOnlyList<MailItem>> SearchMailboxAsync(string mailbox, string query, int offset,
        CancellationToken token, bool dumpster = false, bool structured = false)
    {
        if (offset is < 0 or > 75 || query.Length is < 1 or > 512 || query.Any(char.IsControl))
            throw new ArgumentException("Достигнут лимит страниц или параметры поиска недопустимы.");
        var response = await RunAsync(Zimbra("/opt/zimbra/bin/zmmailbox") +
            " -z -m " + Quote(Address(mailbox)) + " search " + (dumpster ? "--dumpster " : "") +
            "-t message -l " + (offset + 25) + (structured ? " -v " : " ") + Quote(query), token);
        if (structured) return ReadMailboxRows(response, offset);
        var items = new List<MailItem>();
        foreach (var line in response.Split('\n'))
        {
            var match = Regex.Match(line, @"^\s*\d+\.\s+(\d+)\s+(?:mess|message)\s+(.*)$", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var id))
                items.Add(new(id, match.Groups[2].Value.Trim()));
        }
        if (items.Count == 0 && !Regex.IsMatch(response, @"num:\s*0\b", RegexOptions.IgnoreCase))
            throw new IOException("Формат результатов zmmailbox не распознан.");
        return items.Skip(offset).Take(25).ToArray();
    }

    private static IReadOnlyList<MailItem> ReadMailboxRows(string response, int offset)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var rows = new List<MailItem>();
            foreach (var hit in document.RootElement.GetProperty("hits").EnumerateArray().Skip(offset).Take(25))
            {
                if (!int.TryParse(hit.GetProperty("id").ToString(), out var id)) continue;
                var subject = hit.TryGetProperty("subject", out var value) ? value.ToString() : "";
                var from = "";
                if (hit.TryGetProperty("sender", out var sender) && sender.ValueKind == JsonValueKind.Object)
                {
                    if (sender.TryGetProperty("address", out var address)) from = address.ToString();
                    else if (sender.TryGetProperty("email", out var email)) from = email.ToString();
                    else if (sender.TryGetProperty("display", out var display)) from = display.ToString();
                }
                DateTimeOffset? when = hit.TryGetProperty("date", out var date) && long.TryParse(date.ToString(), out var millis)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(millis) : null;
                rows.Add(new(id, subject, From: from, Subject: subject, Date: when));
            }
            return rows;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            throw new IOException("Структурированные результаты zmmailbox не распознаны.");
        }
    }

    public async Task<string> MessageFolderAsync(string mailbox, int id, CancellationToken token)
    {
        if (id <= 0) throw new ArgumentException("Недопустимый ID письма.");
        var metadata = await RunAsync(Zimbra("/opt/zimbra/bin/zmsoap") +
            " -z -m " + Quote(Address(mailbox)) + " GetMsgRequest/m @id=" + id +
            " @read=0 @max=1", token);
        var match = Regex.Match(metadata, @"<m\b[^>]*\bl=""(?<id>\d+)""");
        if (!match.Success) return "";
        var folderId = match.Groups["id"].Value;
        var folders = await RunAsync(Zimbra("/opt/zimbra/bin/zmmailbox") +
            " -z -m " + Quote(Address(mailbox)) + " getAllFolders", token);
        return Regex.Match(folders, @"(?m)^\s*" + folderId + @"[ \t]+\S+[ \t]+\d+[ \t]+\d+[ \t]+(?<path>[^\r\n]+)")
            .Groups["path"].Value.Trim();
    }

    public async Task<byte[]> MessageAsync(string mailbox, int id, CancellationToken token)
    {
        if (id <= 0) throw new ArgumentException("Недопустимый ID письма.");
        return await ReadCommandAsync(Zimbra("/opt/zimbra/bin/zmmailbox") +
            " -z -m " + Quote(Address(mailbox)) + " getRestURL " + Quote("/?id=" + id + "&fmt=eml"),
            16 * 1024 * 1024, token);
    }

    private async Task<string> RunAsync(string command, CancellationToken token, string? acceptedError = null) =>
        Encoding.UTF8.GetString(await ReadCommandAsync(command, 1024 * 1024, token, acceptedError));

    private async Task<byte[]> ReadCommandAsync(string command, int limit, CancellationToken token, string? acceptedError = null)
    {
        using var remote = ssh.CreateCommand("/usr/bin/timeout -k 2s 25s " + command);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(29));
        var execution = remote.ExecuteAsync(deadline.Token);
        using var output = new MemoryStream();
        try
        {
            if (sudoPassword is { } password && command.StartsWith("/usr/bin/sudo -S ", StringComparison.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(password + "\n");
                try
                {
                    using var input = remote.CreateInputStream();
                    await input.WriteAsync(bytes, deadline.Token);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            var buffer = new byte[16384];
            int count;
            while ((count = await remote.OutputStream.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (output.Length + count > limit) throw new IOException("Превышен лимит ответа сервера.");
                output.Write(buffer, 0, count);
            }
            await execution;
            if (remote.ExitStatus != 0 && (acceptedError is null || !remote.Error.Contains(acceptedError, StringComparison.Ordinal)))
            {
                if (remote.ExitStatus is 124 or 137)
                    throw new TimeoutException("Превышено время выполнения команды.");
                if (remote.ExitStatus == 127 || remote.Error.Contains("command not found", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Команда отсутствует на сервере.");
                if (remote.Error.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) ||
                    remote.Error.Contains("Sorry, try again", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Неверный пароль sudo.");
                if (remote.Error.Contains("password is required", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Sudo требует пароль.");
                if (remote.Error.Contains("sudo", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Sudo отказал в доступе.");
                if (remote.ExitStatus is null) throw new SshConnectionException("Сервер завершил канал без кода выхода.");
                throw new IOException($"Команда завершилась с кодом {remote.ExitStatus}.");
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Превышено время выполнения команды.");
        }
        finally
        {
            if (!execution.IsCompleted) deadline.Cancel();
            try { await execution; } catch (Exception) { /* Initial failure takes precedence. */ }
        }
    }

    public static readonly string[] DefaultPatterns =
        ["/var/log/zimbra.log*", "/var/log/maillog*", "/opt/zimbra/log/mailbox.log*", "/opt/zimbra/log/nginx.log*"];

    public async Task<(List<RemoteLog> Files, List<string> Warnings)> LogsAsync(IEnumerable<string> patterns, CancellationToken token)
    {
        var selected = patterns.ToHashSet(StringComparer.Ordinal);
        if (!selected.IsSubsetOf(DefaultPatterns)) throw new ArgumentException("Недопустимый источник журналов.");
        if (IsElevated) return await PrivilegedLogsAsync(selected, token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var entries = 0;
        var files = new List<RemoteLog>();
        var warnings = new List<string>();
        foreach (var group in selected.GroupBy(p => p[..p.LastIndexOf('/')]))
        {
            try
            {
                await foreach (var file in sftp.ListDirectoryAsync(group.Key, deadline.Token))
                {
                    if (++entries > 4000)
                    {
                        warnings.Add("Достигнут лимит просмотра каталогов.");
                        return (files, warnings);
                    }
                    if (!file.IsRegularFile || file.IsSymbolicLink || !group.Any(p => IsLogName(p, file.Name))) continue;
                    try
                    {
                        using var stream = await sftp.OpenAsync(file.FullName, FileMode.Open, FileAccess.Read, deadline.Token);
                        files.Add(new(file.FullName, file.LastWriteTimeUtc, file.Length));
                    }
                    catch (SshException) { warnings.Add("Нет доступа к " + file.FullName); }
                    if (files.Count >= 250)
                    {
                        warnings.Add("Достигнут лимит списка журналов (250 файлов).");
                        return (files, warnings);
                    }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                warnings.Add("Истекло время проверки каталогов.");
                return (files, warnings);
            }
            catch (Exception e) when (e is SshException or InvalidOperationException)
            { warnings.Add("Каталог недоступен: " + group.Key); }
        }
        foreach (var pattern in selected)
            if (!files.Any(file => file.Path.StartsWith(pattern[..^1], StringComparison.Ordinal)))
                warnings.Add("Нет доступных файлов: " + pattern);
        return (files, warnings);
    }

    private async Task<(List<RemoteLog> Files, List<string> Warnings)> PrivilegedLogsAsync(
        HashSet<string> selected, CancellationToken token)
    {
        var files = new List<RemoteLog>();
        var warnings = new List<string>();
        foreach (var directory in selected.Select(p => p[..p.LastIndexOf('/')]).Distinct())
        {
            // Fixed directories; find does not follow symlinks. Only approved names are exposed.
            var listing = await RunAsync(Sudo("root", "/usr/bin/find " + Quote(directory) +
                " -maxdepth 1 -type f -printf '%f\\t%T@\\t%s\\n'"), token);
            foreach (var line in listing.Split('\n'))
            {
                var fields = line.Split('\t');
                if (fields.Length != 3 || !selected.Any(p => p.StartsWith(directory + "/", StringComparison.Ordinal) && IsLogName(p, fields[0]))) continue;
                if (!double.TryParse(fields[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ||
                    !long.TryParse(fields[2], out var size)) continue;
                files.Add(new(directory + "/" + fields[0], DateTime.UnixEpoch.AddSeconds(seconds), size));
                if (files.Count >= 250) { warnings.Add("Достигнут лимит списка журналов (250 файлов)."); return (files, warnings); }
            }
        }
        foreach (var pattern in selected)
            if (!files.Any(f => f.Path.StartsWith(pattern[..^1], StringComparison.Ordinal)))
                warnings.Add("Нет доступных файлов: " + pattern);
        return (files, warnings);
    }

    private static bool IsLogName(string pattern, string name)
    {
        var stem = pattern[(pattern.LastIndexOf('/') + 1)..^1];
        return Regex.IsMatch(name, "^" + Regex.Escape(stem) +
            @"(?:[.-][0-9][0-9.-]{0,31})?(?:\.gz)?$");
    }

    public async Task<Stream> OpenLogAsync(RemoteLog log, CancellationToken token)
    {
        if (!DefaultPatterns.Any(pattern =>
            Path.GetDirectoryName(log.Path)?.Replace('\\', '/') == pattern[..pattern.LastIndexOf('/')] &&
            IsLogName(pattern, Path.GetFileName(log.Path))))
            throw new ArgumentException("Недопустимый путь к журналу.");
        if (IsElevated) return new PrivilegedLogStream(this, log);
        return await sftp.OpenAsync(log.Path, FileMode.Open, FileAccess.Read, token);
    }

    private sealed class PrivilegedLogStream(Transport owner, RemoteLog log) : Stream
    {
        private const int BlockLimit = 4 * 1024 * 1024;
        private byte[] block = [];
        private long blockStart;
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => log.Size;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0 || position >= Length) return 0;
            if (position < blockStart || position >= blockStart + block.Length)
            {
                var count = (int)Math.Min(BlockLimit, Length - position);
                var command = owner.Sudo("root", "/usr/bin/dd " + Quote("if=" + log.Path) +
                    FormattableString.Invariant($" iflag=nofollow,skip_bytes,count_bytes bs=65536 skip={position} count={count} status=none"));
                block = await owner.ReadCommandAsync(command, count, cancellationToken);
                if (block.Length != count) throw new IOException("Журнал изменился после получения списка файлов.");
                blockStart = position;
            }
            var begin = (int)(position - blockStart);
            var take = Math.Min(buffer.Length, block.Length - begin);
            block.AsMemory(begin, take).CopyTo(buffer);
            position += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0) throw new IOException("Недопустимая позиция журнала.");
            position = next;
            return position;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sftp.Dispose();
        ssh.Dispose();
        sudoPassword = null;
        key.Dispose();
    }
}
