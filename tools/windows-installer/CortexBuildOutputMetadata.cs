using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.Cortex.Build;

// Read-only metadata over one actual held output cohort. This does not load
// code, resolve native dependencies, validate a signer or admit a product.
internal sealed class CortexBuildOutputMetadata
{
    // These rows are observations for the fixed metadata walk, not loaded
    // assemblies or admission decisions. Metadata names retain their arity.
    internal sealed record TypeCoordinate(string Namespace, IReadOnlyList<string> Names);
    internal sealed record TypeGraphRow(string Assembly, TypeCoordinate Type, string? ForwardAssembly, bool Definition, bool MultiModule);
    internal sealed record TypeUse(CortexBuildLoadContext.ReferenceIdentity Requested, TypeCoordinate Type);
    internal sealed record ManagedImage(CortexBuildLoadContext.ReferenceIdentity Identity, Guid Mvid,
        IReadOnlyList<CortexBuildLoadContext.ReferenceIdentity> References, IReadOnlyList<TypeUse> Uses,
        IReadOnlyList<TypeGraphRow> Types);

    internal static string IdentityKey(CortexBuildLoadContext.ReferenceIdentity identity) =>
        identity.Name + ", Version=" + identity.Version + ", Culture=" + identity.Culture + ", Token=" + identity.Token;

