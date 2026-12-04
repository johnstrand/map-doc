using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Unified preview item representing a type or enum across code, .NET binary, and Excel imports.
/// </summary>
public sealed record TypeImportPreviewItem(
    string Key,
    TypeDefinition Type,
    DotNetResolvedItemStatus Status,
    bool IsIncluded,
    bool IsDependency);

/// <summary>
/// Resolved import plan produced from a set of derived types, selection state, and catalog collision rules.
/// </summary>
public sealed class CodeImportSelectionPlan
{
    public List<TypeImportPreviewItem> Items { get; init; } = [];
    public List<TypeDefinition> TypesToCreate { get; init; } = [];
    public List<TypeDefinition> TypesToUpdate { get; init; } = [];
    public List<TypeDefinition> ReusedCatalogTypes { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public Guid? PrimaryNavigateTypeId { get; init; }
}
