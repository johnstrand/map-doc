using System.IO.Compression;
using System.Reflection;
using System.Text;
using MapDoc.Core.ImportExport;
using MapDoc.Core.Models;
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

public class DotNetAssemblyTypeImporterTests
{
    [Fact]
    public void LoadWorkspace_ExtractsTypesEnumsRecordsNestedTypesAndXmlDocs_ExcludesNonDtoKinds()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.ComponentModel;
            using System.Text.Json.Serialization;

            namespace Commerce.Contracts
            {
                /// <summary>Lifecycle states of a <see cref="SalesOrder"/>.</summary>
                public enum OrderStatus
                {
                    /// <summary>Initial draft.</summary>
                    Draft = 0,
                    /// <summary>Submitted for fulfillment.</summary>
                    Submitted = 10,
                    LegacyError = -1
                }

                [Flags]
                public enum OrderFlags : long
                {
                    None = 0,
                    Express = 1,
                    Fragile = 2,
                    HighValue = 1L << 40
                }

                /// <summary>Primary order record.</summary>
                public record SalesOrder(
                    Guid OrderId,
                    DateOnly ScheduledDate,
                    TimeOnly CutoffTime,
                    DateTimeOffset PlacedAt,
                    TimeSpan ProcessingSla,
                    decimal TotalAmount,
                    byte[] Attachment,
                    Uri CallbackUrl,
                    OrderStatus Status,
                    OrderFlags Flags,
                    Dictionary<string, object> Metadata,
                    object ExtraPayload);

                public struct Dimensions
                {
                    public double Width { get; set; }
                    public float Weight { get; set; }
                }

                public interface IAuditable
                {
                    DateTime CreatedUtc { get; set; }
                }

                public class CreateOrder
                {
                    /// <summary>Nested response payload.</summary>
                    public class Response
                    {
                        /// <summary>Assigned order identifier.</summary>
                        public Guid Id { get; set; }
                    }
                }

                // Excluded from DTO catalog discovery
                public static class OrderHelpers
                {
                    public static string Format(Guid id) => id.ToString();
                }

