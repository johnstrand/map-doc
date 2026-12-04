using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using MapDoc.Core.Models;
using MapDoc.Core.Validation;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Metadata envelope stored in the hidden <c>_MapDocMeta</c> worksheet for lossless round-tripping
/// and edited-sheet detection during Excel import.
/// </summary>
public sealed class ExcelMetaEnvelope
{
    public string Format { get; set; } = "MapDoc.ExcelMeta";
    public int Version { get; set; } = 1;
    public Dictionary<string, string> TypeRowHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> EnumRowHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> MappingRowHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public MapDocBundle Snapshot { get; set; } = new();
}

/// <summary>
/// Exports MapDoc types, enums, transformations, full catalogs, and starter templates as styled
/// OpenXML <c>.xlsx</c> workbooks without any native OS or GDI dependencies.
/// </summary>
public static class ExcelCatalogExporter
{
    internal const string SheetOverview = "Overview";
    internal const string SheetMappings = "Mappings";
    internal const string SheetTypes = "Types";
    internal const string SheetEnums = "Enums";
    internal const string SheetDiagnostics = "Diagnostics";
    internal const string SheetMeta = "_MapDocMeta";

    internal static readonly string[] MappingHeaders =
    [
        "Mapping Namespace",
        "Mapping Name",
        "Grid Page",
        "Source Path(s)",
        "Source Type(s)",
        "Transformation / Expression",
        "Target Path",
        "Target Type",
        "Nullable",
        "Optional",
        "Status",
        "Comments"
    ];

    internal static readonly string[] TypeHeaders =
    [
        "Namespace",
        "Type Name",
        "Type Description",
        "Tags",
        "Property Name",
        "Data Type",
        "Nullable",
        "Optional",
        "Property Description"
    ];

    internal static readonly string[] EnumHeaders =
    [
        "Namespace",
        "Enum Name",
        "IsFlags",
        "Enum Description",
        "Tags",
        "Member Name",
        "Numeric Value",
        "Member Description"
    ];

    internal static readonly string[] OverviewMappingHeaders =
    [
        "Mapping Namespace",
        "Mapping Name",
        "Source Type",
        "Target Type",
        "Grid Pages",
        "Errors",
        "Warnings",
        "Description"
    ];

    internal static readonly string[] DiagnosticHeaders =
    [
        "Mapping",
        "Severity",
        "Code",
        "Grid Page",
        "Target Path",
        "Message"
    ];

    private static readonly JsonSerializerOptions MetaJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private const int MetaChunkSize = 28_000;
    private const int MaxVisibleCellLength = 32_000;

    private enum CellStyleKind : uint
    {
        Default = 0,
        Header = 1,
        Body = 2,
        Valid = 3,
        Warning = 4,
        Error = 5,
        BoldLabel = 6
    }

    private sealed record CellSpec(string? Text, long? Number = null, CellStyleKind Style = CellStyleKind.Body);

    private sealed record SheetValidationSpec(string SqRef, string Formula);

    /// <summary>
    /// Exports a single transformation along with its overview, diagnostics, and transitively referenced types &amp; enums.
    /// </summary>
    public static byte[] ExportMapping(
        MappingDefinition mapping,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog)
    {
        typeCatalog.TryGetValue(mapping.SourceTypeId, out var srcType);
        typeCatalog.TryGetValue(mapping.TargetTypeId, out var tgtType);

        var roots = new List<TypeDefinition>();
        if (srcType is not null) roots.Add(srcType);
        if (tgtType is not null && tgtType.Id != srcType?.Id) roots.Add(tgtType);

        foreach (var fi in mapping.GridPages.SelectMany(p => p.FunctoidInstances))
        {
            var constEnum = ConstantFunctoidHelper.ResolveReferencedEnum(fi, typeCatalog);
            if (constEnum is not null && roots.All(r => r.Id != constEnum.Id))
            {
                roots.Add(constEnum);
            }
        }

        var referencedTypes = CollectTransitiveTypes(roots, typeCatalog);
        var customFunctoids = CollectReferencedCustomFunctoids([mapping], functoidCatalog);

        var bundle = new MapDocBundle
        {
            ExportedAtUtc = DateTime.UtcNow,
            Types = referencedTypes.Select(CloneTypeDetached).ToList(),
            CustomFunctoids = customFunctoids,
            Mappings = [CloneMappingDetached(mapping)]
        };

        return BuildWorkbookBytes(
            scopeLabel: $"Transformation: {mapping.QualifiedName}",
            bundle: bundle,
            fullTypeCatalog: typeCatalog,
            functoidCatalog: functoidCatalog,
            includeMappingSheets: true);
    }

