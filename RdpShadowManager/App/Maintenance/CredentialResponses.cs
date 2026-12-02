using RdpShadowManager.Core;

namespace RdpShadowManager;

internal static class CredentialResponses
{
    internal static string[] Envelope(MaintenanceRequest request, MaintenanceResult result, int exit, string stderr)
    {
        List<string> issues = [];
        if (result.Code != exit) issues.Add($"Коды не совпали: помощник={result.Code}, процесс={exit}.");
        if (!result.Completed) issues.Add("Completed=false: помощник не подтвердил завершение.");
        if (result.OperationId != request.OperationId) issues.Add("OperationId не совпал.");
        int errors = PowerShellDiagnostics.Analyze(stderr).Errors.Length;
        if (errors > 0) issues.Add($"stderr содержит ошибки или нераспознанный вывод: {errors}; см. диагностику транспорта.");
        return issues.ToArray();
    }
    private static IEnumerable<string> Context(MaintenanceRequest request, MaintenanceResult result)
    {
        if (!result.Verified) yield return "Verified=false: помощник не подтвердил контекст/результат.";
        if (result.SessionId != request.SessionId) yield return $"ID сеанса не совпал: ожидался {request.SessionId}, получен {result.SessionId}.";
        if (!string.Equals(result.User, request.Domain + "\\" + request.User, StringComparison.OrdinalIgnoreCase))
            yield return "Пользователь не совпал с выбранным сеансом.";
        if (string.IsNullOrWhiteSpace(result.Sid)) yield return "SID отсутствует.";
        else if (request.Sid.Length > 0 && result.Sid != request.Sid) yield return "SID не совпал с закреплённым.";
        if (string.IsNullOrWhiteSpace(result.MachineId)) yield return "MachineId отсутствует.";
        else if (result.MachineId == request.LocalMachineId) yield return "MachineId указывает на локальный компьютер.";
        else if (request.MachineId.Length > 0 && result.MachineId != request.MachineId) yield return "MachineId не совпал с закреплённым.";
        if (string.IsNullOrWhiteSpace(result.CredentialLogon)) yield return "Идентификатор пользовательского входа отсутствует.";
        else if (request.CredentialLogon is not null && result.CredentialLogon != request.CredentialLogon)
            yield return "Идентификатор пользовательского входа не совпал с закреплённым.";
    }
    internal static string[] Inspect(MaintenanceRequest request, MaintenanceResult result, int exit, string stderr)
    {
        var issues = Envelope(request, result, exit, stderr).Concat(Context(request, result)).ToList();
        if (exit != 0 || result.Code != 0) issues.Add($"Неуспешный код перечисления: помощник={result.Code}, процесс={exit}.");
        if (result.Failed != 0 || result.Errors.Length > 0 || result.Conflicts.Length > 0 || result.CredentialDiagnostics?.Any(d => d.Code != 0) == true)
            issues.Add($"Ошибки помощника: Failed={result.Failed}; Errors={result.Errors.Length}; Conflicts={result.Conflicts.Length}; diagnosticErrors={result.CredentialDiagnostics?.Count(d => d.Code != 0) ?? 0}.");
        if (result.CredentialEntries is null) issues.Add("Структурированный список CredentialEntries отсутствует.");
        return issues.ToArray();
    }
    internal static string[] Delete(MaintenanceRequest request, MaintenanceResult result, int exit, string stderr)
    {
        var issues = Envelope(request, result, exit, stderr).Concat(Context(request, result)).ToList();
        if (request.CredentialSelection is not { Length: > 0 } selection || result.Success < 0 || result.Failed < 0
            || (long)result.Success + result.Failed != selection.Length)
            issues.Add("Счётчики удаления не соответствуют подтверждённому выбору.");
        if (exit != (result.Failed == 0 ? 0 : 1)) issues.Add("Код удаления не соответствует числу ошибок.");
        if (result.Failed == 0 && (result.Errors.Length > 0 || result.Conflicts.Length > 0 || result.CredentialDiagnostics?.Any(d => d.Code != 0) == true))
            issues.Add("Заявлен успех при наличии ошибок или конфликтов.");
        return issues.ToArray();
    }
}
