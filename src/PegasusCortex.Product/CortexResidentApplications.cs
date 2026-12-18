using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.Cortex.Product;

/// <summary>Public, pinned enrollment coordinates. The credential digest is SHA256 of the decoded 32 random bytes.</summary>
public sealed record CortexResidentApplicationRequest(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string ApplicationId,
    [property: JsonRequired] string Mode,
    [property: JsonRequired] string BindingId,
    [property: JsonRequired] string OwnerSid,
    [property: JsonRequired] string WorkerExecutable,
    [property: JsonRequired] string PublisherThumbprint,
    [property: JsonRequired] string ScopeId,
    [property: JsonRequired] string CredentialSha256);

public sealed record CortexResidentApplicationGrant(
    [property: JsonRequired] CortexResidentApplicationRequest Request,
    [property: JsonRequired] string CredentialGeneration,
    [property: JsonRequired] long Revision,
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool FullControl);

public sealed record CortexResidentApplicationStore(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string Authority,
    [property: JsonRequired] CortexResidentApplicationGrant[] Applications);

/// <summary>Nonsecret, product-attested authority; never accepted from ordinary request arguments.</summary>
public sealed record CortexResidentApplicationAuthority(string Authority, string ScopeId,
    string CredentialGeneration, long GrantRevision, string OwnerSid, string BindingId);