    /// <summary>
    /// Exports one or more selected types/enums along with all transitively referenced child types &amp; enums.
    /// </summary>
    public static byte[] ExportTypes(
        IReadOnlyList<TypeDefinition> selectedTypes,
        IReadOnlyDictionary<Guid, TypeDefinition> fullTypeCatalog,
        string scopeLabel = "Types Catalog")
    {
        var expanded = CollectTransitiveTypes(selectedTypes, fullTypeCatalog);
        var bundle = new MapDocBundle
        {
            ExportedAtUtc = DateTime.UtcNow,
            Types = expanded.Select(CloneTypeDetached).ToList(),
            CustomFunctoids = [],
            Mappings = []
        };

        var mergedCatalog = new Dictionary<Guid, TypeDefinition>(fullTypeCatalog);
        foreach (var t in bundle.Types)
        {
            mergedCatalog[t.Id] = t;
        }

        return BuildWorkbookBytes(
            scopeLabel: scopeLabel,
            bundle: bundle,
            fullTypeCatalog: mergedCatalog,
            functoidCatalog: new Dictionary<Guid, FunctoidDefinition>(),
            includeMappingSheets: false);
    }

    /// <summary>
    /// Exports the full catalog (all types, enums, custom functoids, and transformations).
    /// </summary>
    public static byte[] ExportCatalog(
        MapDocBundle bundle,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog)
    {
        var typeCatalog = bundle.Types.ToDictionary(t => t.Id);
        var mergedFunctoids = new Dictionary<Guid, FunctoidDefinition>(functoidCatalog);
        foreach (var cf in bundle.CustomFunctoids)
        {
            mergedFunctoids[cf.Id] = cf;
        }

        var detached = new MapDocBundle
        {
            ExportedAtUtc = bundle.ExportedAtUtc,
            Types = bundle.Types.Select(CloneTypeDetached).ToList(),
            CustomFunctoids = bundle.CustomFunctoids,
            Mappings = bundle.Mappings.Select(CloneMappingDetached).ToList()
        };

        return BuildWorkbookBytes(
            scopeLabel: "Full MapDoc Catalog",
            bundle: detached,
            fullTypeCatalog: typeCatalog,
            functoidCatalog: mergedFunctoids,
            includeMappingSheets: true);
    }

    /// <summary>
    /// Generates a clean starter <c>.xlsx</c> template with sample rows and Excel data-validation dropdowns
    /// matching the MapDoc import/export sheet contract.
    /// </summary>
    public static byte[] GenerateBlankTemplate()
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new Workbook();
            EnsureStylesPart(wbPart);

            var sheets = wbPart.Workbook.AppendChild(new Sheets());
            uint nextSheetId = 1;

            // 1. Overview
            List<CellSpec[]> overviewRows =
            [
                [Text("Section / Attribute", CellStyleKind.Header), Text("Value / Notes", CellStyleKind.Header)],
                [Text("Template", CellStyleKind.BoldLabel), Text("MapDoc Excel Import Template (v1)")],
                [Text("Usage", CellStyleKind.BoldLabel), Text("Edit Types, Enums, and Mappings sheets (or upload a Mappings sheet alone to auto-scaffold missing types).")],
                [Text("Supported Data Types", CellStyleKind.BoldLabel), Text("string, string:uuid, string:date, string:time, string:datetime, string:duration, string:uri, string:email, string:base64, boolean, int32, int64, float, double, decimal, number, object, enum:<Name>, <TypeName>, <Elem>[]")],
                [],
                OverviewMappingHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray(),
                [
                    Text("OrderToCash"),
                    Text("Order_To_Invoice"),
                    Text("OrderToCash.SalesOrder"),
                    Text("OrderToCash.SalesInvoice"),
                    Num(1),
                    Num(0),
                    Num(0),
                    Text("Sample transformation mapping SalesOrder to SalesInvoice.")
                ]
            ];
            AppendSheet(wbPart, sheets, ref nextSheetId, SheetOverview, overviewRows, isHidden: false, freezeHeader: true, addAutoFilter: false, isFirst: true);

