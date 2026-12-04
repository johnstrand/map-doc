using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MapDoc.Core.ImportExport.Parsers;
using MapDoc.Core.Models;
using TypeDefinition = MapDoc.Core.Models.TypeDefinition;
using PropertyDefinition = MapDoc.Core.Models.PropertyDefinition;
using MetaTypeDefinition = System.Reflection.Metadata.TypeDefinition;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Represents an uploaded file (.dll, .exe, .xml, .zip, or .nupkg) supplied to the .NET binary importer.
/// </summary>
public sealed record DotNetUploadedFile(string FileName, byte[] Content);

/// <summary>
/// Options controlling type discovery, member extraction, and catalog collision behavior when importing .NET binaries.
/// </summary>
public sealed class DotNetImportOptions
{
    public bool IncludeInternalTypes { get; set; }
    public bool IncludePublicFields { get; set; }
    public bool RespectJsonAttributes { get; set; } = true;
    public bool UpdateExistingTypes { get; set; }
    public string TargetNamespace { get; set; } = string.Empty;
    public string NamespacePrefixFrom { get; set; } = string.Empty;
    public string NamespacePrefixTo { get; set; } = string.Empty;
    public IReadOnlyList<TypeDefinition>? ExistingCatalogTypes { get; set; }

    public string ResolveEffectiveNamespace(string? rawNamespace)
    {
        if (!string.IsNullOrWhiteSpace(TargetNamespace))
        {
            return CodeImportHelpers.ResolveNamespace(TargetNamespace, rawNamespace);
        }

        if (!string.IsNullOrWhiteSpace(NamespacePrefixFrom))
        {
            return NamespaceBulkRenamer.ApplyPrefixReplace(rawNamespace, NamespacePrefixFrom, NamespacePrefixTo);
        }

        return rawNamespace?.Trim() ?? string.Empty;
    }
}

/// <summary>
/// Summary metadata for a managed assembly loaded into a <see cref="DotNetAssemblyWorkspace"/>.
/// </summary>
public sealed record DotNetLoadedAssemblyInfo(
    string FileName,
    string AssemblyName,
    string Version,
    string TargetFramework,
    int PublicTypeCount,
    int TotalTypeCount,
    bool HasXmlDocs);

/// <summary>
/// Metadata describing a discoverable class, record, struct, interface, or enum inside a loaded .NET assembly.
/// </summary>
public sealed record DotNetDiscoverableType(
    string Key,
    string AssemblyName,
    string Namespace,
    string Name,
    string QualifiedName,
    TypeDefinitionKind Kind,
    bool IsFlagsEnum,
    bool IsPublic,
    int MemberCount,
    string Description);

/// <summary>
/// Indicates how a resolved .NET type maps against existing catalog entries.
/// </summary>
public enum DotNetResolvedItemStatus
{
    CreateNew = 0,
    ReuseExisting = 1,
    UpdateExisting = 2
}

/// <summary>
/// Represents a single type or enum produced during dependency resolution from a .NET assembly workspace.
/// </summary>
public sealed record DotNetResolvedTypeItem(
    string Key,
    TypeDefinition Type,
    DotNetResolvedItemStatus Status,
    bool IsExplicitlySelected);

/// <summary>
/// Result of resolving one or more selected .NET types and their transitive dependencies.
/// </summary>
public sealed class DotNetImportSelectionResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public List<DotNetResolvedTypeItem> Items { get; init; } = [];
    public List<TypeDefinition> TypesToCreate { get; init; } = [];
    public List<TypeDefinition> TypesToUpdate { get; init; } = [];
    public List<TypeDefinition> ReusedCatalogTypes { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public Guid? PrimaryNavigateTypeId { get; init; }
}

/// <summary>
/// Reads ECMA-335 metadata from uploaded .NET assemblies (.dll / .exe / .nupkg / .zip) and optional XML doc files
/// without executing IL or requiring referenced assemblies to be present.
/// </summary>
public static partial class DotNetAssemblyTypeImporter
{
    private const int MaxArchiveEntries = 512;
    private const long MaxArchiveTotalUncompressedBytes = 128L * 1024 * 1024;