    // Pure PE metadata inspection. All input bytes come from the corresponding
    // retained object in the real preparation path; the result alone grants no
    // identity, loader or lifetime authority.
    internal static ManagedImage InspectManagedImage(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("Managed metadata exceeds its byte bound.");
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) throw new InvalidDataException("Managed metadata is missing.");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly || reader.AssemblyFiles.Count != 0) throw new InvalidDataException("A single-module assembly is required.");
        var def = reader.GetAssemblyDefinition();
        static void RequireSupportedFlags(AssemblyFlags flags) {
            // PublicKey selects the representation of the blob. Retargetable,
            // WindowsRuntime and all other flags are outside this fixed profile.
            if ((flags & ~AssemblyFlags.PublicKey) != 0)
                throw new InvalidDataException("A managed identity has unsupported assembly flags.");
        }
        RequireSupportedFlags(def.Flags);
        CortexBuildLoadContext.ReferenceIdentity Identity(string name, Version version, StringHandle culture, BlobHandle key, bool fullKey) {
            byte[] blob = reader.GetBlobBytes(key);
            var nameObject = new AssemblyName { Name = name, Version = version, CultureName = culture.IsNil ? "" : reader.GetString(culture) };
            if (fullKey) nameObject.SetPublicKey(blob); else nameObject.SetPublicKeyToken(blob);
            if (string.IsNullOrEmpty(name) || name.Length > 256 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ||
                !string.IsNullOrEmpty(nameObject.CultureName)) throw new InvalidDataException("A managed identity is outside the fixed profile.");
            return new(name, version, nameObject.CultureName ?? "", Convert.ToHexStringLower(nameObject.GetPublicKeyToken() ?? []));
        }
        CortexBuildLoadContext.ReferenceIdentity Reference(AssemblyReferenceHandle handle) {
            var row = reader.GetAssemblyReference(handle);
            RequireSupportedFlags(row.Flags);
            return Identity(reader.GetString(row.Name), row.Version, row.Culture, row.PublicKeyOrToken, (row.Flags & AssemblyFlags.PublicKey) != 0);
        }
        var identity = Identity(reader.GetString(def.Name), def.Version, def.Culture, def.PublicKey, (def.Flags & AssemblyFlags.PublicKey) != 0);
        Guid mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid);
        if (mvid == Guid.Empty) throw new InvalidDataException("A managed image has no module identity.");
        var references = reader.AssemblyReferences.Select(Reference).ToArray();
        if (references.Length > 1024) throw new InvalidDataException("Managed references exceed their bound.");
        var types = new List<TypeGraphRow>();
        var uses = new List<TypeUse>();
        foreach (var handle in reader.TypeDefinitions) {
            var parts = new List<string>(); var seen = new HashSet<TypeDefinitionHandle>(); var cursor = handle; string ns = "";
            while (!cursor.IsNil) {
                if (!seen.Add(cursor) || seen.Count > 64) throw new InvalidDataException("A type definition nesting is cyclic or oversized.");
                var row = reader.GetTypeDefinition(cursor); parts.Add(reader.GetString(row.Name)); ns = reader.GetString(row.Namespace); cursor = row.GetDeclaringType();
            }
            parts.Reverse(); types.Add(new(IdentityKey(identity), new(ns, parts.AsReadOnly()), null, true, false));
            if (types.Count > 131072) throw new InvalidDataException("Managed type definitions exceed their bound.");
        }
        foreach (var handle in reader.ExportedTypes) {
            var parts = new List<string>(); var seen = new HashSet<ExportedTypeHandle>(); var cursor = handle; string ns = ""; EntityHandle target; bool outerForwarder;
            do {
                if (!seen.Add(cursor) || seen.Count > 64) throw new InvalidDataException("An exported type nesting is cyclic or oversized.");
                var row = reader.GetExportedType(cursor); parts.Add(reader.GetString(row.Name)); ns = reader.GetString(row.Namespace); target = row.Implementation;
                outerForwarder = row.IsForwarder;
                cursor = target.Kind == HandleKind.ExportedType ? (ExportedTypeHandle)target : default;
            } while (!cursor.IsNil);
            parts.Reverse();
            bool unsupported = target.Kind != HandleKind.AssemblyReference;
            if (!unsupported && !outerForwarder) throw new InvalidDataException("An exported type does not identify a supported type forwarder.");
            types.Add(new(IdentityKey(identity), new(ns, parts.AsReadOnly()), unsupported ? null : IdentityKey(Reference((AssemblyReferenceHandle)target)), false, unsupported));
            if (types.Count > 131072) throw new InvalidDataException("Managed exported types exceed their bound.");
        }
        foreach (var handle in reader.TypeReferences) {
            var parts = new List<string>(); var seen = new HashSet<TypeReferenceHandle>(); var cursor = handle; string ns = ""; EntityHandle scope;
            do {
                if (!seen.Add(cursor) || seen.Count > 64) throw new InvalidDataException("A type reference nesting is cyclic or oversized.");
                var row = reader.GetTypeReference(cursor); parts.Add(reader.GetString(row.Name)); ns = reader.GetString(row.Namespace); scope = row.ResolutionScope;
                cursor = scope.Kind == HandleKind.TypeReference ? (TypeReferenceHandle)scope : default;
            } while (!cursor.IsNil);
            parts.Reverse();
            var requested = scope.Kind switch {
                HandleKind.AssemblyReference => Reference((AssemblyReferenceHandle)scope),
                HandleKind.ModuleDefinition => identity,
                _ => throw new InvalidDataException("A used type has an unsupported module scope.")
            };
            uses.Add(new(requested, new(ns, parts.AsReadOnly())));
            if (uses.Count > 131072) throw new InvalidDataException("Managed type references exceed their bound.");
        }
        return new(identity, mvid, Array.AsReadOnly(references), uses.AsReadOnly(), types.AsReadOnly());
    }

    internal static IReadOnlyList<TypeGraphRow> WalkTypeForwarders(IReadOnlyList<TypeGraphRow> rows, string assembly, TypeCoordinate type)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(type);
        if (rows.Count > 131072 || string.IsNullOrEmpty(assembly) || assembly.Length > 256 ||
            type.Namespace.Length > 1024 || type.Names.Count is < 1 or > 64 ||
            type.Names.Any(name => string.IsNullOrEmpty(name) || name.Length > 1024))
            throw new InvalidDataException("The used-type metadata exceeds its fixed bounds.");
        var result = new List<TypeGraphRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string current = assembly;
        while (true) {
            if (!seen.Add(current) || seen.Count > 64) throw new InvalidDataException("Type forwarding is cyclic or exceeds its depth bound.");
            TypeGraphRow[] matches = rows.Where(row => row.Assembly == current && row.Type.Namespace == type.Namespace &&
                row.Type.Names.SequenceEqual(type.Names, StringComparer.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("A used type is missing or ambiguous in its retained metadata.");
            TypeGraphRow match = matches[0];
            if (match.MultiModule || match.Definition == (match.ForwardAssembly is not null))
                throw new InvalidDataException("The used type has an unsupported metadata implementation.");
            result.Add(match);
            if (match.Definition) return result.AsReadOnly();
            current = match.ForwardAssembly!;
            if (string.IsNullOrEmpty(current) || current.Length > 256) throw new InvalidDataException("A forwarded assembly name is invalid.");
        }
    }
    internal sealed record ManagedReferenceRow(string Name, Version Version, string Culture, string PublicKeyOrToken, int Flags);
    internal sealed record ManagedImportRow(string Module, string Entry, int Flags);
    internal sealed record ManagedRow(string File, string Name, Version Version, string Culture, string PublicKey, int Flags, Guid Mvid,
        IReadOnlyList<ManagedReferenceRow> References, IReadOnlyList<ManagedImportRow> Imports);
    internal sealed record NativeImportSymbol(string? Name, ushort? Ordinal);
    internal sealed record NativeImportRow(string Module, IReadOnlyList<NativeImportSymbol> Symbols);
    internal sealed record NativeExportRow(string? Name, uint Ordinal, uint AddressRva, string? Forwarder);
    internal sealed record NativeRow(IReadOnlyList<NativeImportRow> Imports, IReadOnlyList<NativeImportRow> DelayImports, IReadOnlyList<NativeExportRow> Exports);
    private static readonly string[] ManagedNames = ["PegasusCortex.Setup", "PegasusCortex.Product", "Microsoft.Data.Sqlite",
        "SQLitePCLRaw.batteries_v2", "SQLitePCLRaw.core", "SQLitePCLRaw.provider.e_sqlite3"];
    private readonly CortexBuildOutputCohort owner;
    internal IReadOnlyList<ManagedRow> Managed { get; }
    internal NativeRow Native { get; }
    internal string Status {
        get {
            GC.KeepAlive(owner);
            return $"Retained metadata: {Managed.Count} managed files, {Native.Imports.Count} native import modules, {Native.DelayImports.Count} delay-import modules, {Native.Exports.Count} export rows; no dependency resolution or product admission.";
        }
    }
    private CortexBuildOutputMetadata(CortexBuildOutputCohort owner, IReadOnlyList<ManagedRow> managed, NativeRow native)
    { this.owner = owner; Managed = managed; Native = native; }

    internal void RequireOwner(CortexBuildOutputCohort candidate)
    {
        if (!ReferenceEquals(owner, candidate)) throw new InvalidOperationException("The metadata belongs to another output cohort.");
    }

    internal static CortexBuildOutputMetadata Prepare(CortexBuildOutputCohort owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        CortexBuildOutputMetadata? result = null;
        owner.WithBorrowedFiles((rows, handles) => {
            if (rows.Count != 11 || handles.Count != rows.Count) throw new InvalidDataException("The held output cohort is incomplete.");
            var files = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rows.Count; i++) if (!files.TryAdd(Path.GetFileName(rows[i].Path), i)) throw new InvalidDataException("Output names collide.");
            string[] expected = ["PegasusCortex.Setup.dll", "PegasusCortex.Product.dll", "PegasusCortex.Setup.deps.json",
                "PegasusCortex.Setup.runtimeconfig.json", "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.batteries_v2.dll", "SQLitePCLRaw.core.dll",
                "SQLitePCLRaw.provider.e_sqlite3.dll", "e_sqlite3.dll", "PegasusCortex.Product.pdb", "PegasusCortex.Setup.pdb"];
            if (!files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected)) throw new InvalidDataException("The fixed output names differ.");
            foreach (string symbol in new[] { "PegasusCortex.Product.pdb", "PegasusCortex.Setup.pdb" }) {
                int index = files[symbol];
                if (rows[index].Bytes < 1 || rows[index].Bytes > 64 * 1024 * 1024 || RandomAccess.GetLength(handles[index]) != rows[index].Bytes)
                    throw new InvalidDataException("A retained symbol file is outside its bound.");
            }
            byte[] Read(string name, int maximum) {
                if (!files.TryGetValue(name, out int index)) throw new InvalidDataException("A fixed output is missing.");
                long length = rows[index].Bytes;
                if (length < 1 || length > maximum || RandomAccess.GetLength(handles[index]) != length)
                    throw new InvalidDataException("A fixed output is outside its metadata bound.");
                byte[] bytes = new byte[checked((int)length)]; int offset = 0;
                while (offset < bytes.Length) {
                    int count = RandomAccess.Read(handles[index], bytes.AsSpan(offset), offset);
                    if (count <= 0) throw new EndOfStreamException("A held output ended before its recorded length.");
                    offset += count;
                }
                if (RandomAccess.GetLength(handles[index]) != length) throw new IOException("A held output length changed.");
                return bytes;
            }
            var managed = new List<ManagedRow>();
            foreach (string name in ManagedNames) managed.Add(ParseManaged(Read(name + ".dll", 64 * 1024 * 1024), name));
            var native = ParseNative(Read("e_sqlite3.dll", 64 * 1024 * 1024));
            RequireOutputJson(Read("PegasusCortex.Setup.deps.json", 1024 * 1024), Read("PegasusCortex.Setup.runtimeconfig.json", 65536));
            result = new CortexBuildOutputMetadata(owner, managed.AsReadOnly(), native);
        });
        return result ?? throw new InvalidOperationException("The actual output metadata was not prepared.");
    }

    private static ManagedRow ParseManaged(byte[] bytes, string expected)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) throw new InvalidDataException("A fixed managed output lacks metadata.");
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) throw new InvalidDataException("A fixed managed output is not an assembly.");
        var assembly = reader.GetAssemblyDefinition();
        string name = reader.GetString(assembly.Name);
        string culture = assembly.Culture.IsNil ? "" : reader.GetString(assembly.Culture);
        string publicKey = Convert.ToHexStringLower(reader.GetBlobBytes(assembly.PublicKey));
        Guid mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid);
        if (name != expected || mvid == Guid.Empty) throw new InvalidDataException("A fixed managed identity differs.");
        var references = new List<ManagedReferenceRow>();
        foreach (var handle in reader.AssemblyReferences) {
            if (references.Count >= 1024) throw new InvalidDataException("Assembly references exceed their bound.");
            var reference = reader.GetAssemblyReference(handle);
            string referenceName = reader.GetString(reference.Name);
            if (string.IsNullOrWhiteSpace(referenceName) || referenceName.Length > 256) throw new InvalidDataException("An assembly reference is invalid.");
            string referenceCulture = reference.Culture.IsNil ? "" : reader.GetString(reference.Culture);
            string key = Convert.ToHexStringLower(reader.GetBlobBytes(reference.PublicKeyOrToken));
            references.Add(new ManagedReferenceRow(referenceName, reference.Version, referenceCulture, key, (int)reference.Flags));
        }
        var imports = new List<ManagedImportRow>();
        foreach (var handle in reader.MethodDefinitions) {
            var method = reader.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
            if (imports.Count >= 8192) throw new InvalidDataException("Managed native declarations exceed their bound.");
            var import = method.GetImport();
            string module = reader.GetString(reader.GetModuleReference(import.Module).Name);
            string entry = reader.GetString(import.Name);
            if (string.IsNullOrWhiteSpace(module) || module.Length > 256 || string.IsNullOrWhiteSpace(entry) || entry.Length > 512)
                throw new InvalidDataException("A managed native declaration is invalid.");
            imports.Add(new ManagedImportRow(module, entry, (int)import.Attributes));
        }
        return new ManagedRow(expected + ".dll", name, assembly.Version, culture, publicKey, (int)assembly.Flags, mvid, references.AsReadOnly(), imports.AsReadOnly());
    }

    // Pure byte parser: returned names are observations, not loader authority.
    internal static NativeRow ParseNative(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("The native image is outside its bound.");
        using var stream = new MemoryStream(bytes, writable: false);
        using var pe = new PEReader(stream);
        var headers = pe.PEHeaders;
        var header = headers.PEHeader ?? throw new InvalidDataException("The native image has no PE header.");
        if (headers.CoffHeader.Machine != Machine.Amd64 || header.Magic != PEMagic.PE32Plus || pe.HasMetadata)
            throw new InvalidDataException("The native image is not the fixed x64 native profile.");
        if (headers.SectionHeaders.Length is < 1 or > 96) throw new InvalidDataException("The native section count is outside its bound.");
        var spans = new List<(ulong Start, ulong End)>();
        foreach (var section in headers.SectionHeaders) {
            if (section.VirtualAddress < 0 || section.PointerToRawData < 0 || section.SizeOfRawData < 0)
                throw new InvalidDataException("A native section is invalid.");
            ulong start = (uint)section.VirtualAddress, size = (uint)section.SizeOfRawData;
            if (start + size > (ulong)uint.MaxValue + 1 || (ulong)(uint)section.PointerToRawData + size > (ulong)bytes.Length)
                throw new InvalidDataException("A native section escapes its file or RVA space.");
            if (size == 0) continue;
            ulong end = start + size;
            if (spans.Any(span => start < span.End && span.Start < end)) throw new InvalidDataException("Native section RVA spans overlap.");
            spans.Add((start, end));
        }
        int Map(uint rva, uint length) {
            int? found = null;
            foreach (var section in headers.SectionHeaders) {
                if (section.VirtualAddress < 0 || section.PointerToRawData < 0 || section.SizeOfRawData < 0) throw new InvalidDataException("A native section is invalid.");
                ulong start = (uint)section.VirtualAddress, rawLength = (uint)section.SizeOfRawData;
                if ((ulong)rva < start) continue;
                ulong delta = (ulong)rva - start;
                if (delta > rawLength || (ulong)length > rawLength - delta) continue;
                ulong offset = (uint)section.PointerToRawData + delta;
                if (offset > (ulong)bytes.Length || (ulong)length > (ulong)bytes.Length - offset) throw new InvalidDataException("A native RVA escapes the file.");
                if (found is not null) throw new InvalidDataException("A native RVA has overlapping section mappings.");
                found = checked((int)offset);
            }
            return found ?? throw new InvalidDataException("A native RVA is not backed by a section.");
        }
        // An export can designate data in a section's zero-filled virtual
        // tail. This check validates an address only; it never reads bytes.
        // Raw alignment padding outside declared VirtualSize is deliberately
        // unsupported. Ambiguous coverage and malformed image bounds refuse.
        void RequireExportAddress(uint rva) {
            uint imageSize = unchecked((uint)header.SizeOfImage);
            if (imageSize == 0 || rva >= imageSize)
                throw new InvalidDataException("A native export address escapes the image.");
            int matches = 0;
            foreach (var section in headers.SectionHeaders) {
                if (section.VirtualAddress < 0 || section.VirtualSize < 0 || section.SizeOfRawData < 0)
                    throw new InvalidDataException("A native virtual section is invalid.");
                ulong start = (uint)section.VirtualAddress;
                ulong size = (uint)section.VirtualSize;
                ulong end = start + size;
                if (end > (ulong)uint.MaxValue + 1 || end > imageSize)
                    throw new InvalidDataException("A native virtual section escapes the image.");
                if ((ulong)rva >= start && (ulong)rva < end) matches++;
            }
            if (matches != 1) throw new InvalidDataException("A native export address has missing or ambiguous section coverage.");
        }
        uint U32(int offset) {
            if (offset < 0 || offset > bytes.Length - 4) throw new InvalidDataException("A native table is truncated.");
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        }
        ushort U16(int offset) {
            if (offset < 0 || offset > bytes.Length - 2) throw new InvalidDataException("A native table is truncated.");
            return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
        }
        ulong U64(int offset) {
            if (offset < 0 || offset > bytes.Length - 8) throw new InvalidDataException("A native table is truncated.");
            return BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
        }
        string Ascii(uint rva, ulong exclusiveEnd = ulong.MaxValue) {
            var chars = new StringBuilder();
            for (uint i = 0; i < 512; i++) {
                if ((ulong)rva + i >= exclusiveEnd) throw new InvalidDataException("A native table name escapes its directory.");
                byte value = bytes[Map(checked(rva + i), 1)];
                if (value == 0) return chars.Length > 0 ? chars.ToString() : throw new InvalidDataException("A native table name is empty.");
                if (value < 0x21 || value > 0x7e || value == (byte)'/' || value == (byte)'\\' || value == (byte)':') throw new InvalidDataException("A native table name is invalid.");
                chars.Append((char)value);
            }
            throw new InvalidDataException("A native table name is unterminated.");
        }
        List<NativeImportRow> DirectoryNames(DirectoryEntry directory, uint size, bool delay) {
            var names = new List<NativeImportRow>();
            int symbolCount = 0;
            if (directory.RelativeVirtualAddress == 0 && directory.Size == 0) return names;
            if (directory.RelativeVirtualAddress <= 0 || directory.Size < size || directory.Size > 1024 * 1024 || directory.Size % size != 0)
                throw new InvalidDataException("A native import directory is invalid.");
            uint baseRva = checked((uint)directory.RelativeVirtualAddress), tableSize = checked((uint)directory.Size);
            _ = Map(baseRva, tableSize);
            bool terminated = false;
            for (uint offset = 0; offset < tableSize; offset += size) {
                int position = Map(checked(baseRva + offset), size); bool empty = true;
                for (uint field = 0; field < size; field += 4) if (U32(position + checked((int)field)) != 0) empty = false;
                if (empty) { terminated = true; break; }
                if (names.Count >= 4096) throw new InvalidDataException("Native imports exceed their bound.");
                if (delay && U32(position) != 1) throw new InvalidDataException("A delay-import address mode is unsupported.");
                string name = Ascii(U32(position + (delay ? 4 : 12)));
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("A native import module is invalid.");
                uint lookup = U32(position + (delay ? 16 : 0));
                if (lookup == 0 && !delay) lookup = U32(position + 16);
                if (lookup == 0) throw new InvalidDataException("A native import lookup table is missing.");
                var symbols = new List<NativeImportSymbol>();
                bool thunkTerminated = false;
                for (uint item = 0; item < 65536; item++) {
                    ulong value = U64(Map(checked(lookup + checked(item * 8)), 8));
                    if (value == 0) { thunkTerminated = true; break; }
                    if (++symbolCount > 65535) throw new InvalidDataException("Native import symbols exceed their bound.");
                    if ((value & 0x8000000000000000UL) != 0) {
                        if ((value & 0x7fffffffffff0000UL) != 0) throw new InvalidDataException("A native ordinal has reserved bits set.");
                        symbols.Add(new NativeImportSymbol(null, checked((ushort)(value & 0xffffUL))));
                    } else {
                        if (value > 0x7fffffffUL) throw new InvalidDataException("A native import name RVA is invalid.");
                        uint hint = checked((uint)value); _ = U16(Map(hint, 2));
                        symbols.Add(new NativeImportSymbol(Ascii(checked(hint + 2)), null));
                    }
                }
                if (!thunkTerminated) throw new InvalidDataException("A native import lookup table is unterminated.");
                names.Add(new NativeImportRow(name, symbols.AsReadOnly()));
            }
            if (!terminated) throw new InvalidDataException("A native import directory is unterminated.");
            return names;
        }
        var imports = DirectoryNames(header.ImportTableDirectory, 20, false);
        var delayImports = DirectoryNames(header.DelayImportTableDirectory, 32, true);
        var exports = new List<NativeExportRow>();
        var export = header.ExportTableDirectory;
        if (export.RelativeVirtualAddress != 0 || export.Size != 0) {
            if (export.RelativeVirtualAddress <= 0 || export.Size < 40 || export.Size > 16 * 1024 * 1024) throw new InvalidDataException("The native export directory is invalid.");
            uint start = checked((uint)export.RelativeVirtualAddress), length = checked((uint)export.Size);
            int table = Map(start, 40); uint ordinalBase = U32(table + 16), count = U32(table + 20), nameCount = U32(table + 24), addresses = U32(table + 28);
            uint namePointers = U32(table + 32), ordinals = U32(table + 36);
            if (count > 65536 || nameCount > 65536 || count != 0 && addresses == 0 || nameCount != 0 && (namePointers == 0 || ordinals == 0))
                throw new InvalidDataException("The native export table is invalid.");
            int addressTable = count == 0 ? 0 : Map(addresses, checked(count * 4));
            int namesTable = nameCount == 0 ? 0 : Map(namePointers, checked(nameCount * 4));
            int ordinalsTable = nameCount == 0 ? 0 : Map(ordinals, checked(nameCount * 2));
            var exportNames = new HashSet<string>(StringComparer.Ordinal);
            var namesByIndex = new Dictionary<ushort, List<string>>();
            for (uint i = 0; i < nameCount; i++) {
                string name = Ascii(U32(checked(namesTable + (int)(i * 4))));
                ushort index = U16(checked(ordinalsTable + (int)(i * 2)));
                if (!exportNames.Add(name) || index >= count)
                    throw new InvalidDataException("A native export name or ordinal is invalid.");
                if (!namesByIndex.TryGetValue(index, out var aliases)) namesByIndex.Add(index, aliases = []);
                aliases.Add(name);
            }
            for (uint i = 0; i < count; i++) {
                uint value = U32(checked(addressTable + (int)(i * 4)));
                uint ordinal = checked(ordinalBase + i);
                string? forwarder = null;
                if ((ulong)value >= start && (ulong)value < (ulong)start + length) {
                    forwarder = Ascii(value, (ulong)start + length);
                    int separator = forwarder.LastIndexOf('.');
                    if (separator <= 0 || separator == forwarder.Length - 1) throw new InvalidDataException("A native export forwarder is invalid.");
                    string symbol = forwarder[(separator + 1)..];
                    if (symbol[0] == '#' && (symbol.Length == 1 || symbol.Skip(1).Any(c => c is < '0' or > '9') ||
                        !ushort.TryParse(symbol.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                        throw new InvalidDataException("A native ordinal forwarder is invalid.");
                } else if (value != 0) RequireExportAddress(value);
                if (i <= ushort.MaxValue && namesByIndex.TryGetValue((ushort)i, out var aliases)) {
                    foreach (string name in aliases) exports.Add(new NativeExportRow(name, ordinal, value, forwarder));
                } else exports.Add(new NativeExportRow(null, ordinal, value, forwarder));
            }
        }
        return new NativeRow(imports.AsReadOnly(), delayImports.AsReadOnly(), exports.AsReadOnly());
    }

    internal static void RequireOutputJson(byte[] deps, byte[] runtime)
    {
        using var depsDoc = JsonDocument.Parse(deps, new JsonDocumentOptions { MaxDepth = 32 });
        using var runtimeDoc = JsonDocument.Parse(runtime, new JsonDocumentOptions { MaxDepth = 16 });
        CheckJson(depsDoc.RootElement, 0); CheckJson(runtimeDoc.RootElement, 0);
        RequireFields(depsDoc.RootElement, "runtimeTarget", "compilationOptions", "targets", "libraries");
        var target = depsDoc.RootElement.GetProperty("runtimeTarget"); RequireFields(target, "name", "signature");
        if (target.GetProperty("name").GetString() != ".NETCoreApp,Version=v10.0/win-x64" || target.GetProperty("signature").GetString() != "")
            throw new InvalidDataException("The fixed runtime target differs.");
        var targets = depsDoc.RootElement.GetProperty("targets");
        RequireFields(targets, ".NETCoreApp,Version=v10.0", ".NETCoreApp,Version=v10.0/win-x64");
        RequireFields(targets.GetProperty(".NETCoreApp,Version=v10.0"));
        RequireFields(depsDoc.RootElement.GetProperty("compilationOptions"));
        string[] libraries = ["PegasusCortex.Setup/2.20261128.2254-a", "Microsoft.Data.Sqlite/10.0.10", "Microsoft.Data.Sqlite.Core/10.0.10",
            "SQLitePCLRaw.bundle_e_sqlite3/2.1.11", "SQLitePCLRaw.core/2.1.11", "SQLitePCLRaw.lib.e_sqlite3/2.1.12",
            "SQLitePCLRaw.provider.e_sqlite3/2.1.11", "Pegasus.Cortex.Product/2.20261128.2254-a", "PegasusCortex.Product/2.0.0.0"];
        RequireFields(targets.GetProperty(".NETCoreApp,Version=v10.0/win-x64"), libraries);
        RequireFields(depsDoc.RootElement.GetProperty("libraries"), libraries);
        var ridTarget = targets.GetProperty(".NETCoreApp,Version=v10.0/win-x64");
        var libraryData = depsDoc.RootElement.GetProperty("libraries");
        foreach (string coordinate in libraries) {
            bool package = coordinate.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) || coordinate.StartsWith("SQLitePCLRaw.", StringComparison.Ordinal);
            bool reference = coordinate == "PegasusCortex.Product/2.0.0.0";
            var library = libraryData.GetProperty(coordinate);
            RequireFields(library, package ? ["type", "serviceable", "sha512", "path", "hashPath"] : ["type", "serviceable", "sha512"]);
            if (library.GetProperty("type").GetString() != (package ? "package" : reference ? "reference" : "project") ||
                library.GetProperty("serviceable").GetBoolean() != package) throw new InvalidDataException("A dependency library kind differs.");
            string hash = library.GetProperty("sha512").GetString() ?? throw new InvalidDataException("A dependency hash is missing.");
            if (package) {
                string[] parts = coordinate.Split('/'); string id = parts[0].ToLowerInvariant(), version = parts[1];
                if (!hash.StartsWith("sha512-", StringComparison.Ordinal) || Convert.FromBase64String(hash[7..]).Length != 64 ||
                    Convert.ToBase64String(Convert.FromBase64String(hash[7..])) != hash[7..] ||
                    library.GetProperty("path").GetString() != id + "/" + version ||
                    library.GetProperty("hashPath").GetString() != id + "." + version + ".nupkg.sha512")
                    throw new InvalidDataException("A dependency package coordinate is invalid.");
            } else if (hash != "") throw new InvalidDataException("A project dependency hash differs.");

            var item = ridTarget.GetProperty(coordinate);
            string[] fields = coordinate switch {
                "PegasusCortex.Setup/2.20261128.2254-a" or "Microsoft.Data.Sqlite.Core/10.0.10" or "SQLitePCLRaw.bundle_e_sqlite3/2.1.11" or "SQLitePCLRaw.provider.e_sqlite3/2.1.11" => ["dependencies", "runtime"],
                "Microsoft.Data.Sqlite/10.0.10" => ["dependencies"],
                "SQLitePCLRaw.lib.e_sqlite3/2.1.12" => ["native"],
                _ => ["runtime"]
            };
            RequireFields(item, fields);
            if (item.TryGetProperty("dependencies", out var dependencyValues)) {
                var expected = coordinate switch {
                    "PegasusCortex.Setup/2.20261128.2254-a" => new Dictionary<string, string> { ["Microsoft.Data.Sqlite"]="10.0.10", ["Pegasus.Cortex.Product"]="2.20261128.2254-a", ["SQLitePCLRaw.lib.e_sqlite3"]="2.1.12", ["PegasusCortex.Product"]="2.0.0.0" },
                    "Microsoft.Data.Sqlite/10.0.10" => new Dictionary<string, string> { ["Microsoft.Data.Sqlite.Core"]="10.0.10", ["SQLitePCLRaw.bundle_e_sqlite3"]="2.1.11", ["SQLitePCLRaw.core"]="2.1.11" },
                    "Microsoft.Data.Sqlite.Core/10.0.10" or "SQLitePCLRaw.provider.e_sqlite3/2.1.11" => new Dictionary<string, string> { ["SQLitePCLRaw.core"]="2.1.11" },
                    "SQLitePCLRaw.bundle_e_sqlite3/2.1.11" => new Dictionary<string, string> { ["SQLitePCLRaw.lib.e_sqlite3"]="2.1.12", ["SQLitePCLRaw.provider.e_sqlite3"]="2.1.11" },
                    _ => throw new InvalidDataException("A dependency graph entry is unsupported.")
                };
                RequireFields(dependencyValues, expected.Keys.ToArray());
                foreach (var (name, version) in expected) if (dependencyValues.GetProperty(name).GetString() != version)
                    throw new InvalidDataException("A dependency graph version differs.");
            }
            foreach (string kind in new[] { "runtime", "native" }) if (item.TryGetProperty(kind, out var assets)) {
                string expectedPath = coordinate switch {
                    "PegasusCortex.Setup/2.20261128.2254-a" => "PegasusCortex.Setup.dll",
                    "Microsoft.Data.Sqlite.Core/10.0.10" => "lib/net8.0/Microsoft.Data.Sqlite.dll",
                    "SQLitePCLRaw.bundle_e_sqlite3/2.1.11" => "lib/netstandard2.0/SQLitePCLRaw.batteries_v2.dll",
                    "SQLitePCLRaw.core/2.1.11" => "lib/netstandard2.0/SQLitePCLRaw.core.dll",
                    "SQLitePCLRaw.lib.e_sqlite3/2.1.12" => "runtimes/win-x64/native/e_sqlite3.dll",
                    "SQLitePCLRaw.provider.e_sqlite3/2.1.11" => "lib/net6.0-windows7.0/SQLitePCLRaw.provider.e_sqlite3.dll",
                    "Pegasus.Cortex.Product/2.20261128.2254-a" or "PegasusCortex.Product/2.0.0.0" => "PegasusCortex.Product.dll",
                    _ => throw new InvalidDataException("A dependency asset is unsupported.")
                };
                RequireFields(assets, expectedPath);
                var asset = assets.GetProperty(expectedPath);
                if (coordinate == "PegasusCortex.Setup/2.20261128.2254-a") RequireFields(asset);
                else if (kind == "native") { RequireFields(asset, "fileVersion"); RequireVersionString(asset.GetProperty("fileVersion")); }
                else { RequireFields(asset, "assemblyVersion", "fileVersion"); RequireVersionString(asset.GetProperty("assemblyVersion")); RequireVersionString(asset.GetProperty("fileVersion")); }
            }
        }
        RequireFields(runtimeDoc.RootElement, "runtimeOptions");
        var options = runtimeDoc.RootElement.GetProperty("runtimeOptions"); RequireFields(options, "tfm", "frameworks", "configProperties");
        if (options.GetProperty("tfm").GetString() != "net10.0") throw new InvalidDataException("The runtime framework differs.");
        var frameworks = options.GetProperty("frameworks");
        if (frameworks.ValueKind != JsonValueKind.Array || frameworks.GetArrayLength() != 2) throw new InvalidDataException("The runtime framework list differs.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var framework in frameworks.EnumerateArray()) {
            RequireFields(framework, "name", "version");
            if (framework.GetProperty("version").GetString() != "10.0.0" || !names.Add(framework.GetProperty("name").GetString() ?? ""))
                throw new InvalidDataException("A runtime framework differs.");
        }
        if (!names.SetEquals(["Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App"])) throw new InvalidDataException("The runtime frameworks differ.");
        RequireFields(options.GetProperty("configProperties"), "System.Reflection.Metadata.MetadataUpdater.IsSupported",
            "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", "CSWINRT_USE_WINDOWS_UI_XAML_PROJECTIONS");
        foreach (var property in options.GetProperty("configProperties").EnumerateObject())
            if (property.Value.ValueKind != JsonValueKind.False) throw new InvalidDataException("A runtime configuration value differs.");
    }

    private static void RequireVersionString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !Version.TryParse(value.GetString(), out _)) throw new InvalidDataException("A dependency version is invalid.");
    }

    private static void CheckJson(JsonElement value, int depth)
    {
        if (depth > 32) throw new InvalidDataException("Metadata JSON exceeds its depth bound.");
        if (value.ValueKind == JsonValueKind.Object) {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in value.EnumerateObject()) {
                if (names.Count >= 10000 || item.Name.Length > 4096 || !names.Add(item.Name)) throw new InvalidDataException("Metadata JSON has invalid object names.");
                CheckJson(item.Value, depth + 1);
            }
        } else if (value.ValueKind == JsonValueKind.Array) {
            if (value.GetArrayLength() > 10000) throw new InvalidDataException("Metadata JSON has an oversized array.");
            foreach (var item in value.EnumerateArray()) CheckJson(item, depth + 1);
        } else if (value.ValueKind == JsonValueKind.String && (value.GetString()?.Length ?? 0) > 4096)
            throw new InvalidDataException("A metadata JSON value is too long.");
    }

    private static void RequireFields(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A metadata JSON object is required.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateObject()) if (!names.Add(item.Name) || !expected.Contains(item.Name, StringComparer.Ordinal))
            throw new InvalidDataException("A metadata JSON field is unknown or duplicated.");
        if (names.Count != expected.Length) throw new InvalidDataException("A metadata JSON object is incomplete.");
    }
}
