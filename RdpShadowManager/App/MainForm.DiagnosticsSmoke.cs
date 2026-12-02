using RdpShadowManager.Core;

namespace RdpShadowManager;

internal sealed partial class MainForm
{
    internal static async Task CheckDiagnostics(string output)
    {
        using var form = new MainForm();
        form.Show();

        static void Check(bool success, string detail)
        {
            if (!success) throw new InvalidOperationException(detail);
        }

        var log = form.OpenDiagnostics();
        var view = log.Controls.OfType<TextBox>().Single();
        Check(view.ReadOnly && !view.WordWrap && view.ScrollBars == ScrollBars.Both, "Diagnostic edit control flags");
        log.WindowState = FormWindowState.Minimized;
        Check(ReferenceEquals(log,form.OpenDiagnostics()) && log.WindowState == FormWindowState.Normal, "Diagnostic window activation");
        form.Trace("Проверка", "fixture", "Первая запись");
        Check(log.Journal.Contains("Первая запись"), "New entry missing from open window");
        var follow = log.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<CheckBox>().Single();
        follow.Checked = false;
        view.Select(1,3);
        form.Trace("Проверка", "fixture", "Вторая запись");
        Check(view.SelectionStart == 1 && view.SelectionLength == 3 && log.Journal.Contains("Вторая запись"), "Live insertion lost selection");
        log.CopyAll();
        Check(Clipboard.GetText() == log.Journal, "Clipboard does not contain complete journal");
        string path = Path.Combine(output,"diagnostics-smoke.txt");
        log.Save(path);
        string previous = log.Journal;
        Check(File.ReadAllText(path) == previous, "Saved file differs from journal");
        log.Close();
        form.Trace("Проверка", "fixture", "Запись при закрытом окне");
        log = form.OpenDiagnostics();
        Check(log.Journal.StartsWith(previous) && log.Journal.Contains("Запись при закрытом окне"), "Journal lost after reopen");

        form.host.Text = "invalid host";
        await form.ClearOutlookCredentials();
        Check(log.Journal.Contains("Попытка очистки") && log.Journal.Contains("ArgumentException"), "Missing failure before transport");
        form.host.Text = "fixture.invalid";
        form.grid.DataSource = new[] { new Session(41,"employee","FIXTURE","rdp",0) };
        form.grid.CurrentCell = form.grid.Rows[0].Cells[0];
        foreach (var stage in new[] {"target","launch","context","identity","enumerate","delete","verify"})
        {
            string id = "";
            await form.ClearOutlookCredentials((request,trace,dispatch) =>
            {
                id = request.OperationId;
                Check(log.Journal.Contains(id) && log.Journal.Contains("ID сеанса=41"), "Attempt not logged before transport");
                return Task.FromResult((new MaintenanceResult {
                    OperationId=id, Code=1, Completed=true,
                    CredentialDiagnostics=[new() {
                        Stage=stage, Code=5, Detail="NativeFailure; password=fixture-only-value"
                    }]
                },1,""));
            });
            Check(log.Journal.Contains($"{id} / {CredentialDiagnostics.Title(stage)}") &&
                log.Journal.Contains($"{id} / итог") && !log.Journal.Contains("fixture-only-value"), "Missing or unsafe stage diagnostics");
        }
        await form.ClearOutlookCredentials((request,trace,dispatch) =>
            throw new TimeoutException("Тайм-аут WinRM", new System.ComponentModel.Win32Exception(1460)));
        Check(log.Journal.Contains("TimeoutException") && log.Journal.Contains("Win32Exception") &&
            log.Journal.Contains("код=1460"), "Missing timeout or inner/native error");
        log.Close();
        form.Close();
        await CheckCredentialResponses();
    }
}
