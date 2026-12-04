using System.Text.Json;
using System.Text.RegularExpressions;
using MapDoc.Core.ImportExport.Parsers;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Supported code and schema formats for deriving <see cref="TypeDefinition"/> models.
/// </summary>
public enum CodeImportLanguage
{
    Auto = 0,
    Json = 1,
    CSharp = 2,
    TypeScript = 3,
    SqlDdl = 4,
    Python = 5,
    Go = 6,
    Xml = 7,
    GraphQl = 8,
    Java = 9,
    Protobuf = 10
}

/// <summary>
/// Metadata and sample snippet describing a supported import language.
/// </summary>
public sealed record CodeImportLanguageInfo(
    CodeImportLanguage Language,
    string DisplayName,
    string ShortLabel,
    string Placeholder,
    string SampleSnippet);

/// <summary>
/// Options controlling how pasted code or schema text is converted into types.
/// </summary>
public sealed class CodeImportOptions
{
    public string FallbackRootTypeName { get; set; } = string.Empty;
    public string TargetNamespace { get; set; } = string.Empty;
    public IReadOnlyList<TypeDefinition>? ExistingCatalogTypes { get; set; }
}

/// <summary>
/// Result of deriving types from pasted code or schema text.
/// </summary>
public sealed class CodeImportResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public CodeImportLanguage DetectedLanguage { get; init; }
    public string DetectedMode { get; init; } = string.Empty;
    public List<TypeDefinition> GeneratedTypes { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public TypeDefinition? RootType => GeneratedTypes.FirstOrDefault();
}

internal interface ICodeTypeParser
{
    CodeImportLanguage Language { get; }
    CodeImportResult Parse(string code, CodeImportOptions options);
}

