using System.Text.RegularExpressions;
using System.Text.Json;

namespace Pegasus.Cortex.Setup;

// Pure transition shared by the native trust executor and its fixtures. The
// executor owns store/registry access and must serialize under the suite mutex.
internal sealed record CortexMachineTrustState(
    string Schema, string Channel, string RootThumbprint, string PublisherThumbprint,
    bool RootInstalledByPegasus, bool PublisherInstalledByPegasus, IReadOnlyList<string> Components);

internal sealed record CortexMachineTrustPlan(
    bool AddRoot, bool AddPublisher, bool RemoveRoot, bool RemovePublisher, CortexMachineTrustState? NextState);

internal static class CortexMachineTrustTransition
{
    internal const string Schema = "pegasus.machine-trust-ownership/1.0";
    internal const string Channel = "Prod Alpha";
    private static readonly Regex Component = new(@"\Apegasus\.[a-z0-9][a-z0-9.-]{1,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Existing machine trust uses a bounded JSON registry value. Treat it as
    // untrusted input even though it normally lives below a protected key.
    internal static CortexMachineTrustState ParseState(ReadOnlyMemory<byte> json, string rootThumbprint, string publisherThumbprint)
    {
        if (json.Length is 0 or > 16384) throw new InvalidDataException("Invalid Pegasus trust state length.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Pegasus trust state.");
        var allowed = new HashSet<string>(StringComparer.Ordinal) {
            "schema", "channel", "rootThumbprint", "publisherThumbprint", "rootInstalledByPegasus", "publisherInstalledByPegasus", "components"
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
                throw new InvalidDataException("Unknown or duplicate Pegasus trust state field.");
        if (seen.Count != allowed.Count) throw new InvalidDataException("Incomplete Pegasus trust state.");
        static string RequiredString(JsonElement parent, string name)
        {
            var item = parent.GetProperty(name);
            if (item.ValueKind != JsonValueKind.String) throw new InvalidDataException("Invalid Pegasus trust state string.");
            return item.GetString() ?? throw new InvalidDataException("Invalid Pegasus trust state string.");
        }
        static bool RequiredBoolean(JsonElement parent, string name)
        {
            var item = parent.GetProperty(name);
            if (item.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid Pegasus trust state flag.");
            return item.GetBoolean();
        }
        var array = root.GetProperty("components");
        if (array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid Pegasus trust owner list.");
        var components = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } value)
                throw new InvalidDataException("Invalid Pegasus trust owner.");
            components.Add(value);
        }
        var state = new CortexMachineTrustState(RequiredString(root, "schema"), RequiredString(root, "channel"),
            RequiredString(root, "rootThumbprint"), RequiredString(root, "publisherThumbprint"),
            RequiredBoolean(root, "rootInstalledByPegasus"), RequiredBoolean(root, "publisherInstalledByPegasus"), components);
        // The pure transition performs the same pin and owner-set checks for all
        // callers; this synthetic add result is discarded and has no side effect.
        _ = Plan(true, "pegasus.cortex", rootThumbprint, publisherThumbprint, state, true, true);
        return state;
    }

    internal static CortexMachineTrustPlan Plan(bool install, string componentId, string rootThumbprint,
        string publisherThumbprint, CortexMachineTrustState? state, bool rootPresent, bool publisherPresent)
    {
        ValidateComponent(componentId);
        var components = new HashSet<string>(StringComparer.Ordinal);
        var rootOwned = false;
        var publisherOwned = false;
        if (state is not null)
        {
            if (state.Schema != Schema || state.Channel != Channel || state.RootThumbprint != rootThumbprint ||
                state.PublisherThumbprint != publisherThumbprint || state.Components is null)
                throw new InvalidDataException("The Pegasus trust ownership state does not match the pinned identity.");
            rootOwned = state.RootInstalledByPegasus;
            publisherOwned = state.PublisherInstalledByPegasus;
            foreach (var item in state.Components)
            {
                ValidateComponent(item);
                if (!components.Add(item)) throw new InvalidDataException("Duplicate Pegasus trust owner.");
            }
        }
        if (install)
        {
            if (rootOwned && !rootPresent || publisherOwned && !publisherPresent)
                throw new InvalidDataException("Pegasus-owned trust is unexpectedly absent.");
            var addRoot = !rootPresent;
            var addPublisher = !publisherPresent;
            components.Add(componentId);
            return new(addRoot, addPublisher, false, false,
                Next(rootOwned || addRoot, publisherOwned || addPublisher));
        }
        components.Remove(componentId);
        return components.Count == 0
            ? new(false, false, rootOwned && rootPresent, publisherOwned && publisherPresent, null)
            : new(false, false, false, false, Next(rootOwned, publisherOwned));

        CortexMachineTrustState Next(bool ownsRoot, bool ownsPublisher) =>
            new(Schema, Channel, rootThumbprint, publisherThumbprint, ownsRoot, ownsPublisher,
                components.Order(StringComparer.Ordinal).ToArray());
    }

    private static void ValidateComponent(string? component)
    {
        if (component is null || !Component.IsMatch(component)) throw new InvalidDataException("Invalid Pegasus trust component.");
    }
}
