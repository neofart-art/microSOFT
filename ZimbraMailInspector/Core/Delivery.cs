using System.Text.RegularExpressions;

namespace ZimbraInspector;

public sealed record Outcome(string Recipient, string Status, string Explanation, LogEvent? Evidence)
{
    public LogEvent? SpamEvidence { get; init; }
}
public sealed record Timeline(IReadOnlyList<LogEvent> Events, IReadOnlyList<Outcome> Outcomes)
{
    public bool Incomplete { get; init; }
    public string Completeness => Incomplete ? "Неполные данные" : "";
    public string Sender => Events.Select(e => e.Sender).FirstOrDefault(address => address.Length > 0) ?? "";
    public string Recipients => string.Join(", ", Outcomes.Select(o => o.Recipient));
    public string Summary => string.Join(" · ", Outcomes.Select(o => $"{o.Recipient} {o.Status}" +
        (o.SpamEvidence is null ? "" : ", помечено как спам")));
    public DateTimeOffset? Start => Events.FirstOrDefault()?.Time;
}

public static class Delivery
{
    private sealed class Life(LogEvent first)
    {
        public readonly List<LogEvent> Events = [first];
        public bool Closed;
        public Life? Parent;
        public Life Root => Parent is null ? this : Parent = Parent.Root;
    }