            // 2. Types
            List<CellSpec[]> typeRows =
            [
                TypeHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray(),
                [Text("OrderToCash"), Text("SalesOrder"), Text("Incoming e-commerce order."), Text("sample"), Text("OrderId"), Text("string:uuid"), Text("No"), Text("No"), Text("Unique order identifier.")],
                [Text("OrderToCash"), Text("SalesOrder"), Text("Incoming e-commerce order."), Text("sample"), Text("FirstName"), Text("string"), Text("No"), Text("No"), Text("Customer first name.")],
                [Text("OrderToCash"), Text("SalesOrder"), Text("Incoming e-commerce order."), Text("sample"), Text("LastName"), Text("string"), Text("No"), Text("No"), Text("Customer last name.")],
                [Text("OrderToCash"), Text("SalesOrder"), Text("Incoming e-commerce order."), Text("sample"), Text("Status"), Text("enum:OrderToCash.OrderStatus"), Text("No"), Text("No"), Text("Order status.")],
                [Text("OrderToCash"), Text("SalesOrder"), Text("Incoming e-commerce order."), Text("sample"), Text("Lines"), Text("OrderToCash.OrderLine[]"), Text("No"), Text("No"), Text("Order line items.")],
                [Text("OrderToCash"), Text("OrderLine"), Text("Line item on an order."), Text("sample"), Text("Sku"), Text("string"), Text("No"), Text("No"), Text("Product SKU.")],
                [Text("OrderToCash"), Text("OrderLine"), Text("Line item on an order."), Text("sample"), Text("Quantity"), Text("int32"), Text("No"), Text("No"), Text("Ordered units.")],
                [Text("OrderToCash"), Text("SalesInvoice"), Text("Outgoing ERP invoice."), Text("sample"), Text("OrderRef"), Text("string"), Text("No"), Text("No"), Text("Reference to order ID.")],
                [Text("OrderToCash"), Text("SalesInvoice"), Text("Outgoing ERP invoice."), Text("sample"), Text("CustomerName"), Text("string"), Text("No"), Text("No"), Text("Combined customer full name.")],
                [Text("OrderToCash"), Text("SalesInvoice"), Text("Outgoing ERP invoice."), Text("sample"), Text("Currency"), Text("string"), Text("No"), Text("No"), Text("ISO currency code.")],
                [Text("OrderToCash"), Text("SalesInvoice"), Text("Outgoing ERP invoice."), Text("sample"), Text("Items"), Text("OrderToCash.InvoiceItem[]"), Text("No"), Text("No"), Text("Invoice line items.")],
                [Text("OrderToCash"), Text("InvoiceItem"), Text("Billed invoice line."), Text("sample"), Text("Sku"), Text("string"), Text("No"), Text("No"), Text("Billed SKU.")]
            ];
            var typeValidations = new List<SheetValidationSpec>
            {
                new("F2:F2000", "\"string,string:uuid,string:date,string:time,string:datetime,string:duration,string:uri,string:email,string:base64,boolean,int32,int64,float,double,decimal,number,object\""),
                new("G2:H2000", "\"Yes,No\"")
            };
            AppendSheet(wbPart, sheets, ref nextSheetId, SheetTypes, typeRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false, validations: typeValidations);

            // 3. Enums
            List<CellSpec[]> enumRows =
            [
                EnumHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray(),
                [Text("OrderToCash"), Text("OrderStatus"), Text("No"), Text("Order lifecycle status."), Text("sample"), Text("Draft"), Num(0), Text("Not yet submitted.")],
                [Text("OrderToCash"), Text("OrderStatus"), Text("No"), Text("Order lifecycle status."), Text("sample"), Text("Confirmed"), Num(1), Text("Confirmed for fulfillment.")],
                [Text("OrderToCash"), Text("OrderStatus"), Text("No"), Text("Order lifecycle status."), Text("sample"), Text("Cancelled"), Num(2), Text("Cancelled by user.")]
            ];
            var enumValidations = new List<SheetValidationSpec>
            {
                new("C2:C2000", "\"Yes,No\"")
            };
            AppendSheet(wbPart, sheets, ref nextSheetId, SheetEnums, enumRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false, validations: enumValidations);

            // 4. Mappings
            List<CellSpec[]> mappingRows =
            [
                MappingHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray(),
                [Text("OrderToCash"), Text("Order_To_Invoice"), Text("Header"), Text("OrderId"), Text("string:uuid"), Text("Direct Copy"), Text("OrderRef"), Text("string"), Text("No"), Text("No"), Text("Valid", CellStyleKind.Valid), Text("Copy order UUID to ERP string reference.")],
                [Text("OrderToCash"), Text("Order_To_Invoice"), Text("Header"), Text("FirstName, LastName"), Text("string, string"), Text("Concat(FirstName, \" \", LastName)"), Text("CustomerName"), Text("string"), Text("No"), Text("No"), Text("Valid", CellStyleKind.Valid), Text("Combine first and last names.")],
                [Text("OrderToCash"), Text("Order_To_Invoice"), Text("Header"), Text("(generator)"), Text("—"), Text("Constant(value=\"USD\")"), Text("Currency"), Text("string"), Text("No"), Text("No"), Text("Valid", CellStyleKind.Valid), Text("Default invoice currency.")],
                [Text("OrderToCash"), Text("Order_To_Invoice"), Text("Lines"), Text("Lines[].Sku"), Text("string"), Text("Direct Copy"), Text("Items[].Sku"), Text("string"), Text("No"), Text("No"), Text("Valid", CellStyleKind.Valid), Text("Map each line item SKU.")]
            ];
            var mappingValidations = new List<SheetValidationSpec>
            {
                new("I2:J2000", "\"Yes,No\"")
            };
            AppendSheet(wbPart, sheets, ref nextSheetId, SheetMappings, mappingRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false, validations: mappingValidations);

