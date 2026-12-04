using MapDoc.Core.ImportExport.Parsers;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Matching strategy for bulk namespace rename or prefix stripping.
/// </summary>
public enum NamespaceMatchMode
{
    Prefix = 0,
    Exact = 1
}

/// <summary>
/// Single catalog item (Type, Enum, or Mapping) affected by a bulk namespace rename operation.
/// </summary>
public sealed record NamespaceRenameCandidate(
    string Key,
    Guid EntityId,
    bool IsMapping,
    TypeDefinitionKind? TypeKind,
    string Name,
    string OldNamespace,
    string NewNamespace,
    bool IsSelected,
    bool HasCollision,
    string? CollisionReason)
{
    public string OldQualifiedName => string.IsNullOrWhiteSpace(OldNamespace) ? Name : $"{OldNamespace}.{Name}";
    public string NewQualifiedName => string.IsNullOrWhiteSpace(NewNamespace) ? Name : $"{NewNamespace}.{Name}";
}

/// <summary>
/// Computed plan for bulk-renaming catalog namespaces, including collision detection.
/// </summary>
public sealed class NamespaceRenamePlan
{
    public List<NamespaceRenameCandidate> Candidates { get; init; } = [];
    public List<(Guid TypeId, string NewNamespace)> TypesToRename { get; init; } = [];
    public List<(Guid MappingId, string NewNamespace)> MappingsToRename { get; init; } = [];
    public int ActiveCollisionCount { get; init; }
    public int SkippedCollisionCount { get; init; }

    public bool CanApply => ActiveCollisionCount == 0 && (TypesToRename.Count + MappingsToRename.Count) > 0;
}