    public static IReadOnlyList<Timeline> Trace(ScanResult scan, SearchOptions query, string currentQueue = "")
    {
        var lives = new List<Life>();
        var indexed = new Dictionary<(string Host, string Id), List<Life>>();
        foreach (var e in scan.Events)
        {
            if (e.Queue.Length == 0 || e.Queue.Equals("NOQUEUE", StringComparison.OrdinalIgnoreCase))
            {
                if (e.MessageId.Length > 0 || e.Sender.Length > 0 || e.Recipient.Length > 0)
                    lives.Add(new(e));
                continue;
            }
            var key = (e.Host, e.Queue);
            if (!indexed.TryGetValue(key, out var history)) indexed[key] = history = [];
            var life = history.LastOrDefault();
            if (life is null || life.Closed || e.Time - life.Events[^1].Time > TimeSpan.FromDays(3) ||
                (e.MessageId.Length > 0 && life.Events.Any(prior => prior.MessageId.Length > 0 &&
                    !prior.MessageId.Equals(e.MessageId, StringComparison.OrdinalIgnoreCase))))
            {
                lives.Add(life = new(e));
                history.Add(life);
            }
            else life.Events.Add(e);
            life.Closed = e.Raw.Contains(": removed", StringComparison.OrdinalIgnoreCase);
        }
        foreach (var life in lives)
        {
            foreach (var entry in life.Events.Where(IsQueueTransition))
            {
                if (!indexed.TryGetValue((entry.Host, entry.NextQueue), out var alternatives)) continue;
                var matches = alternatives.Where(next => next != life &&
                    next.Events[0].Time >= entry.Time.AddMinutes(-2) &&
                    next.Events[0].Time <= entry.Time.AddMinutes(2) &&
                    (entry.MessageId.Length == 0 || !next.Events.Any(e => e.MessageId.Length > 0 &&
                        !e.MessageId.Equals(entry.MessageId, StringComparison.OrdinalIgnoreCase)))).Take(2).ToArray();
                if (matches.Length == 1 && life.Root != matches[0].Root) matches[0].Root.Parent = life.Root;
            }
        }
        var mailIds = lives.SelectMany(life => life.Events.Where(e => e.MailId.Length > 0)
            .Select(e => (Life: life, Event: e))).GroupBy(pair => (pair.Event.Host, pair.Event.MailId));
        foreach (var group in mailIds)
        {
            var related = group.Select(pair => pair.Life.Root).Distinct().Take(3).ToArray();
            var entries = group.Select(pair => pair.Event).ToArray();
            if (related.Length == 2 && entries.Max(e => e.Time) - entries.Min(e => e.Time) < TimeSpan.FromMinutes(2) &&
                entries.Select(e => e.MessageId).Where(id => id.Length > 0).Distinct().Count() == 1)
                related[1].Parent = related[0];
        }
        var result = new List<Timeline>();
        foreach (var group in lives.GroupBy(life => life.Root))
        {
            var events = group.SelectMany(life => life.Events).OrderBy(e => e.Time).ToArray();
            if (!events.Any(e => e.Time >= query.Start && e.Time <= query.End) ||
                !Match(query.Sender, e => e.Sender) ||
                query.Recipient.Length > 0 && !events.Any(e => e.OriginalRecipient.Equals(query.Recipient, StringComparison.OrdinalIgnoreCase) ||
                    e.EnvelopeRecipients.Contains(query.Recipient, StringComparer.OrdinalIgnoreCase)) ||
                !Match(query.MessageId.Trim('<', '>'), e => e.MessageId) || !Match(query.QueueId, e => e.Queue))
                continue;
            var recipients = events.SelectMany(e => e.EnvelopeRecipients)
                .Where(recipient => !events.Any(e => e.OriginalRecipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) &&
                    e.Recipient.Length > 0 && !e.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase)) ||
                    events.Any(e => e.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase) &&
                        (e.Component.EndsWith("/lmtp", StringComparison.OrdinalIgnoreCase) || !IsLocalRelay(e.Raw) &&
                        e.Component.EndsWith("/smtp", StringComparison.OrdinalIgnoreCase))))
                .Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty("Получатель неизвестен");
            var outcomes = recipients.Select(r => Resolve(r, events, currentQueue) with
            {
                SpamEvidence = events.LastOrDefault(e =>
                    (e.Raw.Contains("Passed SPAMMY", StringComparison.OrdinalIgnoreCase) ||
                     e.Raw.Contains("Passed SPAM ", StringComparison.OrdinalIgnoreCase)) &&
                    (e.EnvelopeRecipients.Contains(r, StringComparer.OrdinalIgnoreCase) ||
                     e.EnvelopeRecipients.Any(address => events.Any(related =>
                        related.Recipient.Equals(r, StringComparison.OrdinalIgnoreCase) &&
                        related.OriginalRecipient.Equals(address, StringComparison.OrdinalIgnoreCase)))))
            }).ToArray();
            result.Add(new(events, outcomes));

            bool Match(string value, Func<LogEvent, string> field) => value.Length == 0 ||
                events.Any(e => value.Equals(field(e), StringComparison.OrdinalIgnoreCase));
        }
        return result.OrderByDescending(t => t.Start).ToArray();
    }

    private static Outcome Resolve(string recipient, LogEvent[] events, string queue)
    {
        var relevant = events.Where(e => e.EnvelopeRecipients.Contains(recipient, StringComparer.OrdinalIgnoreCase) ||
            e.Recipient.Length == 0).ToArray();
        Outcome? historical = null;
        Outcome? terminal = null;
        foreach (var e in relevant)
        {
            var line = e.Raw.ToLowerInvariant();
            var reason = Reason(line);
            if (line.Contains("quarantine:") || line.Contains("quarantine="))
                terminal = Result("В карантине", "Фильтр записал идентификатор карантина. Проверьте наличие объекта отдельно.");
            else if (Regex.IsMatch(line, @"(?:\bok,\s*|\bstatus=)discarded\b") || line.Contains("discardedoutbound") ||
                line.Contains("blocked spam") || line.Contains("blocked banned"))
                terminal = Result("Отброшено фильтром", "Фильтр остановил доставку. Сверьте причину и действие фильтра.");
            else if (line.Contains("status=bounced") || line.Contains("reject:") &&
                Regex.IsMatch(line, @"\b5\d{2}\s+(?:5\.|[^0-9])"))
                terminal = Result("Отклонено", "Журнал фиксирует постоянный отказ. Сверьте SMTP-ответ и этап.");
            else if (terminal?.Status is "Отброшено фильтром" or "В карантине") continue;
            else if (line.Contains("status=sent") && e.Component.EndsWith("/lmtp", StringComparison.OrdinalIgnoreCase))
                terminal = Result("Доставлено локально", "LMTP подтвердил приём для получателя. Текущую папку проверьте в ящике.");
            else if (line.Contains("status=sent") && e.Component.EndsWith("/smtp", StringComparison.OrdinalIgnoreCase) &&
                !IsLocalRelay(line) &&
                Regex.IsMatch(line, @"\brelay=[^ ,]+\[[^\]]+\]") && Regex.IsMatch(line, @"\(2\d{2}\b"))
                terminal = Result("Передано следующему серверу", "Следующий SMTP-сервер принял письмо. Проверьте его журналы для подтверждения доставки.");
            else if (line.Contains("status=deferred"))
            {
                historical = Result("Доставка отложена", "Историческая задержка. Проверьте актуальную очередь и последующие попытки.");
                terminal = null;
            }

            Outcome Result(string status, string explanation) => new(recipient, status,
                reason.Length == 0 ? explanation : explanation + " " + reason, e);
        }
        if (terminal is not null) return terminal;
        var queueId = relevant.LastOrDefault(e => e.Queue.Length > 0)?.Queue;
        if (queueId is not null && Regex.IsMatch(queue, "(?m)^" + Regex.Escape(queueId) + @"[*!#]?\s+\d+\s") &&
            relevant.LastOrDefault(e => e.Queue == queueId) is { } queued &&
            !queued.Raw.EndsWith(": removed", StringComparison.OrdinalIgnoreCase))
        {
            var block = Regex.Split(queue, @"\r?\n\s*\r?\n").FirstOrDefault(section =>
                Regex.IsMatch(section, "(?m)^" + Regex.Escape(queueId) + @"[*!#]?\s+\d+\s"));
            if (block is not null && block.Split('\n').Skip(1).Any(line => line.Trim().Equals(recipient, StringComparison.OrdinalIgnoreCase))
                && QueueArrivalMatches(block, events.First(e => e.Queue == queueId).Time))
                return new(recipient, "В очереди", "Текущий вывод postqueue содержит queue ID и получателя. " +
                    historical?.Explanation, queued with { Raw = block, Sources = ["postqueue -p"] });
        }
        return historical ?? new(recipient, "Дальнейший результат неизвестен",
            "Нет подтверждения конечной доставки. Проверьте архивы или следующий сервер.", relevant.FirstOrDefault());
    }

    public static bool IsQueueTransition(LogEvent entry) => entry.NextQueue.Length > 0 && entry.NextQueue != entry.Queue &&
        (entry.Component.Contains("amavis", StringComparison.OrdinalIgnoreCase) || IsLocalRelay(entry.Raw));

    private static bool IsLocalRelay(string line) => Regex.IsMatch(line,
        @"\brelay=(?:localhost[\[,:]|[^ ,]*\[(?:127\.|::1\]|0:0:0:0:0:0:0:1\]))",
        RegexOptions.IgnoreCase);

    private static bool QueueArrivalMatches(string block, DateTimeOffset first)
    {
        var date = Regex.Match(block, @"^[A-Za-z0-9]+[*!#]?\s+\d+\s+\w{3}\s+(?<arrival>\w{3}\s+\d{1,2}\s+\d{2}:\d{2}:\d{2})");
        if (!date.Success) return false;
        var normalized = Regex.Replace(date.Groups["arrival"].Value, @"\s+", " ");
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var year in new[] { first.Year - 1, first.Year, first.Year + 1 })
            if (DateTime.TryParseExact($"{year} {normalized}", "yyyy MMM d HH:mm:ss", culture,
                System.Globalization.DateTimeStyles.None, out var arrival) &&
                first.DateTime - arrival >= TimeSpan.FromMinutes(-2) && first.DateTime - arrival <= TimeSpan.FromHours(2))
                return true;
        return false;
    }

    private static string Reason(string line)
    {
        if (line.Contains("undecipherable")) return "Фильтр не расшифровал содержимое. Причина требует проверки.";
        if (line.Contains("banned")) return "Фильтр отметил запрещённое содержимое. Сверьте имя вложения и правило.";
        if (line.Contains("passed spammy")) return "Passed SPAMMY означает, что фильтр пропустил письмо.";
        if (line.Contains("blocked spam") || line.Contains("hits:")) return "Сверьте оценку спама и порог политики.";
        if (line.Contains("quota") || line.Contains("mailbox full")) return "Проверьте квоту ящика.";
        if (line.Contains("user unknown") || line.Contains("unknown recipient")) return "Проверьте адрес и наличие ящика.";
        if (line.Contains("name service") || line.Contains("host not found") || line.Contains(" dns") ||
            line.Contains(" mx ") || line.Contains(" ptr")) return "Проверьте DNS, MX и PTR, указанные в ответе.";
        if (line.Contains("connection refused")) return "Удалённый узел отказал в TCP-подключении. Проверьте службу и порт.";
        if (line.Contains("timed out") || line.Contains("timeout")) return "Истекло время ожидания. Проверьте доступность указанного узла.";
        if (line.Contains("policy")) return "Проверьте правило политики, указанное в SMTP-ответе.";
        return "";
    }

    public static string DescribeLog(LogEvent entry)
    {
        var line = entry.Raw;
        if (IsQueueTransition(entry) || IsLocalRelay(line) &&
            line.Contains("status=sent", StringComparison.OrdinalIgnoreCase))
            return "Промежуточный этап: передача фильтру или повторная постановка в очередь. " + Reason(line.ToLowerInvariant());
        if (line.Contains("invalid message sequence number", StringComparison.OrdinalIgnoreCase))
            return "IMAP отклонил команду. Возможны устаревший порядковый номер или параллельное изменение папки.";
        var operation = Regex.Match(line, @"\b(LOGIN|SELECT|SEARCH|FETCH|COPY|STORE|EXPUNGE|LOGOUT)\b",
            RegexOptions.IgnoreCase);
        if (operation.Success && line.Contains("imap", StringComparison.OrdinalIgnoreCase))
            return "Запись команды IMAP " + operation.Value.ToUpperInvariant() + ". Сверьте результат по строке журнала.";
        if (line.Contains("slow sql", StringComparison.OrdinalIgnoreCase)) return "Записана медленная операция SQL.";
        if (line.Contains("failed lock", StringComparison.OrdinalIgnoreCase)) return "Зафиксирован сбой блокировки.";
        return Reason(line.ToLowerInvariant());
    }
}
