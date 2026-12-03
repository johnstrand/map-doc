using System.Text.Json;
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

public class CodeTypeImporterTests
{
    [Fact]
    public void DetectLanguage_IdentifiesAllTenFormatsAccurately()
    {
        foreach (var langInfo in CodeTypeImporter.GetSupportedLanguages())
        {
            var detected = CodeTypeImporter.DetectLanguage(langInfo.SampleSnippet);
            Assert.Equal(langInfo.Language, detected);
        }

        // Additional disambiguation checks
        Assert.Equal(CodeImportLanguage.Json, CodeTypeImporter.DetectLanguage("""{ "$schema": "https://json-schema.org/draft/2020-12/schema", "type": "object", "properties": { "id": { "type": "string" } } }"""));
        Assert.Equal(CodeImportLanguage.Xml, CodeTypeImporter.DetectLanguage("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:complexType name="Order"><xs:sequence><xs:element name="id" type="xs:string"/></xs:sequence></xs:complexType></xs:schema>"""));
        Assert.Equal(CodeImportLanguage.GraphQl, CodeTypeImporter.DetectLanguage("""interface Node { id: ID! }"""));
        Assert.Equal(CodeImportLanguage.TypeScript, CodeTypeImporter.DetectLanguage("""interface Node { id: string; count?: number; }"""));
        Assert.Equal(CodeImportLanguage.Java, CodeTypeImporter.DetectLanguage("""public class UserDto { private UUID id; private BigDecimal balance; }"""));
        Assert.Equal(CodeImportLanguage.CSharp, CodeTypeImporter.DetectLanguage("""public class UserDto { public Guid Id { get; set; } public decimal Balance { get; set; } }"""));
    }

    [Fact]
    public void CSharpImporter_HandlesClassesRecordsNestedTypesEnumsAttributesAndInheritance()
    {
        const string code = """
        namespace Acme.Billing;

        public enum InvoiceStatus { Draft, Issued, Paid }

        public abstract class EntityBase
        {
            public Guid Id { get; set; }
            public DateTimeOffset CreatedAt { get; set; }
        }

        /// <summary>Primary customer invoice model.</summary>
        public class Invoice : EntityBase
        {
            [JsonPropertyName("invoice_number")]
            [Required]
            public required string InvoiceNumber { get; set; }

            [EmailAddress]
            public string? BillingEmail { get; set; }

            public DateOnly? DueDate { get; set; }
            public TimeSpan GracePeriod { get; set; }
            public InvoiceStatus Status { get; set; }
            public decimal Total { get; set; }
            public byte[]? PdfAttachment { get; set; }
            public List<string?> Tags { get; set; } = [];
            public List<InvoiceLine> Lines { get; set; } = [];

            public class Metadata
            {
                public string SourceSystem { get; set; } = "";
            }
            public Metadata? Meta { get; set; }
        }

        public record InvoiceLine(string Sku, int Quantity, decimal UnitPrice, string? Note = null);
        """;

        var res = CodeTypeImporter.Import(code);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.CSharp, res.DetectedLanguage);
        Assert.Empty(res.Warnings);

        var invoice = res.GeneratedTypes.Single(t => t.Name == "Invoice");
        Assert.Equal("Acme.Billing", invoice.Namespace);
        Assert.Equal("Primary customer invoice model.", invoice.Description);

        // Inherited from EntityBase
        var idProp = invoice.Properties.Single(p => p.Name == "Id");
        Assert.Equal(StringSubtype.Uuid, idProp.Type.StringSubtype);
        Assert.Equal(StringSubtype.DateTime, invoice.Properties.Single(p => p.Name == "CreatedAt").Type.StringSubtype);

        // Attributes & subtypes
        var invNum = invoice.Properties.Single(p => p.Name == "invoice_number");
        Assert.False(invNum.IsOptional);
        var email = invoice.Properties.Single(p => p.Name == "BillingEmail");
        Assert.True(email.IsNullable);
        Assert.Equal(StringSubtype.Email, email.Type.StringSubtype);
        Assert.Equal(StringSubtype.Date, invoice.Properties.Single(p => p.Name == "DueDate").Type.StringSubtype);
        Assert.Equal(StringSubtype.Duration, invoice.Properties.Single(p => p.Name == "GracePeriod").Type.StringSubtype);

