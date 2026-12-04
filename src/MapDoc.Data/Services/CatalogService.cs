using MapDoc.Core.ImportExport;
using MapDoc.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace MapDoc.Data.Services;

public sealed record DashboardSummary(
    int TypeCount,
    int CustomFunctoidCount,
    int PresetFunctoidCount,
    int MappingCount,
    List<string> Namespaces);

public sealed record DeletionImpact(
    bool CanDelete,
    List<string> BlockingReasons);

public sealed class CatalogService(IDbContextFactory<MapDocDbContext> dbFactory)
{
    public async Task<DashboardSummary> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var typeCount = await db.Types.CountAsync(ct);
        var customCount = await db.Functoids.CountAsync(f => !f.IsPreset, ct);
        var presetCount = await db.Functoids.CountAsync(f => f.IsPreset, ct);
        var mappingCount = await db.Mappings.CountAsync(ct);

        var typeNs = await db.Types.Where(t => t.Namespace != "").Select(t => t.Namespace).Distinct().ToListAsync(ct);
        var mapNs = await db.Mappings.Where(m => m.Namespace != "").Select(m => m.Namespace).Distinct().ToListAsync(ct);
        var namespaces = typeNs.Union(mapNs, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        return new DashboardSummary(typeCount, customCount, presetCount, mappingCount, namespaces);
    }

    // ==================== TYPES ====================

    public async Task<List<TypeDefinition>> GetTypesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var types = await db.Types
            .AsNoTracking()
            .Include(t => t.Properties)
            .OrderBy(t => t.Namespace)
            .ThenBy(t => t.Name)
            .ToListAsync(ct);

