using System.Security.Cryptography;
using System.Runtime.Loader;
using NuGet.Packaging;
#if PEGASUS_ISOLATED_HASH_READER
using Pegasus.InstallerBuild.IsolatedHashReader;
#else
using Pegasus.InstallerBuild.Shared;
#endif

namespace Pegasus.Cortex.Build;

// Build-only fixed archive custody; no package signer or product authority.
// The future trusted host must first admit the exact SDK NuGet implementation
// and dependencies. This class never accepts a caller verifier, package list,
// content hash, sidecar, or signature verdict.
internal sealed class CortexFixedPackageArchiveInputs : IDisposable
{
    private sealed record Spec(string Id, string Version, string ContentHash);
    private sealed record RuntimeSpec(string Id, string Version, long Bytes, string RawSha512);
    internal sealed record ArchiveRow(string Id, string Version, long Bytes, string RawSha256, string NormalizedHash);
    private static readonly Spec[] Specs = [
        new("microsoft.data.sqlite", "10.0.10", "58JwZ39lCvRXHfV5O6RQfbHEDu8ZsXI7weRoVRR4jrGRxxkS+qyeuGrN2xD+9VYEICApYr0iTSL6PuU+DdsvPg=="),
        new("microsoft.data.sqlite.core", "10.0.10", "TPCs0ldm7AWqcKmp6f/Xr+14sat7hx4rHfRlS4RgCURBH2thEWbAKEyX7cCWr63zVJVOJIJZTg2cBiUXa8ys6g=="),
        new("sqlitepclraw.bundle_e_sqlite3", "2.1.11", "DC4nA7yWnf4UZdgJDF+9Mus4/cb0Y3Sfgi3gDnAoKNAIBwzkskNAbNbyu+u4atT0ruVlZNJfwZmwiEwE5oz9LQ=="),
        new("sqlitepclraw.core", "2.1.11", "PK0GLFkfhZzLQeR3PJf71FmhtHox+U3vcY6ZtswoMjrefkB9k6ErNJEnwXqc5KgXDSjige2XXrezqS39gkpQKA=="),
        new("sqlitepclraw.provider.e_sqlite3", "2.1.11", "Y/0ZkR+r0Cg3DQFuCl1RBnv/tmxpIZRU3HUvelPw6MVaKHwYYR8YNvgs0vuNuXCMvlyJ+Fh88U1D4tah1tt6qw=="),
        new("sqlitepclraw.lib.e_sqlite3", "2.1.12", "fWi8Dbknuhgg72fWinIdjXVaqO1hHL4YBBwVLnr7e1c9TAZwJ0QE38j9syW1hwx6HaqEVTwI+O07WPdZn8Rp0w=="),
        new("microsoft.net.illink.tasks", "10.0.15", "u0WnRcZgBZYHlVFpbe/3Adpmb9rmNJ8/fmEwqc/xjB7fFppq+gfaLJd3Sdaw+J02zV0eP/T9dneQ3Dv5jWw6bw==")
    ];
    private static readonly RuntimeSpec[] RuntimeSpecs = [
        new("microsoft.netcore.app.runtime.win-x64", "10.0.15", 39989758, "MEGAkRGHrAXYA2t/Lo0mDxH+/O5NLqgWTcVh70iOZJTpoOCL/jKfOgDqYoDi3W9WcnviL4DhMl+5lWC8cxttSw=="),
        new("microsoft.windowsdesktop.app.runtime.win-x64", "10.0.15", 39196103, "vUp++3z72ONuBlzCplThiiZHdunYILGH37bfKjzzWG75nsllieq9m63DSGkf6budzAgOXQ9/+jWBeaS4qlUUEw=="),
        new("microsoft.aspnetcore.app.runtime.win-x64", "10.0.15", 12795364, "GbC1BsO6jqVOj7LrAagG7x4Qi9rFt7ylOEHqXmZw+k9zeKMAlt8A4QBHt0C6XDg/cN93LBsL/WWTPEZAnEWJ7g==")
    ];
    private readonly object gate = new();
    private readonly List<IDisposable> held;
    private readonly IReadOnlyList<ArchiveRow> rows;
    private readonly IReadOnlyList<FileStream> archives;
    private readonly IReadOnlyList<PackageArchiveReader> readers;
    private bool disposed, borrowing;
    private CortexFixedPackageArchiveInputs(List<IDisposable> held, IReadOnlyList<FileStream> archives,
        IReadOnlyList<PackageArchiveReader> readers, IReadOnlyList<ArchiveRow> rows)
    { this.held = held; this.archives = archives; this.readers = readers; this.rows = rows; }

    internal static CortexFixedPackageArchiveInputs OpenFixed() => OpenCore(false);
    internal static CortexFixedPackageArchiveInputs OpenProduction() => OpenCore(true);

