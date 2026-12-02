using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class GoTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.Go;

    private sealed class ParsedGoStruct
    {
        public required TypeDefinition TypeDef { get; init; }
        public required string RawBody { get; init; }
    }

    [GeneratedRegex(@"(?m)^\s*package\s+([A-Za-z_]\w*)")]
    private static partial Regex PackageRegex();

    [GeneratedRegex(@"\btype\s+([A-Za-z_]\w*)(?:\[[^\]]+\])?\s+struct\s*\{")]
    private static partial Regex StructDeclRegex();

    [GeneratedRegex(@"`([^`]*)`\s*$")]
    private static partial Regex TrailingStructTagRegex();

    [GeneratedRegex(@"json:""([^""]*)""")]
    private static partial Regex JsonTagRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var pkgMatch = PackageRegex().Match(code);
        var derivedNs = pkgMatch.Success && !string.Equals(pkgMatch.Groups[1].Value, "main", StringComparison.OrdinalIgnoreCase)
            ? pkgMatch.Groups[1].Value
            : string.Empty;
        var effectiveNs = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, derivedNs);

        var parsedStructs = new List<ParsedGoStruct>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        int pos = 0;
        while (pos < code.Length)
        {
            var m = StructDeclRegex().Match(code, pos);
            if (!m.Success) break;

            int openBrace = m.Index + m.Length - 1;
            int closeBrace = CodeImportHelpers.FindMatchingDelimiter(code, openBrace, '{', '}');
            if (closeBrace < 0)
            {
                pos = openBrace + 1;
                continue;
            }

            var structName = m.Groups[1].Value;
            var doc = CodeImportHelpers.ExtractLeadingComment(code, m.Index);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = CodeImportHelpers.EnsureUniqueName(structName, parsedStructs.Select(s => s.TypeDef).ToList()),
                Namespace = effectiveNs,
                Description = doc
            };

            parsedStructs.Add(new ParsedGoStruct
            {
                TypeDef = typeDef,
                RawBody = code[(openBrace + 1)..closeBrace]
            });
            localTypesByName.TryAdd(structName, typeDef);
            localTypesByName.TryAdd(typeDef.Name, typeDef);
            pos = closeBrace + 1;
        }

        if (parsedStructs.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Go,
                ErrorMessage = "No Go struct declarations (`type Name struct { ... }`) were found."
            };
        }

        var orderedTypes = parsedStructs.Select(s => s.TypeDef).ToList();
        var warnings = new List<string>();
        var embeddedMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var ps in parsedStructs)
        {
            var embedded = ParseStructBody(ps.RawBody, ps.TypeDef, effectiveNs, orderedTypes, localTypesByName, options.ExistingCatalogTypes, warnings);
            if (embedded.Count > 0)
            {
                embeddedMap[ps.TypeDef.Name] = embedded;
            }
        }

        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, embeddedMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Go,
            DetectedMode = "Go",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static List<string> ParseStructBody(
        string rawBody,
        TypeDefinition ownerType,
        string ns,
        List<TypeDefinition> orderedTypes,
        Dictionary<string, TypeDefinition> localTypesByName,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var embeddedTypes = new List<string>();
        var entries = SplitGoFields(rawBody);

        foreach (var (rawEntry, leadingComment) in entries)
        {
            var (withoutInlineComment, inlineComment) = SplitTrailingInlineComment(rawEntry);
            var description = !string.IsNullOrWhiteSpace(leadingComment) ? leadingComment : inlineComment;

            string? tagString = null;
            var tagMatch = TrailingStructTagRegex().Match(withoutInlineComment.TrimEnd());
            if (tagMatch.Success)
            {
                tagString = tagMatch.Groups[1].Value;
            }

            var withoutTag = tagMatch.Success ? withoutInlineComment[..tagMatch.Index] : withoutInlineComment;
            var clean = CodeImportHelpers.StripComments(withoutTag).Trim().TrimEnd(';').Trim();
            if (string.IsNullOrWhiteSpace(clean)) continue;

            // Check for inline anonymous struct: FieldName struct { ... }
            int inlineStructIdx = FindInlineStructKeyword(clean);
            string fieldName;
            string fieldTypeStr;

            if (inlineStructIdx > 0)
            {
                fieldName = clean[..inlineStructIdx].Trim();
                int open = clean.IndexOf('{', inlineStructIdx);
                int close = CodeImportHelpers.FindMatchingDelimiter(clean, open, '{', '}');
                if (close <= open) continue;

                var childName = CodeImportHelpers.EnsureUniqueName($"{ownerType.Name}{JsonTypeImporter.ToPascalIdentifier(fieldName)}", orderedTypes);
                var childType = new TypeDefinition
                {
                    Id = Guid.NewGuid(),
                    Name = childName,
                    Namespace = ns,
                    Description = $"Inline Go struct from {ownerType.Name}.{fieldName}."
                };
                orderedTypes.Add(childType);
                localTypesByName[childName] = childType;

                ParseStructBody(clean[(open + 1)..close], childType, ns, orderedTypes, localTypesByName, existingCatalog, warnings);
                fieldTypeStr = childName;
            }
            else
            {
                var tokens = SplitFieldNameAndType(clean);
                if (tokens.Count == 0) continue;
                if (tokens.Count == 1)
                {
                    // Embedded struct field e.g. BaseEntity or *BaseEntity
                    var embeddedName = tokens[0].TrimStart('*');
                    embeddedTypes.Add(embeddedName);
                    continue;
                }

                fieldName = tokens[0];
                fieldTypeStr = string.Join(' ', tokens.Skip(1));
            }

            bool isOptional = false;
            if (!string.IsNullOrWhiteSpace(tagString))
            {
                var jsonMatch = JsonTagRegex().Match(tagString);
                if (jsonMatch.Success)
                {
                    var tagParts = jsonMatch.Groups[1].Value.Split(',');
                    var jsonName = tagParts[0].Trim();
                    if (jsonName == "-") continue;
                    if (!string.IsNullOrWhiteSpace(jsonName)) fieldName = jsonName;
                    if (tagParts.Skip(1).Any(p => p.Trim().Equals("omitempty", StringComparison.OrdinalIgnoreCase) ||
                                                 p.Trim().Equals("omitzero", StringComparison.OrdinalIgnoreCase)))
                    {
                        isOptional = true;
                    }
                }
            }

            var (descriptor, isNullable) = MapGoType(fieldTypeStr, ownerType.Name, fieldName, ns, localTypesByName, existingCatalog, warnings);

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = fieldName,
                Description = description,
                Type = descriptor,
                IsNullable = isNullable,
                IsOptional = isOptional
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }

        return embeddedTypes;
    }

    private static (TypeDescriptor Descriptor, bool IsNullable) MapGoType(
        string rawType,
        string ownerName,
        string propName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = rawType.Trim();
        bool isNullable = false;
        while (t.StartsWith('*'))
        {
            isNullable = true;
            t = t[1..].Trim();
        }

        if (t == "[]byte")
        {
            return (TypeDescriptor.ScalarString(StringSubtype.Base64), isNullable);
        }

        if (t.StartsWith("[]", StringComparison.Ordinal))
        {
            var elem = t[2..].Trim();
            var (elemDesc, elemNull) = MapGoType(elem, ownerName, propName, ns, localTypes, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable);
        }

        var fixedArrayMatch = Regex.Match(t, @"^\[\d+\](.+)$");
        if (fixedArrayMatch.Success)
        {
            var (elemDesc, elemNull) = MapGoType(fixedArrayMatch.Groups[1].Value, ownerName, propName, ns, localTypes, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable);
        }

        if (t.StartsWith("map[", StringComparison.Ordinal) || t is "any" or "interface{}" or "interface {}")
        {
            return (TypeDescriptor.ObjectOf(null), isNullable);
        }

        switch (t)
        {
            case "string" or "rune":
                return (TypeDescriptor.ScalarString(), isNullable);
            case "bool":
                return (TypeDescriptor.ScalarBoolean(), isNullable);
            case "int" or "int8" or "int16" or "int32" or "uint" or "uint8" or "uint16" or "uint32" or "byte":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), isNullable);
            case "int64" or "uint64" or "uintptr":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), isNullable);
            case "float32":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), isNullable);
            case "float64":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), isNullable);
            case "time.Time":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), isNullable);
            case "time.Duration":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), isNullable);
            case "uuid.UUID":
                return (TypeDescriptor.ScalarString(StringSubtype.Uuid), isNullable);
            case "url.URL":
                return (TypeDescriptor.ScalarString(StringSubtype.Uri), isNullable);
            case "decimal.Decimal":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Decimal), isNullable);
        }

        var emptyEnums = new Dictionary<string, List<string>>();
        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, propName, ns, localTypes, emptyEnums, existingCatalog, warnings, out _);
        return (resolved, isNullable);
    }

    private static List<(string Entry, string LeadingComment)> SplitGoFields(string body)
    {
        var list = new List<(string, string)>();
        int start = 0;
        int brace = 0;
        bool inBacktick = false;

        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c == '`')
            {
                inBacktick = !inBacktick;
                continue;
            }
            if (inBacktick) continue;

            if (c == '/' && i + 1 < body.Length && body[i + 1] == '/')
            {
                int nl = body.IndexOf('\n', i + 2);
                i = nl < 0 ? body.Length - 1 : nl;
            }
            else if (c == '/' && i + 1 < body.Length && body[i + 1] == '*')
            {
                int end = body.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? body.Length - 1 : end + 1;
                continue;
            }

            if (c == '{') brace++;
            else if (c == '}' && brace > 0) brace--;

            if (body[i] == '\n' && brace == 0)
            {
                var raw = body[start..i];
                if (!string.IsNullOrWhiteSpace(CodeImportHelpers.StripComments(raw)))
                {
                    int firstNonWs = start;
                    while (firstNonWs < i && char.IsWhiteSpace(body[firstNonWs])) firstNonWs++;
                    list.Add((raw, CodeImportHelpers.ExtractLeadingComment(body, firstNonWs)));
                }
                start = i + 1;
            }
        }

        if (start < body.Length)
        {
            var raw = body[start..];
            if (!string.IsNullOrWhiteSpace(CodeImportHelpers.StripComments(raw)))
            {
                int firstNonWs = start;
                while (firstNonWs < body.Length && char.IsWhiteSpace(body[firstNonWs])) firstNonWs++;
                list.Add((raw, CodeImportHelpers.ExtractLeadingComment(body, firstNonWs)));
            }
        }

        return list;
    }

    private static int FindInlineStructKeyword(string clean)
    {
        var m = Regex.Match(clean, @"\s+struct\s*\{");
        return m.Success ? m.Index : -1;
    }

    private static List<string> SplitFieldNameAndType(string clean)
    {
        var parts = new List<string>();
        int i = 0;
        while (i < clean.Length)
        {
            while (i < clean.Length && char.IsWhiteSpace(clean[i])) i++;
            if (i >= clean.Length) break;
            int start = i;
            if (parts.Count == 0)
            {
                while (i < clean.Length && !char.IsWhiteSpace(clean[i])) i++;
                parts.Add(clean[start..i]);
            }
            else
            {
                parts.Add(clean[start..].Trim());
                break;
            }
        }
        return parts;
    }

    private static (string CodePart, string Comment) SplitTrailingInlineComment(string raw)
    {
        bool inBacktick = false;
        int lastNewline = raw.LastIndexOf('\n');
        int start = lastNewline >= 0 ? lastNewline + 1 : 0;
        for (int i = start; i < raw.Length - 1; i++)
        {
            if (raw[i] == '`') inBacktick = !inBacktick;
            if (!inBacktick && raw[i] == '/' && raw[i + 1] == '/')
            {
                return (raw[..i], raw[(i + 2)..].Trim());
            }
        }
        return (raw, string.Empty);
    }
}
