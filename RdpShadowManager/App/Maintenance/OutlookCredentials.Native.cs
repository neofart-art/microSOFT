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

    public sealed class Report
    {
        public string Logon { get; set; }
        public Entry[] Entries { get; set; }
        public int Deleted { get; set; }
        public int Failed { get; set; }
        public bool Unknown { get; set; }
        public bool Unavailable { get; set; }
    }

    [DllImport("wtsapi32.dll", EntryPoint="WTSQuerySessionInformationW", SetLastError=true)]
    static extern bool WtsQuery(IntPtr server,int session,int kind,out IntPtr value,out int length);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr value);

    static void CheckActive(int session)
    {
        IntPtr value;
        int length;
        if (!WtsQuery(IntPtr.Zero,session,8,out value,out length)) throw new Win32Exception();
        try { if (length < 4 || Marshal.ReadInt32(value) != 0) throw new InvalidOperationException(); }
        finally { WTSFreeMemory(value); }
    }

    [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError=true)] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int length, out int used);
    [DllImport("secur32.dll")] static extern uint LsaEnumerateLogonSessions(out uint count, out IntPtr list);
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
            if (!GetTokenInformation(token, kind, buffer, length, out length)) throw new Win32Exception();
            return (T)Marshal.PtrToStructure(IntPtr.Add(buffer,offset),typeof(T));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static string Verify(IntPtr token, int session, string sid)
    {
        using (var identity = new WindowsIdentity(token))
            if (identity.User == null || identity.User.Value != sid || identity.IsSystem
                || TokenInfo<int>(token, 12, 0) != session) throw new InvalidOperationException();
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId.
        var id = TokenInfo<Luid>(token, 10, 8);
        IntPtr data;
        if (LsaGetLogonSessionData(ref id, out data) != 0 || data == IntPtr.Zero)
            throw new InvalidOperationException();
        try
        {
            var logon = (LogonData)Marshal.PtrToStructure(data,typeof(LogonData));
            if (logon.Session != session || logon.Sid == IntPtr.Zero
                || new SecurityIdentifier(logon.Sid).Value != sid
                || !IsInteractive(logon))
                throw new InvalidOperationException();
            return LogonKey(id);
        }
        finally { LsaFreeReturnBuffer(data); }
    }

    static bool IsInteractive(LogonData logon)
    {
        return logon.Type == 2 || logon.Type == 10 || logon.Type == 11 || logon.Type == 12;
    }

    static string LogonKey(Luid id) { return id.High.ToString("X8") + id.Low.ToString("X8"); }

    static void CheckUniqueLogon(int session, string sid, string expected)
    {
        uint count;
        IntPtr list;
        if (LsaEnumerateLogonSessions(out count,out list) != 0 || list == IntPtr.Zero)
            throw new InvalidOperationException();
        try
        {
            int matches = 0;
            for (int i=0;i<count;i++)
            {
                var id = (Luid)Marshal.PtrToStructure(IntPtr.Add(list,i*8),typeof(Luid));
                IntPtr data;
                uint status = LsaGetLogonSessionData(ref id,out data);
                if (status == 0xC000005F) continue; // A logon ended after enumeration.
                if (status != 0 || data == IntPtr.Zero) throw new InvalidOperationException();
                try
                {
                    var logon = (LogonData)Marshal.PtrToStructure(data,typeof(LogonData));
                    if (logon.Session != session || !IsInteractive(logon) || logon.Sid == IntPtr.Zero
                        || new SecurityIdentifier(logon.Sid).Value != sid) continue;
                    if (LogonKey(id) != expected) throw new InvalidOperationException();
                    matches++;
                }
                finally { LsaFreeReturnBuffer(data); }
            }
            if (matches != 1) throw new InvalidOperationException();
        }
        finally { LsaFreeReturnBuffer(list); }
    }

    static IntPtr OpenShell(int session, string sid, out string logon)
    {
        IntPtr chosen = IntPtr.Zero;
        logon = null;
        try
        {
            foreach (var shell in Process.GetProcessesByName("explorer"))
            using (shell)
            {
                if (shell.SessionId != session) continue;
                var process = OpenProcess(0x1000,false,shell.Id);
                if (process == IntPtr.Zero) throw new Win32Exception();
                IntPtr token = IntPtr.Zero;
                try
                {
                    var path = new StringBuilder(32768);
                    int size = path.Capacity;
                    if (!QueryFullProcessImageName(process,0,path,ref size)
                        || !string.Equals(path.ToString(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException();
                    if (!OpenProcessToken(process,0xE,out token)) throw new Win32Exception(); // QUERY | DUPLICATE | IMPERSONATE
                    var current = Verify(token,session,sid);
                    if (chosen != IntPtr.Zero && current != logon) throw new InvalidOperationException();
                    if (chosen == IntPtr.Zero) { chosen=token; token=IntPtr.Zero; logon=current; }
                }
                finally
                {
                    if (token != IntPtr.Zero) CloseHandle(token);
                    CloseHandle(process);
                }
            }
            if (chosen == IntPtr.Zero) throw new InvalidOperationException();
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
            throw new Win32Exception(error);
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

    internal static int DeleteSelected(Entry[] selected, Func<Entry[]> read, Func<Entry,bool> delete)
    {
        if (selected.Any(a => !Matches(a.Name,a.Type) || selected.Count(b => SameTarget(a,b)) != 1))
            throw new InvalidOperationException();
        var deleted = new List<Entry>();
        foreach (var entry in selected)
        {
            var current=read().SingleOrDefault(e => SameTarget(e,entry));
            if (current == null || current.Stamp != entry.Stamp) continue;
            if (delete(current) && !read().Any(e => SameTarget(e,entry))) deleted.Add(entry);
        }
        var remaining = read();
        return deleted.Count(entry => !remaining.Any(e => SameTarget(e,entry)));
    }

    public static Report Run(int session, string sid, string expectedLogon, Entry[] selected, Action verifySession)
    {
        string logon;
        IntPtr token = IntPtr.Zero;
        bool mutation = false;
        try
        {
            token = OpenShell(session,sid,out logon);
            if (selected != null && (string.IsNullOrEmpty(expectedLogon) || expectedLogon != logon
                || selected.Length == 0 || selected.Any(e => !Matches(e.Name,e.Type))))
                throw new InvalidOperationException();
            CheckUniqueLogon(session,sid,logon);
            verifySession();
            using (WindowsIdentity.Impersonate(token))
            {
                using (var effective=WindowsIdentity.GetCurrent(true))
                    if (effective == null || Verify(effective.Token,session,sid) != logon)
                        throw new InvalidOperationException();
                CheckActive(session);
                var report = new Report { Logon=logon, Entries=Read() };
                if (selected == null) return report;
                report.Entries=new Entry[0];
                report.Deleted=DeleteSelected(selected, Read, entry =>
                {
                    CheckActive(session);
                    mutation = true;
                    return CredDelete(entry.Name,entry.Type,0);
                });
                CheckActive(session);
                report.Failed=selected.Length-report.Deleted;
                return report;
            }
        }
        catch { return new Report { Logon=expectedLogon, Entries=new Entry[0], Unknown=mutation, Unavailable=!mutation }; }
        finally { if (token != IntPtr.Zero) CloseHandle(token); }
    }
}