    private static CortexFixedPackageArchiveInputs OpenCore(bool production)
    {
        string profile = RetainedWindowsPath.RequireCanonicalPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false);
        string packageRoot = Path.Combine(profile, ".nuget", "packages");
        var held = new List<IDisposable>();
        var archives = new List<FileStream>();
        var readers = new List<PackageArchiveReader>();
        var rows = new List<ArchiveRow>();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        try
        {
            var selected = Specs.Select(spec => (spec.Id, spec.Version, ContentHash: (string?)spec.ContentHash, Runtime: (RuntimeSpec?)null))
                .Concat(production ? RuntimeSpecs.Select(spec => (spec.Id, spec.Version, ContentHash: (string?)null, Runtime: (RuntimeSpec?)spec)) :
                    Enumerable.Empty<(string Id, string Version, string? ContentHash, RuntimeSpec? Runtime)>());
            foreach (var spec in selected)
            {
                string path = RetainedWindowsPath.RequireCanonicalPath(Path.Combine(packageRoot, spec.Id, spec.Version, spec.Id + "." + spec.Version + ".nupkg"), false);
                var ancestors = new Stack<string>();
                for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent)) ancestors.Push(parent);
                while (ancestors.TryPop(out var parent)) if (directories.Add(parent)) held.Add(RetainedWindowsPath.OpenDirectory(parent));
                var file = RetainedWindowsPath.OpenRetainedEntry(path, 0x80000000);
                FileStream stream;
                try { RetainedWindowsPath.RequireKind(file, false); stream = new FileStream(file, FileAccess.Read); }
                catch { file.Dispose(); throw; }
                held.Add(stream); archives.Add(stream);
                long length = stream.Length;
                total = checked(total + length);
                if (length is < 1 or > 128 * 1024 * 1024 || total > 512L * 1024 * 1024)
                    throw new InvalidDataException("Fixed package archive size is outside its bound.");
                string raw = Convert.ToHexStringLower(SHA256.HashData(stream));
                stream.Position = 0;
                if (spec.Runtime is not null) {
                    string wholeHash = Convert.ToBase64String(SHA512.HashData(stream));
                    if (length != spec.Runtime.Bytes || !string.Equals(wholeHash, spec.Runtime.RawSha512, StringComparison.Ordinal))
                        throw new InvalidDataException("A fixed runtime archive differs from its published whole-file anchor.");
                    stream.Position = 0;
                }
                // Keep the actual SDK reader with its archive, not just the
                // result string. Reverse disposal releases it before stream.
                var reader = new PackageArchiveReader(stream, leaveStreamOpen: true);
                held.Add(reader); readers.Add(reader);
                string content;
                {
                    // NuGet's content hash normalizes signed archives; it is
                    // distinct from whole-file identity and signature trust.
                    content = reader.GetContentHash(CancellationToken.None);
                    if (spec.ContentHash is not null && !string.Equals(content, spec.ContentHash, StringComparison.Ordinal))
                        throw new InvalidDataException("Fixed package content does not match the lock contract.");
                    byte[] decoded = Convert.FromBase64String(content);
                    if (decoded.Length != 64 || Convert.ToBase64String(decoded) != content)
                        throw new InvalidDataException("The actual normalized package hash is malformed.");
                }
                if (stream.Length != length) throw new IOException("A held package archive changed during admission.");
                stream.Position = 0;
                rows.Add(new(spec.Id, spec.Version, length, raw, content));
            }
            return new(held, Array.AsReadOnly(archives.ToArray()), Array.AsReadOnly(readers.ToArray()), Array.AsReadOnly(rows.ToArray()));
        }
        catch (Exception original)
        {
            var failures = new List<Exception> { original };
            for (int i = held.Count - 1; i >= 0; --i) try { held[i].Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException("Fixed package admission and cleanup failed.", failures);
            throw;
        }
    }

    // Borrow actual streams only while the lifecycle gate is held. Rows are
    // diagnostics, not independently constructible admission authority.
    internal void WithHeldArchives(Action<IReadOnlyList<FileStream>, IReadOnlyList<ArchiveRow>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Package archive borrows cannot be nested.");
            if (archives.Any(file => file.SafeFileHandle.IsClosed || file.SafeFileHandle.IsInvalid)) throw new IOException("Package archive custody is unavailable.");
            borrowing = true;
            try { action(archives, rows); } finally { borrowing = false; }
        }
    }

    // Visits the actual SDK entry streams synchronously. This enumerates
    // archive contents; it is not a package-extraction selection policy.
    internal void VisitHeldEntries(Action<string, string, string, string, Stream> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowing) throw new InvalidOperationException("Package archive borrows cannot be nested.");
            if (readers.Count != rows.Count || archives.Count != rows.Count ||
                archives.Any(file => file.SafeFileHandle.IsClosed || file.SafeFileHandle.IsInvalid))
                throw new IOException("Package archive custody is unavailable.");
            borrowing = true;
            try {
                int count = 0;
                var budget = new ScopedBoundedReadStream.Budget(8L * 1024 * 1024 * 1024);
                for (int i = 0; i < readers.Count; i++) {
                    string nuspec = RequireEntryName(readers[i].GetNuspecFile());
                    foreach (string entry in readers[i].GetFiles()) {
                        if (++count > 20000) throw new InvalidDataException("Archive entries exceed their count bound.");
                        string name = RequireEntryName(entry);
                        ScopedBoundedReadStream.Visit(readers[i].GetStream(name), 512L * 1024 * 1024, budget,
                            stream => visit(rows[i].Id, rows[i].Version, name, nuspec, stream));
                    }
                }
            } finally { borrowing = false; }
        }
    }

    private static string RequireEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 1024 || name.Any(char.IsControl))
            throw new InvalidDataException("An SDK archive entry name is outside its bound.");
        return name;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (borrowing) throw new InvalidOperationException("Package archive custody cannot be released inside its callback.");
            if (disposed) return;
            disposed = true;
            var failures = new List<Exception>();
            for (int i = held.Count - 1; i >= 0; --i) try { held[i].Dispose(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Fixed package custody release failed.", failures);
        }
    }
}

