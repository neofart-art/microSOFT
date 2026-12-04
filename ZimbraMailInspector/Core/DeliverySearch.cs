using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Renci.SshNet.Common;

namespace ZimbraInspector;

public sealed record SearchProgress(string File, int Files, long Bytes, int Matches, int Candidates, bool Linking);
public sealed class DeliverySearch : IDisposable
{
    private const int EvidenceLimit = 30000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly RemoteLog[] files;
    private readonly HashSet<string> sources = new(StringComparer.Ordinal);
    private readonly HashSet<string> warnings;
    private readonly Dictionary<(DateTimeOffset Time, string Host, string Raw), LogEvent> events = [];
    private readonly HashSet<(string Host, string Id)> candidates = [];
    private readonly HashSet<(string Host, string Id)> queues = [];
    private readonly HashSet<(string Host, string Id)> mailIds = [];
    private int index, line, pass, completedFiles;
    private long offset, totalBytes, evidenceCharacters;
    private readonly HashSet<string> readErrors = new(StringComparer.Ordinal);
    private DateTimeOffset? previous;
    private bool grew;
    private Stream? input;
    private Stream? decoder;
    private readonly byte[] buffer = new byte[32768];
    private int bufferStart, bufferEnd;
    private bool disposed;
    public SearchOptions Query { get; }
    public bool CanContinue { get; private set; } = true;
    public bool Incomplete => CanContinue || warnings.Count > 0;
    public string PauseReason { get; private set; } = "";
    public string[] Warnings => warnings.Order().ToArray();
    public string SourceSummary => string.Join(", ", sources.Order());
    public int ReadErrorCount => readErrors.Count;
    public int EvidenceCount => events.Count;
    public int SeedCount { get; private set; }

    public DeliverySearch(IEnumerable<RemoteLog> logs, SearchOptions query, IEnumerable<string> warnings)
    {
        if (query.End < query.Start || query.End - query.Start > TimeSpan.FromDays(31))
            throw new ArgumentException("Недопустимый период.");
        if (query.Sender.Length == 0 && query.Recipient.Length == 0 && query.QueueId.Length == 0 && query.MessageId.Length == 0)
            throw new ArgumentException("Укажите хотя бы один адрес, Message-ID или Queue ID.");
        if (query.Sender.Length > 0) Transport.Address(query.Sender);
        if (query.Recipient.Length > 0) Transport.Address(query.Recipient);
        if (query.QueueId.Length > 0) Transport.QueueId(query.QueueId);
        if (query.MessageId.Length > 0) Transport.MessageId(query.MessageId);
        Query = query;
        this.warnings = warnings.ToHashSet();
        files = logs.OrderBy(file => Distance(file.ModifiedUtc, query))
            .ThenBy(file => file.Path, StringComparer.Ordinal).ToArray();
        if (files.Length == 0) this.warnings.Add("Почтовые журналы недоступны.");
    }

    private static double Distance(DateTime modified, SearchOptions query) =>
        modified >= query.Start.UtcDateTime && modified <= query.End.UtcDateTime.AddDays(1)
            ? 0 : Math.Min(Math.Abs((modified - query.Start.UtcDateTime).TotalSeconds),
                Math.Abs((modified - query.End.UtcDateTime).TotalSeconds));

    public async Task ReadAsync(Func<RemoteLog, CancellationToken, Task<Stream>> open, TimeZoneInfo zone,
        Action<SearchProgress> progress, CancellationToken token, long byteLimit = 96 * 1024 * 1024)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        if (!CanContinue) return;
        PauseReason = "";
        var work = 0L;
        var filesThisCall = 0;
        var clock = Stopwatch.StartNew();
        var reportClock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (CanContinue)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (index >= files.Length)
                {
                    if (pass == 0 ? queues.Count == 0 && mailIds.Count == 0 : !grew)
                    {
                        CanContinue = false;
                        break;
                    }
                    if (++pass > 6)
                    {
                        warnings.Add("Достигнут предел проходов по связям. Цепочки могут быть неполными.");
                        CanContinue = false;
                        break;
                    }
                    index = 0;
                    grew = false;
                }

