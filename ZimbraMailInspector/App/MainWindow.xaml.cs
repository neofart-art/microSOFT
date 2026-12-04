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
    private TimeZoneInfo serverZone = SearchPeriod.Zone(null);
    private CancellationTokenSource? active;
    private bool closeRequested;
    private bool disconnectRequested;
    private SearchOptions? lastLogSearch;
    private List<RemoteLog>? logFiles;
    private int logNext;
    private DeliverySearch? deliverySearch;
    private string? actualHost;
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
                Zone.Text = string.IsNullOrWhiteSpace(p.Zone) ? SearchPeriod.DefaultZone : p.Zone;
                KeyPath.Text = p.KeyPath;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        { Status.Text = "Локальный профиль недоступен."; }
        try { ApplyZone(reset: true); }
        catch (TimeZoneNotFoundException) { Status.Text = "Проверьте часовой пояс сохранённого профиля."; }
    }

    internal async Task VerifyLayoutAsync()
    {
        ConnectionSettings.Visibility = Visibility.Collapsed;
        Status.Text = "Поиск не завершён · лимит порции. Продолжение с очередной строки.";
        foreach (var size in new[] { (1140d, 820d), (760d, 590d), (540d, 450d) })
        {
            Width = size.Item1;
            Height = size.Item2;
            foreach (var index in new[] { 0, 2 })
            {
                Tabs.SelectedIndex = index;
                await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var table = index == 0 ? Traces : MailboxItems;
                if (table.ActualWidth < 200 || table.ActualHeight < 18)
                    throw new InvalidOperationException($"Таблица {index} при размере {ActualWidth} × {ActualHeight}: " +
                        $"{table.ActualWidth} × {table.ActualHeight}.");
            }
        }
        var pickers = new[] { DeliveryPeriod, LogPeriod, MailboxPeriod };
        for (var index = 0; index < pickers.Length; index++)
        {
            Tabs.SelectedIndex = index;
            await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var picker = pickers[index];
            picker.SetZone(SearchPeriod.Zone(null));
            picker.SetDays(-1, -1);
            var (start, end) = picker.Read();
            if (start.Offset != TimeSpan.FromHours(3) || end.TimeOfDay != TimeSpan.FromDays(1) - TimeSpan.FromTicks(1))
                throw new InvalidOperationException($"Период для вкладки {index}: {start:O} — {end:O}.");
        }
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
            Log(id, name, operation.IsCancellationRequested ? "отменено" : "завершено", timer);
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
            Log(id, name, Status.Text, timer);
            if (transport is { IsConnected: false })
                ConnectionState.Text = $"{actualHost} · связь с SSH потеряна · подключитесь повторно";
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
            ExpectedHost.Text.Trim(), string.IsNullOrWhiteSpace(Zone.Text) ? SearchPeriod.DefaultZone : Zone.Text.Trim(), fingerprint);
        Zone.Text = profile.Zone;
        try { ApplyZone(); }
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
            actualHost = result.access.Host;
            ConnectionState.Text = $"{actualHost} · SSH подключён · sudo не проверен";
            ConnectionSettings.Visibility = Visibility.Collapsed;
            ConnectionAccess.Text = AccessSummary(result.access, files.Count);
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
            logFiles = null;
            logNext = 0;
            deliverySearch?.Dispose();
            deliverySearch = null;
            ResumeDelivery.IsEnabled = false;
            ConnectionState.Text = $"{actualHost} · SSH подключён · sudo подтверждён";
            ConnectionSettings.Visibility = Visibility.Collapsed;
            ConnectionAccess.Text = AccessSummary(result.access, result.logs.Files.Count);
            Status.Text = $"Журналы: {result.logs.Files.Count}. Ящики: {Yes(result.access.Mailbox)}. " +
                $"Каталог: {Yes(result.access.Directory)}. Очередь: {Yes(result.access.Queue)}. " +
                string.Join(" ", result.logs.Warnings);
        }
        finally
        {
            password = "";
            if (session.IsElevated)
                ConnectionState.Text = $"{actualHost} · SSH подключён · sudo подтверждён";
        }
    });

    private static string AccessSummary(Capabilities access, int files) =>
        $"Журналы: {files} · Ящики: {Yes(access.Mailbox)} · Каталог: {Yes(access.Directory)} · Очередь: {Yes(access.Queue)}";

    private static string Yes(bool value) => value ? "доступно" : "недоступно";
    private void Cancel(object sender, RoutedEventArgs e) => active?.Cancel();
    private void Disconnect(object sender, RoutedEventArgs e)
    {
        if (active is null) ClearConnection();
        else { disconnectRequested = true; active.Cancel(); }
    }

    private void ClearConnection()
    {
        deliverySearch?.Dispose();
        transport?.Dispose();
        transport = null;
        capabilities = null;
        actualHost = null;
        ConnectionState.Text = "SSH отключён";
        ConnectionAccess.Text = "";
        ConnectionSettings.Visibility = Visibility.Visible;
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
        logFiles = null;
        logNext = 0;
        deliverySearch = null;
        ResumeDelivery.IsEnabled = false;
        Explanation.Clear();
    }

    private void ApplyZone(bool reset = false)
    {
        var zone = SearchPeriod.Zone(Zone.Text);
        reset |= zone.Id != serverZone.Id;
        serverZone = zone;
        DeliveryPeriod.SetZone(zone, reset);
        MailboxPeriod.SetZone(zone, reset);
        LogPeriod.SetZone(zone, reset);
    }

    private void ToggleConnection(object sender, RoutedEventArgs e) =>
        ConnectionSettings.Visibility = ConnectionSettings.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private async void Search(object sender, RoutedEventArgs e) => await FindDelivery(false);
    private async void Continue(object sender, RoutedEventArgs e) => await FindDelivery(true);

    private Task FindDelivery(bool resume) => Operate("Проверка доставки", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        var zone = serverZone;
        if (!resume)
        {
            var (start, end) = DeliveryPeriod.Read();
            var query = new SearchOptions(start, end, Sender.Text.Trim(), Recipient.Text.Trim(),
                Id.Text.Trim(), QueueId.Text.Trim());
            _ = new DeliverySearch([], query, []);
            deliverySearch?.Dispose();
            deliverySearch = null;
            ResumeDelivery.IsEnabled = false;
            Traces.ItemsSource = null;
            var (files, warnings) = await Task.Run(() => session.LogsAsync(Transport.DefaultPatterns.Take(2), token), token);
            deliverySearch = new(files, query, warnings);
        }
        var search = deliverySearch ?? throw new InvalidOperationException("Сначала начните поиск.");
        var requested = $"Период: {search.Query.Start:dd.MM.yyyy HH:mm zzz} — {search.Query.End:dd.MM.yyyy HH:mm zzz}.";
        ResumeDelivery.IsEnabled = false;
        var cancelled = false;
        var queue = "";
        var queueIssue = "";
        try
        {
            await Task.Run(() => search.ReadAsync(session.OpenLogAsync, zone, progress =>
                Dispatcher.BeginInvoke(() => Status.Text =
                    $"Поиск выполняется · {(progress.Linking ? "связи" : "совпадения")} · {progress.File}\n" +
                    $"Прочитано файлов за проходы: {progress.Files} · {progress.Bytes / 1048576d:F1} МиБ · кандидатов: {progress.Candidates} · совпавших событий: {progress.Matches}\n{requested}"), token), token);
            if (!search.CanContinue && capabilities?.Queue == true && search.EvidenceCount > 0)
            {
                try { queue = await Task.Run(() => session.QueueAsync(token), token); }
                catch (Exception ex) when (ex is IOException or TimeoutException or Renci.SshNet.Common.SshException)
                { queueIssue = "Актуальная очередь недоступна."; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cancelled = true;
        }
        finally
        {
            ResumeDelivery.IsEnabled = search.CanContinue;
        }
        var traces = await Task.Run(() => search.Results(queue));
        Traces.ItemsSource = traces;
        var state = cancelled ? "Поиск отменён · поиск не завершён" : search.CanContinue ? "Поиск не завершён" :
            search.ReadErrorCount > 0 ? $"Поиск не завершён · ошибка чтения ({search.ReadErrorCount})" :
            search.Incomplete ? "Поиск не завершён · часть источников недоступна или ограничена" :
            traces.Count == 0 ? "Поиск завершён · совпадений нет в проверенных источниках" : "Поиск завершён";
        Status.Text = $"{state}. Писем: {traces.Count}. {search.PauseReason} {queueIssue}\n{requested}\n" +
            $"Проверенные файлы: {(search.SourceSummary.Length == 0 ? "нет полностью прочитанных" : search.SourceSummary)}. " +
            string.Join(" ", search.Warnings);
        if (!search.CanContinue && traces.Count == 0)
            Status.Text += " Для проверки содержимого выберите «Найти в ящике».";
    });

    private async void ReadLogs(object sender, RoutedEventArgs e) => await ReadLogPage(false);
    private async void ContinueLogs(object sender, RoutedEventArgs e) => await ReadLogPage(true);

    private Task ReadLogPage(bool resume) => Operate("Чтение журналов", async token =>
    {
        var session = transport ?? throw new InvalidOperationException("Сначала подключитесь по SSH.");
        var zone = serverZone;
        SearchOptions query;
        if (resume)
        {
            if (logNext == 0 || lastLogSearch is null) throw new InvalidOperationException("Следующих файлов нет.");
            query = lastLogSearch with { SkipFiles = logNext };
        }
        else
        {
            var (start, end) = LogPeriod.Read();
            query = new(start, end, Raw: true, Filter: LogFilter.Text.Trim());
        }
        var sources = new[] { ZimbraLog, MailLog, MailboxLog, NginxLog };
        var patterns = Transport.DefaultPatterns.Where((_, index) => sources[index].IsChecked == true).ToArray();
        if (patterns.Length == 0 && !resume) throw new ArgumentException("Выберите журнал.");
        var cached = logFiles;
        var result = await Task.Run(async () =>
        {
            var (files, warnings) = resume ? (cached!, new List<string>()) : await session.LogsAsync(patterns, token);
            var scan = await Logs.ScanAsync(files, session.OpenLogAsync, query, zone, warnings,
                count => Dispatcher.BeginInvoke(() => Status.Text = $"Прочитано файлов: {count}"), token);
            return (files, scan);
        }, token);
        logNext = result.scan.NextFile;
        logFiles = result.files;
        lastLogSearch = query;
        LogGrid.ItemsSource = result.scan.Events.Select(entry => entry with
        { Time = TimeZoneInfo.ConvertTime(entry.Time, zone) }).ToArray();
        Status.Text = $"Записей: {result.scan.Events.Count}. Прочитано файлов: {result.scan.ReadFiles}. " +
            string.Join(" ", result.scan.Warnings);
    });

    private static string Describe(Timeline trace)
    {
        var events = trace.Events.Select(e =>
            $"{e.Time:dd.MM.yyyy HH:mm:ss zzz} · {e.Source}\n" +
            $"Queue ID: {e.Queue}   Message-ID: {e.MessageId}\n" +
            $"SMTP-отправитель: {e.Sender}   Исходный получатель: {e.OriginalRecipient}   Получатель SMTP: {e.Recipient}\n" +
            $"{Delivery.DescribeLog(e)}\n{e.Raw}\n{e.Context}");
        return string.Join("\n\n", trace.Outcomes.Select(OutcomeText).Concat(events));
    }

    private static string OutcomeText(Outcome outcome) => $"{outcome.Recipient} · {outcome.Status}" +
        (outcome.SpamEvidence is null ? "" : ", помечено как спам") + $"\n{outcome.Explanation}" +
        (outcome.Evidence is { } evidence ? $"\nПодтверждение: {evidence.Time:HH:mm:ss zzz}, {evidence.Source}\n{evidence.Raw}" : "") +
        (outcome.SpamEvidence is { } spam ? $"\nПодтверждение отметки: {spam.Raw}" : "");

    private void TraceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Traces.SelectedItem is not Timeline trace)
        {
            Evidence.Clear();
            Explanation.Clear();
            return;
        }
        Evidence.Text = Describe(trace);
        Explanation.Text = string.Join("\n\n", trace.Outcomes.Select(outcome => $"{outcome.Recipient} · {outcome.Status}" +
            (outcome.SpamEvidence is null ? "" : ", помечено как спам") + $"\n{outcome.Explanation}"));
    }

    private void CopyDetails(object sender, RoutedEventArgs e)
    {
        if (Evidence.Text.Length > 0) Clipboard.SetText(Evidence.Text);
    }

    private void OpenTimeline(object sender, RoutedEventArgs e)
    {
        var trace = Traces.SelectedItem as Timeline;
        var local = trace?.Outcomes.FirstOrDefault(outcome => outcome.Status == "Доставлено локально")?.Recipient;
        MailboxAddress.Text = local ?? Recipient.Text.Trim();
        MailboxSender.Text = Sender.Text.Trim();
        MailboxId.Text = trace?.Events.FirstOrDefault(line => line.MessageId.Length > 0)?.MessageId ?? Id.Text.Trim();
        MailboxPeriod.CopyFrom(DeliveryPeriod);
        Tabs.SelectedItem = MessageTab;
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
        var mailbox = next
            ? resolvedMailbox ?? throw new InvalidOperationException("Сначала выполните поиск в ящике.")
            : Transport.Address(MailboxAddress.Text.Trim());
        var id = MailboxId.Text.Trim();
        var sender = MailboxSender.Text.Trim();
        var zone = serverZone;
        var subject = Subject.Text.Trim();
        var recipient = mailbox;
        var (start, end) = next ? default : MailboxPeriod.Read();
        var options = next ? mailboxSearch ?? throw new InvalidOperationException("Сначала выполните поиск в ящике.")
            : (Query: Mail.Query(id, subject, sender, allowPeriodOnly: true, headerSender: true), Id: id, Sender: sender, Recipient: recipient, Start: start, End: end, Dumpster: Dumpster.IsChecked == true);
        var offset = next ? mailboxOffset + 25 : 0;
        var directory = capabilities?.Directory == true;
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
            if (!next && directory)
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
            var dates = Mail.PeriodFilter(options.Start, options.End);
            var items = await session.SearchMailboxAsync(mailbox, options.Query + dates, offset, token, options.Dumpster, structured: true);
            string? fallback = null;
            if (!next && items.Count == 0 && options.Id.Length > 0)
            {
                fallback = Mail.Query("", subject, sender, includeMessageId: false, headerSender: true);
                items = await session.SearchMailboxAsync(mailbox, fallback + dates, offset, token, options.Dumpster, structured: true);
            }
            return (mailbox, items, fallback);
        }, token);
        resolvedMailbox = result.mailbox;
        mailboxSearch = result.fallback is null ? options : options with { Query = result.fallback };
        mailboxOffset = offset;
        var matching = result.items.Where(item => item.Date is null || item.Date >= options.Start && item.Date <= options.End)
            .Select(item => item with { Date = item.Date is { } date ? TimeZoneInfo.ConvertTime(date, zone) : null }).ToArray();
        MailboxItems.ItemsSource = matching;
        Status.Text = $"Ящик {resolvedMailbox}, страница {offset / 25 + 1}. Писем за период на странице: {matching.Length}. " +
            (matching.Length == 0 ? "На этой странице совпадений за период нет."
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
                notes.Add("Заголовок From отличается от условия поиска.");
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
        Tabs.SelectedItem = MessageTab;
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