// The public boundary contains BCL types only. It must be compiled into the
// SAME isolated assembly cohort as the implementation above; a Default-context
// helper cannot bind NuGet types merely because another context loaded them.
// This is a fixed, read-only hash qualifier, never package-signer authority.
public sealed class CortexFixedPackageArchiveFacade
{
    private readonly CortexFixedPackageArchiveInputs inputs;
    private CortexFixedPackageArchiveFacade(CortexFixedPackageArchiveInputs inputs) => this.inputs = inputs;

    public static CortexFixedPackageArchiveFacade OpenFixed()
        => OpenCore(false);

    public static CortexFixedPackageArchiveFacade OpenProduction()
        => OpenCore(true);

    private static CortexFixedPackageArchiveFacade OpenCore(bool production)
    {
        var owner = AssemblyLoadContext.GetLoadContext(typeof(CortexFixedPackageArchiveFacade).Assembly);
        if (owner is null || ReferenceEquals(owner, AssemblyLoadContext.Default) ||
            !ReferenceEquals(owner, AssemblyLoadContext.GetLoadContext(typeof(PackageArchiveReader).Assembly)))
            throw new InvalidOperationException("The archive facade and actual SDK reader must share the dedicated context.");
        return new(production ? CortexFixedPackageArchiveInputs.OpenProduction() : CortexFixedPackageArchiveInputs.OpenFixed());
    }

    public string ReaderAssemblyIdentity => typeof(PackageArchiveReader).Assembly.FullName ??
        throw new InvalidOperationException("The actual SDK reader identity is unavailable.");

    public void VisitHeldEntries(Action<string, string, string, string, Stream> visit) => inputs.VisitHeldEntries(visit);

    // Values are derived inside the actual retained archive lease. They are
    // borrowed synchronously and cannot create package authority on their own.
    public void WithHeldNormalizedHashes(Action<IReadOnlyList<string>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        inputs.WithHeldArchives((_, rows) => inspect(Array.AsReadOnly(rows.Select(row =>
            row.Id + "|" + row.Version + "|" + row.NormalizedHash).ToArray())));
    }

    // Borrowed streams remain owned by the one archive lease. Callers may
    // inspect them synchronously, but must not dispose, retain, or write them.
    // The loader retains this facade and its readers until natural host exit;
    // there is intentionally no public release/detach or unload claim.
    public void WithHeldArchives(Action<IReadOnlyList<Stream>, IReadOnlyList<string>> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        inputs.WithHeldArchives((streams, rows) => {
            var diagnostics = Array.AsReadOnly(rows.Select(row =>
                row.Id + "|" + row.Version + "|" + row.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "|" + row.RawSha256).ToArray());
            var borrowed = Array.AsReadOnly(streams.Cast<Stream>().ToArray());
            Exception? failure = null;
            try { inspect(borrowed, diagnostics); }
            catch (Exception error) { failure = error; }
            var errors = new List<Exception>();
            if (failure is not null) errors.Add(failure);
            foreach (var stream in streams) {
                try {
                    if (stream.SafeFileHandle.IsClosed || stream.SafeFileHandle.IsInvalid)
                        throw new IOException("A borrowed archive was closed by its recipient.");
                    stream.Position = 0;
                } catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count > 1) throw new AggregateException("Archive inspection and custody recheck failed.", errors);
            if (errors.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        });
    }
}