        var invStatusEnum = res.GeneratedTypes.Single(t => t.Name == "InvoiceStatus");
        Assert.Equal(TypeDefinitionKind.Enum, invStatusEnum.Kind);
        Assert.Collection(invStatusEnum.EnumMembers,
            m => { Assert.Equal("Draft", m.Name); Assert.Equal(0, m.Value); },
            m => { Assert.Equal("Issued", m.Name); Assert.Equal(1, m.Value); },
            m => { Assert.Equal("Paid", m.Name); Assert.Equal(2, m.Value); });

        var status = invoice.Properties.Single(p => p.Name == "Status");
        Assert.Equal(BaseTypeKind.Enum, status.Type.BaseKind);
        Assert.Equal(invStatusEnum.Id, status.Type.EnumTypeId);

        var pdf = invoice.Properties.Single(p => p.Name == "PdfAttachment");
        Assert.Equal(StringSubtype.Base64, pdf.Type.StringSubtype);
        Assert.True(pdf.IsNullable);

        var tags = invoice.Properties.Single(p => p.Name == "Tags");
        Assert.Equal(BaseTypeKind.Array, tags.Type.BaseKind);
        Assert.True(tags.Type.ElementIsNullable);

        var linesProp = invoice.Properties.Single(p => p.Name == "Lines");
        var lineType = res.GeneratedTypes.Single(t => t.Name == "InvoiceLine");
        Assert.Equal(lineType.Id, linesProp.Type.ElementType!.ObjectTypeId);
        Assert.Equal(lineType.Id, linesProp.ReferencedTypeId);
        Assert.True(lineType.Properties.Single(p => p.Name == "Note").IsOptional);
        Assert.True(lineType.Properties.Single(p => p.Name == "Note").IsNullable);

