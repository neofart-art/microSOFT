using RdpShadowManager.Core;

namespace RdpShadowManager;

internal sealed partial class MainForm
{
    private readonly Button clearOutlookPasswords = new()
    {
        Text = "Очистить сохранённые пароли", AutoSize = true, Enabled = false
    };
    private readonly Label credentialTarget = new() { AutoSize = true, UseMnemonic = false };
    private readonly Label credentialStatus = new() { AutoSize = true, UseMnemonic = false };
    private string credentialStatusTarget = "";
    private bool credentialResultUnknown;

    private GroupBox BuildOutlookCredentials()
    {
        var group = new GroupBox
        {
            Text = "Сохранённые данные входа Outlook", AutoSize = true, Dock = DockStyle.Fill, Padding = new(8)
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2 };
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        layout.ColumnStyles.Add(new(SizeType.Percent,100));
        layout.Controls.Add(clearOutlookPasswords,0,0);
        layout.Controls.Add(credentialTarget,1,0);
        layout.Controls.Add(credentialStatus,1,1);
        layout.SizeChanged += (_,_) => credentialTarget.MaximumSize = credentialStatus.MaximumSize =
            new(Math.Max(100,layout.ClientSize.Width-clearOutlookPasswords.Width-24),0);
        group.Controls.Add(layout);
        clearOutlookPasswords.Click += async (_,_) => await ClearOutlookCredentials();
        return group;
    }

    private void UpdateCredentialTarget()
    {
        clearOutlookPasswords.Enabled = !busy && !credentialResultUnknown && Selected?.CanConnect == true;
        credentialTarget.Text = Selected is {} row
            ? $"Компьютер: {host.Text}\nПользователь: {row.Domain}\\{row.User}   ID сеанса: {row.Id}"
            : "Выберите активный сеанс.";
        if (credentialStatusTarget != CurrentServiceTarget) credentialStatus.Text = "";
    }

    private void CredentialStatus(string text, Color color)
    {
        credentialStatusTarget = CurrentServiceTarget;
        credentialStatus.ForeColor = color;
        credentialStatus.Text = text;
    }

