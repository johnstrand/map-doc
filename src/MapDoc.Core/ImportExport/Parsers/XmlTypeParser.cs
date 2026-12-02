using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed class XmlTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.Xml;

    private static readonly XNamespace XsNs = "http://www.w3.org/2001/XMLSchema";
    private static readonly XNamespace XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(code, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Xml,
                ErrorMessage = $"Invalid XML syntax: {ex.Message}"
            };
        }

        if (doc.Root is null)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Xml,
                ErrorMessage = "XML document has no root element."
            };
        }

        var ns = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, null);

        if (doc.Root.Name.Namespace == XsNs || doc.Root.Name.LocalName.Equals("schema", StringComparison.OrdinalIgnoreCase))
        {
            return ParseXsdSchema(doc.Root, options.FallbackRootTypeName, ns, options.ExistingCatalogTypes);
        }

        return ParseSampleXml(doc.Root, options.FallbackRootTypeName, ns);
    }

    private static CodeImportResult ParseXsdSchema(
        XElement schemaRoot,
        string fallbackRootName,
        string ns,
        IReadOnlyList<TypeDefinition>? existingCatalog)
    {
        var generated = new List<TypeDefinition>();
        var complexTypesByName = new Dictionary<string, (TypeDefinition TypeDef, XElement SchemaEl)>(StringComparer.OrdinalIgnoreCase);
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: named complexTypes
        foreach (var ct in schemaRoot.Elements().Where(e => e.Name.LocalName == "complexType"))
        {
            var rawName = ct.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(rawName)) continue;
            var name = CodeImportHelpers.EnsureUniqueName(JsonTypeImporter.ToPascalIdentifier(rawName), generated);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = name,
                Namespace = ns,
                Description = ExtractXsdDocumentation(ct)
            };
            generated.Add(typeDef);
            complexTypesByName[rawName] = (typeDef, ct);
            localTypesByName[rawName] = typeDef;
            localTypesByName[name] = typeDef;
        }

        // Top-level elements with inline complexType (or referencing a complexType)
        var topElements = schemaRoot.Elements().Where(e => e.Name.LocalName == "element").ToList();
        var inlineTopTypes = new List<(TypeDefinition TypeDef, XElement ComplexEl)>();
        foreach (var el in topElements)
        {
            var inlineCt = el.Elements().FirstOrDefault(c => c.Name.LocalName == "complexType");
            if (inlineCt is null) continue;

            var elName = el.Attribute("name")?.Value ?? fallbackRootName;
            var typeName = CodeImportHelpers.EnsureUniqueName(JsonTypeImporter.ToPascalIdentifier(elName), generated);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = typeName,
                Namespace = ns,
                Description = ExtractXsdDocumentation(el)
            };
            generated.Insert(0, typeDef);
            localTypesByName[elName] = typeDef;
            localTypesByName[typeName] = typeDef;
            inlineTopTypes.Add((typeDef, inlineCt));
        }

        if (generated.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Xml,
                ErrorMessage = "No XSD complexType or structured element definitions were found."
            };
        }

        var warnings = new List<string>();

        foreach (var (_, (td, ctEl)) in complexTypesByName)
        {
            PopulateXsdComplexType(ctEl, td, ns, generated, localTypesByName, existingCatalog, warnings);
        }

        foreach (var (td, ctEl) in inlineTopTypes)
        {
            PopulateXsdComplexType(ctEl, td, ns, generated, localTypesByName, existingCatalog, warnings);
        }

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Xml,
            DetectedMode = "XSD Schema",
            GeneratedTypes = generated,
            Warnings = warnings
        };
    }

    private static void PopulateXsdComplexType(
        XElement complexEl,
        TypeDefinition ownerType,
        string ns,
        List<TypeDefinition> generated,
        Dictionary<string, TypeDefinition> localTypesByName,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        // Attributes on complexType or simpleContent/extension
        foreach (var attr in complexEl.Descendants().Where(e => e.Name.LocalName == "attribute"))
        {
            // Only attributes belonging to this complexType (not nested inline complexTypes)
            if (attr.Ancestors().FirstOrDefault(a => a.Name.LocalName == "complexType") != complexEl) continue;
            var attrName = attr.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(attrName)) continue;

            var use = attr.Attribute("use")?.Value ?? "optional";
            var typeAttr = attr.Attribute("type")?.Value ?? "xs:string";
            var desc = MapXsdType(typeAttr, ownerType.Name, attrName, ns, localTypesByName, existingCatalog, warnings);

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = attrName,
                Description = ExtractXsdDocumentation(attr),
                Type = desc,
                IsOptional = !string.Equals(use, "required", StringComparison.OrdinalIgnoreCase),
                IsNullable = !string.Equals(use, "required", StringComparison.OrdinalIgnoreCase)
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }

        // Child elements directly under sequence/all/choice of this complexType
        foreach (var childEl in complexEl.Descendants().Where(e => e.Name.LocalName == "element"))
        {
            if (childEl.Ancestors().FirstOrDefault(a => a.Name.LocalName == "complexType") != complexEl) continue;

            var elName = childEl.Attribute("name")?.Value ?? childEl.Attribute("ref")?.Value;
            if (string.IsNullOrWhiteSpace(elName)) continue;
            elName = StripXmlPrefix(elName);

            var minOccurs = childEl.Attribute("minOccurs")?.Value ?? "1";
            var maxOccurs = childEl.Attribute("maxOccurs")?.Value ?? "1";
            bool isOptional = minOccurs == "0";
            bool isArray = maxOccurs == "unbounded" || (int.TryParse(maxOccurs, out int maxVal) && maxVal > 1);
            bool isNillable = string.Equals(childEl.Attribute("nillable")?.Value, "true", StringComparison.OrdinalIgnoreCase);

            TypeDescriptor descriptor;
            var inlineCt = childEl.Elements().FirstOrDefault(c => c.Name.LocalName == "complexType");
            if (inlineCt is not null)
            {
                var childTypeName = CodeImportHelpers.EnsureUniqueName($"{ownerType.Name}{JsonTypeImporter.ToPascalIdentifier(elName)}", generated);
                var childType = new TypeDefinition
                {
                    Id = Guid.NewGuid(),
                    Name = childTypeName,
                    Namespace = ns,
                    Description = ExtractXsdDocumentation(childEl)
                };
                generated.Add(childType);
                localTypesByName[childTypeName] = childType;
                PopulateXsdComplexType(inlineCt, childType, ns, generated, localTypesByName, existingCatalog, warnings);
                descriptor = TypeDescriptor.ObjectOf(childType.Id);
            }
            else
            {
                var typeName = childEl.Attribute("type")?.Value ?? "xs:string";
                descriptor = MapXsdType(typeName, ownerType.Name, elName, ns, localTypesByName, existingCatalog, warnings);
            }

            if (isArray)
            {
                descriptor = TypeDescriptor.ArrayOf(descriptor, isNillable);
            }

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = elName,
                Description = ExtractXsdDocumentation(childEl),
                Type = descriptor,
                IsNullable = isNillable,
                IsOptional = isOptional
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }
    }

    private static TypeDescriptor MapXsdType(
        string rawType,
        string ownerName,
        string propName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var local = StripXmlPrefix(rawType.Trim());
        switch (local.ToLowerInvariant())
        {
            case "string" or "normalizedstring" or "token" or "nmtoken" or "ncname" or "id" or "idref":
                return TypeDescriptor.ScalarString();
            case "boolean":
                return TypeDescriptor.ScalarBoolean();
            case "int" or "integer" or "short" or "byte" or "unsignedint" or "unsignedshort" or "unsignedbyte" or "nonnegativeinteger" or "positiveinteger":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Int32);
            case "long" or "unsignedlong":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Int64);
            case "float":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Float);
            case "double":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Double);
            case "decimal":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Decimal);
            case "date":
                return TypeDescriptor.ScalarString(StringSubtype.Date);
            case "time":
                return TypeDescriptor.ScalarString(StringSubtype.Time);
            case "datetime":
                return TypeDescriptor.ScalarString(StringSubtype.DateTime);
            case "duration":
                return TypeDescriptor.ScalarString(StringSubtype.Duration);
            case "anyuri":
                return TypeDescriptor.ScalarString(StringSubtype.Uri);
            case "base64binary" or "hexbinary":
                return TypeDescriptor.ScalarString(StringSubtype.Base64);
            case "anytype":
                return TypeDescriptor.ObjectOf(null);
        }

        var emptyEnums = new Dictionary<string, List<string>>();
        return CodeImportHelpers.ResolveNamedType(local, ownerName, propName, ns, localTypes, emptyEnums, existingCatalog, warnings, out _);
    }

    private static CodeImportResult ParseSampleXml(XElement root, string fallbackRootName, string ns)
    {
        var generated = new List<TypeDefinition>();
        var rootName = !string.IsNullOrWhiteSpace(root.Name.LocalName)
            ? JsonTypeImporter.ToPascalIdentifier(root.Name.LocalName)
            : JsonTypeImporter.ToPascalIdentifier(fallbackRootName);

        InferTypeFromXmlElements([root], rootName, ns, generated);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Xml,
            DetectedMode = "Sample XML",
            GeneratedTypes = generated
        };
    }

    private static TypeDefinition InferTypeFromXmlElements(
        List<XElement> samples,
        string desiredTypeName,
        string ns,
        List<TypeDefinition> generated)
    {
        var typeDef = new TypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = CodeImportHelpers.EnsureUniqueName(JsonTypeImporter.ToPascalIdentifier(desiredTypeName), generated),
            Namespace = ns,
            Description = samples.Count > 1
                ? $"Inferred from {samples.Count} sample XML elements."
                : $"Inferred from sample XML ({DateTime.UtcNow:yyyy-MM-dd})."
        };
        generated.Add(typeDef);

        // 1. Collect attributes across all samples
        var attrOrder = new List<string>();
        var attrValues = new Dictionary<string, (List<string> Values, int Count)>(StringComparer.Ordinal);
        foreach (var el in samples)
        {
            foreach (var attr in el.Attributes())
            {
                if (attr.IsNamespaceDeclaration || attr.Name.Namespace == XsiNs) continue;
                var name = attr.Name.LocalName;
                if (!attrValues.TryGetValue(name, out var entry))
                {
                    entry = ([], 0);
                    attrOrder.Add(name);
                }
                entry.Values.Add(attr.Value);
                attrValues[name] = (entry.Values, entry.Count + 1);
            }
        }

        foreach (var attrName in attrOrder)
        {
            var (vals, count) = attrValues[attrName];
            var nonEmpty = vals.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? vals[0];
            var desc = InferScalarXmlValue(nonEmpty);
            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = typeDef.Id,
                Name = attrName,
                Type = desc,
                IsOptional = count < samples.Count,
                IsNullable = count < samples.Count
            };
            prop.SyncReferencedType();
            typeDef.Properties.Add(prop);
        }

        // 2. Group child elements by local name across samples
        var childOrder = new List<string>();
        var childGroupsPerSample = new Dictionary<string, List<List<XElement>>>(StringComparer.Ordinal);
        var presentInSampleCount = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var el in samples)
        {
            var grouped = el.Elements().GroupBy(c => c.Name.LocalName, StringComparer.Ordinal);
            foreach (var g in grouped)
            {
                if (!childGroupsPerSample.TryGetValue(g.Key, out var lists))
                {
                    lists = [];
                    childGroupsPerSample[g.Key] = lists;
                    childOrder.Add(g.Key);
                    presentInSampleCount[g.Key] = 0;
                }
                lists.Add(g.ToList());
                presentInSampleCount[g.Key]++;
            }
        }

        foreach (var childName in childOrder)
        {
            if (typeDef.Properties.Any(p => string.Equals(p.Name, childName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var perSampleLists = childGroupsPerSample[childName];
            var allChildSamples = perSampleLists.SelectMany(l => l).ToList();
            bool isRepeated = perSampleLists.Any(l => l.Count > 1);
            bool isOptional = presentInSampleCount[childName] < samples.Count;
            bool anyNil = allChildSamples.Any(IsXmlElementNil);

            bool hasStructuredContent = allChildSamples.Any(c =>
                c.HasElements || c.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name.Namespace != XsiNs));

            TypeDescriptor descriptor;
            if (hasStructuredContent)
            {
                var childTypeName = isRepeated
                    ? (childName.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !childName.EndsWith("ss", StringComparison.OrdinalIgnoreCase)
                        ? CodeImportHelpers.MakeSingularChildName(typeDef.Name, childName)
                        : $"{typeDef.Name}{JsonTypeImporter.ToPascalIdentifier(childName)}")
                    : $"{typeDef.Name}{JsonTypeImporter.ToPascalIdentifier(childName)}";

                var childType = InferTypeFromXmlElements(allChildSamples, childTypeName, ns, generated);
                descriptor = TypeDescriptor.ObjectOf(childType.Id);
            }
            else
            {
                var nonEmptyText = allChildSamples
                    .Where(c => !IsXmlElementNil(c))
                    .Select(c => c.Value)
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

                descriptor = nonEmptyText is null
                    ? TypeDescriptor.ScalarString()
                    : InferScalarXmlValue(nonEmptyText);
            }

            if (isRepeated)
            {
                descriptor = TypeDescriptor.ArrayOf(descriptor, anyNil);
            }

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = typeDef.Id,
                Name = childName,
                Type = descriptor,
                IsNullable = anyNil || (!isRepeated && allChildSamples.All(c => !c.HasElements && string.IsNullOrWhiteSpace(c.Value) && !c.HasAttributes)),
                IsOptional = isOptional
            };
            prop.SyncReferencedType();
            typeDef.Properties.Add(prop);
        }

        return typeDef;
    }

    private static TypeDescriptor InferScalarXmlValue(string raw)
    {
        var s = raw.Trim();
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return TypeDescriptor.ScalarBoolean();
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return TypeDescriptor.ScalarNumber(NumberSubtype.Int32);
        }
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return TypeDescriptor.ScalarNumber(NumberSubtype.Int64);
        }
        if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
        {
            return TypeDescriptor.ScalarNumber(NumberSubtype.Decimal);
        }

        return JsonTypeImporter.InferStringSubtype(s);
    }

    private static bool IsXmlElementNil(XElement el) =>
        string.Equals(el.Attribute(XsiNs + "nil")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    private static string ExtractXsdDocumentation(XElement el)
    {
        var doc = el.Elements().FirstOrDefault(e => e.Name.LocalName == "annotation")
            ?.Elements().FirstOrDefault(e => e.Name.LocalName == "documentation")
            ?.Value;
        return string.IsNullOrWhiteSpace(doc) ? string.Empty : doc.Trim();
    }

    private static string StripXmlPrefix(string qname)
    {
        int idx = qname.IndexOf(':');
        return idx >= 0 ? qname[(idx + 1)..] : qname;
    }
}
