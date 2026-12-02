using System.ComponentModel;
using System.Text.RegularExpressions;

namespace RdpShadowManager;

internal sealed class CredentialDiagnostic
{
    public string Stage { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Code { get; set; }
}

internal static class CredentialDiagnostics
{
    internal static string Title(string stage) => stage switch
    {
        "target" => "проверка цели",
        "launch" => "удалённый запуск",
        "context" => "запуск в пользовательском контексте",
        "identity" => "проверка фактического SID и сеанса",
        "enumerate" => "перечисление записей",
        "delete" => "удаление",
        "verify" => "проверка результата",
        "confirm" => "подтверждение выбора",
        "final" => "итог",
        _ => "получение отчёта"
    };

    // Do not log stdout, stderr, request JSON or native credential objects.
    // The remote helper supplies only operation messages, identity metadata and error codes.
    internal static string SafeMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        // Keep native/transport descriptions, but remove common authentication data formats.
        var text = Regex.Replace(message, @"(?im)(?:password|passwd|пароль|token|токен|authorization|credentialblob|securestring|secret)\s*[:=]\s*[^\r\n]*", "[скрыто]");
        text = Regex.Replace(text, @"(?i)\b(https?://)[^/@\s]+:[^/@\s]+@", "$1[скрыто]@");
        text = Regex.Replace(text, @"(?i)\b(Basic|Bearer)\s+[A-Za-z0-9._+/=-]+", "[скрыто]");
        return text.Length <= 2000 ? text : text[..2000] + "…";
    }

    internal static IEnumerable<CredentialDiagnostic> ExceptionDetails(string stage, Exception exception)
    {
        for (Exception? error = exception; error is not null; error = error.InnerException)
            yield return new() {
                Stage = stage,
                Detail = $"{error.GetType().Name}: {SafeMessage(error.Message)}",
                Code = error is Win32Exception win32 ? win32.NativeErrorCode : error.HResult
            };
    }
}
