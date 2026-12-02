using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using RdpShadowManager.Core;

namespace RdpShadowManager;
internal sealed record MaintenanceRequest(string Action, string Computer, string LocalMachineId, int SessionId,
    string User, string Domain, string Sid = "", string MachineId = "", string[]? Versions = null,
    bool CloseOutlook = false, string BackupId = "", string OperationId = "", string[]? ClientIPv4 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialLogon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CredentialEntry[]? CredentialSelection = null);
internal sealed record CredentialEntry(string Name, uint Type, string Stamp);
internal sealed class MaintenanceResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CredentialLogon { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CredentialEntry[]? CredentialEntries { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CredentialDiagnostic[]? CredentialDiagnostics { get; set; }
    public SystemInfoData? SystemInfo { get; set; }
    public string OutlookDetectionError { get; set; } = "";
    public bool Completed { get; set; }
    public bool Verified { get; set; }
    public string Windows { get; set; } = "";
    public string WindowsVersion { get; set; } = "";
    public string RdpIPv4 { get; set; } = "";
    public string PrimaryIPv4 { get; set; } = "";
    public string[] Addresses { get; set; } = [];
    public string[] Office { get; set; } = [];
    public bool OfficeKnown { get; set; }
    public int Code { get; set; } = 1;
    public string Computer { get; set; } = "";
    public string User { get; set; } = "";
    public string Sid { get; set; } = "";
    public int SessionId { get; set; }
    public string MachineId { get; set; } = "";
    public string[] Versions { get; set; } = [];
    public BackupChoice[] Backups { get; set; } = [];
    public JsonElement[] Conflicts { get; set; } = [];
    public JsonElement[] Changed { get; set; } = [];
    public string[] Errors { get; set; } = [];
    public int Success { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public string BackupPath { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string Message { get; set; } = "";
    public string Report() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
internal sealed class BackupChoice
{
    public string Id { get; set; } = "";
    public string Time { get; set; } = "";
    public string[] Versions { get; set; } = [];
    public string Path { get; set; } = "";
    public override string ToString() => $"{Time} | Office {string.Join(", ", Versions)} | {Id}";
}
internal static class MaintenanceClient
{
    public static string LocalMachineId()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string ?? throw new InvalidOperationException("Не удалось прочитать локальный MachineGuid. Обслуживание заблокировано.");
    }
    internal static ProcessStartInfo HiddenPowerShellStart(string executable) => new(executable)
    {
        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
        RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
    };
    public static async Task<(MaintenanceResult Result, int ExitCode, string StandardError)> Run(MaintenanceRequest request, CancellationToken cancellation = default, Action<string>? launchProgress = null, Action? requestDispatched = null)
    {
        Connection.ValidateHost(request.Computer);
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("RdpShadowManager.Maintenance.RemoteMaintenance.ps1")
            ?? throw new InvalidOperationException("Удалённый помощник отсутствует в сборке.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        var source = await reader.ReadToEndAsync();
        bool credentials = request.Action is "CredentialsInspect" or "CredentialsDelete";
        if (credentials)
        {
            using var native = Assembly.GetExecutingAssembly().GetManifestResourceStream("RdpShadowManager.Maintenance.OutlookCredentials.Native.cs")
                ?? throw new InvalidOperationException("Помощник очистки отсутствует в сборке.");
            using var nativeReader = new StreamReader(native, Encoding.UTF8);
            source = source.Replace("__RSM_CREDENTIAL_NATIVE__", Convert.ToBase64String(Encoding.UTF8.GetBytes(await nativeReader.ReadToEndAsync())));
        }
        var helper = Convert.ToBase64String(Encoding.UTF8.GetBytes(source));
        var input = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
        // Both substituted strings are Base64 only. User strings never become PowerShell source.
        var wrapper = $$"""
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
            $r=$null
            try {
                $json=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{input}}'))
                $r=$json | ConvertFrom-Json
                $code=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{helper}}'))
                $options=New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 120000 -CancelTimeout 5000
                $output=Invoke-Command -ComputerName $r.Computer -SessionOption $options -ScriptBlock ([ScriptBlock]::Create($code)) -ArgumentList $json -ErrorAction Stop
                $data=[string]$output
                $parsed=$data | ConvertFrom-Json -ErrorAction Stop
                [Console]::Out.Write($data)
                exit ([int]$parsed.Code)
            } catch {
                if ($null -ne $r -and $r.Action -in @('CredentialsInspect','CredentialsDelete')) {
                    $details=@(for ($ex=$_.Exception; $null -ne $ex; $ex=$ex.InnerException) {
                        $nativeCode=if ($ex -is [ComponentModel.Win32Exception]) { $ex.NativeErrorCode } elseif ($ex -is [System.Management.Automation.Remoting.PSRemotingTransportException]) { $ex.ErrorCode } else { $ex.HResult }
                        @{ Stage='launch'; Code=$nativeCode; Detail=$ex.GetType().Name + ': ' + $ex.Message }
                    })
                    $failure=@{ Code=1; OperationId=$r.OperationId; CredentialDiagnostics=$details; Failed=1 }
                } else {
                    $failure=@{ Code=1; Message=$_.Exception.Message; Errors=@($_.ToString()); Failed=1 }
                }
                [Console]::Out.Write(($failure | ConvertTo-Json -Compress -Depth 5))
                exit 1
            }
            """;
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Windows PowerShell не найден. Нужен PowerShell 5.1 и настроенный WinRM.");
        var start = HiddenPowerShellStart(executable); /* hidden, redirected process */

        // Only this short bootstrap is on the command line; helper source is streamed as data.
        var bootstrap = "& ([ScriptBlock]::Create([Console]::In.ReadToEnd()))";
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrap)) }) start.ArgumentList.Add(a);
        start.RedirectStandardInput = true;
        launchProgress?.Invoke("Запуск скрытого Windows PowerShell для WinRM.");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить транспорт WinRM.");
        launchProgress?.Invoke($"Транспорт запущен, PID {process.Id}.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(request.Action == "SystemInfo" ? 60 : request.Action is "ComputerInfo" or "ConnectionInfo" ? 30 : 150));
        try
        {
            await process.StandardInput.WriteLineAsync(wrapper.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            requestDispatched?.Invoke();
            await process.WaitForExitAsync(deadline.Token);
            launchProgress?.Invoke($"Транспорт завершён, код {process.ExitCode}.");
            var output = await outputTask;
            var errors = await errorTask;
            var result = JsonSerializer.Deserialize<MaintenanceResult>(output.TrimStart('\uFEFF'))
                ?? throw new InvalidOperationException("WinRM вернул пустой отчёт.");
            if (result.Code != process.ExitCode) throw new InvalidOperationException("Код завершения не совпадает с отчётом помощника.");
            return (result, process.ExitCode, errors);
        }
        catch (OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            if (credentials) throw new TimeoutException("Тайм-аут WinRM. Ответ помощника не получен.");
            throw new TimeoutException($"Тайм-аут WinRM. Результат удалённой операции неизвестен; не считайте её успешной. ID: {request.OperationId}. Проверьте резервные копии на целевом ПК в %ProgramData%\\RdpShadowManager\\Backups. Удалённый помощник имеет собственный лимит времени и блокировку повторного запуска.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await Task.WhenAll(outputTask, errorTask);
        }
    }
}