                public class OrderValidationException : Exception { }
                public sealed class CustomMarkerAttribute : Attribute { }
                public delegate void OrderCallback(Guid id);
            }
            """;

        var (dll, xml) = CompileToBytes("Commerce.Contracts", source);
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace(
        [
            new DotNetUploadedFile("Commerce.Contracts.dll", dll),
            new DotNetUploadedFile("Commerce.Contracts.xml", xml)
        ]);

        Assert.True(workspace.Success);
        Assert.Single(workspace.Assemblies);
        Assert.True(workspace.Assemblies[0].HasXmlDocs);

        var discoverable = workspace.GetDiscoverableTypes();
        var names = discoverable.Select(d => d.Name).ToList();

        Assert.Contains("OrderStatus", names);
        Assert.Contains("OrderFlags", names);
        Assert.Contains("SalesOrder", names);
        Assert.Contains("Dimensions", names);
        Assert.Contains("IAuditable", names);
        Assert.Contains("CreateOrder", names);
        Assert.Contains("CreateOrder.Response", names);

        Assert.DoesNotContain("OrderHelpers", names);
        Assert.DoesNotContain("OrderValidationException", names);
        Assert.DoesNotContain("CustomMarkerAttribute", names);
        Assert.DoesNotContain("OrderCallback", names);

        var allKeys = discoverable.Select(d => d.Key).ToList();
        var result = workspace.ResolveSelection(allKeys);
        Assert.True(result.Success);
        Assert.Empty(result.Warnings);

        var salesOrder = result.TypesToCreate.Single(t => t.Name == "SalesOrder");
        Assert.Equal("Commerce.Contracts", salesOrder.Namespace);
        Assert.Equal("Primary order record.", salesOrder.Description);
        Assert.DoesNotContain(salesOrder.Properties, p => p.Name == "EqualityContract");
        Assert.Equal(StringSubtype.Uuid, salesOrder.Properties.Single(p => p.Name == "OrderId").Type.StringSubtype);
        Assert.Equal(StringSubtype.Date, salesOrder.Properties.Single(p => p.Name == "ScheduledDate").Type.StringSubtype);
        Assert.Equal(StringSubtype.Time, salesOrder.Properties.Single(p => p.Name == "CutoffTime").Type.StringSubtype);
        Assert.Equal(StringSubtype.DateTime, salesOrder.Properties.Single(p => p.Name == "PlacedAt").Type.StringSubtype);
        Assert.Equal(StringSubtype.Duration, salesOrder.Properties.Single(p => p.Name == "ProcessingSla").Type.StringSubtype);
        Assert.Equal(NumberSubtype.Decimal, salesOrder.Properties.Single(p => p.Name == "TotalAmount").Type.NumberSubtype);
        Assert.Equal(StringSubtype.Base64, salesOrder.Properties.Single(p => p.Name == "Attachment").Type.StringSubtype);
        Assert.Equal(StringSubtype.Uri, salesOrder.Properties.Single(p => p.Name == "CallbackUrl").Type.StringSubtype);
        Assert.Equal(BaseTypeKind.Object, salesOrder.Properties.Single(p => p.Name == "Metadata").Type.BaseKind);
        Assert.Null(salesOrder.Properties.Single(p => p.Name == "Metadata").Type.ObjectTypeId);

        var statusProp = salesOrder.Properties.Single(p => p.Name == "Status");
        var statusEnum = result.TypesToCreate.Single(t => t.Name == "OrderStatus");
        Assert.Equal(BaseTypeKind.Enum, statusProp.Type.BaseKind);
        Assert.Equal(statusEnum.Id, statusProp.Type.EnumTypeId);
        Assert.Equal("Lifecycle states of a SalesOrder.", statusEnum.Description);
        Assert.Equal("Initial draft.", statusEnum.EnumMembers.Single(m => m.Name == "Draft").Description);
        Assert.Equal(-1L, statusEnum.EnumMembers.Single(m => m.Name == "LegacyError").Value);

        var flagsEnum = result.TypesToCreate.Single(t => t.Name == "OrderFlags");
        Assert.True(flagsEnum.IsFlagsEnum);
        Assert.Equal(1L << 40, flagsEnum.EnumMembers.Single(m => m.Name == "HighValue").Value);

        var nestedResp = result.TypesToCreate.Single(t => t.Name == "CreateOrder.Response");
        Assert.Equal("Commerce.Contracts", nestedResp.Namespace);
        Assert.Equal("Nested response payload.", nestedResp.Description);
        Assert.Equal("Assigned order identifier.", nestedResp.Properties.Single(p => p.Name == "Id").Description);
    }

    [Fact]
    public void ResolveSelection_AutoIncludesTransitiveDependenciesAndSelfReferences_OmitsUnselectedTypes()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;

            namespace Erp
            {
                public enum Priority { Low = 1, High = 2 }

                public class Address
                {
                    public string Street { get; set; } = "";
                }

                public class Customer
                {
                    public string Name { get; set; } = "";
                    public Address BillingAddress { get; set; } = new();
                }

                public class OrderLine
                {
                    public string Sku { get; set; } = "";
                    public int Quantity { get; set; }
                }

                public class SalesOrder
                {
                    public Guid Id { get; set; }
                    public Priority Priority { get; set; }
                    public Customer Customer { get; set; } = new();
                    public List<OrderLine> Lines { get; set; } = [];
                }

                public class EmployeeNode
                {
                    public string Name { get; set; } = "";
                    public EmployeeNode? Manager { get; set; }
                }

                public class UnrelatedAuditEntry
                {
                    public string Action { get; set; } = "";
                }

                public enum UnrelatedEnum { A, B }
            }
            """;

        var (dll, _) = CompileToBytes("Erp.Models", source);
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace([new DotNetUploadedFile("Erp.Models.dll", dll)]);

        var discoverable = workspace.GetDiscoverableTypes();
        var orderKey = discoverable.Single(d => d.Name == "SalesOrder").Key;
        var empKey = discoverable.Single(d => d.Name == "EmployeeNode").Key;

        var res = workspace.ResolveSelection([orderKey, empKey]);
        Assert.True(res.Success);
        Assert.Empty(res.Warnings);

