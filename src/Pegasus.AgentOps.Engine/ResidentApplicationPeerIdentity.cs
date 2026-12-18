using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Engine;

internal interface IResidentApplicationPeerVerifier
{
    ResidentApplicationPeerEvidence Verify(NamedPipeServerStream pipe, LocalPeer actualCortexOwner);
}

// These facts are produced by the OS boundary, never deserialized from a request.
internal sealed record ResidentApplicationProcessIdentity(uint ProcessId, DateTimeOffset ProcessStartUtc,
    string OwnerSid, int SessionId, bool Elevated, string ExecutablePath, string TokenIdentity);

internal interface IResidentApplicationProcessProof : IDisposable
{
    ResidentApplicationProcessIdentity ReadCurrent();
}

/// <summary>Injectable metadata boundary for deterministic fixtures, with no production override.</summary>
internal interface IResidentApplicationIdentityProbe
{
    CortexCerebralResidentBinding? ReadEnrollment();
    string? ReadRegisteredCortexHostExecutable();
    IResidentApplicationProcessProof CapturePipeClient(NamedPipeServerStream pipe);
    IResidentApplicationProcessProof CaptureCurrentHost();
    void RequireProtectedExecutable(string executable);
    string ReadValidPublisher(string executable);
}

/// <summary>Owns both process-generation handles. It is not a grant or a credential.</summary>
internal sealed class ResidentApplicationPeerEvidence : IDisposable
{
    private readonly IResidentApplicationProcessProof _client, _host;
    private readonly Action _requireCurrent;
    private bool _disposed;
    internal ResidentApplicationPeerEvidence(CortexCerebralResidentBinding binding,
        ResidentApplicationProcessIdentity client, string publisher,
        IResidentApplicationProcessProof clientProof, IResidentApplicationProcessProof hostProof, Action requireCurrent)
    {
        Binding = binding; OwnerSid = client.OwnerSid; SessionId = client.SessionId; ProcessId = client.ProcessId;
        ProcessStartUtc = client.ProcessStartUtc; ExecutablePath = client.ExecutablePath; PublisherThumbprint = publisher;
        _client = clientProof; _host = hostProof; _requireCurrent = requireCurrent;
    }

    public CortexCerebralResidentBinding Binding { get; }
    public string OwnerSid { get; }
    public int SessionId { get; }
    public uint ProcessId { get; }
    public DateTimeOffset ProcessStartUtc { get; }
    public string ExecutablePath { get; }
    public string PublisherThumbprint { get; }

    // Check before each new dispatch. An admitted operation's own lifetime remains the caller's responsibility.
    public void RequireCurrent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _requireCurrent();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _client.Dispose(); }
        finally { _host.Dispose(); }
    }
}

