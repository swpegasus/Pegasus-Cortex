// Review-only Windows Sandbox helper. Build as an x64 .NET Framework console
// application. No arguments, credentials, or files from the installed product.
using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

public static class BootstrapGuestObserver
{
    const string Root = @"C:\Program Files\PegasusFixture";
    const string Observer = Root + @"\BootstrapGuestObserver.exe";
    const string PluginHash = "996645d7f16a6294babb6da83478062aed7b72318d7a51b66e90ab5d3edc51a5";
    const string Counts = " HIGH_NW=2 DENIED=15";
    const string AccountPattern = "^PgsCheck[0-9a-f]{8}$";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint length, uint flags);
    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] info, uint length);
    [DllImport("kernel32.dll")]
    static extern bool DuplicateHandle(IntPtr source, SafeFileHandle file, IntPtr target, out IntPtr copy,
        uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll")]
    static extern uint GetSecurityInfo(SafeFileHandle file, int kind, uint flags, IntPtr owner,
        IntPtr group, IntPtr dacl, out IntPtr labels, out IntPtr sd);
    [DllImport("advapi32.dll")]
    static extern bool GetAce(IntPtr acl, int index, out IntPtr ace);
    [DllImport("advapi32.dll")]
    static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr buf, uint length, out uint used);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    static void Check(bool valid, string field)
    {
        if (!valid) throw new InvalidDataException(field);
    }
    static bool IsMedium()
    {
        using (WindowsIdentity me = WindowsIdentity.GetCurrent()) {
            var principal = new WindowsPrincipal(me);
            if (principal.IsInRole(WindowsBuiltInRole.Administrator) ||
                !principal.IsInRole(WindowsBuiltInRole.User)) return false;
            IntPtr buffer = Marshal.AllocHGlobal(512);
            try {
                uint used;
                return GetTokenInformation(me.Token, 25, buffer, 512, out used) &&
                    new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value == "S-1-16-8192";
            } finally { Marshal.FreeHGlobal(buffer); }
        }
    }
    static void RequireHighLabel(SafeFileHandle handle)
    {
        IntPtr acl, sd, ace;
        uint status = GetSecurityInfo(handle, 1, 0x10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out acl, out sd);
        Check(status == 0, "query-label-" + status);
        try {
            Check(acl != IntPtr.Zero && Marshal.ReadInt16(acl, 4) == 1, "label-count");
            Check(GetAce(acl, 0, out ace) && Marshal.ReadByte(ace) == 17 &&
                (Marshal.ReadByte(ace, 1) & 8) == 0 && (Marshal.ReadInt32(ace, 4) & 1) == 1 &&
                new SecurityIdentifier(IntPtr.Add(ace, 8)).Value == "S-1-16-12288", "label");
        } finally { LocalFree(sd); }
    }
    static void RequirePath(SafeFileHandle handle, string path, bool directory)
    {
        var name = new StringBuilder(512);
        var info = new byte[8];
        uint n = GetFinalPathNameByHandleW(handle, name, 512, 8);
        Check(n > 0 && n < 512 && String.Equals(name.ToString(), @"\\?\" + path,
            StringComparison.OrdinalIgnoreCase), "path");
        Check(GetFileInformationByHandleEx(handle, 9, info, 8) &&
            (BitConverter.ToUInt32(info, 0) & 0x410) == (directory ? 16u : 0u), "attributes");
    }
    static SafeFileHandle Open(string path, uint access, bool dir)
    {
        // All observers use OPEN_EXISTING and share read, write and delete.
        return CreateFileW(path, access, 7, IntPtr.Zero, 3, dir ? 0x02200000u : 0x00200000u, IntPtr.Zero);
    }
    static void RequireDenied(string path, bool dir)
    {
        foreach (uint access in new uint[] { 2, 4, 16, 256, 65536, 262144, 524288, 64 }) {
            if (!dir && access == 64) continue;
            using (var h = Open(path, access, dir)) {
                int error = Marshal.GetLastWin32Error();
                Check(h.IsInvalid && error == 5, "open-" + access + "-" + error);
            }
        }
    }
    static string Hex(byte[] data, int offset)
    {
        return BitConverter.ToString(data, offset).Replace("-", "").ToLowerInvariant();
    }
    static string Observe(string phase)
    {
        string line = Console.ReadLine();
        Check(line != null && line.Length <= 512, "input");
        string[] fields = line.Split(new char[] {' '}, 4);
        Check(fields.Length == 4, "field-count");
        Check(fields[0] == phase, "phase");
        Check(IsMedium(), "integrity");
        string file = fields[3], dir = Path.GetDirectoryName(file);
        ValidateName(file);
        byte[] info = new byte[24];
        string hash;
        using (var folder = new SafeFileHandle(new IntPtr(Int64.Parse(fields[1], CultureInfo.InvariantCulture)), true))
        using (var dll = new SafeFileHandle(new IntPtr(Int64.Parse(fields[2], CultureInfo.InvariantCulture)), true)) {
            RequirePath(folder, dir, true);
            RequirePath(dll, file, false);
            RequireHighLabel(folder);
            RequireHighLabel(dll);
            Check(GetFileInformationByHandleEx(dll, 18, info, 24), "file-id");
            using (var input = new FileStream(dll, FileAccess.Read))
            using (var sha = SHA256.Create()) {
                Check(input.Length > 0 && input.Length <= 1024 * 1024, "file-size");
                hash = Hex(sha.ComputeHash(input), 0);
                Check(hash == PluginHash, "plugin-hash");
            }
        }
        RequireDenied(dir, true);
        RequireDenied(file, false);
        return phase + " FILE_VOLUME=" + BitConverter.ToUInt64(info, 0).ToString(CultureInfo.InvariantCulture)
            + " FILE_ID=" + Hex(info, 8) + " SHA256=" + hash + Counts;
    }

    // Entry point of the independent, unprivileged process.
    public static int Main(string[] args)
    {
        try {
            Check(args.Length == 0 && Environment.Is64BitProcess && IsMedium() &&
                Regex.IsMatch(Environment.UserName, AccountPattern) &&
                Assembly.GetExecutingAssembly().Location == Observer, "medium-user");
            Console.WriteLine("READY " + WindowsIdentity.GetCurrent().User.Value);
            Console.WriteLine(Observe("BEFORE"));
            Console.WriteLine(Observe("AFTER"));
            return 0;
        } catch (Exception e) {
            Console.WriteLine("ERROR " + (e is InvalidDataException ? e.Message : e.GetType().Name));
            return 1;
        }
    }
    static void ValidateName(string file)
    {
        Check(Regex.IsMatch(file, @"^C:\\ProgramData\\PegasusSetup-\d+-\d+-\d+\\[A-Za-z0-9._-]{1,48}\\System\.dll$",
            RegexOptions.CultureInvariant) && file == Path.GetFullPath(file), "fixture-name");
    }
    static string GiveReadHandle(Process medium, string path, bool dir)
    {
        // READ_CONTROL, READ_ATTRIBUTES, SYNCHRONIZE, and (file only) READ_DATA.
        using (var h = Open(path, dir ? 0x120080u : 0x120081u, dir)) {
            Check(!h.IsInvalid, "open-read");
            RequirePath(h, path, dir);
            IntPtr remote;
            Check(DuplicateHandle(GetCurrentProcess(), h, medium.Handle, out remote, 0, false, 2), "copy-read");
            return remote.ToInt64().ToString(CultureInfo.InvariantCulture);
        }
    }
    static string Read(Process p, string step, int ms)
    {
        var t = p.StandardOutput.ReadLineAsync();
        Check(t.Wait(ms) && t.Result != null && t.Result.Length <= 512, step);
        if (Regex.IsMatch(t.Result, "^ERROR [a-zA-Z0-9-]{1,80}$")) throw new InvalidDataException(t.Result);
        return t.Result;
    }
    // The controller can be hosted by PowerShell with a different console
    // code page from either child. The private protocol is ASCII without BOM.
    static void Send(Process child, string line)
    {
        byte[] frame = Encoding.ASCII.GetBytes(line + "\r\n");
        Stream pipe = child.StandardInput.BaseStream;
        pipe.Write(frame, 0, frame.Length);
        pipe.Flush();
    }
    static void Exchange(Process medium, Process host, string step, string path, string snapshot)
    {
        string folder = GiveReadHandle(medium, Path.GetDirectoryName(path), true);
        string file = GiveReadHandle(medium, path, false);
        Send(medium, step + " " + folder + " " + file + " " + path);
        string response = Read(medium, step, 15000);
        Check(response == step + " " + snapshot + Counts, "identity");
        Send(host, response);
    }
    static ProcessStartInfo StartInfo(string image, string arguments)
    {
        return new ProcessStartInfo(image, arguments) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = Root };
    }
    static void Drain(Process p)
    {
        if (p == null) return;
        try { p.StandardInput.Close(); } catch (IOException) { }
        p.WaitForExit();
        p.Dispose();
    }
    public static string Test(string account, SecureString password)
    {
        Check(Environment.UserName == "WDAGUtilityAccount" && Environment.Is64BitProcess &&
            new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator) &&
            Regex.IsMatch(account, AccountPattern) && Assembly.GetExecutingAssembly().Location == Observer, "guest");
        string sid = new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier)).Value;
        Check(sid != WindowsIdentity.GetCurrent().User.Value, "distinct");
        var start = StartInfo(Observer, "");
        start.Domain = Environment.MachineName;
        start.UserName = account;
        start.Password = password;
        start.LoadUserProfile = true;
        Process medium = null, host = null;
        Encoding oldEncoding = Console.InputEncoding;
        try {
            // Process.Start primes its redirected writer before returning it.
            // Exclude a preamble even if PowerShell is running on code page 65001.
            Console.InputEncoding = new UTF8Encoding(false);
            medium = Process.Start(start);
            Check(Read(medium, "ready", 45000) == "READY " + sid &&
                medium.SessionId > 0 && medium.SessionId == Process.GetCurrentProcess().SessionId, "session");
            host = Process.Start(StartInfo(Root + @"\BootstrapIntegrityHost.exe", "--sandbox-observation"));
            string header = Read(host, "preload", 40000);
            Check(header.StartsWith(@"PRELOAD_PATH=C:\ProgramData\PegasusSetup-" + host.Id + "-",
                StringComparison.Ordinal), "stage");
            string path = header.Substring("PRELOAD_PATH=".Length);
            ValidateName(path);
            foreach (var item in new[] {path, Path.GetDirectoryName(path), Path.GetDirectoryName(Path.GetDirectoryName(path))})
                Check((File.GetAttributes(item) & FileAttributes.ReparsePoint) == 0, "reparse");
            string snapshot = Read(host, "snapshot", 5000);
            Check(Regex.IsMatch(snapshot, @"^FILE_VOLUME=\d+ FILE_ID=[0-9a-f]{32} SHA256=" + PluginHash + "$"), "hash");
            Exchange(medium, host, "BEFORE", path, snapshot);
            Check(Read(host, "load", 40000) == snapshot && Read(host, "match", 5000) == "LOADED_MATCH=1", "loaded-id");
            Exchange(medium, host, "AFTER", path, snapshot);
            Check(medium.WaitForExit(10000) && medium.ExitCode == 0, "medium-exit");
            Check(Read(host, "cleanup", 50000) == "CHILD_EXIT_OK=1 CLEANUP_OK=1" &&
                host.WaitForExit(5000) && host.ExitCode == 0, "host-exit");
            return "MEDIUM=1 BEFORE=1 LOADED_MATCH=1 AFTER=1 " + snapshot + Counts + " CHILD_EXIT_OK=1 CLEANUP_OK=1";
        } finally {
            try { try { Drain(medium); } finally { Drain(host); } }
            finally { Console.InputEncoding = oldEncoding; }
        }
    }
}