/// <summary>
/// Multi-language parser that derives <see cref="TypeDefinition"/> schemas from pasted JSON, C#, TypeScript,
/// SQL DDL, Python, Go, XML/XSD, GraphQL SDL, Java, or Protocol Buffers snippets.
/// </summary>
public static partial class CodeTypeImporter
{
    private static readonly IReadOnlyList<CodeImportLanguageInfo> SupportedLanguages =
    [
        new(
            CodeImportLanguage.Json,
            "JSON / JSON Schema",
            "JSON",
            "{ \"orderId\": \"550e8400-e29b-41d4-a716-446655440000\", \"total\": 99.50 }",
            """
            {
              "orderId": "550e8400-e29b-41d4-a716-446655440000",
              "placedAt": "2026-11-12T10:15:30Z",
              "customerEmail": "buyer@example.com",
              "total": 149.95,
              "isPaid": true,
              "shippingAddress": {
                "street": "Main St 42",
                "city": "Berlin"
              },
              "items": [
                { "sku": "SKU-100", "quantity": 2 }
              ]
            }
            """),
        new(
            CodeImportLanguage.CSharp,
            "C# (classes, records, enums, interfaces)",
            "C#",
            "public record Order(Guid Id, string CustomerEmail, decimal Total);",
            """
            namespace Commerce;

            /// <summary>Customer sales order payload.</summary>
            public record SalesOrder(
                Guid OrderId,
                string CustomerEmail,
                DateTimeOffset PlacedAt,
                decimal TotalAmount,
                ShippingAddress? ShippingAddress,
                List<OrderLine> Lines);

            public class ShippingAddress
            {
                public required string Street { get; set; }
                public required string City { get; set; }
                public string? PostalCode { get; set; }
            }

            public class OrderLine
            {
                public string Sku { get; set; } = "";
                public int Quantity { get; set; }
            }
            """),
        new(
            CodeImportLanguage.TypeScript,
            "TypeScript (interfaces, types, classes)",
            "TypeScript",
            "export interface Order { id: string; total: number; items: OrderItem[]; }",
            """
            /** Customer invoice interface */
            export interface Invoice {
              invoiceId: string;
              dueDate?: string | null;
              totalAmount: number;
              isPaid: boolean;
              billingAddress: {
                street: string;
                city: string;
              };
              lines: InvoiceLine[];
            }

            export interface InvoiceLine {
              sku: string;
              quantity: number;
              unitPrice: number;
            }
            """),
        new(
            CodeImportLanguage.SqlDdl,
            "SQL DDL (CREATE TABLE)",
            "SQL",
            "CREATE TABLE dbo.Orders (Id UNIQUEIDENTIFIER NOT NULL, Total DECIMAL(18,2));",
            """
            CREATE TABLE billing.invoices (
                invoice_id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                customer_name NVARCHAR(200) NOT NULL,
                issued_at DATETIME2 NOT NULL,
                due_date DATE NULL,
                total_amount DECIMAL(18, 2) NOT NULL DEFAULT 0,
                is_settled BIT NOT NULL -- Whether payment has cleared
            );
            """),
        new(
            CodeImportLanguage.Python,
            "Python (dataclasses, Pydantic, TypedDict)",
            "Python",
            "@dataclass\nclass Order:\n    id: UUID\n    total: Decimal",
            """"
            from dataclasses import dataclass
            from datetime import datetime
            from decimal import Decimal
            from typing import Optional
            from uuid import UUID

            @dataclass
            class CustomerOrder:
                """Represents an incoming e-commerce order."""
                order_id: UUID
                customer_email: str
                placed_at: datetime
                total: Decimal
                note: Optional[str] = None
                items: list["OrderItem"] = None

            @dataclass
            class OrderItem:
                sku: str
                quantity: int
            """"),
        new(
            CodeImportLanguage.Go,
            "Go (structs)",
            "Go",
            "type Order struct {\n    ID string `json:\"id\"`\n}",
            """
            package billing

            import (
                "time"
                "github.com/google/uuid"
            )

            type PaymentReceipt struct {
                ReceiptID   uuid.UUID `json:"receipt_id"`
                PaidAt      time.Time `json:"paid_at"`
                AmountCents int64     `json:"amount_cents"`
                Reference   *string   `json:"reference,omitempty"`
                Tags        []string  `json:"tags"`
            }
            """),
        new(
            CodeImportLanguage.Xml,
            "XML / XSD Schema",
            "XML",
            "<Order id=\"101\"><Customer>Acme</Customer><Total>42.50</Total></Order>",
            """
            <ShipmentNotice shipmentId="550e8400-e29b-41d4-a716-446655440000">
              <DispatchedAt>2026-11-12T08:30:00Z</DispatchedAt>
              <Carrier>DHL</Carrier>
              <Destination>
                <City>Munich</City>
                <CountryCode>DE</CountryCode>
              </Destination>
              <Package>
                <WeightKg>4.5</WeightKg>
                <Fragile>true</Fragile>
              </Package>
              <Package>
                <WeightKg>2.0</WeightKg>
                <Fragile>false</Fragile>
                <Notes>Top load only</Notes>
              </Package>
            </ShipmentNotice>
            """),
        new(
            CodeImportLanguage.GraphQl,
            "GraphQL SDL (type, input, enum)",
            "GraphQL",
            "type Order { id: ID! total: Float! items: [OrderItem!]! }",
            """
            type Subscription {
              id: ID!
              customerEmail: String!
              planName: String!
              seats: Int!
              renewsAt: DateTime
              features: [String!]!
            }
            """),
        new(
            CodeImportLanguage.Java,
            "Java (classes, records, POJOs)",
            "Java",
            "public record Order(UUID id, String customer, BigDecimal total) {}",
            """
            package com.acme.orders;

            import java.math.BigDecimal;
            import java.time.OffsetDateTime;
            import java.util.List;
            import java.util.UUID;

            public record PurchaseOrder(
                UUID orderId,
                OffsetDateTime createdAt,
                BigDecimal totalAmount,
                List<String> tags
            ) {}
            """),
        new(
            CodeImportLanguage.Protobuf,
            "Protocol Buffers (.proto)",
            "Protobuf",
            "message Order { string id = 1; repeated string tags = 2; }",
            """
            syntax = "proto3";
            package telemetry;

            message SensorReading {
              string sensor_id = 1;
              int64 sequence = 2;
              double celsius = 3;
              bool calibrated = 4;
              optional string location_note = 5;
              repeated string tags = 6;
            }
            """)
    ];

    private static readonly IReadOnlyDictionary<CodeImportLanguage, ICodeTypeParser> Parsers =
        new ICodeTypeParser[]
        {
            new CSharpTypeParser(),
            new TypeScriptTypeParser(),
            new SqlDdlTypeParser(),
            new PythonTypeParser(),
            new GoTypeParser(),
            new XmlTypeParser(),
            new GraphQlTypeParser(),
            new JavaTypeParser(),
            new ProtobufTypeParser()
        }.ToDictionary(p => p.Language);

    [GeneratedRegex(@"\bCREATE\s+(?:TEMP(?:ORARY)?\s+)?TABLE\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlCreateTableRegex();

    [GeneratedRegex(@"\bsyntax\s*=\s*[""']proto[23][""']", RegexOptions.IgnoreCase)]
    private static partial Regex ProtoSyntaxRegex();

    [GeneratedRegex(@"\bmessage\s+[A-Za-z_]\w*\s*\{", RegexOptions.Singleline)]
    private static partial Regex ProtoMessageRegex();

    [GeneratedRegex(@"=\s*\d+\s*;")]
    private static partial Regex ProtoFieldTagRegex();

    [GeneratedRegex(@"\btype\s+[A-Za-z_]\w*\s+struct\s*\{")]
    private static partial Regex GoStructRegex();

    [GeneratedRegex(@"\bpackage\s+\w+\b")]
    private static partial Regex PackageWordRegex();

    [GeneratedRegex(@"\bstruct\s*\{")]
    private static partial Regex StructBraceRegex();

    [GeneratedRegex(@"@dataclass\b")]
    private static partial Regex PythonDataclassRegex();

    [GeneratedRegex(@"(?m)^\s*class\s+[A-Za-z_]\w*\s*(?:\([^)]*\))?\s*:")]
    private static partial Regex PythonClassRegex();

    [GeneratedRegex(@"\b(?:export\s+)?type\s+[A-Za-z_]\w*(?:<[^>]+>)?\s*=")]
    private static partial Regex TsTypeAliasRegex();

    [GeneratedRegex(@"\bexport\s+(?:interface|type|class|enum)\b")]
    private static partial Regex TsExportDeclRegex();

    [GeneratedRegex(@"\b(?:type|input|interface)\s+[A-Za-z_]\w*(?:\s+implements\s+[^{]+)?\s*\{")]
    private static partial Regex GraphQlOrTsBlockRegex();

    [GeneratedRegex(@":\s*\[?[A-Za-z_]\w*!?\]?!?")]
    private static partial Regex GraphQlFieldColonRegex();

    [GeneratedRegex(@"\b(?:ID|Int|Float|String|Boolean)\b")]
    private static partial Regex GraphQlScalarWordRegex();

    [GeneratedRegex(@"\b(?:interface|class)\s+[A-Za-z_]\w*")]
    private static partial Regex InterfaceOrClassRegex();

    [GeneratedRegex(@"\w+\??\s*:\s*(?:string|number|boolean|Date|Array<|Record<|\{|[A-Z]\w*[\[\]|])")]
    private static partial Regex TsColonPropRegex();

    [GeneratedRegex(@"\b(?:string|decimal|bool|Guid|DateTime|DateTimeOffset|DateOnly|TimeOnly|TimeSpan)\b")]
    private static partial Regex CSharpScalarRegex();

    [GeneratedRegex(@"\b(?:List|IEnumerable|IReadOnlyList|ICollection|Dictionary)<")]
    private static partial Regex CSharpCollectionRegex();

    [GeneratedRegex(@"\b[A-Za-z_]\w*\?\s+[A-Za-z_]\w*\s*\{")]
    private static partial Regex CSharpNullablePropRegex();

    [GeneratedRegex(@"\bnamespace\s+[A-Za-z_][\w.]*")]
    private static partial Regex CSharpNamespaceRegex();

    [GeneratedRegex(@"\busing\s+System\b")]
    private static partial Regex CSharpUsingSystemRegex();

    [GeneratedRegex(@"\[(?:JsonPropertyName|JsonProperty|Required)\b")]
    private static partial Regex CSharpAttrRegex();

    [GeneratedRegex(@"\brecord\s+(?:class|struct)\b")]
    private static partial Regex CSharpRecordModifierRegex();

    [GeneratedRegex(@"\bpackage\s+[a-z][\w.]*;")]
    private static partial Regex JavaPackageRegex();

    [GeneratedRegex(@"\bimport\s+java\.")]
    private static partial Regex JavaImportRegex();

    [GeneratedRegex(@"\b(?:BigDecimal|LocalDate|LocalDateTime|OffsetDateTime|ZonedDateTime|Instant|UUID|Integer|ArrayList|HashMap)\b")]
    private static partial Regex JavaTypeWordRegex();

    [GeneratedRegex(@"@(?:JsonProperty|Nullable|NotNull|NonNull|Nonnull)\b")]
    private static partial Regex JavaAnnotationRegex();

    [GeneratedRegex(@"\bprivate\s+(?:final\s+)?String\s+\w+\s*;")]
    private static partial Regex JavaPrivateStringFieldRegex();

    [GeneratedRegex(@"\bpublic\s+record\s+\w+\s*\([^)]*\b(?:String|UUID|BigDecimal|Integer|List<)")]
    private static partial Regex JavaRecordRegex();

    [GeneratedRegex(@"(?m)^\s*(?:public|private|protected|internal|file)?\s*(?:sealed\s+|abstract\s+|partial\s+|readonly\s+)*(?:class|record|struct|interface)\s+[A-Za-z_]\w*")]
    private static partial Regex CSharpDeclRegex();

    [GeneratedRegex(@"(?m)(?:\b(?:public|internal|private|protected|file)\s+enum\s+[A-Za-z_]\w*|\benum\s+[A-Za-z_]\w*(?:\s*:\s*[A-Za-z_][\w.]*)?\s*\{[^}]*[,=])")]
    private static partial Regex CSharpEnumDeclRegex();

    [GeneratedRegex(@"(?m)^\s*(?:export\s+)?[A-Za-z_]\w*\??\s*:\s*(?:string|number|boolean|Date|Array<|Record<|[A-Za-z_]\w*(?:\[\])?)\s*;?\s*$")]
    private static partial Regex BareTsPropRegex();

    [GeneratedRegex(@"(?m)^\s*[A-Za-z_]\w*\s*:\s*(?:str|int|float|bool|bytes|UUID|datetime|date|time|Decimal|Optional\[|list\[|List\[)\b")]
    private static partial Regex BarePyPropRegex();

    [GeneratedRegex(@"(?m)^\s*(?:public|internal|private|protected)?\s*(?:required\s+)?[A-Za-z_][\w<>,\s\?\.\[\]]+\s+[A-Za-z_]\w*\s*\{\s*get\b")]
    private static partial Regex BareCSharpPropRegex();

    /// <summary>
    /// Returns metadata and sample snippets for all supported code/schema languages.
    /// </summary>
    public static IReadOnlyList<CodeImportLanguageInfo> GetSupportedLanguages() => SupportedLanguages;

    /// <summary>
    /// Attempts to detect the language or schema format of the supplied snippet.
    /// </summary>
    public static CodeImportLanguage DetectLanguage(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return CodeImportLanguage.Json;
        }

        var trimmed = StripLeadingCommentsForDetection(code).TrimStart();

        // 1. XML / XSD
        if (trimmed.StartsWith('<'))
        {
            return CodeImportLanguage.Xml;
        }

        // 2. JSON / JSON Schema
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var _ = JsonDocument.Parse(code, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                return CodeImportLanguage.Json;
            }
            catch (JsonException)
            {
                // Fall through in case it is bare properties or another brace-delimited snippet.
            }
        }

        // 3. SQL DDL
        if (SqlCreateTableRegex().IsMatch(code))
        {
            return CodeImportLanguage.SqlDdl;
        }

        // 4. Protocol Buffers
        if (ProtoSyntaxRegex().IsMatch(code) ||
            (ProtoMessageRegex().IsMatch(code) && ProtoFieldTagRegex().IsMatch(code)))
        {
            return CodeImportLanguage.Protobuf;
        }

        // 5. Go
        if (GoStructRegex().IsMatch(code) ||
            (PackageWordRegex().IsMatch(code) && StructBraceRegex().IsMatch(code)))
        {
            return CodeImportLanguage.Go;
        }

        // 6. Python
        if (PythonDataclassRegex().IsMatch(code) || PythonClassRegex().IsMatch(code))
        {
            return CodeImportLanguage.Python;
        }

        // 7. TypeScript vs GraphQL SDL
        if (TsTypeAliasRegex().IsMatch(code) || TsExportDeclRegex().IsMatch(code))
        {
            return CodeImportLanguage.TypeScript;
        }

        if (GraphQlOrTsBlockRegex().IsMatch(code))
        {
            bool looksGraphQl = IsLikelyGraphQl(code);
            if (looksGraphQl)
            {
                return CodeImportLanguage.GraphQl;
            }
        }

        if (InterfaceOrClassRegex().IsMatch(code) && TsColonPropRegex().IsMatch(code))
        {
            return CodeImportLanguage.TypeScript;
        }

        // 8. C# vs Java scoring
        int csScore = 0;
        if (code.Contains("{ get;", StringComparison.Ordinal) || code.Contains("{get;", StringComparison.Ordinal)) csScore += 3;
        if (CSharpNamespaceRegex().IsMatch(code)) csScore += 3;
        if (CSharpUsingSystemRegex().IsMatch(code)) csScore += 3;
        if (CSharpScalarRegex().IsMatch(code)) csScore += 2;
        if (CSharpAttrRegex().IsMatch(code)) csScore += 3;
        if (CSharpRecordModifierRegex().IsMatch(code)) csScore += 3;
        if (Regex.IsMatch(code, @"\brequired\s+")) csScore += 2;
        if (CSharpCollectionRegex().IsMatch(code)) csScore += 2;
        if (CSharpNullablePropRegex().IsMatch(code)) csScore += 2;

        int javaScore = 0;
        if (JavaPackageRegex().IsMatch(code)) javaScore += 3;
        if (JavaImportRegex().IsMatch(code)) javaScore += 3;
        if (JavaTypeWordRegex().IsMatch(code)) javaScore += 2;
        if (Regex.IsMatch(code, @"\bOptional<")) javaScore += 2;
        if (JavaAnnotationRegex().IsMatch(code)) javaScore += 3;
        if (JavaPrivateStringFieldRegex().IsMatch(code)) javaScore += 2;
        if (JavaRecordRegex().IsMatch(code)) javaScore += 3;

        if (javaScore > csScore)
        {
            return CodeImportLanguage.Java;
        }

        if (csScore > 0 || CSharpDeclRegex().IsMatch(code) || CSharpEnumDeclRegex().IsMatch(code))
        {
            return CodeImportLanguage.CSharp;
        }

        // 9. Bare property fallback checks
        if (BareTsPropRegex().IsMatch(code))
        {
            return CodeImportLanguage.TypeScript;
        }

        if (BarePyPropRegex().IsMatch(code))
        {
            return CodeImportLanguage.Python;
        }

        if (BareCSharpPropRegex().IsMatch(code))
        {
            return CodeImportLanguage.CSharp;
        }

        return CodeImportLanguage.Json;
    }

    /// <summary>
    /// Parses pasted code or schema text into MapDoc <see cref="TypeDefinition"/> objects.
    /// </summary>
    public static CodeImportResult Import(
        string code,
        CodeImportLanguage language = CodeImportLanguage.Auto,
        CodeImportOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new CodeImportResult
            {
                Success = false,
                ErrorMessage = "Paste code or schema text to derive types."
            };
        }

        var normalizedOptions = new CodeImportOptions
        {
            FallbackRootTypeName = string.IsNullOrWhiteSpace(options?.FallbackRootTypeName)
                ? "ImportedType"
                : options.FallbackRootTypeName.Trim(),
            TargetNamespace = options?.TargetNamespace?.Trim() ?? string.Empty,
            ExistingCatalogTypes = options?.ExistingCatalogTypes
        };

        var effectiveLanguage = language == CodeImportLanguage.Auto
            ? DetectLanguage(code)
            : language;

        CodeImportResult result;
        if (effectiveLanguage == CodeImportLanguage.Json)
        {
            var jsonResult = JsonTypeImporter.ImportFromJsonOrSchema(
                code,
                normalizedOptions.FallbackRootTypeName,
                normalizedOptions.TargetNamespace);

            if (!jsonResult.Success && language == CodeImportLanguage.Auto)
            {
                result = new CodeImportResult
                {
                    Success = false,
                    DetectedLanguage = CodeImportLanguage.Json,
                    ErrorMessage = $"{jsonResult.ErrorMessage} Supported formats: JSON/JSON Schema, C#, TypeScript, SQL DDL, Python, Go, XML/XSD, GraphQL, Java, and Protobuf."
                };
            }
            else
            {
                result = new CodeImportResult
                {
                    Success = jsonResult.Success,
                    ErrorMessage = jsonResult.ErrorMessage,
                    DetectedLanguage = CodeImportLanguage.Json,
                    DetectedMode = jsonResult.DetectedMode,
                    GeneratedTypes = jsonResult.GeneratedTypes
                };
            }
        }
        else if (Parsers.TryGetValue(effectiveLanguage, out var parser))
        {
            result = parser.Parse(code, normalizedOptions);
        }
        else
        {
            result = new CodeImportResult
            {
                Success = false,
                DetectedLanguage = effectiveLanguage,
                ErrorMessage = $"Language '{effectiveLanguage}' is not supported."
            };
        }

        if (result.Success)
        {
            NormalizeGeneratedTypes(result.GeneratedTypes);
        }

        return result;
    }

