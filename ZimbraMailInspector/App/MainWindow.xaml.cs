using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MimeKit;

namespace ZimbraInspector;

public partial class MainWindow : Window
{
    private static readonly string ProfileFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZimbraMailInspector", "profile.json");

    private Transport? transport;
    private Capabilities? capabilities;
    private Profile? savedProfile;
    private TimeZoneInfo serverZone = TimeZoneInfo.Utc;
    private CancellationTokenSource? active;
    private bool closeRequested;
    private bool disconnectRequested;
    private SearchOptions? lastSearch, lastLogSearch;
    private string[]? lastPatterns, lastLogPatterns;
    private List<RemoteLog>? searchFiles, logFiles;
    private int searchNext, logNext;
    private ScanResult? accumulatedSearch;
    private byte[]? eml;
    private string? resolvedMailbox;
    private (string Query, string Id, string Sender, string Recipient, DateTimeOffset Start, DateTimeOffset End, bool Dumpster)? mailboxSearch;
    private int mailboxOffset;
    private Window? diagnosticsWindow;
    private TextBox? liveText;
    private CheckBox? autoScroll;
    private sealed record StoredProfile(Profile Profile, Dictionary<string, string> Pins);
    private readonly Dictionary<string, string> pins = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Attachment(string Name, MimeEntity Entity);