internal sealed class WindowsResidentApplicationPeerVerifier : IResidentApplicationPeerVerifier
{
    private readonly IResidentApplicationIdentityProbe _probe;
    [SupportedOSPlatform("windows")]
    public WindowsResidentApplicationPeerVerifier() : this(new WindowsResidentApplicationIdentityProbe()) { }
    internal WindowsResidentApplicationPeerVerifier(IResidentApplicationIdentityProbe probe) =>
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));

    public ResidentApplicationPeerEvidence Verify(NamedPipeServerStream pipe, LocalPeer actualCortexOwner)
    {
        ArgumentNullException.ThrowIfNull(pipe); ArgumentNullException.ThrowIfNull(actualCortexOwner);
        var binding = _probe.ReadEnrollment() ?? throw Refuse();
        binding.Validate();
        var registeredHost = _probe.ReadRegisteredCortexHostExecutable() ?? throw Refuse();
        IResidentApplicationProcessProof? clientProof = null, hostProof = null;
        try
        {
            hostProof = _probe.CaptureCurrentHost();
            clientProof = _probe.CapturePipeClient(pipe);
            var host = hostProof.ReadCurrent(); var client = clientProof.ReadCurrent();
            RequireOwner(host, actualCortexOwner, registeredHost);
            RequireClient(client, host, binding);
            _probe.RequireProtectedExecutable(registeredHost);
            _probe.RequireProtectedExecutable(binding.WorkerExecutable);
            var hostPublisher = _probe.ReadValidPublisher(registeredHost);
            var clientPublisher = _probe.ReadValidPublisher(binding.WorkerExecutable);
            RequirePublisher(hostPublisher, clientPublisher);
            var retainedClient = clientProof; var retainedHost = hostProof;
            void RequireCurrent()
            {
                // No reopen by PID: identity/token/image/creation are read from the retained handles.
                if (_probe.ReadEnrollment() != binding || !SamePath(_probe.ReadRegisteredCortexHostExecutable(), registeredHost))
                    throw Refuse();
                var currentHost = retainedHost.ReadCurrent(); var currentClient = retainedClient.ReadCurrent();
                if (currentHost != host || currentClient != client) throw Refuse();
                RequireOwner(currentHost, actualCortexOwner, registeredHost);
                RequireClient(currentClient, currentHost, binding);
                _probe.RequireProtectedExecutable(registeredHost);
                _probe.RequireProtectedExecutable(binding.WorkerExecutable);
                RequirePublisher(hostPublisher, _probe.ReadValidPublisher(registeredHost));
                RequirePublisher(clientPublisher, _probe.ReadValidPublisher(binding.WorkerExecutable));
            }
            RequireCurrent(); // Close the collection window before releasing an authenticated proof.
            var evidence = new ResidentApplicationPeerEvidence(binding, client, clientPublisher, clientProof, hostProof, RequireCurrent);
            clientProof = null; hostProof = null;
            return evidence;
        }
        finally
        {
            try { clientProof?.Dispose(); }
            finally { hostProof?.Dispose(); }
        }
    }

    private static void RequireOwner(ResidentApplicationProcessIdentity host, LocalPeer expected, string registeredHost)
    {
        if (!CortexCerebralResidentBinding.IsOrdinaryOwnerSid(expected.Sid) || expected.Session <= 0 || expected.Elevated ||
            expected.ProcessId is not { } pid || host.ProcessId != pid || host.ProcessId == 0 || host.ProcessStartUtc == default ||
            host.OwnerSid != expected.Sid || host.SessionId != expected.Session || host.Elevated ||
            string.IsNullOrEmpty(host.TokenIdentity) || !SamePath(host.ExecutablePath, registeredHost) ||
            !SamePath(host.ExecutablePath, expected.ApplicationPath)) throw Refuse();
    }

    private static void RequireClient(ResidentApplicationProcessIdentity client, ResidentApplicationProcessIdentity host,
        CortexCerebralResidentBinding binding)
    {
        if (client.ProcessId == 0 || client.ProcessStartUtc == default || client.SessionId <= 0 || client.Elevated ||
            client.OwnerSid != binding.OwnerSid || client.OwnerSid != host.OwnerSid || client.SessionId != host.SessionId ||
            string.IsNullOrEmpty(client.TokenIdentity) || !SamePath(client.ExecutablePath, binding.WorkerExecutable)) throw Refuse();
    }

    private static bool SamePath(string? first, string? second) => first is not null && second is not null &&
        StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static void RequirePublisher(string expected, string actual)
    {
        if (expected.Length is < 40 or > 128 || expected.Length != actual.Length || (expected.Length & 1) != 0 ||
            expected.Any(c => !char.IsAsciiHexDigit(c)) || actual.Any(c => !char.IsAsciiHexDigit(c)) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual))) throw Refuse();
    }

    private static AgentOpsException Refuse() => new("resident_application_auth");
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsResidentApplicationIdentityProbe : IResidentApplicationIdentityProbe
{
    public CortexCerebralResidentBinding? ReadEnrollment() => CortexCerebralResidentEnrollment.ReadRegisteredUser();
    public string? ReadRegisteredCortexHostExecutable() => CortexCerebralResidentEnrollment.ReadRegisteredCortexHostExecutable();
    public IResidentApplicationProcessProof CapturePipeClient(NamedPipeServerStream pipe) => WindowsResidentProcessProof.FromPipe(pipe);
    public IResidentApplicationProcessProof CaptureCurrentHost() => WindowsResidentProcessProof.FromCurrentHost();
    public void RequireProtectedExecutable(string executable) =>
        CortexPrivilegedCodePath.RequireProtectedImage(Path.GetDirectoryName(executable)!, executable);
    public string ReadValidPublisher(string executable) => AuthenticodePublisher.ReadTrustedPublisher(executable);
}