        // Nested class
        var metaType = res.GeneratedTypes.Single(t => t.Name == "Metadata");
        Assert.Equal(metaType.Id, invoice.Properties.Single(p => p.Name == "Meta").Type.ObjectTypeId);
    }

    [Fact]
    public void CSharpImporter_HandlesBarePropertiesFallback()
    {
        const string code = """
        public Guid OrderId { get; set; }
        public string? CustomerName { get; set; }
        public decimal Total { get; set; }
        """;

        var res = CodeTypeImporter.Import(code, CodeImportLanguage.Auto, new CodeImportOptions
        {
            FallbackRootTypeName = "OrderSnippet",
            TargetNamespace = "Orders"
        });

        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.CSharp, res.DetectedLanguage);
        Assert.Single(res.GeneratedTypes);
        Assert.Equal("Orders.OrderSnippet", res.RootType!.QualifiedName);
        Assert.Equal(3, res.RootType.Properties.Count);
    }

    [Fact]
    public void TypeScriptImporter_HandlesInterfacesTypesInlineObjectsUnionsAndInheritance()
    {
        const string code = """
        export type Currency = 'USD' | 'EUR' | 'GBP';

        export interface BaseRecord {
          id: string;
        }

        /** Sales quote interface */
        export interface SalesQuote extends BaseRecord {
          quoteNumber: string;
          expiresAt?: Date | null;
          currency: Currency;
          status: 'draft' | 'sent';
          shipping: {
            city: string;
            zip?: string;
          };
          tags: (string | null)[];
          lines: Array<QuoteLine>;
        }

        export type QuoteLine = {
          sku: string;
          qty: number;
        };

        export class QuoteSummary {
          constructor(public readonly id: string, public total: number) {}
          notes?: string;
        }
        """;

        var res = CodeTypeImporter.Import(code, CodeImportLanguage.Auto, new CodeImportOptions { TargetNamespace = "Sales" });
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.TypeScript, res.DetectedLanguage);

        var quote = res.GeneratedTypes.Single(t => t.Name == "SalesQuote");
        Assert.Equal("Sales quote interface", quote.Description);
        Assert.Contains(quote.Properties, p => p.Name == "id"); // inherited from BaseRecord

        var expires = quote.Properties.Single(p => p.Name == "expiresAt");
        Assert.True(expires.IsOptional);
        Assert.True(expires.IsNullable);
        Assert.Equal(StringSubtype.DateTime, expires.Type.StringSubtype);

        var currency = quote.Properties.Single(p => p.Name == "currency");
        Assert.Equal(StringSubtype.Custom, currency.Type.StringSubtype);
        Assert.Equal("Currency", currency.Type.CustomSubtype);

        var status = quote.Properties.Single(p => p.Name == "status");
        Assert.Contains("draft, sent", status.Description);

        // Inline nested object
        var shippingType = res.GeneratedTypes.Single(t => t.Name == "SalesQuoteShipping");
        Assert.Equal(shippingType.Id, quote.Properties.Single(p => p.Name == "shipping").Type.ObjectTypeId);
        Assert.True(shippingType.Properties.Single(p => p.Name == "zip").IsOptional);

        var tags = quote.Properties.Single(p => p.Name == "tags");
        Assert.Equal(BaseTypeKind.Array, tags.Type.BaseKind);
        Assert.True(tags.Type.ElementIsNullable);

        var lineType = res.GeneratedTypes.Single(t => t.Name == "QuoteLine");
        Assert.Equal(lineType.Id, quote.Properties.Single(p => p.Name == "lines").Type.ElementType!.ObjectTypeId);

        var summary = res.GeneratedTypes.Single(t => t.Name == "QuoteSummary");
        Assert.Equal(3, summary.Properties.Count);
    }

    [Fact]
    public void SqlDdlImporter_ParsesMultipleTablesColumnsConstraintsAndTypes()
    {
        const string sql = """
        CREATE TABLE [sales].[Orders] (
            [OrderId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
            [OrderDate] DATETIME2 NOT NULL,
            [DueDate] DATE NULL,
            [TotalAmount] DECIMAL(18, 2) NOT NULL DEFAULT 0,
            [IsApproved] BIT NOT NULL, -- Approval flag
            [PayloadHash] VARBINARY(64) NULL,
            CONSTRAINT [PK_Orders] PRIMARY KEY ([OrderId])
        );

        CREATE TABLE public.order_tags (
            order_id UUID NOT NULL,
            tags TEXT[] NOT NULL
        );
        """;

        var res = CodeTypeImporter.Import(sql);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.SqlDdl, res.DetectedLanguage);
        Assert.Equal(2, res.GeneratedTypes.Count);

        var orders = res.GeneratedTypes[0];
        Assert.Equal("sales.Orders", orders.QualifiedName);
        Assert.Equal(6, orders.Properties.Count);
        Assert.Equal(StringSubtype.Uuid, orders.Properties.Single(p => p.Name == "OrderId").Type.StringSubtype);
        Assert.False(orders.Properties.Single(p => p.Name == "OrderId").IsNullable);
        Assert.True(orders.Properties.Single(p => p.Name == "DueDate").IsNullable);
        Assert.True(orders.Properties.Single(p => p.Name == "TotalAmount").IsOptional);
        Assert.Equal(NumberSubtype.Decimal, orders.Properties.Single(p => p.Name == "TotalAmount").Type.NumberSubtype);
        Assert.Equal("Approval flag", orders.Properties.Single(p => p.Name == "IsApproved").Description);
        Assert.Equal(StringSubtype.Base64, orders.Properties.Single(p => p.Name == "PayloadHash").Type.StringSubtype);

        var orderTags = res.GeneratedTypes[1];
        Assert.Equal("public.order_tags", orderTags.QualifiedName);
        var tagsProp = orderTags.Properties.Single(p => p.Name == "tags");
        Assert.Equal(BaseTypeKind.Array, tagsProp.Type.BaseKind);
        Assert.Equal(BaseTypeKind.String, tagsProp.Type.ElementType!.BaseKind);
    }

    [Fact]
    public void PythonImporter_ParsesDataclassesPydanticModelsEnumsAndInheritance()
    {
        const string py = """"
        from datetime import datetime
        from decimal import Decimal
        from enum import StrEnum
        from typing import Optional
        from uuid import UUID
        from pydantic import BaseModel, EmailStr, Field

        class Priority(StrEnum):
            LOW = "low"
            HIGH = "high"

        class BaseAudit(BaseModel):
            created_at: datetime

        class SupportTicket(BaseAudit):
            """Customer support ticket model."""
            ticket_id: UUID
            requester_email: EmailStr = Field(alias="requesterEmail", description="Contact email")
            priority: Priority = Priority.LOW
            summary: Optional[str] = None
            amount_refunded: Decimal | None = None
            attachments: list["TicketAttachment"] = []

        class TicketAttachment(BaseModel):
            filename: str
            content: bytes
        """";

        var res = CodeTypeImporter.Import(py);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.Python, res.DetectedLanguage);

        var ticket = res.GeneratedTypes.Single(t => t.Name == "SupportTicket");
        Assert.Equal("Customer support ticket model.", ticket.Description);
        Assert.Contains(ticket.Properties, p => p.Name == "created_at"); // inherited from BaseAudit

        var email = ticket.Properties.Single(p => p.Name == "requesterEmail");
        Assert.Equal(StringSubtype.Email, email.Type.StringSubtype);
        Assert.Equal("Contact email", email.Description);

        var priority = ticket.Properties.Single(p => p.Name == "priority");
        Assert.Equal(StringSubtype.Custom, priority.Type.StringSubtype);
        Assert.True(priority.IsOptional);

        var summary = ticket.Properties.Single(p => p.Name == "summary");
        Assert.True(summary.IsNullable);
        Assert.True(summary.IsOptional);

        var refund = ticket.Properties.Single(p => p.Name == "amount_refunded");
        Assert.True(refund.IsNullable);
        Assert.Equal(NumberSubtype.Decimal, refund.Type.NumberSubtype);

        var attType = res.GeneratedTypes.Single(t => t.Name == "TicketAttachment");
        Assert.Equal(attType.Id, ticket.Properties.Single(p => p.Name == "attachments").Type.ElementType!.ObjectTypeId);
        Assert.Equal(StringSubtype.Base64, attType.Properties.Single(p => p.Name == "content").Type.StringSubtype);
    }

    [Fact]
    public void GoImporter_ParsesStructsTagsPointersSlicesAndInlineStructs()
    {
        const string go = """
        package shipping

        import (
            "time"
            "github.com/google/uuid"
        )

        // Shipment represents an outbound parcel.
        type Shipment struct {
            ID        uuid.UUID `json:"id"`
            ShippedAt time.Time `json:"shipped_at"`
            WeightKg  float64   `json:"weight_kg"`
            Notes     *string   `json:"notes,omitempty"`
            Internal  string    `json:"-"`
            RawLabel  []byte    `json:"raw_label"`
            Tags      []string  `json:"tags"`
            Origin    struct {
                City string `json:"city"`
            } `json:"origin"`
        }
        """;

        var res = CodeTypeImporter.Import(go);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.Go, res.DetectedLanguage);
        Assert.Equal(2, res.GeneratedTypes.Count);

        var shipment = res.GeneratedTypes.Single(t => t.Name == "Shipment");
        Assert.Equal("shipping", shipment.Namespace);
        Assert.DoesNotContain(shipment.Properties, p => p.Name == "Internal");
        Assert.Equal(StringSubtype.Uuid, shipment.Properties.Single(p => p.Name == "id").Type.StringSubtype);
        Assert.Equal(StringSubtype.DateTime, shipment.Properties.Single(p => p.Name == "shipped_at").Type.StringSubtype);
        Assert.Equal(NumberSubtype.Double, shipment.Properties.Single(p => p.Name == "weight_kg").Type.NumberSubtype);

        var notes = shipment.Properties.Single(p => p.Name == "notes");
        Assert.True(notes.IsNullable);
        Assert.True(notes.IsOptional);

        Assert.Equal(StringSubtype.Base64, shipment.Properties.Single(p => p.Name == "raw_label").Type.StringSubtype);
        Assert.Equal(BaseTypeKind.Array, shipment.Properties.Single(p => p.Name == "tags").Type.BaseKind);

        var originType = res.GeneratedTypes.Single(t => t.Name == "ShipmentOrigin");
        Assert.Equal(originType.Id, shipment.Properties.Single(p => p.Name == "origin").Type.ObjectTypeId);
    }

    [Fact]
    public void XmlAndXsdImporter_ParsesSampleXmlAndXsdSchemas()
    {
        const string sampleXml = """
        <OrderDoc version="2" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <OrderId>550e8400-e29b-41d4-a716-446655440000</OrderId>
          <PlacedAt>2026-11-12T10:15:30Z</PlacedAt>
          <Total>99.50</Total>
          <Cancelled xsi:nil="true" />
          <Customer>
            <Email>alice@example.com</Email>
          </Customer>
          <Line>
            <Sku>A1</Sku>
            <Qty>2</Qty>
          </Line>
          <Line>
            <Sku>B2</Sku>
            <Qty>1</Qty>
            <DiscountCode>PROMO</DiscountCode>
          </Line>
        </OrderDoc>
        """;

        var xmlRes = CodeTypeImporter.Import(sampleXml);
        Assert.True(xmlRes.Success);
        Assert.Equal(CodeImportLanguage.Xml, xmlRes.DetectedLanguage);
        Assert.Equal("Sample XML", xmlRes.DetectedMode);

        var root = xmlRes.RootType!;
        Assert.Equal("OrderDoc", root.Name);
        Assert.Equal(NumberSubtype.Int32, root.Properties.Single(p => p.Name == "version").Type.NumberSubtype);
        Assert.Equal(StringSubtype.Uuid, root.Properties.Single(p => p.Name == "OrderId").Type.StringSubtype);
        Assert.True(root.Properties.Single(p => p.Name == "Cancelled").IsNullable);

        var lineType = xmlRes.GeneratedTypes.Single(t => t.Name == "OrderDocLine");
        Assert.False(lineType.Properties.Single(p => p.Name == "Sku").IsOptional);
        Assert.True(lineType.Properties.Single(p => p.Name == "DiscountCode").IsOptional);

        const string xsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="PurchaseOrder">
            <xs:complexType>
              <xs:sequence>
                <xs:element name="OrderDate" type="xs:date" minOccurs="0" />
                <xs:element name="Items" type="OrderItemType" maxOccurs="unbounded" />
              </xs:sequence>
              <xs:attribute name="currency" type="xs:string" use="required" />
            </xs:complexType>
          </xs:element>
          <xs:complexType name="OrderItemType">
            <xs:sequence>
              <xs:element name="Sku" type="xs:string" />
              <xs:element name="Amount" type="xs:decimal" nillable="true" />
            </xs:sequence>
          </xs:complexType>
        </xs:schema>
        """;

        var xsdRes = CodeTypeImporter.Import(xsd);
        Assert.True(xsdRes.Success);
        Assert.Equal("XSD Schema", xsdRes.DetectedMode);
        var po = xsdRes.GeneratedTypes.Single(t => t.Name == "PurchaseOrder");
        Assert.False(po.Properties.Single(p => p.Name == "currency").IsOptional);
        Assert.True(po.Properties.Single(p => p.Name == "OrderDate").IsOptional);
        Assert.Equal(StringSubtype.Date, po.Properties.Single(p => p.Name == "OrderDate").Type.StringSubtype);
        var itemsProp = po.Properties.Single(p => p.Name == "Items");
        Assert.Equal(BaseTypeKind.Array, itemsProp.Type.BaseKind);
        var itemType = xsdRes.GeneratedTypes.Single(t => t.Name == "OrderItemType");
        Assert.Equal(itemType.Id, itemsProp.Type.ElementType!.ObjectTypeId);
        Assert.True(itemType.Properties.Single(p => p.Name == "Amount").IsNullable);
    }

    [Fact]
    public void GraphQlImporter_ParsesTypesInputsEnumsAndNonNullSemantics()
    {
        const string gql = """"
        enum Role { ADMIN MEMBER }

        """A registered user account."""
        type User {
          id: ID!
          email: Email!
          age: Int
          role: Role!
          posts(limit: Int = 10): [Post!]!
        }

        input Post {
          title: String!
          rating: Float
        }
        """";

        var res = CodeTypeImporter.Import(gql);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.GraphQl, res.DetectedLanguage);

        var user = res.GeneratedTypes.Single(t => t.Name == "User");
        Assert.Equal("A registered user account.", user.Description);
        Assert.False(user.Properties.Single(p => p.Name == "id").IsNullable);
        Assert.Equal(StringSubtype.Email, user.Properties.Single(p => p.Name == "email").Type.StringSubtype);
        Assert.True(user.Properties.Single(p => p.Name == "age").IsNullable);

        var posts = user.Properties.Single(p => p.Name == "posts");
        Assert.Equal(BaseTypeKind.Array, posts.Type.BaseKind);
        Assert.False(posts.Type.IsScalar);
        Assert.False(posts.IsNullable);
        Assert.False(posts.Type.ElementIsNullable);
        var postType = res.GeneratedTypes.Single(t => t.Name == "Post");
        Assert.Equal(postType.Id, posts.Type.ElementType!.ObjectTypeId);
    }

    [Fact]
    public void JavaImporter_ParsesClassesRecordsAnnotationsAndOptional()
    {
        const string java = """
        package com.acme.crm;

        import java.math.BigDecimal;
        import java.time.LocalDate;
        import java.util.List;
        import java.util.Optional;
        import java.util.UUID;

        public class Customer {
            @NotNull
            private UUID id;

            @JsonProperty("full_name")
            private String fullName;

            private int loyaltyPoints;
            private Integer tier;
            private LocalDate birthDate;
            private BigDecimal creditLimit;
            private Optional<String> nickname;
            private List<String> tags;
            private byte[] avatar;
        }
        """;

        var res = CodeTypeImporter.Import(java);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.Java, res.DetectedLanguage);

        var customer = res.RootType!;
        Assert.Equal("com.acme.crm", customer.Namespace);
        Assert.False(customer.Properties.Single(p => p.Name == "id").IsNullable);
        Assert.Equal(StringSubtype.Uuid, customer.Properties.Single(p => p.Name == "id").Type.StringSubtype);
        Assert.Contains(customer.Properties, p => p.Name == "full_name");
        Assert.False(customer.Properties.Single(p => p.Name == "loyaltyPoints").IsNullable);
        Assert.True(customer.Properties.Single(p => p.Name == "tier").IsNullable);
        Assert.Equal(StringSubtype.Date, customer.Properties.Single(p => p.Name == "birthDate").Type.StringSubtype);
        Assert.Equal(NumberSubtype.Decimal, customer.Properties.Single(p => p.Name == "creditLimit").Type.NumberSubtype);
        Assert.True(customer.Properties.Single(p => p.Name == "nickname").IsNullable);
        Assert.True(customer.Properties.Single(p => p.Name == "nickname").IsOptional);
        Assert.Equal(BaseTypeKind.Array, customer.Properties.Single(p => p.Name == "tags").Type.BaseKind);
        Assert.Equal(StringSubtype.Base64, customer.Properties.Single(p => p.Name == "avatar").Type.StringSubtype);
    }

    [Fact]
    public void ProtobufImporter_ParsesMessagesOneofRepeatedMapsAndWellKnownTypes()
    {
        const string proto = """
        syntax = "proto3";
        package orders.v1;

        enum OrderState {
          ORDER_STATE_UNSPECIFIED = 0;
          ORDER_STATE_CONFIRMED = 1;
        }

        message OrderEvent {
          string event_id = 1;
          google.protobuf.Timestamp occurred_at = 2;
          OrderState state = 3;
          repeated LineItem items = 4;
          map<string, string> attributes = 5;
          oneof detail {
            string reason = 6;
            int64 retry_after_ms = 7;
          }

          message LineItem {
            string sku = 1;
            int32 qty = 2;
          }
        }
        """;

        var res = CodeTypeImporter.Import(proto);
        Assert.True(res.Success);
        Assert.Equal(CodeImportLanguage.Protobuf, res.DetectedLanguage);

        var evt = res.GeneratedTypes.Single(t => t.Name == "OrderEvent");
        Assert.Equal("orders.v1", evt.Namespace);
        Assert.Equal(StringSubtype.DateTime, evt.Properties.Single(p => p.Name == "occurred_at").Type.StringSubtype);
        Assert.Equal(StringSubtype.Custom, evt.Properties.Single(p => p.Name == "state").Type.StringSubtype);
        Assert.Equal(BaseTypeKind.Object, evt.Properties.Single(p => p.Name == "attributes").Type.BaseKind);
        Assert.True(evt.Properties.Single(p => p.Name == "reason").IsOptional);
        Assert.Equal(NumberSubtype.Int64, evt.Properties.Single(p => p.Name == "retry_after_ms").Type.NumberSubtype);

        var lineItem = res.GeneratedTypes.Single(t => t.Name == "LineItem");
        Assert.Equal(lineItem.Id, evt.Properties.Single(p => p.Name == "items").Type.ElementType!.ObjectTypeId);
    }

    [Fact]
    public void CodeTypeImporter_LinksExistingCatalogTypes_AndWarnsOnUnresolvedTypes()
    {
        var existingAddress = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Address",
            Namespace = "Shared"
        };

        const string ts = """
        interface Customer {
          homeAddress: Address;
          externalProfile: UnknownExternalDto;
        }
        """;

        var res = CodeTypeImporter.Import(ts, CodeImportLanguage.TypeScript, new CodeImportOptions
        {
            TargetNamespace = "CRM",
            ExistingCatalogTypes = [existingAddress]
        });

        Assert.True(res.Success);
        var customer = res.RootType!;

        var homeAddr = customer.Properties.Single(p => p.Name == "homeAddress");
        Assert.Equal(existingAddress.Id, homeAddr.Type.ObjectTypeId);
        Assert.Equal(existingAddress.Id, homeAddr.ReferencedTypeId);

        var extProp = customer.Properties.Single(p => p.Name == "externalProfile");
        Assert.Null(extProp.Type.ObjectTypeId);
        Assert.Single(res.Warnings);
        Assert.Contains("UnknownExternalDto", res.Warnings[0]);
    }

    [Fact]
    public async Task CodeTypeImporter_SelfReferentialAndMutualRecursion_PersistsToSqlite()
    {
        const string cs = """
        namespace Org;

        public class Employee
        {
            public Guid Id { get; set; }
            public string Name { get; set; } = "";
            public Employee? Manager { get; set; }
            public List<Employee> DirectReports { get; set; } = [];
            public Department? Department { get; set; }
        }

        public class Department
        {
            public string Code { get; set; } = "";
            public Employee? Lead { get; set; }
        }
        """;

        var res = CodeTypeImporter.Import(cs);
        Assert.True(res.Success);
        Assert.Equal(2, res.GeneratedTypes.Count);

        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);

        var catalog = new CatalogService(factory);
        await catalog.SaveImportedTypesAsync(res.GeneratedTypes);

        var savedTypes = await catalog.GetTypesAsync();
        Assert.Equal(2, savedTypes.Count);
        var savedEmp = savedTypes.Single(t => t.Name == "Employee");
        var savedDept = savedTypes.Single(t => t.Name == "Department");

        Assert.Equal(savedEmp.Id, savedEmp.Properties.Single(p => p.Name == "Manager").ReferencedTypeId);
        Assert.Equal(savedEmp.Id, savedEmp.Properties.Single(p => p.Name == "DirectReports").ReferencedTypeId);
        Assert.Equal(savedDept.Id, savedEmp.Properties.Single(p => p.Name == "Department").ReferencedTypeId);
        Assert.Equal(savedEmp.Id, savedDept.Properties.Single(p => p.Name == "Lead").ReferencedTypeId);
    }

    [Fact]
    public void CodeTypeImporter_ReturnsClearErrorsOnEmptyOrInvalidInputs()
    {
        var empty = CodeTypeImporter.Import("   ");
        Assert.False(empty.Success);
        Assert.NotNull(empty.ErrorMessage);

        var badXml = CodeTypeImporter.Import("<Order><Unclosed></Order>", CodeImportLanguage.Xml);
        Assert.False(badXml.Success);
        Assert.Contains("Invalid XML", badXml.ErrorMessage);

        var enumOnly = CodeTypeImporter.Import("public enum Color { Red, Green, Blue }", CodeImportLanguage.CSharp);
        Assert.True(enumOnly.Success);
        var color = Assert.Single(enumOnly.GeneratedTypes);
        Assert.Equal(TypeDefinitionKind.Enum, color.Kind);
        Assert.Equal(3, color.EnumMembers.Count);
    }

    [Fact]
    public async Task CSharpEnums_FirstClassValues_Persistence_Validation_AndSpecExport_Work()
    {
        const string code = """
        namespace Security;

        /// <summary>Permission flags for resources.</summary>
        [Flags]
        public enum Permissions : byte
        {
            None = 0,
            /// <summary>Allows reading items.</summary>
            Read = 1 << 0,
            Write = 0b0010,
            Delete = 0x04,
            ReadWrite = Read | Write,
            Custom = 10,
            NextAuto,
            Neg = -1
        }
        """;

        Assert.Equal(CodeImportLanguage.CSharp, CodeTypeImporter.DetectLanguage(code));
        var res = CodeTypeImporter.Import(code);
        Assert.True(res.Success, res.ErrorMessage);
        var perms = Assert.Single(res.GeneratedTypes);
        Assert.True(perms.IsEnum);
        Assert.True(perms.IsFlagsEnum);
        Assert.Equal("Security", perms.Namespace);
        Assert.Equal("Permission flags for resources.", perms.Description);

        Assert.Equal(
            [("None", 0L), ("Read", 1L), ("Write", 2L), ("Delete", 4L), ("ReadWrite", 3L), ("Custom", 10L), ("NextAuto", 11L), ("Neg", -1L)],
            perms.EnumMembers.Select(m => (m.Name, m.Value)).ToList());
        Assert.Equal("Allows reading items.", perms.EnumMembers.Single(m => m.Name == "Read").Description);

        // Persist in SQLite and reference from an Object type
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);
        var catalog = new CatalogService(factory);

        await catalog.SaveImportedTypesAsync(res.GeneratedTypes);

        var otherEnum = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Kind = TypeDefinitionKind.Enum,
            Name = "OtherStatus",
            Namespace = "Security",
            EnumMembers = [new EnumMemberDefinition { Name = "Open", Value = 1 }]
        });

        var srcType = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "SourceDoc",
            Namespace = "Security",
            Properties =
            [
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "perms", Type = TypeDescriptor.EnumOf(perms.Id) },
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "flagBool", Type = TypeDescriptor.ScalarBoolean() }
            ]
        });

        var tgtType = await catalog.SaveTypeAsync(new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = "TargetDoc",
            Namespace = "Security",
            Properties =
            [
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "samePerms", Type = TypeDescriptor.EnumOf(perms.Id) },
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "otherStatus", Type = TypeDescriptor.EnumOf(otherEnum.Id) },
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "label", Type = TypeDescriptor.ScalarString() },
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "code", Type = TypeDescriptor.ScalarNumber(NumberSubtype.Int32) },
                new PropertyDefinition { Id = Guid.NewGuid(), Name = "flagBool", Type = TypeDescriptor.ScalarBoolean() }
            ]
        });

        // Deletion protection prevents deleting an Enum referenced by a property
        var (deleted, reasons) = await catalog.DeleteTypeAsync(perms.Id);
        Assert.False(deleted);
        Assert.Contains(reasons, r => r.Contains("SourceDoc.perms"));

        // Bundle export/import round-trip preserves Enum members
        var bundle = await catalog.ExportBundleAsync();
        var exportedPerms = bundle.Types.Single(t => t.Id == perms.Id);
        Assert.True(exportedPerms.IsEnum);
        Assert.True(exportedPerms.IsFlagsEnum);
        Assert.Equal(8, exportedPerms.EnumMembers.Count);

        // MappingValidator enum compatibility rules
        var typeDict = (await catalog.GetTypeCatalogDictionaryAsync());
        var typeNames = typeDict.ToDictionary(k => k.Key, v => v.Value.Name);

        Assert.Equal(ValidationSeverity.Valid,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.EnumOf(perms.Id), typeNames).Severity);
        Assert.Equal(ValidationSeverity.Warning,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.EnumOf(otherEnum.Id), typeNames).Severity);
        Assert.Equal(ValidationSeverity.Warning,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.ScalarString(), typeNames).Severity);
        Assert.Equal(ValidationSeverity.Warning,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.ScalarNumber(NumberSubtype.Int32), typeNames).Severity);
        Assert.Equal(ValidationSeverity.Error,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.ScalarBoolean(), typeNames).Severity);
        Assert.Equal(ValidationSeverity.Error,
            MappingValidator.EvaluateConcreteTypes(TypeDescriptor.EnumOf(perms.Id), TypeDescriptor.ObjectOf(srcType.Id), typeNames).Severity);

        // Functoid AnyScalar accepts Enum
        var concatFn = (await catalog.GetFunctoidsAsync()).First(f => f.Inputs.Any(i => i.TypeSpec.Wildcard == PortWildcardKind.AnyScalar));
        var mapping = await catalog.CreateMappingAsync("EnumMapTest", "Security", "", srcType.Id, tgtType.Id);
        var page = mapping.GridPages.Single();
        page.FunctoidInstances.Add(new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            FunctoidDefinitionId = concatFn.Id,
            FunctoidDefinition = concatFn
        });
        var inst = page.FunctoidInstances.Single();
        page.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            SourcePropertyPath = srcType.Properties[0].Id.ToString(),
            TargetFunctoidInstanceId = inst.Id,
            TargetInputIndex = 0
        });
        page.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            SourceFunctoidInstanceId = inst.Id,
            TargetPropertyPath = tgtType.Properties.Single(p => p.Name == "label").Id.ToString()
        });
        var report = MappingValidator.Validate(mapping, typeDict, await catalog.GetFunctoidCatalogDictionaryAsync());
        Assert.Equal(0, report.ErrorCount);

        // Spec Exporter: JSON Schema preview & Markdown/HTML Enum Definitions
        var enumSchemaJson = MappingSpecExporter.GenerateJsonSchemaPreview(perms, typeDict);
        using (var doc = JsonDocument.Parse(enumSchemaJson))
        {
            Assert.Equal("integer", doc.RootElement.GetProperty("type").GetString());
            Assert.True(doc.RootElement.GetProperty("x-flags").GetBoolean());
            Assert.Equal(8, doc.RootElement.GetProperty("enum").GetArrayLength());
            Assert.Equal("None", doc.RootElement.GetProperty("x-enumNames")[0].GetString());
        }

        var md = MappingSpecExporter.ExportMarkdown(mapping, typeDict, await catalog.GetFunctoidCatalogDictionaryAsync());
        Assert.Contains("## Enum Definitions", md);
        Assert.Contains("`ReadWrite` | `3`", md);

        var html = MappingSpecExporter.ExportHtml(mapping, typeDict, await catalog.GetFunctoidCatalogDictionaryAsync());
        Assert.Contains("<h2>Enum Definitions</h2>", html);
        Assert.Contains("<code>ReadWrite</code>", html);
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