    /// <summary>
    /// Resolves selected derived types against existing catalog entries, handling reuse vs in-place updates
    /// and unlinking references to unchecked types with non-blocking warnings.
    /// </summary>
    public static CodeImportSelectionPlan ResolveSelection(
        IReadOnlyList<TypeDefinition> derivedTypes,
        IReadOnlySet<Guid> selectedIds,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes,
        bool updateExistingTypes)
    {
        var items = new List<TypeImportPreviewItem>(derivedTypes.Count);
        var toCreate = new List<TypeDefinition>();
        var toUpdate = new List<TypeDefinition>();
        var reused = new List<TypeDefinition>();
        var warnings = new List<string>();
        var warningSet = new HashSet<string>(StringComparer.Ordinal);

        var derivedById = derivedTypes.ToDictionary(t => t.Id);
        var idRemap = new Dictionary<Guid, (Guid TargetId, bool IsEnum)>();
        var seenReusedIds = new HashSet<Guid>();
        var seenUpdateIds = new HashSet<Guid>();

        var clonedEntries = new List<(Guid OrigId, TypeDefinition Cloned, bool IsIncluded, TypeDefinition? Match, DotNetResolvedItemStatus Status)>();

        foreach (var src in derivedTypes)
        {
            var cloned = CloneTypeDefinition(src);
            bool isIncluded = selectedIds.Contains(src.Id);
            var match = FindCatalogCollision(cloned, existingCatalogTypes);

            if (!isIncluded)
            {
                var excludedStatus = match is not null
                    ? (updateExistingTypes ? DotNetResolvedItemStatus.UpdateExisting : DotNetResolvedItemStatus.ReuseExisting)
                    : DotNetResolvedItemStatus.CreateNew;
                clonedEntries.Add((src.Id, cloned, false, match, excludedStatus));
                continue;
            }

            if (match is not null)
            {
                if (!updateExistingTypes)
                {
                    idRemap[src.Id] = (match.Id, match.IsEnum);
                    if (seenReusedIds.Add(match.Id))
                    {
                        reused.Add(match);
                    }
                    clonedEntries.Add((src.Id, match, true, match, DotNetResolvedItemStatus.ReuseExisting));
                }
                else
                {
                    cloned.Id = match.Id;
                    cloned.Tags = match.Tags;
                    PreserveMatchingPropertyIds(cloned, match);
                    idRemap[src.Id] = (match.Id, cloned.IsEnum);
                    if (seenUpdateIds.Add(match.Id))
                    {
                        toUpdate.Add(cloned);
                    }
                    clonedEntries.Add((src.Id, cloned, true, match, DotNetResolvedItemStatus.UpdateExisting));
                }
            }
            else
            {
                idRemap[src.Id] = (cloned.Id, cloned.IsEnum);
                toCreate.Add(cloned);
                clonedEntries.Add((src.Id, cloned, true, null, DotNetResolvedItemStatus.CreateNew));
            }
        }

        foreach (var entry in clonedEntries)
        {
            if (entry.IsIncluded && entry.Status != DotNetResolvedItemStatus.ReuseExisting)
            {
                RewriteTypeReferences(entry.Cloned, derivedById, idRemap, existingCatalogTypes, warnings, warningSet);
            }

            items.Add(new TypeImportPreviewItem(
                Key: entry.OrigId.ToString(),
                Type: entry.Cloned,
                Status: entry.Status,
                IsIncluded: entry.IsIncluded,
                IsDependency: false));
        }

        Guid? primaryId = items.FirstOrDefault(i => i.IsIncluded)?.Type.Id;

        return new CodeImportSelectionPlan
        {
            Items = items,
            TypesToCreate = toCreate,
            TypesToUpdate = toUpdate,
            ReusedCatalogTypes = reused,
            Warnings = warnings,
            PrimaryNavigateTypeId = primaryId
        };
    }

