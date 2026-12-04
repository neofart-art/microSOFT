using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace ZimbraInspector;

public static partial class Mail
{
    public static MimeMessage Parse(byte[] data)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var buffer = new MemoryStream(data);
        var options = ParserOptions.Default.Clone();
        options.CharsetEncoding = Encoding.GetEncoding(1251);
        return MimeMessage.Load(options, buffer);
    }

    public static string Show(MimeMessage message)
    {
        var text = new StringBuilder();
        foreach (var header in message.Headers)
            text.AppendLine(header.Field + ": " + header.Value);
        text.AppendLine().AppendLine(message.TextBody ??
            (message.HtmlBody is null ? "" : "Письмо содержит только HTML. Ниже показан исходный текст HTML.\n\n" + message.HtmlBody));
        text.AppendLine().AppendLine("Вложения");
        foreach (var attachment in message.Attachments)
            text.AppendLine(AttachmentName(attachment));
        return text.ToString();
    }

    public static string AttachmentName(MimeEntity attachment) =>
        attachment is MimePart part ? part.FileName ?? "Вложение" : "Вложенное письмо.eml";

    public static string Query(string id, string subject, string sender, bool includeMessageId = true, bool allowPeriodOnly = false, bool headerSender = false)
    {
        if (subject.Length > 200 || subject.Any(char.IsControl)) throw new ArgumentException("Недопустимая тема.");
        static string Phrase(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var parts = new List<string> { "in:anywhere" };
        if (id.Length > 0 && includeMessageId) parts.Add("#Message-ID:" + Phrase("<" + Transport.MessageId(id) + ">"));
        if (subject.Length > 0) parts.Add("subject:" + Phrase(subject));
        if (sender.Length > 0) parts.Add((headerSender ? "from:" : "envfrom:") + Phrase(Transport.Address(sender)));
        if (parts.Count == 1 && includeMessageId && !allowPeriodOnly) throw new ArgumentException("Укажите Message-ID, тему или отправителя.");
        return string.Join(" ", parts);
    }

    public static string PeriodFilter(DateTimeOffset start, DateTimeOffset end)
    {
        // Zimbra's numeric "after" advances the lower boundary by one second.
        return FormattableString.Invariant($" after:{start.ToUnixTimeMilliseconds() - 1000} before:{end.ToUnixTimeMilliseconds() + 1}");
    }

    public static string Anonymize(string value)
    {
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return Regex.Replace(value, @"[A-Za-z0-9._+%-]+@[A-Za-z0-9.-]+|(?<!\w)(?:\d{1,3}\.){3}\d{1,3}(?!\w)|(?<![\w:])(?:[0-9A-Fa-f]{0,4}:){2,}[0-9A-Fa-f:.]+", match =>
        {
            if (!match.Value.Contains('@') && !System.Net.IPAddress.TryParse(match.Value, out _)) return match.Value;
            if (!replacements.TryGetValue(match.Value, out var replacement))
                replacements[match.Value] = replacement = (match.Value.Contains('@') ? "email-" : "ip-") + (replacements.Count + 1);
            return replacement;
        });
    }
}
