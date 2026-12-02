using RdpShadowManager.Core;

namespace RdpShadowManager;
internal sealed partial class MainForm
{
    internal static async Task CheckCredentialResponses()
    {
        const string service = "#< CLIXML\r\n<Objs xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"progress\"><S N=\"StatusDescription\">Preparing modules for first use.</S></Obj></Objs>";
        const string error = "#< CLIXML\r\n<Objs><S S=\"Error\">Access denied; password=fixture-secret</S></Objs>";
        static void Check(bool success, string detail) { if (!success) throw new InvalidOperationException(detail); }
        var entries = Enumerable.Range(1, 4).Select(i => new CredentialEntry($"MicrosoftOffice16_Data:SSPI:fixture{i}@example.invalid", 1, i.ToString())).ToArray();
        MaintenanceResult Reply(MaintenanceRequest r) => new() {
            Code=0, Completed=true, Verified=true, OperationId=r.OperationId, User=r.Domain+"\\"+r.User, SessionId=r.SessionId,
            Sid="S-1-5-21-1-2-3-1001", MachineId="REMOTE-MACHINE", CredentialLogon="fixture-logon", CredentialEntries=entries
        };
        var request = new MaintenanceRequest("CredentialsInspect","fixture.invalid","LOCAL-MACHINE",41,"employee","FIXTURE",OperationId:Guid.NewGuid().ToString());
        Check(CredentialResponses.Inspect(request,Reply(request),0,service).Length == 0, "4 entries + valid context + service stderr must pass");
        var recovered=Reply(request);
        recovered.CredentialDiagnostics=[new() { Stage="context", Code=5, Detail="Initial Explorer handle access denied" }, new() { Stage="context", Code=0, Detail="Existing privilege acquired; access confirmed" }];
        Check(CredentialResponses.Inspect(request,recovered,0,service).Length == 0, "Recovered helper diagnostic is not a final failure");
        Check(CredentialResponses.Inspect(request,Reply(request),0,error).Any(x => x.Contains("stderr")), "Real CLIXML Error must block");
        Check(CredentialResponses.Inspect(request,Reply(request),0,service+"\nAccess denied").Length > 0, "Mixed stderr must block");
        Check(CredentialResponses.Inspect(request,Reply(request),0,"#< CLIXML\n<Objs>").Length > 0, "Malformed CLIXML must block");
        foreach (Action<MaintenanceResult> change in new Action<MaintenanceResult>[] {
            r=>r.Completed=false, r=>r.Verified=false, r=>r.OperationId="other", r=>r.SessionId=42, r=>r.User="FIXTURE\\other",
            r=>r.Sid="", r=>r.MachineId="", r=>r.MachineId="LOCAL-MACHINE", r=>r.CredentialLogon=null, r=>r.CredentialEntries=null,
            r=>r.Code=1, r=>r.Failed=1, r=>r.Errors=["failure"]
        }) {
            var reply=Reply(request); change(reply);
            Check(CredentialResponses.Inspect(request,reply,0,service).Length > 0, "Invalid inspection envelope/context must block");
        }
        Check(CredentialResponses.Inspect(request with { Sid="different" },Reply(request),0,service).Length > 0, "Pinned SID mismatch must block");
        Check(CredentialResponses.Inspect(request,Reply(request),1,service).Length > 0, "Nonzero transport must block");
        var deletion=request with { Action="CredentialsDelete", Sid=Reply(request).Sid, MachineId="REMOTE-MACHINE", CredentialLogon="fixture-logon", CredentialSelection=[entries[0],entries[2]] };
        var deleted=Reply(deletion); deleted.Success=2;
        Check(CredentialResponses.Delete(deletion,deleted,0,service).Length == 0, "Service stderr after verified deletion must pass");
        foreach (Action<MaintenanceResult> change in new Action<MaintenanceResult>[] {
            r=>r.Sid="different", r=>r.SessionId=42, r=>r.User="FIXTURE\\other", r=>r.MachineId="different",
            r=>r.CredentialLogon="different", r=>r.Verified=false, r=>r.Success=4, r=>r.Errors=["failure"]
        }) {
            var reply=Reply(deletion); reply.Success=2; change(reply);
            Check(CredentialResponses.Delete(deletion,reply,0,service).Length > 0, "Invalid deletion confirmation must block");
        }
        Check(CredentialResponses.Delete(deletion,deleted,0,error).Length > 0, "Real stderr must block deletion confirmation");
        Check(!CredentialDiagnostics.StreamMessage(PowerShellDiagnostics.Analyze(error).Errors.Single()).Contains("fixture-secret"), "Error diagnostics leak secret");
        Check(!CredentialDiagnostics.SafeMessage("WARNING: \"password\": \"fixture-secret\"").Contains("fixture-secret"), "Quoted secret redaction");
        Check(!CredentialDiagnostics.StreamMessage("Неизвестный поток PowerShell: <S>fixture-secret</S>").Contains("fixture-secret"), "Unknown XML must not leak");
        // Exercise the real async caller, not only its validation predicates. No real vault operation.
        foreach (string scenario in new[] { "success", "cancel", "error", "session", "delete-error", "delete-sid" })
        {
            using var form = new MainForm(); form.Show();
            form.host.Text="fixture.invalid"; form.grid.DataSource=new[] { new Session(41,"employee","FIXTURE","rdp",0) };
            form.grid.CurrentCell=form.grid.Rows[0].Cells[0];
            int confirmations=0, deletions=0;
            await form.ClearOutlookCredentials((r,trace,dispatch) => {
                var reply=Reply(r);
                if (r.Action == "CredentialsInspect") {
                    if (scenario == "session") reply.SessionId=42;
                    return Task.FromResult((reply,0,scenario=="error" ? error : service));
                }
                deletions++;
                Check(r.Sid==reply.Sid && r.MachineId==reply.MachineId && r.CredentialLogon==reply.CredentialLogon, "Deletion context must be pinned");
                Check(r.CredentialSelection!.SequenceEqual(new[] { entries[0],entries[2] }), "Only checked entries must be sent");
                dispatch?.Invoke(); reply.Success=2;
                if (scenario=="delete-sid") reply.Sid="different";
                return Task.FromResult((reply,0,scenario=="delete-error" ? error : service));
            }, found => {
                confirmations++; Check(found.Length==4, "All four entries must reach confirmation");
                return scenario=="cancel" ? null : new[] { found[0],found[2] };
            });
            if (scenario is "error" or "session")
                Check(confirmations==0 && deletions==0 && form.credentialStatus.Text.Contains("Не удалось"), "Error/context mismatch must prevent confirmation and deletion");
            else if (scenario=="cancel")
                Check(confirmations==1 && deletions==0 && form.credentialStatus.Text.Contains("отменена"), "Cancel must preserve entries");
            else if (scenario=="success")
                Check(confirmations==1 && deletions==1 && form.credentialStatus.ForeColor==Color.ForestGreen
                    && form.credentialStatus.Text.Contains("Удалено записей: 2"), "Verified service-stderr flow must succeed");
            else Check(deletions==1 && form.credentialResultUnknown && form.credentialStatus.Text.Contains("не подтверждён"), "Deletion error/mismatch must never claim success");
            var journalWindow = form.OpenDiagnostics();
            string journal = journalWindow.Journal;
            Check(!journal.Contains("fixture-secret") && journal.Contains("stderr:"), "Classified stderr must be logged without secrets");
            if (scenario=="error") Check(journal.Contains("PowerShell / ошибка") && journal.Contains("stderr содержит"), "Log must identify actual transport error and failed gate");
            if (scenario=="session") Check(journal.Contains("ID сеанса не совпал: ожидался 41, получен 42"), "Log must identify session mismatch");
            if (scenario=="success") Check(journal.Contains("PowerShell / служебный") && journal.Contains("Удалено записей: 2"), "Service output and verified completion must both be logged");
            journalWindow.Close();
            form.Close();
        }
    }
}