    private static TypeDefinition CloneTypeDefinition(TypeDefinition src) => new()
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
            IsNullable = p.IsNullable,
            IsOptional = p.IsOptional,
            SortOrder = p.SortOrder,
            ReferencedTypeId = p.ReferencedTypeId
        }).ToList()
    };

    private static TypeDefinition? FindCatalogCollision(
        TypeDefinition candidate,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes)
    {
        if (existingCatalogTypes is null || existingCatalogTypes.Count == 0) return null;
        return existingCatalogTypes.FirstOrDefault(t =>
            t.Kind == candidate.Kind &&
            string.Equals(t.Namespace, candidate.Namespace, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(t.Name, candidate.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static void PreserveMatchingPropertyIds(TypeDefinition target, TypeDefinition existingMatch)
    {
        if (target.IsEnum || existingMatch.Properties.Count == 0) return;

        var existingByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in existingMatch.Properties)
        {
            existingByName.TryAdd(ep.Name, ep.Id);
        }

        foreach (var prop in target.Properties)
        {
            prop.OwnerTypeId = target.Id;
            if (existingByName.TryGetValue(prop.Name, out var existingPropId))
            {
                prop.Id = existingPropId;
            }
        }
    }

    private static void RewriteTypeReferences(
        TypeDefinition owner,
        IReadOnlyDictionary<Guid, TypeDefinition> derivedById,
        IReadOnlyDictionary<Guid, (Guid TargetId, bool IsEnum)> idRemap,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes,
        List<string> warnings,
        HashSet<string> warningSet)
    {
        for (int i = 0; i < owner.Properties.Count; i++)
        {
            var prop = owner.Properties[i];
            prop.OwnerTypeId = owner.Id;
            prop.SortOrder = i;
            prop.Type = RewriteDescriptor(prop.Type, owner, prop, derivedById, idRemap, existingCatalogTypes, warnings, warningSet);
            prop.SyncReferencedType();
        }
    }

    private static TypeDescriptor RewriteDescriptor(
        TypeDescriptor desc,
        TypeDefinition owner,
        PropertyDefinition prop,
        IReadOnlyDictionary<Guid, TypeDefinition> derivedById,
        IReadOnlyDictionary<Guid, (Guid TargetId, bool IsEnum)> idRemap,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes,
        List<string> warnings,
        HashSet<string> warningSet)
    {
        if (desc.BaseKind == BaseTypeKind.Array && desc.ElementType is not null)
        {
            var rewrittenElem = RewriteDescriptor(desc.ElementType, owner, prop, derivedById, idRemap, existingCatalogTypes, warnings, warningSet);
            return TypeDescriptor.ArrayOf(rewrittenElem, desc.ElementIsNullable);
        }

        Guid? leafId = desc.BaseKind switch
        {
            BaseTypeKind.Object => desc.ObjectTypeId,
            BaseTypeKind.Enum => desc.EnumTypeId,
            _ => null
        };

        if (leafId is not Guid targetId)
        {
            return desc;
        }

        if (idRemap.TryGetValue(targetId, out var mapped))
        {
            return mapped.IsEnum
                ? TypeDescriptor.EnumOf(mapped.TargetId)
                : TypeDescriptor.ObjectOf(mapped.TargetId);
        }

        if (derivedById.TryGetValue(targetId, out var excludedType))
        {
            var catalogFallback = FindCatalogCollision(excludedType, existingCatalogTypes);
            if (catalogFallback is not null)
            {
                return catalogFallback.IsEnum
                    ? TypeDescriptor.EnumOf(catalogFallback.Id)
                    : TypeDescriptor.ObjectOf(catalogFallback.Id);
            }

            var msg = $"Property '{owner.Name}.{prop.Name}' references excluded type '{excludedType.QualifiedName}' and will be imported as untyped object.";
            if (warningSet.Add(msg))
            {
                warnings.Add(msg);
            }

            return TypeDescriptor.ObjectOf(null);
        }

        return desc;
    }

    private static void NormalizeGeneratedTypes(List<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            if (type.Id == Guid.Empty)
            {
                type.Id = Guid.NewGuid();
            }

            type.Name = CodeImportHelpers.Truncate(type.Name.Trim(), 200);
            type.Namespace = CodeImportHelpers.Truncate(type.Namespace.Trim(), 200);
            type.Description = CodeImportHelpers.Truncate(type.Description.Trim(), 4000);

            for (int i = 0; i < type.Properties.Count; i++)
            {
                var prop = type.Properties[i];
                if (prop.Id == Guid.Empty)
                {
                    prop.Id = Guid.NewGuid();
                }

                prop.OwnerTypeId = type.Id;
                prop.Name = CodeImportHelpers.Truncate(prop.Name.Trim(), 200);
                prop.Description = CodeImportHelpers.Truncate(prop.Description.Trim(), 2000);
                prop.SortOrder = i;
                prop.SyncReferencedType();
            }

            foreach (var member in type.EnumMembers)
            {
                member.Name = CodeImportHelpers.Truncate(member.Name.Trim(), 200);
                member.Description = CodeImportHelpers.Truncate(member.Description.Trim(), 2000);
            }
        }
    }

    private static bool IsLikelyGraphQl(string code)
    {
        if (Regex.IsMatch(code, @"\binput\s+[A-Za-z_]\w*\s*\{") ||
            Regex.IsMatch(code, @"\bscalar\s+[A-Za-z_]\w*"))
        {
            return true;
        }

        bool hasSemicolonProps = Regex.IsMatch(code, @":\s*[^;\r\n]+;");
        bool hasTsLowercasePrimitives = Regex.IsMatch(code, @":\s*(?:string|number|boolean|any|unknown)\b");
        if (hasSemicolonProps || hasTsLowercasePrimitives)
        {
            return false;
        }

        bool hasBangOrBracketType = Regex.IsMatch(code, @":\s*(?:\[[^\]]+\]!|\[[^\]]+\]|[A-Za-z_]\w*!)");
        bool hasGraphQlScalar = GraphQlScalarWordRegex().IsMatch(code) && GraphQlFieldColonRegex().IsMatch(code);
        return hasBangOrBracketType || hasGraphQlScalar;
    }

    private static string StripLeadingCommentsForDetection(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl < 0 ? text.Length : nl + 1;
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else
            {
                break;
            }
        }
        return i < text.Length ? text[i..] : string.Empty;
    }
}