    public MainWindow()
    {
        InitializeComponent();
        End.Text = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        Start.Text = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        try
        {
            if (File.Exists(ProfileFile) && JsonSerializer.Deserialize<StoredProfile>(File.ReadAllText(ProfileFile)) is { Profile: not null, Pins: not null } stored)
            {
                var p = stored.Profile;
                foreach (var (endpoint, pin) in stored.Pins) pins[endpoint] = pin;
                savedProfile = p;
                ProfileName.Text = p.Name;
                Host.Text = p.Host;
                Port.Text = p.Port.ToString(CultureInfo.InvariantCulture);
                User.Text = p.User;
                ExpectedHost.Text = p.ExpectedHost;
                Zone.Text = p.Zone;
                KeyPath.Text = p.KeyPath;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { Status.Text = "Локальный профиль недоступен."; }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (active is not null)
        {
            e.Cancel = true;
            closeRequested = true;
            active.Cancel();
        }
        else ClearConnection();
        base.OnClosing(e);
    }

    private async Task Operate(string name, Func<CancellationToken, Task> work)
    {
        if (active is not null) { Status.Text = "Дождитесь завершения операции или отмените её."; return; }
        using var operation = new CancellationTokenSource();
        active = operation;
        var id = Guid.NewGuid().ToString("N")[..8];
        var timer = Stopwatch.StartNew();
        Log(id, name, "начало", timer);
        Status.Text = name + "…";
        try
        {
            await work(operation.Token);
            Log(id, name, "завершено", timer);
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Операция отменена.";
            Log(id, name, "CANCEL", timer);
        }
        catch (Exception e)
        {
            Status.Text = e switch
            {
                TimeoutException or Renci.SshNet.Common.SshOperationTimeoutException => "Сервер не ответил вовремя.",
                Renci.SshNet.Common.SshConnectionException => "Соединение с сервером недоступно или прервано.",
                System.Net.Sockets.SocketException => "Не удалось связаться с сервером.",
                ArgumentException or IOException or InvalidOperationException => e is ArgumentException or InvalidOperationException
                    ? e.Message : e.GetType() == typeof(IOException) ? e.Message : "Ошибка чтения или записи.",
                UnauthorizedAccessException => "Нет прав на чтение или запись локального файла.",
                _ => "Операция завершилась ошибкой."
            };
            Log(id, name, e.GetType().Name, timer);
            if (transport is { IsConnected: false })
                ConnectionState.Text = "Связь с SSH потеряна · подключитесь повторно";
        }
        finally
        {
            active = null;
            if (disconnectRequested) { disconnectRequested = false; ClearConnection(); }
            if (closeRequested) Close();
        }
    }

    private void Log(string id, string step, string result, Stopwatch? timer = null)
    {
        var line = $"{DateTimeOffset.Now:HH:mm:ss.fff}   {id}   {step}   {result}   {timer?.ElapsedMilliseconds ?? 0} мс\n";
        if (Diagnostics.Text.Length > 200000) Diagnostics.Text = Diagnostics.Text[^150000..];
        Diagnostics.AppendText(line);
        if (liveText is null) return;
        liveText.Text = Diagnostics.Text;
        if (autoScroll?.IsChecked == true) liveText.ScrollToEnd();
    }

    private void ChooseKey(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog();
        if (dialog.ShowDialog(this) == true) KeyPath.Text = dialog.FileName;
    }

    private async void Connect(object sender, RoutedEventArgs e) => await Operate("Подключение", async token =>
    {
        ClearConnection();
        if (!int.TryParse(Port.Text, out var port)) throw new ArgumentException("Введите порт SSH.");
        var host = Host.Text.Trim();
        var user = User.Text.Trim();
        var endpoint = $"{host}:{port}";
        var fingerprint = pins.GetValueOrDefault(endpoint, "");
        var profile = new Profile(ProfileName.Text.Trim(), host, port, user, KeyPath.Text.Trim(),
            ExpectedHost.Text.Trim(), Zone.Text.Trim(), fingerprint);
        try { serverZone = TimeZoneInfo.FindSystemTimeZoneById(profile.Zone); }
        catch (TimeZoneNotFoundException) { throw new ArgumentException("Укажите допустимый часовой пояс, например UTC или Europe/Moscow."); }
        var sudo = SudoPassword.Password;
        SudoPassword.Clear();
        var pass = Passphrase.Password;
        Passphrase.Clear();
        var timer = Stopwatch.StartNew();
        var connectionId = Guid.NewGuid().ToString("N")[..8];
        Transport? candidate = null;
        try
        {
            var result = await Task.Run(async () =>
            {
                candidate = new Transport(profile, pass, (algorithm, key) => Dispatcher.Invoke(() =>
                    MessageBox.Show(this, $"Сверьте отпечаток ключа {profile.Host} по доверенному каналу.\n\n{algorithm}\n{key}\n\nДоверять этому ключу?",
                        "Проверка SSH-ключа", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes), sudo.Length == 0 ? null : sudo);
                var access = await candidate.ConnectAsync(step => Dispatcher.BeginInvoke(() => Log(connectionId, step, "этап", timer)), token);
                var logs = await candidate.LogsAsync(Transport.DefaultPatterns, token);
                return (access, logs, candidate.Fingerprint);
            }, token);
            transport = candidate;
            capabilities = result.access;
            var (files, warnings) = result.logs;
            var state = result.access.Mailbox && result.access.Directory && result.access.Queue && warnings.Count == 0
                ? "Доступ по проверенным операциям" : "Частичный доступ";
            ConnectionState.Text = $"{result.access.Host} · {profile.User} · {state}";
            Status.Text = $"{result.access.OS}. Журналы: {files.Count}. Ящики: {Yes(result.access.Mailbox)}. " +
                $"Каталог: {Yes(result.access.Directory)}. Очередь: {Yes(result.access.Queue)}. " + string.Join(" ", warnings);
            Log(connectionId, "Проверка доступов", $"журналы {files.Count}, ящики {Yes(result.access.Mailbox)}, каталог {Yes(result.access.Directory)}, очередь {Yes(result.access.Queue)}", timer);
            savedProfile = profile with { Fingerprint = result.Fingerprint };
            pins[endpoint] = result.Fingerprint;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ProfileFile)!);
                SavePrivate(ProfileFile, JsonSerializer.SerializeToUtf8Bytes(new StoredProfile(savedProfile, pins)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Status.Text += " Профиль не сохранён."; }
        }
        finally
        {
            if (transport is null) candidate?.Dispose();
        }
    });

    private async void Elevate(object sender, RoutedEventArgs e) => await Operate("Проверка sudo", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        var password = SudoPassword.Password;
        SudoPassword.Clear();
        try
        {
            var result = await Task.Run(async () =>
            {
                var access = await session.ElevateAsync(password, token);
                var logs = await session.LogsAsync(Transport.DefaultPatterns, token);
                return (access, logs);
            }, token);
            capabilities = result.access;
            // Invalidate prior source lists so searches use the newly verified access.
            searchFiles = logFiles = null;
            searchNext = logNext = 0;
            accumulatedSearch = null;
            ConnectionState.Text = $"{result.access.Host} · SSH подключён · sudo подтверждён";
            Status.Text = $"Журналы: {result.logs.Files.Count}. Ящики: {Yes(result.access.Mailbox)}. " +
                $"Каталог: {Yes(result.access.Directory)}. Очередь: {Yes(result.access.Queue)}. " +
                string.Join(" ", result.logs.Warnings);
        }
        finally
        {
            password = "";
            if (session.IsElevated)
                ConnectionState.Text = "SSH подключён · sudo подтверждён";
        }
    });

    private static string Yes(bool value) => value ? "доступно" : "недоступно";
    private void Cancel(object sender, RoutedEventArgs e) => active?.Cancel();
    private void Disconnect(object sender, RoutedEventArgs e)
    {
        if (active is null) ClearConnection();
        else { disconnectRequested = true; active.Cancel(); }
    }

    private void ClearConnection()
    {
        transport?.Dispose();
        transport = null;
        capabilities = null;
        ConnectionState.Text = "SSH отключён";
        Status.Text = "";
        Traces.ItemsSource = null;
        LogGrid.ItemsSource = null;
        LogContext.Clear();
        Evidence.Clear();
        MailboxItems.ItemsSource = null;
        MessageText.Clear();
        Attachments.ItemsSource = null;
        eml = null;
        resolvedMailbox = null;
        mailboxSearch = null;
        searchFiles = logFiles = null;
        searchNext = logNext = 0;
        accumulatedSearch = null;
    }

    private (DateTimeOffset Start, DateTimeOffset End) Period()
    {
        DateTimeOffset Read(string value)
        {
            if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) || serverZone.IsInvalidTime(time) || serverZone.IsAmbiguousTime(time))
                throw new ArgumentException("Введите однозначное местное время в формате ГГГГ-ММ-ДД ЧЧ:ММ.");
            return new(time, serverZone.GetUtcOffset(time));
        }
        var start = Read(Start.Text);
        var end = Read(End.Text);
        if (end < start || end - start > TimeSpan.FromDays(31)) throw new ArgumentException("Укажите период до 31 дня.");
        return (start, end);
    }

    private async void Search(object sender, RoutedEventArgs e) => await Find(false, false);
    private async void ReadLogs(object sender, RoutedEventArgs e) => await Find(true, false);
    private async void Continue(object sender, RoutedEventArgs e) => await Find(false, true);
    private async void ContinueLogs(object sender, RoutedEventArgs e) => await Find(true, true);

    private Task Find(bool raw, bool resume) => Operate(raw ? "Чтение журналов" : "Поиск письма", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        var (start, end) = Period();
        var sources = new[] { ZimbraLog, MailLog, MailboxLog, NginxLog };
        var patterns = Transport.DefaultPatterns.Where((_, index) => sources[index].IsChecked == true).ToArray();
        if (patterns.Length == 0) throw new ArgumentException("Выберите журнал.");
        var query = new SearchOptions(start, end, raw ? "" : Sender.Text.Trim(), raw ? "" : Recipient.Text.Trim(),
            raw ? "" : Id.Text.Trim(), raw ? "" : QueueId.Text.Trim(), raw, LogFilter.Text.Trim(), Subject.Text.Trim());
        var next = raw ? logNext : searchNext;
        var cached = raw ? logFiles : searchFiles;
        if (resume)
        {
            if (next == 0 || cached is null) throw new InvalidOperationException("Следующих файлов нет.");
            query = (raw ? lastLogSearch : lastSearch)! with { SkipFiles = next };
            patterns = (raw ? lastLogPatterns : lastPatterns)!;
        }
        var queueAllowed = !raw && capabilities?.Queue == true;
        var previousSearch = !raw && resume ? accumulatedSearch : null;
        var result = await Task.Run(async () =>
        {
            var (files, warnings) = resume ? (cached!, new List<string>()) : await session.LogsAsync(patterns, token);
            files = files.Where(file => file.ModifiedUtc >= query.Start.UtcDateTime.AddDays(-2)).ToList();
            var scan = await Logs.ScanAsync(files, session.OpenLogAsync, query, serverZone, warnings,
                count => Dispatcher.BeginInvoke(() => Status.Text = $"Прочитано файлов: {count}"), token);
            if (previousSearch is not null) scan = Logs.Combine(previousSearch, scan);
            var queue = "";
            if (queueAllowed)
            {
                try { queue = await session.QueueAsync(token); }
                catch (Exception ex) when (ex is IOException or TimeoutException or Renci.SshNet.Common.SshException)
                {
                    scan = scan with { Warnings = [..scan.Warnings, "Не удалось прочитать текущую очередь."] };
                }
            }
            return (files, scan, traces: raw ? null : Delivery.Trace(scan, query, queue));
        }, token);
        if (raw)
        {
            logNext = result.scan.NextFile;
            logFiles = result.files;
            lastLogSearch = query;
            lastLogPatterns = patterns;
            LogGrid.ItemsSource = result.scan.Events;
        }
        else
        {
            accumulatedSearch = result.scan;
            searchNext = result.scan.NextFile;
            searchFiles = result.files;
            lastSearch = query;
            lastPatterns = patterns;
            Traces.ItemsSource = result.traces;
        }
        var count = raw ? result.scan.Events.Count : result.traces!.Count;
        var zero = count == 0 ? "Не найдено в проверенных источниках. " : "";
        Status.Text = $"{zero}Результатов: {count}. Прочитано файлов: {result.scan.ReadFiles}. " +
            $"Время записей: {result.scan.First:yyyy-MM-dd HH:mm zzz} — {result.scan.Last:yyyy-MM-dd HH:mm zzz}. " +
            (result.scan.Warnings.Count == 0 ? "" : "Неполные данные или ограничения. " + string.Join(" ", result.scan.Warnings));
    });

    private static string Describe(Timeline trace)
    {
        var outcomes = trace.Outcomes.Select(o => $"{o.Recipient} · {o.Status}\n{o.Explanation}\n{o.Evidence?.Source}\n{o.Evidence?.Raw}");
        var events = trace.Events.Select(e => $"{e.Time:yyyy-MM-dd HH:mm:ss zzz} · {e.Source}\n{Delivery.DescribeLog(e)}\n{e.Raw}\n{e.Context}");
        return string.Join("\n\n", outcomes.Concat(events));
    }

    private void TraceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Traces.SelectedItem is not Timeline trace) return;
        Evidence.Text = Describe(trace);
        var recipient = trace.Outcomes.FirstOrDefault()?.Recipient;
        if (recipient?.Contains('@') == true) MailboxAddress.Text = recipient;
    }

    private void OpenTimeline(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Traces.SelectedItem is Timeline) Tabs.SelectedItem = MessageTab;
    }

    private void LogSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LogGrid.SelectedItem is LogEvent line)
            LogContext.Text = Delivery.DescribeLog(line) + "\n" + line.Source + "\n" + line.Raw + "\n" + line.Context;
    }

    private async void SearchMailbox(object sender, RoutedEventArgs e) => await FindMailbox(false);
    private async void NextMailboxPage(object sender, RoutedEventArgs e) => await FindMailbox(true);

    private Task FindMailbox(bool next) => Operate("Поиск в ящике", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        if (capabilities?.Mailbox != true) throw new InvalidOperationException("Команда zmmailbox недоступна.");
        var mailbox = Transport.Address(MailboxAddress.Text.Trim());
        var id = Id.Text.Trim();
        if (id.Length == 0 && Traces.SelectedItem is Timeline trace)
            id = trace.Events.FirstOrDefault(line => line.MessageId.Length > 0)?.MessageId ?? "";
        var sender = Sender.Text.Trim();
        var subject = Subject.Text.Trim();
        var recipient = Recipient.Text.Trim();
        var (start, end) = Period();
        var options = next ? mailboxSearch ?? throw new InvalidOperationException("Сначала выполните поиск в ящике.")
            : (Query: Mail.Query(id, subject, sender), Id: id, Sender: sender, Recipient: recipient, Start: start, End: end, Dumpster: Dumpster.IsChecked == true);
        var offset = next ? mailboxOffset + 25 : 0;
        var directory = capabilities?.Directory == true;
        var priorMailbox = resolvedMailbox;
        if (!next)
        {
            MailboxItems.ItemsSource = null;
            resolvedMailbox = null;
            mailboxSearch = null;
        }
        eml = null;
        Attachments.ItemsSource = null;
        MessageText.Clear();
        var result = await Task.Run(async () =>
        {
            if (next) mailbox = priorMailbox!;
            else if (directory)
            {
                string account;
                try { account = await session.AccountAsync(mailbox, token); }
                catch (IOException)
                {
                    var group = await session.GroupAsync(mailbox, token);
                    var members = Attributes(group, "zimbraMailForwardingAddress");
                    throw new InvalidOperationException("Адрес группы. Выберите конкретный ящик: " + string.Join(", ", members));
                }
                var targets = Attributes(account, "zimbraMailDeliveryAddress");
                if (targets.Length > 1)
                    throw new InvalidOperationException("Несколько целей. Выберите конкретный ящик: " + string.Join(", ", targets));
                mailbox = targets.FirstOrDefault() ?? mailbox;
            }
            var dates = " after:" + options.Start.AddDays(-1).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) +
                " before:" + options.End.AddDays(1).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
            var items = await session.SearchMailboxAsync(mailbox, options.Query + dates, offset, token, options.Dumpster);
            string? fallback = null;
            if (!next && items.Count == 0 && options.Id.Length > 0)
            {
                fallback = Mail.Query("", subject, sender, includeMessageId: false);
                items = await session.SearchMailboxAsync(mailbox, fallback + dates, offset, token, options.Dumpster);
            }
            return (mailbox, items, fallback);
        }, token);
        resolvedMailbox = result.mailbox;
        mailboxSearch = result.fallback is null ? options : options with { Query = result.fallback };
        mailboxOffset = offset;
        MailboxItems.ItemsSource = result.items;
        Status.Text = $"Ящик {resolvedMailbox}, страница {offset / 25 + 1}. Кандидатов: {result.items.Count}. " +
            (result.items.Count == 0 ? "Письмо может отсутствовать в ящике. Текст и вложения из журналов восстановить нельзя."
                : "Откройте кандидата, чтобы сверить заголовки и время.") +
            (result.fallback is null ? "" : " Индекс Message-ID не дал совпадений, показаны кандидаты по остальным условиям.");
    });

    private static string[] Attributes(string response, string name) =>
        Regex.Matches(response, "(?m)^" + name + @":\s*([^\r\n]+)")
            .Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private async void OpenMail(object sender, RoutedEventArgs e) => await Operate("Чтение письма", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        if (resolvedMailbox is not { } mailbox || MailboxItems.SelectedItem is not MailItem item || mailboxSearch is not { } options)
            throw new InvalidOperationException("Выберите письмо в результатах поиска.");
        eml = null;
        Attachments.ItemsSource = null;
        MessageText.Clear();
        var result = await Task.Run(async () =>
        {
            var data = await session.MessageAsync(mailbox, item.Id, token);
            var message = Mail.Parse(data);
            var folder = "";
            try
            {
                if (!options.Dumpster) folder = await session.MessageFolderAsync(mailbox, item.Id, token);
                else folder = "Dumpster (результат отдельного поиска)";
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or Renci.SshNet.Common.SshException) { }
            var notes = new List<string>();
            if (options.Id.Length > 0 && !string.Equals(message.MessageId, options.Id.Trim('<', '>'), StringComparison.Ordinal))
                notes.Add("Message-ID не совпадает.");
            if (message.Date < options.Start || message.Date > options.End)
                notes.Add("Дата заголовка вне периода поиска.");
            if (options.Sender.Length > 0 && !message.From.Mailboxes.Any(address => address.Address.Equals(options.Sender, StringComparison.OrdinalIgnoreCase)))
                notes.Add("From отличается от envelope sender.");
            if (options.Recipient.Length > 0 && !message.To.Mailboxes.Concat(message.Cc.Mailboxes)
                .Any(address => address.Address.Equals(options.Recipient, StringComparison.OrdinalIgnoreCase)))
                notes.Add("To и Cc отличаются от envelope recipient.");
            return (data, folder, notes, text: Mail.Show(message),
                attachments: message.Attachments.Select(part => new Attachment(Mail.AttachmentName(part), part)).ToArray());
        }, token);
        eml = result.data;
        MessageText.Text = $"Ящик {mailbox} · item ID {item.Id} · текущая папка " +
            (result.folder.Length == 0 ? "не определена" : result.folder) + "\n" +
            string.Join(" ", result.notes) + "\n\n" + result.text;
        Attachments.ItemsSource = result.attachments;
        Status.Text = "Письмо прочитано. Папка отражает текущее расположение.";
    });

    private async void OpenQueueMail(object sender, RoutedEventArgs e) => await Operate("Чтение содержимого очереди", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        var timeline = Traces.SelectedItem as Timeline ?? throw new InvalidOperationException("Выберите цепочку доставки.");
        if (capabilities?.Queue != true) throw new InvalidOperationException("Нет доступа к текущей очереди.");
        var result = await Task.Run(async () =>
        {
            var queue = await session.QueueAsync(token);
            var first = timeline.Events[0].Time;
            var last = timeline.Events[^1].Time;
            var snapshot = new ScanResult(timeline.Events, [], 0, 0, first, last);
            var confirmed = Delivery.Trace(snapshot, new SearchOptions(first, last), queue)
                .SelectMany(trace => trace.Outcomes).Where(outcome => outcome.Status == "В очереди")
                .Select(outcome => outcome.Evidence!.Queue).Distinct().ToArray();
            if (confirmed.Length != 1)
                throw new InvalidOperationException("Для выбранной цепочки не подтверждён единственный ID в актуальной очереди.");
            return await session.QueueMessageAsync(confirmed[0], token);
        }, token);
        eml = null;
        Attachments.ItemsSource = null;
        MessageText.Text = result;
        Status.Text = "Показан текст из снимка текущей очереди.";
    });

    private async void SaveEml(object sender, RoutedEventArgs e)
    {
        if (eml is not { } data) { Status.Text = "Сначала откройте письмо."; return; }
        await Export("Письмо.eml", data);
    }

    private async void SaveAttachment(object sender, RoutedEventArgs e)
    {
        if (Attachments.SelectedItem is not Attachment attachment) { Status.Text = "Выберите вложение."; return; }
        using var output = new MemoryStream();
        if (attachment.Entity is MimePart { Content: { } content }) content.DecodeTo(output);
        else if (attachment.Entity is MessagePart { Message: { } message }) message.WriteTo(output);
        else { Status.Text = "Содержимое вложения недоступно."; return; }
        await Export("Вложение" + (attachment.Entity is MessagePart ? ".eml" : ".bin"), output.ToArray());
    }

    private async void ExportTrace(object sender, RoutedEventArgs e)
    {
        if (Traces.SelectedItem is not Timeline trace) { Status.Text = "Выберите цепочку доставки."; return; }
        var summary = Describe(trace);
        if (Anonymize.IsChecked == true) summary = Mail.Anonymize(summary);
        await Export("Цепочка доставки.txt", System.Text.Encoding.UTF8.GetBytes(summary));
    }

    private Task Export(string name, byte[] data) => Operate("Сохранение файла", async token =>
    {
        var dialog = new SaveFileDialog { FileName = name, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) { Status.Text = "Сохранение отменено."; return; }
        await Task.Run(() => SavePrivate(dialog.FileName, data), token);
        Status.Text = "Файл сохранён.";
    });

    private static void SavePrivate(string path, byte[] data)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        var target = new FileInfo(path);
        var temporary = new FileInfo(Path.Combine(target.DirectoryName!, "." + Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            using (var stream = temporary.Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.None, 16384, FileOptions.None, security))
                stream.Write(data);
            File.Move(temporary.FullName, path, overwrite: true);
        }
        finally { File.Delete(temporary.FullName); }
    }

    private void OpenDiagnostics(object sender, RoutedEventArgs e)
    {
        if (diagnosticsWindow is not null) { diagnosticsWindow.Activate(); return; }
        var panel = new DockPanel { Margin = new Thickness(10) };
        var tools = new WrapPanel();
        DockPanel.SetDock(tools, Dock.Top);
        panel.Children.Add(tools);
        autoScroll = new CheckBox { Content = "Автопрокрутка", IsChecked = true, Margin = new Thickness(8) };
        var copy = new Button { Content = "Копировать", Padding = new Thickness(8, 3, 8, 3) };
        var save = new Button { Content = "Сохранить…", Padding = new Thickness(8, 3, 8, 3) };
        tools.Children.Add(autoScroll);
        tools.Children.Add(copy);
        tools.Children.Add(save);
        liveText = new TextBox { Text = Diagnostics.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(liveText);
        copy.Click += (_, _) => { if (Diagnostics.Text.Length > 0) Clipboard.SetText(Diagnostics.Text); };
        save.Click += async (_, _) => await Export("Диагностика SSH.txt", System.Text.Encoding.UTF8.GetBytes(Diagnostics.Text));
        diagnosticsWindow = new Window { Owner = this, Title = "Живая диагностика", Width = 680, Height = 470, Content = panel };
        diagnosticsWindow.Closed += (_, _) => { diagnosticsWindow = null; liveText = null; autoScroll = null; };
        diagnosticsWindow.Show();
        liveText.ScrollToEnd();
    }
}