        var createdNames = res.TypesToCreate.Select(t => t.Name).ToHashSet();
        Assert.Equal(6, createdNames.Count);
        Assert.Contains("SalesOrder", createdNames);
        Assert.Contains("Priority", createdNames);
        Assert.Contains("Customer", createdNames);
        Assert.Contains("Address", createdNames);
        Assert.Contains("OrderLine", createdNames);
        Assert.Contains("EmployeeNode", createdNames);
        Assert.DoesNotContain("UnrelatedAuditEntry", createdNames);
        Assert.DoesNotContain("UnrelatedEnum", createdNames);

        Assert.True(res.Items.Single(i => i.Type.Name == "SalesOrder").IsExplicitlySelected);
        Assert.False(res.Items.Single(i => i.Type.Name == "Address").IsExplicitlySelected);

        var emp = res.TypesToCreate.Single(t => t.Name == "EmployeeNode");
        var mgrProp = emp.Properties.Single(p => p.Name == "Manager");
        Assert.Equal(BaseTypeKind.Object, mgrProp.Type.BaseKind);
        Assert.Equal(emp.Id, mgrProp.Type.ObjectTypeId);
        Assert.True(mgrProp.IsNullable);
    }

    [Fact]
    public void ResolveSelection_WhenReferencedAssemblyIsMissing_ToleratesMissingMetadataAndResolvesCatalogFallbacks()
    {
        const string externalSource = """
            using System;

            namespace External.Shared
            {
                public enum ExternalStatus { Active = 1, Suspended = 2 }

                public class ExternalAddress
                {
                    public string City { get; set; } = "";
                }

                public class ExternalBase
                {
                    public Guid ExternalId { get; set; }
                }

                [AttributeUsage(AttributeTargets.Property)]
                public sealed class ExternalTagAttribute : Attribute
                {
                    public ExternalTagAttribute(string tag, ExternalStatus status) { }
                }
            }
            """;

        var (externalDll, _) = CompileToBytes("MissingExternal", externalSource);

        const string mainSource = """
            #nullable enable
            using System;
            using External.Shared;

            namespace App.Orders
            {
                public class OrderWithMissingDeps : ExternalBase
                {
                    public Guid OrderId { get; set; }
                    public ExternalAddress Shipping { get; set; } = new();
                    public ExternalStatus? Status { get; set; }

                    [ExternalTag("vip", ExternalStatus.Active)]
                    public string CustomerCode { get; set; } = "";
                }
            }
            """;

        var (mainDll, _) = CompileToBytes(
            "MainContracts",
            mainSource,
            extraReferences: [MetadataReference.CreateFromImage(externalDll)]);

        // Intentionally upload ONLY MainContracts.dll without MissingExternal.dll
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace([new DotNetUploadedFile("MainContracts.dll", mainDll)]);
        Assert.True(workspace.Success);

        var orderKey = workspace.GetDiscoverableTypes().Single(d => d.Name == "OrderWithMissingDeps").Key;

        // 1. Without existing catalog types: reads cleanly with untyped object + warnings
        var resNoCatalog = workspace.ResolveSelection([orderKey]);
        Assert.True(resNoCatalog.Success);

        var order1 = resNoCatalog.TypesToCreate.Single(t => t.Name == "OrderWithMissingDeps");
        Assert.Contains(order1.Properties, p => p.Name == "OrderId");
        Assert.Contains(order1.Properties, p => p.Name == "CustomerCode");

        var shipping1 = order1.Properties.Single(p => p.Name == "Shipping");
        Assert.Equal(BaseTypeKind.Object, shipping1.Type.BaseKind);
        Assert.Null(shipping1.Type.ObjectTypeId);

        var status1 = order1.Properties.Single(p => p.Name == "Status");
        Assert.True(status1.IsNullable);
        Assert.Equal(BaseTypeKind.Object, status1.Type.BaseKind);
        Assert.Null(status1.Type.ObjectTypeId);

        Assert.Contains(resNoCatalog.Warnings, w => w.Contains("External.Shared.ExternalBase") && w.Contains("MissingExternal"));
        Assert.Contains(resNoCatalog.Warnings, w => w.Contains("External.Shared.ExternalAddress") && w.Contains("MissingExternal"));

        // 2. When ExternalAddress already exists in MapDoc catalog: automatically links to it!
        var existingExtAddr = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Object,
            Name = "ExternalAddress",
            Namespace = "External.Shared"
        };

        var resWithCatalog = workspace.ResolveSelection(
            [orderKey],
            new DotNetImportOptions { ExistingCatalogTypes = [existingExtAddr] });

        Assert.True(resWithCatalog.Success);
        var order2 = resWithCatalog.TypesToCreate.Single(t => t.Name == "OrderWithMissingDeps");
        var shipping2 = order2.Properties.Single(p => p.Name == "Shipping");
        Assert.Equal(existingExtAddr.Id, shipping2.Type.ObjectTypeId);
        Assert.DoesNotContain(resWithCatalog.Warnings, w => w.Contains("ExternalAddress"));
    }

    [Fact]
    public void ResolveSelection_MaterializesClosedGenerics_AndFlattensInheritedBaseProperties()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;

            namespace Contracts.Paging
            {
                public class BaseEntity<TKey>
                {
                    public TKey Id { get; set; } = default!;
                    public DateTime CreatedAt { get; set; }
                }

                public class PagedResult<T> : BaseEntity<Guid>
                {
                    public List<T> Items { get; set; } = [];
                    public int TotalCount { get; set; }
                }

                public class InvoiceDto
                {
                    public string InvoiceNumber { get; set; } = "";
                }

                public class Envelope
                {
                    public PagedResult<InvoiceDto> Invoices { get; set; } = new();
                }
            }
            """;

        var (dll, _) = CompileToBytes("Contracts.Paging", source);
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace([new DotNetUploadedFile("Contracts.Paging.dll", dll)]);

        var discoverable = workspace.GetDiscoverableTypes();
        // Open generics must not appear in root selectable list
        Assert.DoesNotContain(discoverable, d => d.Name.Contains("BaseEntity") || d.Name.Contains("PagedResult"));

        var envelopeKey = discoverable.Single(d => d.Name == "Envelope").Key;
        var res = workspace.ResolveSelection([envelopeKey]);
        Assert.True(res.Success);
        Assert.Empty(res.Warnings);

        var createdNames = res.TypesToCreate.Select(t => t.Name).ToList();
        Assert.Contains("Envelope", createdNames);
        Assert.Contains("PagedResultOfInvoiceDto", createdNames);
        Assert.Contains("InvoiceDto", createdNames);
        Assert.DoesNotContain("BaseEntity", createdNames);

        var paged = res.TypesToCreate.Single(t => t.Name == "PagedResultOfInvoiceDto");
        var invoiceDto = res.TypesToCreate.Single(t => t.Name == "InvoiceDto");

        // Flattened from BaseEntity<Guid>
        var idProp = paged.Properties.Single(p => p.Name == "Id");
        Assert.Equal(StringSubtype.Uuid, idProp.Type.StringSubtype);
        Assert.Contains(paged.Properties, p => p.Name == "CreatedAt");

        // Generic parameter substituted in List<T>
        var itemsProp = paged.Properties.Single(p => p.Name == "Items");
        Assert.Equal(BaseTypeKind.Array, itemsProp.Type.BaseKind);
        Assert.Equal(invoiceDto.Id, itemsProp.Type.ElementType?.ObjectTypeId);
    }

    [Fact]
    public void ResolveSelection_RespectsNullabilityJsonAttributesVisibilityFieldsAndNamespaceOverride()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.ComponentModel;
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json.Serialization;

            namespace RawNs
            {
                internal class InternalConfig
                {
                    public string SettingKey = "";
                    public string RequiredProp { get; set; } = "";
                    public string? NullableProp { get; set; }
                    public int? NullableInt { get; set; }
                    public List<string?> NullableElements { get; set; } = [];
                    public string?[]? NullableArrayAndElems { get; set; }

                    [JsonPropertyName("contact_email")]
                    [EmailAddress]
                    [Description("Primary contact address.")]
                    public string ContactEmail { get; set; } = "";

                    [Url]
                    public string Website { get; set; } = "";

                    [JsonIgnore]
                    public string SecretInternal { get; set; } = "";

                    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                    public string? ConditionalIgnore { get; set; }
                }
            }
            """;

        var (dll, _) = CompileToBytes("VisibilityTest", source);
        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace([new DotNetUploadedFile("VisibilityTest.dll", dll)]);

        // Internal type hidden by default
        Assert.Empty(workspace.GetDiscoverableTypes(new DotNetImportOptions { IncludeInternalTypes = false }));

        var internalList = workspace.GetDiscoverableTypes(new DotNetImportOptions
        {
            IncludeInternalTypes = true,
            IncludePublicFields = true
        });
        var key = Assert.Single(internalList).Key;

        // With RespectJsonAttributes = true & IncludePublicFields = true & Namespace override
        var resJson = workspace.ResolveSelection([key], new DotNetImportOptions
        {
            IncludeInternalTypes = true,
            IncludePublicFields = true,
            RespectJsonAttributes = true,
            TargetNamespace = "Custom.Namespace"
        });

        Assert.True(resJson.Success);
        var model = Assert.Single(resJson.TypesToCreate);
        Assert.Equal("Custom.Namespace", model.Namespace);
        Assert.Contains(model.Properties, p => p.Name == "SettingKey");
        Assert.False(model.Properties.Single(p => p.Name == "RequiredProp").IsNullable);
        Assert.True(model.Properties.Single(p => p.Name == "NullableProp").IsNullable);
        Assert.True(model.Properties.Single(p => p.Name == "NullableInt").IsNullable);

        var listNullableElems = model.Properties.Single(p => p.Name == "NullableElements");
        Assert.False(listNullableElems.IsNullable);
        Assert.True(listNullableElems.Type.ElementIsNullable);

        var arrBoth = model.Properties.Single(p => p.Name == "NullableArrayAndElems");
        Assert.True(arrBoth.IsNullable);
        Assert.True(arrBoth.Type.ElementIsNullable);

        var emailProp = model.Properties.Single(p => p.Name == "contact_email");
        Assert.Equal(StringSubtype.Email, emailProp.Type.StringSubtype);
        Assert.Equal("Primary contact address.", emailProp.Description);

        Assert.Equal(StringSubtype.Uri, model.Properties.Single(p => p.Name == "Website").Type.StringSubtype);
        Assert.DoesNotContain(model.Properties, p => p.Name == "SecretInternal");
        Assert.Contains(model.Properties, p => p.Name == "ConditionalIgnore");

        // With RespectJsonAttributes = false: raw CLR names and SecretInternal included
        var resRaw = workspace.ResolveSelection([key], new DotNetImportOptions
        {
            IncludeInternalTypes = true,
            RespectJsonAttributes = false
        });
        var rawModel = Assert.Single(resRaw.TypesToCreate);
        Assert.Contains(rawModel.Properties, p => p.Name == "ContactEmail");
        Assert.Contains(rawModel.Properties, p => p.Name == "SecretInternal");
    }

    [Fact]
    public void LoadWorkspace_HandlesNupkgMultiTfmDeduplication_CrossAssemblyRefs_AndCorruptDlls()
    {
        const string sharedNetStdSource = """
            namespace Shared.Types
            {
                public enum SharedCurrency { USD = 1 }
                public class SharedMoney
                {
                    public decimal Amount { get; set; }
                }
            }
            """;

        const string sharedNet10Source = """
            namespace Shared.Types
            {
                /// <summary>ISO currency enum.</summary>
                public enum SharedCurrency { USD = 1, EUR = 2 }

                /// <summary>Monetary value from net10.0 lib.</summary>
                public class SharedMoney
                {
                    public decimal Amount { get; set; }
                    public SharedCurrency Currency { get; set; }
                }
            }
            """;

        var (sharedOldDll, _) = CompileToBytes("Shared.Types", sharedNetStdSource);
        var (sharedNewDll, sharedNewXml) = CompileToBytes("Shared.Types", sharedNet10Source);

        var nupkgBytes = BuildZipArchive(
        [
            ("lib/netstandard2.0/Shared.Types.dll", sharedOldDll),
            ("lib/net10.0/Shared.Types.dll", sharedNewDll),
            ("lib/net10.0/Shared.Types.xml", sharedNewXml),
            ("ref/net10.0/Shared.Types.dll", sharedOldDll)
        ]);

        const string ordersSource = """
            using Shared.Types;

            namespace Domain.Orders
            {
                public class InvoiceSummary
                {
                    public SharedMoney Total { get; set; } = new();
                }
            }
            """;

        var (ordersDll, _) = CompileToBytes(
            "Domain.Orders",
            ordersSource,
            extraReferences: [MetadataReference.CreateFromImage(sharedNewDll)]);

        var corruptDll = new byte[] { 0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03 };

        using var workspace = DotNetAssemblyTypeImporter.LoadWorkspace(
        [
            new DotNetUploadedFile("Domain.Orders.dll", ordersDll),
            new DotNetUploadedFile("Shared.Types.1.0.0.nupkg", nupkgBytes),
            new DotNetUploadedFile("native.dll", corruptDll)
        ]);

        Assert.True(workspace.Success);
        Assert.Equal(2, workspace.Assemblies.Count);
        Assert.Contains(workspace.LoadWarnings, w => w.Contains("native.dll"));

        var invoiceKey = workspace.GetDiscoverableTypes().Single(d => d.Name == "InvoiceSummary").Key;
        var res = workspace.ResolveSelection([invoiceKey]);
        Assert.True(res.Success);
        Assert.Empty(res.Warnings);

        var money = res.TypesToCreate.Single(t => t.Name == "SharedMoney");
        var currency = res.TypesToCreate.Single(t => t.Name == "SharedCurrency");
        // Proves lib/net10.0 won over lib/netstandard2.0 and ref/net10.0
        Assert.Equal("Monetary value from net10.0 lib.", money.Description);
        Assert.Contains(money.Properties, p => p.Name == "Currency" && p.Type.EnumTypeId == currency.Id);
        Assert.Contains(currency.EnumMembers, m => m.Name == "EUR" && m.Value == 2);
    }

    [Fact]
    public async Task SaveOrUpdateImportedTypesAsync_Sqlite_ReusesOrUpdatesInPlace_PreservingMappingLinks()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);
        var catalog = new CatalogService(factory);

        const string v1Source = """
            using System;

            namespace Billing.V1
            {
                public enum InvoiceStatus { Draft = 0, Issued = 1 }

                /// <summary>V1 invoice.</summary>
                public class Invoice
                {
                    public string InvoiceNumber { get; set; } = "";
                    public string LegacyField { get; set; } = "";
                    public InvoiceStatus Status { get; set; }
                }

                public class TargetDoc
                {
                    public string DocNumber { get; set; } = "";
                }
            }
            """;

        var (v1Dll, v1Xml) = CompileToBytes("Billing", v1Source);
        using var ws1 = DotNetAssemblyTypeImporter.LoadWorkspace(
        [
            new DotNetUploadedFile("Billing.dll", v1Dll),
            new DotNetUploadedFile("Billing.xml", v1Xml)
        ]);

        var v1InvoiceKey = ws1.GetDiscoverableTypes().Single(d => d.Name == "Invoice").Key;
        var v1TargetKey = ws1.GetDiscoverableTypes().Single(d => d.Name == "TargetDoc").Key;
        var res1 = ws1.ResolveSelection([v1InvoiceKey, v1TargetKey]);
        Assert.True(res1.Success);

        await catalog.SaveOrUpdateImportedTypesAsync(res1.TypesToCreate, res1.TypesToUpdate);

        var savedTypes = await catalog.GetTypesAsync();
        var inv1 = savedTypes.Single(t => t.Name == "Invoice");
        var target1 = savedTypes.Single(t => t.Name == "TargetDoc");
        var invNumPropId = inv1.Properties.Single(p => p.Name == "InvoiceNumber").Id;
        var targetDocPropId = target1.Properties.Single(p => p.Name == "DocNumber").Id;

        var mapping = await catalog.CreateMappingAsync("InvoiceToDoc", "Billing.V1", string.Empty, inv1.Id, target1.Id);
        mapping.GridPages[0].Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = mapping.GridPages[0].Id,
            SourcePropertyPath = invNumPropId.ToString(),
            TargetPropertyPath = targetDocPropId.ToString()
        });
        await catalog.SaveMappingGraphAsync(mapping);

        // Re-import V1 with UpdateExistingTypes = false -> reuses all existing types
        var reuseRes = ws1.ResolveSelection([v1InvoiceKey], new DotNetImportOptions
        {
            UpdateExistingTypes = false,
            ExistingCatalogTypes = savedTypes
        });
        Assert.Empty(reuseRes.TypesToCreate);
        Assert.Empty(reuseRes.TypesToUpdate);
        Assert.Equal(inv1.Id, Assert.Single(reuseRes.ReusedCatalogTypes).Id);

        // Compile V2 adding CustomerNote and InvoiceStatus.Cancelled, updating description, removing LegacyField
        const string v2Source = """
            namespace Billing.V1
            {
                public enum InvoiceStatus { Draft = 0, Issued = 1, Cancelled = 2 }

                /// <summary>V2 invoice updated.</summary>
                public class Invoice
                {
                    public string InvoiceNumber { get; set; } = "";
                    public string CustomerNote { get; set; } = "";
                    public InvoiceStatus Status { get; set; }
                }
            }
            """;

        var (v2Dll, v2Xml) = CompileToBytes("Billing", v2Source);
        using var ws2 = DotNetAssemblyTypeImporter.LoadWorkspace(
        [
            new DotNetUploadedFile("Billing.dll", v2Dll),
            new DotNetUploadedFile("Billing.xml", v2Xml)
        ]);

        var v2InvoiceKey = ws2.GetDiscoverableTypes().Single(d => d.Name == "Invoice").Key;
        var res2 = ws2.ResolveSelection([v2InvoiceKey], new DotNetImportOptions
        {
            UpdateExistingTypes = true,
            ExistingCatalogTypes = savedTypes
        });

        Assert.True(res2.Success);
        Assert.Empty(res2.TypesToCreate);
        Assert.Equal(2, res2.TypesToUpdate.Count);

        await catalog.SaveOrUpdateImportedTypesAsync(res2.TypesToCreate, res2.TypesToUpdate);

        var reloadedCatalog = await catalog.GetTypeCatalogDictionaryAsync();
        var inv2 = reloadedCatalog[inv1.Id];
        Assert.Equal("V2 invoice updated.", inv2.Description);
        Assert.Equal(invNumPropId, inv2.Properties.Single(p => p.Name == "InvoiceNumber").Id);
        Assert.Contains(inv2.Properties, p => p.Name == "CustomerNote");
        Assert.DoesNotContain(inv2.Properties, p => p.Name == "LegacyField");

        var enum2 = reloadedCatalog.Values.Single(t => t.Name == "InvoiceStatus");
        Assert.Contains(enum2.EnumMembers, m => m.Name == "Cancelled" && m.Value == 2);

        // Verify existing wire endpoint still resolves cleanly!
        var reloadedMapping = await catalog.GetMappingByIdAsync(mapping.Id);
        Assert.NotNull(reloadedMapping);
        var link = reloadedMapping!.GridPages[0].Links[0];
        var resolvedEndpoint = PropertyPathResolver.Resolve(inv2, link.SourcePropertyPath, reloadedCatalog);
        Assert.True(resolvedEndpoint.IsValid);
        Assert.Equal("InvoiceNumber", resolvedEndpoint.DisplayPath);
    }

    private static (byte[] DllBytes, byte[] XmlDocBytes) CompileToBytes(
        string assemblyName,
        string sourceCode,
        IEnumerable<MetadataReference>? extraReferences = null)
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

        if (extraReferences is not null)
        {
            references.AddRange(extraReferences);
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
            var errors = string.Join(Environment.NewLine, emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Test compilation of '{assemblyName}' failed:{Environment.NewLine}{errors}");
        }

        return (peStream.ToArray(), xmlStream.ToArray());
    }

    private static byte[] BuildZipArchive(IReadOnlyList<(string EntryPath, byte[] Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = zip.CreateEntry(path);
                using var es = entry.Open();
                es.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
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
