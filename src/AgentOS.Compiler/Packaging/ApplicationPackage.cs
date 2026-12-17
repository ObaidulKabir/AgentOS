using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AgentOS.Language.Ast;
using AgentOS.Language.Csm;

namespace AgentOS.Compiler.Packaging;

/// <summary>A package cannot be built from a module; the message says why.</summary>
public sealed class PackageBuildException(string message) : Exception(message);

/// <summary>A host refused a package before running anything; the message names the entry and the reason (ADR-0045).</summary>
public sealed class PackageRefusedException(string message) : Exception(message);

/// <summary>A built package: its bytes, and what its manifest and lock say. <see cref="Identity"/> is the SHA-256 of its lock.</summary>
public sealed record BuiltPackage(byte[] Bytes, PackageManifest Manifest, PackageLock Lock, string Identity);

/// <summary>
/// An <c>.aopkg</c> a host has checked and opened (ADR-0045): the application read from its canonical CSM, with the manifest
/// and lock that describe it. A host runs <see cref="Module"/>; the sources inside are for provenance only and are never read.
/// </summary>
public sealed record ApplicationPackage(PackageManifest Manifest, PackageLock Lock, string Identity, CompiledModule Module)
{
    private const int MaxEntries = 64;
    private const int MaxEntryBytes = 16 * 1024 * 1024;

    /// <summary>Packages a checked and lowered module with the source it was built from.</summary>
    /// <exception cref="PackageBuildException">The version is not a semantic version, or the module declares no application.</exception>
    public static BuiltPackage Build(ModuleFile module, CompiledModule compiled, string source, string version = PackageLayout.DefaultVersion)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(version);
        if (!PackageLayout.IsVersion(version))
        {
            throw new PackageBuildException($"version '{version}' is not a semantic version, such as 1.2.0 or 0.1.0-beta.1");
        }

        var application = compiled.Nodes.OfType<ApplicationVersionCsm>().FirstOrDefault()
            ?? throw new PackageBuildException($"module '{compiled.ModuleName}' declares no application, so a package of it would have nothing to run");