/// <summary>
/// Separate resident-user approval metadata, not the v1 headless registry or an MCP connection grant.
/// Reads never provision, repair, enroll, or enable anything. Only an explicitly elevated fixed product
/// action may write the Admin/SYSTEM-owned public store; raw credentials never enter this format.
/// </summary>
public static class CortexResidentApplications
{
    public const int Version = 1;
    public const string ApplicationId = "pegasus-cerebral";
    public const string Mode = "resident-user";
    public const int MaximumApplications = 8;
    public const int MaximumBytes = 64 * 1024;
    public const int MaximumRequestBytes = 16 * 1024;
    private const string Subject = "Resident application approvals";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 8
    };

    /// <summary>Pure shape validation. The fixed enrollment boundary must additionally attest the actual owner, binding and signed image.</summary>
    public static CortexResidentApplicationRequest Validate(CortexResidentApplicationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Version != Version || request.ApplicationId != ApplicationId || request.Mode != Mode ||
            !IsId(request.BindingId) || !IsOwnerSid(request.OwnerSid) || !IsId(request.ScopeId) ||
            !IsHash(request.CredentialSha256) || request.PublisherThumbprint is not { Length: 40 } ||
            !request.PublisherThumbprint.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new InvalidDataException("Invalid resident application request.");
        _ = RequireCanonicalFilePath(request.WorkerExecutable);
        return request;
    }

    public static CortexResidentApplicationStore Validate(CortexResidentApplicationStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store.Version != Version || !IsId(store.Authority) || store.Applications is null)
            throw new InvalidDataException("Invalid resident application registry.");
        if (store.Applications.Length > MaximumApplications)
            throw new InvalidDataException("Resident application registry is full (maximum 8 retained approvals); no history was pruned.");
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        var digests = new HashSet<string>(StringComparer.Ordinal);
        var activeOwners = new HashSet<string>(StringComparer.Ordinal);
        var activeBindings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var grant in store.Applications)
        {
            if (grant is null || grant.Request is null || !IsId(grant.CredentialGeneration) ||
                grant.Revision < 1 || !grant.Enabled && grant.FullControl)
                throw new InvalidDataException("Invalid resident application approval.");
            var request = Validate(grant.Request);
            if (!scopes.Add(request.ScopeId) || !digests.Add(request.CredentialSha256) ||
                grant.Enabled && (!activeOwners.Add(request.OwnerSid) || !activeBindings.Add(request.BindingId)))
                throw new InvalidDataException("Conflicting resident application identity or credential.");
        }
        return store;
    }

    public static CortexResidentApplicationStore? ReadForInstallRoot(string installRoot)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Read(ResolvePath(installRoot), RequireBoundary);
    }

    public static CortexResidentApplicationGrant? Find(CortexResidentApplicationStore? store,
        CortexResidentApplicationAuthority authority, bool requireFull = false)
    {
        if (store is null || !IsAuthority(authority)) return null;
        Validate(store);
        if (store.Authority != authority.Authority) return null;
        var grant = store.Applications.SingleOrDefault(item => item.Request.ScopeId == authority.ScopeId);
        return grant is { Enabled: true } && grant.CredentialGeneration == authority.CredentialGeneration &&
            grant.Revision == authority.GrantRevision && grant.Request.OwnerSid == authority.OwnerSid &&
            grant.Request.BindingId == authority.BindingId && (!requireFull || grant.FullControl) ? grant : null;
    }

    /// <summary>Consumes decoded bytes only. Encoding, peer authentication and secret custody belong to the resident protocol boundary.</summary>
    public static CortexResidentApplicationAuthority? Authenticate(CortexResidentApplicationStore? store,
        string scopeId, ReadOnlySpan<byte> decodedSecret)
    {
        if (store is null || !IsId(scopeId) || decodedSecret.Length != 32) return null;
        Validate(store);
        var grant = store.Applications.SingleOrDefault(item => item.Request.ScopeId == scopeId);
        if (grant is not { Enabled: true }) return null;
        Span<byte> digest = stackalloc byte[32];
        var expected = Convert.FromHexString(grant.Request.CredentialSha256);
        try
        {
            SHA256.HashData(decodedSecret, digest);
            if (!CryptographicOperations.FixedTimeEquals(digest, expected)) return null;
            return new(store.Authority, scopeId, grant.CredentialGeneration, grant.Revision,
                grant.Request.OwnerSid, grant.Request.BindingId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    /// <summary>Reads one bounded ordinary public request, pinning its exact bytes rather than a reserialized representation.</summary>
    public static (CortexResidentApplicationRequest Request, string Sha256) ReadPinnedRequest(string path)
    {
        path = RequireCanonicalFilePath(path);
        CortexProductLayout.RejectExistingReparseComponents(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Resident application request is not an ordinary file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 2 or > MaximumRequestBytes)
            throw new InvalidDataException("Resident application request exceeds its size limit.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Resident application request changed while reading.");
        return (ParseRequest(bytes), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    /// <summary>Called only after the fixed elevated product helper attests the request's protected Worker binding and exact signed image.</summary>
    public static CortexResidentApplicationGrant ApproveForInstallRoot(string installRoot,
        CortexResidentApplicationRequest request, bool fullControl, long expectedRevision)
    {
        RequireAdministrator();
        Validate(request);
        RequireWorkerFileBoundary(request.WorkerExecutable);
        CortexResidentApplicationGrant? result = null;
        Update(installRoot, store =>
        {
            var changed = ApplyApproval(store, request, fullControl, expectedRevision,
                Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            result = changed.Applications.Single(item => item.Request.ScopeId == request.ScopeId);
            return changed;
        });
        return result!;
    }

    public static void RevokeForInstallRoot(string installRoot, string scopeId, long expectedRevision, bool fullControlOnly)
    {
        RequireAdministrator();
        Update(installRoot, store => ApplyRevocation(store ??
            throw new InvalidDataException("Resident application is not registered."), scopeId, expectedRevision, fullControlOnly));
    }

    // Pure transformations are deliberately distinct from the protected writer. They cannot create a live grant.
    internal static CortexResidentApplicationStore ApplyApproval(CortexResidentApplicationStore? store,
        CortexResidentApplicationRequest request, bool fullControl, long expectedRevision,
        string newAuthority, string newCredentialGeneration)
    {
        Validate(request);
        if (expectedRevision < 0 || !IsId(newAuthority) || !IsId(newCredentialGeneration))
            throw new InvalidDataException("Invalid resident application approval coordinates.");
        if (store is not null) Validate(store);
        var current = store?.Applications.SingleOrDefault(item => item.Request.ScopeId == request.ScopeId);
        if ((current?.Revision ?? 0) != expectedRevision)
            throw new InvalidDataException("Resident application approval changed; refresh.");
        // Scope IDs are permanently pinned to the entire enrollment request, including the digest.
        if (current is not null && current.Request != request)
            throw new InvalidDataException("Resident application scope is already bound to another enrollment.");
        if (current is { Enabled: false } && current.CredentialGeneration == newCredentialGeneration)
            throw new InvalidDataException("Reapproving a disabled resident application requires a fresh credential generation.");
        var grant = new CortexResidentApplicationGrant(request,
            current is { Enabled: true } ? current.CredentialGeneration : newCredentialGeneration,
            NextRevision(current?.Revision ?? 0), true, fullControl);
        var applications = (store?.Applications ?? []).Where(item => item.Request.ScopeId != request.ScopeId).Append(grant).ToArray();
        return Validate(new CortexResidentApplicationStore(Version, store?.Authority ?? newAuthority, applications));
    }

    internal static CortexResidentApplicationStore ApplyRevocation(CortexResidentApplicationStore store,
        string scopeId, long expectedRevision, bool fullControlOnly)
    {
        Validate(store);
        if (!IsId(scopeId) || expectedRevision < 1) throw new InvalidDataException("Invalid resident application revoke coordinates.");
        var current = store.Applications.SingleOrDefault(item => item.Request.ScopeId == scopeId) ??
            throw new InvalidDataException("Resident application is not registered.");
        if (current.Revision != expectedRevision)
            throw new InvalidDataException("Resident application approval changed; refresh.");
        var changed = current with { Revision = NextRevision(current.Revision), FullControl = false,
            Enabled = fullControlOnly && current.Enabled };
        return Validate(store with { Applications = store.Applications.Select(item => item == current ? changed : item).ToArray() });
    }

    internal static CortexResidentApplicationRequest ParseRequest(ReadOnlyMemory<byte> bytes)
    {
        RequireJson(bytes, MaximumRequestBytes);
        return Validate(JsonSerializer.Deserialize<CortexResidentApplicationRequest>(bytes.Span, Json) ??
            throw new InvalidDataException("Resident application request is empty."));
    }

    internal static CortexResidentApplicationStore ParseStore(ReadOnlyMemory<byte> bytes)
    {
        RequireJson(bytes, MaximumBytes);
        return Validate(JsonSerializer.Deserialize<CortexResidentApplicationStore>(bytes.Span, Json) ??
            throw new InvalidDataException("Resident application registry is empty."));
    }

    internal static CortexResidentApplicationStore? Read(string path, Action<string> boundary) =>
        CortexMachineSettings.Read<CortexResidentApplicationStore?>(path, null, bytes => ParseStore(bytes),
            boundary, MaximumBytes, Subject, FileShare.Read | FileShare.Delete);

    private static void Update(string installRoot, Func<CortexResidentApplicationStore?, CortexResidentApplicationStore> change)
    {
        var path = ResolvePath(installRoot);
        RequireBoundary(path);
        var lockPath = Path.Combine(Path.GetDirectoryName(path)!, ".resident-applications.lock");
        RequireBoundary(lockPath);
        using var held = CreateWriterLock(lockPath);
        RequireBoundary(lockPath);
        var changed = Validate(change(Read(path, RequireBoundary)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(changed, Json);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Resident application registry exceeds its size limit.");
        CortexMachineSettings.Save(path, bytes, (stream, value) => stream.Write(value),
            RequireBoundary, ".resident-grants-");
    }

    private static FileStream CreateWriterLock(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(new SecurityIdentifier("S-1-5-32-544"));
        foreach (var sid in new[] { "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new(new SecurityIdentifier(sid), FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.OpenOrCreate,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
            FileShare.None, 4096, FileOptions.None, security);
    }

    private static string ResolvePath(string root) => CortexMachineSettings.ResolvePath(root, "resident-applications.v1.json");
    private static void RequireBoundary(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        CortexMachineSettings.RequireStoreBoundary(path, Subject);
    }

    private static void RequireAdministrator()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Changing resident application approvals requires explicit Windows elevation.");
    }

    private static string RequireCanonicalFilePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 240 || Path.EndsInDirectorySeparator(path))
            throw new InvalidDataException("A bounded canonical local file path is required.");
        try { return CortexProductLayout.RequireCanonicalAbsoluteDirectory(path, nameof(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("A bounded canonical local file path is required.", error); }
    }

    private static void RequireWorkerFileBoundary(string path)
    {
        CortexProductLayout.RejectExistingReparseComponents(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Resident Worker is not an ordinary executable file.");
    }

    private static long NextRevision(long current)
    {
        if (current == long.MaxValue) throw new InvalidDataException("Resident application approval revision is exhausted.");
        return checked(current + 1);
    }

    private static void RequireJson(ReadOnlyMemory<byte> bytes, int maximumBytes)
    {
        if (bytes.Length is < 2 || bytes.Length > maximumBytes)
            throw new InvalidDataException("Resident application metadata exceeds its bounded format.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate resident application metadata property.");
                    Visit(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Visit(item);
        }
        Visit(document.RootElement);
    }

    public static bool IsId(string? value) => value is { Length: 32 } && value.Any(c => c != '0') &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool IsHash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool IsAuthority(CortexResidentApplicationAuthority? value) => value is not null &&
        IsId(value.Authority) && IsId(value.ScopeId) && IsId(value.CredentialGeneration) && value.GrantRevision >= 1 &&
        IsOwnerSid(value.OwnerSid) && IsId(value.BindingId);

    // Account-shaped SIDs exclude well-known/service SID families. The actual token and protected
    // InstalledUserWorkerBinding, not SID text, distinguish a human user from a domain group.
    private static bool IsOwnerSid(string? value)
    {
        if (value is not { Length: > 0 and <= 184 }) return false;
        var parts = value.Split('-');
        if (parts.Length != 8 || parts[0] != "S" || parts[1] != "1" ||
            !(parts[2] == "5" && parts[3] == "21" || parts[2] == "12" && parts[3] == "1")) return false;
        for (var index = 4; index < parts.Length; index++)
            if (!uint.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                parts[index] != number.ToString(CultureInfo.InvariantCulture)) return false;
        return parts[2] == "5" ? parts[7] != "0" : parts.Skip(4).Any(part => part != "0");
    }
}