            wbPart.Workbook.Save();
        }

        return ms.ToArray();
    }

    private static byte[] BuildWorkbookBytes(
        string scopeLabel,
        MapDocBundle bundle,
        IReadOnlyDictionary<Guid, TypeDefinition> fullTypeCatalog,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog,
        bool includeMappingSheets)
    {
        var allTypesSorted = bundle.Types
            .OrderBy(t => t.Namespace, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var objectTypes = allTypesSorted.Where(t => !t.IsEnum).ToList();
        var enumTypes = allTypesSorted.Where(t => t.IsEnum).ToList();
        var mappingsSorted = bundle.Mappings
            .OrderBy(m => m.Namespace, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var typeHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enumHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mappingHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Build Types rows + hashes
        var typeRows = new List<CellSpec[]>
        {
            TypeHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray()
        };
        foreach (var t in objectTypes)
        {
            var entityRawRows = new List<string[]>();
            var props = t.Properties.OrderBy(p => p.SortOrder).ToList();
            if (props.Count == 0)
            {
                string[] raw = [t.Namespace, t.Name, t.Description, t.Tags, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty];
                entityRawRows.Add(raw);
                typeRows.Add(ToBodyRow(raw));
            }
            else
            {
                foreach (var p in props)
                {
                    var dataType = ExcelNotation.FormatTypeDescriptor(p.Type, fullTypeCatalog);
                    string[] raw =
                    [
                        t.Namespace,
                        t.Name,
                        t.Description,
                        t.Tags,
                        p.Name,
                        dataType,
                        p.IsNullable ? "Yes" : "No",
                        p.IsOptional ? "Yes" : "No",
                        p.Description
                    ];
                    entityRawRows.Add(raw);
                    typeRows.Add(ToBodyRow(raw));
                }
            }
            typeHashes[t.QualifiedName] = ComputeEntityHash(entityRawRows);
        }

        // 2. Build Enums rows + hashes
        var enumRows = new List<CellSpec[]>
        {
            EnumHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray()
        };
        foreach (var e in enumTypes)
        {
            var entityRawRows = new List<string[]>();
            if (e.EnumMembers.Count == 0)
            {
                string[] raw = [e.Namespace, e.Name, e.IsFlagsEnum ? "Yes" : "No", e.Description, e.Tags, string.Empty, "0", string.Empty];
                entityRawRows.Add(raw);
                enumRows.Add([
                    Text(e.Namespace), Text(e.Name), Text(e.IsFlagsEnum ? "Yes" : "No"), Text(e.Description), Text(e.Tags),
                    Text(string.Empty), Num(0), Text(string.Empty)
                ]);
            }
            else
            {
                foreach (var em in e.EnumMembers)
                {
                    string[] raw =
                    [
                        e.Namespace,
                        e.Name,
                        e.IsFlagsEnum ? "Yes" : "No",
                        e.Description,
                        e.Tags,
                        em.Name,
                        em.Value.ToString(CultureInfo.InvariantCulture),
                        em.Description
                    ];
                    entityRawRows.Add(raw);
                    enumRows.Add([
                        Text(e.Namespace),
                        Text(e.Name),
                        Text(e.IsFlagsEnum ? "Yes" : "No"),
                        Text(e.Description),
                        Text(e.Tags),
                        Text(em.Name),
                        Num(em.Value),
                        Text(em.Description)
                    ]);
                }
            }
            enumHashes[e.QualifiedName] = ComputeEntityHash(entityRawRows);
        }

        // 3. Build Overview + Mappings + Diagnostics rows
        var versionStr = typeof(ExcelCatalogExporter).Assembly.GetName().Version?.ToString(3) ?? "0.6.0";
        List<CellSpec[]> overviewRows =
        [
            [Text("Attribute", CellStyleKind.Header), Text("Value", CellStyleKind.Header)],
            [Text("Scope", CellStyleKind.BoldLabel), Text(scopeLabel)],
            [Text("Generated (UTC)", CellStyleKind.BoldLabel), Text(bundle.ExportedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))],
            [Text("MapDoc Version", CellStyleKind.BoldLabel), Text(versionStr)],
            [Text("Object Types", CellStyleKind.BoldLabel), Num(objectTypes.Count)],
            [Text("Enums", CellStyleKind.BoldLabel), Num(enumTypes.Count)],
            [Text("Transformations", CellStyleKind.BoldLabel), Num(mappingsSorted.Count)]
        ];

        var mappingRows = new List<CellSpec[]>
        {
            MappingHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray()
        };
        var diagnosticRows = new List<CellSpec[]>
        {
            DiagnosticHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray()
        };

        if (includeMappingSheets)
        {
            overviewRows.Add([]);
            overviewRows.Add(OverviewMappingHeaders.Select(h => Text(h, CellStyleKind.Header)).ToArray());

            foreach (var m in mappingsSorted)
            {
                fullTypeCatalog.TryGetValue(m.SourceTypeId, out var sourceType);
                fullTypeCatalog.TryGetValue(m.TargetTypeId, out var targetType);
                var report = MappingValidator.Validate(m, fullTypeCatalog, functoidCatalog);

                var srcQual = sourceType?.QualifiedName ?? string.Empty;
                var tgtQual = targetType?.QualifiedName ?? string.Empty;
                var entityHashRows = new List<string[]>
                {
                    new[] { "OVERVIEW", m.Namespace, m.Name, srcQual, tgtQual, m.Description }
                };

                overviewRows.Add([
                    Text(m.Namespace),
                    Text(m.Name),
                    Text(srcQual),
                    Text(tgtQual),
                    Num(m.GridPages.Count),
                    Num(report.ErrorCount, report.ErrorCount > 0 ? CellStyleKind.Error : CellStyleKind.Body),
                    Num(report.WarningCount, report.WarningCount > 0 ? CellStyleKind.Warning : CellStyleKind.Body),
                    Text(m.Description)
                ]);

                foreach (var page in m.GridPages.OrderBy(p => p.SortOrder))
                {
                    foreach (var link in page.Links.Where(l => !string.IsNullOrWhiteSpace(l.TargetPropertyPath)))
                    {
                        var formatted = ExcelNotation.FormatLinkForExcel(link, page, sourceType, fullTypeCatalog, functoidCatalog);
                        var tgt = PropertyPathResolver.Resolve(targetType, link.TargetPropertyPath, fullTypeCatalog);
                        var tgtPath = tgt.IsValid ? tgt.DisplayPath : link.TargetPropertyPath!;
                        var tgtTypeStr = tgt.IsValid ? ExcelNotation.FormatTypeDescriptor(tgt.Type, fullTypeCatalog) : "unknown";
                        var nullableStr = tgt.IsValid && tgt.LeafIsNullable ? "Yes" : "No";
                        var optionalStr = tgt.IsValid && tgt.LeafIsOptional ? "Yes" : "No";

                        var sev = report.GetLinkSeverity(link.Id);
                        if (link.SourceFunctoidInstanceId is Guid sfId)
                        {
                            var fSev = report.GetFunctoidSeverity(sfId);
                            if (fSev > sev) sev = fSev;
                        }

                        var (statusLabel, statusStyle) = sev switch
                        {
                            ValidationSeverity.Error => ("Error", CellStyleKind.Error),
                            ValidationSeverity.Warning => ("Warning", CellStyleKind.Warning),
                            _ => ("Valid", CellStyleKind.Valid)
                        };

                        string[] raw =
                        [
                            m.Namespace,
                            m.Name,
                            page.Name,
                            formatted.SourcePaths,
                            formatted.SourceTypes,
                            formatted.Expression,
                            tgtPath,
                            tgtTypeStr,
                            nullableStr,
                            optionalStr,
                            statusLabel,
                            formatted.Comments
                        ];
                        entityHashRows.Add(raw);

                        mappingRows.Add([
                            Text(raw[0]), Text(raw[1]), Text(raw[2]), Text(raw[3]), Text(raw[4]), Text(raw[5]),
                            Text(raw[6]), Text(raw[7]), Text(raw[8]), Text(raw[9]),
                            Text(statusLabel, statusStyle),
                            Text(raw[11])
                        ]);
                    }
                }

                mappingHashes[m.QualifiedName] = ComputeEntityHash(entityHashRows);

                foreach (var d in report.Diagnostics)
                {
                    var (sevText, sevStyle) = d.Severity == ValidationSeverity.Error
                        ? ("Error", CellStyleKind.Error)
                        : ("Warning", CellStyleKind.Warning);

                    diagnosticRows.Add([
                        Text(m.QualifiedName),
                        Text(sevText, sevStyle),
                        Text(d.Code.ToString()),
                        Text(d.GridPageName),
                        Text(d.TargetPropertyPath ?? string.Empty),
                        Text(d.Message)
                    ]);
                }
            }
        }

        var metaEnvelope = new ExcelMetaEnvelope
        {
            TypeRowHashes = typeHashes,
            EnumRowHashes = enumHashes,
            MappingRowHashes = mappingHashes,
            Snapshot = bundle
        };

        var metaJson = JsonSerializer.Serialize(metaEnvelope, MetaJsonOpts);
        List<CellSpec[]> metaRows =
        [
            [Text("meta_version"), Text("1")]
        ];
        for (int offset = 0; offset < metaJson.Length; offset += MetaChunkSize)
        {
            int len = Math.Min(MetaChunkSize, metaJson.Length - offset);
            metaRows.Add([Text("chunk"), Text(metaJson.Substring(offset, len))]);
        }

        // Assemble OpenXML document
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new Workbook();
            EnsureStylesPart(wbPart);

            var sheets = wbPart.Workbook.AppendChild(new Sheets());
            uint nextSheetId = 1;

            AppendSheet(wbPart, sheets, ref nextSheetId, SheetOverview, overviewRows, isHidden: false, freezeHeader: true, addAutoFilter: false, isFirst: true);

            if (includeMappingSheets)
            {
                AppendSheet(wbPart, sheets, ref nextSheetId, SheetMappings, mappingRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false);
            }

            AppendSheet(wbPart, sheets, ref nextSheetId, SheetTypes, typeRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false);

            if (enumTypes.Count > 0)
            {
                AppendSheet(wbPart, sheets, ref nextSheetId, SheetEnums, enumRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false);
            }

            if (includeMappingSheets)
            {
                AppendSheet(wbPart, sheets, ref nextSheetId, SheetDiagnostics, diagnosticRows, isHidden: false, freezeHeader: true, addAutoFilter: true, isFirst: false);
            }

            AppendSheet(wbPart, sheets, ref nextSheetId, SheetMeta, metaRows, isHidden: true, freezeHeader: false, addAutoFilter: false, isFirst: false);

            wbPart.Workbook.Save();
        }

        return ms.ToArray();
    }

    internal static string ComputeEntityHash(IReadOnlyList<string[]> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            for (int i = 0; i < row.Length; i++)
            {
                if (i > 0) sb.Append('\t');
                sb.Append((row[i] ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
            }
            sb.Append('\n');
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    private static List<TypeDefinition> CollectTransitiveTypes(
        IReadOnlyList<TypeDefinition> roots,
        IReadOnlyDictionary<Guid, TypeDefinition> fullTypeCatalog)
    {
        var collected = new Dictionary<Guid, TypeDefinition>();
        var queue = new Queue<TypeDefinition>();

        foreach (var root in roots)
        {
            if (collected.TryAdd(root.Id, root))
            {
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.IsEnum) continue;

            foreach (var prop in current.Properties)
            {
                EnqueueReferencedDescriptors(prop.Type, fullTypeCatalog, collected, queue);
            }
        }

        return collected.Values.ToList();
    }

    private static void EnqueueReferencedDescriptors(
        TypeDescriptor? desc,
        IReadOnlyDictionary<Guid, TypeDefinition> fullTypeCatalog,
        Dictionary<Guid, TypeDefinition> collected,
        Queue<TypeDefinition> queue)
    {
        if (desc is null) return;

        if (desc.BaseKind == BaseTypeKind.Object &&
            desc.ObjectTypeId is Guid oid &&
            fullTypeCatalog.TryGetValue(oid, out var objType) &&
            collected.TryAdd(oid, objType))
        {
            queue.Enqueue(objType);
        }
        else if (desc.BaseKind == BaseTypeKind.Enum &&
                 desc.EnumTypeId is Guid eid &&
                 fullTypeCatalog.TryGetValue(eid, out var enumType))
        {
            collected.TryAdd(eid, enumType);
        }
        else if (desc.BaseKind == BaseTypeKind.Array)
        {
            EnqueueReferencedDescriptors(desc.ElementType, fullTypeCatalog, collected, queue);
        }
    }

    private static List<FunctoidDefinition> CollectReferencedCustomFunctoids(
        IReadOnlyList<MappingDefinition> mappings,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog)
    {
        var custom = new Dictionary<Guid, FunctoidDefinition>();
        foreach (var m in mappings)
        {
            foreach (var p in m.GridPages)
            {
                foreach (var inst in p.FunctoidInstances)
                {
                    if (functoidCatalog.TryGetValue(inst.FunctoidDefinitionId, out var def) && !def.IsPreset)
                    {
                        custom.TryAdd(def.Id, def);
                    }
                }
            }
        }
        return custom.Values.ToList();
    }

    private static TypeDefinition CloneTypeDetached(TypeDefinition src) => new()
    {
        Id = src.Id,
        Kind = src.Kind,
        IsFlagsEnum = src.IsFlagsEnum,
        Name = src.Name,
        Namespace = src.Namespace,
        Tags = src.Tags,
        Description = src.Description,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc,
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

    private static MappingDefinition CloneMappingDetached(MappingDefinition src) => new()
    {
        Id = src.Id,
        Name = src.Name,
        Namespace = src.Namespace,
        Tags = src.Tags,
        Description = src.Description,
        SourceTypeId = src.SourceTypeId,
        TargetTypeId = src.TargetTypeId,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc,
        GridPages = src.GridPages.OrderBy(p => p.SortOrder).Select(p => new MappingGridPage
        {
            Id = p.Id,
            MappingId = src.Id,
            Name = p.Name,
            SortOrder = p.SortOrder,
            FunctoidInstances = p.FunctoidInstances.Select(f => new MappingFunctoidInstance
            {
                Id = f.Id,
                GridPageId = p.Id,
                FunctoidDefinitionId = f.FunctoidDefinitionId,
                X = f.X,
                Y = f.Y,
                Comment = f.Comment,
                LabelOverride = f.LabelOverride,
                ConfigValues = new Dictionary<string, string>(f.ConfigValues, StringComparer.OrdinalIgnoreCase)
            }).ToList(),
            Links = p.Links.Select(l => new MappingLink
            {
                Id = l.Id,
                GridPageId = p.Id,
                SourcePropertyPath = l.SourcePropertyPath,
                SourceFunctoidInstanceId = l.SourceFunctoidInstanceId,
                TargetPropertyPath = l.TargetPropertyPath,
                TargetFunctoidInstanceId = l.TargetFunctoidInstanceId,
                TargetInputIndex = l.TargetInputIndex,
                Comment = l.Comment
            }).ToList()
        }).ToList()
    };

    private static CellSpec Text(string? value, CellStyleKind style = CellStyleKind.Body) =>
        new(value ?? string.Empty, null, style);

    private static CellSpec Num(long value, CellStyleKind style = CellStyleKind.Body) =>
        new(null, value, style);

    private static CellSpec[] ToBodyRow(string[] values) =>
        values.Select(v => Text(v)).ToArray();

    private static void AppendSheet(
        WorkbookPart wbPart,
        Sheets sheets,
        ref uint nextSheetId,
        string sheetName,
        List<CellSpec[]> rows,
        bool isHidden,
        bool freezeHeader,
        bool addAutoFilter,
        bool isFirst,
        IReadOnlyList<SheetValidationSpec>? validations = null)
    {
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        var ws = new Worksheet();

        // 1. SheetViews (must precede Columns and SheetData per ECMA-376)
        var sheetView = new SheetView { TabSelected = isFirst, WorkbookViewId = 0 };
        if (freezeHeader && !isHidden)
        {
            sheetView.Append(new Pane
            {
                VerticalSplit = 1D,
                TopLeftCell = "A2",
                ActivePane = PaneValues.BottomLeft,
                State = PaneStateValues.Frozen
            });
        }
        ws.Append(new SheetViews(sheetView));

        // 2. Calculate character-based column widths (zero GDI/font dependencies)
        int maxCols = rows.Count == 0 ? 0 : rows.Max(r => r.Length);
        if (!isHidden && maxCols > 0)
        {
            var colMaxChars = new int[maxCols];
            foreach (var r in rows)
            {
                for (int c = 0; c < r.Length; c++)
                {
                    int len = r[c].Number.HasValue
                        ? r[c].Number!.Value.ToString(CultureInfo.InvariantCulture).Length
                        : FirstLineOrDisplayLength(r[c].Text);
                    if (len > colMaxChars[c]) colMaxChars[c] = len;
                }
            }

            var cols = new Columns();
            for (int c = 0; c < maxCols; c++)
            {
                double width = Math.Clamp(colMaxChars[c] * 1.15 + 3.0, 10.0, 58.0);
                cols.Append(new Column
                {
                    Min = (uint)(c + 1),
                    Max = (uint)(c + 1),
                    Width = width,
                    CustomWidth = true
                });
            }
            ws.Append(cols);
        }

        // 3. SheetData
        var sheetData = new SheetData();
        for (int rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            uint excelRow = (uint)(rIdx + 1);
            var rowSpecs = rows[rIdx];
            if (rowSpecs.Length == 0)
            {
                sheetData.Append(new Row { RowIndex = excelRow });
                continue;
            }

            var row = new Row { RowIndex = excelRow };
            for (int cIdx = 0; cIdx < rowSpecs.Length; cIdx++)
            {
                var spec = rowSpecs[cIdx];
                var cellRef = $"{GetExcelColumnName(cIdx + 1)}{excelRow}";

                var cell = new Cell
                {
                    CellReference = cellRef,
                    StyleIndex = isHidden ? 0U : (uint)spec.Style
                };

                if (spec.Number.HasValue)
                {
                    cell.DataType = CellValues.Number;
                    cell.CellValue = new CellValue(spec.Number.Value.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    var sanitized = SanitizeXmlText(spec.Text ?? string.Empty);
                    if (!isHidden && sanitized.Length > MaxVisibleCellLength)
                    {
                        sanitized = sanitized[..MaxVisibleCellLength];
                    }

                    cell.DataType = CellValues.InlineString;
                    var textEl = new Text(sanitized) { Space = SpaceProcessingModeValues.Preserve };
                    cell.InlineString = new InlineString(textEl);
                }

                row.Append(cell);
            }
            sheetData.Append(row);
        }
        ws.Append(sheetData);

        // 4. AutoFilter (must follow SheetData)
        if (addAutoFilter && !isHidden && maxCols > 0 && rows.Count > 0)
        {
            ws.Append(new AutoFilter
            {
                Reference = $"A1:{GetExcelColumnName(maxCols)}{Math.Max(1, rows.Count)}"
            });
        }

        // 5. DataValidations (must follow AutoFilter)
        if (validations is { Count: > 0 })
        {
            var dvs = new DataValidations { Count = (uint)validations.Count };
            foreach (var v in validations)
            {
                dvs.Append(new DataValidation
                {
                    Type = DataValidationValues.List,
                    AllowBlank = true,
                    ShowDropDown = false, // In OpenXML, false means SHOW the dropdown arrow!
                    SequenceOfReferences = new ListValue<StringValue> { InnerText = v.SqRef },
                    Formula1 = new Formula1(v.Formula)
                });
            }
            ws.Append(dvs);
        }

        wsPart.Worksheet = ws;
        wsPart.Worksheet.Save();

        var relId = wbPart.GetIdOfPart(wsPart);
        var sheetEl = new Sheet
        {
            Id = relId,
            SheetId = nextSheetId++,
            Name = sheetName
        };
        if (isHidden)
        {
            sheetEl.State = SheetStateValues.Hidden;
        }
        sheets.Append(sheetEl);
    }

    private static void EnsureStylesPart(WorkbookPart wbPart)
    {
        var stylesPart = wbPart.AddNewPart<WorkbookStylesPart>();
        stylesPart.Stylesheet = new Stylesheet(
            new Fonts(
                // 0: Default
                new Font(new FontSize { Val = 11 }, new FontName { Val = "Calibri" }),
                // 1: Bold White (Header)
                new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FFFFFFFF" }, new FontName { Val = "Calibri" }),
                // 2: Bold Dark
                new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FF0F172A" }, new FontName { Val = "Calibri" }),
                // 3: Valid Green
                new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FF065F46" }, new FontName { Val = "Calibri" }),
                // 4: Warning Amber
                new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FF92400E" }, new FontName { Val = "Calibri" }),
                // 5: Error Red
                new Font(new Bold(), new FontSize { Val = 11 }, new Color { Rgb = "FF991B1B" }, new FontName { Val = "Calibri" })
            ),
            new Fills(
                // 0 & 1 are reserved by ECMA-376 / Excel
                new Fill(new PatternFill { PatternType = PatternValues.None }),
                new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
                // 2: Header dark slate
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FF1E293B" }) { PatternType = PatternValues.Solid }),
                // 3: Valid soft green
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFDCFCE7" }) { PatternType = PatternValues.Solid }),
                // 4: Warning soft amber
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFFEF3C7" }) { PatternType = PatternValues.Solid }),
                // 5: Error soft red
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFFEE2E2" }) { PatternType = PatternValues.Solid }),
                // 6: Subtle slate label fill
                new Fill(new PatternFill(new ForegroundColor { Rgb = "FFF1F5F9" }) { PatternType = PatternValues.Solid })
            ),
            new Borders(
                // 0: None
                new Border(),
                // 1: Thin slate border
                new Border(
                    new LeftBorder(new Color { Rgb = "FFCBD5E1" }) { Style = BorderStyleValues.Thin },
                    new RightBorder(new Color { Rgb = "FFCBD5E1" }) { Style = BorderStyleValues.Thin },
                    new TopBorder(new Color { Rgb = "FFCBD5E1" }) { Style = BorderStyleValues.Thin },
                    new BottomBorder(new Color { Rgb = "FFCBD5E1" }) { Style = BorderStyleValues.Thin },
                    new DiagonalBorder())
            ),
            new CellStyleFormats(
                new CellFormat { NumberFormatId = 0, FontId = 0, FillId = 0, BorderId = 0 }
            ),
            new CellFormats(
                // 0: Default
                new CellFormat { NumberFormatId = 0, FontId = 0, FillId = 0, BorderId = 0, FormatId = 0 },
                // 1: Header
                new CellFormat(new Alignment { Vertical = VerticalAlignmentValues.Center, WrapText = true })
                {
                    NumberFormatId = 0,
                    FontId = 1,
                    FillId = 2,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                },
                // 2: Table Body
                new CellFormat(new Alignment { Vertical = VerticalAlignmentValues.Top, WrapText = true })
                {
                    NumberFormatId = 0,
                    FontId = 0,
                    FillId = 0,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyBorder = true,
                    ApplyAlignment = true
                },
                // 3: Valid Badge
                new CellFormat(new Alignment { Horizontal = HorizontalAlignmentValues.Center, Vertical = VerticalAlignmentValues.Top })
                {
                    NumberFormatId = 0,
                    FontId = 3,
                    FillId = 3,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                },
                // 4: Warning Badge
                new CellFormat(new Alignment { Horizontal = HorizontalAlignmentValues.Center, Vertical = VerticalAlignmentValues.Top })
                {
                    NumberFormatId = 0,
                    FontId = 4,
                    FillId = 4,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                },
                // 5: Error Badge
                new CellFormat(new Alignment { Horizontal = HorizontalAlignmentValues.Center, Vertical = VerticalAlignmentValues.Top })
                {
                    NumberFormatId = 0,
                    FontId = 5,
                    FillId = 5,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                },
                // 6: Bold Label
                new CellFormat(new Alignment { Vertical = VerticalAlignmentValues.Top, WrapText = true })
                {
                    NumberFormatId = 0,
                    FontId = 2,
                    FillId = 6,
                    BorderId = 1,
                    FormatId = 0,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                }
            ));
        stylesPart.Stylesheet.Save();
    }

    private static string GetExcelColumnName(int columnNumber)
    {
        var sb = new StringBuilder();
        while (columnNumber > 0)
        {
            int modulo = (columnNumber - 1) % 26;
            sb.Insert(0, (char)('A' + modulo));
            columnNumber = (columnNumber - modulo) / 26;
        }
        return sb.ToString();
    }

    private static int FirstLineOrDisplayLength(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int nl = text.IndexOf('\n');
        return nl >= 0 ? Math.Min(nl, 55) : Math.Min(text.Length, 55);
    }

    private static string SanitizeXmlText(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }
}
