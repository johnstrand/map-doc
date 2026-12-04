using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using MapDoc.Core.ImportExport;
using MapDoc.Core.Models;
using MapDoc.Core.Validation;
using MapDoc.Data;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MapDoc.Tests;

public sealed class ExcelImportExportTests
{
    [Fact]
    public async Task OpenXmlValidator_AllExportScopesAndTemplate_HaveZeroSchemaErrors()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);

        var catalog = new CatalogService(factory);
        var bundle = await catalog.ExportBundleAsync();
        var types = await catalog.GetTypeCatalogDictionaryAsync();
        var functoids = await catalog.GetFunctoidCatalogDictionaryAsync();

        Assert.NotEmpty(bundle.Mappings);
        var demoMapping = bundle.Mappings[0];
        var selectedType = Assert.Single(bundle.Types, t => t.Id == demoMapping.SourceTypeId);

        var scopes = new (string Name, byte[] Bytes)[]
        {
            ("ExportMapping", ExcelCatalogExporter.ExportMapping(demoMapping, types, functoids)),
            ("ExportTypes", ExcelCatalogExporter.ExportTypes([selectedType], types, "Single Type Scope")),
            ("ExportCatalog", ExcelCatalogExporter.ExportCatalog(bundle, functoids)),
            ("BlankTemplate", ExcelCatalogExporter.GenerateBlankTemplate())
        };

        var validator = new OpenXmlValidator(FileFormatVersions.Microsoft365);
        foreach (var (name, bytes) in scopes)
        {
            Assert.True(bytes.Length > 0, $"{name} returned empty workbook bytes.");
            using var ms = new MemoryStream(bytes);
            using var doc = SpreadsheetDocument.Open(ms, isEditable: false);
            var errors = validator.Validate(doc).ToList();
            Assert.True(
                errors.Count == 0,
                $"{name} produced {errors.Count} OpenXML schema error(s): " +
                string.Join(" | ", errors.Take(5).Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }
    }

    [Fact]
    public async Task ExcelRoundTrip_FullCatalogWithDemoMappingEnumsAndCustomFunctoids_IsLossless()
    {
        // Arrange DB1 with showcase demo data, a [Flags] enum, and a wired custom functoid
        await using var conn1 = new SqliteConnection("DataSource=:memory:");
        await conn1.OpenAsync();
        var factory1 = new TestDbContextFactory(conn1);
        await DatabaseInitializer.InitializeAsync(factory1, autoMigrate: true, seedDemoData: true);
        var catalog1 = new CatalogService(factory1);

        var flagsEnum = await catalog1.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            IsFlagsEnum = true,
            Name = "OrderFlags",
            Namespace = "OrderToCash",
            Tags = "flags,test",
            Description = "Bitmask flags for order processing.",
            EnumMembers =
            [
                new EnumMemberDefinition { Name = "None", Value = 0, Description = "No flags" },
                new EnumMemberDefinition { Name = "Priority", Value = 1, Description = "Expedited handling" },
                new EnumMemberDefinition { Name = "Express", Value = 2, Description = "Same-day shipping" }
            ]
        });

        var customFunc = await catalog1.SaveCustomFunctoidAsync(new FunctoidDefinition
        {
            Id = Guid.NewGuid(),
            Name = "NormalizeCode",
            Category = FunctoidCategory.Custom,
            Symbol = "NC",
            Description = "Uppercases and trims external tracking references.",
            Inputs =
            [
                new FunctoidInputSpec
                {
                    Index = 0,
                    Name = "raw",
                    Description = "Input code",
                    TypeSpec = PortTypeSpec.AnyScalar()
                }
            ],
            OutputType = PortTypeSpec.Of(TypeDescriptor.ScalarString())
        });

        var mappings1 = await catalog1.GetMappingsAsync();
        var origMapping = await catalog1.GetMappingByIdAsync(mappings1[0].Id);
        Assert.NotNull(origMapping);

        var srcType = await catalog1.GetTypeByIdAsync(origMapping.SourceTypeId);
        var tgtType = await catalog1.GetTypeByIdAsync(origMapping.TargetTypeId);
        Assert.NotNull(srcType);
        Assert.NotNull(tgtType);

        var extraSrcProp = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = srcType.Id,
            Name = "extRefCode",
            Type = TypeDescriptor.ScalarString(),
            SortOrder = srcType.Properties.Count
        };
        var extraTgtProp = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = tgtType.Id,
            Name = "normalizedExtRef",
            Type = TypeDescriptor.ScalarString(),
            SortOrder = tgtType.Properties.Count
        };
        srcType.Properties.Add(extraSrcProp);
        tgtType.Properties.Add(extraTgtProp);
        await catalog1.SaveTypeAsync(srcType);
        await catalog1.SaveTypeAsync(tgtType);

        var loadedMapping = (await catalog1.GetMappingByIdAsync(origMapping.Id))!;
        var mainPage = loadedMapping.GridPages[0];
        var funcInstance = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = mainPage.Id,
            FunctoidDefinitionId = customFunc.Id,
            X = 320,
            Y = 240,
            Comment = "Custom normalization step"
        };
        mainPage.FunctoidInstances.Add(funcInstance);
        mainPage.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = mainPage.Id,
            SourcePropertyPath = extraSrcProp.Id.ToString("D"),
            TargetFunctoidInstanceId = funcInstance.Id,
            TargetInputIndex = 0
        });
        mainPage.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = mainPage.Id,
            SourceFunctoidInstanceId = funcInstance.Id,
            TargetPropertyPath = extraTgtProp.Id.ToString("D"),
            Comment = "Custom wire comment"
        });
        await catalog1.SaveMappingGraphAsync(loadedMapping);

        var typesDict1 = await catalog1.GetTypeCatalogDictionaryAsync();
        var funcsDict1 = await catalog1.GetFunctoidCatalogDictionaryAsync();
        var finalMapping1 = (await catalog1.GetMappingByIdAsync(loadedMapping.Id))!;
        var expectedValidation = MappingValidator.Validate(finalMapping1, typesDict1, funcsDict1);

        var bundle = await catalog1.ExportBundleAsync();
        var xlsxBytes = ExcelCatalogExporter.ExportCatalog(bundle, funcsDict1);

        // Act: import into a fresh DB2 seeded only with preset functoids
        await using var conn2 = new SqliteConnection("DataSource=:memory:");
        await conn2.OpenAsync();
        var factory2 = new TestDbContextFactory(conn2);
        await DatabaseInitializer.InitializeAsync(factory2, autoMigrate: true, seedDemoData: false);
        var catalog2 = new CatalogService(factory2);

        var parsed = ExcelCatalogImporter.ParseWorkbook(xlsxBytes, "catalog.xlsx");
        Assert.True(parsed.Success, parsed.ErrorMessage);

        var resolution = ExcelCatalogImporter.ResolveImport(parsed, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = true,
            UpdateExisting = false,
            ExistingCatalogTypes = await catalog2.GetTypesAsync(),
            ExistingFunctoids = await catalog2.GetFunctoidsAsync(),
            ExistingMappings = await catalog2.GetMappingsAsync()
        });
        Assert.True(resolution.Success, resolution.ErrorMessage);
        Assert.Single(resolution.MappingsToCreate);
        Assert.Contains(resolution.CustomFunctoidsToCreate, f => f.Name == "NormalizeCode");

        await catalog2.SaveExcelImportAsync(
            resolution.TypesToCreate,
            resolution.TypesToUpdate,
            resolution.CustomFunctoidsToCreate,
            resolution.MappingsToCreate,
            resolution.MappingsToUpdate);

        // Assert lossless restoration in DB2
        var types2 = await catalog2.GetTypesAsync();
        var restoredFlags = Assert.Single(types2, t => t.IsEnum && t.Name == "OrderFlags" && t.Namespace == "OrderToCash");
        Assert.True(restoredFlags.IsFlagsEnum);
        Assert.Equal(3, restoredFlags.EnumMembers.Count);
        Assert.Equal([0L, 1L, 2L], restoredFlags.EnumMembers.Select(m => m.Value).ToArray());

        var funcsDict2 = await catalog2.GetFunctoidCatalogDictionaryAsync();
        var restoredCustomFunc = Assert.Single(funcsDict2.Values, f => !f.IsPreset && f.Name == "NormalizeCode");
        Assert.Equal("NC", restoredCustomFunc.Symbol);

        var mappings2 = await catalog2.GetMappingsAsync();
        var importedMappingSummary = Assert.Single(mappings2);
        var importedMapping = (await catalog2.GetMappingByIdAsync(importedMappingSummary.Id))!;
        Assert.Equal(finalMapping1.GridPages.Count, importedMapping.GridPages.Count);
        Assert.Equal(
            finalMapping1.GridPages.Select(p => p.Name),
            importedMapping.GridPages.Select(p => p.Name));

        var importedCustomInst = importedMapping.GridPages[0].FunctoidInstances
            .FirstOrDefault(fi => fi.FunctoidDefinitionId == restoredCustomFunc.Id);
        Assert.NotNull(importedCustomInst);
        Assert.Equal(320, importedCustomInst.X);
        Assert.Equal(240, importedCustomInst.Y);
        Assert.Equal("Custom normalization step", importedCustomInst.Comment);

        var customWire = importedMapping.GridPages[0].Links
            .FirstOrDefault(l => l.SourceFunctoidInstanceId == importedCustomInst.Id);
        Assert.NotNull(customWire);
        Assert.Equal("Custom wire comment", customWire.Comment);

        var typesDict2 = await catalog2.GetTypeCatalogDictionaryAsync();
        var actualValidation = MappingValidator.Validate(importedMapping, typesDict2, funcsDict2);
        Assert.Equal(expectedValidation.ErrorCount, actualValidation.ErrorCount);
        Assert.Equal(expectedValidation.WarningCount, actualValidation.WarningCount);
    }

    [Fact]
    public async Task ExcelRoundTrip_WhenVisibleSheetEditedInExcel_ReconcilesEditedRows()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);
        var catalog = new CatalogService(factory);

        var bundle = await catalog.ExportBundleAsync();
        var funcsDict = await catalog.GetFunctoidCatalogDictionaryAsync();
        var origBytes = ExcelCatalogExporter.ExportCatalog(bundle, funcsDict);

        // Simulate desktop Excel rewriting cells via SharedStringTablePart
        const string editedPropDescription = "Edited property description from Excel";
        const string editedWireComment = "Edited mapping comment from Excel";

        byte[] modifiedBytes;
        using (var ms = new MemoryStream())
        {
            ms.Write(origBytes, 0, origBytes.Length);
            ms.Position = 0;

            using (var doc = SpreadsheetDocument.Open(ms, isEditable: true))
            {
                var wbPart = doc.WorkbookPart!;
                var sstPart = wbPart.SharedStringTablePart ?? wbPart.AddNewPart<SharedStringTablePart>();
                sstPart.SharedStringTable ??= new SharedStringTable();

                // Update first data row (row 2) in Types sheet -> column I (index 8, Property Description)
                var typesWsPart = GetWorksheetPartByName(wbPart, "Types");
                var typesSheetData = typesWsPart.Worksheet!.GetFirstChild<SheetData>()!;
                var typesDataRow = typesSheetData.Elements<Row>().Skip(1).First();
                var propDescCell = typesDataRow.Elements<Cell>().ElementAt(8);
                SetCellSharedString(sstPart.SharedStringTable, propDescCell, editedPropDescription);

                // Update first data row (row 2) in Mappings sheet -> column L (index 11, Comments)
                var mappingsWsPart = GetWorksheetPartByName(wbPart, "Mappings");
                var mappingsSheetData = mappingsWsPart.Worksheet!.GetFirstChild<SheetData>()!;
                var mappingsDataRow = mappingsSheetData.Elements<Row>().Skip(1).First();
                var commentCell = mappingsDataRow.Elements<Cell>().ElementAt(11);
                SetCellSharedString(sstPart.SharedStringTable, commentCell, editedWireComment);

                sstPart.SharedStringTable.Save();
                typesWsPart.Worksheet.Save();
                mappingsWsPart.Worksheet.Save();
                wbPart.Workbook!.Save();
            }

            modifiedBytes = ms.ToArray();
        }

        var parsed = ExcelCatalogImporter.ParseWorkbook(modifiedBytes, "edited.xlsx");
        Assert.True(parsed.Success, parsed.ErrorMessage);

        var existingTypes = await catalog.GetTypesAsync();
        var existingFunctoids = await catalog.GetFunctoidsAsync();
        var existingMappings = await catalog.GetMappingsAsync();

        var resolution = ExcelCatalogImporter.ResolveImport(parsed, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = true,
            UpdateExisting = true,
            ExistingCatalogTypes = existingTypes,
            ExistingFunctoids = existingFunctoids,
            ExistingMappings = existingMappings
        });

        Assert.True(resolution.Success, resolution.ErrorMessage);
        Assert.NotEmpty(resolution.TypesToUpdate);
        Assert.Contains(
            resolution.TypesToUpdate.SelectMany(t => t.Properties),
            p => p.Description == editedPropDescription);
        Assert.Contains(
            resolution.MappingsToUpdate.SelectMany(m => m.GridPages).SelectMany(p => p.Links),
            l => l.Comment == editedWireComment);

        await catalog.SaveExcelImportAsync(
            resolution.TypesToCreate,
            resolution.TypesToUpdate,
            resolution.CustomFunctoidsToCreate,
            resolution.MappingsToCreate,
            resolution.MappingsToUpdate);

        var reloadedTypes = await catalog.GetTypesAsync();
        Assert.Contains(reloadedTypes.SelectMany(t => t.Properties), p => p.Description == editedPropDescription);

        var reloadedMappings = await catalog.GetMappingsAsync();
        Assert.Contains(
            reloadedMappings.SelectMany(m => m.GridPages).SelectMany(p => p.Links),
            l => l.Comment == editedWireComment);
    }

    [Fact]
    public async Task ExcelImport_HandAuthoredMappingsOnlySheet_AutoScaffoldsNestedTypes_ParsesFunctoids_AndPreservesRuleComments()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);
        var catalog = new CatalogService(factory);

        var rows = new List<string[]>
        {
            new[] { "Source Path", "Transform / Functoid", "Target Path", "Notes" },
            new[] { "Customer.BillingAddress.City", "Direct Copy", "ShipTo.City", "Billing city to shipping city" },
            new[] { "Lines[].Sku", string.Empty, "InvoiceLines[].ItemCode", "Copy SKU across lines" },
            new[] { "Customer.FirstName; Customer.LastName", "Concat(FirstName, \" \", LastName)", "ShipTo.FullName", "Full name concatenation" },
            new[] { string.Empty, "Constant(\"USD\")", "Currency", "Fixed currency" },
            new[] { "OrderTotal", "Lookup FX rate from ERP table", "ExchangeRate", string.Empty }
        };

        var xlsxBytes = BuildSingleSheetXlsx("Sheet1", rows);
        var parsed = ExcelCatalogImporter.ParseWorkbook(xlsxBytes, "OrderSpec.xlsx");
        Assert.True(parsed.Success, parsed.ErrorMessage);
        Assert.Null(parsed.MetaEnvelope);
        Assert.Empty(parsed.TypeRows);
        Assert.NotEmpty(parsed.MappingRows);

        var resolution = ExcelCatalogImporter.ResolveImport(parsed, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = true,
            UpdateExisting = false,
            TargetNamespace = "ERP",
            ExistingCatalogTypes = await catalog.GetTypesAsync(),
            ExistingFunctoids = await catalog.GetFunctoidsAsync(),
            ExistingMappings = await catalog.GetMappingsAsync()
        });

        Assert.True(resolution.Success, resolution.ErrorMessage);
        Assert.Contains(resolution.Warnings, w => w.Contains("Lookup FX rate from ERP table", StringComparison.Ordinal));
        var createdMapping = Assert.Single(resolution.MappingsToCreate);
        Assert.True(resolution.TypesToCreate.Count >= 4);

        await catalog.SaveExcelImportAsync(
            resolution.TypesToCreate,
            resolution.TypesToUpdate,
            resolution.CustomFunctoidsToCreate,
            resolution.MappingsToCreate,
            resolution.MappingsToUpdate);

        var typeCatalog = await catalog.GetTypeCatalogDictionaryAsync();
        var funcCatalog = await catalog.GetFunctoidCatalogDictionaryAsync();
        var savedMappingSummary = Assert.Single(await catalog.GetMappingsAsync());
        var savedMapping = (await catalog.GetMappingByIdAsync(savedMappingSummary.Id))!;

        Assert.True(typeCatalog.TryGetValue(savedMapping.SourceTypeId, out var srcRoot));
        Assert.True(typeCatalog.TryGetValue(savedMapping.TargetTypeId, out var tgtRoot));

        var mainPage = Assert.Single(savedMapping.GridPages);

        // Verify all property-based endpoints across all links resolve against scaffolded nested/array types
        foreach (var link in mainPage.Links)
        {
            if (link.IsSourceProperty)
            {
                var resolvedSrc = PropertyPathResolver.Resolve(srcRoot, link.SourcePropertyPath, typeCatalog);
                Assert.True(resolvedSrc.IsValid, $"Source path '{link.SourcePropertyPath}' failed to resolve: {resolvedSrc.ErrorMessage}");
            }
            if (link.IsTargetProperty)
            {
                var resolvedTgt = PropertyPathResolver.Resolve(tgtRoot, link.TargetPropertyPath, typeCatalog);
                Assert.True(resolvedTgt.IsValid, $"Target path '{link.TargetPropertyPath}' failed to resolve: {resolvedTgt.ErrorMessage}");
            }
        }

        // Verify array paths exist on Lines[].Sku and InvoiceLines[].ItemCode
        var linesProp = Assert.Single(srcRoot!.Properties, p => p.Name == "Lines");
        Assert.Equal(BaseTypeKind.Array, linesProp.Type.BaseKind);
        Assert.Equal(BaseTypeKind.Object, linesProp.Type.ElementType?.BaseKind);
        var lineItemType = typeCatalog[linesProp.Type.ElementType!.ObjectTypeId!.Value];
        Assert.Contains(lineItemType.Properties, p => p.Name == "Sku");

        var customerProp = Assert.Single(srcRoot.Properties, p => p.Name == "Customer");
        var customerType = typeCatalog[customerProp.Type.ObjectTypeId!.Value];
        var billingProp = Assert.Single(customerType.Properties, p => p.Name == "BillingAddress");
        var billingType = typeCatalog[billingProp.Type.ObjectTypeId!.Value];
        Assert.Contains(billingType.Properties, p => p.Name == "City");

        // Verify Concat & Constant functoid instances and non-overlapping layout coordinates
        var concatInst = mainPage.FunctoidInstances.FirstOrDefault(fi =>
            funcCatalog.TryGetValue(fi.FunctoidDefinitionId, out var def) && def.PresetKey == "preset.concat");
        Assert.NotNull(concatInst);

        var usdConstantInst = mainPage.FunctoidInstances.FirstOrDefault(fi =>
            funcCatalog.TryGetValue(fi.FunctoidDefinitionId, out var def) &&
            def.PresetKey == "preset.constant" &&
            fi.ConfigValues.GetValueOrDefault("value") == "USD");
        Assert.NotNull(usdConstantInst);

        var spaceConstantInst = mainPage.FunctoidInstances.FirstOrDefault(fi =>
            funcCatalog.TryGetValue(fi.FunctoidDefinitionId, out var def) &&
            def.PresetKey == "preset.constant" &&
            fi.ConfigValues.GetValueOrDefault("value") == " ");
        Assert.NotNull(spaceConstantInst);

        var positions = mainPage.FunctoidInstances.Select(fi => (fi.X, fi.Y)).ToList();
        Assert.Equal(positions.Count, positions.Distinct().Count());

        // Verify free-text rule comment preserved on ExchangeRate wire
        var exchangeLink = mainPage.Links.FirstOrDefault(l =>
            l.IsTargetProperty &&
            PropertyPathResolver.Resolve(tgtRoot, l.TargetPropertyPath, typeCatalog).DisplayPath == "ExchangeRate");
        Assert.NotNull(exchangeLink);
        Assert.Contains("Lookup FX rate from ERP table", exchangeLink.Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelImport_UpdateExistingInPlace_PreservesTypeAndPropertyIdsForExistingWires()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);
        var catalog = new CatalogService(factory);

        var mappingsBefore = await catalog.GetMappingsAsync();
        var mappingBefore = (await catalog.GetMappingByIdAsync(mappingsBefore[0].Id))!;
        var typeDictBefore = await catalog.GetTypeCatalogDictionaryAsync();
        var origSourceType = typeDictBefore[mappingBefore.SourceTypeId];
        var origPropIdsByName = origSourceType.Properties.ToDictionary(p => p.Name, p => p.Id, StringComparer.OrdinalIgnoreCase);

        var exportedBytes = ExcelCatalogExporter.ExportTypes([origSourceType], typeDictBefore, "Update Scope");

        // Add a new property row for origSourceType into the Types sheet
        byte[] updatedBytes;
        using (var ms = new MemoryStream())
        {
            ms.Write(exportedBytes, 0, exportedBytes.Length);
            ms.Position = 0;

            using (var doc = SpreadsheetDocument.Open(ms, isEditable: true))
            {
                var wbPart = doc.WorkbookPart!;
                var typesWsPart = GetWorksheetPartByName(wbPart, "Types");
                var sheetData = typesWsPart.Worksheet!.GetFirstChild<SheetData>()!;
                uint nextRowIndex = (sheetData.Elements<Row>().LastOrDefault()?.RowIndex?.Value ?? 1) + 1;

                var newRow = new Row { RowIndex = nextRowIndex };
                string[] values =
                [
                    origSourceType.Namespace,
                    origSourceType.Name,
                    origSourceType.Description,
                    origSourceType.Tags,
                    "TrackingCode",
                    "string",
                    "No",
                    "Yes",
                    "Added in Excel"
                ];
                for (int c = 0; c < values.Length; c++)
                {
                    newRow.AppendChild(new Cell
                    {
                        CellReference = $"{GetColumnName(c)}{nextRowIndex}",
                        DataType = CellValues.InlineString,
                        InlineString = new InlineString(new Text(values[c]))
                    });
                }
                sheetData.AppendChild(newRow);
                typesWsPart.Worksheet.Save();
                wbPart.Workbook!.Save();
            }

            updatedBytes = ms.ToArray();
        }

        var parsed = ExcelCatalogImporter.ParseWorkbook(updatedBytes, "types-update.xlsx");
        Assert.True(parsed.Success, parsed.ErrorMessage);

        var resolution = ExcelCatalogImporter.ResolveImport(parsed, new ExcelImportOptions
        {
            ImportTypes = true,
            ImportMappings = false,
            UpdateExisting = true,
            ExistingCatalogTypes = await catalog.GetTypesAsync(),
            ExistingFunctoids = await catalog.GetFunctoidsAsync(),
            ExistingMappings = mappingsBefore
        });

        Assert.True(resolution.Success, resolution.ErrorMessage);
        Assert.Contains(resolution.TypesToUpdate, t => t.Id == origSourceType.Id);

        await catalog.SaveExcelImportAsync(
            resolution.TypesToCreate,
            resolution.TypesToUpdate,
            resolution.CustomFunctoidsToCreate,
            resolution.MappingsToCreate,
            resolution.MappingsToUpdate);

        var typeDictAfter = await catalog.GetTypeCatalogDictionaryAsync();
        var updatedSourceType = typeDictAfter[origSourceType.Id];

        foreach (var (propName, origPropId) in origPropIdsByName)
        {
            var matched = updatedSourceType.Properties.FirstOrDefault(p => p.Name == propName);
            Assert.NotNull(matched);
            Assert.Equal(origPropId, matched.Id);
        }
        Assert.Contains(updatedSourceType.Properties, p => p.Name == "TrackingCode" && p.IsOptional);

        // Verify all existing mapping source wires still resolve cleanly
        var mappingAfter = (await catalog.GetMappingByIdAsync(mappingBefore.Id))!;
        foreach (var link in mappingAfter.GridPages.SelectMany(p => p.Links).Where(l => l.IsSourceProperty))
        {
            var res = PropertyPathResolver.Resolve(updatedSourceType, link.SourcePropertyPath, typeDictAfter);
            Assert.True(res.IsValid, $"Existing source wire '{link.SourcePropertyPath}' broke after in-place update: {res.ErrorMessage}");
        }
    }

    [Fact]
    public void CodeTypeImporter_ResolveSelection_SupportsPartialSelectionAndCollisionModes()
    {
        const string code = """
            namespace Commerce;

            public enum OrderState
            {
                New = 0,
                Paid = 1
            }

            public class ShippingAddress
            {
                public string City { get; set; } = string.Empty;
            }

            public class PurchaseOrder
            {
                public string OrderNumber { get; set; } = string.Empty;
                public OrderState State { get; set; }
                public ShippingAddress Address { get; set; } = new();
            }
            """;

        var import = CodeTypeImporter.Import(code, CodeImportLanguage.CSharp);
        Assert.True(import.Success, import.ErrorMessage);
        Assert.Equal(3, import.GeneratedTypes.Count);

        var purchaseOrder = Assert.Single(import.GeneratedTypes, t => t.Name == "PurchaseOrder");
        var shippingAddress = Assert.Single(import.GeneratedTypes, t => t.Name == "ShippingAddress");
        var orderState = Assert.Single(import.GeneratedTypes, t => t.Name == "OrderState");

        // 1. Unchecking a referenced child type warns and unlinks its ObjectTypeId
        var partialPlan = CodeTypeImporter.ResolveSelection(
            import.GeneratedTypes,
            selectedIds: new HashSet<Guid> { purchaseOrder.Id, orderState.Id },
            existingCatalogTypes: null,
            updateExistingTypes: false);

        Assert.Equal(2, partialPlan.TypesToCreate.Count);
        Assert.DoesNotContain(partialPlan.TypesToCreate, t => t.Name == "ShippingAddress");
        Assert.Contains(partialPlan.Warnings, w => w.Contains("ShippingAddress", StringComparison.Ordinal));
        var createdOrder = Assert.Single(partialPlan.TypesToCreate, t => t.Name == "PurchaseOrder");
        var addressProp = Assert.Single(createdOrder.Properties, p => p.Name == "Address");
        Assert.Null(addressProp.Type.ObjectTypeId);

        // 2. Collision detection: Reuse existing vs Update existing in-place preserving Type & Property IDs
        var existingOrderId = Guid.NewGuid();
        var existingOrderNumberPropId = Guid.NewGuid();
        var existingCatalog = new List<TypeDefinition>
        {
            new()
            {
                Id = existingOrderId,
                Kind = TypeDefinitionKind.Object,
                Namespace = "Commerce",
                Name = "PurchaseOrder",
                Properties =
                [
                    new PropertyDefinition
                    {
                        Id = existingOrderNumberPropId,
                        OwnerTypeId = existingOrderId,
                        Name = "OrderNumber",
                        Type = TypeDescriptor.ScalarString()
                    }
                ]
            }
        };

        var allSelected = new HashSet<Guid> { purchaseOrder.Id, shippingAddress.Id, orderState.Id };

        var reusePlan = CodeTypeImporter.ResolveSelection(
            import.GeneratedTypes,
            allSelected,
            existingCatalog,
            updateExistingTypes: false);

        Assert.Empty(reusePlan.TypesToUpdate);
        Assert.Contains(reusePlan.ReusedCatalogTypes, t => t.Id == existingOrderId);
        Assert.DoesNotContain(reusePlan.TypesToCreate, t => t.Name == "PurchaseOrder");
        Assert.Equal(2, reusePlan.TypesToCreate.Count);

        var updatePlan = CodeTypeImporter.ResolveSelection(
            import.GeneratedTypes,
            allSelected,
            existingCatalog,
            updateExistingTypes: true);

        var updatedOrder = Assert.Single(updatePlan.TypesToUpdate, t => t.Name == "PurchaseOrder");
        Assert.Equal(existingOrderId, updatedOrder.Id);
        var updatedOrderNum = Assert.Single(updatedOrder.Properties, p => p.Name == "OrderNumber");
        Assert.Equal(existingOrderNumberPropId, updatedOrderNum.Id);
        Assert.Equal(2, updatePlan.TypesToCreate.Count);
    }

    private static WorksheetPart GetWorksheetPartByName(WorkbookPart wbPart, string sheetName)
    {
        var sheet = wbPart.Workbook!.Sheets!
            .Elements<Sheet>()
            .First(s => string.Equals(s.Name?.Value, sheetName, StringComparison.OrdinalIgnoreCase));
        return (WorksheetPart)wbPart.GetPartById(sheet.Id!.Value!);
    }

    private static void SetCellSharedString(SharedStringTable sst, Cell cell, string value)
    {
        int index = 0;
        foreach (var existing in sst.Elements<SharedStringItem>())
        {
            if (existing.InnerText == value)
            {
                cell.InlineString = null;
                cell.DataType = CellValues.SharedString;
                cell.CellValue = new CellValue(index.ToString(CultureInfo.InvariantCulture));
                return;
            }
            index++;
        }

        sst.AppendChild(new SharedStringItem(new Text(value)));
        cell.InlineString = null;
        cell.DataType = CellValues.SharedString;
        cell.CellValue = new CellValue(index.ToString(CultureInfo.InvariantCulture));
    }

    private static byte[] BuildSingleSheetXlsx(string sheetName, IReadOnlyList<string[]> rows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new Workbook();
            var wsPart = wbPart.AddNewPart<WorksheetPart>();

            var sheetData = new SheetData();
            for (int r = 0; r < rows.Count; r++)
            {
                uint rowIndex = (uint)(r + 1);
                var row = new Row { RowIndex = rowIndex };
                var cells = rows[r];
                for (int c = 0; c < cells.Length; c++)
                {
                    if (string.IsNullOrEmpty(cells[c])) continue;
                    row.AppendChild(new Cell
                    {
                        CellReference = $"{GetColumnName(c)}{rowIndex}",
                        DataType = CellValues.InlineString,
                        InlineString = new InlineString(new Text(cells[c]))
                    });
                }
                sheetData.AppendChild(row);
            }

            wsPart.Worksheet = new Worksheet(sheetData);
            wsPart.Worksheet.Save();

            var sheets = wbPart.Workbook.AppendChild(new Sheets());
            sheets.AppendChild(new Sheet
            {
                Id = wbPart.GetIdOfPart(wsPart),
                SheetId = 1,
                Name = sheetName
            });
            wbPart.Workbook.Save();
        }
        return ms.ToArray();
    }

    private static string GetColumnName(int zeroBasedIndex)
    {
        int dividend = zeroBasedIndex + 1;
        string columnName = string.Empty;
        while (dividend > 0)
        {
            int modulo = (dividend - 1) % 26;
            columnName = Convert.ToChar('A' + modulo) + columnName;
            dividend = (dividend - modulo) / 26;
        }
        return columnName;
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