/// <summary>Retains one kernel process object; no PID reuse, ancestry or claimed JSON identity.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsResidentProcessProof : IResidentApplicationProcessProof
{
    private readonly SafeProcessHandle _process;
    private readonly uint _pid;
    private readonly NamedPipeServerStream? _pipe;
    private bool _disposed;
    private WindowsResidentProcessProof(SafeProcessHandle process, uint pid, NamedPipeServerStream? pipe)
    { _process = process; _pid = pid; _pipe = pipe; }

    internal static WindowsResidentProcessProof FromCurrentHost() => Open(checked((uint)Environment.ProcessId), null);
    internal static WindowsResidentProcessProof FromPipe(NamedPipeServerStream pipe)
    {
        var endpoint = PipeIdentity(pipe);
        return Open(endpoint.ProcessId, pipe);
    }

    private static WindowsResidentProcessProof Open(uint pid, NamedPipeServerStream? pipe)
    {
        var handle = OpenProcess(0x1000 | 0x00100000, false, pid); // LIMITED_QUERY | SYNCHRONIZE
        if (handle.IsInvalid) { handle.Dispose(); throw Failure(); }
        return new(handle, pid, pipe);
    }

    public ResidentApplicationProcessIdentity ReadCurrent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (WaitForSingleObject(_process, 0) != 0x00000102 || GetProcessId(_process) != _pid ||
            !GetProcessTimes(_process, out var created, out _, out _, out _) ||
            !OpenProcessToken(_process, 0x0008, out var token)) throw Failure();
        using (token)
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            var sid = identity.User?.Value ?? throw Failure();
            var session = ReadTokenInt(token, 12); // TokenSessionId, from the SAME process token.
            var elevated = ReadTokenInt(token, 20) != 0; // TokenElevation, not group-membership inference.
            var statistics = ReadStatistics(token);
            var tokenIdentity = $"{statistics.TokenId.HighPart:x8}{statistics.TokenId.LowPart:x8}:" +
                $"{statistics.AuthenticationId.HighPart:x8}{statistics.AuthenticationId.LowPart:x8}:" +
                $"{statistics.ModifiedId.HighPart:x8}{statistics.ModifiedId.LowPart:x8}";
            var length = 241; var image = new StringBuilder(length);
            if (!QueryFullProcessImageName(_process, 0, image, ref length) || length is < 1 or > 240) throw Failure();
            var executable = image.ToString();
            if (!Path.IsPathFullyQualified(executable) || !string.Equals(Path.GetFullPath(executable), executable,
                StringComparison.OrdinalIgnoreCase)) throw Failure();
            if (_pipe is not null)
            {
                var endpoint = PipeIdentity(_pipe);
                if (endpoint.ProcessId != _pid || endpoint.SessionId != session || endpoint.OwnerSid != sid ||
                    endpoint.Elevated != elevated || !endpoint.Authenticated || endpoint.Network || endpoint.Anonymous) throw Failure();
            }
            if (WaitForSingleObject(_process, 0) != 0x00000102) throw Failure();
            return new(_pid, new DateTimeOffset(DateTime.FromFileTimeUtc(created)), sid, session, elevated, executable, tokenIdentity);
        }
    }

    private static (uint ProcessId, int SessionId, string OwnerSid, bool Elevated, bool Authenticated, bool Network, bool Anonymous)
        PipeIdentity(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid == 0 ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session) || session == 0 || session > int.MaxValue) throw Failure();
        string? sid = null; var elevated = false; var authenticated = false; var network = true; var anonymous = true;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(true) ?? throw Failure();
            sid = identity.User?.Value; authenticated = identity.IsAuthenticated; anonymous = identity.IsAnonymous;
            network = identity.Groups?.Contains(new SecurityIdentifier("S-1-5-2")) ?? true;
            elevated = ReadTokenInt(identity.AccessToken, 20) != 0;
        });
        if (sid is null) throw Failure();
        return (pid, checked((int)session), sid, elevated, authenticated, network, anonymous);
    }

    private static int ReadTokenInt(SafeAccessTokenHandle token, int information)
    {
        if (!GetTokenInformation(token, information, out var value, sizeof(int), out var returned) || returned != sizeof(int)) throw Failure();
        return value;
    }

    private static TokenStatistics ReadStatistics(SafeAccessTokenHandle token)
    {
        var size = Marshal.SizeOf<TokenStatistics>(); var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenStatistics(token, 10, buffer, size, out var returned) || returned != size) throw Failure();
            return Marshal.PtrToStructure<TokenStatistics>(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose() { if (_disposed) return; _disposed = true; _process.Dispose(); }
    private static AgentOpsException Failure() => new("resident_application_auth", inner: new Win32Exception(Marshal.GetLastWin32Error()));
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct TokenStatistics
    {
        public Luid TokenId, AuthenticationId; public long ExpirationTime; public int TokenType, ImpersonationLevel;
        public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount; public Luid ModifiedId;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information, out int value, int size, out int returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)] private static extern bool GetTokenStatistics(SafeAccessTokenHandle token, int information, nint value, int size, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
}
