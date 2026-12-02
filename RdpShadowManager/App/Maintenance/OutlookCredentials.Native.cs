using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

public static class OutlookCredentialsNative
{
    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] struct Privilege
    {
        public uint Count;
        public Luid Id;
        public uint Attributes;
    }
    [StructLayout(LayoutKind.Sequential)] struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] struct LogonData
    {
        public uint Size;
        public Luid Id;
        public UnicodeString User, Domain, Package;
        public uint Type, Session;
        public IntPtr Sid;
    }

    // Only the metadata preceding the credential blob is marshalled.
    [StructLayout(LayoutKind.Sequential)] struct CredentialHeader
    {
        public uint Flags, Type;
        public IntPtr Target, Comment;
        public long LastWritten;
    }

    public sealed class Entry
    {
        public string Name { get; set; }
        public uint Type { get; set; }
        public string Stamp { get; set; }
    }

    public sealed class Diagnostic
    {
        public string Stage { get; set; }
        public string Detail { get; set; }
        public int Code { get; set; }
    }

    static void Note(List<Diagnostic> diagnostics, string stage, string detail, int code = 0)
    {
        diagnostics.Add(new Diagnostic { Stage=stage, Detail=detail, Code=code });
    }

    static Win32Exception NativeError(string api)
    {
        int error=Marshal.GetLastWin32Error();
        return new Win32Exception(error,api + ": " + new Win32Exception(error).Message);
    }

    public sealed class Report
    {
        public string Logon { get; set; }
        public Entry[] Entries { get; set; }
        public int Deleted { get; set; }
        public int Failed { get; set; }
        public bool Unknown { get; set; }
        public bool Unavailable { get; set; }
        public Diagnostic[] Diagnostics { get; set; }
    }

    [DllImport("wtsapi32.dll", EntryPoint="WTSQuerySessionInformationW", SetLastError=true)]
    static extern bool WtsQuery(IntPtr server,int session,int kind,out IntPtr value,out int length);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr value);

    static void CheckActive(int session)
    {
        IntPtr value;
        int length;
        if (!WtsQuery(IntPtr.Zero,session,8,out value,out length)) throw NativeError("WTSQuerySessionInformation");
        try { if (length < 4 || Marshal.ReadInt32(value) != 0) throw new InvalidOperationException("Сеанс больше не активен."); }
        finally { WTSFreeMemory(value); }
    }

    [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int length, out int used);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("advapi32.dll")] static extern uint LsaNtStatusToWinError(uint status);
    [DllImport("secur32.dll")] static extern uint LsaGetLogonSessionData(ref Luid id, out IntPtr data);
    [DllImport("secur32.dll")] static extern uint LsaFreeReturnBuffer(IntPtr data);
    [DllImport("advapi32.dll", EntryPoint="CredEnumerateW", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CredEnumerate(string filter, uint flags, out int count, out IntPtr entries);
    [DllImport("advapi32.dll", EntryPoint="CredDeleteW", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr entries);

    public static bool Matches(string name, uint type)
    {
        if (type != 1 && type != 2 && type != 4 && type != 6) return false;
        return string.Equals(name, "autodiscover.fors.ru", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "mail.fors.ru", StringComparison.OrdinalIgnoreCase)
            || (type == 1 && name != null &&
                (name.StartsWith("MicrosoftOffice16_Data:SSPI:", StringComparison.OrdinalIgnoreCase)
                 || name.StartsWith("MicrosoftOffice15_Data:SSPI:", StringComparison.OrdinalIgnoreCase)));
    }

    static T TokenInfo<T>(IntPtr token, int kind, int offset)
    {
        int length;
        GetTokenInformation(token, kind, IntPtr.Zero, 0, out length);
        if (length <= offset) throw new InvalidOperationException();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetTokenInformation(token, kind, buffer, length, out length)) throw NativeError("GetTokenInformation");
            return (T)Marshal.PtrToStructure(IntPtr.Add(buffer,offset),typeof(T));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static Luid VerifyIdentity(IntPtr token, int session, string sid, List<Diagnostic> diagnostics)
    {
        string actualSid;
        using (var identity = new WindowsIdentity(token))
            actualSid = identity.User == null ? "" : identity.User.Value;
        int actualSession = TokenInfo<int>(token, 12, 0);
        Note(diagnostics,"identity","Фактический SID=" + actualSid + "; ID сеанса=" + actualSession);
        if (actualSid != sid || actualSid == "S-1-5-18" || actualSession != session)
            throw new InvalidOperationException("SID или ID фактического сеанса отличается от ожидаемого.");
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId.
        return TokenInfo<Luid>(token, 10, 8);
    }

    static void VerifyInteractive(Luid id, int session, string sid, List<Diagnostic> diagnostics)
    {
        // Query this logon while impersonating its owner. No access to other LSA sessions is required.
        IntPtr data;
        uint status=LsaGetLogonSessionData(ref id, out data);
        if (status != 0)
        {
            int error=(int)LsaNtStatusToWinError(status);
            throw new Win32Exception(error,"LsaGetLogonSessionData: " + new Win32Exception(error).Message);
        }
        if (data == IntPtr.Zero) throw new InvalidOperationException("LSA не вернула сведения о выбранном входе.");
        try
        {
            var logon = (LogonData)Marshal.PtrToStructure(data,typeof(LogonData));
            Note(diagnostics,"identity","Тип входа LSA=" + logon.Type + "; ID сеанса LSA=" + logon.Session);
            if (logon.Session != session || logon.Sid == IntPtr.Zero
                || new SecurityIdentifier(logon.Sid).Value != sid
                || (logon.Type != 2 && logon.Type != 10 && logon.Type != 11 && logon.Type != 12))
                throw new InvalidOperationException("LSA не подтвердила интерактивный вход выбранного пользователя.");
        }
        finally { LsaFreeReturnBuffer(data); }
    }

    internal static string VerifyEffectiveLogon(int session, string sid, string expected, List<Diagnostic> diagnostics)
    {
        using (var effective=WindowsIdentity.GetCurrent(true))
        {
            if (effective == null) throw new InvalidOperationException("У потока нет пользовательского контекста.");
            var id=VerifyIdentity(effective.Token,session,sid,diagnostics);
            var logon=LogonKey(id);
            if (!string.IsNullOrEmpty(expected) && logon != expected)
                throw new InvalidOperationException("Изменился идентификатор интерактивного входа.");
            VerifyInteractive(id,session,sid,diagnostics);
            return logon;
        }
    }

    static string LogonKey(Luid id) { return id.High.ToString("X8") + id.Low.ToString("X8"); }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", EntryPoint="LookupPrivilegeValueW", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool LookupPrivilegeValue(string system, string name, out Luid luid);
    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disable, ref Privilege state, int size,
        out Privilege previous, out int returned);

    static IntPtr OpenExplorerToken(int pid)
    {
        var process = OpenProcess(0x1000,false,pid);
        if (process == IntPtr.Zero) throw NativeError("OpenProcess (Explorer)");
        try
        {
            var path = new StringBuilder(32768);
            int size = path.Capacity;
            if (!QueryFullProcessImageName(process,0,path,ref size)) throw NativeError("QueryFullProcessImageName");
            if (!string.Equals(path.ToString(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Не подтверждён путь штатного Explorer.");
            IntPtr token;
            if (!OpenProcessToken(process,0xE,out token)) throw NativeError("OpenProcessToken (Explorer)");
            return token;
        }
        finally { CloseHandle(process); }
    }

    static IntPtr OpenExplorerTokenWithExistingPrivilege(int pid, List<Diagnostic> diagnostics)
    {
        try { return OpenExplorerToken(pid); }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode != 5) throw;
            Note(diagnostics,"context",error.Message,error.NativeErrorCode);
        }

        // WinRM has already established remote administrator access. Enable only
        // an existing privilege for this one Explorer handle, then restore it.
        IntPtr administrator;
        if (!OpenProcessToken(GetCurrentProcess(),0x28,out administrator)) throw NativeError("OpenProcessToken (WinRM)");
        try
        {
            Luid id;
            if (!LookupPrivilegeValue(null,"SeDebugPrivilege",out id)) throw NativeError("LookupPrivilegeValue");
            var requested = new Privilege { Count=1, Id=id, Attributes=2 };
            int size=Marshal.SizeOf(typeof(Privilege)), returned;
            Privilege previous;
            if (!AdjustTokenPrivileges(administrator,false,ref requested,size,out previous,out returned))
                throw NativeError("AdjustTokenPrivileges");
            if (Marshal.GetLastWin32Error() == 1300) throw NativeError("SeDebugPrivilege недоступна");
            IntPtr acquired=IntPtr.Zero;
            try
            {
                acquired=OpenExplorerToken(pid);
                Note(diagnostics,"context","Разрешение на чтение токена Explorer подтверждено.");
            }
            finally
            {
                Privilege ignored;
                if (previous.Count!=0
                    && !AdjustTokenPrivileges(administrator,false,ref previous,size,out ignored,out returned))
                {
                    if (acquired!=IntPtr.Zero) CloseHandle(acquired);
                    throw NativeError("Восстановление привилегий WinRM");
                }
            }
            return acquired;
        }
        finally { CloseHandle(administrator); }
    }

    static IntPtr OpenShell(int session, string sid, out string logon, List<Diagnostic> diagnostics)
    {
        IntPtr chosen = IntPtr.Zero;
        logon = null;
        try
        {
            foreach (var shell in Process.GetProcessesByName("explorer"))
            using (shell)
            {
                uint candidateSession;
                if (!ProcessIdToSessionId((uint)shell.Id,out candidateSession))
                {
                    if (Marshal.GetLastWin32Error() == 87) continue; // Process exited.
                    throw NativeError("ProcessIdToSessionId");
                }
                if (candidateSession != session) continue;
                IntPtr token=OpenExplorerTokenWithExistingPrivilege(shell.Id,diagnostics);
                try
                {
                    var current = LogonKey(VerifyIdentity(token,session,sid,diagnostics));
                    if (chosen != IntPtr.Zero && current != logon)
                        throw new InvalidOperationException("Найдено несколько интерактивных входов Explorer в выбранном сеансе.");
                    if (chosen == IntPtr.Zero) { chosen=token; token=IntPtr.Zero; logon=current; }
                }
                finally { if (token != IntPtr.Zero) CloseHandle(token); }
            }
            if (chosen == IntPtr.Zero) throw new InvalidOperationException("В выбранном сеансе нет доступного штатного Explorer.");
            return chosen;
        }
        catch { if (chosen != IntPtr.Zero) CloseHandle(chosen); throw; }
    }

    internal static Entry[] Read()
    {
        IntPtr buffer;
        int count;
        if (!CredEnumerate(null,0,out count,out buffer))
        {
            int error=Marshal.GetLastWin32Error();
            if (error == 1168) return new Entry[0];
            throw new Win32Exception(error,"CredEnumerate: " + new Win32Exception(error).Message);
        }
        try
        {
            var found=new List<Entry>();
            for (int i=0;i<count;i++)
            {
                var header=(CredentialHeader)Marshal.PtrToStructure(Marshal.ReadIntPtr(buffer,i*IntPtr.Size),typeof(CredentialHeader));
                var name=Marshal.PtrToStringUni(header.Target);
                if (Matches(name,header.Type)) found.Add(new Entry { Name=name, Type=header.Type, Stamp=header.LastWritten.ToString("X16") });
            }
            return found.ToArray();
        }
        finally { CredFree(buffer); }
    }

    static bool SameTarget(Entry a, Entry b)
    {
        return a.Type==b.Type && string.Equals(a.Name,b.Name,StringComparison.OrdinalIgnoreCase);
    }

    internal static int DeleteSelected(Entry[] selected, Func<Entry[]> read, Func<Entry,bool> delete, Action<string> stage = null)
    {
        if (selected.Any(a => !Matches(a.Name,a.Type) || selected.Count(b => SameTarget(a,b)) != 1))
            throw new InvalidOperationException();
        var deleted = new List<Entry>();
        foreach (var entry in selected)
        {
            if (stage != null) stage("enumerate");
            var current=read().SingleOrDefault(e => SameTarget(e,entry));
            if (current == null || current.Stamp != entry.Stamp) continue;
            if (stage != null) stage("delete");
            if (!delete(current)) continue;
            if (stage != null) stage("verify");
            if (!read().Any(e => SameTarget(e,entry))) deleted.Add(entry);
        }
        if (stage != null) stage("verify");
        var remaining = read();
        return deleted.Count(entry => !remaining.Any(e => SameTarget(e,entry)));
    }

    public static Report Run(int session, string sid, string expectedLogon, Entry[] selected, Action verifySession)
    {
        string logon;
        string stage = "context";
        IntPtr token = IntPtr.Zero;
        bool mutation = false;
        var diagnostics = new List<Diagnostic>();
        var report = new Report { Entries=new Entry[0] };
        try
        {
            Note(diagnostics,stage,"Поиск токена штатного Explorer выбранного сеанса.");
            token = OpenShell(session,sid,out logon,diagnostics);
            report.Logon=logon;
            stage = "identity";
            if (selected != null && (string.IsNullOrEmpty(expectedLogon) || expectedLogon != logon
                || selected.Length == 0 || selected.Any(e => !Matches(e.Name,e.Type))))
                throw new InvalidOperationException("Интерактивный вход или утверждённый выбор изменился.");
            verifySession();
            stage = "context";
            using (WindowsIdentity.Impersonate(token))
            {
                Note(diagnostics,stage,"Поток вошёл в выбранный пользовательский контекст.");
                stage = "identity";
                VerifyEffectiveLogon(session,sid,logon,diagnostics);
                CheckActive(session);
                stage = "enumerate";
                Note(diagnostics,stage,"Чтение метаданных Windows Credential Manager.");
                if (selected == null)
                {
                    report.Entries=Read();
                    Note(diagnostics,stage,"Подходящих записей: " + report.Entries.Length);
                }
                else
                {
                    Note(diagnostics,"delete","Утверждено записей: " + selected.Length);
                    report.Deleted=DeleteSelected(selected, Read, entry =>
                    {
                        CheckActive(session);
                        mutation = true;
                        if (CredDelete(entry.Name,entry.Type,0)) return true;
                        var error=NativeError("CredDelete");
                        Note(diagnostics,"delete",error.Message,error.NativeErrorCode);
                        return false;
                    }, next => stage=next);
                    CheckActive(session);
                    report.Failed=selected.Length-report.Deleted;
                    Note(diagnostics,"verify","Отсутствие подтверждено: " + report.Deleted + "; отказов: " + report.Failed);
                }
            }
        }
        catch (Exception exception)
        {
            report.Unknown=mutation;
            report.Unavailable=!mutation;
            for (Exception error=exception; error!=null; error=error.InnerException)
            {
                var win32=error as Win32Exception;
                Note(diagnostics,stage,error.GetType().Name + ": " + error.Message,
                    win32 == null ? error.HResult : win32.NativeErrorCode);
            }
        }
        finally { if (token != IntPtr.Zero) CloseHandle(token); }
        report.Diagnostics=diagnostics.ToArray();
        return report;
    }
}
