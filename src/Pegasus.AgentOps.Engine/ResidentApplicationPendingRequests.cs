using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Pegasus.AgentOps.Protocol;
using Pegasus.Cortex.Product;

namespace Pegasus.AgentOps.Engine;

/// <summary>Passive public enrollment files inside the selected owner's private execution domain.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ResidentApplicationPendingRequests
{
    internal const string DirectoryName = "resident-application-requests";
    private readonly CortexProductLayout _layout;
    private readonly string _directory;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal ResidentApplicationPendingRequests(CortexProductLayout layout)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        layout.RequireRuntimePathsWithinDeclaredRoots();
        _directory = Path.Combine(layout.UserExecutionDirectory, DirectoryName);
        RequirePath(_directory);
        // Construction and read/status never create directories, files or permissions.
    }

    internal (CortexResidentApplicationRequest Request, string Sha256)? Read(string scopeId)
    {
        var path = EntryPath(scopeId);
        RequireOwner();
        if (!RequireDirectory(create: false)) return null;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Invalid();
        }
        catch (FileNotFoundException) { return null; }
        PathNormalizer.RejectAbsoluteReparseComponents(path);
        CortexUserStateDirectories.RequireWindowsUserStateAccess(new FileInfo(path).GetAccessControl(),
            new SecurityIdentifier(_layout.OwnerSid), CortexUserStateAccess.Read);
        var pinned = CortexResidentApplications.ReadPinnedRequest(path);
        if (pinned.Request.ScopeId != scopeId || pinned.Request.OwnerSid != _layout.OwnerSid) throw Invalid();
        return pinned;
    }

    internal ResidentApplicationApprovalReference Retain(CortexResidentApplicationRequest request, long expectedRevision)
    {
        CortexResidentApplications.Validate(request);
        if (request.OwnerSid != _layout.OwnerSid || expectedRevision < 0) throw Invalid();
        lock (_gate)
        {
            RequireOwner();
            RequireDirectory(create: true);
            var existing = Read(request.ScopeId);
            if (existing is { } retained) return Same(retained);
            // The directory is dedicated to bounded public requests. Unknown entries never become
            // implicit enrollment records or disappear through automatic cleanup.
            var entries = Directory.EnumerateFileSystemEntries(_directory).Take(CortexResidentApplications.MaximumApplications + 1).ToArray();
            if (entries.Length >= CortexResidentApplications.MaximumApplications)
                throw new InvalidDataException("resident_application_pending_limit: maximum 8 retained requests; no files were pruned.");
            foreach (var entry in entries)
                if (Path.GetExtension(entry) != ".json" || !CortexResidentApplications.IsId(Path.GetFileNameWithoutExtension(entry)) ||
                    (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Invalid();
            var path = EntryPath(request.ScopeId);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Json);
            if (bytes.Length > CortexResidentApplications.MaximumRequestBytes) throw Invalid();
            try
            {
                using var stream = new FileInfo(path).Create(FileMode.CreateNew,
                    FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
                    FileShare.None, 4096, FileOptions.WriteThrough,
                    CortexUserStateDirectories.CreateWindowsUserFileSecurity(new SecurityIdentifier(_layout.OwnerSid)));
                stream.Write(bytes);
                stream.Flush(true);
            }
            catch (IOException)
            {
                // A concurrent exact creation is reusable. A partial/conflicting file remains
                // evidence and is never overwritten, removed or silently repaired here.
                var raced = Read(request.ScopeId);
                if (raced is { } pinned) return Same(pinned);
                throw;
            }
            var written = Read(request.ScopeId) ?? throw Invalid();
            return Same(written);

            ResidentApplicationApprovalReference Same((CortexResidentApplicationRequest Request, string Sha256) value)
            {
                if (value.Request != request) throw Invalid();
                return new(request.ScopeId, value.Sha256, expectedRevision);
            }
        }
    }

    private bool RequireDirectory(bool create)
    {
        RequirePath(_layout.UserExecutionDirectory);
        PathNormalizer.RejectAbsoluteReparseComponents(_layout.UserExecutionDirectory);
        CortexUserStateDirectories.RequireWindowsUserStateAccess(new DirectoryInfo(_layout.UserExecutionDirectory).GetAccessControl(),
            new SecurityIdentifier(_layout.OwnerSid), create ? CortexUserStateAccess.Modify : CortexUserStateAccess.Read);
        RequirePath(_directory);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(_directory); }
        catch (FileNotFoundException) { if (!create) return false; attributes = 0; }
        catch (DirectoryNotFoundException) { if (!create) return false; attributes = 0; }
        if (attributes == 0 && create) CortexUserStateDirectories.EnsureCurrentUserDirectory(_directory);
        if ((File.GetAttributes(_directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) throw Invalid();
        PathNormalizer.RejectAbsoluteReparseComponents(_directory);
        CortexUserStateDirectories.RequireWindowsUserStateAccess(new DirectoryInfo(_directory).GetAccessControl(),
            new SecurityIdentifier(_layout.OwnerSid), create ? CortexUserStateAccess.Modify : CortexUserStateAccess.Read);
        return true;
    }

    private string EntryPath(string scopeId)
    {
        if (!CortexResidentApplications.IsId(scopeId)) throw Invalid();
        var path = Path.Combine(_directory, scopeId + ".json");
        RequirePath(path);
        return path;
    }

    private static void RequirePath(string path)
    {
        if (path.Length > CortexProductLayout.MaximumWindowsPathCharacters || !Path.IsPathFullyQualified(path) ||
            path.StartsWith("\\\\", StringComparison.Ordinal) || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), path)) throw Invalid();
        PathNormalizer.RejectAbsoluteReparseComponents(path);
    }

    private void RequireOwner()
    {
        using var current = WindowsIdentity.GetCurrent();
        if (current.User?.Value != _layout.OwnerSid) throw new AgentOpsException(ResidentApplicationAuthorizationProtocol.Authentication);
    }
    private static InvalidDataException Invalid() => new(ResidentApplicationAuthorizationProtocol.Invalid);
}
