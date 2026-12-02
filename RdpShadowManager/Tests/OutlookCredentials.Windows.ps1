param([switch]$IsolatedRunner)
$ErrorActionPreference='Stop'
if (-not $IsolatedRunner -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'This integration test requires a disposable GitHub Actions Windows runner.'
}
$native=Get-Content -Raw (Join-Path $PSScriptRoot '../App/Maintenance/OutlookCredentials.Native.cs')
$test=@'
public static class OutlookCredentialVaultTest
{
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct TestCredential
    {
        public uint Flags, Type;
        public string Target, Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias, UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Profile
    {
        public int Size, Flags;
        public string User, Path, DefaultPath, Server, Policy;
        public IntPtr Handle;
    }

    [DllImport("userenv.dll", EntryPoint="LoadUserProfileW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool LoadUserProfile(IntPtr token, ref Profile profile);
    [DllImport("userenv.dll", SetLastError=true)] static extern bool UnloadUserProfile(IntPtr token, IntPtr profile);

    static IntPtr Load(IntPtr token, string name)
    {
        var profile=new Profile { Size=Marshal.SizeOf(typeof(Profile)), Flags=1, User=name };
        if (!LoadUserProfile(token,ref profile)) throw new Win32Exception(Marshal.GetLastWin32Error(),"Test profile could not load");
        return profile.Handle;
    }

    [DllImport("advapi32.dll", EntryPoint="LogonUserW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool LogonUser(string user,string machine,IntPtr password,int type,int provider,out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", EntryPoint="CredWriteW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CredWrite(ref TestCredential data,uint flags);
    [DllImport("advapi32.dll", EntryPoint="CredEnumerateW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CredEnumerate(string filter,uint flags,out int count,out IntPtr entries);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr entries);
    [DllImport("advapi32.dll", EntryPoint="CredDeleteW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CredDelete(string target,uint kind,uint flags);

    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool GetTokenInformation(IntPtr token,int kind,out int value,int size,out int used);

    static int Session(IntPtr token)
    {
        int value, used;
        if (!GetTokenInformation(token,12,out value,4,out used)) throw new Win32Exception();
        return value;
    }

    static IntPtr Login(string name,System.Security.SecureString password)
    {
        IntPtr ptr=Marshal.SecureStringToGlobalAllocUnicode(password);
        try
        {
            IntPtr token;
            if (!LogonUser(name,".",ptr,2,0,out token)) throw new Win32Exception();
            return token;
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
    }

    static void Write(string name)
    {
        var entry=new TestCredential { Type=1, Persist=1, Target=name, UserName="fixture" };
        if (!CredWrite(ref entry,0)) throw new Win32Exception(Marshal.GetLastWin32Error(),"Synthetic credential could not be written");
    }

    static bool Has(string name)
    {
        int count;
        IntPtr entries;
        if (!CredEnumerate(name,0,out count,out entries))
        {
            int error=Marshal.GetLastWin32Error();
            if (error==1168) return false;
            throw new Win32Exception(error,"Synthetic credential store could not be queried");
        }
        try { return count>0; }
        finally { CredFree(entries); }
    }

    static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("Cross-user Credential Manager regression");
    }

    public static void Run(string a, System.Security.SecureString ap, string b, System.Security.SecureString bp)
    {
        string selected="MicrosoftOffice16_Data:SSPI:" + Guid.NewGuid().ToString("N") + "@example.invalid";
        string uncheckedEntry="MicrosoftOffice15_Data:SSPI:" + Guid.NewGuid().ToString("N") + "@example.invalid";
        string unrelated="RsmFixture:" + Guid.NewGuid().ToString("N");
        IntPtr first=IntPtr.Zero, second=IntPtr.Zero, firstProfile=IntPtr.Zero, secondProfile=IntPtr.Zero;
        try
        {
            first=Login(a,ap);
            second=Login(b,bp);
            firstProfile=Load(first,a);
            secondProfile=Load(second,b);
            string firstSid, secondSid, firstLogon;
            using (var identity=new WindowsIdentity(first)) firstSid=identity.User.Value;
            using (var identity=new WindowsIdentity(second)) secondSid=identity.User.Value;
            int firstSession=Session(first), secondSession=Session(second);
            var diagnostics=new List<OutlookCredentialsNative.Diagnostic>();
            using (WindowsIdentity.Impersonate(first))
            {
                firstLogon=OutlookCredentialsNative.VerifyEffectiveLogon(firstSession,firstSid,null,diagnostics);
                Write(selected); Write(uncheckedEntry); Write(unrelated);
            }
            using (WindowsIdentity.Impersonate(second))
            {
                var secondLogon=OutlookCredentialsNative.VerifyEffectiveLogon(secondSession,secondSid,null,diagnostics);
                Require(firstLogon != secondLogon);
                bool mismatch=false;
                try { OutlookCredentialsNative.VerifyEffectiveLogon(secondSession,firstSid,firstLogon,diagnostics); }
                catch (InvalidOperationException) { mismatch=true; }
                Require(mismatch && !Has(selected));
                Write(selected);
            }
            using (WindowsIdentity.Impersonate(first))
            {
                var entry=OutlookCredentialsNative.Read().Single(e => e.Name==selected);
                Require(OutlookCredentialsNative.DeleteSelected(new[] { entry },OutlookCredentialsNative.Read,
                    e => CredDelete(e.Name,e.Type,0)) == 1);
                Require(!Has(selected) && Has(uncheckedEntry) && Has(unrelated));
            }
            using (WindowsIdentity.Impersonate(second)) Require(Has(selected));
            Require(!Has(selected) && !Has(uncheckedEntry) && !Has(unrelated));
        }
        finally
        {
            if (firstProfile!=IntPtr.Zero) UnloadUserProfile(first,firstProfile);
            if (secondProfile!=IntPtr.Zero) UnloadUserProfile(second,secondProfile);
            if (first!=IntPtr.Zero) CloseHandle(first);
            if (second!=IntPtr.Zero) CloseHandle(second);
        }
    }
}
'@
Add-Type -TypeDefinition ($native + [Environment]::NewLine + $test) -ReferencedAssemblies System.dll,System.Core.dll
$created=@()
$names=@()
$passwords=@()
try {
    for ($i=0; $i -lt 2; $i++) {
        $name='rsm' + [Guid]::NewGuid().ToString('N').Substring(0,12)
        $password=ConvertTo-SecureString (([Guid]::NewGuid().ToString('N'))+'!Aa9') -AsPlainText -Force
        $passwords+=@($password)
        $account=New-LocalUser -Name $name -Password $password
        $created+=@($account)
        $names+=@($name)
        $users=Get-LocalGroup -SID ([Security.Principal.SecurityIdentifier]::new('S-1-5-32-545'))
        if (-not (Get-LocalGroupMember -Group $users | Where-Object { $_.SID -eq $account.SID })) {
            Add-LocalGroupMember -Group $users -Member $account
        }
    }
    [OutlookCredentialVaultTest]::Run($names[0],$passwords[0],$names[1],$passwords[1])
    Write-Host 'Windows Credential Manager: selected entry absent in the first logon, unchecked and unrelated entries preserved, second logon unchanged.'
} finally {
    foreach ($password in $passwords) { $password.Dispose() }
    foreach ($account in $created) {
        Get-CimInstance Win32_UserProfile -Filter "SID='$($account.SID.Value)'" | Remove-CimInstance
        Remove-LocalUser -SID $account.SID
    }
}