        foreach (var t in types)
        {
            t.Properties = t.Properties.OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ToList();
        }
        return types;
    }

    public async Task<Dictionary<Guid, TypeDefinition>> GetTypeCatalogDictionaryAsync(CancellationToken ct = default)
    {
        var list = await GetTypesAsync(ct);
        return list.ToDictionary(t => t.Id);
    }

    public async Task<TypeDefinition?> GetTypeByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.Types
            .AsNoTracking()
            .Include(x => x.Properties)
            .FirstOrDefaultAsync(x => x.Id == id, ct);

        if (t is not null)
        {
            t.Properties = t.Properties.OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ToList();
        }
        return t;
    }

    public async Task<TypeDefinition> SaveTypeAsync(TypeDefinition incoming, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        if (incoming.Kind == TypeDefinitionKind.Enum)
        {
            incoming.Properties = [];
            incoming.EnumMembers = incoming.EnumMembers
                .Select(m => new EnumMemberDefinition
                {
                    Name = m.Name.Trim(),
                    Value = m.Value,
                    Description = m.Description.Trim()
                })
                .ToList();
        }
        else
        {
            incoming.IsFlagsEnum = false;
            incoming.EnumMembers = [];
        }

        for (int i = 0; i < incoming.Properties.Count; i++)
        {
            var p = incoming.Properties[i];
            if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
            p.OwnerTypeId = incoming.Id;
            p.SortOrder = i;
            p.SyncReferencedType();
        }

        var existing = await db.Types
            .Include(t => t.Properties)
            .FirstOrDefaultAsync(t => t.Id == incoming.Id, ct);

        if (existing is null)
        {
            if (incoming.Id == Guid.Empty) incoming.Id = Guid.NewGuid();
            var headerProps = incoming.Properties.ToList();
            incoming.Properties = [];
            incoming.CreatedAtUtc = now;
            incoming.UpdatedAtUtc = now;

            // Insert Type first so self-referential properties (ReferencedTypeId == incoming.Id) satisfy FK on SQL Server & SQLite
            db.Types.Add(incoming);
            await db.SaveChangesAsync(ct);

            foreach (var p in headerProps)
            {
                p.OwnerTypeId = incoming.Id;
                p.SyncReferencedType();
                db.Properties.Add(p);
            }
            await db.SaveChangesAsync(ct);
            incoming.Properties = headerProps;
            return incoming;
        }

        existing.Kind = incoming.Kind;
        existing.IsFlagsEnum = incoming.IsFlagsEnum;
        existing.Name = incoming.Name.Trim();
        existing.Namespace = incoming.Namespace.Trim();
        existing.Tags = incoming.Tags.Trim();
        existing.Description = incoming.Description.Trim();
        existing.EnumMembers = incoming.EnumMembers.Select(m => m.Clone()).ToList();
        existing.UpdatedAtUtc = now;

        var incomingById = incoming.Properties.ToDictionary(p => p.Id);

        foreach (var oldProp in existing.Properties.Where(op => !incomingById.ContainsKey(op.Id)).ToList())
        {
            db.Properties.Remove(oldProp);
        }

        foreach (var inProp in incoming.Properties)
        {
            var match = existing.Properties.FirstOrDefault(ep => ep.Id == inProp.Id);
            if (match is null)
            {
                inProp.OwnerTypeId = existing.Id;
                inProp.SyncReferencedType();
                db.Properties.Add(inProp);
            }
            else
            {
                match.Name = inProp.Name.Trim();
                match.Description = inProp.Description.Trim();
                match.Type = inProp.Type.Clone();
                match.IsNullable = inProp.IsNullable;
                match.IsOptional = inProp.IsOptional;
                match.SortOrder = inProp.SortOrder;
                match.SyncReferencedType();
            }
        }

        await db.SaveChangesAsync(ct);
        return (await GetTypeByIdAsync(existing.Id, ct))!;
    }

    private async Task ExecuteInTransactionAsync(Func<MapDocDbContext, CancellationToken, Task> action, CancellationToken ct)
    {
        await using var probeDb = await dbFactory.CreateDbContextAsync(ct);
        var strategy = probeDb.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await action(db, ct);
            await tx.CommitAsync(ct);
        });
    }

    private async Task<T> ExecuteInTransactionAsync<T>(Func<MapDocDbContext, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await using var probeDb = await dbFactory.CreateDbContextAsync(ct);
        var strategy = probeDb.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var result = await action(db, ct);
            await tx.CommitAsync(ct);
            return result;
        });
    }

    public Task SaveImportedTypesAsync(IReadOnlyList<TypeDefinition> importedTypes, CancellationToken ct = default) =>
        SaveOrUpdateImportedTypesAsync(importedTypes, [], ct);

    /// <summary>
    /// Atomically inserts newly imported types and updates existing matched types in-place within a transaction.
    /// </summary>
    public Task SaveOrUpdateImportedTypesAsync(
        IReadOnlyList<TypeDefinition> typesToCreate,
        IReadOnlyList<TypeDefinition> typesToUpdate,
        CancellationToken ct = default) =>
        SaveExcelImportAsync(typesToCreate, typesToUpdate, [], [], [], ct);

    /// <summary>
    /// Atomically persists types, enums, custom functoids, and mappings (both creates and in-place updates) in a single transaction.
    /// </summary>
    public async Task SaveExcelImportAsync(
        IReadOnlyList<TypeDefinition> typesToCreate,
        IReadOnlyList<TypeDefinition> typesToUpdate,
        IReadOnlyList<FunctoidDefinition> customFunctoidsToCreate,
        IReadOnlyList<MappingDefinition> mappingsToCreate,
        IReadOnlyList<MappingDefinition> mappingsToUpdate,
        CancellationToken ct = default)
    {
        if (typesToCreate.Count == 0 &&
            typesToUpdate.Count == 0 &&
            customFunctoidsToCreate.Count == 0 &&
            mappingsToCreate.Count == 0 &&
            mappingsToUpdate.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var createProps = new List<PropertyDefinition>();
        var savedCreatePropsByType = new List<(TypeDefinition Type, List<PropertyDefinition> Props)>(typesToCreate.Count);

        foreach (var t in typesToCreate)
        {
            if (t.Id == Guid.Empty) t.Id = Guid.NewGuid();
            SanitizeImportedTypeFields(t);
            var props = t.Kind == TypeDefinitionKind.Enum ? [] : t.Properties.ToList();
            t.Properties = [];
            t.CreatedAtUtc = now;
            t.UpdatedAtUtc = now;
            savedCreatePropsByType.Add((t, props));

            for (int i = 0; i < props.Count; i++)
            {
                var p = props[i];
                if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
                p.OwnerTypeId = t.Id;
                p.SortOrder = i;
                p.SyncReferencedType();
                createProps.Add(p);
            }
        }

        foreach (var t in typesToUpdate)
        {
            SanitizeImportedTypeFields(t);
            if (t.Kind == TypeDefinitionKind.Enum)
            {
                t.Properties = [];
            }
            else
            {
                for (int i = 0; i < t.Properties.Count; i++)
                {
                    var p = t.Properties[i];
                    if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
                    p.OwnerTypeId = t.Id;
                    p.SortOrder = i;
                    p.SyncReferencedType();
                }
            }
        }

        var createMappingSnapshots = mappingsToCreate.Select(m => SnapshotAndDetachMapping(m, now, isNew: true)).ToList();
        var updateMappingSnapshots = mappingsToUpdate.Select(m => SnapshotAndDetachMapping(m, now, isNew: false)).ToList();

        var updateTypeIds = typesToUpdate.Select(t => t.Id).Distinct().ToList();
        var updateMapIds = mappingsToUpdate.Select(m => m.Id).Distinct().ToList();

        await ExecuteInTransactionAsync(async (db, token) =>
        {
            if (typesToCreate.Count > 0 || typesToUpdate.Count > 0)
            {
                await UpsertTypesInTransactionAsync(db, typesToCreate, typesToUpdate, createProps, updateTypeIds, now, token);
            }

            if (customFunctoidsToCreate.Count > 0)
            {
                var existingFnIds = (await db.Functoids.Select(f => f.Id).ToListAsync(token)).ToHashSet();
                foreach (var cf in customFunctoidsToCreate.Where(f => !existingFnIds.Contains(f.Id)))
                {
                    cf.IsPreset = false;
                    cf.PresetKey = null;
                    cf.CreatedAtUtc = now;
                    cf.UpdatedAtUtc = now;
                    db.Functoids.Add(cf);
                }
                await db.SaveChangesAsync(token);
            }

            foreach (var (m, pages) in createMappingSnapshots)
            {
                db.Mappings.Add(m);
                await db.SaveChangesAsync(token);
                await InsertMappingPagesAsync(db, m.Id, pages, token);
            }

            if (updateMapIds.Count > 0)
            {
                var existingMaps = await db.Mappings
                    .AsSplitQuery()
                    .Include(m => m.GridPages)
                        .ThenInclude(p => p.FunctoidInstances)
                    .Include(m => m.GridPages)
                        .ThenInclude(p => p.Links)
                    .Where(m => updateMapIds.Contains(m.Id))
                    .ToDictionaryAsync(m => m.Id, token);

                foreach (var (incoming, pages) in updateMappingSnapshots)
                {
                    if (!existingMaps.TryGetValue(incoming.Id, out var existing))
                    {
                        db.Mappings.Add(incoming);
                        await db.SaveChangesAsync(token);
                        await InsertMappingPagesAsync(db, incoming.Id, pages, token);
                        continue;
                    }

                    // Delete Links -> FunctoidInstances -> GridPages in SQL Server NoAction FK order
                    foreach (var ep in existing.GridPages) db.Links.RemoveRange(ep.Links);
                    await db.SaveChangesAsync(token);

                    foreach (var ep in existing.GridPages) db.FunctoidInstances.RemoveRange(ep.FunctoidInstances);
                    await db.SaveChangesAsync(token);

                    db.GridPages.RemoveRange(existing.GridPages);
                    await db.SaveChangesAsync(token);

                    existing.Name = incoming.Name;
                    existing.Namespace = incoming.Namespace;
                    existing.Tags = incoming.Tags;
                    existing.Description = incoming.Description;
                    existing.SourceTypeId = incoming.SourceTypeId;
                    existing.TargetTypeId = incoming.TargetTypeId;
                    existing.UpdatedAtUtc = now;
                    await db.SaveChangesAsync(token);

                    await InsertMappingPagesAsync(db, existing.Id, pages, token);
                }
            }
        }, ct);

        foreach (var (t, props) in savedCreatePropsByType)
        {
            t.Properties = props;
        }
        RestoreDetachedMappings(createMappingSnapshots);
        RestoreDetachedMappings(updateMappingSnapshots);
    }

    private static async Task UpsertTypesInTransactionAsync(
        MapDocDbContext db,
        IReadOnlyList<TypeDefinition> typesToCreate,
        IReadOnlyList<TypeDefinition> typesToUpdate,
        List<PropertyDefinition> createProps,
        List<Guid> updateIds,
        DateTime now,
        CancellationToken token)
    {
        Dictionary<Guid, TypeDefinition> existingById = [];
        if (updateIds.Count > 0)
        {
            existingById = await db.Types
                .Include(t => t.Properties)
                .Where(t => updateIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, token);
        }

        if (typesToCreate.Count > 0)
        {
            db.Types.AddRange(typesToCreate);
        }

        foreach (var incoming in typesToUpdate)
        {
            if (!existingById.TryGetValue(incoming.Id, out var existing)) continue;
            existing.Kind = incoming.Kind;
            existing.IsFlagsEnum = incoming.IsFlagsEnum;
            existing.Name = incoming.Name;
            existing.Namespace = incoming.Namespace;
            existing.Tags = incoming.Tags;
            existing.Description = incoming.Description;
            existing.EnumMembers = incoming.EnumMembers.Select(m => m.Clone()).ToList();
            existing.UpdatedAtUtc = now;
        }

        // Phase 1: insert/update all TypeDefinition headers so cross-type and self-referential FKs exist
        await db.SaveChangesAsync(token);

        // Phase 2: insert created PropertyDefinitions and reconcile updated PropertyDefinitions
        if (createProps.Count > 0)
        {
            db.Properties.AddRange(createProps);
        }

        foreach (var incoming in typesToUpdate)
        {
            if (!existingById.TryGetValue(incoming.Id, out var existing)) continue;

            if (incoming.Kind == TypeDefinitionKind.Enum)
            {
                foreach (var oldProp in existing.Properties.ToList())
                {
                    db.Properties.Remove(oldProp);
                }
                continue;
            }

            var incomingById = incoming.Properties.ToDictionary(p => p.Id);
            foreach (var oldProp in existing.Properties.Where(op => !incomingById.ContainsKey(op.Id)).ToList())
            {
                db.Properties.Remove(oldProp);
            }

            foreach (var inProp in incoming.Properties)
            {
                var match = existing.Properties.FirstOrDefault(ep => ep.Id == inProp.Id);
                if (match is null)
                {
                    inProp.OwnerTypeId = existing.Id;
                    inProp.SyncReferencedType();
                    db.Properties.Add(inProp);
                }
                else
                {
                    match.Name = inProp.Name;
                    match.Description = inProp.Description;
                    match.Type = inProp.Type.Clone();
                    match.IsNullable = inProp.IsNullable;
                    match.IsOptional = inProp.IsOptional;
                    match.SortOrder = inProp.SortOrder;
                    match.SyncReferencedType();
                }
            }
        }

        await db.SaveChangesAsync(token);
    }

    private sealed record DetachedMappingSnapshot(
        MappingDefinition Mapping,
        List<(MappingGridPage Page, List<MappingFunctoidInstance> Functoids, List<MappingLink> Links)> Pages);

    private static DetachedMappingSnapshot SnapshotAndDetachMapping(MappingDefinition m, DateTime now, bool isNew)
    {
        if (m.Id == Guid.Empty) m.Id = Guid.NewGuid();
        m.Name = m.Name.Trim();
        m.Namespace = m.Namespace.Trim();
        m.Tags = m.Tags.Trim();
        m.Description = m.Description.Trim();
        m.SourceType = null;
        m.TargetType = null;
        if (isNew) m.CreatedAtUtc = now;
        m.UpdatedAtUtc = now;

        if (m.GridPages.Count == 0)
        {
            m.GridPages.Add(new MappingGridPage
            {
                Id = Guid.NewGuid(),
                MappingId = m.Id,
                Name = "Main",
                SortOrder = 0
            });
        }

        var pages = m.GridPages.Select((page, idx) =>
        {
            if (page.Id == Guid.Empty) page.Id = Guid.NewGuid();
            page.MappingId = m.Id;
            page.SortOrder = idx;
            var funcs = page.FunctoidInstances.ToList();
            var links = page.Links.ToList();
            page.FunctoidInstances = [];
            page.Links = [];
            return (page, funcs, links);
        }).ToList();

        m.GridPages = [];
        return new DetachedMappingSnapshot(m, pages);
    }

    private static async Task InsertMappingPagesAsync(
        MapDocDbContext db,
        Guid mappingId,
        List<(MappingGridPage Page, List<MappingFunctoidInstance> Functoids, List<MappingLink> Links)> pages,
        CancellationToken token)
    {
        foreach (var (page, funcs, links) in pages)
        {
            page.MappingId = mappingId;
            db.GridPages.Add(page);
            await db.SaveChangesAsync(token);

            foreach (var fi in funcs)
            {
                if (fi.Id == Guid.Empty) fi.Id = Guid.NewGuid();
                fi.GridPageId = page.Id;
                fi.FunctoidDefinition = null;
                db.FunctoidInstances.Add(fi);
            }
            await db.SaveChangesAsync(token);

            foreach (var ln in links)
            {
                if (ln.Id == Guid.Empty) ln.Id = Guid.NewGuid();
                ln.GridPageId = page.Id;
                db.Links.Add(ln);
            }
            await db.SaveChangesAsync(token);
        }
    }

    private static void RestoreDetachedMappings(List<DetachedMappingSnapshot> snapshots)
    {
        foreach (var (m, pages) in snapshots)
        {
            foreach (var (page, funcs, links) in pages)
            {
                page.FunctoidInstances = funcs;
                page.Links = links;
                m.GridPages.Add(page);
            }
        }
    }

    private static void SanitizeImportedTypeFields(TypeDefinition t)
    {
        t.Name = t.Name.Trim();
        t.Namespace = t.Namespace.Trim();
        t.Tags = t.Tags.Trim();
        t.Description = t.Description.Trim();

        if (t.Kind == TypeDefinitionKind.Enum)
        {
            t.EnumMembers = t.EnumMembers
                .Select(m => new EnumMemberDefinition
                {
                    Name = m.Name.Trim(),
                    Value = m.Value,
                    Description = m.Description.Trim()
                })
                .ToList();
        }
        else
        {
            t.IsFlagsEnum = false;
            t.EnumMembers = [];
        }
    }

    public async Task BulkRenameNamespacesAsync(
        IReadOnlyList<(Guid TypeId, string NewNamespace)> typeRenames,
        IReadOnlyList<(Guid MappingId, string NewNamespace)> mappingRenames,
        CancellationToken ct = default)
    {
        if (typeRenames.Count == 0 && mappingRenames.Count == 0)
        {
            return;
        }

        await ExecuteInTransactionAsync(async (db, token) =>
        {
            var now = DateTime.UtcNow;

            if (typeRenames.Count > 0)
            {
                var renameByTypeId = typeRenames.ToDictionary(x => x.TypeId, x => x.NewNamespace.Trim());
                var typeIds = renameByTypeId.Keys.ToList();
                var dbTypes = await db.Types.Where(t => typeIds.Contains(t.Id)).ToListAsync(token);
                foreach (var t in dbTypes)
                {
                    if (renameByTypeId.TryGetValue(t.Id, out var newNs))
                    {
                        t.Namespace = newNs;
                        t.UpdatedAtUtc = now;
                    }
                }
            }

            if (mappingRenames.Count > 0)
            {
                var renameByMapId = mappingRenames.ToDictionary(x => x.MappingId, x => x.NewNamespace.Trim());
                var mapIds = renameByMapId.Keys.ToList();
                var dbMappings = await db.Mappings.Where(m => mapIds.Contains(m.Id)).ToListAsync(token);
                foreach (var m in dbMappings)
                {
                    if (renameByMapId.TryGetValue(m.Id, out var newNs))
                    {
                        m.Namespace = newNs;
                        m.UpdatedAtUtc = now;
                    }
                }
            }

            await db.SaveChangesAsync(token);
            return true;
        }, ct);
    }

    public async Task<DeletionImpact> GetTypeDeletionImpactAsync(Guid typeId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var reasons = new List<string>();
        var reasonSet = new HashSet<string>(StringComparer.Ordinal);

        void AddReason(string reason)
        {
            if (reasonSet.Add(reason))
            {
                reasons.Add(reason);
            }
        }

        var usedInMappings = await db.Mappings
            .Where(m => m.SourceTypeId == typeId || m.TargetTypeId == typeId)
            .Select(m => m.Name)
            .ToListAsync(ct);

        foreach (var mName in usedInMappings)
        {
            AddReason($"Used as Source or Target schema in mapping '{mName}'.");
        }

        var referencedByTypes = await db.Properties
            .Where(p => p.ReferencedTypeId == typeId && p.OwnerTypeId != typeId)
            .Select(p => new { OwnerName = p.OwnerType!.Name, PropName = p.Name })
            .ToListAsync(ct);

        foreach (var r in referencedByTypes)
        {
            AddReason($"Referenced by property '{r.OwnerName}.{r.PropName}'.");
        }

        var functoidConfigs = await db.FunctoidInstances
            .AsNoTracking()
            .Where(fi => fi.FunctoidDefinition!.PresetKey == "preset.constant")
            .Select(fi => new
            {
                MappingName = fi.GridPage!.Mapping!.Name,
                PageName = fi.GridPage.Name,
                fi.ConfigValues
            })
            .ToListAsync(ct);

        foreach (var fc in functoidConfigs)
        {
            var probe = new MappingFunctoidInstance { ConfigValues = fc.ConfigValues };
            if (ConstantFunctoidHelper.IsEnumConstant(probe, out var eid, out _) && eid == typeId)
            {
                AddReason($"Referenced by Constant functoid in mapping '{fc.MappingName}' (page '{fc.PageName}').");
            }
        }

        return new DeletionImpact(reasons.Count == 0, reasons);
    }

    public async Task<(bool Deleted, List<string> BlockingReasons)> DeleteTypeAsync(Guid typeId, CancellationToken ct = default)
    {
        var impact = await GetTypeDeletionImpactAsync(typeId, ct);
        if (!impact.CanDelete)
        {
            return (false, impact.BlockingReasons);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var selfProps = await db.Properties.Where(p => p.OwnerTypeId == typeId).ToListAsync(ct);
        // Clear self-referential FK before deleting type + properties on SQL Server
        foreach (var sp in selfProps.Where(p => p.ReferencedTypeId == typeId))
        {
            sp.ReferencedTypeId = null;
        }
        if (selfProps.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            db.Properties.RemoveRange(selfProps);
        }

        var t = await db.Types.FirstOrDefaultAsync(x => x.Id == typeId, ct);
        if (t is not null)
        {
            db.Types.Remove(t);
            await db.SaveChangesAsync(ct);
        }

        return (true, []);
    }

    // ==================== FUNCTOIDS ====================

    public async Task<List<FunctoidDefinition>> GetFunctoidsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Functoids
            .AsNoTracking()
            .OrderBy(f => f.Category)
            .ThenByDescending(f => f.IsPreset)
            .ThenBy(f => f.Name)
            .ToListAsync(ct);
    }

    public async Task<Dictionary<Guid, FunctoidDefinition>> GetFunctoidCatalogDictionaryAsync(CancellationToken ct = default)
    {
        var list = await GetFunctoidsAsync(ct);
        return list.ToDictionary(f => f.Id);
    }

    public async Task<FunctoidDefinition> SaveCustomFunctoidAsync(FunctoidDefinition incoming, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        for (int i = 0; i < incoming.Inputs.Count; i++)
        {
            incoming.Inputs[i].Index = i;
        }

        var existing = await db.Functoids.FirstOrDefaultAsync(f => f.Id == incoming.Id, ct);
        if (existing is null)
        {
            if (incoming.Id == Guid.Empty) incoming.Id = Guid.NewGuid();
            incoming.IsPreset = false;
            incoming.PresetKey = null;
            incoming.CreatedAtUtc = now;
            incoming.UpdatedAtUtc = now;
            db.Functoids.Add(incoming);
            await db.SaveChangesAsync(ct);
            return incoming;
        }

        if (existing.IsPreset)
        {
            throw new InvalidOperationException("Built-in preset functoids cannot be modified.");
        }

        existing.Name = incoming.Name.Trim();
        existing.Category = incoming.Category;
        existing.Symbol = string.IsNullOrWhiteSpace(incoming.Symbol) ? "fx" : incoming.Symbol.Trim();
        existing.Description = incoming.Description.Trim();
        existing.Inputs = incoming.Inputs.Select(i => i.Clone()).ToList();
        existing.IsVariadic = incoming.IsVariadic;
        existing.VariadicInputName = incoming.VariadicInputName;
        existing.VariadicInputType = incoming.VariadicInputType?.Clone();
        existing.OutputType = incoming.OutputType.Clone();
        existing.OutputInference = incoming.OutputInference;
        existing.OutputInferencePinIndex = incoming.OutputInferencePinIndex;
        existing.AggregatesRepeatingInput = incoming.AggregatesRepeatingInput;
        existing.ConfigParams = incoming.ConfigParams.Select(c => c.Clone()).ToList();
        existing.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<(bool Deleted, List<string> BlockingReasons)> DeleteCustomFunctoidAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Functoids.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (existing is null) return (true, []);
        if (existing.IsPreset)
        {
            return (false, ["Built-in preset functoids cannot be deleted."]);
        }

        var usages = await db.FunctoidInstances
            .Where(fi => fi.FunctoidDefinitionId == id)
            .Select(fi => new { MappingName = fi.GridPage!.Mapping!.Name, PageName = fi.GridPage.Name })
            .Distinct()
            .ToListAsync(ct);

        if (usages.Count > 0)
        {
            return (false, usages.Select(u => $"Used in mapping '{u.MappingName}' (page '{u.PageName}').").ToList());
        }

        db.Functoids.Remove(existing);
        await db.SaveChangesAsync(ct);
        return (true, []);
    }

    // ==================== MAPPINGS ====================

    public async Task<List<MappingDefinition>> GetMappingsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Mappings
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.SourceType)
            .Include(m => m.TargetType)
            .Include(m => m.GridPages)
                .ThenInclude(p => p.FunctoidInstances)
            .Include(m => m.GridPages)
                .ThenInclude(p => p.Links)
            .OrderBy(m => m.Namespace)
            .ThenBy(m => m.Name)
            .ToListAsync(ct);
    }

    public async Task<MappingDefinition?> GetMappingByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var mapping = await db.Mappings
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.SourceType)
                .ThenInclude(t => t!.Properties)
            .Include(m => m.TargetType)
                .ThenInclude(t => t!.Properties)
            .Include(m => m.GridPages)
                .ThenInclude(p => p.FunctoidInstances)
                    .ThenInclude(fi => fi.FunctoidDefinition)
            .Include(m => m.GridPages)
                .ThenInclude(p => p.Links)
            .FirstOrDefaultAsync(m => m.Id == id, ct);

        if (mapping is not null)
        {
            mapping.GridPages = mapping.GridPages.OrderBy(p => p.SortOrder).ToList();
        }
        return mapping;
    }

    public async Task<MappingDefinition> CreateMappingAsync(
        string name,
        string ns,
        string description,
        Guid sourceTypeId,
        Guid targetTypeId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var mapping = new MappingDefinition
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            Namespace = ns.Trim(),
            Description = description.Trim(),
            SourceTypeId = sourceTypeId,
            TargetTypeId = targetTypeId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            GridPages =
            [
                new MappingGridPage
                {
                    Id = Guid.NewGuid(),
                    Name = "Main",
                    SortOrder = 0
                }
            ]
        };

        db.Mappings.Add(mapping);
        await db.SaveChangesAsync(ct);
        return (await GetMappingByIdAsync(mapping.Id, ct))!;
    }

    public async Task SaveMappingGraphAsync(MappingDefinition incoming, CancellationToken ct = default)
    {
        if (incoming.GridPages.Count == 0)
        {
            incoming.GridPages.Add(new MappingGridPage
            {
                Id = Guid.NewGuid(),
                MappingId = incoming.Id,
                Name = "Main",
                SortOrder = 0
            });
        }

        await ExecuteInTransactionAsync(async (db, token) =>
        {
            var existing = await db.Mappings
                .AsSplitQuery()
                .Include(m => m.GridPages)
                    .ThenInclude(p => p.FunctoidInstances)
                .Include(m => m.GridPages)
                    .ThenInclude(p => p.Links)
                .FirstOrDefaultAsync(m => m.Id == incoming.Id, token)
                ?? throw new InvalidOperationException($"Mapping '{incoming.Id}' was not found.");

            existing.Name = incoming.Name.Trim();
            existing.Namespace = incoming.Namespace.Trim();
            existing.Tags = incoming.Tags.Trim();
            existing.Description = incoming.Description.Trim();
            existing.SourceTypeId = incoming.SourceTypeId;
            existing.TargetTypeId = incoming.TargetTypeId;
            existing.UpdatedAtUtc = DateTime.UtcNow;

            var incomingPageIds = incoming.GridPages.Select(p => p.Id).ToHashSet();

            // Remove deleted pages (Links first -> FunctoidInstances -> GridPage for SQL Server NoAction FKs)
            var removedPages = existing.GridPages.Where(ep => !incomingPageIds.Contains(ep.Id)).ToList();
            foreach (var rp in removedPages)
            {
                db.Links.RemoveRange(rp.Links);
                await db.SaveChangesAsync(token);
                db.FunctoidInstances.RemoveRange(rp.FunctoidInstances);
                await db.SaveChangesAsync(token);
                db.GridPages.Remove(rp);
            }

            for (int pIdx = 0; pIdx < incoming.GridPages.Count; pIdx++)
            {
                var inPage = incoming.GridPages[pIdx];
                inPage.SortOrder = pIdx;
                var exPage = existing.GridPages.FirstOrDefault(ep => ep.Id == inPage.Id);

                if (exPage is null)
                {
                    var newPage = new MappingGridPage
                    {
                        Id = inPage.Id == Guid.Empty ? Guid.NewGuid() : inPage.Id,
                        MappingId = existing.Id,
                        Name = inPage.Name.Trim(),
                        SortOrder = pIdx
                    };
                    db.GridPages.Add(newPage);
                    await db.SaveChangesAsync(token);

                    foreach (var fi in inPage.FunctoidInstances)
                    {
                        db.FunctoidInstances.Add(new MappingFunctoidInstance
                        {
                            Id = fi.Id == Guid.Empty ? Guid.NewGuid() : fi.Id,
                            GridPageId = newPage.Id,
                            FunctoidDefinitionId = fi.FunctoidDefinitionId,
                            X = fi.X,
                            Y = fi.Y,
                            Comment = fi.Comment,
                            LabelOverride = fi.LabelOverride,
                            ConfigValues = new Dictionary<string, string>(fi.ConfigValues, StringComparer.OrdinalIgnoreCase)
                        });
                    }
                    await db.SaveChangesAsync(token);

                    foreach (var ln in inPage.Links)
                    {
                        db.Links.Add(new MappingLink
                        {
                            Id = ln.Id == Guid.Empty ? Guid.NewGuid() : ln.Id,
                            GridPageId = newPage.Id,
                            SourcePropertyPath = ln.SourcePropertyPath,
                            SourceFunctoidInstanceId = ln.SourceFunctoidInstanceId,
                            TargetPropertyPath = ln.TargetPropertyPath,
                            TargetFunctoidInstanceId = ln.TargetFunctoidInstanceId,
                            TargetInputIndex = ln.TargetInputIndex,
                            Comment = ln.Comment
                        });
                    }
                    await db.SaveChangesAsync(token);
                    continue;
                }

                exPage.Name = inPage.Name.Trim();
                exPage.SortOrder = pIdx;

                var inLinkIds = inPage.Links.Select(l => l.Id).ToHashSet();
                var inFuncIds = inPage.FunctoidInstances.Select(f => f.Id).ToHashSet();

                // 1. Remove deleted links first (before removing functoid instances they might reference)
                var removedLinks = exPage.Links.Where(el => !inLinkIds.Contains(el.Id)).ToList();
                if (removedLinks.Count > 0)
                {
                    db.Links.RemoveRange(removedLinks);
                    await db.SaveChangesAsync(token);
                }

                // 2. Remove deleted functoid instances
                var removedFuncs = exPage.FunctoidInstances.Where(ef => !inFuncIds.Contains(ef.Id)).ToList();
                if (removedFuncs.Count > 0)
                {
                    db.FunctoidInstances.RemoveRange(removedFuncs);
                    await db.SaveChangesAsync(token);
                }

                // 3. Upsert functoid instances before adding new links that reference them
                foreach (var inFi in inPage.FunctoidInstances)
                {
                    var exFi = exPage.FunctoidInstances.FirstOrDefault(f => f.Id == inFi.Id);
                    if (exFi is null)
                    {
                        db.FunctoidInstances.Add(new MappingFunctoidInstance
                        {
                            Id = inFi.Id == Guid.Empty ? Guid.NewGuid() : inFi.Id,
                            GridPageId = exPage.Id,
                            FunctoidDefinitionId = inFi.FunctoidDefinitionId,
                            X = inFi.X,
                            Y = inFi.Y,
                            Comment = inFi.Comment,
                            LabelOverride = inFi.LabelOverride,
                            ConfigValues = new Dictionary<string, string>(inFi.ConfigValues, StringComparer.OrdinalIgnoreCase)
                        });
                    }
                    else
                    {
                        exFi.FunctoidDefinitionId = inFi.FunctoidDefinitionId;
                        exFi.X = inFi.X;
                        exFi.Y = inFi.Y;
                        exFi.Comment = inFi.Comment;
                        exFi.LabelOverride = inFi.LabelOverride;
                        exFi.ConfigValues = new Dictionary<string, string>(inFi.ConfigValues, StringComparer.OrdinalIgnoreCase);
                    }
                }
                await db.SaveChangesAsync(token);

                // 4. Upsert links
                foreach (var inLn in inPage.Links)
                {
                    var exLn = exPage.Links.FirstOrDefault(l => l.Id == inLn.Id);
                    if (exLn is null)
                    {
                        db.Links.Add(new MappingLink
                        {
                            Id = inLn.Id == Guid.Empty ? Guid.NewGuid() : inLn.Id,
                            GridPageId = exPage.Id,
                            SourcePropertyPath = inLn.SourcePropertyPath,
                            SourceFunctoidInstanceId = inLn.SourceFunctoidInstanceId,
                            TargetPropertyPath = inLn.TargetPropertyPath,
                            TargetFunctoidInstanceId = inLn.TargetFunctoidInstanceId,
                            TargetInputIndex = inLn.TargetInputIndex,
                            Comment = inLn.Comment
                        });
                    }
                    else
                    {
                        exLn.SourcePropertyPath = inLn.SourcePropertyPath;
                        exLn.SourceFunctoidInstanceId = inLn.SourceFunctoidInstanceId;
                        exLn.TargetPropertyPath = inLn.TargetPropertyPath;
                        exLn.TargetFunctoidInstanceId = inLn.TargetFunctoidInstanceId;
                        exLn.TargetInputIndex = inLn.TargetInputIndex;
                        exLn.Comment = inLn.Comment;
                    }
                }
                await db.SaveChangesAsync(token);
            }
        }, ct);
    }

    public async Task DeleteMappingAsync(Guid mappingId, CancellationToken ct = default)
    {
        await ExecuteInTransactionAsync(async (db, token) =>
        {
            var mapping = await db.Mappings
                .AsSplitQuery()
                .Include(m => m.GridPages)
                    .ThenInclude(p => p.FunctoidInstances)
                .Include(m => m.GridPages)
                    .ThenInclude(p => p.Links)
                .FirstOrDefaultAsync(m => m.Id == mappingId, token);

            if (mapping is null) return;

            foreach (var page in mapping.GridPages)
            {
                db.Links.RemoveRange(page.Links);
            }
            await db.SaveChangesAsync(token);

            foreach (var page in mapping.GridPages)
            {
                db.FunctoidInstances.RemoveRange(page.FunctoidInstances);
            }
            await db.SaveChangesAsync(token);

            db.GridPages.RemoveRange(mapping.GridPages);
            db.Mappings.Remove(mapping);
            await db.SaveChangesAsync(token);
        }, ct);
    }

    // ==================== PORTABLE BUNDLE EXPORT / IMPORT ====================

    public async Task<MapDocBundle> ExportBundleAsync(CancellationToken ct = default)
    {
        var types = await GetTypesAsync(ct);
        var functoids = (await GetFunctoidsAsync(ct)).Where(f => !f.IsPreset).ToList();
        var mappings = await GetMappingsAsync(ct);

        // Detach navigation properties on exported mappings so JSON stays concise & normalized
        foreach (var m in mappings)
        {
            m.SourceType = null;
            m.TargetType = null;
            foreach (var p in m.GridPages)
            {
                foreach (var fi in p.FunctoidInstances)
                {
                    fi.FunctoidDefinition = null;
                }
            }
        }

        return new MapDocBundle
        {
            ExportedAtUtc = DateTime.UtcNow,
            Types = types,
            CustomFunctoids = functoids,
            Mappings = mappings
        };
    }

    public async Task<(int ImportedTypes, int ImportedFunctoids, int ImportedMappings)> ImportBundleAsync(
        MapDocBundle bundle,
        CancellationToken ct = default)
    {
        // Snapshot nested children outside the retrying transaction so retries see identical inputs
        var typeSnapshots = bundle.Types.Select(t =>
        {
            var props = t.Properties.ToList();
            t.Properties = [];
            return (Type: t, Properties: props);
        }).ToList();

        var mappingSnapshots = bundle.Mappings.Select(m =>
        {
            m.SourceType = null;
            m.TargetType = null;
            var pages = m.GridPages.Select(page =>
            {
                var funcs = page.FunctoidInstances.ToList();
                var links = page.Links.ToList();
                page.FunctoidInstances = [];
                page.Links = [];
                return (Page: page, Functoids: funcs, Links: links);
            }).ToList();
            m.GridPages = [];
            return (Mapping: m, Pages: pages);
        }).ToList();

        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var existingTypeIds = (await db.Types.Select(t => t.Id).ToListAsync(token)).ToHashSet();
            var existingFunctoidIds = (await db.Functoids.Select(f => f.Id).ToListAsync(token)).ToHashSet();
            var existingMappingIds = (await db.Mappings.Select(m => m.Id).ToListAsync(token)).ToHashSet();

            int addedTypes = 0, addedFunctoids = 0, addedMappings = 0;
            var deferredProps = new List<PropertyDefinition>();

            foreach (var (t, props) in typeSnapshots.Where(x => !existingTypeIds.Contains(x.Type.Id)))
            {
                db.Types.Add(t);
                addedTypes++;

                foreach (var p in props)
                {
                    p.OwnerTypeId = t.Id;
                    p.SyncReferencedType();
                    deferredProps.Add(p);
                }
            }
            await db.SaveChangesAsync(token);

            if (deferredProps.Count > 0)
            {
                db.Properties.AddRange(deferredProps);
                await db.SaveChangesAsync(token);
            }

            foreach (var cf in bundle.CustomFunctoids.Where(f => !existingFunctoidIds.Contains(f.Id)))
            {
                cf.IsPreset = false;
                cf.PresetKey = null;
                db.Functoids.Add(cf);
                addedFunctoids++;
            }
            await db.SaveChangesAsync(token);

            foreach (var (m, pages) in mappingSnapshots.Where(x => !existingMappingIds.Contains(x.Mapping.Id)))
            {
                db.Mappings.Add(m);
                await db.SaveChangesAsync(token);

                foreach (var (page, funcs, links) in pages)
                {
                    page.MappingId = m.Id;
                    db.GridPages.Add(page);
                    await db.SaveChangesAsync(token);

                    foreach (var fi in funcs)
                    {
                        fi.GridPageId = page.Id;
                        fi.FunctoidDefinition = null;
                        db.FunctoidInstances.Add(fi);
                    }
                    await db.SaveChangesAsync(token);

                    foreach (var ln in links)
                    {
                        ln.GridPageId = page.Id;
                        db.Links.Add(ln);
                    }
                    await db.SaveChangesAsync(token);
                }

                addedMappings++;
            }

            return (addedTypes, addedFunctoids, addedMappings);
        }, ct);
    }
}