    [GeneratedRegex(@"^net(\d+)\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NetCoreTfmRegex();

    [GeneratedRegex(@"^netcoreapp(\d+)\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NetCoreAppTfmRegex();

    [GeneratedRegex(@"^netstandard(\d+)\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NetStandardTfmRegex();

    [GeneratedRegex(@"^net(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NetFrameworkTfmRegex();

    /// <summary>
    /// Merges newly dropped or selected files into an existing upload list, overwriting matching filenames case-insensitively.
    /// </summary>
    public static List<DotNetUploadedFile> MergeUploadedFiles(
        IReadOnlyList<DotNetUploadedFile>? existing,
        IReadOnlyList<DotNetUploadedFile>? incoming)
    {
        var merged = existing is null ? [] : new List<DotNetUploadedFile>(existing);
        if (incoming is null || incoming.Count == 0)
        {
            return merged;
        }

        foreach (var file in incoming)
        {
            int idx = merged.FindIndex(f => string.Equals(f.FileName, file.FileName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                merged[idx] = file;
            }
            else
            {
                merged.Add(file);
            }
        }

        return merged;
    }

    /// <summary>
    /// Removes a previously uploaded file by case-insensitive filename.
    /// </summary>
    public static List<DotNetUploadedFile> RemoveUploadedFile(
        IReadOnlyList<DotNetUploadedFile>? existing,
        string fileName)
    {
        if (existing is null || existing.Count == 0)
        {
            return [];
        }

        return existing
            .Where(f => !string.Equals(f.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Parses uploaded .NET assemblies, archives, and XML doc files into an inspectable metadata workspace.
    /// </summary>
    public static DotNetAssemblyWorkspace LoadWorkspace(IReadOnlyList<DotNetUploadedFile> files)
    {
        if (files is null || files.Count == 0)
        {
            return DotNetAssemblyWorkspace.CreateError("Select one or more .NET assembly (.dll, .exe), XML doc (.xml), or package (.nupkg, .zip) files.");
        }

        var loadWarnings = new List<string>();
        var directBinaries = new List<CandidateBinary>();
        var archiveBinaries = new List<CandidateBinary>();
        var directXmls = new List<CandidateXml>();
        var archiveXmls = new List<CandidateXml>();

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.FileName) || file.Content is null || file.Content.Length == 0)
            {
                loadWarnings.Add($"Skipped '{file.FileName}': file is empty.");
                continue;
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            switch (ext)
            {
                case ".dll" or ".exe":
                    directBinaries.Add(new CandidateBinary(
                        Path.GetFileName(file.FileName),
                        file.FileName,
                        file.Content,
                        AreaRank: 4,
                        TfmScore: (int.MaxValue, 0, 0),
                        IsDirectUpload: true));
                    break;

                case ".xml":
                    directXmls.Add(new CandidateXml(
                        Path.GetFileName(file.FileName),
                        file.FileName,
                        file.Content,
                        AreaRank: 4,
                        TfmScore: (int.MaxValue, 0, 0),
                        IsDirectUpload: true));
                    break;

                case ".zip" or ".nupkg":
                    ExtractArchiveEntries(file, archiveBinaries, archiveXmls, loadWarnings);
                    break;

                default:
                    loadWarnings.Add($"Ignored unsupported file '{file.FileName}'. Supported formats: .dll, .exe, .xml, .zip, .nupkg.");
                    break;
            }
        }

        var chosenArchiveBinaries = DeduplicateArchiveEntries(archiveBinaries, b => b.FileNameOnly, b => b.AreaRank, b => b.TfmScore);
        var chosenArchiveXmls = DeduplicateArchiveEntries(archiveXmls, x => x.FileNameOnly, x => x.AreaRank, x => x.TfmScore);

        var xmlDocsByAssembly = new Dictionary<string, XmlDocStore>(StringComparer.OrdinalIgnoreCase);
        var allXmlStores = new List<XmlDocStore>();
        foreach (var xmlCandidate in directXmls.Concat(chosenArchiveXmls))
        {
            var store = TryParseXmlDocs(xmlCandidate, loadWarnings);
            if (store is not null)
            {
                xmlDocsByAssembly.TryAdd(store.AssemblyName, store);
                allXmlStores.Add(store);
            }
        }

        var loadedAssemblies = new List<LoadedAssembly>();
        var loadedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in directBinaries.Concat(chosenArchiveBinaries))
        {
            var loaded = TryLoadAssembly(candidate, xmlDocsByAssembly, allXmlStores, loadWarnings);
            if (loaded is null)
            {
                continue;
            }

            if (!loadedAssemblyNames.Add(loaded.AssemblyName))
            {
                loaded.Dispose();
                if (!candidate.IsDirectUpload)
                {
                    continue;
                }
                loadWarnings.Add($"Skipped duplicate assembly '{loaded.AssemblyName}' from '{candidate.DisplayName}'.");
                continue;
            }

            loadedAssemblies.Add(loaded);
        }

        if (loadedAssemblies.Count == 0)
        {
            return DotNetAssemblyWorkspace.CreateError(
                "No valid managed .NET assemblies were found in the uploaded file(s).",
                loadWarnings);
        }

        return new DotNetAssemblyWorkspace(loadedAssemblies, loadWarnings);
    }

    private sealed record CandidateBinary(
        string FileNameOnly,
        string DisplayName,
        byte[] Content,
        int AreaRank,
        (int Family, int Major, int Minor) TfmScore,
        bool IsDirectUpload);

    private sealed record CandidateXml(
        string FileNameOnly,
        string DisplayName,
        byte[] Content,
        int AreaRank,
        (int Family, int Major, int Minor) TfmScore,
        bool IsDirectUpload);

    private static void ExtractArchiveEntries(
        DotNetUploadedFile archiveFile,
        List<CandidateBinary> binaries,
        List<CandidateXml> xmls,
        List<string> warnings)
    {
        try
        {
            using var ms = new MemoryStream(archiveFile.Content, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

            int inspected = 0;
            long totalBytes = 0;

            foreach (var entry in zip.Entries)
            {
                if (++inspected > MaxArchiveEntries)
                {
                    warnings.Add($"Archive '{archiveFile.FileName}' exceeded the {MaxArchiveEntries}-entry limit; remaining entries were skipped.");
                    break;
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (ext is not (".dll" or ".exe" or ".xml"))
                {
                    continue;
                }

                // Skip NuGet satellite resource assemblies and native runtime binaries
                var normalizedPath = entry.FullName.Replace('\\', '/');
                if (normalizedPath.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase) ||
                    normalizedPath.Contains("/native/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.Length > MaxArchiveTotalUncompressedBytes ||
                    totalBytes + entry.Length > MaxArchiveTotalUncompressedBytes)
                {
                    warnings.Add($"Archive '{archiveFile.FileName}' exceeded the {MaxArchiveTotalUncompressedBytes / (1024 * 1024)} MB uncompressed safety limit.");
                    break;
                }

                var bytes = ReadEntryBytesWithCap(entry, MaxArchiveTotalUncompressedBytes - totalBytes);
                if (bytes is null)
                {
                    warnings.Add($"Archive '{archiveFile.FileName}' exceeded the uncompressed safety limit while reading '{entry.FullName}'.");
                    break;
                }

                totalBytes += bytes.Length;

                var (areaRank, tfmScore) = ClassifyArchivePath(normalizedPath);
                var displayName = $"{archiveFile.FileName}/{normalizedPath}";

                if (ext is ".dll" or ".exe")
                {
                    binaries.Add(new CandidateBinary(entry.Name, displayName, bytes, areaRank, tfmScore, IsDirectUpload: false));
                }
                else
                {
                    xmls.Add(new CandidateXml(entry.Name, displayName, bytes, areaRank, tfmScore, IsDirectUpload: false));
                }
            }
        }
        catch (InvalidDataException)
        {
            warnings.Add($"Skipped '{archiveFile.FileName}': archive is corrupt or not a valid .zip/.nupkg file.");
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to inspect archive '{archiveFile.FileName}': {ex.Message}");
        }
    }

    private static byte[]? ReadEntryBytesWithCap(ZipArchiveEntry entry, long remainingCap)
    {
        using var entryStream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = entryStream.Read(chunk, 0, chunk.Length)) > 0)
        {
            readTotal += read;
            if (readTotal > remainingCap)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static (int AreaRank, (int Family, int Major, int Minor) TfmScore) ClassifyArchivePath(string normalizedPath)
    {
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 3 && string.Equals(segments[0], "lib", StringComparison.OrdinalIgnoreCase))
        {
            return (3, ScoreTfm(segments[1]));
        }

        if (segments.Length >= 2 && string.Equals(segments[0], "lib", StringComparison.OrdinalIgnoreCase))
        {
            return (3, (1, 0, 0));
        }

        if (segments.Length >= 3 && string.Equals(segments[0], "ref", StringComparison.OrdinalIgnoreCase))
        {
            return (1, ScoreTfm(segments[1]));
        }

        if (segments.Length >= 1 && string.Equals(segments[0], "runtimes", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 1; i < segments.Length - 1; i++)
            {
                if (string.Equals(segments[i], "lib", StringComparison.OrdinalIgnoreCase) && i + 1 < segments.Length - 1)
                {
                    return (0, ScoreTfm(segments[i + 1]));
                }
            }
            return (0, (0, 0, 0));
        }

        return (2, (1, 0, 0));
    }

    private static (int Family, int Major, int Minor) ScoreTfm(string rawTfm)
    {
        var tfm = rawTfm.Trim();
        int dashIdx = tfm.IndexOf('-');
        if (dashIdx > 0)
        {
            tfm = tfm[..dashIdx];
        }

        var netCoreMatch = NetCoreTfmRegex().Match(tfm);
        if (netCoreMatch.Success &&
            int.TryParse(netCoreMatch.Groups[1].Value, out int maj) &&
            int.TryParse(netCoreMatch.Groups[2].Value, out int min))
        {
            return (5, maj, min);
        }

        var netCoreAppMatch = NetCoreAppTfmRegex().Match(tfm);
        if (netCoreAppMatch.Success &&
            int.TryParse(netCoreAppMatch.Groups[1].Value, out maj) &&
            int.TryParse(netCoreAppMatch.Groups[2].Value, out min))
        {
            return (4, maj, min);
        }

        var netStdMatch = NetStandardTfmRegex().Match(tfm);
        if (netStdMatch.Success &&
            int.TryParse(netStdMatch.Groups[1].Value, out maj) &&
            int.TryParse(netStdMatch.Groups[2].Value, out min))
        {
            return (3, maj, min);
        }

        var netFxMatch = NetFrameworkTfmRegex().Match(tfm);
        if (netFxMatch.Success)
        {
            var digits = netFxMatch.Groups[1].Value;
            int fxMajor = digits.Length >= 1 ? digits[0] - '0' : 0;
            int fxMinor = 0;
            if (digits.Length == 2) fxMinor = (digits[1] - '0') * 10;
            else if (digits.Length >= 3) fxMinor = (digits[1] - '0') * 10 + (digits[2] - '0');
            return (2, fxMajor, fxMinor);
        }

        return (1, 0, 0);
    }

    private static List<T> DeduplicateArchiveEntries<T>(
        List<T> candidates,
        Func<T, string> getFileName,
        Func<T, int> getAreaRank,
        Func<T, (int Family, int Major, int Minor)> getTfmScore)
    {
        return candidates
            .GroupBy(getFileName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(getAreaRank)
                .ThenByDescending(getTfmScore)
                .First())
            .ToList();
    }

    private static XmlDocStore? TryParseXmlDocs(CandidateXml candidate, List<string> warnings)
    {
        try
        {
            using var ms = new MemoryStream(candidate.Content, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var xmlReader = XmlReader.Create(ms, settings);
            var doc = XDocument.Load(xmlReader);

            var asmName = doc.Root?.Element("assembly")?.Element("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(asmName))
            {
                asmName = Path.GetFileNameWithoutExtension(candidate.FileNameOnly);
            }

            var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
            var membersEl = doc.Root?.Element("members");
            if (membersEl is not null)
            {
                foreach (var member in membersEl.Elements("member"))
                {
                    var memberName = member.Attribute("name")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(memberName)) continue;

                    var summaryEl = member.Element("summary");
                    if (summaryEl is null) continue;

                    var cleaned = CleanXmlSummary(summaryEl);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        summaries[memberName] = cleaned;
                    }
                }
            }

            return new XmlDocStore(asmName, summaries);
        }
        catch (Exception)
        {
            warnings.Add($"Skipped XML documentation file '{candidate.DisplayName}': invalid or unreadable XML.");
            return null;
        }
    }

    private static string CleanXmlSummary(XElement summaryEl)
    {
        var sb = new StringBuilder();
        AppendXmlNodeText(summaryEl, sb);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static void AppendXmlNodeText(XNode node, StringBuilder sb)
    {
        if (node is XText textNode)
        {
            sb.Append(textNode.Value);
            return;
        }

        if (node is not XElement el)
        {
            return;
        }

        var localName = el.Name.LocalName.ToLowerInvariant();
        switch (localName)
        {
            case "see" or "seealso":
            {
                var cref = el.Attribute("cref")?.Value;
                if (!string.IsNullOrWhiteSpace(cref))
                {
                    sb.Append(SimplifyXmlCref(cref));
                }
                else if (!string.IsNullOrWhiteSpace(el.Value))
                {
                    sb.Append(el.Value);
                }
                else
                {
                    var langword = el.Attribute("langword")?.Value;
                    if (!string.IsNullOrWhiteSpace(langword))
                    {
                        sb.Append(langword);
                    }
                }
                return;
            }

            case "paramref" or "typeparamref":
            {
                var nameAttr = el.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(nameAttr))
                {
                    sb.Append(nameAttr);
                }
                return;
            }

            case "para" or "br":
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                break;
        }

        foreach (var child in el.Nodes())
        {
            AppendXmlNodeText(child, sb);
        }

        if (localName is "para" or "c" or "code" && sb.Length > 0 && sb[^1] != ' ')
        {
            sb.Append(' ');
        }
    }

    private static string SimplifyXmlCref(string cref)
    {
        var clean = cref.Trim();
        if (clean.Length > 2 && clean[1] == ':')
        {
            clean = clean[2..];
        }
        int parenIdx = clean.IndexOf('(');
        if (parenIdx > 0)
        {
            clean = clean[..parenIdx];
        }
        int tickIdx = clean.IndexOf('`');
        if (tickIdx > 0)
        {
            clean = clean[..tickIdx];
        }
        int dotIdx = clean.LastIndexOf('.');
        return dotIdx >= 0 && dotIdx + 1 < clean.Length ? clean[(dotIdx + 1)..] : clean;
    }

    private static LoadedAssembly? TryLoadAssembly(
        CandidateBinary candidate,
        Dictionary<string, XmlDocStore> xmlDocsByAssembly,
        List<XmlDocStore> allXmlStores,
        List<string> warnings)
    {
        PEReader? peReader = null;
        try
        {
            var immutableBytes = ImmutableCollectionsMarshal.AsImmutableArray(candidate.Content);
            peReader = new PEReader(immutableBytes);

            if (!peReader.HasMetadata)
            {
                peReader.Dispose();
                warnings.Add($"Skipped '{candidate.DisplayName}': native/unmanaged binary with no .NET metadata.");
                return null;
            }

            var mr = peReader.GetMetadataReader();
            if (!mr.IsAssembly)
            {
                peReader.Dispose();
                warnings.Add($"Skipped '{candidate.DisplayName}': module does not contain a managed assembly manifest.");
                return null;
            }

            var asmDef = mr.GetAssemblyDefinition();
            var asmName = mr.GetString(asmDef.Name);
            var version = asmDef.Version.ToString();
            var tfm = ExtractTargetFramework(mr, asmDef);

            xmlDocsByAssembly.TryGetValue(asmName, out var xmlStore);
            var loaded = new LoadedAssembly(
                candidate.DisplayName,
                asmName,
                version,
                tfm,
                peReader,
                mr,
                xmlStore,
                allXmlStores);

            loaded.IndexTypes();
            return loaded;
        }
        catch (BadImageFormatException)
        {
            peReader?.Dispose();
            warnings.Add($"Skipped '{candidate.DisplayName}': not a valid managed .NET assembly.");
            return null;
        }
        catch (Exception ex)
        {
            peReader?.Dispose();
            warnings.Add($"Skipped '{candidate.DisplayName}': failed to read metadata ({ex.Message}).");
            return null;
        }
    }

    private static string ExtractTargetFramework(MetadataReader mr, AssemblyDefinition asmDef)
    {
        foreach (var caHandle in asmDef.GetCustomAttributes())
        {
            var ca = mr.GetCustomAttribute(caHandle);
            if (!MetadataAttrHelper.TryGetAttributeTypeName(mr, ca, out var attrNs, out var attrName))
            {
                continue;
            }

            if (attrNs == "System.Runtime.Versioning" && attrName == "TargetFrameworkAttribute")
            {
                var value = MetadataAttrHelper.TryReadFirstStringArg(mr, ca);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return mr.MetadataVersion;
    }
}

/// <summary>
/// Holds parsed ECMA-335 metadata for one or more uploaded .NET assemblies and resolves selected types + dependencies.
/// </summary>
public sealed class DotNetAssemblyWorkspace : IDisposable
{
    private readonly List<LoadedAssembly> _assemblies;
    private readonly Dictionary<string, LoadedAssembly> _assembliesByName;
    private readonly Dictionary<string, LoadedTypeEntry> _typesByKey;

    public bool Success { get; private init; }
    public string? ErrorMessage { get; private init; }
    public IReadOnlyList<DotNetLoadedAssemblyInfo> Assemblies { get; private init; } = [];
    public IReadOnlyList<string> LoadWarnings { get; private init; } = [];

    private DotNetAssemblyWorkspace()
    {
        _assemblies = [];
        _assembliesByName = new Dictionary<string, LoadedAssembly>(StringComparer.OrdinalIgnoreCase);
        _typesByKey = new Dictionary<string, LoadedTypeEntry>(StringComparer.OrdinalIgnoreCase);
    }

    internal DotNetAssemblyWorkspace(List<LoadedAssembly> assemblies, List<string> loadWarnings)
    {
        _assemblies = assemblies;
        _assembliesByName = assemblies.ToDictionary(a => a.AssemblyName, StringComparer.OrdinalIgnoreCase);
        _typesByKey = new Dictionary<string, LoadedTypeEntry>(StringComparer.OrdinalIgnoreCase);

        var infos = new List<DotNetLoadedAssemblyInfo>(assemblies.Count);
        foreach (var asm in assemblies)
        {
            int pubCount = 0;
            int totalDiscoverable = 0;
            foreach (var entry in asm.DiscoverableEntries)
            {
                _typesByKey[entry.Key] = entry;
                totalDiscoverable++;
                if (entry.IsPublic) pubCount++;
            }

            infos.Add(new DotNetLoadedAssemblyInfo(
                asm.FileName,
                asm.AssemblyName,
                asm.Version,
                asm.TargetFramework,
                pubCount,
                totalDiscoverable,
                asm.PrimaryXmlDocs is not null));
        }

        Success = true;
        Assemblies = infos;
        LoadWarnings = loadWarnings;
    }

    internal static DotNetAssemblyWorkspace CreateError(string errorMessage, List<string>? loadWarnings = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        LoadWarnings = loadWarnings ?? []
    };

    /// <summary>
    /// Returns discoverable types across all loaded assemblies filtered by visibility options.
    /// </summary>
    public List<DotNetDiscoverableType> GetDiscoverableTypes(DotNetImportOptions? options = null)
    {
        if (!Success) return [];
        bool includeInternal = options?.IncludeInternalTypes ?? false;

        return _assemblies
            .SelectMany(a => a.DiscoverableEntries)
            .Where(e => includeInternal || e.IsPublic)
            .Where(e => !e.IsFilteredOutByBaseChain(this))
            .OrderBy(e => e.Namespace, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(e => new DotNetDiscoverableType(
                e.Key,
                e.Assembly.AssemblyName,
                e.Namespace,
                e.DisplayName,
                e.QualifiedName,
                e.IsEnum(this) ? TypeDefinitionKind.Enum : TypeDefinitionKind.Object,
                e.IsFlagsEnum,
                e.IsPublic,
                e.EstimateMemberCount(this, options?.IncludePublicFields ?? false),
                e.XmlSummary))
            .ToList();
    }

    /// <summary>
    /// Resolves the selected type keys along with all transitive dependent types and enums in the loaded workspace.
    /// </summary>
    public DotNetImportSelectionResult ResolveSelection(
        IReadOnlyCollection<string> selectedTypeKeys,
        DotNetImportOptions? options = null)
    {
        if (!Success)
        {
            return new DotNetImportSelectionResult
            {
                Success = false,
                ErrorMessage = ErrorMessage ?? "Workspace failed to load."
            };
        }

        if (selectedTypeKeys is null || selectedTypeKeys.Count == 0)
        {
            return new DotNetImportSelectionResult
            {
                Success = false,
                ErrorMessage = "Select at least one type or enum to import."
            };
        }

        var opts = options ?? new DotNetImportOptions();
        var resolver = new DependencyResolver(this, opts);
        return resolver.Resolve(selectedTypeKeys);
    }

    internal LoadedTypeEntry? FindWorkspaceType(string? targetAssemblyName, string ns, string fullMetaName)
    {
        if (!string.IsNullOrWhiteSpace(targetAssemblyName) &&
            _assembliesByName.TryGetValue(targetAssemblyName, out var exactAsm) &&
            exactAsm.TryFindByFullMetaName(ns, fullMetaName, out var exactEntry))
        {
            return exactEntry;
        }

        foreach (var asm in _assemblies)
        {
            if (asm.TryFindByFullMetaName(ns, fullMetaName, out var fallbackEntry))
            {
                return fallbackEntry;
            }
        }

        return null;
    }

    internal LoadedTypeEntry? TryGetByKey(string key) =>
        _typesByKey.TryGetValue(key, out var entry) ? entry : null;

    public void Dispose()
    {
        foreach (var asm in _assemblies)
        {
            asm.Dispose();
        }
    }
}

internal sealed class XmlDocStore(string assemblyName, Dictionary<string, string> summaries)
{
    public string AssemblyName { get; } = assemblyName;

    public string? FindSummary(string docId) =>
        summaries.TryGetValue(docId, out var text) ? text : null;
}

internal sealed class LoadedAssembly : IDisposable
{
    private readonly PEReader _peReader;
    private readonly Dictionary<string, LoadedTypeEntry> _byFullMetaName = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeDefinitionHandle, LoadedTypeEntry> _byHandle = [];
    private readonly List<XmlDocStore> _allXmlStores;

    public string FileName { get; }
    public string AssemblyName { get; }
    public string Version { get; }
    public string TargetFramework { get; }
    public MetadataReader Reader { get; }
    public XmlDocStore? PrimaryXmlDocs { get; }
    public List<LoadedTypeEntry> AllEntries { get; } = [];
    public List<LoadedTypeEntry> DiscoverableEntries { get; } = [];
    public byte? ModuleNullableContext { get; private set; }

    public LoadedAssembly(
        string fileName,
        string assemblyName,
        string version,
        string targetFramework,
        PEReader peReader,
        MetadataReader reader,
        XmlDocStore? primaryXmlDocs,
        List<XmlDocStore> allXmlStores)
    {
        FileName = fileName;
        AssemblyName = assemblyName;
        Version = version;
        TargetFramework = targetFramework;
        _peReader = peReader;
        Reader = reader;
        PrimaryXmlDocs = primaryXmlDocs;
        _allXmlStores = allXmlStores;
        ModuleNullableContext = MetadataAttrHelper.GetNullableContextFlag(reader, reader.GetModuleDefinition().GetCustomAttributes());
    }

    public void IndexTypes()
    {
        foreach (var handle in Reader.TypeDefinitions)
        {
            var td = Reader.GetTypeDefinition(handle);
            var rawName = Reader.GetString(td.Name);
            if (string.IsNullOrEmpty(rawName) || rawName == "<Module>")
            {
                continue;
            }

            if (MetadataAttrHelper.HasCompilerGeneratedAttribute(Reader, td.GetCustomAttributes()))
            {
                continue;
            }

            if (rawName.StartsWith('<') || rawName.Contains("<>", StringComparison.Ordinal) || rawName.Contains('$'))
            {
                continue;
            }

            var chain = BuildDeclaringChain(handle);
            var outer = chain[0];
            var ns = Reader.GetString(outer.Def.Namespace);

            bool chainHidden = false;
            bool chainAllPublic = true;
            foreach (var node in chain)
            {
                var vis = node.Def.Attributes & TypeAttributes.VisibilityMask;
                if (vis is TypeAttributes.Public or TypeAttributes.NestedPublic)
                {
                    continue;
                }

                if (vis is TypeAttributes.NotPublic or TypeAttributes.NestedAssembly or TypeAttributes.NestedFamORAssem)
                {
                    chainAllPublic = false;
                    continue;
                }

                chainHidden = true;
                break;
            }

            if (chainHidden)
            {
                continue;
            }

            var metaParts = chain.Select(c => Reader.GetString(c.Def.Name)).ToList();
            var fullMetaName = string.Join('+', metaParts);
            var xmlDocTypeName = string.IsNullOrEmpty(ns)
                ? string.Join('.', metaParts)
                : $"{ns}.{string.Join('.', metaParts)}";
            var displayName = string.Join('.', metaParts.Select(StripGenericArity));

            int ownGenericArity = td.GetGenericParameters().Count;
            bool hasUnboundOuterGenerics = ownGenericArity > 0 || chain.Any(c => c.Def.GetGenericParameters().Count > 0);
            bool isStaticClass = (td.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed)) == (TypeAttributes.Abstract | TypeAttributes.Sealed) &&
                                 (td.Attributes & TypeAttributes.Interface) == 0;

            bool isFlags = MetadataAttrHelper.HasFlagsAttribute(Reader, td.GetCustomAttributes());
            var xmlSummary = LookupXmlSummary($"T:{xmlDocTypeName}");
            if (string.IsNullOrWhiteSpace(xmlSummary))
            {
                xmlSummary = MetadataAttrHelper.TryGetDescriptionAttribute(Reader, td.GetCustomAttributes());
            }

            var entry = new LoadedTypeEntry(
                this,
                handle,
                td,
                ns,
                fullMetaName,
                displayName,
                xmlDocTypeName,
                isPublic: chainAllPublic,
                isStaticClass: isStaticClass,
                hasGenericParameters: hasUnboundOuterGenerics,
                isFlagsEnum: isFlags,
                xmlSummary: xmlSummary);

            var lookupKey = string.IsNullOrEmpty(ns) ? fullMetaName : $"{ns}.{fullMetaName}";
            _byFullMetaName[lookupKey] = entry;
            _byHandle[handle] = entry;
            AllEntries.Add(entry);

            if (!isStaticClass && !hasUnboundOuterGenerics)
            {
                DiscoverableEntries.Add(entry);
            }
        }
    }

    public bool TryFindByFullMetaName(string ns, string fullMetaName, out LoadedTypeEntry? entry)
    {
        var key = string.IsNullOrEmpty(ns) ? fullMetaName : $"{ns}.{fullMetaName}";
        return _byFullMetaName.TryGetValue(key, out entry);
    }

    public LoadedTypeEntry? TryFindByHandle(TypeDefinitionHandle handle) =>
        _byHandle.TryGetValue(handle, out var entry) ? entry : null;

    public string LookupXmlSummary(string docId)
    {
        var hit = PrimaryXmlDocs?.FindSummary(docId);
        if (!string.IsNullOrWhiteSpace(hit)) return hit;

        foreach (var store in _allXmlStores)
        {
            if (ReferenceEquals(store, PrimaryXmlDocs)) continue;
            hit = store.FindSummary(docId);
            if (!string.IsNullOrWhiteSpace(hit)) return hit;
        }

        return string.Empty;
    }

    private List<(TypeDefinitionHandle Handle, MetaTypeDefinition Def)> BuildDeclaringChain(TypeDefinitionHandle handle)
    {
        var stack = new List<(TypeDefinitionHandle, MetaTypeDefinition)>();
        var current = handle;
        while (!current.IsNil)
        {
            var def = Reader.GetTypeDefinition(current);
            stack.Add((current, def));
            current = def.GetDeclaringType();
        }
        stack.Reverse();
        return stack;
    }

    internal static string StripGenericArity(string metadataName)
    {
        int tick = metadataName.IndexOf('`');
        return tick > 0 ? metadataName[..tick] : metadataName;
    }

    public void Dispose() => _peReader.Dispose();
}

internal sealed class LoadedTypeEntry
{
    private byte? _effectiveNullableContext;
    private bool _nullableContextComputed;

    public LoadedAssembly Assembly { get; }
    public TypeDefinitionHandle Handle { get; }
    public MetaTypeDefinition Def { get; }
    public string Key { get; }
    public string Namespace { get; }
    public string FullMetaName { get; }
    public string DisplayName { get; }
    public string QualifiedName { get; }
    public string XmlDocTypeName { get; }
    public bool IsPublic { get; }
    public bool IsStaticClass { get; }
    public bool HasGenericParameters { get; }
    public bool IsFlagsEnum { get; }
    public string XmlSummary { get; }

    public LoadedTypeEntry(
        LoadedAssembly assembly,
        TypeDefinitionHandle handle,
        MetaTypeDefinition def,
        string ns,
        string fullMetaName,
        string displayName,
        string xmlDocTypeName,
        bool isPublic,
        bool isStaticClass,
        bool hasGenericParameters,
        bool isFlagsEnum,
        string xmlSummary)
    {
        Assembly = assembly;
        Handle = handle;
        Def = def;
        Namespace = ns;
        FullMetaName = fullMetaName;
        DisplayName = displayName;
        XmlDocTypeName = xmlDocTypeName;
        QualifiedName = string.IsNullOrEmpty(ns) ? displayName : $"{ns}.{displayName}";
        Key = $"{assembly.AssemblyName}::{(string.IsNullOrEmpty(ns) ? fullMetaName : $"{ns}.{fullMetaName}")}";
        IsPublic = isPublic;
        IsStaticClass = isStaticClass;
        HasGenericParameters = hasGenericParameters;
        IsFlagsEnum = isFlagsEnum;
        XmlSummary = xmlSummary;
    }

    public byte? GetEffectiveNullableContext()
    {
        if (_nullableContextComputed) return _effectiveNullableContext;
        _nullableContextComputed = true;

        var mr = Assembly.Reader;
        var current = Handle;
        while (!current.IsNil)
        {
            var td = mr.GetTypeDefinition(current);
            var flag = MetadataAttrHelper.GetNullableContextFlag(mr, td.GetCustomAttributes());
            if (flag.HasValue)
            {
                _effectiveNullableContext = flag;
                return flag;
            }
            current = td.GetDeclaringType();
        }

        _effectiveNullableContext = Assembly.ModuleNullableContext;
        return _effectiveNullableContext;
    }

    public bool IsEnum(DotNetAssemblyWorkspace workspace)
    {
        var (ns, name) = GetImmediateBaseTypeName();
        return ns == "System" && name == "Enum";
    }

    public bool IsValueType(DotNetAssemblyWorkspace workspace)
    {
        var (ns, name) = GetImmediateBaseTypeName();
        return ns == "System" && name is "ValueType" or "Enum";
    }

    public bool IsFilteredOutByBaseChain(DotNetAssemblyWorkspace workspace)
    {
        if (IsStaticClass) return true;

        var current = this;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int depth = 0; depth < 16 && current is not null; depth++)
        {
            if (!visited.Add(current.Key)) break;

            var baseHandle = current.Def.BaseType;
            if (baseHandle.IsNil) break;

            var (targetAsm, ns, metaName) = MetadataAttrHelper.ResolveBaseTypeRef(current.Assembly.Reader, baseHandle);
            if (ns == "System" && metaName is "Delegate" or "MulticastDelegate" or "Attribute" or "Exception")
            {
                return true;
            }

            if (ns == "System" && metaName is "Object" or "ValueType" or "Enum")
            {
                break;
            }

            current = current.ResolveTypeHandleInWorkspace(baseHandle, targetAsm, ns, metaName, workspace);
        }

        return false;
    }

    public int EstimateMemberCount(DotNetAssemblyWorkspace workspace, bool includePublicFields)
    {
        var mr = Assembly.Reader;
        if (IsEnum(workspace))
        {
            int count = 0;
            foreach (var fh in Def.GetFields())
            {
                var fd = mr.GetFieldDefinition(fh);
                if (fd.Attributes.HasFlag(FieldAttributes.Literal) && fd.Attributes.HasFlag(FieldAttributes.Static))
                {
                    count++;
                }
            }
            return count;
        }

        int members = 0;
        foreach (var ph in Def.GetProperties())
        {
            var pd = mr.GetPropertyDefinition(ph);
            var getterHandle = pd.GetAccessors().Getter;
            if (getterHandle.IsNil) continue;
            var getter = mr.GetMethodDefinition(getterHandle);
            if ((getter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                getter.Attributes.HasFlag(MethodAttributes.Static))
            {
                continue;
            }
            members++;
        }

        if (includePublicFields)
        {
            foreach (var fh in Def.GetFields())
            {
                var fd = mr.GetFieldDefinition(fh);
                if ((fd.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public &&
                    !fd.Attributes.HasFlag(FieldAttributes.Static) &&
                    !fd.Attributes.HasFlag(FieldAttributes.Literal) &&
                    !MetadataAttrHelper.HasCompilerGeneratedAttribute(mr, fd.GetCustomAttributes()))
                {
                    members++;
                }
            }
        }

        return members;
    }

    private (string Namespace, string Name) GetImmediateBaseTypeName()
    {
        if (Def.BaseType.IsNil) return (string.Empty, string.Empty);
        var (_, ns, name) = MetadataAttrHelper.ResolveBaseTypeRef(Assembly.Reader, Def.BaseType);
        return (ns, name);
    }

    private LoadedTypeEntry? ResolveTypeHandleInWorkspace(
        EntityHandle handle,
        string? targetAsm,
        string ns,
        string metaName,
        DotNetAssemblyWorkspace workspace)
    {
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            return Assembly.TryFindByHandle((TypeDefinitionHandle)handle);
        }
        return workspace.FindWorkspaceType(targetAsm, ns, metaName);
    }
}

internal abstract record SigType
{
    public abstract bool IsValueTypeNode { get; }
    public abstract string CanonicalKey { get; }

    public sealed record Primitive(PrimitiveTypeCode Code) : SigType
    {
        public override bool IsValueTypeNode => Code is not (PrimitiveTypeCode.String or PrimitiveTypeCode.Object);
        public override string CanonicalKey => $"prim:{Code}";
    }

    public sealed record SzArray(SigType Element) : SigType
    {
        public override bool IsValueTypeNode => false;
        public override string CanonicalKey => $"{Element.CanonicalKey}[]";
    }

    public sealed record MdArray(SigType Element, int Rank) : SigType
    {
        public override bool IsValueTypeNode => false;
        public override string CanonicalKey => $"{Element.CanonicalKey}[,{Rank}]";
    }

    public sealed record NamedType(
        LoadedAssembly SourceAssembly,
        TypeDefinitionHandle? LocalDefHandle,
        string? TargetAssemblyName,
        string Namespace,
        string FullMetaName,
        string DisplayName,
        bool IsValueTypeHint) : SigType
    {
        public override bool IsValueTypeNode => IsValueTypeHint;
        public override string CanonicalKey =>
            $"{TargetAssemblyName ?? SourceAssembly.AssemblyName}:{(string.IsNullOrEmpty(Namespace) ? FullMetaName : $"{Namespace}.{FullMetaName}")}";
    }

    public sealed record GenericInst(NamedType GenericDefinition, ImmutableArray<SigType> TypeArguments) : SigType
    {
        public override bool IsValueTypeNode => GenericDefinition.IsValueTypeNode;
        public override string CanonicalKey =>
            $"{GenericDefinition.CanonicalKey}<{string.Join(",", TypeArguments.Select(a => a.CanonicalKey))}>";
    }

    public sealed record UnboundGenericParam(int Index) : SigType
    {
        public override bool IsValueTypeNode => false;
        public override string CanonicalKey => $"!{Index}";
    }

    public sealed record Unsupported(string Reason) : SigType
    {
        public override bool IsValueTypeNode => false;
        public override string CanonicalKey => $"unsupported:{Reason}";
    }
}

internal readonly record struct GenericContext(ImmutableArray<SigType> TypeArguments);

internal sealed class SigTypeProvider(LoadedAssembly sourceAssembly, DotNetAssemblyWorkspace workspace)
    : ISignatureTypeProvider<SigType, GenericContext>
{
    public SigType GetPrimitiveType(PrimitiveTypeCode typeCode) => new SigType.Primitive(typeCode);

    public SigType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
    {
        var entry = sourceAssembly.TryFindByHandle(handle);
        if (entry is not null)
        {
            bool isVal = rawTypeKind == 0x11 || (rawTypeKind == 0 && entry.IsValueType(workspace));
            return new SigType.NamedType(
                sourceAssembly,
                handle,
                sourceAssembly.AssemblyName,
                entry.Namespace,
                entry.FullMetaName,
                entry.DisplayName,
                isVal);
        }

        var (ns, fullMeta, display) = MetadataAttrHelper.ReadLocalTypeDefinitionChain(reader, handle);
        bool hintVal = rawTypeKind == 0x11 || IsKnownBclValueType(ns, fullMeta);
        return new SigType.NamedType(sourceAssembly, handle, sourceAssembly.AssemblyName, ns, fullMeta, display, hintVal);
    }

    public SigType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var (targetAsm, ns, fullMeta, display) = MetadataAttrHelper.ReadExternalTypeReferenceChain(reader, handle);
        bool isVal = rawTypeKind == 0x11 || (rawTypeKind == 0 && IsKnownBclValueType(ns, fullMeta));
        if (rawTypeKind == 0 && !isVal)
        {
            var wsEntry = workspace.FindWorkspaceType(targetAsm, ns, fullMeta);
            if (wsEntry is not null && wsEntry.IsValueType(workspace))
            {
                isVal = true;
            }
        }

        return new SigType.NamedType(sourceAssembly, null, targetAsm, ns, fullMeta, display, isVal);
    }

    public SigType GetTypeFromSpecification(MetadataReader reader, GenericContext genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
    {
        var spec = reader.GetTypeSpecification(handle);
        return spec.DecodeSignature(this, genericContext);
    }

    public SigType GetSZArrayType(SigType elementType) => new SigType.SzArray(elementType);

    public SigType GetArrayType(SigType elementType, ArrayShape shape) => new SigType.MdArray(elementType, shape.Rank);

    public SigType GetGenericInstantiation(SigType genericType, ImmutableArray<SigType> typeArguments)
    {
        if (genericType is SigType.NamedType named)
        {
            return new SigType.GenericInst(named, typeArguments);
        }
        return new SigType.Unsupported("InvalidGenericInst");
    }

    public SigType GetGenericTypeParameter(GenericContext genericContext, int index)
    {
        if (!genericContext.TypeArguments.IsDefault && index >= 0 && index < genericContext.TypeArguments.Length)
        {
            return genericContext.TypeArguments[index];
        }
        return new SigType.UnboundGenericParam(index);
    }

    public SigType GetGenericMethodParameter(GenericContext genericContext, int index) =>
        new SigType.UnboundGenericParam(index);

    public SigType GetByReferenceType(SigType elementType) => elementType;
    public SigType GetPinnedType(SigType elementType) => elementType;
    public SigType GetModifiedType(SigType modifier, SigType unmodifiedType, bool isRequired) => unmodifiedType;
    public SigType GetPointerType(SigType elementType) => new SigType.Unsupported("Pointer");
    public SigType GetFunctionPointerType(MethodSignature<SigType> signature) => new SigType.Unsupported("FunctionPointer");

    public SigType ResolveEntityHandle(MetadataReader reader, EntityHandle handle, GenericContext context) =>
        handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(reader, context, (TypeSpecificationHandle)handle, 0),
            _ => new SigType.Unsupported("UnknownHandle")
        };

    private static bool IsKnownBclValueType(string ns, string fullMeta) =>
        (ns == "System" && fullMeta is "Guid" or "Decimal" or "DateTime" or "DateTimeOffset" or "DateOnly"
            or "TimeOnly" or "TimeSpan" or "Half" or "Int128" or "UInt128" or "Nullable`1"
            or "Memory`1" or "ReadOnlyMemory`1" or "ArraySegment`1" or "ValueType" or "Enum") ||
        (ns == "System.Numerics" && fullMeta == "BigInteger") ||
        (ns == "System.Text.Json" && fullMeta == "JsonElement");
}

internal sealed class DependencyResolver
{
    private sealed class WorkNode
    {
        public required string Key { get; init; }
        public required LoadedTypeEntry Entry { get; init; }
        public required ImmutableArray<SigType> GenericArgs { get; init; }
        public required string TargetName { get; init; }
        public required string TargetNamespace { get; init; }
        public required bool IsExplicitlySelected { get; set; }
        public required TypeDefinition TypeDef { get; init; }
        public TypeDefinition? ExistingMatch { get; set; }
        public DotNetResolvedItemStatus Status { get; set; }
        public bool Populated { get; set; }
    }

    private static readonly HashSet<string> CollectionTypeNames = new(StringComparer.Ordinal)
    {
        "List`1", "IList`1", "IEnumerable`1", "ICollection`1",
        "IReadOnlyList`1", "IReadOnlyCollection`1", "HashSet`1", "ISet`1",
        "IReadOnlySet`1", "Collection`1", "ObservableCollection`1",
        "ImmutableArray`1", "ImmutableList`1", "ImmutableHashSet`1",
        "Queue`1", "Stack`1"
    };

    private static readonly HashSet<string> DictionaryTypeNames = new(StringComparer.Ordinal)
    {
        "Dictionary`2", "IDictionary`2", "IReadOnlyDictionary`2",
        "ConcurrentDictionary`2", "SortedDictionary`2", "ImmutableDictionary`2",
        "ImmutableSortedDictionary`2"
    };

    private readonly DotNetAssemblyWorkspace _workspace;
    private readonly DotNetImportOptions _options;
    private readonly Dictionary<string, WorkNode> _nodesByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<WorkNode> _queue = new();
    private readonly List<WorkNode> _orderedNodes = [];
    private readonly List<string> _warnings = [];
    private readonly HashSet<string> _warningSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SigTypeProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    public DependencyResolver(DotNetAssemblyWorkspace workspace, DotNetImportOptions options)
    {
        _workspace = workspace;
        _options = options;
    }

    public DotNetImportSelectionResult Resolve(IReadOnlyCollection<string> selectedTypeKeys)
    {
        var explicitOrder = new List<WorkNode>();

        foreach (var rawKey in selectedTypeKeys)
        {
            var key = rawKey.Trim();
            if (string.IsNullOrEmpty(key)) continue;

            var entry = _workspace.TryGetByKey(key);
            if (entry is null)
            {
                AddWarning($"Selected type '{key}' was not found in the loaded assemblies.");
                continue;
            }

            var node = GetOrEnqueueNode(entry, ImmutableArray<SigType>.Empty, isExplicit: true);
            explicitOrder.Add(node);
        }

        if (_orderedNodes.Count == 0)
        {
            return new DotNetImportSelectionResult
            {
                Success = false,
                ErrorMessage = "None of the selected types could be found in the loaded assemblies.",
                Warnings = _warnings
            };
        }

        while (_queue.Count > 0)
        {
            var current = _queue.Dequeue();
            if (current.Populated) continue;
            current.Populated = true;
            if (current.Status == DotNetResolvedItemStatus.ReuseExisting) continue;
            PopulateNode(current);
        }

        NormalizeAndSyncNodes();

        var items = new List<DotNetResolvedTypeItem>(_orderedNodes.Count);
        var toCreate = new List<TypeDefinition>();
        var toUpdate = new List<TypeDefinition>();
        var reused = new List<TypeDefinition>();

        foreach (var node in _orderedNodes)
        {
            var effectiveType = node.Status == DotNetResolvedItemStatus.ReuseExisting && node.ExistingMatch is not null
                ? node.ExistingMatch
                : node.TypeDef;

            items.Add(new DotNetResolvedTypeItem(node.Key, effectiveType, node.Status, node.IsExplicitlySelected));

            switch (node.Status)
            {
                case DotNetResolvedItemStatus.CreateNew:
                    toCreate.Add(node.TypeDef);
                    break;
                case DotNetResolvedItemStatus.UpdateExisting:
                    toUpdate.Add(node.TypeDef);
                    break;
                case DotNetResolvedItemStatus.ReuseExisting:
                    if (node.ExistingMatch is not null)
                    {
                        reused.Add(node.ExistingMatch);
                    }
                    break;
            }
        }

        Guid? primaryNavId = explicitOrder.Count > 0
            ? (explicitOrder[0].Status == DotNetResolvedItemStatus.ReuseExisting && explicitOrder[0].ExistingMatch is not null
                ? explicitOrder[0].ExistingMatch!.Id
                : explicitOrder[0].TypeDef.Id)
            : items.FirstOrDefault()?.Type.Id;

        return new DotNetImportSelectionResult
        {
            Success = true,
            Items = items,
            TypesToCreate = toCreate,
            TypesToUpdate = toUpdate,
            ReusedCatalogTypes = reused,
            Warnings = _warnings,
            PrimaryNavigateTypeId = primaryNavId
        };
    }

    private WorkNode GetOrEnqueueNode(LoadedTypeEntry entry, ImmutableArray<SigType> genericArgs, bool isExplicit)
    {
        var canonicalKey = genericArgs.IsDefaultOrEmpty
            ? entry.Key
            : $"{entry.Key}<{string.Join(",", genericArgs.Select(a => a.CanonicalKey))}>";

        if (_nodesByKey.TryGetValue(canonicalKey, out var existingNode))
        {
            if (isExplicit)
            {
                existingNode.IsExplicitlySelected = true;
            }
            return existingNode;
        }

        var targetNs = _options.ResolveEffectiveNamespace(entry.Namespace);
        var targetName = genericArgs.IsDefaultOrEmpty
            ? entry.DisplayName
            : FormatClosedGenericName(entry.DisplayName, genericArgs);

        bool isEnum = entry.IsEnum(_workspace);
        var targetKind = isEnum ? TypeDefinitionKind.Enum : TypeDefinitionKind.Object;
        var catalogMatch = FindExistingCatalogMatch(targetNs, targetName, targetKind);

        DotNetResolvedItemStatus status;
        Guid typeId;
        string tags = string.Empty;

        if (catalogMatch is not null)
        {
            status = _options.UpdateExistingTypes
                ? DotNetResolvedItemStatus.UpdateExisting
                : DotNetResolvedItemStatus.ReuseExisting;
            typeId = catalogMatch.Id;
            tags = catalogMatch.Tags;
        }
        else
        {
            status = DotNetResolvedItemStatus.CreateNew;
            typeId = Guid.NewGuid();
        }

        var typeDef = new TypeDefinition
        {
            Id = typeId,
            Kind = targetKind,
            IsFlagsEnum = isEnum && entry.IsFlagsEnum,
            Name = CodeImportHelpers.Truncate(targetName, 200),
            Namespace = CodeImportHelpers.Truncate(targetNs, 200),
            Tags = tags,
            Description = CodeImportHelpers.Truncate(entry.XmlSummary, 4000)
        };

        var node = new WorkNode
        {
            Key = canonicalKey,
            Entry = entry,
            GenericArgs = genericArgs,
            TargetName = targetName,
            TargetNamespace = targetNs,
            IsExplicitlySelected = isExplicit,
            TypeDef = typeDef,
            ExistingMatch = catalogMatch,
            Status = status
        };

        _nodesByKey[canonicalKey] = node;
        _orderedNodes.Add(node);
        _queue.Enqueue(node);
        return node;
    }

    private void PopulateNode(WorkNode node)
    {
        if (node.Entry.IsEnum(_workspace))
        {
            PopulateEnumMembers(node);
            return;
        }

        var existingPropsByName = node.Status == DotNetResolvedItemStatus.UpdateExisting && node.ExistingMatch is not null
            ? node.ExistingMatch.Properties.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase)
            : null;

        var collectedProps = new List<PropertyDefinition>();
        var seenPropNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Flatten inherited base class / base interface properties first, then own members
        var visitedChain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectMembersRecursive(
            node.Entry,
            node.GenericArgs,
            node.TypeDef,
            isRootType: true,
            visitedChain,
            collectedProps,
            seenPropNames,
            existingPropsByName);

        node.TypeDef.Properties = collectedProps;
    }

    private void PopulateEnumMembers(WorkNode node)
    {
        var mr = node.Entry.Assembly.Reader;
        var members = new List<EnumMemberDefinition>();

        foreach (var fieldHandle in node.Entry.Def.GetFields())
        {
            var field = mr.GetFieldDefinition(fieldHandle);
            if (!field.Attributes.HasFlag(FieldAttributes.Literal) ||
                !field.Attributes.HasFlag(FieldAttributes.Static))
            {
                continue;
            }

            var memberName = mr.GetString(field.Name);
            if (string.IsNullOrWhiteSpace(memberName)) continue;

            long numericValue = 0;
            var constHandle = field.GetDefaultValue();
            if (!constHandle.IsNil)
            {
                numericValue = ReadEnumConstantValue(mr, constHandle);
            }

            var doc = node.Entry.Assembly.LookupXmlSummary($"F:{node.Entry.XmlDocTypeName}.{memberName}");
            if (string.IsNullOrWhiteSpace(doc))
            {
                doc = MetadataAttrHelper.TryGetDescriptionAttribute(mr, field.GetCustomAttributes());
            }

            members.Add(new EnumMemberDefinition
            {
                Name = CodeImportHelpers.Truncate(memberName, 200),
                Value = numericValue,
                Description = CodeImportHelpers.Truncate(doc, 2000)
            });
        }

        node.TypeDef.EnumMembers = members;
    }

    private void CollectMembersRecursive(
        LoadedTypeEntry entry,
        ImmutableArray<SigType> genericArgs,
        TypeDefinition ownerType,
        bool isRootType,
        HashSet<string> visitedChain,
        List<PropertyDefinition> destination,
        HashSet<string> seenPropNames,
        Dictionary<string, PropertyDefinition>? existingPropsByName)
    {
        var chainKey = genericArgs.IsDefaultOrEmpty
            ? entry.Key
            : $"{entry.Key}<{string.Join(",", genericArgs.Select(a => a.CanonicalKey))}>";
        if (!visitedChain.Add(chainKey))
        {
            return;
        }

        var mr = entry.Assembly.Reader;
        var provider = GetProvider(entry.Assembly);
        var genCtx = new GenericContext(genericArgs);

        // 1. Recurse into base class (or base interfaces for interfaces)
        if (entry.Def.Attributes.HasFlag(TypeAttributes.Interface))
        {
            foreach (var ifaceImplHandle in entry.Def.GetInterfaceImplementations())
            {
                var ifaceImpl = mr.GetInterfaceImplementation(ifaceImplHandle);
                var baseSig = provider.ResolveEntityHandle(mr, ifaceImpl.Interface, genCtx);
                AppendBaseTypeMembers(baseSig, entry.DisplayName, ownerType, visitedChain, destination, seenPropNames, existingPropsByName);
            }
        }
        else if (!entry.Def.BaseType.IsNil)
        {
            var baseSig = provider.ResolveEntityHandle(mr, entry.Def.BaseType, genCtx);
            AppendBaseTypeMembers(baseSig, entry.DisplayName, ownerType, visitedChain, destination, seenPropNames, existingPropsByName);
        }

        // 2. Own declared properties & optional public fields
        var entryDefaultNullable = entry.GetEffectiveNullableContext();
        var ownProps = new List<PropertyDefinition>();

        foreach (var propHandle in entry.Def.GetProperties())
        {
            var propDef = mr.GetPropertyDefinition(propHandle);
            var accessors = propDef.GetAccessors();
            if (accessors.Getter.IsNil) continue;

            var getter = mr.GetMethodDefinition(accessors.Getter);
            if ((getter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                getter.Attributes.HasFlag(MethodAttributes.Static))
            {
                continue;
            }

            if (MetadataAttrHelper.HasCompilerGeneratedAttribute(mr, propDef.GetCustomAttributes()))
            {
                continue;
            }

            var propSig = propDef.DecodeSignature(provider, genCtx);
            if (propSig.ParameterTypes.Length > 0)
            {
                // Skip indexers (e.g. this[int index])
                continue;
            }

            var rawPropName = mr.GetString(propDef.Name);
            if (string.IsNullOrWhiteSpace(rawPropName)) continue;

            if (ShouldIgnoreByJsonAttributes(mr, propDef.GetCustomAttributes()))
            {
                continue;
            }

            var effectiveName = ResolveEffectiveMemberName(mr, propDef.GetCustomAttributes(), rawPropName);
            if (!seenPropNames.Add(effectiveName))
            {
                continue;
            }

            var nrtInfo = MetadataAttrHelper.GetMemberNullability(
                mr,
                propDef.GetCustomAttributes(),
                getter.GetCustomAttributes(),
                GetReturnParameterAttributes(mr, getter),
                entryDefaultNullable);

            var doc = entry.Assembly.LookupXmlSummary($"P:{entry.XmlDocTypeName}.{rawPropName}");
            if (string.IsNullOrWhiteSpace(doc))
            {
                doc = MetadataAttrHelper.TryGetDescriptionAttribute(mr, propDef.GetCustomAttributes());
            }

            var propModel = BuildPropertyDefinition(
                mr,
                propDef.GetCustomAttributes(),
                ownerType,
                effectiveName,
                propSig.ReturnType,
                nrtInfo,
                doc,
                existingPropsByName);

            ownProps.Add(propModel);
        }

        if (_options.IncludePublicFields)
        {
            foreach (var fieldHandle in entry.Def.GetFields())
            {
                var fieldDef = mr.GetFieldDefinition(fieldHandle);
                if ((fieldDef.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public ||
                    fieldDef.Attributes.HasFlag(FieldAttributes.Static) ||
                    fieldDef.Attributes.HasFlag(FieldAttributes.Literal))
                {
                    continue;
                }

                if (MetadataAttrHelper.HasCompilerGeneratedAttribute(mr, fieldDef.GetCustomAttributes()))
                {
                    continue;
                }

                var rawFieldName = mr.GetString(fieldDef.Name);
                if (string.IsNullOrWhiteSpace(rawFieldName)) continue;

                if (ShouldIgnoreByJsonAttributes(mr, fieldDef.GetCustomAttributes()))
                {
                    continue;
                }

                var effectiveName = ResolveEffectiveMemberName(mr, fieldDef.GetCustomAttributes(), rawFieldName);
                if (!seenPropNames.Add(effectiveName))
                {
                    continue;
                }

                var fieldSig = fieldDef.DecodeSignature(provider, genCtx);
                var nrtInfo = MetadataAttrHelper.GetMemberNullability(
                    mr,
                    fieldDef.GetCustomAttributes(),
                    null,
                    null,
                    entryDefaultNullable);

                var doc = entry.Assembly.LookupXmlSummary($"F:{entry.XmlDocTypeName}.{rawFieldName}");
                if (string.IsNullOrWhiteSpace(doc))
                {
                    doc = MetadataAttrHelper.TryGetDescriptionAttribute(mr, fieldDef.GetCustomAttributes());
                }

                var propModel = BuildPropertyDefinition(
                    mr,
                    fieldDef.GetCustomAttributes(),
                    ownerType,
                    effectiveName,
                    fieldSig,
                    nrtInfo,
                    doc,
                    existingPropsByName);

                ownProps.Add(propModel);
            }
        }

        destination.AddRange(ownProps);
    }

    private void AppendBaseTypeMembers(
        SigType baseSig,
        string derivedTypeName,
        TypeDefinition ownerType,
        HashSet<string> visitedChain,
        List<PropertyDefinition> destination,
        HashSet<string> seenPropNames,
        Dictionary<string, PropertyDefinition>? existingPropsByName)
    {
        if (baseSig is not (SigType.NamedType or SigType.GenericInst))
        {
            return;
        }

        SigType.NamedType named;
        ImmutableArray<SigType> baseArgs;
        if (baseSig is SigType.GenericInst genInst)
        {
            named = genInst.GenericDefinition;
            baseArgs = genInst.TypeArguments;
        }
        else
        {
            named = (SigType.NamedType)baseSig;
            baseArgs = ImmutableArray<SigType>.Empty;
        }

        if (named.Namespace == "System" && named.FullMetaName is "Object" or "ValueType" or "Enum")
        {
            return;
        }

        var wsEntry = ResolveNamedEntry(named);
        if (wsEntry is not null)
        {
            CollectMembersRecursive(
                wsEntry,
                baseArgs,
                ownerType,
                isRootType: false,
                visitedChain,
                destination,
                seenPropNames,
                existingPropsByName);
            return;
        }

        // Fallback: copy properties from existing catalog type if base class lives there
        var catalogMatch = FindExistingCatalogMatch(
            _options.ResolveEffectiveNamespace(named.Namespace),
            named.DisplayName,
            TypeDefinitionKind.Object)
            ?? FindExistingCatalogMatch(named.Namespace, named.DisplayName, TypeDefinitionKind.Object);

        if (catalogMatch is not null)
        {
            foreach (var bp in catalogMatch.Properties)
            {
                if (!seenPropNames.Add(bp.Name)) continue;

                Guid propId = existingPropsByName is not null && existingPropsByName.TryGetValue(bp.Name, out var exProp)
                    ? exProp.Id
                    : Guid.NewGuid();

                var cloned = new PropertyDefinition
                {
                    Id = propId,
                    OwnerTypeId = ownerType.Id,
                    Name = bp.Name,
                    Description = bp.Description,
                    Type = bp.Type.Clone(),
                    IsNullable = bp.IsNullable,
                    IsOptional = bp.IsOptional
                };
                cloned.SyncReferencedType();
                destination.Add(cloned);
            }
            return;
        }

        var asmLabel = string.IsNullOrWhiteSpace(named.TargetAssemblyName) ? "unknown" : named.TargetAssemblyName;
        var fullName = string.IsNullOrEmpty(named.Namespace) ? named.DisplayName : $"{named.Namespace}.{named.DisplayName}";
        AddWarning($"Base type '{fullName}' (assembly '{asmLabel}') of '{derivedTypeName}' could not be resolved; inherited members were skipped.");
    }

    private PropertyDefinition BuildPropertyDefinition(
        MetadataReader mr,
        CustomAttributeHandleCollection memberAttributes,
        TypeDefinition ownerType,
        string propName,
        SigType sigType,
        NrtInfo nrtInfo,
        string docComment,
        Dictionary<string, PropertyDefinition>? existingPropsByName)
    {
        var cursor = new NrtCursor(nrtInfo);
        var (descriptor, isNullable) = ConvertSigTypeToDescriptor(sigType, cursor, ownerType.Name, propName, ownerType.Namespace);

        if (descriptor.BaseKind == BaseTypeKind.String && descriptor.StringSubtype == StringSubtype.None)
        {
            if (MetadataAttrHelper.HasEmailAddressAttribute(mr, memberAttributes))
            {
                descriptor.StringSubtype = StringSubtype.Email;
            }
            else if (MetadataAttrHelper.HasUrlAttribute(mr, memberAttributes))
            {
                descriptor.StringSubtype = StringSubtype.Uri;
            }
        }

        Guid propId = existingPropsByName is not null && existingPropsByName.TryGetValue(propName, out var existingProp)
            ? existingProp.Id
            : Guid.NewGuid();

        var prop = new PropertyDefinition
        {
            Id = propId,
            OwnerTypeId = ownerType.Id,
            Name = CodeImportHelpers.Truncate(propName, 200),
            Description = CodeImportHelpers.Truncate(docComment, 2000),
            Type = descriptor,
            IsNullable = isNullable,
            IsOptional = false
        };
        prop.SyncReferencedType();
        return prop;
    }

    private (TypeDescriptor Descriptor, bool IsNullable) ConvertSigTypeToDescriptor(
        SigType sig,
        NrtCursor nrt,
        string ownerName,
        string propName,
        string currentNs)
    {
        switch (sig)
        {
            case SigType.Primitive prim:
            {
                bool isNull = !prim.IsValueTypeNode && nrt.NextFlag() == 2;
                return (MapPrimitive(prim.Code), isNull);
            }

            case SigType.SzArray arr:
            {
                bool isNull = nrt.NextFlag() == 2;
                if (arr.Element is SigType.Primitive { Code: PrimitiveTypeCode.Byte })
                {
                    return (TypeDescriptor.ScalarString(StringSubtype.Base64), isNull);
                }

                var (elemDesc, elemNull) = ConvertSigTypeToDescriptor(arr.Element, nrt, ownerName, propName, currentNs);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNull);
            }

            case SigType.MdArray mdArr:
            {
                bool isNull = nrt.NextFlag() == 2;
                var (elemDesc, elemNull) = ConvertSigTypeToDescriptor(mdArr.Element, nrt, ownerName, propName, currentNs);
                var inner = elemDesc;
                bool innerNull = elemNull;
                for (int r = 1; r < mdArr.Rank; r++)
                {
                    inner = TypeDescriptor.ArrayOf(inner, innerNull);
                    innerNull = false;
                }
                return (TypeDescriptor.ArrayOf(inner, innerNull), isNull);
            }

            case SigType.GenericInst genInst:
            {
                var gDef = genInst.GenericDefinition;

                // System.Nullable<T>
                if (gDef.Namespace == "System" && gDef.FullMetaName == "Nullable`1" && genInst.TypeArguments.Length == 1)
                {
                    var (innerDesc, _) = ConvertSigTypeToDescriptor(genInst.TypeArguments[0], nrt, ownerName, propName, currentNs);
                    return (innerDesc, true);
                }

                // Memory<byte>, ReadOnlyMemory<byte>, ArraySegment<byte>
                if (gDef.Namespace == "System" &&
                    gDef.FullMetaName is "Memory`1" or "ReadOnlyMemory`1" or "ArraySegment`1" &&
                    genInst.TypeArguments.Length == 1 &&
                    genInst.TypeArguments[0] is SigType.Primitive { Code: PrimitiveTypeCode.Byte })
                {
                    return (TypeDescriptor.ScalarString(StringSubtype.Base64), false);
                }

                // Advance NRT cursor for the generic container itself if it is a reference type
                bool containerNull = !gDef.IsValueTypeNode && nrt.NextFlag() == 2;

                // 1-arg BCL collections -> ArrayOf(T)
                if (IsBclCollectionNamespace(gDef.Namespace) &&
                    CollectionTypeNames.Contains(gDef.FullMetaName) &&
                    genInst.TypeArguments.Length == 1)
                {
                    var (elemDesc, elemNull) = ConvertSigTypeToDescriptor(genInst.TypeArguments[0], nrt, ownerName, propName, currentNs);
                    return (TypeDescriptor.ArrayOf(elemDesc, elemNull), containerNull);
                }

                // 2-arg BCL dictionaries -> untyped object without warning
                if (IsBclCollectionNamespace(gDef.Namespace) &&
                    DictionaryTypeNames.Contains(gDef.FullMetaName))
                {
                    // Consume NRT slots for type arguments to keep any outer cursor aligned
                    foreach (var tArg in genInst.TypeArguments)
                    {
                        ConsumeNrtSlots(tArg, nrt);
                    }
                    return (TypeDescriptor.ObjectOf(null), containerNull);
                }

                // Closed generic user DTO defined in the loaded workspace
                var wsGeneric = ResolveNamedEntry(gDef);
                if (wsGeneric is not null)
                {
                    foreach (var tArg in genInst.TypeArguments)
                    {
                        ConsumeNrtSlots(tArg, nrt);
                    }

                    var materializedNode = GetOrEnqueueNode(wsGeneric, genInst.TypeArguments, isExplicit: false);
                    return (materializedNode.TypeDef.IsEnum
                        ? TypeDescriptor.EnumOf(materializedNode.TypeDef.Id)
                        : TypeDescriptor.ObjectOf(materializedNode.TypeDef.Id), containerNull);
                }

                // Unresolved generic external type -> consume args, try catalog match or emit warning
                foreach (var tArg in genInst.TypeArguments)
                {
                    ConsumeNrtSlots(tArg, nrt);
                }
                return (ResolveExternalNamedType(gDef, genInst.TypeArguments, ownerName, propName, currentNs), containerNull);
            }

            case SigType.NamedType named:
            {
                bool isNull = !named.IsValueTypeNode && nrt.NextFlag() == 2;

                if (TryMapBclNamedType(named, out var bclDescriptor))
                {
                    return (bclDescriptor, isNull);
                }

                var wsEntry = ResolveNamedEntry(named);
                if (wsEntry is not null)
                {
                    var depNode = GetOrEnqueueNode(wsEntry, ImmutableArray<SigType>.Empty, isExplicit: false);
                    return (depNode.TypeDef.IsEnum
                        ? TypeDescriptor.EnumOf(depNode.TypeDef.Id)
                        : TypeDescriptor.ObjectOf(depNode.TypeDef.Id), isNull);
                }

                return (ResolveExternalNamedType(named, ImmutableArray<SigType>.Empty, ownerName, propName, currentNs), isNull);
            }

            case SigType.UnboundGenericParam:
                return (TypeDescriptor.ObjectOf(null), nrt.NextFlag() == 2);

            default:
                return (TypeDescriptor.ObjectOf(null), false);
        }
    }

    private void ConsumeNrtSlots(SigType sig, NrtCursor nrt)
    {
        switch (sig)
        {
            case SigType.Primitive p:
                if (!p.IsValueTypeNode) nrt.NextFlag();
                break;
            case SigType.SzArray arr:
                nrt.NextFlag();
                ConsumeNrtSlots(arr.Element, nrt);
                break;
            case SigType.MdArray md:
                nrt.NextFlag();
                ConsumeNrtSlots(md.Element, nrt);
                break;
            case SigType.GenericInst gi:
                if (!gi.GenericDefinition.IsValueTypeNode) nrt.NextFlag();
                foreach (var a in gi.TypeArguments) ConsumeNrtSlots(a, nrt);
                break;
            case SigType.NamedType nt:
                if (!nt.IsValueTypeNode) nrt.NextFlag();
                break;
            case SigType.UnboundGenericParam:
                nrt.NextFlag();
                break;
        }
    }

    private TypeDescriptor ResolveExternalNamedType(
        SigType.NamedType named,
        ImmutableArray<SigType> genericArgs,
        string ownerName,
        string propName,
        string currentNs)
    {
        var candidateName = genericArgs.IsDefaultOrEmpty
            ? named.DisplayName
            : FormatClosedGenericName(named.DisplayName, genericArgs);

        if (_options.ExistingCatalogTypes is { Count: > 0 } existing)
        {
            var effectiveNs = _options.ResolveEffectiveNamespace(named.Namespace);
            var targetQualified = string.IsNullOrEmpty(effectiveNs) ? candidateName : $"{effectiveNs}.{candidateName}";
            var rawQualified = string.IsNullOrEmpty(named.Namespace) ? candidateName : $"{named.Namespace}.{candidateName}";

            var match = existing.FirstOrDefault(t => string.Equals(t.QualifiedName, targetQualified, StringComparison.OrdinalIgnoreCase))
                        ?? existing.FirstOrDefault(t => string.Equals(t.QualifiedName, rawQualified, StringComparison.OrdinalIgnoreCase))
                        ?? existing.FirstOrDefault(t =>
                            !string.IsNullOrWhiteSpace(currentNs) &&
                            string.Equals(t.Namespace, currentNs, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(t.Name, candidateName, StringComparison.OrdinalIgnoreCase))
                        ?? existing.FirstOrDefault(t => string.Equals(t.Name, candidateName, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                return match.IsEnum ? TypeDescriptor.EnumOf(match.Id) : TypeDescriptor.ObjectOf(match.Id);
            }
        }

        var fullRawName = string.IsNullOrEmpty(named.Namespace) ? candidateName : $"{named.Namespace}.{candidateName}";
        var asmLabel = string.IsNullOrWhiteSpace(named.TargetAssemblyName) ? "unknown" : named.TargetAssemblyName;
        AddWarning($"Unresolved external type '{fullRawName}' (assembly '{asmLabel}') on '{ownerName}.{propName}' mapped as untyped object.");
        return TypeDescriptor.ObjectOf(null);
    }

    private LoadedTypeEntry? ResolveNamedEntry(SigType.NamedType named)
    {
        if (named.LocalDefHandle is TypeDefinitionHandle localHandle &&
            string.Equals(named.TargetAssemblyName, named.SourceAssembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            var localEntry = named.SourceAssembly.TryFindByHandle(localHandle);
            if (localEntry is not null) return localEntry;
        }

        return _workspace.FindWorkspaceType(named.TargetAssemblyName, named.Namespace, named.FullMetaName);
    }

    private TypeDefinition? FindExistingCatalogMatch(string targetNs, string targetName, TypeDefinitionKind expectedKind)
    {
        if (_options.ExistingCatalogTypes is null || _options.ExistingCatalogTypes.Count == 0)
        {
            return null;
        }

        return _options.ExistingCatalogTypes.FirstOrDefault(t =>
            t.Kind == expectedKind &&
            string.Equals(t.Namespace, targetNs, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase));
    }

    private static TypeDescriptor MapPrimitive(PrimitiveTypeCode code) => code switch
    {
        PrimitiveTypeCode.Boolean => TypeDescriptor.ScalarBoolean(),
        PrimitiveTypeCode.Char or PrimitiveTypeCode.String => TypeDescriptor.ScalarString(),
        PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or
            PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 => TypeDescriptor.ScalarNumber(NumberSubtype.Int32),
        PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or
            PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr => TypeDescriptor.ScalarNumber(NumberSubtype.Int64),
        PrimitiveTypeCode.Single => TypeDescriptor.ScalarNumber(NumberSubtype.Float),
        PrimitiveTypeCode.Double => TypeDescriptor.ScalarNumber(NumberSubtype.Double),
        PrimitiveTypeCode.Object => TypeDescriptor.ObjectOf(null),
        _ => TypeDescriptor.ScalarString()
    };

    private static bool TryMapBclNamedType(SigType.NamedType named, out TypeDescriptor descriptor)
    {
        if (named.Namespace == "System")
        {
            switch (named.FullMetaName)
            {
                case "String" or "Char":
                    descriptor = TypeDescriptor.ScalarString();
                    return true;
                case "Boolean":
                    descriptor = TypeDescriptor.ScalarBoolean();
                    return true;
                case "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32":
                    descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Int32);
                    return true;
                case "Int64" or "UInt64" or "IntPtr" or "UIntPtr" or "Int128" or "UInt128":
                    descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Int64);
                    return true;
                case "Single" or "Half":
                    descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Float);
                    return true;
                case "Double":
                    descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Double);
                    return true;
                case "Decimal":
                    descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Decimal);
                    return true;
                case "Guid":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.Uuid);
                    return true;
                case "DateOnly":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.Date);
                    return true;
                case "TimeOnly":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.Time);
                    return true;
                case "DateTime" or "DateTimeOffset":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.DateTime);
                    return true;
                case "TimeSpan":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.Duration);
                    return true;
                case "Uri":
                    descriptor = TypeDescriptor.ScalarString(StringSubtype.Uri);
                    return true;
                case "Object":
                    descriptor = TypeDescriptor.ObjectOf(null);
                    return true;
            }
        }
        else if (named.Namespace == "System.Numerics" && named.FullMetaName == "BigInteger")
        {
            descriptor = TypeDescriptor.ScalarNumber(NumberSubtype.Int64);
            return true;
        }
        else if (named.Namespace == "System.Text.Json" && named.FullMetaName is "JsonElement" or "JsonDocument")
        {
            descriptor = TypeDescriptor.ObjectOf(null);
            return true;
        }
        else if (named.Namespace == "System.Text.Json.Nodes" && named.FullMetaName is "JsonNode" or "JsonObject")
        {
            descriptor = TypeDescriptor.ObjectOf(null);
            return true;
        }
        else if (named.Namespace == "System.Text.Json.Nodes" && named.FullMetaName == "JsonArray")
        {
            descriptor = TypeDescriptor.ArrayOf(TypeDescriptor.ObjectOf(null));
            return true;
        }
        else if (named.Namespace == "Newtonsoft.Json.Linq" && named.FullMetaName is "JToken" or "JObject")
        {
            descriptor = TypeDescriptor.ObjectOf(null);
            return true;
        }
        else if (named.Namespace == "Newtonsoft.Json.Linq" && named.FullMetaName == "JArray")
        {
            descriptor = TypeDescriptor.ArrayOf(TypeDescriptor.ObjectOf(null));
            return true;
        }
        else if (named.Namespace == "System.Dynamic" && named.FullMetaName == "ExpandoObject")
        {
            descriptor = TypeDescriptor.ObjectOf(null);
            return true;
        }
        else if (named.Namespace == "System.Collections" && named.FullMetaName == "ArrayList")
        {
            descriptor = TypeDescriptor.ArrayOf(TypeDescriptor.ObjectOf(null));
            return true;
        }

        descriptor = null!;
        return false;
    }

    private static bool IsBclCollectionNamespace(string ns) =>
        ns is "System.Collections.Generic" or "System.Collections.ObjectModel" or "System.Collections.Immutable" or "System.Collections.Concurrent";

    private string FormatClosedGenericName(string baseDisplayName, ImmutableArray<SigType> typeArgs)
    {
        var argNames = typeArgs.Select(FormatTypeArgIdentifier);
        return $"{baseDisplayName}Of{string.Join("And", argNames)}";
    }

    private static string FormatTypeArgIdentifier(SigType arg) => arg switch
    {
        SigType.Primitive p => p.Code switch
        {
            PrimitiveTypeCode.String => "String",
            PrimitiveTypeCode.Char => "Char",
            PrimitiveTypeCode.Boolean => "Boolean",
            PrimitiveTypeCode.Int32 => "Int32",
            PrimitiveTypeCode.Int64 => "Int64",
            PrimitiveTypeCode.Single => "Single",
            PrimitiveTypeCode.Double => "Double",
            PrimitiveTypeCode.Object => "Object",
            _ => p.Code.ToString()
        },
        SigType.SzArray arr => $"{FormatTypeArgIdentifier(arr.Element)}Array",
        SigType.MdArray md => $"{FormatTypeArgIdentifier(md.Element)}Array",
        SigType.GenericInst gi =>
            gi.GenericDefinition.Namespace == "System" && gi.GenericDefinition.FullMetaName == "Nullable`1" && gi.TypeArguments.Length == 1
                ? $"Nullable{FormatTypeArgIdentifier(gi.TypeArguments[0])}"
                : $"{JsonTypeImporter.ToPascalIdentifier(gi.GenericDefinition.DisplayName)}Of{string.Join("And", gi.TypeArguments.Select(FormatTypeArgIdentifier))}",
        SigType.NamedType nt => JsonTypeImporter.ToPascalIdentifier(nt.DisplayName.Replace(".", string.Empty, StringComparison.Ordinal)),
        _ => "Item"
    };

    private bool ShouldIgnoreByJsonAttributes(MetadataReader mr, CustomAttributeHandleCollection attrs)
    {
        if (!_options.RespectJsonAttributes) return false;
        return MetadataAttrHelper.ShouldIgnoreJsonMember(mr, attrs);
    }

    private string ResolveEffectiveMemberName(MetadataReader mr, CustomAttributeHandleCollection attrs, string rawName)
    {
        if (_options.RespectJsonAttributes)
        {
            var jsonName = MetadataAttrHelper.TryGetJsonPropertyName(mr, attrs);
            if (!string.IsNullOrWhiteSpace(jsonName))
            {
                return jsonName;
            }
        }
        return rawName;
    }

    private static CustomAttributeHandleCollection? GetReturnParameterAttributes(MetadataReader mr, MethodDefinition getter)
    {
        foreach (var paramHandle in getter.GetParameters())
        {
            var param = mr.GetParameter(paramHandle);
            if (param.SequenceNumber == 0)
            {
                return param.GetCustomAttributes();
            }
        }
        return null;
    }

    private static long ReadEnumConstantValue(MetadataReader mr, ConstantHandle constHandle)
    {
        var constant = mr.GetConstant(constHandle);
        var br = mr.GetBlobReader(constant.Value);
        return constant.TypeCode switch
        {
            ConstantTypeCode.SByte => br.ReadSByte(),
            ConstantTypeCode.Byte => br.ReadByte(),
            ConstantTypeCode.Int16 => br.ReadInt16(),
            ConstantTypeCode.UInt16 => br.ReadUInt16(),
            ConstantTypeCode.Int32 => br.ReadInt32(),
            ConstantTypeCode.UInt32 => br.ReadUInt32(),
            ConstantTypeCode.Int64 => br.ReadInt64(),
            ConstantTypeCode.UInt64 => unchecked((long)br.ReadUInt64()),
            _ => 0
        };
    }

    private void NormalizeAndSyncNodes()
    {
        foreach (var node in _orderedNodes)
        {
            if (node.Status == DotNetResolvedItemStatus.ReuseExisting)
            {
                continue;
            }

            var type = node.TypeDef;
            for (int i = 0; i < type.Properties.Count; i++)
            {
                var p = type.Properties[i];
                if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
                p.OwnerTypeId = type.Id;
                p.SortOrder = i;
                p.SyncReferencedType();
            }
        }
    }

    private SigTypeProvider GetProvider(LoadedAssembly asm)
    {
        if (!_providers.TryGetValue(asm.AssemblyName, out var provider))
        {
            provider = new SigTypeProvider(asm, _workspace);
            _providers[asm.AssemblyName] = provider;
        }
        return provider;
    }

    private void AddWarning(string message)
    {
        if (_warningSet.Add(message))
        {
            _warnings.Add(message);
        }
    }
}

internal readonly record struct NrtInfo(byte[]? Flags, byte? SingleFlag, byte DefaultContext);

internal sealed class NrtCursor(NrtInfo info)
{
    private int _index;

    public byte NextFlag()
    {
        if (info.Flags is { Length: > 0 })
        {
            byte val = _index < info.Flags.Length ? info.Flags[_index] : info.DefaultContext;
            _index++;
            return val;
        }

        _index++;
        return info.SingleFlag ?? info.DefaultContext;
    }
}

internal static class MetadataAttrHelper
{
    public static (string? TargetAssembly, string Namespace, string FullMetaName, string DisplayName) ReadExternalTypeReferenceChain(
        MetadataReader mr,
        TypeReferenceHandle handle)
    {
        var names = new List<string>();
        string ns = string.Empty;
        string? targetAsm = null;

        EntityHandle current = handle;
        for (int guard = 0; guard < 16 && !current.IsNil; guard++)
        {
            if (current.Kind == HandleKind.TypeReference)
            {
                var tr = mr.GetTypeReference((TypeReferenceHandle)current);
                names.Add(mr.GetString(tr.Name));
                ns = mr.GetString(tr.Namespace);
                current = tr.ResolutionScope;
            }
            else if (current.Kind == HandleKind.AssemblyReference)
            {
                var ar = mr.GetAssemblyReference((AssemblyReferenceHandle)current);
                targetAsm = mr.GetString(ar.Name);
                break;
            }
            else
            {
                break;
            }
        }

        names.Reverse();
        var fullMeta = string.Join('+', names);
        var display = string.Join('.', names.Select(LoadedAssembly.StripGenericArity));
        return (targetAsm, ns, fullMeta, display);
    }

    public static (string Namespace, string FullMetaName, string DisplayName) ReadLocalTypeDefinitionChain(
        MetadataReader mr,
        TypeDefinitionHandle handle)
    {
        var names = new List<string>();
        string ns = string.Empty;
        var current = handle;

        while (!current.IsNil)
        {
            var td = mr.GetTypeDefinition(current);
            names.Add(mr.GetString(td.Name));
            ns = mr.GetString(td.Namespace);
            current = td.GetDeclaringType();
        }

        names.Reverse();
        var fullMeta = string.Join('+', names);
        var display = string.Join('.', names.Select(LoadedAssembly.StripGenericArity));
        return (ns, fullMeta, display);
    }

    public static (string? TargetAssembly, string Namespace, string FullMetaName) ResolveBaseTypeRef(
        MetadataReader mr,
        EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
            {
                var (asm, ns, fullMeta, _) = ReadExternalTypeReferenceChain(mr, (TypeReferenceHandle)handle);
                return (asm, ns, fullMeta);
            }
            case HandleKind.TypeDefinition:
            {
                var (ns, fullMeta, _) = ReadLocalTypeDefinitionChain(mr, (TypeDefinitionHandle)handle);
                return (null, ns, fullMeta);
            }
            default:
                return (null, string.Empty, string.Empty);
        }
    }

    public static bool TryGetAttributeTypeName(MetadataReader mr, CustomAttribute ca, out string ns, out string name)
    {
        ns = string.Empty;
        name = string.Empty;

        EntityHandle container = default;
        if (ca.Constructor.Kind == HandleKind.MemberReference)
        {
            container = mr.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent;
        }
        else if (ca.Constructor.Kind == HandleKind.MethodDefinition)
        {
            container = mr.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType();
        }

        if (container.IsNil) return false;

        if (container.Kind == HandleKind.TypeReference)
        {
            var tr = mr.GetTypeReference((TypeReferenceHandle)container);
            ns = mr.GetString(tr.Namespace);
            name = mr.GetString(tr.Name);
            return true;
        }

        if (container.Kind == HandleKind.TypeDefinition)
        {
            var td = mr.GetTypeDefinition((TypeDefinitionHandle)container);
            ns = mr.GetString(td.Namespace);
            name = mr.GetString(td.Name);
            return true;
        }

        return false;
    }

    public static bool HasCompilerGeneratedAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs) =>
        HasAttribute(mr, attrs, "System.Runtime.CompilerServices", "CompilerGeneratedAttribute");

    public static bool HasFlagsAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs) =>
        HasAttribute(mr, attrs, "System", "FlagsAttribute");

    public static bool HasEmailAddressAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs) =>
        HasAttribute(mr, attrs, "System.ComponentModel.DataAnnotations", "EmailAddressAttribute");

