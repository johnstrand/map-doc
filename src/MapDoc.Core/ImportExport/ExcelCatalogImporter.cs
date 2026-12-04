using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using MapDoc.Core.ImportExport.Parsers;
using MapDoc.Core.Models;
using MapDoc.Core.Presets;
using MapDoc.Core.Validation;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Summary of a single mapping wire shown inside the pre-import Excel preview.
/// </summary>
public sealed record ExcelMappingWireSummary(
    string GridPage,
    string Sources,
    string Transform,
    string Target,
    string Comments);

/// <summary>
/// Preview item representing a single transformation mapping discovered in an uploaded <c>.xlsx</c> workbook.
/// </summary>
public sealed record ExcelMappingPreviewItem(
    string Key,
    MappingDefinition Mapping,
    string SourceTypeName,
    string TargetTypeName,
    DotNetResolvedItemStatus Status,
    bool IsIncluded,
    List<ExcelMappingWireSummary> Wires);

/// <summary>
/// Options controlling Excel workbook import, selection filtering, and catalog collision behavior.
/// </summary>
public sealed class ExcelImportOptions
{
    public bool ImportTypes { get; set; } = true;
    public bool ImportMappings { get; set; } = true;
    public bool UpdateExisting { get; set; }
    public string TargetNamespace { get; set; } = string.Empty;
    public IReadOnlyList<TypeDefinition> ExistingCatalogTypes { get; set; } = [];
    public IReadOnlyList<FunctoidDefinition> ExistingFunctoids { get; set; } = [];
    public IReadOnlyList<MappingDefinition> ExistingMappings { get; set; } = [];
    public IReadOnlySet<string>? SelectedTypeKeys { get; set; }
    public IReadOnlySet<string>? SelectedMappingKeys { get; set; }
}

/// <summary>
/// Parsed raw worksheet tables and optional <c>_MapDocMeta</c> snapshot extracted from an <c>.xlsx</c> file.
/// </summary>
public sealed class ExcelWorkbookData
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public List<string> LoadWarnings { get; init; } = [];
    public List<string[]> OverviewRows { get; init; } = [];
    public List<string[]> TypeRows { get; init; } = [];
    public List<string[]> EnumRows { get; init; } = [];
    public List<string[]> MappingRows { get; init; } = [];
    public ExcelMetaEnvelope? MetaEnvelope { get; init; }
    public string FallbackBaseName { get; init; } = "Imported";
}

/// <summary>
/// Fully resolved Excel import plan ready for preview or transactional persistence.
/// </summary>
public sealed class ExcelImportResolution
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public List<TypeImportPreviewItem> TypeItems { get; init; } = [];
    public List<ExcelMappingPreviewItem> MappingItems { get; init; } = [];
    public List<TypeDefinition> TypesToCreate { get; init; } = [];
    public List<TypeDefinition> TypesToUpdate { get; init; } = [];
    public List<TypeDefinition> ReusedCatalogTypes { get; init; } = [];
    public List<FunctoidDefinition> CustomFunctoidsToCreate { get; init; } = [];
    public List<MappingDefinition> MappingsToCreate { get; init; } = [];
    public List<MappingDefinition> MappingsToUpdate { get; init; } = [];
    public List<MappingDefinition> ReusedMappings { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public Guid? PrimaryNavigateTypeId { get; init; }
    public Guid? PrimaryNavigateMappingId { get; init; }
}

/// <summary>
/// Parses <c>.xlsx</c> spreadsheets exported by <see cref="ExcelCatalogExporter"/> or hand-authored in Excel,
/// reconciling unmodified entities via <c>_MapDocMeta</c> and auto-scaffolding missing types from mapping paths.
/// </summary>
public static partial class ExcelCatalogImporter
{
    private const long MaxArchiveUncompressedBytes = 64L * 1024 * 1024;
    private const int MaxZipEntries = 512;

    private static readonly JsonSerializerOptions MetaJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^([A-Za-z]+)\d+$")]
    private static partial Regex CellColRegex();

