namespace Pegasus.Cortex.SetupBootstrap;

// Closed, product-owned forwarding grammar. Paths select UI destinations only;
// they do not authorize a kit or privileged action. /D= is NSIS's final raw tail.
internal sealed class CortexInstallerRequest
{
    private readonly Dictionary<string, string?> options = new(StringComparer.OrdinalIgnoreCase);
    private CortexInstallerRequest() { }
    internal bool Silent => options.ContainsKey("S");
    internal bool CanChooseMaintenanceSource => options.TryGetValue("MAINTENANCE", out var mode) && mode is "modify" or "repair";

    internal static CortexInstallerRequest Parse(string command, string expectedImage)
    {
        if (string.IsNullOrEmpty(command) || command.Length > 20000 || command.Any(char.IsControl))
            throw new InvalidDataException("Invalid installer command line.");
        int end;
        string image;
        if (command[0] == '"')
        {
            end = command.IndexOf('"', 1);
            if (end < 0) throw new InvalidDataException("Incomplete installer image quote.");
            image = command[1..end++];
        }
        else if (command.StartsWith(expectedImage, StringComparison.OrdinalIgnoreCase) &&
            (command.Length == expectedImage.Length || command[expectedImage.Length] == ' '))
        { image = command[..expectedImage.Length]; end = expectedImage.Length; }
        else
        {
            end = command.IndexOf(' '); if (end < 0) end = command.Length;
            image = command[..end];
        }
        var name = Path.GetFileName(expectedImage);
        var matches = Path.IsPathFullyQualified(image)
            ? Path.GetFullPath(image).Equals(expectedImage, StringComparison.OrdinalIgnoreCase)
            : image.Equals(name, StringComparison.OrdinalIgnoreCase) || image.Equals(@".\" + name, StringComparison.OrdinalIgnoreCase);
        if (!matches || end < command.Length && command[end] != ' ') throw new InvalidDataException("Installer image mismatch.");
        while (end < command.Length && command[end] == ' ') end++;
        return ParseTail(command[end..]);
    }

    internal static CortexInstallerRequest ParseTail(string tail)
    {
        if (tail.Length > 4096 || tail.Any(char.IsControl)) throw new InvalidDataException("Installer options exceed their bound.");
        var request = new CortexInstallerRequest();
        var offset = 0;
        while (offset < tail.Length)
        {
            while (offset < tail.Length && tail[offset] == ' ') offset++;
            if (offset == tail.Length) break;
            if (tail.AsSpan(offset).StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
            {
                request.Add("D", AbsolutePath(tail[(offset + 3)..]));
                break;
            }
            string token;
            if (tail[offset] == '"')
            {
                var start = ++offset;
                while (offset < tail.Length && tail[offset] != '"') offset++;
                if (offset == tail.Length) throw new InvalidDataException("Incomplete installer option quote.");
                token = tail[start..offset++];
                if (offset < tail.Length && tail[offset] != ' ') throw new InvalidDataException("Ambiguous installer option quote.");
            }
            else
            {
                var start = offset;
                while (offset < tail.Length && tail[offset] != ' ')
                { if (tail[offset] == '"') throw new InvalidDataException("Ambiguous installer option quote."); offset++; }
                token = tail[start..offset];
            }
            if (token.Length < 2 || token[0] != '/') throw new InvalidDataException("Invalid installer option.");
            int equals = token.IndexOf('=');
            var key = (equals < 0 ? token[1..] : token[1..equals]).ToUpperInvariant();
            var value = equals < 0 ? null : token[(equals + 1)..];
            switch (key)
            {
                case "S" when value is null: request.Add(key, null); break;
                case "TRUST" or "CODEXREGISTER" or "CODEXGUIDANCE" when value is "0" or "1": request.Add(key, value); break;
                case "MAINTENANCE" when value is "modify" or "repair" or "uninstall": request.Add(key, value); break;
                case "CODEXHOME" or "CODEXAGENTS" when value is not null: request.Add(key, AbsolutePath(value)); break;
                default: throw new InvalidDataException("Unknown or malformed installer option.");
            }
        }
        return request;
    }

    internal string ToNsisRawTail()
    {
        var result = new List<string>();
        foreach (string name in new[] { "S", "TRUST", "MAINTENANCE", "CODEXREGISTER", "CODEXGUIDANCE", "CODEXHOME", "CODEXAGENTS" })
        {
            if (!options.TryGetValue(name, out var value)) continue;
            var token = "/" + name + (value is null ? "" : "=" + value);
            result.Add(token.Contains(' ') ? '"' + token + '"' : token);
        }
        if (options.TryGetValue("D", out var path)) result.Add("/D=" + path);
        return string.Join(' ', result);
    }

    private void Add(string name, string? value)
    {
        if (options.Count >= 8 || !options.TryAdd(name, value)) throw new InvalidDataException("Duplicate installer option.");
    }

    private static string AbsolutePath(string path)
    {
        if (path.Length is < 3 or > 240 || path.EndsWith(' ') || path.Contains('"') || path.Any(char.IsControl) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(path)) throw new InvalidDataException("Installer path is not a bounded absolute path.");
        var root = Path.GetPathRoot(path) ?? throw new InvalidDataException("Installer path has no root.");
        if (path[root.Length..].Any(c => c is ':' or '<' or '>' or '|' or '?' or '*') ||
            !Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase) ||
            path.Split(Path.DirectorySeparatorChar).Any(p => p.EndsWith('.') || p.EndsWith(' ')))
            throw new InvalidDataException("Installer path is noncanonical.");
        return path;
    }
}