    public static bool HasUrlAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs) =>
        HasAttribute(mr, attrs, "System.ComponentModel.DataAnnotations", "UrlAttribute");

    private static bool HasAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs, string targetNs, string targetName)
    {
        foreach (var h in attrs)
        {
            var ca = mr.GetCustomAttribute(h);
            if (TryGetAttributeTypeName(mr, ca, out var ns, out var name) &&
                ns == targetNs && name == targetName)
            {
                return true;
            }
        }
        return false;
    }

    public static string? TryGetJsonPropertyName(MetadataReader mr, CustomAttributeHandleCollection attrs)
    {
        foreach (var h in attrs)
        {
            var ca = mr.GetCustomAttribute(h);
            if (!TryGetAttributeTypeName(mr, ca, out var ns, out var name)) continue;

            if ((ns == "System.Text.Json.Serialization" && name == "JsonPropertyNameAttribute") ||
                (ns == "Newtonsoft.Json" && name == "JsonPropertyAttribute"))
            {
                var arg = TryReadFirstStringArg(mr, ca);
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    return arg;
                }

                if (ns == "Newtonsoft.Json")
                {
                    var namedArg = TryReadNamedStringProperty(mr, ca, "PropertyName");
                    if (!string.IsNullOrWhiteSpace(namedArg))
                    {
                        return namedArg;
                    }
                }
            }
        }
        return null;
    }

    public static string TryGetDescriptionAttribute(MetadataReader mr, CustomAttributeHandleCollection attrs)
    {
        foreach (var h in attrs)
        {
            var ca = mr.GetCustomAttribute(h);
            if (TryGetAttributeTypeName(mr, ca, out var ns, out var name) &&
                ns == "System.ComponentModel" && name == "DescriptionAttribute")
            {
                var arg = TryReadFirstStringArg(mr, ca);
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    return arg;
                }
            }
        }
        return string.Empty;
    }

    public static bool ShouldIgnoreJsonMember(MetadataReader mr, CustomAttributeHandleCollection attrs)
    {
        foreach (var h in attrs)
        {
            var ca = mr.GetCustomAttribute(h);
            if (!TryGetAttributeTypeName(mr, ca, out var ns, out var name)) continue;

            if (ns == "Newtonsoft.Json" && name == "JsonIgnoreAttribute")
            {
                return true;
            }

            if (ns == "System.Text.Json.Serialization" && name == "JsonIgnoreAttribute")
            {
                // Default JsonIgnoreCondition when omitted is Always (1)
                var condition = TryReadJsonIgnoreConditionNamedArg(mr, ca);
                if (condition == 1)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int TryReadJsonIgnoreConditionNamedArg(MetadataReader mr, CustomAttribute ca)
    {
        try
        {
            if (GetCtorParamCount(mr, ca.Constructor) != 0) return 1;
            if (ca.Value.IsNil) return 1;
            var br = mr.GetBlobReader(ca.Value);
            if (br.RemainingBytes < 4 || br.ReadUInt16() != 0x0001) return 1;

            ushort numNamed = br.ReadUInt16();
            if (numNamed == 0 || br.RemainingBytes == 0) return 1;

            byte kind = br.ReadByte(); // 0x54 = Property, 0x53 = Field
            if (kind is 0x53 or 0x54 && br.RemainingBytes > 0 && br.ReadByte() == 0x55) // SERIALIZATION_TYPE_ENUM
            {
                _ = br.ReadSerializedString(); // enum type name
                var propName = br.ReadSerializedString();
                if (br.RemainingBytes >= 4)
                {
                    int enumVal = br.ReadInt32();
                    if (string.Equals(propName, "Condition", StringComparison.Ordinal))
                    {
                        return enumVal;
                    }
                }
            }

            return 1;
        }
        catch
        {
            return 1;
        }
    }

    private static string? TryReadNamedStringProperty(MetadataReader mr, CustomAttribute ca, string targetPropertyName)
    {
        try
        {
            if (GetCtorParamCount(mr, ca.Constructor) != 0) return null;
            if (ca.Value.IsNil) return null;
            var br = mr.GetBlobReader(ca.Value);
            if (br.RemainingBytes < 4 || br.ReadUInt16() != 0x0001) return null;

            ushort numNamed = br.ReadUInt16();
            for (int i = 0; i < numNamed && br.RemainingBytes > 0; i++)
            {
                byte kind = br.ReadByte(); // 0x54 = Property, 0x53 = Field
                if (kind is not (0x53 or 0x54)) break;

                byte fieldType = br.ReadByte();
                if (fieldType == 0x0E) // SERIALIZATION_TYPE_STRING
                {
                    var propName = br.ReadSerializedString();
                    var propVal = br.ReadSerializedString();
                    if (string.Equals(propName, targetPropertyName, StringComparison.Ordinal))
                    {
                        return propVal;
                    }
                    continue;
                }

                // Unsupported named arg type before targetPropertyName
                break;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string? TryReadFirstStringArg(MetadataReader mr, CustomAttribute ca)
    {
        try
        {
            if (!HasFirstStringParameter(mr, ca.Constructor)) return null;
            if (ca.Value.IsNil) return null;

            var br = mr.GetBlobReader(ca.Value);
            if (br.RemainingBytes < 3 || br.ReadUInt16() != 0x0001) return null;
            return br.ReadSerializedString();
        }
        catch
        {
            return null;
        }
    }

    private static int GetCtorParamCount(MetadataReader mr, EntityHandle ctorHandle)
    {
        BlobHandle sigHandle = default;
        if (ctorHandle.Kind == HandleKind.MemberReference)
        {
            sigHandle = mr.GetMemberReference((MemberReferenceHandle)ctorHandle).Signature;
        }
        else if (ctorHandle.Kind == HandleKind.MethodDefinition)
        {
            sigHandle = mr.GetMethodDefinition((MethodDefinitionHandle)ctorHandle).Signature;
        }

        if (sigHandle.IsNil) return -1;
        var sig = mr.GetBlobReader(sigHandle);
        if (sig.RemainingBytes < 2) return -1;
        sig.ReadSignatureHeader();
        return sig.ReadCompressedInteger();
    }

    private static bool HasFirstStringParameter(MetadataReader mr, EntityHandle ctorHandle)
    {
        BlobHandle sigHandle = default;
        if (ctorHandle.Kind == HandleKind.MemberReference)
        {
            sigHandle = mr.GetMemberReference((MemberReferenceHandle)ctorHandle).Signature;
        }
        else if (ctorHandle.Kind == HandleKind.MethodDefinition)
        {
            sigHandle = mr.GetMethodDefinition((MethodDefinitionHandle)ctorHandle).Signature;
        }

        if (sigHandle.IsNil) return false;

        var sig = mr.GetBlobReader(sigHandle);
        if (sig.RemainingBytes < 3) return false;

        sig.ReadSignatureHeader();
        int paramCount = sig.ReadCompressedInteger();
        if (paramCount < 1) return false;

        // Return type is ELEMENT_TYPE_VOID (0x01)
        byte retType = sig.ReadByte();
        if (retType != 0x01) return false;

        byte firstParam = sig.ReadByte();
        return firstParam == 0x0E; // ELEMENT_TYPE_STRING
    }

    public static byte? GetNullableContextFlag(MetadataReader mr, CustomAttributeHandleCollection? attrs)
    {
        if (!attrs.HasValue) return null;

        foreach (var h in attrs.Value)
        {
            var ca = mr.GetCustomAttribute(h);
            if (!TryGetAttributeTypeName(mr, ca, out var ns, out var name)) continue;
            if (ns == "System.Runtime.CompilerServices" && name == "NullableContextAttribute")
            {
                try
                {
                    var br = mr.GetBlobReader(ca.Value);
                    if (br.RemainingBytes >= 3 && br.ReadUInt16() == 0x0001)
                    {
                        return br.ReadByte();
                    }
                }
                catch
                {
                    return null;
                }
            }
        }
        return null;
    }

    public static NrtInfo GetMemberNullability(
        MetadataReader mr,
        CustomAttributeHandleCollection memberAttrs,
        CustomAttributeHandleCollection? getterAttrs,
        CustomAttributeHandleCollection? returnParamAttrs,
        byte? typeDefaultContext)
    {
        byte effectiveContext = GetNullableContextFlag(mr, getterAttrs)
                                ?? typeDefaultContext
                                ?? 0;

        if (TryReadNullableAttribute(mr, memberAttrs, out var flags, out var single) ||
            TryReadNullableAttribute(mr, returnParamAttrs, out flags, out single))
        {
            return new NrtInfo(flags, single, effectiveContext);
        }

        return new NrtInfo(null, null, effectiveContext);
    }

    private static bool TryReadNullableAttribute(
        MetadataReader mr,
        CustomAttributeHandleCollection? attrs,
        out byte[]? flags,
        out byte? singleFlag)
    {
        flags = null;
        singleFlag = null;
        if (!attrs.HasValue) return false;

        foreach (var h in attrs.Value)
        {
            var ca = mr.GetCustomAttribute(h);
            if (!TryGetAttributeTypeName(mr, ca, out var ns, out var name)) continue;
            if (ns != "System.Runtime.CompilerServices" || name != "NullableAttribute") continue;

            try
            {
                var sigType = GetFirstCtorParamKind(mr, ca.Constructor);
                var br = mr.GetBlobReader(ca.Value);
                if (br.RemainingBytes < 3 || br.ReadUInt16() != 0x0001) continue;

                if (sigType == NullableCtorKind.SingleByte && br.RemainingBytes >= 1)
                {
                    singleFlag = br.ReadByte();
                    return true;
                }

                if (sigType == NullableCtorKind.ByteArray && br.RemainingBytes >= 4)
                {
                    int len = br.ReadInt32();
                    if (len > 0 && len <= br.RemainingBytes)
                    {
                        flags = br.ReadBytes(len);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private enum NullableCtorKind
    {
        Unknown = 0,
        SingleByte = 1,
        ByteArray = 2
    }

    private static NullableCtorKind GetFirstCtorParamKind(MetadataReader mr, EntityHandle ctorHandle)
    {
        BlobHandle sigHandle = default;
        if (ctorHandle.Kind == HandleKind.MemberReference)
        {
            sigHandle = mr.GetMemberReference((MemberReferenceHandle)ctorHandle).Signature;
        }
        else if (ctorHandle.Kind == HandleKind.MethodDefinition)
        {
            sigHandle = mr.GetMethodDefinition((MethodDefinitionHandle)ctorHandle).Signature;
        }

        if (sigHandle.IsNil) return NullableCtorKind.Unknown;

        var sig = mr.GetBlobReader(sigHandle);
        if (sig.RemainingBytes < 3) return NullableCtorKind.Unknown;

        sig.ReadSignatureHeader();
        int paramCount = sig.ReadCompressedInteger();
        if (paramCount != 1) return NullableCtorKind.Unknown;

        byte retType = sig.ReadByte();
        if (retType != 0x01) return NullableCtorKind.Unknown;

        byte p0 = sig.ReadByte();
        if (p0 == 0x05) return NullableCtorKind.SingleByte; // ELEMENT_TYPE_U1 (byte)
        if (p0 == 0x1D && sig.RemainingBytes >= 1 && sig.ReadByte() == 0x05) return NullableCtorKind.ByteArray; // SZARRAY of U1
        return NullableCtorKind.Unknown;
    }
}
