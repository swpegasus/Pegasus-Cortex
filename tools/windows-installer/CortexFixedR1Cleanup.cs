using Microsoft.Win32.SafeHandles;
using Pegasus.Cortex.Setup;

namespace Pegasus.Cortex.Build;

internal sealed partial class CortexFixedR1RecoveryPlan
{
    private static readonly object CleanupRetentionGate = new();
    private static CortexFixedR1RecoveryPlan? retainedCleanup;
    private readonly Dictionary<string, SafeFileHandle> compatibleFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SafeFileHandle> compatibleDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SafeFileHandle> compatibleAll = [];
    private readonly List<string> removed = [];
    private bool cleanupAttempted, cleanupCompleted;
    private string? cleanupCurrent;
    private Exception? cleanupFailure;

    // One action for the actual fixed R1 plan only. It never accepts caller
    // paths, process-verdict flags or a recursive/wildcard deletion request.
    // The independently recorded R1 child/job terminal evidence remains an
    // operational prerequisite and is not minted by this mechanical method.
    internal void CleanupFixed()
    {
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cleanupAttempted) throw new InvalidOperationException("The fixed R1 cleanup cannot be replayed.");
            lock (CleanupRetentionGate) {
                if (retainedCleanup is not null) throw new InvalidOperationException("A fixed R1 cleanup owner is already retained.");
                retainedCleanup = this;
            }
            try {
                Recheck();
                files.WithBorrowedObjects((rows, _, handles) => {
                    for (int i = 0; i < rows.Count; i++) {
                        var compatible = CortexFixedR1CleanupNative.Open(rows[i].Path, directory: false, deleteAccess: false);
                        compatibleAll.Add(compatible);
                        CortexPublicationAccessPolicy.RequireHeldObject(compatible);
                        CortexBuildContextIdentity.RequireSameFile(handles[i], compatible);
                        compatibleFiles.Add(rows[i].Path, compatible);
                    }
                });
                foreach (string path in expectedDirectories) {
                    var compatible = CortexFixedR1CleanupNative.Open(path, directory: true, deleteAccess: false);
                    compatibleAll.Add(compatible);
                    CortexPublicationAccessPolicy.RequireHeldObject(compatible);
                    CortexBuildContextIdentity.RequireSameFile(heldDirectories[path], compatible);
                    compatibleDirectories.Add(path, compatible);
                }
                // Check the closed names again while both original and
                // compatible same-object cohorts remain held.
                Recheck();
                cleanupAttempted = true;
            } catch (Exception original) {
                var errors = new List<Exception> { original };
                foreach (var handle in compatibleAll) try { handle.Dispose(); } catch (Exception error) { errors.Add(error); }
                if (errors.Count > 1) {
                    cleanupAttempted = true;
                    cleanupFailure = new AggregateException("R1 cleanup preparation and compatible-handle release failed.", errors);
                    throw cleanupFailure;
                }
                compatibleAll.Clear(); compatibleFiles.Clear(); compatibleDirectories.Clear();
                lock (CleanupRetentionGate) { if (ReferenceEquals(retainedCleanup, this)) retainedCleanup = null; }
                throw;
            }

            try {
                // The compatible cohort and work/lock/ancestor handles remain
                // held. Only target-tree no-delete barriers are released here.
                files.Dispose();
                foreach (string path in expectedDirectories) heldDirectories[path].Dispose();
                foreach (string path in expectedFiles.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)) {
                    cleanupCurrent = path;
                    RemoveOne(path, compatibleFiles[path], directory: false);
                    removed.Add(path);
                }
                foreach (string path in expectedDirectories.OrderByDescending(value => value.Length).ThenBy(value => value, StringComparer.OrdinalIgnoreCase)) {
                    cleanupCurrent = path;
                    if (Directory.EnumerateFileSystemEntries(path).Any()) throw new IOException("A fixed R1 directory is not empty.");
                    RemoveOne(path, compatibleDirectories[path], directory: true);
                    removed.Add(path);
                }
                cleanupCurrent = null;
                cleanupCompleted = true;
            } catch (Exception error) {
                cleanupFailure = error;
                throw new InvalidOperationException("Fixed R1 cleanup stopped; its partial or uncertain owner remains retained and cannot be replayed.", error);
            }
        }
    }

    private static void RemoveOne(string path, SafeFileHandle retained, bool directory)
    {
        using (var deleting = CortexFixedR1CleanupNative.Open(path, directory, deleteAccess: true)) {
            CortexPublicationAccessPolicy.RequireHeldObject(deleting);
            CortexBuildContextIdentity.RequireSameFile(retained, deleting);
            CortexFixedR1CleanupNative.MarkForDeletion(deleting);
        }
        retained.Dispose();
        CortexFixedR1CleanupNative.RequireAbsent(path);
    }

    // Bounded diagnostics only; these are not a new cleanup authority.
    internal string CleanupStatus
    {
        get { lock (gate) return !cleanupAttempted ? "not attempted" : cleanupCompleted ?
            $"completed; {removed.Count} exact entries confirmed absent" :
            $"partial or unknown; {removed.Count} entries confirmed absent; current={cleanupCurrent ?? "none"}; cause={cleanupFailure?.GetType().Name ?? "none"}"; }
    }
}