/// <summary>
/// Pure helper for prefix replacement, bulk namespace rename planning, and target collision detection.
/// </summary>
public static class NamespaceBulkRenamer
{
    public static string ApplyPrefixReplace(string? originalNamespace, string? fromPrefix, string? toPrefix)
    {
        var orig = (originalNamespace ?? string.Empty).Trim();
        var from = (fromPrefix ?? string.Empty).Trim().Trim('.');
        var to = (toPrefix ?? string.Empty).Trim().Trim('.');

        if (string.IsNullOrEmpty(from))
        {
            return orig;
        }

        if (string.Equals(orig, from, StringComparison.OrdinalIgnoreCase))
        {
            return CodeImportHelpers.Truncate(to, 200);
        }

        if (orig.StartsWith(from + ".", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = orig[(from.Length + 1)..];
            var combined = string.IsNullOrEmpty(to) ? suffix : $"{to}.{suffix}";
            return CodeImportHelpers.Truncate(combined, 200);
        }

        return orig;
    }

    public static string TransformNamespace(
        string? originalNamespace,
        string? sourceNamespace,
        string? targetNamespace,
        NamespaceMatchMode mode)
    {
        if (mode == NamespaceMatchMode.Prefix)
        {
            return ApplyPrefixReplace(originalNamespace, sourceNamespace, targetNamespace);
        }

        var orig = (originalNamespace ?? string.Empty).Trim();
        var src = (sourceNamespace ?? string.Empty).Trim().Trim('.');
        var tgt = (targetNamespace ?? string.Empty).Trim().Trim('.');

        if (string.IsNullOrEmpty(src) && string.IsNullOrEmpty(orig))
        {
            return CodeImportHelpers.Truncate(tgt, 200);
        }

        if (!string.IsNullOrEmpty(src) && string.Equals(orig, src, StringComparison.OrdinalIgnoreCase))
        {
            return CodeImportHelpers.Truncate(tgt, 200);
        }

        return orig;
    }

    public static NamespaceRenamePlan BuildPlan(
        IReadOnlyList<TypeDefinition> allTypes,
        IReadOnlyList<MappingDefinition> allMappings,
        string sourceNamespace,
        string targetNamespace,
        NamespaceMatchMode mode,
        bool includeMappings,
        IReadOnlySet<string>? selectedKeys = null,
        bool skipColliding = false)
    {
        var rawProposals = new List<(
            string Key,
            Guid EntityId,
            bool IsMapping,
            TypeDefinitionKind? TypeKind,
            string Name,
            string OldNamespace,
            string NewNamespace,
            bool IsSelected)>();

        var movingTypeIds = new HashSet<Guid>();
        foreach (var t in allTypes.OrderBy(t => t.Namespace, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var oldNs = t.Namespace.Trim();
            var newNs = TransformNamespace(oldNs, sourceNamespace, targetNamespace, mode);
            if (string.Equals(oldNs, newNs, StringComparison.Ordinal))
            {
                continue;
            }

            var key = $"type:{t.Id:D}";
            var isSelected = selectedKeys is null || selectedKeys.Contains(key);
            if (isSelected)
            {
                movingTypeIds.Add(t.Id);
            }
            rawProposals.Add((key, t.Id, false, t.Kind, t.Name, oldNs, newNs, isSelected));
        }

        var movingMappingIds = new HashSet<Guid>();
        if (includeMappings)
        {
            foreach (var m in allMappings.OrderBy(m => m.Namespace, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            {
                var oldNs = m.Namespace.Trim();
                var newNs = TransformNamespace(oldNs, sourceNamespace, targetNamespace, mode);
                if (string.Equals(oldNs, newNs, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = $"map:{m.Id:D}";
                var isSelected = selectedKeys is null || selectedKeys.Contains(key);
                if (isSelected)
                {
                    movingMappingIds.Add(m.Id);
                }
                rawProposals.Add((key, m.Id, true, null, m.Name, oldNs, newNs, isSelected));
            }
        }

        // Track stationary catalog entries (unaffected OR explicitly unchecked)
        var stationaryTypes = new HashSet<(TypeDefinitionKind Kind, string Ns, string Name)>();
        foreach (var t in allTypes)
        {
            if (movingTypeIds.Contains(t.Id)) continue;
            stationaryTypes.Add((t.Kind, t.Namespace.Trim(), t.Name.Trim()));
        }
        // Normalize comparer using custom key lookup wrapper via normalized lowercase tuples:
        var stationaryTypeKeys = stationaryTypes
            .Select(x => (x.Kind, Ns: x.Ns.ToLowerInvariant(), Name: x.Name.ToLowerInvariant()))
            .ToHashSet();

        var stationaryMappingKeys = allMappings
            .Where(m => !movingMappingIds.Contains(m.Id))
            .Select(m => (Ns: m.Namespace.Trim().ToLowerInvariant(), Name: m.Name.Trim().ToLowerInvariant()))
            .ToHashSet();

        // Count how many selected proposals target each destination qualified identity
        var selectedTypeTargets = new Dictionary<(TypeDefinitionKind Kind, string Ns, string Name), int>();
        var selectedMappingTargets = new Dictionary<(string Ns, string Name), int>();
        foreach (var p in rawProposals.Where(p => p.IsSelected))
        {
            if (p.IsMapping)
            {
                var k = (p.NewNamespace.Trim().ToLowerInvariant(), p.Name.Trim().ToLowerInvariant());
                selectedMappingTargets[k] = selectedMappingTargets.GetValueOrDefault(k) + 1;
            }
            else
            {
                var k = (p.TypeKind!.Value, p.NewNamespace.Trim().ToLowerInvariant(), p.Name.Trim().ToLowerInvariant());
                selectedTypeTargets[k] = selectedTypeTargets.GetValueOrDefault(k) + 1;
            }
        }

        var candidates = new List<NamespaceRenameCandidate>(rawProposals.Count);
        var typesToRename = new List<(Guid TypeId, string NewNamespace)>();
        var mappingsToRename = new List<(Guid MappingId, string NewNamespace)>();
        int activeCollisions = 0;
        int skippedCollisions = 0;

        foreach (var p in rawProposals)
        {
            bool hasCollision = false;
            string? reason = null;
            var newQual = string.IsNullOrWhiteSpace(p.NewNamespace) ? p.Name : $"{p.NewNamespace}.{p.Name}";

            if (p.IsMapping)
            {
                var destKey = (p.NewNamespace.Trim().ToLowerInvariant(), p.Name.Trim().ToLowerInvariant());
                if (stationaryMappingKeys.Contains(destKey))
                {
                    hasCollision = true;
                    reason = $"Catalog already contains mapping '{newQual}'.";
                }
                else if (p.IsSelected && selectedMappingTargets.GetValueOrDefault(destKey) > 1)
                {
                    hasCollision = true;
                    reason = $"Multiple selected mappings would rename to '{newQual}'.";
                }
            }
            else
            {
                var destKey = (p.TypeKind!.Value, p.NewNamespace.Trim().ToLowerInvariant(), p.Name.Trim().ToLowerInvariant());
                if (stationaryTypeKeys.Contains(destKey))
                {
                    hasCollision = true;
                    reason = $"Catalog already contains {(p.TypeKind == TypeDefinitionKind.Enum ? "enum" : "type")} '{newQual}'.";
                }
                else if (p.IsSelected && selectedTypeTargets.GetValueOrDefault(destKey) > 1)
                {
                    hasCollision = true;
                    reason = $"Multiple selected items would rename to '{newQual}'.";
                }
            }

            candidates.Add(new NamespaceRenameCandidate(
                Key: p.Key,
                EntityId: p.EntityId,
                IsMapping: p.IsMapping,
                TypeKind: p.TypeKind,
                Name: p.Name,
                OldNamespace: p.OldNamespace,
                NewNamespace: p.NewNamespace,
                IsSelected: p.IsSelected,
                HasCollision: hasCollision,
                CollisionReason: reason));

            if (!p.IsSelected) continue;

            if (hasCollision)
            {
                if (skipColliding)
                {
                    skippedCollisions++;
                }
                else
                {
                    activeCollisions++;
                }
                continue;
            }

            if (p.IsMapping)
            {
                mappingsToRename.Add((p.EntityId, p.NewNamespace));
            }
            else
            {
                typesToRename.Add((p.EntityId, p.NewNamespace));
            }
        }

        return new NamespaceRenamePlan
        {
            Candidates = candidates,
            TypesToRename = typesToRename,
            MappingsToRename = mappingsToRename,
            ActiveCollisionCount = activeCollisions,
            SkippedCollisionCount = skippedCollisions
        };
    }
}
