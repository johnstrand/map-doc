using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using MapDoc.Core.ImportExport;
using MapDoc.Core.Models;
using MapDoc.Core.Presets;
using MapDoc.Core.Validation;
using MapDoc.Data;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.Sqlite;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MapDoc.Tests;

public sealed class UxAndEnumConstantTests
{
    [Fact]
    public void DotNetAssemblyTypeImporter_MergeAndRemoveUploadedFiles_HandlesIncrementalDropsCaseInsensitively()
    {
        var existing = new List<DotNetUploadedFile>
        {
            new("Contracts.dll", [1, 2, 3]),
            new("Contracts.xml", [4, 5])
        };

        var incoming = new List<DotNetUploadedFile>
        {
            new("contracts.DLL", [9, 9, 9]),
            new("Shared.dll", [7, 8])
        };

        var merged = DotNetAssemblyTypeImporter.MergeUploadedFiles(existing, incoming);
        Assert.Equal(3, merged.Count);
        Assert.Equal([9, 9, 9], merged[0].Content);
        Assert.Equal("contracts.DLL", merged[0].FileName);
        Assert.Equal("Contracts.xml", merged[1].FileName);
        Assert.Equal("Shared.dll", merged[2].FileName);

        var afterRemove = DotNetAssemblyTypeImporter.RemoveUploadedFile(merged, "CONTRACTS.XML");
        Assert.Equal(2, afterRemove.Count);
        Assert.DoesNotContain(afterRemove, f => string.Equals(f.FileName, "Contracts.xml", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NamespaceBulkRenamer_PrefixAndExactModes_HandlesSubNamespacesStrippingAndCollisions()
    {
        var existingCollision = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Object,
            Namespace = "Orders",
            Name = "SalesOrder"
        };
        var candidateOrder = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Object,
            Namespace = "Contoso.Contracts.V2",
            Name = "SalesOrder"
        };
        var candidateAddress = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Object,
            Namespace = "Contoso.Contracts.V2.Shipping",
            Name = "Address"
        };
        var candidateStatus = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Namespace = "Contoso.Contracts.V2",
            Name = "OrderStatus"
        };
        var types = new List<TypeDefinition> { existingCollision, candidateOrder, candidateAddress, candidateStatus };

        // 1. Prefix rename hits collision on Orders.SalesOrder unless skipColliding is enabled
        var blockedPlan = NamespaceBulkRenamer.BuildPlan(
            types,
            [],
            sourceNamespace: "Contoso.Contracts.V2",
            targetNamespace: "Orders",
            mode: NamespaceMatchMode.Prefix,
            includeMappings: false,
            selectedKeys: null,
            skipColliding: false);

        Assert.Equal(3, blockedPlan.Candidates.Count);
        Assert.Equal(1, blockedPlan.ActiveCollisionCount);
        Assert.False(blockedPlan.CanApply);

        var shipping = Assert.Single(blockedPlan.Candidates, c => c.Name == "Address");
        Assert.Equal("Orders.Shipping", shipping.NewNamespace);
        Assert.False(shipping.HasCollision);

        var skippedPlan = NamespaceBulkRenamer.BuildPlan(
            types,
            [],
            sourceNamespace: "Contoso.Contracts.V2",
            targetNamespace: "Orders",
            mode: NamespaceMatchMode.Prefix,
            includeMappings: false,
            selectedKeys: null,
            skipColliding: true);

        Assert.True(skippedPlan.CanApply);
        Assert.Equal(0, skippedPlan.ActiveCollisionCount);
        Assert.Equal(1, skippedPlan.SkippedCollisionCount);
        Assert.Equal(2, skippedPlan.TypesToRename.Count);

        // 2. Stripping prefix to empty leaves sub-namespaces intact and moves exact root match to ""
        var stripPlan = NamespaceBulkRenamer.BuildPlan(
            [candidateOrder, candidateAddress],
            [],
            sourceNamespace: "Contoso.Contracts.V2",
            targetNamespace: string.Empty,
            mode: NamespaceMatchMode.Prefix,
            includeMappings: false);

        Assert.True(stripPlan.CanApply);
        Assert.Contains(stripPlan.Candidates, c => c.Name == "SalesOrder" && c.NewNamespace == string.Empty);
        Assert.Contains(stripPlan.Candidates, c => c.Name == "Address" && c.NewNamespace == "Shipping");