    /// <summary>
    /// Reads raw worksheet tables and optional <c>_MapDocMeta</c> metadata from an uploaded <c>.xlsx</c> byte array.
    /// </summary>
    public static ExcelWorkbookData ParseWorkbook(byte[] xlsxBytes, string fileName = "import.xlsx")
    {
        if (xlsxBytes is null || xlsxBytes.Length == 0)
        {
            return new ExcelWorkbookData
            {
                Success = false,
                ErrorMessage = "The uploaded .xlsx file is empty."
            };
        }

        if (xlsxBytes.Length > MaxArchiveUncompressedBytes)
        {
            return new ExcelWorkbookData
            {
                Success = false,
                ErrorMessage = $"The uploaded .xlsx file exceeds the {MaxArchiveUncompressedBytes / (1024 * 1024)} MB safety limit."
            };
        }

        var warnings = new List<string>();
        if (!ValidateZipSafety(xlsxBytes, out var zipError))
        {
            return new ExcelWorkbookData
            {
                Success = false,
                ErrorMessage = zipError
            };
        }

        try
        {
            using var ms = new MemoryStream(xlsxBytes, writable: false);
            using var doc = SpreadsheetDocument.Open(ms, isEditable: false);
            var wbPart = doc.WorkbookPart;
            if (wbPart?.Workbook?.Sheets is null)
            {
                return new ExcelWorkbookData
                {
                    Success = false,
                    ErrorMessage = "The workbook contains no worksheets."
                };
            }

            var sharedStrings = ReadSharedStrings(wbPart);

            List<string[]> overviewRows = [];
            List<string[]> typeRows = [];
            List<string[]> enumRows = [];
            List<string[]> mappingRows = [];
            ExcelMetaEnvelope? metaEnvelope = null;

            var sheetsList = wbPart.Workbook.Sheets.Elements<Sheet>().ToList();
            foreach (var sheet in sheetsList)
            {
                var name = sheet.Name?.Value ?? string.Empty;
                var relId = sheet.Id?.Value;
                if (string.IsNullOrWhiteSpace(relId) || wbPart.GetPartById(relId) is not WorksheetPart wsPart)
                {
                    continue;
                }

                var table = ReadWorksheetRows(wsPart, sharedStrings);
                if (table.Count == 0) continue;

                if (string.Equals(name, ExcelCatalogExporter.SheetMeta, StringComparison.OrdinalIgnoreCase))
                {
                    metaEnvelope = TryParseMetaEnvelope(table, warnings);
                }
                else if (string.Equals(name, ExcelCatalogExporter.SheetOverview, StringComparison.OrdinalIgnoreCase))
                {
                    overviewRows = table;
                }
                else if (string.Equals(name, ExcelCatalogExporter.SheetTypes, StringComparison.OrdinalIgnoreCase))
                {
                    typeRows = table;
                }
                else if (string.Equals(name, ExcelCatalogExporter.SheetEnums, StringComparison.OrdinalIgnoreCase))
                {
                    enumRows = table;
                }
                else if (string.Equals(name, ExcelCatalogExporter.SheetMappings, StringComparison.OrdinalIgnoreCase))
                {
                    mappingRows = table;
                }
                else if (string.Equals(name, ExcelCatalogExporter.SheetDiagnostics, StringComparison.OrdinalIgnoreCase))
                {
                    // Informational only
                }
                else
                {
                    // Auto-classify arbitrary sheet names (e.g. Sheet1) from header row
                    var kind = ClassifySheetByHeaders(table[0]);
                    switch (kind)
                    {
                        case SheetHeaderKind.Types when typeRows.Count == 0:
                            typeRows = table;
                            break;
                        case SheetHeaderKind.Enums when enumRows.Count == 0:
                            enumRows = table;
                            break;
                        case SheetHeaderKind.Mappings when mappingRows.Count == 0:
                            mappingRows = table;
                            break;
                    }
                }
            }

            if (typeRows.Count == 0 && enumRows.Count == 0 && mappingRows.Count == 0 && metaEnvelope is null)
            {
                return new ExcelWorkbookData
                {
                    Success = false,
                    ErrorMessage = "No Types, Enums, or Mappings sheets (or matching column headers) were found in the workbook."
                };
            }

            var baseName = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "Imported";

            return new ExcelWorkbookData
            {
                Success = true,
                LoadWarnings = warnings,
                OverviewRows = overviewRows,
                TypeRows = typeRows,
                EnumRows = enumRows,
                MappingRows = mappingRows,
                MetaEnvelope = metaEnvelope,
                FallbackBaseName = JsonTypeImporter.ToPascalIdentifier(baseName)
            };
        }
        catch (Exception ex)
        {
            return new ExcelWorkbookData
            {
                Success = false,
                ErrorMessage = $"Failed to read .xlsx workbook: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Resolves workbook contents into types, enums, custom functoids, and mappings ready for preview or save.
    /// </summary>
    public static ExcelImportResolution ResolveImport(ExcelWorkbookData workbook, ExcelImportOptions options)
    {
        if (!workbook.Success)
        {
            return new ExcelImportResolution
            {
                Success = false,
                ErrorMessage = workbook.ErrorMessage ?? "Invalid Excel workbook."
            };
        }

        var resolver = new WorkbookImportResolver(workbook, options);
        return resolver.Resolve();
    }

    private enum SheetHeaderKind { Unknown, Types, Enums, Mappings }

    private static SheetHeaderKind ClassifySheetByHeaders(string[] headerRow)
    {
        var headers = headerRow.Select(h => h.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (headers.Contains("Target Path") || headers.Contains("Target Property") || headers.Contains("Target"))
        {
            return SheetHeaderKind.Mappings;
        }
        if (headers.Contains("Member Name") || headers.Contains("Numeric Value"))
        {
            return SheetHeaderKind.Enums;
        }
        if (headers.Contains("Property Name") || headers.Contains("Data Type"))
        {
            return SheetHeaderKind.Types;
        }
        return SheetHeaderKind.Unknown;
    }

    private static bool ValidateZipSafety(byte[] bytes, out string? error)
    {
        error = null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            if (zip.Entries.Count > MaxZipEntries)
            {
                error = $"Workbook exceeds the {MaxZipEntries}-entry ZIP safety limit.";
                return false;
            }

            long totalUncompressed = 0;
            foreach (var entry in zip.Entries)
            {
                totalUncompressed += entry.Length;
                if (totalUncompressed > MaxArchiveUncompressedBytes)
                {
                    error = $"Workbook exceeds the {MaxArchiveUncompressedBytes / (1024 * 1024)} MB uncompressed ZIP safety limit.";
                    return false;
                }
            }
            return true;
        }
        catch (InvalidDataException)
        {
            error = "The uploaded file is not a valid .xlsx (OpenXML ZIP) archive.";
            return false;
        }
    }

    private static string[] ReadSharedStrings(WorkbookPart wbPart)
    {
        var sst = wbPart.SharedStringTablePart?.SharedStringTable;
        if (sst is null) return [];
        return sst.Elements<SharedStringItem>().Select(item => item.InnerText).ToArray();
    }

    private static List<string[]> ReadWorksheetRows(WorksheetPart wsPart, string[] sharedStrings)
    {
        var sheetData = wsPart.Worksheet?.GetFirstChild<SheetData>();
        if (sheetData is null) return [];

        var result = new List<string[]>();
        foreach (var row in sheetData.Elements<Row>())
        {
            var cells = new List<(int ColIdx, string Value)>();
            int fallbackCol = 0;
            int maxCol = -1;

            foreach (var cell in row.Elements<Cell>())
            {
                int colIdx = ParseColumnIndex(cell.CellReference?.Value, fallbackCol);
                fallbackCol = colIdx + 1;
                if (colIdx > maxCol) maxCol = colIdx;
                cells.Add((colIdx, ReadCellText(cell, sharedStrings)));
            }

            if (maxCol < 0)
            {
                result.Add([]);
                continue;
            }

            var arr = new string[maxCol + 1];
            Array.Fill(arr, string.Empty);
            foreach (var (colIdx, val) in cells)
            {
                arr[colIdx] = val;
            }

            result.Add(arr);
        }

        // Trim completely empty trailing rows
        while (result.Count > 0 && result[^1].All(string.IsNullOrWhiteSpace))
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    private static int ParseColumnIndex(string? cellRef, int fallback)
    {
        if (string.IsNullOrWhiteSpace(cellRef)) return fallback;
        var match = CellColRegex().Match(cellRef.Trim());
        if (!match.Success) return fallback;

        var colLetters = match.Groups[1].Value.ToUpperInvariant();
        int idx = 0;
        foreach (char c in colLetters)
        {
            idx = idx * 26 + (c - 'A' + 1);
        }
        return idx - 1;
    }

    private static string ReadCellText(Cell cell, string[] sharedStrings)
    {
        var type = cell.DataType?.Value;
        if (type == CellValues.SharedString)
        {
            if (int.TryParse(cell.CellValue?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ssIdx) &&
                ssIdx >= 0 && ssIdx < sharedStrings.Length)
            {
                return sharedStrings[ssIdx];
            }
            return string.Empty;
        }

        if (type == CellValues.InlineString)
        {
            return cell.InlineString?.Text?.Text ?? cell.InlineString?.InnerText ?? string.Empty;
        }

        if (type == CellValues.Boolean)
        {
            var rawBool = cell.CellValue?.Text?.Trim();
            return rawBool == "1" || string.Equals(rawBool, "true", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No";
        }

        return cell.CellValue?.Text ?? cell.InnerText ?? string.Empty;
    }

    private static ExcelMetaEnvelope? TryParseMetaEnvelope(List<string[]> metaRows, List<string> warnings)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var row in metaRows)
            {
                if (row.Length >= 2 && string.Equals(row[0].Trim(), "chunk", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(row[1]);
                }
            }

            if (sb.Length == 0) return null;
            return JsonSerializer.Deserialize<ExcelMetaEnvelope>(sb.ToString(), MetaJsonOpts);
        }
        catch
        {
            warnings.Add("Hidden _MapDocMeta sheet could not be deserialized; falling back to visible worksheet parsing.");
            return null;
        }
    }

    private sealed class WorkbookImportResolver
    {
        private readonly ExcelWorkbookData _wb;
        private readonly ExcelImportOptions _opts;
        private readonly List<string> _warnings = [];
        private readonly HashSet<string> _warningSet = new(StringComparer.Ordinal);

        // Working type registry: key = QualifiedName (lowercase) + Kind
        private readonly List<TypeEntityState> _typeEntities = [];
        private readonly Dictionary<string, TypeEntityState> _typeByQualAndKind = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TypeEntityState> _typeByRawQualAndKind = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, TypeEntityState> _typeByOrigId = [];

        // Property and Type ID remaps for lossless mapping restoration
        private readonly Dictionary<Guid, Guid> _typeIdRemap = [];
        private readonly Dictionary<Guid, Guid> _propIdRemap = [];
        private readonly List<FunctoidDefinition> _customFunctoidsToCreate = [];
        private readonly Dictionary<Guid, FunctoidDefinition> _functoidsById = [];
        private readonly List<FunctoidDefinition> _allFunctoids = [];

        private sealed class TypeEntityState
        {
            public required string Key { get; init; }
            public required string RawNamespace { get; init; }
            public required string RawName { get; init; }
            public required TypeDefinition Type { get; init; }
            public required DotNetResolvedItemStatus Status { get; set; }
            public TypeDefinition? ExistingCatalogMatch { get; init; }
            public bool IsIncluded { get; set; } = true;
            public bool IsScaffolded { get; init; }
            public bool IsLossless { get; init; }
            public Guid OriginalMetaId { get; init; }
            public Dictionary<Guid, Guid> OriginalToFinalPropIds { get; } = [];
        }

        public WorkbookImportResolver(ExcelWorkbookData wb, ExcelImportOptions opts)
        {
            _wb = wb;
            _opts = opts;
            foreach (var w in wb.LoadWarnings) AddWarning(w);

            var existingFns = opts.ExistingFunctoids.Count > 0
                ? opts.ExistingFunctoids
                : PresetFunctoids.All;

            foreach (var f in existingFns)
            {
                _functoidsById[f.Id] = f;
                _allFunctoids.Add(f);
            }
        }

        public ExcelImportResolution Resolve()
        {
            bool allowLossless = _wb.MetaEnvelope is not null && string.IsNullOrWhiteSpace(_opts.TargetNamespace);

            var metaSnapshotTypesByQual = allowLossless
                ? _wb.MetaEnvelope!.Snapshot.Types.ToDictionary(
                    t => $"{t.Kind}:{t.QualifiedName}",
                    StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

            // 1. Parse Enums sheet
            ParseEnumSheet(allowLossless, metaSnapshotTypesByQual);

            // 2. Parse Types sheet (two-pass: create shells first, then resolve property descriptors)
            var parsedTypeGroups = ParseTypeSheetShells(allowLossless, metaSnapshotTypesByQual);
            PopulateParsedTypeProperties(parsedTypeGroups);

            if (allowLossless)
            {
                MapRemainingSnapshotIds(metaSnapshotTypesByQual);
            }

            // 3. Parse Overview mapping metadata (for SourceType / TargetType / Description lookup)
            var overviewMappings = ParseOverviewMappingsTable();

            // 4. Parse Mappings sheet (scaffolding missing types/properties if needed)
            var mappingEntries = _opts.ImportMappings
                ? ParseAndBuildMappings(allowLossless, overviewMappings)
                : [];

            // 5. Apply selection filters for Types & Mappings
            ApplyTypeSelectionState();
            var mappingItems = BuildMappingPreviewItems(mappingEntries);
            WarnIfMappingsDependOnExcludedTypes(mappingItems);

            // 6. Partition Create vs Update vs Reuse
            var typesToCreate = new List<TypeDefinition>();
            var typesToUpdate = new List<TypeDefinition>();
            var reusedTypes = new List<TypeDefinition>();
            var typeItems = new List<TypeImportPreviewItem>(_typeEntities.Count);

            if (_opts.ImportTypes)
            {
                foreach (var state in _typeEntities)
                {
                    if (state.IsIncluded)
                    {
                        NormalizeTypeLengths(state.Type);
                        switch (state.Status)
                        {
                            case DotNetResolvedItemStatus.CreateNew:
                                typesToCreate.Add(state.Type);
                                break;
                            case DotNetResolvedItemStatus.UpdateExisting:
                                typesToUpdate.Add(state.Type);
                                break;
                            case DotNetResolvedItemStatus.ReuseExisting:
                                if (state.ExistingCatalogMatch is not null)
                                {
                                    reusedTypes.Add(state.ExistingCatalogMatch);
                                }
                                break;
                        }
                    }

                    typeItems.Add(new TypeImportPreviewItem(
                        Key: state.Key,
                        Type: state.Status == DotNetResolvedItemStatus.ReuseExisting && state.ExistingCatalogMatch is not null
                            ? state.ExistingCatalogMatch
                            : state.Type,
                        Status: state.Status,
                        IsIncluded: state.IsIncluded,
                        IsDependency: state.IsScaffolded));
                }
            }

            var mappingsToCreate = new List<MappingDefinition>();
            var mappingsToUpdate = new List<MappingDefinition>();
            var reusedMappings = new List<MappingDefinition>();

            foreach (var mi in mappingItems)
            {
                if (!mi.IsIncluded) continue;
                switch (mi.Status)
                {
                    case DotNetResolvedItemStatus.CreateNew:
                        mappingsToCreate.Add(mi.Mapping);
                        break;
                    case DotNetResolvedItemStatus.UpdateExisting:
                        mappingsToUpdate.Add(mi.Mapping);
                        break;
                    case DotNetResolvedItemStatus.ReuseExisting:
                        reusedMappings.Add(mi.Mapping);
                        break;
                }
            }

            Guid? navTypeId = typesToCreate.FirstOrDefault()?.Id
                            ?? typesToUpdate.FirstOrDefault()?.Id
                            ?? reusedTypes.FirstOrDefault()?.Id;
            Guid? navMapId = mappingsToCreate.FirstOrDefault()?.Id
                           ?? mappingsToUpdate.FirstOrDefault()?.Id
                           ?? reusedMappings.FirstOrDefault()?.Id;

            return new ExcelImportResolution
            {
                Success = true,
                TypeItems = typeItems,
                MappingItems = mappingItems,
                TypesToCreate = typesToCreate,
                TypesToUpdate = typesToUpdate,
                ReusedCatalogTypes = reusedTypes,
                CustomFunctoidsToCreate = _customFunctoidsToCreate,
                MappingsToCreate = mappingsToCreate,
                MappingsToUpdate = mappingsToUpdate,
                ReusedMappings = reusedMappings,
                Warnings = _warnings,
                PrimaryNavigateTypeId = navTypeId,
                PrimaryNavigateMappingId = navMapId
            };
        }

        private void MapRemainingSnapshotIds(Dictionary<string, TypeDefinition> metaSnapshotTypesByQual)
        {
            foreach (var state in _typeEntities)
            {
                if (state.IsLossless) continue;
                var qualKey = $"{state.Type.Kind}:{Qualify(state.RawNamespace, state.RawName)}";
                if (!metaSnapshotTypesByQual.TryGetValue(qualKey, out var snapType)) continue;

                _typeIdRemap[snapType.Id] = state.Type.Id;
                var targetProps = state.Status == DotNetResolvedItemStatus.ReuseExisting && state.ExistingCatalogMatch is not null
                    ? state.ExistingCatalogMatch.Properties
                    : state.Type.Properties;

                foreach (var sp in snapType.Properties)
                {
                    var tp = targetProps.FirstOrDefault(p => string.Equals(p.Name, sp.Name, StringComparison.OrdinalIgnoreCase));
                    if (tp is not null)
                    {
                        _propIdRemap[sp.Id] = tp.Id;
                    }
                }
            }
        }

        private void WarnIfMappingsDependOnExcludedTypes(List<ExcelMappingPreviewItem> mappingItems)
        {
            var availableTypeIds = _opts.ExistingCatalogTypes.Select(t => t.Id).ToHashSet();
            if (_opts.ImportTypes)
            {
                foreach (var st in _typeEntities)
                {
                    if (st.IsIncluded)
                    {
                        availableTypeIds.Add(st.Type.Id);
                    }
                }
            }

            foreach (var mi in mappingItems)
            {
                if (!mi.IsIncluded) continue;
                if (!availableTypeIds.Contains(mi.Mapping.SourceTypeId))
                {
                    AddWarning($"Mapping '{mi.Key}' requires Source Type '{mi.SourceTypeName}', which is not included in this import or catalog.");
                }
                if (!availableTypeIds.Contains(mi.Mapping.TargetTypeId))
                {
                    AddWarning($"Mapping '{mi.Key}' requires Target Type '{mi.TargetTypeName}', which is not included in this import or catalog.");
                }
            }
        }

        private void ParseEnumSheet(bool allowLossless, Dictionary<string, TypeDefinition> metaSnapshotTypesByQual)
        {
            if (_wb.EnumRows.Count < 2) return;

            var colMap = BuildHeaderIndex(_wb.EnumRows[0]);
            var groups = new Dictionary<string, (string RawNs, string RawName, List<string[]> RawHashRows, List<(string IsFlags, string Desc, string Tags, string MemberName, string Value, string MemberDesc)> Rows)>(StringComparer.OrdinalIgnoreCase);

            for (int r = 1; r < _wb.EnumRows.Count; r++)
            {
                var row = _wb.EnumRows[r];
                if (row.All(string.IsNullOrWhiteSpace)) continue;

                var rawNs = GetCol(row, colMap, "Namespace");
                var rawName = GetCol(row, colMap, "Enum Name", "Name", "Type Name");
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    AddWarning($"Enums row {r + 1}: skipped row with blank Enum Name.");
                    continue;
                }

                var isFlagsStr = GetCol(row, colMap, "IsFlags", "Flags");
                var enumDesc = GetCol(row, colMap, "Enum Description", "Description");
                var tags = GetCol(row, colMap, "Tags");
                var memberName = GetCol(row, colMap, "Member Name", "Value Name");
                var memberValStr = GetCol(row, colMap, "Numeric Value", "Value");
                var memberDesc = GetCol(row, colMap, "Member Description");

                var rawQual = Qualify(rawNs, rawName);
                if (!groups.TryGetValue(rawQual, out var grp))
                {
                    grp = (rawNs, rawName, [], []);
                    groups[rawQual] = grp;
                }

                grp.RawHashRows.Add([rawNs, rawName, string.IsNullOrWhiteSpace(isFlagsStr) ? "No" : isFlagsStr, enumDesc, tags, memberName, memberValStr, memberDesc]);
                grp.Rows.Add((isFlagsStr, enumDesc, tags, memberName, memberValStr, memberDesc));
            }

            foreach (var (rawQual, grp) in groups)
            {
                var rowHash = ExcelCatalogExporter.ComputeEntityHash(grp.RawHashRows);
                bool isLossless = allowLossless &&
                                  _wb.MetaEnvelope!.EnumRowHashes.TryGetValue(rawQual, out var expectedHash) &&
                                  string.Equals(rowHash, expectedHash, StringComparison.Ordinal) &&
                                  metaSnapshotTypesByQual.TryGetValue($"{TypeDefinitionKind.Enum}:{rawQual}", out var metaEnum);

                TypeDefinition enumModel;
                Guid origMetaId = Guid.Empty;

                if (isLossless && metaSnapshotTypesByQual.TryGetValue($"{TypeDefinitionKind.Enum}:{rawQual}", out var snapshotEnum))
                {
                    enumModel = CloneType(snapshotEnum);
                    origMetaId = snapshotEnum.Id;
                }
                else
                {
                    var effectiveNs = CodeImportHelpers.ResolveNamespace(_opts.TargetNamespace, grp.RawNs);
                    var first = grp.Rows[0];
                    var members = new List<EnumMemberDefinition>();
                    long autoVal = 0;

                    foreach (var row in grp.Rows)
                    {
                        if (string.IsNullOrWhiteSpace(row.MemberName)) continue;
                        long val;
                        if (long.TryParse(row.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedVal))
                        {
                            val = parsedVal;
                        }
                        else
                        {
                            val = autoVal;
                        }
                        autoVal = val + 1;

                        members.Add(new EnumMemberDefinition
                        {
                            Name = row.MemberName.Trim(),
                            Value = val,
                            Description = row.MemberDesc.Trim()
                        });
                    }

                    enumModel = new TypeDefinition
                    {
                        Id = Guid.NewGuid(),
                        Kind = TypeDefinitionKind.Enum,
                        IsFlagsEnum = ExcelNotation.ParseYesNo(first.IsFlags),
                        Name = grp.RawName.Trim(),
                        Namespace = effectiveNs,
                        Tags = first.Tags.Trim(),
                        Description = first.Desc.Trim(),
                        EnumMembers = members
                    };
                }

                RegisterParsedTypeState(grp.RawNs, grp.RawName, enumModel, isLossless, origMetaId, isScaffolded: false);
            }
        }

        private sealed record ParsedPropRow(string Name, string DataType, bool IsNullable, bool IsOptional, string Description);

        private sealed record ParsedTypeGroup(
            TypeEntityState State,
            List<ParsedPropRow> PropRows);

        private List<ParsedTypeGroup> ParseTypeSheetShells(bool allowLossless, Dictionary<string, TypeDefinition> metaSnapshotTypesByQual)
        {
            var result = new List<ParsedTypeGroup>();
            if (_wb.TypeRows.Count < 2) return result;

            var colMap = BuildHeaderIndex(_wb.TypeRows[0]);
            var groups = new Dictionary<string, (string RawNs, string RawName, List<string[]> RawHashRows, string Desc, string Tags, List<ParsedPropRow> Props)>(StringComparer.OrdinalIgnoreCase);

            for (int r = 1; r < _wb.TypeRows.Count; r++)
            {
                var row = _wb.TypeRows[r];
                if (row.All(string.IsNullOrWhiteSpace)) continue;

                var rawNs = GetCol(row, colMap, "Namespace");
                var rawName = GetCol(row, colMap, "Type Name", "Name");
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    AddWarning($"Types row {r + 1}: skipped row with blank Type Name.");
                    continue;
                }

                var typeDesc = GetCol(row, colMap, "Type Description", "Description");
                var tags = GetCol(row, colMap, "Tags");
                var propName = GetCol(row, colMap, "Property Name", "Property");
                var dataType = GetCol(row, colMap, "Data Type", "Type");
                var nullableStr = GetCol(row, colMap, "Nullable");
                var optionalStr = GetCol(row, colMap, "Optional");
                var propDesc = GetCol(row, colMap, "Property Description");

                var rawQual = Qualify(rawNs, rawName);
                if (!groups.TryGetValue(rawQual, out var grp))
                {
                    grp = (rawNs, rawName, [], typeDesc, tags, []);
                    groups[rawQual] = grp;
                }

                grp.RawHashRows.Add([rawNs, rawName, typeDesc, tags, propName, dataType, nullableStr, optionalStr, propDesc]);

                if (!string.IsNullOrWhiteSpace(propName))
                {
                    grp.Props.Add(new ParsedPropRow(
                        propName.Trim(),
                        dataType.Trim(),
                        ExcelNotation.ParseYesNo(nullableStr),
                        ExcelNotation.ParseYesNo(optionalStr),
                        propDesc.Trim()));
                }
            }

            foreach (var (rawQual, grp) in groups)
            {
                var rowHash = ExcelCatalogExporter.ComputeEntityHash(grp.RawHashRows);
                bool isLossless = allowLossless &&
                                  _wb.MetaEnvelope!.TypeRowHashes.TryGetValue(rawQual, out var expectedHash) &&
                                  string.Equals(rowHash, expectedHash, StringComparison.Ordinal) &&
                                  metaSnapshotTypesByQual.TryGetValue($"{TypeDefinitionKind.Object}:{rawQual}", out _);

                if (isLossless && metaSnapshotTypesByQual.TryGetValue($"{TypeDefinitionKind.Object}:{rawQual}", out var snapshotType))
                {
                    var cloned = CloneType(snapshotType);
                    var state = RegisterParsedTypeState(grp.RawNs, grp.RawName, cloned, isLossless: true, snapshotType.Id, isScaffolded: false);
                    result.Add(new ParsedTypeGroup(state, grp.Props));
                }
                else
                {
                    var effectiveNs = CodeImportHelpers.ResolveNamespace(_opts.TargetNamespace, grp.RawNs);
                    var shell = new TypeDefinition
                    {
                        Id = Guid.NewGuid(),
                        Kind = TypeDefinitionKind.Object,
                        Name = grp.RawName.Trim(),
                        Namespace = effectiveNs,
                        Tags = grp.Tags.Trim(),
                        Description = grp.Desc.Trim()
                    };
                    var state = RegisterParsedTypeState(grp.RawNs, grp.RawName, shell, isLossless: false, Guid.Empty, isScaffolded: false);
                    result.Add(new ParsedTypeGroup(state, grp.Props));
                }
            }

            return result;
        }

        private void PopulateParsedTypeProperties(List<ParsedTypeGroup> parsedGroups)
        {
            // Remap existing lossless properties' referenced Type IDs first
            foreach (var grp in parsedGroups)
            {
                if (!grp.State.IsLossless) continue;
                RemapLosslessTypeDescriptors(grp.State.Type);
            }

            foreach (var grp in parsedGroups)
            {
                if (grp.State.IsLossless) continue;

                var type = grp.State.Type;
                var existingMatch = grp.State.ExistingCatalogMatch;
                var existingPropsByName = existingMatch is not null && _opts.UpdateExisting
                    ? existingMatch.Properties.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    : null;

                for (int i = 0; i < grp.PropRows.Count; i++)
                {
                    var pr = grp.PropRows[i];
                    var desc = ExcelNotation.ParseTypeDescriptor(
                        pr.DataType,
                        type.Namespace,
                        (nameRef, nsCtx, kind) => ResolveTypeForDescriptor(nameRef, nsCtx, kind),
                        _warnings,
                        $"type '{type.QualifiedName}.{pr.Name}'");

                    Guid propId = existingPropsByName is not null && existingPropsByName.TryGetValue(pr.Name, out var exProp)
                        ? exProp.Id
                        : Guid.NewGuid();

                    var propDef = new PropertyDefinition
                    {
                        Id = propId,
                        OwnerTypeId = type.Id,
                        Name = pr.Name,
                        Description = pr.Description,
                        Type = desc,
                        IsNullable = pr.IsNullable,
                        IsOptional = pr.IsOptional,
                        SortOrder = i
                    };
                    propDef.SyncReferencedType();
                    type.Properties.Add(propDef);
                }
            }
        }

        private void RemapLosslessTypeDescriptors(TypeDefinition type)
        {
            for (int i = 0; i < type.Properties.Count; i++)
            {
                var p = type.Properties[i];
                p.OwnerTypeId = type.Id;
                p.Type = RemapDescriptorIds(p.Type);
                p.SyncReferencedType();
            }
        }

        private TypeDescriptor RemapDescriptorIds(TypeDescriptor desc)
        {
            if (desc.BaseKind == BaseTypeKind.Array && desc.ElementType is not null)
            {
                return TypeDescriptor.ArrayOf(RemapDescriptorIds(desc.ElementType), desc.ElementIsNullable);
            }

            if (desc.BaseKind == BaseTypeKind.Object && desc.ObjectTypeId is Guid oid && _typeIdRemap.TryGetValue(oid, out var mappedObjId))
            {
                return TypeDescriptor.ObjectOf(mappedObjId);
            }

            if (desc.BaseKind == BaseTypeKind.Enum && desc.EnumTypeId is Guid eid && _typeIdRemap.TryGetValue(eid, out var mappedEnumId))
            {
                return TypeDescriptor.EnumOf(mappedEnumId);
            }

            return desc;
        }

        private TypeEntityState RegisterParsedTypeState(
            string rawNs,
            string rawName,
            TypeDefinition model,
            bool isLossless,
            Guid origMetaId,
            bool isScaffolded)
        {
            var effectiveMatch = FindCatalogType(model.Namespace, model.Name, model.Kind);
            DotNetResolvedItemStatus status;

            if (effectiveMatch is not null)
            {
                if (_opts.UpdateExisting)
                {
                    status = DotNetResolvedItemStatus.UpdateExisting;
                    model.Id = effectiveMatch.Id;
                    if (string.IsNullOrWhiteSpace(model.Tags))
                    {
                        model.Tags = effectiveMatch.Tags;
                    }
                    if (!model.IsEnum)
                    {
                        PreserveMatchingPropertyIds(model, effectiveMatch);
                    }
                }
                else
                {
                    status = DotNetResolvedItemStatus.ReuseExisting;
                    model.Id = effectiveMatch.Id;
                }
            }
            else
            {
                status = DotNetResolvedItemStatus.CreateNew;
            }

            if (origMetaId != Guid.Empty)
            {
                _typeIdRemap[origMetaId] = model.Id;
                if (effectiveMatch is not null && isLossless)
                {
                    foreach (var origProp in model.Properties)
                    {
                        // Note: for UpdateExisting/ReuseExisting, map original snapshot property IDs to final property IDs by name
                        var targetMatch = status == DotNetResolvedItemStatus.ReuseExisting
                            ? effectiveMatch.Properties.FirstOrDefault(p => string.Equals(p.Name, origProp.Name, StringComparison.OrdinalIgnoreCase))
                            : origProp;

                        // Wait: PreserveMatchingPropertyIds already updated origProp.Id if UpdateExisting!
                        // Better: if caller passed CloneType(snapshotEnum/Type), capture snapshot property IDs beforehand!
                        if (targetMatch is not null)
                        {
                            _propIdRemap[origProp.Id] = targetMatch.Id;
                        }
                    }
                }
            }

            var state = new TypeEntityState
            {
                Key = $"{model.Kind}:{model.QualifiedName}",
                RawNamespace = rawNs.Trim(),
                RawName = rawName.Trim(),
                Type = model,
                Status = status,
                ExistingCatalogMatch = effectiveMatch,
                IsLossless = isLossless,
                IsScaffolded = isScaffolded,
                OriginalMetaId = origMetaId
            };

            if (origMetaId != Guid.Empty && isLossless)
            {
                // Ensure snapshot original prop IDs map accurately to live IDs (even after PreserveMatchingPropertyIds)
                var snapType = _wb.MetaEnvelope!.Snapshot.Types.FirstOrDefault(t => t.Id == origMetaId);
                if (snapType is not null)
                {
                    var targetProps = status == DotNetResolvedItemStatus.ReuseExisting && effectiveMatch is not null
                        ? effectiveMatch.Properties
                        : model.Properties;
                    foreach (var sp in snapType.Properties)
                    {
                        var tp = targetProps.FirstOrDefault(p => string.Equals(p.Name, sp.Name, StringComparison.OrdinalIgnoreCase));
                        if (tp is not null)
                        {
                            _propIdRemap[sp.Id] = tp.Id;
                            state.OriginalToFinalPropIds[sp.Id] = tp.Id;
                        }
                    }
                }
            }

            _typeEntities.Add(state);
            _typeByQualAndKind[$"{model.Kind}:{model.QualifiedName}"] = state;
            _typeByRawQualAndKind[$"{model.Kind}:{Qualify(rawNs, rawName)}"] = state;
            if (origMetaId != Guid.Empty)
            {
                _typeByOrigId[origMetaId] = state;
            }
            return state;
        }

        private TypeDefinition? ResolveTypeForDescriptor(string typeRef, string contextNamespace, TypeDefinitionKind desiredKind)
        {
            var clean = typeRef.Trim();
            if (string.IsNullOrEmpty(clean)) return null;

            // 1. Exact QualifiedName in workbook
            if (_typeByQualAndKind.TryGetValue($"{desiredKind}:{clean}", out var exactWb) ||
                _typeByRawQualAndKind.TryGetValue($"{desiredKind}:{clean}", out exactWb))
            {
                return exactWb.Type;
            }

            // 2. Context namespace + simple name in workbook
            var simple = clean.Contains('.') ? clean[(clean.LastIndexOf('.') + 1)..] : clean;
            if (!string.IsNullOrWhiteSpace(contextNamespace))
            {
                var ctxQual = $"{desiredKind}:{contextNamespace}.{simple}";
                if (_typeByQualAndKind.TryGetValue(ctxQual, out var ctxWb))
                {
                    return ctxWb.Type;
                }
            }

            // 3. Any matching simple name in workbook
            var simpleWb = _typeEntities.FirstOrDefault(s =>
                s.Type.Kind == desiredKind &&
                string.Equals(s.Type.Name, simple, StringComparison.OrdinalIgnoreCase));
            if (simpleWb is not null)
            {
                return simpleWb.Type;
            }

            // 4. Existing catalog types
            var catExact = _opts.ExistingCatalogTypes.FirstOrDefault(t =>
                t.Kind == desiredKind &&
                string.Equals(t.QualifiedName, clean, StringComparison.OrdinalIgnoreCase));
            if (catExact is not null) return catExact;

            if (!string.IsNullOrWhiteSpace(contextNamespace))
            {
                var catCtx = _opts.ExistingCatalogTypes.FirstOrDefault(t =>
                    t.Kind == desiredKind &&
                    string.Equals(t.Namespace, contextNamespace, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase));
                if (catCtx is not null) return catCtx;
            }

            return _opts.ExistingCatalogTypes.FirstOrDefault(t =>
                t.Kind == desiredKind &&
                string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase));
        }

        private sealed record OverviewMappingInfo(
            string RawNs,
            string Name,
            string SourceType,
            string TargetType,
            string Description,
            string[] RawHashRow);

        private Dictionary<string, OverviewMappingInfo> ParseOverviewMappingsTable()
        {
            var map = new Dictionary<string, OverviewMappingInfo>(StringComparer.OrdinalIgnoreCase);
            if (_wb.OverviewRows.Count < 2) return map;

            int headerRowIdx = -1;
            for (int r = 0; r < _wb.OverviewRows.Count; r++)
            {
                var row = _wb.OverviewRows[r];
                if (row.Any(c => string.Equals(c.Trim(), "Mapping Name", StringComparison.OrdinalIgnoreCase)) &&
                    row.Any(c => string.Equals(c.Trim(), "Source Type", StringComparison.OrdinalIgnoreCase)))
                {
                    headerRowIdx = r;
                    break;
                }
            }

            if (headerRowIdx < 0) return map;

            var colMap = BuildHeaderIndex(_wb.OverviewRows[headerRowIdx]);
            for (int r = headerRowIdx + 1; r < _wb.OverviewRows.Count; r++)
            {
                var row = _wb.OverviewRows[r];
                if (row.All(string.IsNullOrWhiteSpace)) continue;

                var rawNs = GetCol(row, colMap, "Mapping Namespace", "Namespace");
                var name = GetCol(row, colMap, "Mapping Name", "Name");
                if (string.IsNullOrWhiteSpace(name)) continue;

                var srcType = GetCol(row, colMap, "Source Type");
                var tgtType = GetCol(row, colMap, "Target Type");
                var desc = GetCol(row, colMap, "Description");

                var qual = Qualify(rawNs, name);
                map[qual] = new OverviewMappingInfo(
                    rawNs,
                    name,
                    srcType,
                    tgtType,
                    desc,
                    ["OVERVIEW", rawNs, name, srcType, tgtType, desc]);
            }

            return map;
        }

        private sealed class ParsedMappingRow
        {
            public required string GridPage { get; init; }
            public required string SourcePaths { get; init; }
            public required string SourceTypes { get; init; }
            public required string Expression { get; init; }
            public required string TargetPath { get; init; }
            public required string TargetType { get; init; }
            public required string NullableStr { get; init; }
            public required string OptionalStr { get; init; }
            public required string Comments { get; init; }
            public required string SourceRootHint { get; init; }
            public required string TargetRootHint { get; init; }
            public required string[] RawHashRow { get; init; }
        }

        private sealed record BuiltMappingEntry(
            string Key,
            MappingDefinition Mapping,
            string SourceTypeName,
            string TargetTypeName,
            DotNetResolvedItemStatus Status);

        private List<BuiltMappingEntry> ParseAndBuildMappings(
            bool allowLossless,
            Dictionary<string, OverviewMappingInfo> overviewMappings)
        {
            var results = new List<BuiltMappingEntry>();
            if (_wb.MappingRows.Count < 2 && overviewMappings.Count == 0)
            {
                return results;
            }

            var grouped = new Dictionary<string, (string RawNs, string Name, List<ParsedMappingRow> Rows)>(StringComparer.OrdinalIgnoreCase);

            if (_wb.MappingRows.Count >= 2)
            {
                var colMap = BuildHeaderIndex(_wb.MappingRows[0]);
                for (int r = 1; r < _wb.MappingRows.Count; r++)
                {
                    var row = _wb.MappingRows[r];
                    if (row.All(string.IsNullOrWhiteSpace)) continue;

                    var rawNs = GetCol(row, colMap, "Mapping Namespace", "Namespace");
                    var mapName = GetCol(row, colMap, "Mapping Name");
                    if (string.IsNullOrWhiteSpace(mapName))
                    {
                        mapName = overviewMappings.Count == 1
                            ? overviewMappings.Values.First().Name
                            : $"{_wb.FallbackBaseName}Mapping";
                        if (string.IsNullOrWhiteSpace(rawNs) && overviewMappings.Count == 1)
                        {
                            rawNs = overviewMappings.Values.First().RawNs;
                        }
                    }

                    var gridPage = GetCol(row, colMap, "Grid Page", "Page");
                    if (string.IsNullOrWhiteSpace(gridPage)) gridPage = "Main";

                    var srcPaths = GetCol(row, colMap, "Source Path(s)", "Source Path", "Source");
                    var srcTypes = GetCol(row, colMap, "Source Type(s)", "Source Type");
                    var expr = GetCol(
                        row,
                        colMap,
                        "Transformation / Expression",
                        "Transform / Functoid",
                        "Transformation / Functoid",
                        "Transformation",
                        "Transform",
                        "Expression",
                        "Functoid",
                        "Mapping Rule",
                        "Formula",
                        "Rule");
                    var tgtPath = GetCol(row, colMap, "Target Path", "Target Property", "Target");
                    var tgtType = GetCol(row, colMap, "Target Type");
                    var nullableStr = GetCol(row, colMap, "Nullable");
                    var optionalStr = GetCol(row, colMap, "Optional");
                    var statusStr = GetCol(row, colMap, "Status");
                    var comments = GetCol(row, colMap, "Comments", "Comment", "Notes");
                    var srcRootHint = GetCol(row, colMap, "Source Root Type", "Source Schema");
                    var tgtRootHint = GetCol(row, colMap, "Target Root Type", "Target Schema");

                    var rawQual = Qualify(rawNs, mapName);
                    if (!grouped.TryGetValue(rawQual, out var grp))
                    {
                        grp = (rawNs, mapName, []);
                        grouped[rawQual] = grp;
                    }

                    grp.Rows.Add(new ParsedMappingRow
                    {
                        GridPage = gridPage.Trim(),
                        SourcePaths = srcPaths.Trim(),
                        SourceTypes = srcTypes.Trim(),
                        Expression = expr.Trim(),
                        TargetPath = tgtPath.Trim(),
                        TargetType = tgtType.Trim(),
                        NullableStr = nullableStr.Trim(),
                        OptionalStr = optionalStr.Trim(),
                        Comments = comments.Trim(),
                        SourceRootHint = srcRootHint.Trim(),
                        TargetRootHint = tgtRootHint.Trim(),
                        RawHashRow = [rawNs, mapName, gridPage, srcPaths, srcTypes, expr, tgtPath, tgtType, nullableStr, optionalStr, statusStr, comments]
                    });
                }
            }

            // Include mappings defined on Overview that had zero rows on Mappings sheet
            foreach (var (qual, ov) in overviewMappings)
            {
                if (!grouped.ContainsKey(qual))
                {
                    grouped[qual] = (ov.RawNs, ov.Name, []);
                }
            }

            var metaMappingsByQual = allowLossless
                ? _wb.MetaEnvelope!.Snapshot.Mappings.ToDictionary(m => m.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, MappingDefinition>(StringComparer.OrdinalIgnoreCase);

            foreach (var (rawQual, grp) in grouped)
            {
                overviewMappings.TryGetValue(rawQual, out var ovInfo);
                var hashRows = new List<string[]>();
                if (ovInfo is not null)
                {
                    hashRows.Add(ovInfo.RawHashRow);
                }
                else
                {
                    hashRows.Add(["OVERVIEW", grp.RawNs, grp.Name, string.Empty, string.Empty, string.Empty]);
                }
                foreach (var pr in grp.Rows)
                {
                    hashRows.Add(pr.RawHashRow);
                }

                var rowHash = ExcelCatalogExporter.ComputeEntityHash(hashRows);
                bool canRestoreLossless = allowLossless &&
                                          _wb.MetaEnvelope!.MappingRowHashes.TryGetValue(rawQual, out var expectedHash) &&
                                          string.Equals(rowHash, expectedHash, StringComparison.Ordinal) &&
                                          metaMappingsByQual.TryGetValue(rawQual, out _);

                if (canRestoreLossless && metaMappingsByQual.TryGetValue(rawQual, out var snapshotMapping))
                {
                    var restored = RestoreLosslessMapping(snapshotMapping, out var srcName, out var tgtName);
                    var (status, finalId) = ResolveMappingCollision(restored);
                    restored.Id = finalId;
                    results.Add(new BuiltMappingEntry(restored.QualifiedName, restored, srcName, tgtName, status));
                    continue;
                }

                var built = BuildMappingFromVisibleRows(grp.RawNs, grp.Name, ovInfo, grp.Rows, out var builtSrcName, out var builtTgtName);
                var (builtStatus, builtFinalId) = ResolveMappingCollision(built);
                built.Id = builtFinalId;
                results.Add(new BuiltMappingEntry(built.QualifiedName, built, builtSrcName, builtTgtName, builtStatus));
            }

            return results;
        }

        private MappingDefinition RestoreLosslessMapping(
            MappingDefinition snapshot,
            out string sourceTypeName,
            out string targetTypeName)
        {
            // Bring over any custom functoids referenced by this lossless mapping that do not exist yet
            foreach (var page in snapshot.GridPages)
            {
                foreach (var fi in page.FunctoidInstances)
                {
                    if (_functoidsById.ContainsKey(fi.FunctoidDefinitionId)) continue;
                    var snapCustom = _wb.MetaEnvelope!.Snapshot.CustomFunctoids
                        .FirstOrDefault(f => f.Id == fi.FunctoidDefinitionId);
                    if (snapCustom is not null)
                    {
                        var cloneFn = CloneFunctoid(snapCustom);
                        _functoidsById[cloneFn.Id] = cloneFn;
                        _allFunctoids.Add(cloneFn);
                        _customFunctoidsToCreate.Add(cloneFn);
                    }
                }
            }

            var newMapId = Guid.NewGuid();
            var srcId = _typeIdRemap.TryGetValue(snapshot.SourceTypeId, out var remappedSrc) ? remappedSrc : snapshot.SourceTypeId;
            var tgtId = _typeIdRemap.TryGetValue(snapshot.TargetTypeId, out var remappedTgt) ? remappedTgt : snapshot.TargetTypeId;

            sourceTypeName = ResolveTypeDisplayName(srcId);
            targetTypeName = ResolveTypeDisplayName(tgtId);

            var pages = new List<MappingGridPage>(snapshot.GridPages.Count);
            foreach (var sp in snapshot.GridPages.OrderBy(p => p.SortOrder))
            {
                var newPageId = Guid.NewGuid();
                var funcIdMap = new Dictionary<Guid, Guid>();
                var newFuncs = new List<MappingFunctoidInstance>(sp.FunctoidInstances.Count);

                foreach (var sf in sp.FunctoidInstances)
                {
                    var newFuncId = Guid.NewGuid();
                    funcIdMap[sf.Id] = newFuncId;
                    var clonedCfg = new Dictionary<string, string>(sf.ConfigValues, StringComparer.OrdinalIgnoreCase);
                    if (clonedCfg.TryGetValue(ConstantFunctoidHelper.KeyEnumTypeId, out var rawEid) &&
                        Guid.TryParse(rawEid, out var oldEid) &&
                        _typeIdRemap.TryGetValue(oldEid, out var mappedEid))
                    {
                        clonedCfg[ConstantFunctoidHelper.KeyEnumTypeId] = mappedEid.ToString("D");
                    }

                    newFuncs.Add(new MappingFunctoidInstance
                    {
                        Id = newFuncId,
                        GridPageId = newPageId,
                        FunctoidDefinitionId = sf.FunctoidDefinitionId,
                        X = sf.X,
                        Y = sf.Y,
                        Comment = sf.Comment,
                        LabelOverride = sf.LabelOverride,
                        ConfigValues = clonedCfg
                    });
                }

                var newLinks = new List<MappingLink>(sp.Links.Count);
                foreach (var sl in sp.Links)
                {
                    newLinks.Add(new MappingLink
                    {
                        Id = Guid.NewGuid(),
                        GridPageId = newPageId,
                        SourcePropertyPath = RemapPropertyPath(sl.SourcePropertyPath),
                        SourceFunctoidInstanceId = sl.SourceFunctoidInstanceId is Guid sfid && funcIdMap.TryGetValue(sfid, out var mappedSrcFn)
                            ? mappedSrcFn
                            : null,
                        TargetPropertyPath = RemapPropertyPath(sl.TargetPropertyPath),
                        TargetFunctoidInstanceId = sl.TargetFunctoidInstanceId is Guid tfid && funcIdMap.TryGetValue(tfid, out var mappedTgtFn)
                            ? mappedTgtFn
                            : null,
                        TargetInputIndex = sl.TargetInputIndex,
                        Comment = sl.Comment
                    });
                }

                pages.Add(new MappingGridPage
                {
                    Id = newPageId,
                    MappingId = newMapId,
                    Name = sp.Name,
                    SortOrder = sp.SortOrder,
                    FunctoidInstances = newFuncs,
                    Links = newLinks
                });
            }

            return new MappingDefinition
            {
                Id = newMapId,
                Name = snapshot.Name,
                Namespace = snapshot.Namespace,
                Tags = snapshot.Tags,
                Description = snapshot.Description,
                SourceTypeId = srcId,
                TargetTypeId = tgtId,
                GridPages = pages
            };
        }

        private MappingDefinition BuildMappingFromVisibleRows(
            string rawNs,
            string mappingName,
            OverviewMappingInfo? ovInfo,
            List<ParsedMappingRow> rows,
            out string sourceTypeName,
            out string targetTypeName)
        {
            var effectiveNs = CodeImportHelpers.ResolveNamespace(_opts.TargetNamespace, rawNs);

            var rawSrcTypeSpec = !string.IsNullOrWhiteSpace(ovInfo?.SourceType)
                ? ovInfo.SourceType
                : rows.Select(r => r.SourceRootHint).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                  ?? $"{mappingName}Source";

            var rawTgtTypeSpec = !string.IsNullOrWhiteSpace(ovInfo?.TargetType)
                ? ovInfo.TargetType
                : rows.Select(r => r.TargetRootHint).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                  ?? $"{mappingName}Target";

            var srcRoot = ResolveOrScaffoldRootType(rawSrcTypeSpec, effectiveNs, mappingName);
            var tgtRoot = ResolveOrScaffoldRootType(rawTgtTypeSpec, effectiveNs, mappingName);

            sourceTypeName = srcRoot.QualifiedName;
            targetTypeName = tgtRoot.QualifiedName;

            var mapping = new MappingDefinition
            {
                Id = Guid.NewGuid(),
                Name = mappingName.Trim(),
                Namespace = effectiveNs,
                Description = ovInfo?.Description?.Trim() ?? string.Empty,
                SourceTypeId = srcRoot.Id,
                TargetTypeId = tgtRoot.Id,
                GridPages = []
            };

            var pagesByName = new Dictionary<string, MappingGridPage>(StringComparer.OrdinalIgnoreCase);
            var rowCounterByPage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                if (!pagesByName.TryGetValue(row.GridPage, out var page))
                {
                    page = new MappingGridPage
                    {
                        Id = Guid.NewGuid(),
                        MappingId = mapping.Id,
                        Name = row.GridPage,
                        SortOrder = mapping.GridPages.Count
                    };
                    pagesByName[row.GridPage] = page;
                    mapping.GridPages.Add(page);
                    rowCounterByPage[row.GridPage] = 0;
                }

                if (string.IsNullOrWhiteSpace(row.TargetPath))
                {
                    continue;
                }

                int rowOrdinal = rowCounterByPage[row.GridPage]++;

                // Parse source paths & types
                var srcDisplayPaths = SplitOutsideParensAndQuotes(row.SourcePaths)
                    .Where(s => !string.IsNullOrWhiteSpace(s) && s != "(generator)" && s != "—")
                    .ToList();
                var srcTypeTokens = SplitOutsideParensAndQuotes(row.SourceTypes).ToList();

                var resolvedSrcPathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < srcDisplayPaths.Count; i++)
                {
                    var sDisp = srcDisplayPaths[i];
                    var sTypeHint = i < srcTypeTokens.Count ? srcTypeTokens[i] : string.Empty;
                    var guidPath = ResolveOrScaffoldPropertyPath(
                        srcRoot,
                        sDisp,
                        sTypeHint,
                        isNullable: false,
                        isOptional: false,
                        effectiveNs);

                    if (!string.IsNullOrEmpty(guidPath))
                    {
                        resolvedSrcPathMap[sDisp] = guidPath;
                    }
                }

                // Resolve or scaffold target path
                var tgtGuidPath = ResolveOrScaffoldPropertyPath(
                    tgtRoot,
                    row.TargetPath,
                    row.TargetType,
                    ExcelNotation.ParseYesNo(row.NullableStr),
                    ExcelNotation.ParseYesNo(row.OptionalStr),
                    effectiveNs);

                if (string.IsNullOrEmpty(tgtGuidPath))
                {
                    AddWarning($"Mapping '{mapping.QualifiedName}': could not resolve target path '{row.TargetPath}' on '{tgtRoot.QualifiedName}'.");
                    continue;
                }

                // Wire Direct Copy / Functoid Expression / Free-text comment rule
                var expr = row.Expression;
                if (string.IsNullOrWhiteSpace(expr) ||
                    string.Equals(expr, "Direct Copy", StringComparison.OrdinalIgnoreCase) ||
                    expr == "—")
                {
                    if (srcDisplayPaths.Count == 0)
                    {
                        AddWarning($"Mapping '{mapping.QualifiedName}' ({row.TargetPath}): direct copy has no Source Path.");
                        continue;
                    }

                    foreach (var sDisp in srcDisplayPaths)
                    {
                        if (!resolvedSrcPathMap.TryGetValue(sDisp, out var sGuidPath)) continue;
                        page.Links.Add(new MappingLink
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            SourcePropertyPath = sGuidPath,
                            TargetPropertyPath = tgtGuidPath,
                            Comment = row.Comments
                        });
                    }
                    continue;
                }

                if (ExcelNotation.TryParseFunctoidExpression(expr, out var call) &&
                    call is not null &&
                    TryBuildFunctoidSubgraph(
                        call,
                        page,
                        srcRoot,
                        resolvedSrcPathMap,
                        effectiveNs,
                        rowOrdinal,
                        depth: 0,
                        out var rootFuncId))
                {
                    page.Links.Add(new MappingLink
                    {
                        Id = Guid.NewGuid(),
                        GridPageId = page.Id,
                        SourceFunctoidInstanceId = rootFuncId,
                        TargetPropertyPath = tgtGuidPath,
                        Comment = row.Comments
                    });
                    continue;
                }

                // Free-text business rule fallback: preserve full rule text in link Comment
                var combinedComment = string.IsNullOrWhiteSpace(row.Comments)
                    ? expr
                    : $"{expr} — {row.Comments}";

                if (srcDisplayPaths.Count > 0)
                {
                    foreach (var sDisp in srcDisplayPaths)
                    {
                        if (!resolvedSrcPathMap.TryGetValue(sDisp, out var sGuidPath)) continue;
                        page.Links.Add(new MappingLink
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            SourcePropertyPath = sGuidPath,
                            TargetPropertyPath = tgtGuidPath,
                            Comment = combinedComment
                        });
                    }
                    AddWarning($"Mapping '{mapping.QualifiedName}' ({row.TargetPath}): rule '{expr}' imported as direct wire with comment.");
                }
                else
                {
                    var constDef = FindFunctoid("Constant");
                    if (constDef is not null)
                    {
                        var constInst = new MappingFunctoidInstance
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            FunctoidDefinitionId = constDef.Id,
                            X = 280,
                            Y = 70 + rowOrdinal * 84,
                            Comment = combinedComment,
                            ConfigValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["value"] = string.Empty,
                                ["type"] = "string"
                            }
                        };
                        page.FunctoidInstances.Add(constInst);
                        page.Links.Add(new MappingLink
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            SourceFunctoidInstanceId = constInst.Id,
                            TargetPropertyPath = tgtGuidPath,
                            Comment = combinedComment
                        });
                        AddWarning($"Mapping '{mapping.QualifiedName}' ({row.TargetPath}): generator rule '{expr}' preserved as Constant placeholder with comment.");
                    }
                }
            }

            if (mapping.GridPages.Count == 0)
            {
                mapping.GridPages.Add(new MappingGridPage
                {
                    Id = Guid.NewGuid(),
                    MappingId = mapping.Id,
                    Name = "Main",
                    SortOrder = 0
                });
            }

            return mapping;
        }

        private bool TryBuildFunctoidSubgraph(
            ExcelNotation.ExprCall call,
            MappingGridPage page,
            TypeDefinition srcRoot,
            Dictionary<string, string> resolvedSrcPathMap,
            string effectiveNs,
            int rowOrdinal,
            int depth,
            out Guid functoidInstanceId)
        {
            functoidInstanceId = Guid.Empty;
            var def = FindFunctoid(call.FunctionName);
            if (def is null)
            {
                return false;
            }

            var inst = new MappingFunctoidInstance
            {
                Id = Guid.NewGuid(),
                GridPageId = page.Id,
                FunctoidDefinitionId = def.Id,
                X = Math.Max(60, 320 - depth * 150),
                Y = 70 + rowOrdinal * 84 + depth * 18,
                ConfigValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            foreach (var cp in def.ConfigParams)
            {
                if (!string.IsNullOrEmpty(cp.DefaultValue))
                {
                    inst.ConfigValues[cp.Key] = cp.DefaultValue;
                }
            }

            var stagedLinks = new List<MappingLink>();
            var stagedFunctoids = new List<MappingFunctoidInstance>();
            int positionalPin = 0;

            foreach (var arg in call.Arguments)
            {
                switch (arg)
                {
                    case ExcelNotation.ExprArg.NamedConfig nc:
                        inst.ConfigValues[nc.Key] = nc.Value;
                        break;

                    case ExcelNotation.ExprArg.StringLiteral sl:
                        if (!TryAssignPositionalConfigOrConstant(
                                def, inst, sl.Value, "string", ref positionalPin,
                                page, rowOrdinal, depth, stagedFunctoids, stagedLinks))
                        {
                            return false;
                        }
                        break;

                    case ExcelNotation.ExprArg.NestedCall nested:
                        if (!TryBuildFunctoidSubgraph(
                                nested.Call, page, srcRoot, resolvedSrcPathMap,
                                effectiveNs, rowOrdinal, depth + 1, out var nestedId))
                        {
                            return false;
                        }
                        stagedLinks.Add(new MappingLink
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            SourceFunctoidInstanceId = nestedId,
                            TargetFunctoidInstanceId = inst.Id,
                            TargetInputIndex = positionalPin++
                        });
                        break;

                    case ExcelNotation.ExprArg.PathOrValue pv:
                    {
                        var token = pv.Token.Trim();
                        bool matchesSource = resolvedSrcPathMap.TryGetValue(token, out var existingGuidPath);
                        if (!matchesSource && !token.Contains('.'))
                        {
                            var suffixMatches = resolvedSrcPathMap
                                .Where(kv => kv.Key.EndsWith("." + token, StringComparison.OrdinalIgnoreCase))
                                .Select(kv => kv.Value)
                                .ToList();
                            if (suffixMatches.Count == 1)
                            {
                                matchesSource = true;
                                existingGuidPath = suffixMatches[0];
                            }
                        }

                        if (!matchesSource &&
                            def.PresetKey == "preset.constant" &&
                            call.Arguments.Count == 1 &&
                            token.LastIndexOf('.') is > 0 and int lastDot &&
                            !PathExistsOnType(srcRoot, token))
                        {
                            var enumRef = token[..lastDot].Trim();
                            var memberPart = token[(lastDot + 1)..].Trim();
                            var resolvedEnum = ResolveTypeForDescriptor(enumRef, effectiveNs, TypeDefinitionKind.Enum);
                            if (resolvedEnum is not null)
                            {
                                inst.ConfigValues[ConstantFunctoidHelper.KeyType] = "enum";
                                inst.ConfigValues[ConstantFunctoidHelper.KeyEnumTypeId] = resolvedEnum.Id.ToString("D");
                                inst.ConfigValues[ConstantFunctoidHelper.KeyValue] = memberPart;
                                break;
                            }
                        }

                        if (!matchesSource && ExcelNotation.TryInferLiteralConstantType(token, out var litType) &&
                            !PathExistsOnType(srcRoot, token))
                        {
                            if (!TryAssignPositionalConfigOrConstant(
                                    def, inst, token, litType, ref positionalPin,
                                    page, rowOrdinal, depth, stagedFunctoids, stagedLinks))
                            {
                                return false;
                            }
                            break;
                        }

                        var guidPath = matchesSource
                            ? existingGuidPath!
                            : ResolveOrScaffoldPropertyPath(srcRoot, token, string.Empty, isNullable: false, isOptional: false, effectiveNs);

                        if (string.IsNullOrEmpty(guidPath))
                        {
                            return false;
                        }

                        stagedLinks.Add(new MappingLink
                        {
                            Id = Guid.NewGuid(),
                            GridPageId = page.Id,
                            SourcePropertyPath = guidPath,
                            TargetFunctoidInstanceId = inst.Id,
                            TargetInputIndex = positionalPin++
                        });
                        break;
                    }
                }
            }

            if (def.PresetKey == "preset.constant" &&
                inst.ConfigValues.TryGetValue(ConstantFunctoidHelper.KeyType, out var rawConstType) &&
                rawConstType.StartsWith("enum:", StringComparison.OrdinalIgnoreCase))
            {
                var enumTarget = rawConstType["enum:".Length..].Trim();
                TypeDefinition? resolvedEnum = Guid.TryParse(enumTarget, out var parsedEid) &&
                                               LookupTypeById(parsedEid) is { IsEnum: true } byId
                    ? byId
                    : ResolveTypeForDescriptor(enumTarget, effectiveNs, TypeDefinitionKind.Enum);

                if (resolvedEnum is not null)
                {
                    inst.ConfigValues[ConstantFunctoidHelper.KeyType] = "enum";
                    inst.ConfigValues[ConstantFunctoidHelper.KeyEnumTypeId] = resolvedEnum.Id.ToString("D");

                    if (inst.ConfigValues.TryGetValue(ConstantFunctoidHelper.KeyValue, out var curVal) &&
                        !string.IsNullOrWhiteSpace(curVal))
                    {
                        var tokens = ConstantFunctoidHelper.ParseFlagOrMemberTokens(curVal, resolvedEnum.IsFlagsEnum);
                        var canonicalByUpper = resolvedEnum.EnumMembers.ToDictionary(m => m.Name, m => m.Name, StringComparer.OrdinalIgnoreCase);
                        var normalizedTokens = tokens.Select(t => canonicalByUpper.TryGetValue(t, out var cname) ? cname : t).ToList();
                        inst.ConfigValues[ConstantFunctoidHelper.KeyValue] = resolvedEnum.IsFlagsEnum
                            ? string.Join(", ", normalizedTokens)
                            : normalizedTokens.FirstOrDefault() ?? string.Empty;
                    }
                }
            }

            page.FunctoidInstances.AddRange(stagedFunctoids);
            page.FunctoidInstances.Add(inst);
            page.Links.AddRange(stagedLinks);
            functoidInstanceId = inst.Id;
            return true;
        }

        private bool TryAssignPositionalConfigOrConstant(
            FunctoidDefinition def,
            MappingFunctoidInstance targetInst,
            string literalValue,
            string literalType,
            ref int positionalPin,
            MappingGridPage page,
            int rowOrdinal,
            int depth,
            List<MappingFunctoidInstance> stagedFunctoids,
            List<MappingLink> stagedLinks)
        {
            // 0-input generator like Constant("USD") -> write directly to first ConfigParam
            if (def.Inputs.Count == 0 && !def.IsVariadic && def.ConfigParams.Count > 0)
            {
                targetInst.ConfigValues[def.ConfigParams[0].Key] = literalValue;
                if (def.ConfigParams.Any(c => string.Equals(c.Key, "type", StringComparison.OrdinalIgnoreCase)))
                {
                    targetInst.ConfigValues["type"] = literalType;
                }
                return true;
            }

            // Excess positional literal after fixed inputs on non-variadic functoids (e.g. FormatDate(dt, "yyyy-MM-dd"))
            if (!def.IsVariadic && positionalPin >= def.Inputs.Count)
            {
                int cfgIdx = positionalPin - def.Inputs.Count;
                if (cfgIdx < def.ConfigParams.Count)
                {
                    targetInst.ConfigValues[def.ConfigParams[cfgIdx].Key] = literalValue;
                    positionalPin++;
                    return true;
                }
            }

            // Otherwise synthesize a Constant functoid wired into this input pin (e.g. Concat(FirstName, " ", LastName))
            var constDef = FindFunctoid("Constant");
            if (constDef is null) return false;

            var constInst = new MappingFunctoidInstance
            {
                Id = Guid.NewGuid(),
                GridPageId = page.Id,
                FunctoidDefinitionId = constDef.Id,
                X = Math.Max(40, targetInst.X - 150),
                Y = targetInst.Y + positionalPin * 46,
                ConfigValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["value"] = literalValue,
                    ["type"] = literalType
                }
            };
            stagedFunctoids.Add(constInst);
            stagedLinks.Add(new MappingLink
            {
                Id = Guid.NewGuid(),
                GridPageId = page.Id,
                SourceFunctoidInstanceId = constInst.Id,
                TargetFunctoidInstanceId = targetInst.Id,
                TargetInputIndex = positionalPin++
            });
            return true;
        }

        private FunctoidDefinition? FindFunctoid(string nameOrPreset)
        {
            return _allFunctoids.FirstOrDefault(f =>
                       string.Equals(f.Name, nameOrPreset, StringComparison.OrdinalIgnoreCase))
                   ?? _allFunctoids.FirstOrDefault(f =>
                       string.Equals(f.PresetKey, nameOrPreset, StringComparison.OrdinalIgnoreCase));
        }

        private TypeDefinition ResolveOrScaffoldRootType(string rawTypeSpec, string defaultNamespace, string mappingName)
        {
            var trimmed = rawTypeSpec.Trim();
            string ns = defaultNamespace;
            string name = trimmed;

            int dotIdx = trimmed.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx + 1 < trimmed.Length)
            {
                ns = string.IsNullOrWhiteSpace(_opts.TargetNamespace)
                    ? trimmed[..dotIdx].Trim()
                    : _opts.TargetNamespace.Trim();
                name = trimmed[(dotIdx + 1)..].Trim();
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"{mappingName}Type";
            }

            var existing = ResolveTypeForDescriptor(Qualify(ns, name), ns, TypeDefinitionKind.Object)
                           ?? ResolveTypeForDescriptor(name, ns, TypeDefinitionKind.Object);
            if (existing is not null)
            {
                return existing;
            }

            var scaffolded = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Kind = TypeDefinitionKind.Object,
                Name = name,
                Namespace = ns,
                Description = $"Auto-scaffolded from Excel mapping '{mappingName}'."
            };
            RegisterParsedTypeState(ns, name, scaffolded, isLossless: false, Guid.Empty, isScaffolded: true);
            AddWarning($"Auto-scaffolded missing root type '{scaffolded.QualifiedName}' from Mappings sheet.");
            return scaffolded;
        }

        private bool PathExistsOnType(TypeDefinition rootType, string displayPath)
        {
            var segments = displayPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var current = rootType;
            for (int i = 0; i < segments.Length; i++)
            {
                if (current is null) return false;
                var seg = segments[i].Trim();
                bool isArr = seg.EndsWith("[]", StringComparison.Ordinal);
                var propName = isArr ? seg[..^2].Trim() : seg;
                var prop = current.Properties.FirstOrDefault(p => string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase));
                if (prop is null) return false;
                if (i == segments.Length - 1) return true;

                Guid? nextId = prop.Type.BaseKind switch
                {
                    BaseTypeKind.Object => prop.Type.ObjectTypeId,
                    BaseTypeKind.Array when prop.Type.ElementType?.BaseKind == BaseTypeKind.Object => prop.Type.ElementType.ObjectTypeId,
                    _ => null
                };
                if (!nextId.HasValue) return false;
                current = LookupTypeById(nextId.Value);
            }
            return false;
        }

        private string? ResolveOrScaffoldPropertyPath(
            TypeDefinition rootType,
            string displayPath,
            string leafTypeHint,
            bool isNullable,
            bool isOptional,
            string defaultNs)
        {
            var segments = displayPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return null;

            var currentContainer = rootType;
            var pathSegments = new List<string>();

            for (int i = 0; i < segments.Length; i++)
            {
                var rawSeg = segments[i].Trim();
                if (string.IsNullOrEmpty(rawSeg)) continue;

                bool isArraySegment = rawSeg.EndsWith("[]", StringComparison.Ordinal);
                var propName = isArraySegment ? rawSeg[..^2].Trim() : rawSeg;
                if (string.IsNullOrEmpty(propName)) return null;

                bool isLeaf = i == segments.Length - 1;
                var prop = currentContainer.Properties.FirstOrDefault(p =>
                    string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase));

                if (prop is null)
                {
                    if (!CanMutateContainer(currentContainer))
                    {
                        AddWarning($"Property '{propName}' in path '{displayPath}' was not found on existing catalog type '{currentContainer.QualifiedName}'. Enable 'Update existing' or add it on a Types sheet.");
                        return null;
                    }

                    if (isLeaf)
                    {
                        var leafDesc = ParseLeafTypeWithArrayFlag(
                            leafTypeHint,
                            isArraySegment,
                            currentContainer.Namespace,
                            $"path '{currentContainer.Name}.{propName}'");

                        prop = new PropertyDefinition
                        {
                            Id = Guid.NewGuid(),
                            OwnerTypeId = currentContainer.Id,
                            Name = propName,
                            Type = leafDesc,
                            IsNullable = isNullable,
                            IsOptional = isOptional,
                            SortOrder = currentContainer.Properties.Count
                        };
                        prop.SyncReferencedType();
                        currentContainer.Properties.Add(prop);

                        pathSegments.Add(prop.Id.ToString());
                        if (isArraySegment && leafDesc.BaseKind == BaseTypeKind.Array && leafDesc.ElementType?.BaseKind != BaseTypeKind.Object)
                        {
                            pathSegments.Add(PropertyPathResolver.ArrayItemToken);
                        }
                        break;
                    }
                    else
                    {
                        // Intermediate object or array-of-object container
                        var childTypeName = isArraySegment
                            ? CodeImportHelpers.MakeSingularChildName(currentContainer.Name, propName)
                            : JsonTypeImporter.ToPascalIdentifier(propName);

                        var childType = ResolveTypeForDescriptor(
                            Qualify(currentContainer.Namespace, childTypeName),
                            currentContainer.Namespace,
                            TypeDefinitionKind.Object);

                        if (childType is null)
                        {
                            childType = new TypeDefinition
                            {
                                Id = Guid.NewGuid(),
                                Kind = TypeDefinitionKind.Object,
                                Name = childTypeName,
                                Namespace = string.IsNullOrWhiteSpace(currentContainer.Namespace) ? defaultNs : currentContainer.Namespace,
                                Description = $"Auto-scaffolded nested type for '{currentContainer.Name}.{propName}'."
                            };
                            RegisterParsedTypeState(childType.Namespace, childType.Name, childType, isLossless: false, Guid.Empty, isScaffolded: true);
                        }

                        var propDesc = isArraySegment
                            ? TypeDescriptor.ArrayOf(TypeDescriptor.ObjectOf(childType.Id))
                            : TypeDescriptor.ObjectOf(childType.Id);

                        prop = new PropertyDefinition
                        {
                            Id = Guid.NewGuid(),
                            OwnerTypeId = currentContainer.Id,
                            Name = propName,
                            Type = propDesc,
                            SortOrder = currentContainer.Properties.Count
                        };
                        prop.SyncReferencedType();
                        currentContainer.Properties.Add(prop);
                        pathSegments.Add(prop.Id.ToString());
                        currentContainer = childType;
                        continue;
                    }
                }
                else
                {
                    pathSegments.Add(prop.Id.ToString());
                    if (isLeaf)
                    {
                        if (isArraySegment &&
                            prop.Type.BaseKind == BaseTypeKind.Array &&
                            prop.Type.ElementType?.BaseKind != BaseTypeKind.Object)
                        {
                            pathSegments.Add(PropertyPathResolver.ArrayItemToken);
                        }
                        break;
                    }

                    Guid? nextTypeId = prop.Type.BaseKind switch
                    {
                        BaseTypeKind.Object => prop.Type.ObjectTypeId,
                        BaseTypeKind.Array when prop.Type.ElementType?.BaseKind == BaseTypeKind.Object => prop.Type.ElementType.ObjectTypeId,
                        _ => null
                    };

                    if (!nextTypeId.HasValue) return null;
                    var nextType = LookupTypeById(nextTypeId.Value);
                    if (nextType is null) return null;
                    currentContainer = nextType;
                }
            }

            return pathSegments.Count > 0 ? string.Join('/', pathSegments) : null;
        }

        private TypeDescriptor ParseLeafTypeWithArrayFlag(
            string leafTypeHint,
            bool isArraySegment,
            string currentNs,
            string contextLabel)
        {
            if (string.IsNullOrWhiteSpace(leafTypeHint))
            {
                return isArraySegment
                    ? TypeDescriptor.ArrayOf(TypeDescriptor.ScalarString())
                    : TypeDescriptor.ScalarString();
            }

            var parsed = ExcelNotation.ParseTypeDescriptor(
                leafTypeHint,
                currentNs,
                (n, nsCtx, k) => ResolveTypeForDescriptor(n, nsCtx, k),
                _warnings,
                contextLabel);

            if (isArraySegment && parsed.BaseKind != BaseTypeKind.Array)
            {
                return TypeDescriptor.ArrayOf(parsed);
            }
            return parsed;
        }

        private bool CanMutateContainer(TypeDefinition container)
        {
            var state = _typeEntities.FirstOrDefault(s => s.Type.Id == container.Id);
            if (state is null)
            {
                // Existing catalog type not in workbook
                return false;
            }
            return state.Status != DotNetResolvedItemStatus.ReuseExisting;
        }

        private TypeDefinition? LookupTypeById(Guid id)
        {
            var wb = _typeEntities.FirstOrDefault(s => s.Type.Id == id);
            if (wb is not null)
            {
                return wb.Status == DotNetResolvedItemStatus.ReuseExisting && wb.ExistingCatalogMatch is not null
                    ? wb.ExistingCatalogMatch
                    : wb.Type;
            }
            return _opts.ExistingCatalogTypes.FirstOrDefault(t => t.Id == id);
        }

        private string ResolveTypeDisplayName(Guid typeId)
        {
            var found = LookupTypeById(typeId);
            return found?.QualifiedName ?? "(missing)";
        }

        private (DotNetResolvedItemStatus Status, Guid FinalId) ResolveMappingCollision(MappingDefinition candidate)
        {
            var match = _opts.ExistingMappings.FirstOrDefault(m =>
                string.Equals(m.Namespace, candidate.Namespace, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.Name, candidate.Name, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                return (DotNetResolvedItemStatus.CreateNew, candidate.Id);
            }

            return _opts.UpdateExisting
                ? (DotNetResolvedItemStatus.UpdateExisting, match.Id)
                : (DotNetResolvedItemStatus.ReuseExisting, match.Id);
        }

        private void ApplyTypeSelectionState()
        {
            if (_opts.SelectedTypeKeys is null) return;
            foreach (var state in _typeEntities)
            {
                state.IsIncluded = _opts.SelectedTypeKeys.Contains(state.Key);
            }
        }

        private List<ExcelMappingPreviewItem> BuildMappingPreviewItems(List<BuiltMappingEntry> entries)
        {
            var combinedTypeCatalog = new Dictionary<Guid, TypeDefinition>();
            foreach (var et in _opts.ExistingCatalogTypes)
            {
                combinedTypeCatalog[et.Id] = et;
            }
            foreach (var st in _typeEntities)
            {
                var eff = st.Status == DotNetResolvedItemStatus.ReuseExisting && st.ExistingCatalogMatch is not null
                    ? st.ExistingCatalogMatch
                    : st.Type;
                combinedTypeCatalog[eff.Id] = eff;
            }

            var previewList = new List<ExcelMappingPreviewItem>(entries.Count);
            foreach (var entry in entries)
            {
                bool isIncluded = _opts.SelectedMappingKeys is null || _opts.SelectedMappingKeys.Contains(entry.Key);
                combinedTypeCatalog.TryGetValue(entry.Mapping.SourceTypeId, out var srcType);

                var wires = new List<ExcelMappingWireSummary>();
                foreach (var page in entry.Mapping.GridPages.OrderBy(p => p.SortOrder))
                {
                    foreach (var link in page.Links.Where(l => !string.IsNullOrWhiteSpace(l.TargetPropertyPath)))
                    {
                        var fmt = ExcelNotation.FormatLinkForExcel(link, page, srcType, combinedTypeCatalog, _functoidsById);
                        var tgtRes = PropertyPathResolver.Resolve(
                            combinedTypeCatalog.GetValueOrDefault(entry.Mapping.TargetTypeId),
                            link.TargetPropertyPath,
                            combinedTypeCatalog);
                        wires.Add(new ExcelMappingWireSummary(
                            page.Name,
                            fmt.SourcePaths,
                            fmt.Expression,
                            tgtRes.IsValid ? tgtRes.DisplayPath : (link.TargetPropertyPath ?? "?"),
                            fmt.Comments));
                    }
                }

                previewList.Add(new ExcelMappingPreviewItem(
                    entry.Key,
                    entry.Mapping,
                    entry.SourceTypeName,
                    entry.TargetTypeName,
                    entry.Status,
                    isIncluded,
                    wires));
            }
            return previewList;
        }

        private string? RemapPropertyPath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return rawPath;
            var segs = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segs.Length; i++)
            {
                if (string.Equals(segs[i], PropertyPathResolver.ArrayItemToken, StringComparison.Ordinal))
                {
                    continue;
                }
                if (Guid.TryParse(segs[i], out var oldPropId) && _propIdRemap.TryGetValue(oldPropId, out var newPropId))
                {
                    segs[i] = newPropId.ToString();
                }
            }
            return string.Join('/', segs);
        }

        private TypeDefinition? FindCatalogType(string ns, string name, TypeDefinitionKind kind) =>
            _opts.ExistingCatalogTypes.FirstOrDefault(t =>
                t.Kind == kind &&
                string.Equals(t.Namespace, ns, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

        private static void PreserveMatchingPropertyIds(TypeDefinition target, TypeDefinition existingMatch)
        {
            if (target.IsEnum || existingMatch.Properties.Count == 0) return;

            var byName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in existingMatch.Properties)
            {
                byName.TryAdd(p.Name, p.Id);
            }

            foreach (var p in target.Properties)
            {
                p.OwnerTypeId = target.Id;
                if (byName.TryGetValue(p.Name, out var exId))
                {
                    p.Id = exId;
                }
            }
        }

        private static TypeDefinition CloneType(TypeDefinition src) => new()
        {
            Id = src.Id,
            Kind = src.Kind,
            IsFlagsEnum = src.IsFlagsEnum,
            Name = src.Name,
            Namespace = src.Namespace,
            Tags = src.Tags,
            Description = src.Description,
            EnumMembers = src.EnumMembers.Select(m => m.Clone()).ToList(),
            Properties = src.Properties.Select(p => new PropertyDefinition
            {
                Id = p.Id,
                OwnerTypeId = src.Id,
                Name = p.Name,
                Description = p.Description,
                Type = p.Type.Clone(),
                ReferencedTypeId = p.ReferencedTypeId,
                IsNullable = p.IsNullable,
                IsOptional = p.IsOptional,
                SortOrder = p.SortOrder
            }).ToList()
        };

        private static FunctoidDefinition CloneFunctoid(FunctoidDefinition src) => new()
        {
            Id = src.Id,
            PresetKey = null,
            IsPreset = false,
            Name = src.Name,
            Category = src.Category,
            Symbol = src.Symbol,
            Description = src.Description,
            Inputs = src.Inputs.Select(i => i.Clone()).ToList(),
            IsVariadic = src.IsVariadic,
            VariadicInputName = src.VariadicInputName,
            VariadicInputType = src.VariadicInputType?.Clone(),
            OutputType = src.OutputType.Clone(),
            OutputInference = src.OutputInference,
            OutputInferencePinIndex = src.OutputInferencePinIndex,
            AggregatesRepeatingInput = src.AggregatesRepeatingInput,
            ConfigParams = src.ConfigParams.Select(c => c.Clone()).ToList()
        };

        private static void NormalizeTypeLengths(TypeDefinition t)
        {
            t.Name = CodeImportHelpers.Truncate(t.Name.Trim(), 200);
            t.Namespace = CodeImportHelpers.Truncate(t.Namespace.Trim(), 200);
            t.Tags = CodeImportHelpers.Truncate(t.Tags.Trim(), 500);
            t.Description = CodeImportHelpers.Truncate(t.Description.Trim(), 4000);

            for (int i = 0; i < t.Properties.Count; i++)
            {
                var p = t.Properties[i];
                if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
                p.OwnerTypeId = t.Id;
                p.Name = CodeImportHelpers.Truncate(p.Name.Trim(), 200);
                p.Description = CodeImportHelpers.Truncate(p.Description.Trim(), 2000);
                p.SortOrder = i;
                p.SyncReferencedType();
            }

            foreach (var em in t.EnumMembers)
            {
                em.Name = CodeImportHelpers.Truncate(em.Name.Trim(), 200);
                em.Description = CodeImportHelpers.Truncate(em.Description.Trim(), 2000);
            }
        }

        private static Dictionary<string, int> BuildHeaderIndex(string[] headerRow)
        {
            var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < headerRow.Length; i++)
            {
                var h = headerRow[i].Trim();
                if (!string.IsNullOrEmpty(h))
                {
                    dict.TryAdd(h, i);
                }
            }
            return dict;
        }

        private static string GetCol(string[] row, Dictionary<string, int> colMap, params string[] names)
        {
            foreach (var n in names)
            {
                if (colMap.TryGetValue(n, out int idx) && idx >= 0 && idx < row.Length)
                {
                    return row[idx].Trim();
                }
            }
            return string.Empty;
        }

        private static string Qualify(string ns, string name) =>
            string.IsNullOrWhiteSpace(ns) ? name.Trim() : $"{ns.Trim()}.{name.Trim()}";

        private static List<string> SplitOutsideParensAndQuotes(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return list;

            int depth = 0;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '"' or '\'')
                {
                    char q = c;
                    i++;
                    while (i < text.Length)
                    {
                        if (text[i] == '\\') { i += 2; continue; }
                        if (text[i] == q) break;
                        i++;
                    }
                    continue;
                }

                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (c is ',' or ';' or '\n' && depth == 0)
                {
                    var part = text[start..i].Trim();
                    if (part.Length > 0) list.Add(part);
                    start = i + 1;
                }
            }

            if (start <= text.Length)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) list.Add(tail);
            }

            return list;
        }

        private void AddWarning(string msg)
        {
            if (_warningSet.Add(msg))
            {
                _warnings.Add(msg);
            }
        }
    }
}