                var file = files[index];
                if (work >= byteLimit || filesThisCall >= 40 || clock.Elapsed >= TimeSpan.FromSeconds(85))
                {
                    PauseReason = "Лимит объёма, времени или файлов текущей порции.";
                    return;
                }
                progress(new(file.Path, completedFiles, totalBytes, SeedCount, candidates.Count, pass > 0));
                try
                {
                    if (input is null)
                    {
                        input = await open(file, deadline.Token);
                        decoder = file.Path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                            ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true) : input;
                        if (offset > 0 && decoder.CanSeek) decoder.Seek(offset, SeekOrigin.Begin);
                        else if (offset > 0) await SkipAsync(decoder, offset, deadline.Token);
                    }
                    var record = new byte[16384];
                    var length = 0;
                    var recordBytes = 0L;
                    while (true)
                    {
                        if (bufferStart == bufferEnd)
                        {
                            bufferEnd = await decoder!.ReadAsync(buffer, deadline.Token);
                            bufferStart = 0;
                            totalBytes += bufferEnd;
                        }
                        if (bufferEnd == 0)
                        {
                            if (recordBytes > 0) AcceptLine();
                            if (decoder is GZipStream && input.CanSeek)
                            {
                                if (input.Length < 18) warnings.Add("Неполный gzip: " + file.Path);
                                else
                                {
                                    input.Seek(-4, SeekOrigin.End);
                                    var trailer = new byte[4];
                                    await input.ReadExactlyAsync(trailer, deadline.Token);
                                    if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer) != (uint)offset)
                                        warnings.Add("Размер в gzip не совпал: проверьте усечение или составной архив: " + file.Path);
                                }
                            }
                            sources.Add(file.Path);
                            completedFiles++;
                            break;
                        }
                        while (bufferStart < bufferEnd)
                        {
                            var current = buffer[bufferStart++];
                            recordBytes++;
                            if (current != (byte)'\n')
                            {
                                if (length < record.Length) record[length++] = current;
                                continue;
                            }
                            AcceptLine();
                            if (!CanContinue)
                            {
                                CloseFile();
                                return;
                            }
                            if (work >= byteLimit)
                            {
                                PauseReason = "Лимит объёма текущей порции. Продолжение с очередной строки.";
                                return;
                            }
                        }
                        deadline.Token.ThrowIfCancellationRequested();
                        if (reportClock.ElapsedMilliseconds >= 350)
                        {
                            progress(new(file.Path, completedFiles, totalBytes, SeedCount, candidates.Count, pass > 0));
                            reportClock.Restart();
                        }
                    }

                    void AcceptLine()
                    {
                        offset += recordBytes;
                        work += recordBytes;
                        line++;
                        if (recordBytes > record.Length + 1) warnings.Add("Усечена слишком длинная строка: " + file.Path);
                        string raw;
                        try { raw = Utf8.GetString(record, 0, length); }
                        catch (DecoderFallbackException)
                        {
                            warnings.Add("Журнал содержит байты вне UTF-8: " + file.Path);
                            raw = Encoding.UTF8.GetString(record, 0, length);
                        }
                        length = 0;
                        recordBytes = 0;
                        var entry = Logs.Parse(raw.TrimEnd('\r').Replace("\0", ""), file, zone,
                            ref previous, warning => warnings.Add(warning), line);
                        if (entry is null || entry.Time < Query.Start.AddDays(-2) || entry.Time > Query.End.AddDays(2)) return;
                        var seed = entry.Time >= Query.Start && entry.Time <= Query.End && Matches(entry);
                        if (pass == 0 ? !seed : !Related(entry)) return;
                        entry = entry with { Time = TimeZoneInfo.ConvertTime(entry.Time, zone) };
                        var key = (entry.Time, entry.Host, entry.Raw);
                        if (events.TryGetValue(key, out var existing))
                        {
                            if (!existing.Sources.Contains(entry.Sources[0]))
                                events[key] = existing with { Sources = [..existing.Sources, ..entry.Sources] };
                            return;
                        }
                        if (events.Count >= EvidenceLimit || evidenceCharacters + entry.Raw.Length > 8 * 1024 * 1024)
                        {
                            warnings.Add("Достигнут предел связанных доказательств. Сузьте период или уточните условия.");
                            CanContinue = false;
                            return;
                        }
                        events.Add(key, entry);
                        evidenceCharacters += entry.Raw.Length;
                        if (seed && pass == 0)
                        {
                            SeedCount++;
                            candidates.Add((entry.Host, entry.Queue.Length == 0 || entry.Queue == "NOQUEUE"
                                ? entry.Sources[0] : entry.Queue));
                        }
                        grew |= AddKeys(entry);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or SshException or TimeoutException ||
                    ex is OperationCanceledException && !deadline.IsCancellationRequested)
                {
                    readErrors.Add(file.Path);
                    warnings.Add("Ошибка чтения: " + file.Path);
                }
                CloseFile();
                index++;
                filesThisCall++;
                offset = 0;
                line = 0;
                previous = null;
            }
        }
        catch (OperationCanceledException)
        {
            CloseFile();
            token.ThrowIfCancellationRequested();
            PauseReason = "Лимит времени текущей порции.";
        }
        catch
        {
            CloseFile();
            throw;
        }
    }

    private void CloseFile()
    {
        if (decoder != input) decoder?.Dispose();
        input?.Dispose();
        input = decoder = null;
        bufferStart = bufferEnd = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseFile();
    }

    private async Task SkipAsync(Stream stream, long count, CancellationToken token)
    {
        var buffer = new byte[32768];
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, buffer.Length)), token);
            if (read == 0) throw new IOException("Журнал изменился между порциями.");
            totalBytes += read;
            count -= read;
        }
    }

    private static bool Equal(string needle, string value) =>
        needle.Length > 0 && needle.Equals(value, StringComparison.OrdinalIgnoreCase);

    private bool Matches(LogEvent entry) => Equal(Query.Sender, entry.Sender) ||
        Equal(Query.Recipient, entry.OriginalRecipient) ||
        entry.EnvelopeRecipients.Any(recipient => Equal(Query.Recipient, recipient)) ||
        Equal(Query.QueueId, entry.Queue) || Equal(Query.MessageId.Trim('<', '>'), entry.MessageId);

    private bool Related(LogEvent entry) => queues.Contains((entry.Host, entry.Queue)) ||
        Delivery.IsQueueTransition(entry) && queues.Contains((entry.Host, entry.NextQueue)) ||
        mailIds.Contains((entry.Host, entry.MailId));

    private bool AddKeys(LogEvent entry)
    {
        var added = entry.Queue.Length > 0 && entry.Queue != "NOQUEUE" && queues.Add((entry.Host, entry.Queue));
        if (Delivery.IsQueueTransition(entry)) added |= queues.Add((entry.Host, entry.NextQueue));
        if (entry.MailId.Length > 0) added |= mailIds.Add((entry.Host, entry.MailId));
        return added;
    }

    public IReadOnlyList<Timeline> Results(string queue = "") =>
        Delivery.Trace(new(events.Values.OrderBy(entry => entry.Time).ToArray(), Warnings,
            completedFiles, 0, null, null), Query, queue)
        .Select(trace => trace with { Incomplete = Incomplete }).ToArray();
}