        var manifest = new PackageManifest(compiled.ModuleName, version, AolCompiler.Edition, application.Name);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [PackageLayout.Csm] = Encoding.UTF8.GetBytes(CanonicalJson.Serialize(compiled)),
            [PackageLayout.Manifest] = PackageFiles.Write(manifest),
            // A checkout's line endings are not part of the source: the CSM is the same either way, and so is the package.
            [PackageLayout.SourceEntry(compiled.ModuleName)] = Encoding.UTF8.GetBytes(source.Replace("\r\n", "\n", StringComparison.Ordinal)),
        };

        // No package registry exists, so every import is a name the deployment binds, and the lock says so (ADR-0045).
        var imports = module.Imports
            .Select(import => import.QualifiedName)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => PackageLayout.EnvironmentBinding, StringComparer.Ordinal);
        var lockFile = new PackageLock(
            PackageLayout.Format,
            AolCompiler.Version,
            CsmSchema.Version,
            files.ToDictionary(file => file.Key, file => Hash(file.Value), StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            imports);
        var lockBytes = PackageFiles.Write(lockFile);
        files[PackageLayout.Lock] = lockBytes;
        return new BuiltPackage(DeterministicZip.Write(files), manifest, lockFile, Hash(lockBytes));
    }

    /// <summary>
    /// Checks a package, then reads its application from the CSM. The entries must be exactly those the lock names, each must
    /// match the hash the lock pins, and the CSM must read as the schema the lock pins.
    /// </summary>
    /// <exception cref="PackageRefusedException">The package fails a check; nothing in it has been run or trusted.</exception>
    public static ApplicationPackage Open(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var entries = ReadEntries(stream);
        if (!entries.TryGetValue(PackageLayout.Lock, out var lockBytes))
        {
            throw new PackageRefusedException($"it has no '{PackageLayout.Lock}'");
        }

        var lockFile = PackageFiles.ReadLock(lockBytes);
        if (lockFile.Format != PackageLayout.Format)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Lock}' is in the format '{lockFile.Format}'; this host reads {PackageLayout.Format}");
        }

        if (lockFile.CsmSchema != CsmSchema.Version)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Lock}' pins the CSM schema '{lockFile.CsmSchema}'; this host reads {CsmSchema.Version}");
        }

        if (lockFile.Dependencies.Count > 0)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Lock}' pins package dependencies, which this host cannot resolve until a package registry exists");
        }

        var foreign = lockFile.Imports.OrderBy(import => import.Key, StringComparer.Ordinal).FirstOrDefault(import => import.Value != PackageLayout.EnvironmentBinding);
        if (foreign.Key is not null)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Lock}' resolves the import '{foreign.Key}' by '{foreign.Value}'; this host binds imports only from its environment");
        }

        foreach (var name in entries.Keys.Where(name => name != PackageLayout.Lock))
        {
            if (name.StartsWith(PackageLayout.ExtensionsFolder, StringComparison.Ordinal))
            {
                throw new PackageRefusedException($"entry '{name}' is an extension, which a host cannot run until extensions are sandboxed");
            }

            if (!lockFile.Entries.ContainsKey(name))
            {
                throw new PackageRefusedException($"entry '{name}' is not named by the lock");
            }
        }

        foreach (var (name, pinned) in lockFile.Entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!entries.TryGetValue(name, out var bytes))
            {
                throw new PackageRefusedException($"entry '{name}', which the lock names, is missing");
            }

            var actual = Hash(bytes);
            if (actual != pinned)
            {
                throw new PackageRefusedException($"entry '{name}' does not match the lock: its SHA-256 is {actual}, and the lock pins {pinned}");
            }
        }

        // Every entry is now what the lock pins. What remains is whether the lock describes a package at all.
        if (!entries.TryGetValue(PackageLayout.Manifest, out var manifestBytes))
        {
            throw new PackageRefusedException($"it has no '{PackageLayout.Manifest}'");
        }

        var manifest = PackageFiles.ReadManifest(manifestBytes);
        string[] layout = [PackageLayout.Csm, PackageLayout.Manifest, PackageLayout.SourceEntry(manifest.Name)];
        var unexpected = lockFile.Entries.Keys.Except(layout, StringComparer.Ordinal).Order(StringComparer.Ordinal).FirstOrDefault();
        if (unexpected is not null)
        {
            throw new PackageRefusedException($"entry '{unexpected}' is not part of a package of '{manifest.Name}', which holds {string.Join(", ", layout)} and {PackageLayout.Lock}");
        }

        var absent = layout.FirstOrDefault(name => !lockFile.Entries.ContainsKey(name));
        if (absent is not null)
        {
            throw new PackageRefusedException($"it has no '{absent}'");
        }

        CompiledModule module;
        try
        {
            module = CsmReader.Read(PackageFiles.Text(entries[PackageLayout.Csm], PackageLayout.Csm));
        }
        catch (CsmFormatException ex)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Csm}' does not read as {CsmSchema.Version}: {ex.Message}");
        }

        if (module.ModuleName != manifest.Name)
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Csm}' holds the module '{module.ModuleName}', but the manifest names '{manifest.Name}'");
        }

        if (!module.Nodes.OfType<ApplicationVersionCsm>().Any(application => application.Name == manifest.Entry))
        {
            throw new PackageRefusedException($"entry '{PackageLayout.Csm}' has no application '{manifest.Entry}', which the manifest names as its entry");
        }

        return new ApplicationPackage(manifest, lockFile, Hash(lockBytes), module);
    }

    /// <summary>The form every hash in a package takes: <c>sha256:</c> and lowercase hex.</summary>
    public static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static SortedDictionary<string, byte[]> ReadEntries(Stream stream)
    {
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new PackageRefusedException($"it is not a ZIP archive: {ex.Message}");
        }

        using (archive)
        {
            if (archive.Entries.Count > MaxEntries)
            {
                throw new PackageRefusedException($"it has {archive.Entries.Count} entries; a package has at most {MaxEntries}");
            }

            var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (entries.ContainsKey(entry.FullName))
                {
                    throw new PackageRefusedException($"entry '{entry.FullName}' appears more than once");
                }

                entries[entry.FullName] = Read(entry);
            }

            return entries;
        }
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxEntryBytes)
        {
            throw new PackageRefusedException($"entry '{entry.FullName}' is larger than {MaxEntryBytes / (1024 * 1024)} MiB");
        }

        try
        {
            using var content = entry.Open();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = content.Read(chunk, 0, chunk.Length)) > 0)
            {
                // The declared length can lie, so the bytes actually read are counted too.
                if (buffer.Length + read > MaxEntryBytes)
                {
                    throw new PackageRefusedException($"entry '{entry.FullName}' is larger than {MaxEntryBytes / (1024 * 1024)} MiB");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new PackageRefusedException($"entry '{entry.FullName}' cannot be read: {ex.Message}");
        }
    }
}
