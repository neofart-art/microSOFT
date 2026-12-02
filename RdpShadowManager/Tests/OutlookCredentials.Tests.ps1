$ErrorActionPreference='Stop'
$native=Get-Content -Raw (Join-Path $PSScriptRoot '../App/Maintenance/OutlookCredentials.Native.cs')
$test=@'
public static class OutlookCredentialsTests
{
    static OutlookCredentialsNative.Entry E(string name, uint type, string stamp)
    {
        return new OutlookCredentialsNative.Entry { Name=name, Type=type, Stamp=stamp };
    }

    static void Check(bool value)
    {
        if (!value) throw new Exception("Outlook credential identity or selection regression");
    }

    public static void Run()
    {
        var office=E("microsoftoffice16_data:sspi:employee@example.invalid",1,"1");
        var windows=E("MAIL.FORS.RU",2,"2");
        var otherOffice=E("MicrosoftOffice15_Data:SSPI:second@example.invalid",1,"3");
        var unrelated=E("prefix.mail.fors.ru",2,"4");
        var revised=E("autodiscover.fors.ru",2,"5");
        var first=new List<OutlookCredentialsNative.Entry> {office,windows,unrelated,revised};
        var second=new List<OutlookCredentialsNative.Entry> {office,otherOffice};
        Check(OutlookCredentialsNative.Matches(office.Name,1));
        Check(OutlookCredentialsNative.Matches(otherOffice.Name,1));
        Check(OutlookCredentialsNative.Matches(windows.Name,2));
        Check(OutlookCredentialsNative.Matches("AutoDiscover.FORS.RU",1));
        Check(!OutlookCredentialsNative.Matches(unrelated.Name,2));
        Check(!OutlookCredentialsNative.Matches("mail.fors.ru:443",2));
        Check(!OutlookCredentialsNative.Matches("TERMSRV/mail.fors.ru",2));
        Check(!OutlookCredentialsNative.Matches("https://mail.fors.ru",1));
        Check(!OutlookCredentialsNative.Matches(otherOffice.Name,2));

        int count=OutlookCredentialsNative.DeleteSelected(
            new[] {office,E(revised.Name,revised.Type,"old")},
            () => first.ToArray(), row => first.Remove(row));
        Check(count==1 && first.Contains(windows) && first.Contains(unrelated) && first.Contains(revised));
        Check(second.Count==2 && second.Contains(office) && second.Contains(otherOffice));

        try
        {
            OutlookCredentialsNative.DeleteSelected(new[] {windows,unrelated},
                () => first.ToArray(), row => first.Remove(row));
            throw new Exception("Out-of-scope selection was accepted");
        }
        catch (InvalidOperationException) { Check(first.Contains(windows)); }
        count=OutlookCredentialsNative.DeleteSelected(new[] {windows},
            () => first.ToArray(), row => true);
        Check(count==0 && first.Contains(windows)); // API acknowledgement alone is insufficient.
    }
}
'@
Add-Type -TypeDefinition ($native + [Environment]::NewLine + $test) -ReferencedAssemblies System.dll,System.Core.dll
[OutlookCredentialsTests]::Run()
Write-Host 'Outlook credentials: matching, deselection, out-of-scope targets, verification and isolated in-memory stores passed.'