        // 3. Exact mode only touches exact Contoso.Contracts.V2 items, not .Shipping
        var exactPlan = NamespaceBulkRenamer.BuildPlan(
            [candidateOrder, candidateAddress],
            [],
            sourceNamespace: "Contoso.Contracts.V2",
            targetNamespace: "Core",
            mode: NamespaceMatchMode.Exact,
            includeMappings: false);

        var exactOnly = Assert.Single(exactPlan.Candidates);
        Assert.Equal("SalesOrder", exactOnly.Name);
        Assert.Equal("Core", exactOnly.NewNamespace);
    }

    [Fact]
    public async Task CatalogService_BulkRenameNamespacesAsync_UpdatesTypesEnumsAndMappingsWithoutBreakingGuids()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);
        var catalog = new CatalogService(factory);

        var crmEnum = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Namespace = "CRM",
            Name = "AccountTier",
            EnumMembers = [new EnumMemberDefinition { Name = "Standard", Value = 0 }]
        });

        var beforeTypes = await catalog.GetTypesAsync();
        var crmOrder = beforeTypes.First(t => t.Namespace == "CRM" && t.Name == "SalesOrder");
        var erpInvoice = beforeTypes.First(t => t.Namespace == "ERP" && t.Name == "SalesInvoice");
        var subMapping = await catalog.CreateMappingAsync("SubOrderMap", "CRM.Workflows", "", crmOrder.Id, erpInvoice.Id);

        var beforeMappings = await catalog.GetMappingsAsync();
        var origCrmIds = beforeTypes.Where(t => t.Namespace == "CRM").Select(t => t.Id).ToHashSet();
        Assert.NotEmpty(origCrmIds);

        var plan = NamespaceBulkRenamer.BuildPlan(
            beforeTypes,
            beforeMappings,
            sourceNamespace: "CRM",
            targetNamespace: "Commerce.CRM",
            mode: NamespaceMatchMode.Prefix,
            includeMappings: true);

        Assert.True(plan.CanApply);
        await catalog.BulkRenameNamespacesAsync(plan.TypesToRename, plan.MappingsToRename);

        var afterTypes = await catalog.GetTypesAsync();
        var afterMappings = await catalog.GetMappingsAsync();
        foreach (var id in origCrmIds)
        {
            var renamed = Assert.Single(afterTypes, t => t.Id == id);
            Assert.Equal("Commerce.CRM", renamed.Namespace);
        }

        var reloadedEnum = Assert.Single(afterTypes, t => t.Id == crmEnum.Id);
        Assert.Equal("Commerce.CRM", reloadedEnum.Namespace);

        var renamedSubMap = Assert.Single(afterMappings, m => m.Id == subMapping.Id);
        Assert.Equal("Commerce.CRM.Workflows", renamedSubMap.Namespace);

        var typeDict = await catalog.GetTypeCatalogDictionaryAsync();
        var fnDict = await catalog.GetFunctoidCatalogDictionaryAsync();
        var demoMapping = afterMappings.First(m => m.Namespace == "OrderToCash");
        var fullDemo = (await catalog.GetMappingByIdAsync(demoMapping.Id))!;
        var report = MappingValidator.Validate(fullDemo, typeDict, fnDict);
        Assert.Equal(0, report.ErrorCount);
    }

    [Fact]
    public void DotNetAssemblyTypeImporter_NamespacePrefixReplace_PreservesSubNamespaceHierarchy()
    {
        const string source = """
            namespace Acme.Legacy.Common
            {
                public enum OrderState
                {
                    Pending = 0,
                    Shipped = 1
                }
            }

            namespace Acme.Legacy.Orders
            {
                public class SalesOrder
                {
                    public string OrderNumber { get; set; } = string.Empty;
                    public Acme.Legacy.Common.OrderState State { get; set; }
                }
            }
            """;

        var (dllBytes, xmlBytes) = CompileToBytes("Acme.Legacy.Contracts", source);
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace(
        [
            new DotNetUploadedFile("Acme.Legacy.Contracts.dll", dllBytes),
            new DotNetUploadedFile("Acme.Legacy.Contracts.xml", xmlBytes)
        ]);
        Assert.True(workspace.Success, workspace.ErrorMessage);

        var discoverable = workspace.GetDiscoverableTypes(new DotNetImportOptions());
        var orderKey = Assert.Single(discoverable, t => t.Name == "SalesOrder").Key;

        var replaced = workspace.ResolveSelection([orderKey], new DotNetImportOptions
        {
            NamespacePrefixFrom = "Acme.Legacy",
            NamespacePrefixTo = "Modern"
        });
        Assert.True(replaced.Success, replaced.ErrorMessage);

        var orderType = Assert.Single(replaced.TypesToCreate, t => t.Name == "SalesOrder");
        var stateEnum = Assert.Single(replaced.TypesToCreate, t => t.Name == "OrderState");
        Assert.Equal("Modern.Orders", orderType.Namespace);
        Assert.Equal("Modern.Common", stateEnum.Namespace);
        var stateProp = Assert.Single(orderType.Properties, p => p.Name == "State");
        Assert.Equal(stateEnum.Id, stateProp.Type.EnumTypeId);

        var stripped = workspace.ResolveSelection([orderKey], new DotNetImportOptions
        {
            NamespacePrefixFrom = "Acme.Legacy",
            NamespacePrefixTo = string.Empty
        });
        Assert.Equal("Orders", Assert.Single(stripped.TypesToCreate, t => t.Name == "SalesOrder").Namespace);
        Assert.Equal("Common", Assert.Single(stripped.TypesToCreate, t => t.Name == "OrderState").Namespace);
    }

    [Fact]
    public void NamespaceFormatter_Abbreviate_CompactsLeadingSegmentsAndPreservesTrailingSegments()
    {
        Assert.Equal(string.Empty, NamespaceFormatter.Abbreviate(null));
        Assert.Equal("Orders.V1", NamespaceFormatter.Abbreviate("Orders.V1", 28));

        var abbreviated = NamespaceFormatter.Abbreviate("Contoso.Enterprise.Integration.OrderManagement.Orders", 30);
        Assert.True(abbreviated.Length <= 30);
        Assert.Equal("C.E.I.OrderManagement.Orders", abbreviated);

        var narrow = NamespaceFormatter.Abbreviate("VeryLongSingleSegmentNamespace", 12);
        Assert.Equal(12, narrow.Length);
        Assert.EndsWith("…", narrow);

        Assert.Equal(
            "C.E.I.Orders.SalesOrder",
            NamespaceFormatter.FormatQualifiedAbbreviated("Contoso.Enterprise.Integration.Orders", "SalesOrder", 14));
    }

    [Fact]
    public void DirtyStateComparer_TracksEditsAndReversions_AcrossTypesEnumsFunctoidsAndMappingSettings()
    {
        var typeId = Guid.NewGuid();
        var propId = Guid.NewGuid();
        var cleanType = new TypeDefinition
        {
            Id = typeId,
            Kind = TypeDefinitionKind.Object,
            Name = "Order",
            Namespace = "Sales",
            Properties =
            [
                new PropertyDefinition { Id = propId, OwnerTypeId = typeId, Name = "id", Type = TypeDescriptor.ScalarString() }
            ]
        };
        var draftType = new TypeDefinition
        {
            Id = typeId,
            Kind = TypeDefinitionKind.Object,
            Name = "Order",
            Namespace = "Sales",
            Properties =
            [
                new PropertyDefinition { Id = propId, OwnerTypeId = typeId, Name = "id", Type = TypeDescriptor.ScalarString() }
            ]
        };

        Assert.True(DirtyStateComparer.AreTypesEqual(cleanType, draftType));
        draftType.Properties[0].Name = "orderId";
        Assert.False(DirtyStateComparer.AreTypesEqual(cleanType, draftType));
        draftType.Properties[0].Name = " id ";
        Assert.True(DirtyStateComparer.AreTypesEqual(cleanType, draftType));

        var cleanFn = new FunctoidDefinition
        {
            Id = Guid.NewGuid(),
            Name = "CustomFn",
            Symbol = "fx",
            OutputType = PortTypeSpec.Of(TypeDescriptor.ScalarString()),
            Inputs = [new FunctoidInputSpec { Index = 0, Name = "x", TypeSpec = PortTypeSpec.AnyScalar() }]
        };
        var draftFn = new FunctoidDefinition
        {
            Id = cleanFn.Id,
            Name = cleanFn.Name,
            Symbol = cleanFn.Symbol,
            OutputType = cleanFn.OutputType.Clone(),
            Inputs = [cleanFn.Inputs[0].Clone()]
        };
        Assert.True(DirtyStateComparer.AreFunctoidsEqual(cleanFn, draftFn));
        draftFn.Symbol = "CF";
        Assert.False(DirtyStateComparer.AreFunctoidsEqual(cleanFn, draftFn));
        draftFn.Symbol = "";
        Assert.True(DirtyStateComparer.AreFunctoidsEqual(cleanFn, draftFn));

        var mapping = new MappingDefinition
        {
            Id = Guid.NewGuid(),
            Name = "M1",
            Namespace = "NS",
            SourceTypeId = Guid.NewGuid(),
            TargetTypeId = Guid.NewGuid()
        };
        var settingsDraft = MappingSettingsDraft.FromMapping(mapping);
        Assert.True(DirtyStateComparer.AreMappingSettingsEqual(settingsDraft, mapping));
        settingsDraft.Name = "M2";
        Assert.False(DirtyStateComparer.AreMappingSettingsEqual(settingsDraft, mapping));
        settingsDraft.Name = "M1";
        Assert.True(DirtyStateComparer.AreMappingSettingsEqual(settingsDraft, mapping));
    }

    [Fact]
    public void MappingValidator_ConstantFunctoidWithEnum_ValidatesStandardAndFlagsEnums_AndErrorsOnInvalidMember()
    {
        var constDef = PresetFunctoids.All.Single(f => f.PresetKey == "preset.constant");
        var statusEnum = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Name = "OrderStatus",
            Namespace = "Orders",
            EnumMembers =
            [
                new EnumMemberDefinition { Name = "Pending", Value = 0 },
                new EnumMemberDefinition { Name = "Approved", Value = 1 }
            ]
        };
        var flagsEnum = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            IsFlagsEnum = true,
            Name = "DeliveryFlags",
            Namespace = "Orders",
            EnumMembers =
            [
                new EnumMemberDefinition { Name = "None", Value = 0 },
                new EnumMemberDefinition { Name = "Fragile", Value = 1 },
                new EnumMemberDefinition { Name = "Priority", Value = 2 }
            ]
        };
        var srcType = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Src",
            Properties = [new PropertyDefinition { Id = Guid.NewGuid(), Name = "id", Type = TypeDescriptor.ScalarString() }]
        };
        var statusPropId = Guid.NewGuid();
        var flagsPropId = Guid.NewGuid();
        var tgtType = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Tgt",
            Properties =
            [
                new PropertyDefinition { Id = statusPropId, Name = "Status", Type = TypeDescriptor.EnumOf(statusEnum.Id) },
                new PropertyDefinition { Id = flagsPropId, Name = "Flags", Type = TypeDescriptor.EnumOf(flagsEnum.Id) }
            ]
        };

        var typeCatalog = new Dictionary<Guid, TypeDefinition>
        {
            [statusEnum.Id] = statusEnum,
            [flagsEnum.Id] = flagsEnum,
            [srcType.Id] = srcType,
            [tgtType.Id] = tgtType
        };
        var funcCatalog = PresetFunctoids.All.ToDictionary(f => f.Id);

        var page = new MappingGridPage { Id = Guid.NewGuid(), Name = "Main" };
        var stdConst = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            FunctoidDefinitionId = constDef.Id,
            ConfigValues = new(StringComparer.OrdinalIgnoreCase)
            {
                [ConstantFunctoidHelper.KeyType] = "enum",
                [ConstantFunctoidHelper.KeyEnumTypeId] = statusEnum.Id.ToString("D"),
                [ConstantFunctoidHelper.KeyValue] = "Approved"
            }
        };
        var flagsConst = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            FunctoidDefinitionId = constDef.Id,
            ConfigValues = new(StringComparer.OrdinalIgnoreCase)
            {
                [ConstantFunctoidHelper.KeyType] = "enum",
                [ConstantFunctoidHelper.KeyEnumTypeId] = flagsEnum.Id.ToString("D"),
                [ConstantFunctoidHelper.KeyValue] = "Fragile, Priority"
            }
        };
        page.FunctoidInstances.AddRange([stdConst, flagsConst]);
        page.Links.AddRange([
            new MappingLink { Id = Guid.NewGuid(), GridPageId = page.Id, SourceFunctoidInstanceId = stdConst.Id, TargetPropertyPath = statusPropId.ToString("D") },
            new MappingLink { Id = Guid.NewGuid(), GridPageId = page.Id, SourceFunctoidInstanceId = flagsConst.Id, TargetPropertyPath = flagsPropId.ToString("D") }
        ]);

        var mapping = new MappingDefinition
        {
            Id = Guid.NewGuid(),
            Name = "EnumConstMap",
            SourceTypeId = srcType.Id,
            TargetTypeId = tgtType.Id,
            GridPages = [page]
        };

        var validReport = MappingValidator.Validate(mapping, typeCatalog, funcCatalog);
        Assert.Equal(0, validReport.ErrorCount);
        Assert.Equal(0, validReport.WarningCount);

        // Removing/renaming enum member triggers ValidationSeverity.Error + InvalidEnumConstantValue
        stdConst.ConfigValues[ConstantFunctoidHelper.KeyValue] = "RenamedOrDeletedMember";
        var badMemberReport = MappingValidator.Validate(mapping, typeCatalog, funcCatalog);
        Assert.Contains(badMemberReport.Diagnostics, d =>
            d.Severity == ValidationSeverity.Error &&
            d.Code == ValidationCode.InvalidEnumConstantValue &&
            d.FunctoidInstanceId == stdConst.Id);
        Assert.Equal(ValidationSeverity.Error, badMemberReport.GetLinkSeverity(page.Links[0].Id));

        // Deleting referenced enum type triggers ValidationSeverity.Error + InvalidEnumConstantValue
        typeCatalog.Remove(flagsEnum.Id);
        var missingEnumReport = MappingValidator.Validate(mapping, typeCatalog, funcCatalog);
        Assert.Contains(missingEnumReport.Diagnostics, d =>
            d.Severity == ValidationSeverity.Error &&
            d.Code == ValidationCode.InvalidEnumConstantValue &&
            d.FunctoidInstanceId == flagsConst.Id);
    }

    [Fact]
    public async Task CatalogService_DeleteTypeAsync_BlocksDeletingEnumReferencedByConstantFunctoid()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);
        var catalog = new CatalogService(factory);

        var constDef = (await catalog.GetFunctoidsAsync()).Single(f => f.PresetKey == "preset.constant");
        var standaloneEnum = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Name = "CurrencyKind",
            Namespace = "Finance",
            EnumMembers = [new EnumMemberDefinition { Name = "USD", Value = 0 }]
        });
        var srcType = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "SrcOrder",
            Properties = [new PropertyDefinition { Id = Guid.NewGuid(), Name = "id", Type = TypeDescriptor.ScalarString() }]
        });
        var tgtCurrencyPropId = Guid.NewGuid();
        var tgtType = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "TgtInvoice",
            Properties = [new PropertyDefinition { Id = tgtCurrencyPropId, Name = "currency", Type = TypeDescriptor.ScalarString() }]
        });

        var mapping = await catalog.CreateMappingAsync("OrderToInvoice", "Finance", "", srcType.Id, tgtType.Id);
        var loaded = (await catalog.GetMappingByIdAsync(mapping.Id))!;
        var page = loaded.GridPages[0];
        var constInst = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            FunctoidDefinitionId = constDef.Id,
            ConfigValues = new(StringComparer.OrdinalIgnoreCase)
            {
                [ConstantFunctoidHelper.KeyType] = "enum",
                [ConstantFunctoidHelper.KeyEnumTypeId] = standaloneEnum.Id.ToString("D"),
                [ConstantFunctoidHelper.KeyValue] = "USD"
            }
        };
        page.FunctoidInstances.Add(constInst);
        page.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            SourceFunctoidInstanceId = constInst.Id,
            TargetPropertyPath = tgtCurrencyPropId.ToString("D")
        });
        await catalog.SaveMappingGraphAsync(loaded);

        var (deletedWhileReferenced, reasons) = await catalog.DeleteTypeAsync(standaloneEnum.Id);
        Assert.False(deletedWhileReferenced);
        Assert.Contains(reasons, r => r.Contains("Constant", StringComparison.Ordinal) && r.Contains("OrderToInvoice", StringComparison.Ordinal));

        // Clearing the functoid unblocks enum deletion
        loaded.GridPages[0].Links.Clear();
        loaded.GridPages[0].FunctoidInstances.Clear();
        await catalog.SaveMappingGraphAsync(loaded);

        var (deletedAfterClear, _) = await catalog.DeleteTypeAsync(standaloneEnum.Id);
        Assert.True(deletedAfterClear);
    }

    [Fact]
    public async Task ConstantFunctoidWithEnum_RoundTripsAcrossExcelAndMarkdownHtmlExports()
    {
        await using var conn1 = new SqliteConnection("DataSource=:memory:");
        await conn1.OpenAsync();
        var factory1 = new TestDbContextFactory(conn1);
        await DatabaseInitializer.InitializeAsync(factory1, autoMigrate: true, seedDemoData: false);
        var catalog1 = new CatalogService(factory1);

        var statusEnum = await catalog1.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Name = "OrderStatus",
            Namespace = "OrderToCash",
            EnumMembers =
            [
                new EnumMemberDefinition { Name = "Draft", Value = 0 },
                new EnumMemberDefinition { Name = "Approved", Value = 1 }
            ]
        });
        var flagsEnum = await catalog1.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            IsFlagsEnum = true,
            Name = "DeliveryFlags",
            Namespace = "OrderToCash",
            EnumMembers =
            [
                new EnumMemberDefinition { Name = "None", Value = 0 },
                new EnumMemberDefinition { Name = "Fragile", Value = 1 },
                new EnumMemberDefinition { Name = "Priority", Value = 2 }
            ]
        });
        var srcType = await catalog1.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Namespace = "OrderToCash",
            Name = "OrderInput",
            Properties = [new PropertyDefinition { Id = Guid.NewGuid(), Name = "id", Type = TypeDescriptor.ScalarString() }]
        });
        var tgtStatusPropId = Guid.NewGuid();
        var tgtFlagsPropId = Guid.NewGuid();
        var tgtType = await catalog1.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Namespace = "OrderToCash",
            Name = "OrderOutput",
            Properties =
            [
                new PropertyDefinition { Id = tgtStatusPropId, Name = "Status", Type = TypeDescriptor.EnumOf(statusEnum.Id) },
                new PropertyDefinition { Id = tgtFlagsPropId, Name = "Flags", Type = TypeDescriptor.EnumOf(flagsEnum.Id) }
            ]
        });

        var funcDict1 = await catalog1.GetFunctoidCatalogDictionaryAsync();
        var constDef = funcDict1.Values.Single(f => f.PresetKey == "preset.constant");
        var createdMap = await catalog1.CreateMappingAsync("OrderEnumMap", "OrderToCash", "", srcType.Id, tgtType.Id);
        var fullMap1 = (await catalog1.GetMappingByIdAsync(createdMap.Id))!;
        var page1 = fullMap1.GridPages[0];

        var stdConst = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page1.Id,
            FunctoidDefinitionId = constDef.Id,
            ConfigValues = new(StringComparer.OrdinalIgnoreCase)
            {
                [ConstantFunctoidHelper.KeyType] = "enum",
                [ConstantFunctoidHelper.KeyEnumTypeId] = statusEnum.Id.ToString("D"),
                [ConstantFunctoidHelper.KeyValue] = "Approved"
            }
        };
        var flagsConst = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page1.Id,
            FunctoidDefinitionId = constDef.Id,
            ConfigValues = new(StringComparer.OrdinalIgnoreCase)
            {
                [ConstantFunctoidHelper.KeyType] = "enum",
                [ConstantFunctoidHelper.KeyEnumTypeId] = flagsEnum.Id.ToString("D"),
                [ConstantFunctoidHelper.KeyValue] = "Fragile, Priority"
            }
        };
        page1.FunctoidInstances.AddRange([stdConst, flagsConst]);
        page1.Links.AddRange([
            new MappingLink { Id = Guid.NewGuid(), GridPageId = page1.Id, SourceFunctoidInstanceId = stdConst.Id, TargetPropertyPath = tgtStatusPropId.ToString("D") },
            new MappingLink { Id = Guid.NewGuid(), GridPageId = page1.Id, SourceFunctoidInstanceId = flagsConst.Id, TargetPropertyPath = tgtFlagsPropId.ToString("D") }
        ]);
        await catalog1.SaveMappingGraphAsync(fullMap1);

        var reloadedMap1 = (await catalog1.GetMappingByIdAsync(fullMap1.Id))!;
        var typesDict1 = await catalog1.GetTypeCatalogDictionaryAsync();

        // 1. Markdown & HTML export formatting + Enum Catalog
        var md = MappingSpecExporter.ExportMarkdown(reloadedMap1, typesDict1, funcDict1);
        var html = MappingSpecExporter.ExportHtml(reloadedMap1, typesDict1, funcDict1);
        Assert.Contains("Constant(OrderToCash.OrderStatus.Approved)", md, StringComparison.Ordinal);
        Assert.Contains("Constant(OrderToCash.DeliveryFlags.Fragile, Priority)", html, StringComparison.Ordinal);
        Assert.Contains("OrderStatus", md, StringComparison.Ordinal);
        Assert.Contains("DeliveryFlags", html, StringComparison.Ordinal);

        // 2. Single-mapping Excel export passes OpenXmlValidator & lossless round-trip remaps enumTypeId cleanly
        var xlsxBytes = ExcelCatalogExporter.ExportMapping(reloadedMap1, typesDict1, funcDict1);
        using (var ms = new MemoryStream(xlsxBytes))
        using (var doc = SpreadsheetDocument.Open(ms, isEditable: false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(doc).ToList();
            Assert.Empty(errors);
        }

        await using var conn2 = new SqliteConnection("DataSource=:memory:");
        await conn2.OpenAsync();
        var factory2 = new TestDbContextFactory(conn2);
        await DatabaseInitializer.InitializeAsync(factory2, autoMigrate: true, seedDemoData: false);
        var catalog2 = new CatalogService(factory2);

        var parsedLossless = ExcelCatalogImporter.ParseWorkbook(xlsxBytes, "enum-map.xlsx");
        Assert.True(parsedLossless.Success, parsedLossless.ErrorMessage);
        var resLossless = ExcelCatalogImporter.ResolveImport(parsedLossless, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = true,
            ExistingCatalogTypes = await catalog2.GetTypesAsync(),
            ExistingFunctoids = await catalog2.GetFunctoidsAsync(),
            ExistingMappings = await catalog2.GetMappingsAsync()
        });
        Assert.True(resLossless.Success, resLossless.ErrorMessage);

        await catalog2.SaveExcelImportAsync(
            resLossless.TypesToCreate,
            resLossless.TypesToUpdate,
            resLossless.CustomFunctoidsToCreate,
            resLossless.MappingsToCreate,
            resLossless.MappingsToUpdate);

        var typesDict2 = await catalog2.GetTypeCatalogDictionaryAsync();
        var funcDict2 = await catalog2.GetFunctoidCatalogDictionaryAsync();
        var importedMap2 = (await catalog2.GetMappingByIdAsync((await catalog2.GetMappingsAsync())[0].Id))!;
        var report2 = MappingValidator.Validate(importedMap2, typesDict2, funcDict2);
        Assert.Equal(0, report2.ErrorCount);
        Assert.Equal(0, report2.WarningCount);

        // 3. Hand-authored / visible-sheet Excel expressions: Constant(OrderStatus.Approved) and Constant(value="Fragile, Priority", type="enum:OrderToCash.DeliveryFlags")
        var handWorkbook = BuildWorkbook(
            enumRows:
            [
                ["Namespace", "Enum Name", "IsFlags", "Enum Description", "Tags", "Member Name", "Numeric Value", "Member Description"],
                ["OrderToCash", "OrderStatus", "No", "", "", "Approved", "1", ""],
                ["OrderToCash", "DeliveryFlags", "Yes", "", "", "Fragile", "1", ""],
                ["OrderToCash", "DeliveryFlags", "Yes", "", "", "Priority", "2", ""]
            ],
            mappingRows:
            [
                ["Mapping Namespace", "Mapping Name", "Grid Page", "Source Path(s)", "Transformation / Expression", "Target Path", "Target Type", "Comments"],
                ["OrderToCash", "VisibleEnumMap", "Main", "(generator)", "Constant(OrderStatus.Approved)", "Status", "enum:OrderToCash.OrderStatus", "Shorthand"],
                ["OrderToCash", "VisibleEnumMap", "Main", "(generator)", "Constant(value=\"Fragile, Priority\", type=\"enum:OrderToCash.DeliveryFlags\")", "Flags", "enum:OrderToCash.DeliveryFlags", "Explicit"]
            ]);

        await using var conn3 = new SqliteConnection("DataSource=:memory:");
        await conn3.OpenAsync();
        var factory3 = new TestDbContextFactory(conn3);
        await DatabaseInitializer.InitializeAsync(factory3, autoMigrate: true, seedDemoData: false);
        var catalog3 = new CatalogService(factory3);

        var parsedHand = ExcelCatalogImporter.ParseWorkbook(handWorkbook, "hand-enum.xlsx");
        Assert.True(parsedHand.Success, parsedHand.ErrorMessage);
        var resHand = ExcelCatalogImporter.ResolveImport(parsedHand, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = true,
            ExistingCatalogTypes = await catalog3.GetTypesAsync(),
            ExistingFunctoids = await catalog3.GetFunctoidsAsync(),
            ExistingMappings = await catalog3.GetMappingsAsync()
        });
        Assert.True(resHand.Success, resHand.ErrorMessage);

        await catalog3.SaveExcelImportAsync(
            resHand.TypesToCreate,
            resHand.TypesToUpdate,
            resHand.CustomFunctoidsToCreate,
            resHand.MappingsToCreate,
            resHand.MappingsToUpdate);

        var typesDict3 = await catalog3.GetTypeCatalogDictionaryAsync();
        var funcDict3 = await catalog3.GetFunctoidCatalogDictionaryAsync();
        var importedHandMap = (await catalog3.GetMappingByIdAsync((await catalog3.GetMappingsAsync())[0].Id))!;
        var reportHand = MappingValidator.Validate(importedHandMap, typesDict3, funcDict3);
        Assert.Equal(0, reportHand.ErrorCount);
        Assert.Equal(0, reportHand.WarningCount);
    }

    private static (byte[] DllBytes, byte[] XmlDocBytes) CompileToBytes(string assemblyName, string sourceCode)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        var references = new List<MetadataReference>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (File.Exists(path) && seenPaths.Add(path))
                {
                    references.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var peStream = new MemoryStream();
        using var xmlStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream, xmlDocumentationStream: xmlStream);
        if (!emitResult.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitResult.Diagnostics));
        }

        return (peStream.ToArray(), xmlStream.ToArray());
    }

    private static byte[] BuildWorkbook(IReadOnlyList<string[]> enumRows, IReadOnlyList<string[]> mappingRows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new Workbook();
            var sheets = wbPart.Workbook.AppendChild(new Sheets());

            AppendSheet(wbPart, sheets, 1, "Enums", enumRows);
            AppendSheet(wbPart, sheets, 2, "Mappings", mappingRows);
            wbPart.Workbook.Save();
        }
        return ms.ToArray();
    }

    private static void AppendSheet(WorkbookPart wbPart, Sheets sheets, uint sheetId, string name, IReadOnlyList<string[]> rows)
    {
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sheetData = new SheetData();
        for (int r = 0; r < rows.Count; r++)
        {
            uint rowIdx = (uint)(r + 1);
            var row = new Row { RowIndex = rowIdx };
            var cols = rows[r];
            for (int c = 0; c < cols.Length; c++)
            {
                if (string.IsNullOrEmpty(cols[c])) continue;
                row.AppendChild(new Cell
                {
                    CellReference = $"{(char)('A' + c)}{rowIdx}",
                    DataType = CellValues.InlineString,
                    InlineString = new InlineString(new Text(cols[c]))
                });
            }
            sheetData.AppendChild(row);
        }

        wsPart.Worksheet = new Worksheet(sheetData);
        wsPart.Worksheet.Save();
        sheets.AppendChild(new Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = sheetId, Name = name });
    }

    private sealed class TestDbContextFactory(SqliteConnection connection) : IDbContextFactory<MapDocDbContext>
    {
        public MapDocDbContext CreateDbContext()
        {
            var opts = new DbContextOptionsBuilder<MapDocDbContext>()
                .UseSqlite(connection, b =>
                {
                    b.MigrationsAssembly(typeof(SqliteMigrationsMarker).Assembly.FullName);
                    b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                })
                .Options;
            return new MapDocDbContext(opts);
        }
    }
}
