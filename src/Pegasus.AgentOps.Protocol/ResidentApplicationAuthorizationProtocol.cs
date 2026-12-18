using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.AgentOps.Protocol;

/// <summary>Private resident-application handshake. This is not a model tool or MCP request.</summary>
public static class ResidentApplicationAuthorizationProtocol
{
    public const int Version = 2;
    public const int MaximumHandshakeBytes = 16 * 1024;
    public const string ApplicationId = ApplicationAuthorizationProtocol.CerebralApplicationId;
    public const string Mode = "resident-user";
    public const string ApprovalHelperSelector = "--resident-application-control";

    public const string Invalid = "resident_application_invalid";
    public const string Authentication = "resident_application_auth";
    public const string ApprovalRequired = "resident_application_approval_required";
    public const string Unavailable = "resident_application_unavailable";
    public const string Revoked = "resident_application_revoked";
    public const string ScopeChanged = "resident_application_scope_changed";
    public const string Busy = "resident_application_busy";

    private static readonly HashSet<string> CommonFields = new(StringComparer.Ordinal)
        { "version", "applicationId", "mode", "action", "bindingId" };

    /// <summary>Closed per-action admission occurs before any enrollment or credential use.</summary>
    public static ResidentApplicationAuthorizationRequest ParseRequest(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidRequest();
        var properties = value.EnumerateObject().ToArray();
        if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
            throw InvalidRequest();
        if (!value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != Version)
            throw InvalidRequest();
        var application = RequiredString(value, "applicationId");
        var mode = RequiredString(value, "mode");
        var action = RequiredString(value, "action");
        var binding = RequiredString(value, "bindingId");
        if (application != ApplicationId || mode != Mode || !IsBindingId(binding)) throw InvalidRequest();
        var allowed = new HashSet<string>(CommonFields, StringComparer.Ordinal);
        allowed.Add("scopeId");
        if (action == "enroll") allowed.Add("credentialSha256");
        else if (action == "connect") allowed.Add("credential");
        else if (action != "status") throw InvalidRequest();
        if (properties.Any(p => !allowed.Contains(p.Name))) throw InvalidRequest();
        var scope = OptionalString(value, "scopeId");
        if (scope is not null && !IsId(scope) || action != "status" && scope is null) throw InvalidRequest();
        var digest = action == "enroll" ? RequiredString(value, "credentialSha256") : null;
        if (digest is not null && !IsHash(digest)) throw InvalidRequest();
        var credential = action == "connect" ? RequiredString(value, "credential") : null;
        if (credential is not null)
        {
            if (!TryDecodeCredential(credential, out var decoded)) throw InvalidRequest();
            CryptographicOperations.ZeroMemory(decoded);
        }
        return new(Version, application, mode, action, binding, scope, digest, credential);
    }

    public static bool IsId(string? value) => value is { Length: 32 } && value.All(LowerHex) &&
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty;
    public static bool IsHash(string? value) => value is { Length: 64 } && value.All(LowerHex);
    public static bool IsBindingId(string? value) => IsId(value);

    /// <summary>The digest is SHA256 of these decoded32 bytes, never of the encoded text.</summary>
    public static bool TryDecodeCredential(string? value, out byte[] decoded)
    {
        decoded = [];
        if (value is not { Length: 43 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;
        byte[] candidate;
        try { candidate = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "="); }
        catch (FormatException) { return false; }
        var canonical = Convert.ToBase64String(candidate).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (candidate.Length != 32 || canonical != value)
        {
            CryptographicOperations.ZeroMemory(candidate);
            return false;
        }
        decoded = candidate;
        return true;
    }

    public static bool IsState(string value) => value is "absent" or "pending" or "active" or "revoked" or "unavailable";
    public static bool IsError(string? value) => value is null or Invalid or Authentication or ApprovalRequired or
        Unavailable or Revoked or ScopeChanged or Busy;

    private static bool LowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static InvalidDataException InvalidRequest() => new(Invalid);
    private static string RequiredString(JsonElement value, string name) =>
        OptionalString(value, name) ?? throw InvalidRequest();
    private static string? OptionalString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var member)) return null;
        if (member.ValueKind != JsonValueKind.String) throw InvalidRequest();
        return member.GetString();
    }
}

// Only connect carries a secret, inside the mutually authenticated private pipe.
// Do not serialize this request into diagnostics, receipts or a public pending file.
public sealed record ResidentApplicationAuthorizationRequest(
    int Version,
    string ApplicationId,
    string Mode,
    string Action,
    string BindingId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScopeId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential = null);

/// <summary>Public selectors only. The helper derives its admitted path; callers never supply one.</summary>
public sealed record ResidentApplicationApprovalReference(string ScopeId, string RequestSha256, long ExpectedRevision);

/// <summary>Public state, not server attestation or authority. Authenticate the actual OS pipe peer first.</summary>
public sealed record ResidentApplicationAuthorizationResult(
    int Version,
    bool Ok,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Err = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApplicationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BindingId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScopeId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialGeneration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? GrantRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OrdinaryAccess = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FullControl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResidentApplicationApprovalReference? Approval = null);
