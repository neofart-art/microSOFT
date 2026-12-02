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

    private async Task ClearOutlookCredentials()
    {
        if (busy || credentialResultUnknown || Selected is not { CanConnect: true } selected) return;
        busy = servicing = true;
        host.Enabled = grid.Enabled = refresh.Enabled = consent.Enabled = noConsent.Enabled = timeout.Enabled = elevate.Enabled = false;
        UpdateConnect();
        bool sent = false;
        try
        {
            var request = new MaintenanceRequest("CredentialsInspect", Connection.ValidateHost(host.Text),
                MaintenanceClient.LocalMachineId(), selected.Id, selected.User, selected.Domain,
                OperationId: Guid.NewGuid().ToString());
            CredentialStatus("Проверка выбранного сеанса и поиск записей…", SystemColors.ControlText);
            var (inspection, code, stderr) = await MaintenanceClient.Run(request);
            if (code != 0 || !inspection.Completed || !inspection.Verified || !string.IsNullOrWhiteSpace(stderr)
                || inspection.SessionId != request.SessionId || inspection.OperationId != request.OperationId
                || !string.Equals(inspection.User,$"{selected.Domain}\\{selected.User}",StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(inspection.MachineId) || string.IsNullOrEmpty(inspection.Sid)
                || string.IsNullOrEmpty(inspection.CredentialLogon) || inspection.CredentialEntries is null)
                throw new InvalidOperationException();
            if (inspection.CredentialEntries.Length == 0)
            {
                CredentialStatus("Подходящие сохранённые данные входа не найдены",SystemColors.ControlText);
                return;
            }

            var selection = ConfirmCredentialSelection(inspection.CredentialEntries);
            if (selection is not { Length: > 0 })
            {
                CredentialStatus("Очистка отменена.",SystemColors.ControlText);
                return;
            }
            CredentialStatus("Удаление и проверка выбранных записей…",SystemColors.ControlText);
            request = request with { Action = "CredentialsDelete", Sid = inspection.Sid, MachineId = inspection.MachineId,
                CredentialLogon = inspection.CredentialLogon, CredentialSelection = selection,
                OperationId = Guid.NewGuid().ToString() };
            sent = true;
            var (result, deleteCode, deleteError) = await MaintenanceClient.Run(request);
            if (!result.Completed || result.OperationId != request.OperationId || !string.IsNullOrWhiteSpace(deleteError))
                throw new InvalidOperationException();
            if (!result.Verified && deleteCode == 1)
            {
                sent = false;
                throw new InvalidOperationException();
            }
            if (!result.Verified || result.SessionId != request.SessionId || result.Sid != request.Sid || result.MachineId != request.MachineId
                || result.CredentialLogon != request.CredentialLogon || result.Success < 0 || result.Failed < 0
                || (long)result.Success+result.Failed != selection.Length || deleteCode != (result.Failed == 0 ? 0 : 1))
                throw new InvalidOperationException();
            if (result.Failed == 0)
                CredentialStatus($"Сохранённые данные входа удалены. Удалено записей: {result.Success}",Color.ForestGreen);
            else if (result.Success > 0)
                CredentialStatus($"Удалено {result.Success} записей, не удалось удалить {result.Failed}",Color.DarkOrange);
            else
                CredentialStatus("Не удалось удалить сохранённые данные входа",Color.Firebrick);
        }
        catch
        {
            credentialResultUnknown = sent;
            CredentialStatus(sent ? "Результат удаления не подтверждён"
                : "Не удалось удалить сохранённые данные входа\nКонтекст или доступ к хранилищу выбранного сеанса не подтверждён.", sent ? Color.DarkOrange : Color.Firebrick);
            if (!sent) infoTips.SetToolTip(credentialStatus,"Проверьте доступ WinRM и контекст выбранного активного сеанса.");
        }
        finally
        {
            busy = servicing = false;
            host.Enabled = grid.Enabled = refresh.Enabled = consent.Enabled = noConsent.Enabled = timeout.Enabled = true;
            elevate.Enabled = !isElevated;
            UpdateConnect();
        }
    }
}
