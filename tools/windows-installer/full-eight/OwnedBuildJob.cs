using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.InstallerBuild.Shared;

internal sealed record OwnedBuildImage(uint Pid, long Birth, string Path);
internal sealed record OwnedBuildImages(bool Enabled, bool Complete, uint TotalProcesses, uint ActiveProcesses,
    IReadOnlyList<OwnedBuildImage> Facts, string? Failure);

// Mechanical, build-only job ownership. This is not package admission or
// permission to execute. The enclosing owner must remain strongly reachable
// while state is unknown; kill-on-close is crash containment, not evidence.
internal sealed class OwnedBuildJob : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const uint NewProcessMessage = 6;
    private const uint StopReceiverMessage = uint.MaxValue;
    private static readonly nuint JobCompletionKey = 1;
    private static readonly nuint StopCompletionKey = 2;
    // An owner that cannot quiesce its receiver before dispatch remains rooted
    // in this foreground host. It must never close the job to hide ambiguity.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<OwnedBuildJob, byte> Uncertain = new();
    private readonly SafeFileHandle job;
    private readonly object imageGate = new();
    private readonly Dictionary<uint, SafeProcessHandle> members;
    private readonly bool collectImages;
    private readonly List<OwnedBuildImage>? imageFacts;
    private readonly HashSet<(uint Pid, long Birth)>? imageKeys;
    // A successful fact belongs to this retained handle object, never to a PID
    // or a second wrapper around the same native value.
    private readonly Dictionary<SafeProcessHandle, uint>? capturedHandles;
    private readonly ManualResetEventSlim? receiverReady;
    private readonly Thread? receiverThread;
    private SafeFileHandle? completionPort;
    private bool receiverStarted, receiverStopPosted;
    private bool imageGap, accountingKnown;
    private uint finalTotal, finalActive;
    private string? imageFailure;
    private bool terminal, disposed;
    private OwnedBuildJob(SafeFileHandle job, bool collectImages) {
        this.job = job; this.collectImages = collectImages;
        members = new(collectImages ? 4096 : 0);
        if (collectImages) { imageFacts = new(4096); imageKeys = new(4096);
            // One suspended-root wrapper may coexist with its retained member wrapper.
            capturedHandles = new(4097, ReferenceEqualityComparer.Instance);
            receiverReady = new(false);
            receiverThread = new Thread(ReceiveNotifications) { IsBackground = false, Name = "Cortex owned job image receiver" }; }
    }

    internal static OwnedBuildJob Create(bool collectImages = false)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { var error = Marshal.GetLastWin32Error(); job.Dispose(); throw new Win32Exception(error); }
        OwnedBuildJob? owner = null;
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnJobClose } };
            var size = Marshal.SizeOf<ExtendedLimits>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, buffer, false);
                if (!SetInformationJobObject(job, 9, buffer, checked((uint)size))) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
            owner = new(job, collectImages);
            if (collectImages) owner.StartReceiver();
            return owner;
        }
        catch (Exception primary) {
            try { if (owner is null) job.Dispose(); else owner.CloseBeforeReturn(); }
            catch (Exception later) { throw new AggregateException(primary, later); }
            throw;
        }
    }

    // Associate while the job is inactive and start the private receiver before
    // CreationHandle can be lent to CreateProcess. Notifications are candidates;
    // only the retained handle and final lifetime count can prove coverage.
    private void StartReceiver()
    {
        var created = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, 0, 1);
        if (created.IsInvalid) {
            int error = Marshal.GetLastWin32Error(); created.Dispose();
            throw new Win32Exception(error, "The private job completion port could not be created.");
        }
        completionPort = created;
        var association = new CompletionAssociation { Key = new IntPtr(1), Port = created.DangerousGetHandle() };
        if (!AssociateCompletionPort(job, 7, in association, checked((uint)Marshal.SizeOf<CompletionAssociation>())))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The inactive job could not attach its private completion port.");
        receiverThread!.Start(); receiverStarted = true;
        if (!receiverReady!.Wait(TimeSpan.FromSeconds(5)) || !receiverThread.IsAlive)
            throw new IOException("The private job receiver was not ready before child creation.");
    }

    private void ReceiveNotifications()
    {
        try {
            receiverReady!.Set();
            while (true) {
                bool ok = GetQueuedCompletionStatus(completionPort!, out uint message, out nuint key,
                    out IntPtr value, uint.MaxValue);
                if (!ok) {
                    MarkImageGap("CompletionReceive:Win32:" + Marshal.GetLastWin32Error());
                    return;
                }
                if (key == StopCompletionKey && message == StopReceiverMessage && value == IntPtr.Zero) return;
                if (key != JobCompletionKey) { MarkImageGap("CompletionKey"); continue; }
                if (message != NewProcessMessage) continue; // Zero/exit are not terminal proof.
                long rawPid = value.ToInt64();
                if (rawPid <= 0 || rawPid > uint.MaxValue) { MarkImageGap("CompletionPid"); continue; }
                RetainNotifiedMember(checked((uint)rawPid));
            }
        } catch (Exception) {
            // A receiver fault is a sticky coverage failure, never a reason to
            // infer that the job or the original child settled.
            MarkImageGap("CompletionReceiverException");
        }
    }

    private void RetainNotifiedMember(uint pid)
    {
        lock (imageGate) {
            if (imageGap) return;
            if (members.TryGetValue(pid, out var existing)) { CaptureImage(existing, pid); return; }
            if (members.Count >= 4096) { MarkImageGap("CompletionMemberBound"); return; }
            SafeProcessHandle? candidate = OpenProcess(0x00101000, false, pid);
            if (candidate.IsInvalid) {
                int error = Marshal.GetLastWin32Error();
                MarkImageGap("CompletionOpen:Win32:" + error);
                CloseUnregisteredCandidate(candidate);
                return;
            }
            try {
                if (!IsProcessInJob(candidate, job, out bool assigned)) {
                    int error = Marshal.GetLastWin32Error();
                    MarkImageGap("CompletionMembership:Win32:" + error);
                    return;
                }
                if (!assigned || GetProcessId(candidate) != pid) {
                    MarkImageGap("CompletionIdentity"); return;
                }
                members.Add(pid, candidate); candidate = null;
                CaptureImage(members[pid], pid);
            } catch (Exception) { MarkImageGap("CompletionRetainException"); }
            finally { if (candidate is not null) CloseUnregisteredCandidate(candidate); }
        }
    }

    private SafeProcessHandle? uncertainNotification;
    private void CloseUnregisteredCandidate(SafeProcessHandle candidate)
    {
        uncertainNotification = candidate;
        try { candidate.Dispose(); uncertainNotification = null; }
        catch (Exception) { MarkImageGap("CompletionCandidateClose"); KeepUncertain(); }
    }
    private void MarkImageGap(string site) { lock (imageGate) { imageGap = true; imageFailure ??= site; } }
    private void KeepUncertain() { Uncertain.TryAdd(this, 0); }

    // Post the stop marker only after positive root/job/drain observations.
    // Queue order gives one final bounded opportunity to capture earlier child
    // notifications. Missing delivery still fails the final lifetime count.
    private void StopReceiver()
    {
        if (!collectImages || !receiverStarted) return;
        if (!receiverStopPosted && receiverThread!.IsAlive) {
            if (!PostQueuedCompletionStatus(completionPort!, StopReceiverMessage, StopCompletionKey, IntPtr.Zero)) {
                MarkImageGap("CompletionStop:Win32:" + Marshal.GetLastWin32Error());
                KeepUncertain();
                throw new IOException("The private job receiver could not be stopped safely.");
            }
            receiverStopPosted = true;
        }
        if (!receiverThread!.Join(5000)) {
            KeepUncertain();
            throw new IOException("The private job receiver has not joined its original job owner.");
        }
    }

    private void CloseBeforeReturn()
    {
        try {
            StopReceiver();
            terminal = true; // No child could have received this not-yet-returned job.
            Dispose();
        } catch { KeepUncertain(); throw; }
    }

    // The native creation attribute borrows this exact job object; the owner
    // holds it throughout CreateProcess and never passes it to the child as a
    // standard or general inherited handle.
    internal SafeFileHandle CreationHandle { get { RequireLive(); return job; } }

    // Called only for a newly created, still-suspended exact child. Creation
    // requested this job atomically; no inherited-job fallback is accepted.
    internal void VerifyAssignment(SafeProcessHandle child)
    {
        RequireLive();
        if (!IsProcessInJob(child, job, out var assigned) || !assigned)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The exact suspended build child is not in the owned job.");
    }
    // Only the full-eight owner opts in. The suspended original is captured
    // before it can spawn descendants; image facts never decide job lifetime.
    internal void CaptureSuspendedRoot(SafeProcessHandle child)
    {
        if (collectImages) lock (imageGate) CaptureImage(child, 0);
    }
    internal OwnedBuildImages ImageSnapshot() => !collectImages
        ? new(false, false, 0, 0, Array.Empty<OwnedBuildImage>(), null)
        : SnapshotImages();
    private OwnedBuildImages SnapshotImages() {
        lock (imageGate) return new(true, terminal && accountingKnown && !imageGap && finalActive == 0 && finalTotal == imageFacts!.Count,
            finalTotal, finalActive, imageFacts!.ToArray(), imageFailure);
    }

    // A successful stop request is not termination evidence. Keep the job,
    // members, pipes and input custody until independently observed terminal.
    internal bool RequestStop()
    {
        RequireLive();
        return TerminateJobObject(job, 137);
    }

    // Returns true only after two bounded job inventories and every previously
    // observed member handle show no live member. Incomplete observations throw
    // and must be reported Unknown, with this object and all custody retained.
    internal bool ObserveNoLiveMembers()
    {
        RequireLive();
        if (collectImages) { lock (imageGate) return ObserveNoLiveMembersCore(); }
        return ObserveNoLiveMembersCore();
    }
    private bool ObserveNoLiveMembersCore()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var before = Inventory();
            foreach (var pair in members.ToArray())
            {
                if (collectImages) CaptureImage(pair.Value, pair.Key);
                var state = WaitForSingleObject(pair.Value, 0);
                // The opt-in image proof retains the positively owned handle
                // until the same job is terminal. Reopening a signaled PID
                // would create a different wrapper without the captured fact.
                if (state == 0) {
                    if (!collectImages) { members.Remove(pair.Key); pair.Value.Dispose(); }
                }
                else if (state != 258) throw new IOException("A retained build member could not be observed.");
            }
            foreach (var pid in before)
            {
                if (members.ContainsKey(pid)) continue;
                if (members.Count >= (collectImages ? 4096 : 256)) throw new IOException("The build job membership exceeds its observation bound.");
                var process = OpenProcess(0x00101000, false, pid);
                if (process.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error(); process.Dispose();
                    if (error == 87) continue;
                    throw new Win32Exception(error, "A build member could not be retained.");
                }
                if (!IsProcessInJob(process, job, out var assigned)) { var error = Marshal.GetLastWin32Error(); process.Dispose(); throw new Win32Exception(error); }
                if (!assigned) { process.Dispose(); continue; }
                members.Add(pid, process);
                if (collectImages) CaptureImage(process, pid);
            }
            bool live = false;
            foreach (var process in members.Values)
            {
                var state = WaitForSingleObject(process, 0);
                if (state == 258) live = true;
                else if (state != 0) throw new IOException("A retained build member could not be observed.");
            }
            var after = Inventory();
            // Signaled processes can remain listed while the owner retains a
            // handle. A stable inventory plus their actual signals is decisive.
            if (after.All(before.Contains)) return !live;
        }
        throw new IOException("The build job membership did not stabilize.");
    }

    // No caller-supplied completion flag is accepted: inspect the retained
    // root, current job membership and actual drain tasks before release.
    internal int ConfirmTerminal(SafeProcessHandle root, Task stdoutDrain, Task stderrDrain)
    {
        RequireLive();
        if (WaitForSingleObject(root, 0) != 0 || !GetExitCodeProcess(root, out var code) ||
            !stdoutDrain.IsCompleted || !stderrDrain.IsCompleted || !ObserveNoLiveMembers())
            throw new IOException("The build process cohort is not confirmed terminal.");
        if (collectImages) StopReceiver();
        CaptureFinalAccounting();
        terminal = true;
        return unchecked((int)code);
    }

    // Used only when CreateProcess returned failure and no child handle exists.
    // The kernel job is still checked before it is released.
    internal void CloseEmptyBeforeDispatch()
    {
        RequireLive();
        try {
            if (!ObserveNoLiveMembers()) throw new IOException("The undispatched build job is not empty.");
            if (collectImages) StopReceiver();
            CaptureFinalAccounting();
            terminal = true;
            Dispose();
        } catch { if (collectImages) KeepUncertain(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!terminal) throw new InvalidOperationException("An active or unknown build job must remain retained.");
        if (collectImages && receiverStarted && !receiverThread!.Join(0)) {
            KeepUncertain();
            throw new IOException("The private job receiver is still active at release.");
        }
        if (collectImages && uncertainNotification is not null) {
            KeepUncertain();
            throw new IOException("An original notification handle has an uncertain attempted close.");
        }
        if (collectImages) {
            var closeErrors = new List<Exception>(members.Count + 4);
            disposed = true;
            capturedHandles!.Clear();
            foreach (var member in members.Values) try { member.Dispose(); } catch (Exception error) { closeErrors.Add(error); }
            try { receiverReady!.Dispose(); } catch (Exception error) { closeErrors.Add(error); }
            if (completionPort is not null) try { completionPort.Dispose(); } catch (Exception error) { closeErrors.Add(error); }
            try { job.Dispose(); } catch (Exception error) { closeErrors.Add(error); }
            if (closeErrors.Count != 0) { KeepUncertain(); throw new AggregateException("Original job resources did not all close.", closeErrors); }
            members.Clear();
            Uncertain.TryRemove(this, out _);
            return;
        }
        disposed = true;
        capturedHandles?.Clear();
        foreach (var member in members.Values) member.Dispose();
        members.Clear();
        job.Dispose();
    }

    private uint[] Inventory()
    {
        const int capacity = 256;
        int size = checked(8 + capacity * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, 3, buffer, checked((uint)size), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The build job inventory is incomplete.");
            int assigned = Marshal.ReadInt32(buffer), count = Marshal.ReadInt32(buffer, 4);
            if (assigned < 0 || count < 0 || count > capacity || count < assigned)
                throw new IOException("The build job inventory is truncated.");
            var ids = new uint[count];
            for (int i = 0; i < count; i++) ids[i] = checked((uint)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64());
            return ids;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void CaptureImage(SafeProcessHandle process, uint expectedPid)
    {
        if (!collectImages || imageGap) return;
        string site = "HandleState";
        int? nativeError = null;
        try {
            if (TryReuseCapturedHandle(capturedHandles!, process, expectedPid, imageGap)) return;
            site = "MembershipQuery";
            if (!IsProcessInJob(process, job, out bool assigned)) {
                nativeError = Marshal.GetLastWin32Error();
                throw new IOException("An observed image handle is not in the original job.");
            }
            site = "NotAssigned";
            if (!assigned) throw new IOException("An observed image handle is not in the original job.");
            site = "PidQuery";
            uint pid = GetProcessId(process);
            if (pid == 0) {
                nativeError = Marshal.GetLastWin32Error();
                throw new IOException("An observed job member has no stable PID and creation time.");
            }
            site = "PidMismatch";
            if (expectedPid != 0 && pid != expectedPid)
                throw new IOException("An observed job member has no stable PID and creation time.");
            site = "BirthQuery";
            if (!GetProcessTimes(process, out long birth, out _, out _, out _)) {
                nativeError = Marshal.GetLastWin32Error();
                throw new IOException("An observed job member has no stable PID and creation time.");
            }
            site = "BirthValue";
            if (birth <= 0) throw new IOException("An observed job member has no stable PID and creation time.");
            site = "ImagePathQuery";
            var path = new System.Text.StringBuilder(32768); uint length = checked((uint)path.Capacity);
            if (!QueryFullProcessImageName(process, 0, path, ref length)) {
                nativeError = Marshal.GetLastWin32Error();
                throw new IOException("An observed job member image path is unavailable.");
            }
            site = "ImagePathLength";
            if (length is < 3 or >= 32768) throw new IOException("An observed job member image path is unavailable.");
            site = "FactStore";
            var fact = new OwnedBuildImage(pid, birth, path.ToString());
            if (imageKeys!.Add((pid, birth))) {
                site = "ImageHistoryBound";
                if (imageFacts!.Count >= 4096) throw new IOException("The job image history exceeds its fixed bound.");
                site = "FactStore";
                imageFacts.Add(fact);
            } else {
                site = "ImagePathConflict";
                if (imageFacts!.Any(x => x.Pid == pid && x.Birth == birth &&
                    !string.Equals(x.Path, fact.Path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("One job generation reported conflicting image paths.");
            }
            site = "ProofStore";
            if (capturedHandles!.Count >= 4097) {
                site = "ProofBound";
                throw new IOException("The retained image handle history exceeds its fixed bound.");
            }
            capturedHandles!.Add(process, pid);
        } catch (Exception failure) when (failure is not OutOfMemoryException) {
            imageGap = true;
            imageFailure = nativeError.HasValue ? site + ":Win32:" + nativeError.Value : site + ":" + failure.GetType().Name;
        }
    }
    private static bool TryReuseCapturedHandle(Dictionary<SafeProcessHandle, uint> captured,
        SafeProcessHandle process, uint expectedPid, bool imageGap)
    {
        if (imageGap) return false;
        if (process.IsClosed || process.IsInvalid)
            throw new IOException("A retained image handle is closed or invalid.");
        if (!captured.TryGetValue(process, out uint capturedPid)) return false;
        if (expectedPid != 0 && expectedPid != capturedPid)
            throw new IOException("A retained image handle reported a different PID.");
        return true;
    }
    private void CaptureFinalAccounting()
    {
        if (!collectImages) return;
        lock (imageGate) CaptureFinalAccountingCore();
    }
    private void CaptureFinalAccountingCore()
    {
        string site = "AccountingQuery";
        int? nativeError = null;
        try {
            var size = Marshal.SizeOf<BasicAccounting>();
            if (!QueryBasicAccounting(job, 1, out var accounting, checked((uint)size), out uint returned)) {
                nativeError = Marshal.GetLastWin32Error();
                throw new IOException("The original job lifetime accounting is unavailable.");
            }
            site = "AccountingLength";
            if (returned < size) throw new IOException("The original job lifetime accounting is unavailable.");
            finalTotal = accounting.TotalProcesses; finalActive = accounting.ActiveProcesses;
            accountingKnown = true;
            if (finalTotal > 4096 || finalTotal != imageFacts!.Count || finalActive != 0) {
                imageGap = true; imageFailure ??= "IncompleteLifetimeCount";
            }
        } catch (Exception failure) when (failure is not OutOfMemoryException) {
            imageGap = true;
            imageFailure ??= nativeError.HasValue ? site + ":Win32:" + nativeError.Value : site + ":" + failure.GetType().Name;
        }
    }

    private void RequireLive() { ObjectDisposedException.ThrowIf(disposed, this); }
    [StructLayout(LayoutKind.Sequential)] private struct BasicAccounting {
        internal long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        internal uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { internal long PerProcessTime, PerJobTime; internal uint Flags; internal UIntPtr MinimumWorkingSet, MaximumWorkingSet; internal uint ActiveProcessLimit; internal UIntPtr Affinity; internal uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { internal BasicLimits Basic; internal IoCounters Io; internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    [StructLayout(LayoutKind.Sequential)] private struct CompletionAssociation { internal IntPtr Key, Port; }
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, IntPtr data, uint length);
    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssociateCompletionPort(SafeFileHandle job, int kind, in CompletionAssociation data, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existingPort, nuint key, uint concurrency);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint message, out nuint key, out IntPtr value, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostQueuedCompletionStatus(SafeFileHandle port, uint message, nuint key, IntPtr value);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, IntPtr data, uint length, out uint returned);
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryBasicAccounting(SafeFileHandle job, int kind, out BasicAccounting data, uint length, out uint returned);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, System.Text.StringBuilder path, ref uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
