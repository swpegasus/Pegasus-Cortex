using Pegasus.InstallerBuild.Shared;

namespace Pegasus.Cortex.Build;

// Pure projection of the fixed NuGet 7.9 global-package extraction profile.
// It admits no archive, output, process or package; the actual owner must
// compare all retained output bytes to the held SDK streams and reject any
// collisions, missing targets and extra files before considering a build.
internal static class CortexNuGetGlobalCacheLayout
{
    internal static string? MapEntry(string packageDirectory, string id, string version, string entry, string nuspec)
    {
        string root = RetainedWindowsPath.RequireCanonicalPath(packageDirectory, false);
        RequireCoordinate(id); RequireCoordinate(version);
        if (string.IsNullOrEmpty(nuspec) || nuspec.IndexOfAny(['/', '\\']) >= 0 ||
            !nuspec.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The actual SDK nuspec coordinate is invalid.");
        if (string.IsNullOrEmpty(entry) || entry.Length > 1024 || entry.Contains('\\') || entry.Contains('%') || entry.StartsWith('/') ||
            entry.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("An archive entry is not a safe relative Windows path.");

        // This lexical admission is deliberately stricter than NuGet's path
        // handling and refuses aliases, ADS and Windows device names.
        string sourceTarget = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, entry.Replace('/', '\\')), false);
        if (!sourceTarget.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An archive entry escaped its held package directory.");

        if (string.Equals(entry, nuspec, StringComparison.Ordinal))
            return RetainedWindowsPath.RequireCanonicalPath(Path.Combine(root, id + ".nuspec"), false);

        string name = Path.GetFileName(sourceTarget);
        string hashName = id + "." + version + ".nupkg.sha512";
        if (name == ".rels" || name == "[Content_Types].xml" || Path.GetExtension(name) == ".psmdcp" ||
            string.Equals(entry, hashName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry, ".nupkg.metadata", StringComparison.OrdinalIgnoreCase))
            return null;
        bool isRoot = entry.IndexOfAny(['/', '\\']) < 0;
        if (isRoot && (entry.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) ||
                       entry.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)))
            return null;
        return sourceTarget;
    }

    private static void RequireCoordinate(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 ||
            value.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_')))
            throw new InvalidDataException("A fixed package coordinate is invalid.");
    }
}
