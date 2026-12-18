using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.SetupBootstrap.Shared;

namespace Pegasus.Cortex.SetupBootstrap;

// Product-specific one-shot action, never a general trust endpoint. The name
// is only a locator: kernel peer identity and the live held leases authorize.
internal sealed class CortexTrustActionPipe : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private int consumed;
    private int enteredExecutor;
    private int terminalStatus = -1;
    internal bool EnteredExecutor => Volatile.Read(ref enteredExecutor) != 0;
    internal int TerminalStatus => Volatile.Read(ref terminalStatus);
    private CortexTrustActionPipe(NamedPipeServerStream pipe) => this.pipe = pipe;

    internal static CortexTrustActionPipe Create(string bootstrapName)
    {
        const string prefix = "Pegasus.Installer.Bootstrap.v1.";
        if (!bootstrapName.StartsWith(prefix, StringComparison.Ordinal) || bootstrapName.Length != prefix.Length + 32 ||
            bootstrapName[prefix.Length..].Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The private installer locator is invalid.");
        const string sddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipe(@"\\.\pipe\" + bootstrapName + ".trust", 0x00000003 | 0x40000000 | 0x00080000,
                0x00000008, 1, 1024, 1024, 0, ref attributes);
            if (handle.IsInvalid) { var error = new Win32Exception(Marshal.GetLastWin32Error()); handle.Dispose(); throw error; }
            try { return new(new NamedPipeServerStream(PipeDirection.InOut, true, false, handle)); }
            catch { handle.Dispose(); throw; }
        }
        finally { _ = LocalFree(descriptor); }
    }

    // Cancellation applies only before executor entry and to reply delivery.
    // Once entry starts, this task and both leases remain live until it returns.
    internal async Task ServeAsync(Process child, CortexQualifiedSetup setup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(setup);
        if (Interlocked.Exchange(ref consumed, 1) != 0) throw new InvalidOperationException("Trust action already consumed.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // The wizard may stay open arbitrarily long before the optional
            // trust section is selected. Bound I/O only after a client arrives.
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var started = CreationTime(child.SafeHandle);
            RequireChild(child, setup, started);
            var request = new byte[24];
            await pipe.ReadExactlyAsync(request, deadline.Token).ConfigureAwait(false);
            ValidateRequest(request, checked((uint)child.Id), started);
            RequireChild(child, setup, started);
            ushort result;
            try
            {
                setup.InstallTrust(() => {
                    deadline.Token.ThrowIfCancellationRequested();
                    RequireChild(child, setup, started, requireSetup: false);
                }, () => Volatile.Write(ref enteredExecutor, 1));
                result = 0;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Even a rollback error or lost acknowledgement after entry is
                // unknown; it is never a reason to retry automatically.
                result = EnteredExecutor ? (ushort)2 : (ushort)1;
            }
            Volatile.Write(ref terminalStatus, result);
            // One reply attempt only; a partial or lost write is unknown to the client.
            await SendReplyAsync(result, deadline.Token).ConfigureAwait(false);
        }
        finally { pipe.Dispose(); }
    }

    internal static void ValidateRequest(ReadOnlySpan<byte> request, uint pid, long created)
    {
        if (request.Length != 24 || !request[..4].SequenceEqual("PGTA"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(request[4..6]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(request[6..8]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(request[8..10]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(request[10..12]) != 0 || pid == 0 || created <= 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(request[12..16]) != pid ||
            BinaryPrimitives.ReadInt64LittleEndian(request[16..24]) != created)
            throw new InvalidDataException("The private trust action frame is invalid.");
    }

    internal static byte[] Reply(ushort status)
    {
        if (status > 2) throw new ArgumentOutOfRangeException(nameof(status));
        var response = new byte[16];
        "PGTO"u8.CopyTo(response);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(response.AsSpan(8, 2), status);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(12, 4), status == 0 ? 0u : 8u);
        return response;
    }

    private async Task SendReplyAsync(ushort status, CancellationToken token)
    {
        await pipe.WriteAsync(Reply(status), token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
    }

    private void RequireChild(Process child, CortexQualifiedSetup setup, long started, bool requireSetup = true)
    {
        if (requireSetup) ((IQualifiedBootstrapContext)setup).RequireStillOwned();
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != child.Id ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session) || session == 0 ||
            !ProcessIdToSessionId((uint)child.Id, out var childSession) || session != childSession ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out var ownerSession) || session != ownerSession ||
            WaitForSingleObject(child.SafeHandle, 0) != 258 || CreationTime(child.SafeHandle) != started)
            throw new InvalidDataException("The trust request is not from the admitted child generation.");
        var path = new StringBuilder(512); uint length = (uint)path.Capacity;
        if (!QueryFullProcessImageName(child.SafeHandle, 0, path, ref length) ||
            !string.Equals(path.ToString(), ((IQualifiedBootstrapContext)setup).InnerInstallerPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The trust request has the wrong child image.");
        if (!OpenProcessToken(child.SafeHandle, 0x0008, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var childIdentity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var ownerIdentity = WindowsIdentity.GetCurrent())
        {
            if (childIdentity.User is null || ownerIdentity.User is null || !childIdentity.User.Equals(ownerIdentity.User) ||
                !Elevated(token) || !Elevated(ownerIdentity.AccessToken))
                throw new InvalidDataException("The trust request token does not match its elevated owner.");
        }
    }

    private static bool Elevated(SafeAccessTokenHandle token) =>
        GetTokenInformation(token, 20, out var elevation, sizeof(uint), out _) && elevation == 1;
    private static long CreationTime(SafeHandle handle) => GetProcessTimes(handle, out var created, out _, out _, out _)
        ? ((long)created.High << 32) | created.Low : throw new Win32Exception(Marshal.GetLastWin32Error());
    public void Dispose() => pipe.Dispose();

    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint length);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint mode, uint pipeMode, uint instances, uint output, uint input, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint WaitForSingleObject(SafeHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeHandle process, out FileTime created, out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeHandle process, uint flags, StringBuilder path, ref uint length);
    [DllImport("advapi32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint result, uint length, out uint returned);
}