    private CredentialEntry[]? ConfirmCredentialSelection(CredentialEntry[] entries)
    {
        using var dialog = new Form
        {
            Text = "Очистка сохранённых данных входа Outlook", StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, ClientSize = new(650,330)
        };
        using var list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, HorizontalScrollbar = true };
        foreach (var item in entries)
            list.Items.Add($"{item.Name} · {(item.Type == 1 ? "Общие" : "Windows")}", true);
        using var ok = new Button { Text = "Удалить выбранные", AutoSize = true, DialogResult = DialogResult.OK };
        using var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        list.ItemCheck += (_,e) => ok.Enabled = list.CheckedItems.Count
            + (e.NewValue == CheckState.Checked ? 1 : 0) - (e.CurrentValue == CheckState.Checked ? 1 : 0) > 0;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel,ok]);
        dialog.Controls.Add(list);
        dialog.Controls.Add(buttons);
        dialog.Controls.Add(new Label {
            Dock = DockStyle.Top, AutoSize = true, Text = credentialTarget.Text +
                "\nOutlook может повторно запросить пароль. Снимите отметки с записей, которые нужно сохранить."
        });
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK
            ? list.CheckedIndices.Cast<int>().Select(i => entries[i]).ToArray() : null;
    }

    private async Task ClearOutlookCredentials(
        Func<MaintenanceRequest, Action<string>, Action?, Task<(MaintenanceResult, int, string)>>? smokeTransport = null,
        Func<CredentialEntry[], CredentialEntry[]?>? smokeSelection = null)
    {
        string operationId = Guid.NewGuid().ToString();
        var selected = Selected;
        string computer = "(адрес не проверен)";
        string stage = "target";
        string expectedSid = "(ожидается подтверждение WinRM)";
        string user = selected is null ? "(не выбран)" : $"{selected.Domain}\\{selected.User}";
        void Record(string point, string detail, int code = 0) => Trace(
            $"Outlook / {operationId} / {CredentialDiagnostics.Title(point)}", computer,
            $"Пользователь={user}; ID сеанса={selected?.Id}; ожидаемый SID={expectedSid}; {CredentialDiagnostics.SafeMessage(detail)}", code);

        // Record even invalid targets and refusals before creating the PowerShell process.
        try { computer = Connection.ValidateHost(host.Text); }
        catch (Exception ex)
        {
            Record(stage,"Попытка очистки.");
            foreach (var error in CredentialDiagnostics.ExceptionDetails(stage,ex)) Record(stage,error.Detail,error.Code);
            Finish("Не удалось удалить сохранённые данные входа",Color.Firebrick,true);
            return;
        }
        Record(stage,"Попытка очистки.");
        if (busy || credentialResultUnknown || selected is not { CanConnect: true })
        {
            Record(stage,"Нет активного сеанса, уже выполняется операция или предыдущий результат не подтверждён.");
            Finish("Не удалось удалить сохранённые данные входа",Color.Firebrick,true);
            return;
        }

        busy = servicing = true;
        host.Enabled = grid.Enabled = refresh.Enabled = consent.Enabled = noConsent.Enabled = timeout.Enabled = elevate.Enabled = false;
        UpdateConnect();
        bool dispatched = false;
        try
        {
            var request = new MaintenanceRequest("CredentialsInspect", computer,
                MaintenanceClient.LocalMachineId(), selected.Id, selected.User, selected.Domain, OperationId: operationId);
            CredentialStatus("Проверка выбранного сеанса и поиск записей…", SystemColors.ControlText);
            var (inspection, code, stderr) = await Invoke(request);
            stage = "verify";
            var inspectionIssues = CredentialResponses.Inspect(request, inspection, code, stderr);
            if (inspectionIssues.Length > 0)
                throw new InvalidOperationException("Предварительная проверка отклонена: " + string.Join(" ", inspectionIssues));
            expectedSid = inspection.Sid;
            Record("identity","SID и интерактивный вход закреплены для удаления.");
            if (inspection.CredentialEntries.Length == 0)
            {
                Finish("Подходящие сохранённые данные входа не найдены",SystemColors.ControlText);
                return;
            }

            stage = "confirm";
            Record(stage,$"Найдено записей: {inspection.CredentialEntries.Length}.");
            var selection = smokeSelection is null ? ConfirmCredentialSelection(inspection.CredentialEntries) : smokeSelection(inspection.CredentialEntries);
            if (selection is not { Length: > 0 })
            {
                Finish("Очистка отменена.",SystemColors.ControlText);
                return;
            }

            Record(stage,$"Подтверждено записей: {selection.Length}.");
            CredentialStatus("Удаление и проверка выбранных записей…",SystemColors.ControlText);
            request = request with { Action = "CredentialsDelete", Sid = inspection.Sid, MachineId = inspection.MachineId,
                CredentialLogon = inspection.CredentialLogon, CredentialSelection = selection };
            var (result, deleteCode, deleteError) = await Invoke(request, () => dispatched = true);
            stage = "verify";
            var envelopeIssues = CredentialResponses.Envelope(request, result, deleteCode, deleteError);
            if (envelopeIssues.Length > 0)
                throw new InvalidOperationException("Отчёт удаления отклонён: " + string.Join(" ", envelopeIssues));
            if (!result.Verified && deleteCode == 1)
            {
                dispatched = false;
                throw new InvalidOperationException("Помощник остановился до начала удаления.");
            }
            var deletionIssues = CredentialResponses.Delete(request, result, deleteCode, deleteError);
            if (deletionIssues.Length > 0)
                throw new InvalidOperationException("Проверка результата удаления отклонена: " + string.Join(" ", deletionIssues));

            if (result.Failed == 0)
                Finish($"Сохранённые данные входа удалены. Удалено записей: {result.Success}",Color.ForestGreen);
            else if (result.Success > 0)
                Finish($"Удалено {result.Success} записей, не удалось удалить {result.Failed}",Color.DarkOrange,true);
            else
                Finish("Не удалось удалить сохранённые данные входа",Color.Firebrick,true);
        }
        catch (Exception ex)
        {
            foreach (var error in CredentialDiagnostics.ExceptionDetails(stage,ex)) Record(stage,error.Detail,error.Code);
            credentialResultUnknown = dispatched;
            Finish(dispatched ? "Результат удаления не подтверждён"
                : "Не удалось удалить сохранённые данные входа", dispatched ? Color.DarkOrange : Color.Firebrick,true);
        }
        finally
        {
            busy = servicing = false;
            host.Enabled = grid.Enabled = refresh.Enabled = consent.Enabled = noConsent.Enabled = timeout.Enabled = true;
            elevate.Enabled = !isElevated;
            UpdateConnect();
        }

        async Task<(MaintenanceResult, int, string)> Invoke(MaintenanceRequest request, Action? onDispatch = null)
        {
            stage = "launch";
            Record(stage,$"Запрос {request.Action}.");
            Action<string> progress = detail => Record("launch",detail);
            var (result, exit, stderr) = await (smokeTransport is null
                ? MaintenanceClient.Run(request, launchProgress: progress, requestDispatched: onDispatch)
                : smokeTransport(request, progress, onDispatch));
            Record("launch",$"Код завершения помощника={result.Code}; код процесса={exit}.");
            if (result.OperationId == operationId && result.CredentialDiagnostics is { } entries)
            {
                string? failureStage = null;
                foreach (var diagnostic in entries)
                {
                    stage = diagnostic.Stage;
                    Record(stage,diagnostic.Detail,diagnostic.Code);
                    if (diagnostic.Code != 0) failureStage = stage;
                }
                if (failureStage is not null && !result.Verified) stage = failureStage;
            }
            var streams = PowerShellDiagnostics.Analyze(stderr);
            if (streams.ServiceMessages.Length > 0 || streams.Errors.Length > 0)
                Record("launch",$"stderr: служебных сообщений={streams.ServiceMessages.Length}; ошибок/нераспознанных={streams.Errors.Length}.");
            foreach (var message in streams.ServiceMessages) Record("launch","PowerShell / служебный: " + CredentialDiagnostics.StreamMessage(message));
            foreach (var message in streams.Errors) Record("launch","PowerShell / ошибка: " + CredentialDiagnostics.StreamMessage(message));
            return (result,exit,stderr);
        }

        void Finish(string message, Color color, bool failure = false)
        {
            Record("final",failure ? $"{message}. Этап остановки: {CredentialDiagnostics.Title(stage)}." : message);
            CredentialStatus(failure ? $"{message}\nЭтап: {CredentialDiagnostics.Title(stage)}. Откройте диагностику." : message,color);
        }
    }
}
