using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class GraphQlTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.GraphQl;

    private sealed class ParsedGqlType
    {
        public required TypeDefinition TypeDef { get; init; }
        public required string RawBody { get; init; }
        public List<string> Implements { get; init; } = [];
    }

    [GeneratedRegex(@"(?m)\b(?:extend\s+)?enum\s+([A-Za-z_]\w*)\s*(?:@[A-Za-z_]\w*(?:\([^)]*\))?\s*)*\{")]
    private static partial Regex EnumDeclRegex();

    [GeneratedRegex(@"(?m)\b(?:extend\s+)?(?:type|input|interface)\s+([A-Za-z_]\w*)(?:\s+implements\s+([^{@]+))?\s*(?:@[A-Za-z_]\w*(?:\([^)]*\))?\s*)*\{")]
    private static partial Regex TypeDeclRegex();

    [GeneratedRegex(@"(?m)^\s*scalar\s+([A-Za-z_]\w*)")]
    private static partial Regex ScalarDeclRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var ns = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, null);
        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var customScalars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match sm in ScalarDeclRegex().Matches(code))
        {
            customScalars.Add(sm.Groups[1].Value);
        }

        foreach (Match em in EnumDeclRegex().Matches(code))
        {
            var enumName = em.Groups[1].Value;
            int open = code.IndexOf('{', em.Index);
            int close = CodeImportHelpers.FindMatchingDelimiter(code, open, '{', '}', supportHashComments: true);
            if (close < 0) continue;

            var body = StripGraphQlDescriptionsAndComments(code[(open + 1)..close]);
            var values = Regex.Split(body, @"[\s,]+")
                .Select(v => v.Trim())
                .Where(v => Regex.IsMatch(v, @"^[A-Za-z_]\w*$"))
                .ToList();
            localEnums[enumName] = values;
        }

        var parsedTypes = new List<ParsedGqlType>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        int pos = 0;
        while (pos < code.Length)
        {
            var m = TypeDeclRegex().Match(code, pos);
            if (!m.Success) break;

            var typeName = m.Groups[1].Value;
            int openBrace = code.IndexOf('{', m.Index);
            int closeBrace = CodeImportHelpers.FindMatchingDelimiter(code, openBrace, '{', '}', supportHashComments: true);
            if (closeBrace < 0)
            {
                pos = openBrace + 1;
                continue;
            }

            if (typeName is "Query" or "Mutation" or "Subscription")
            {
                // Still allow importing if user pasted only Query/Mutation or alongside types
            }

            var impls = m.Groups[2].Success
                ? m.Groups[2].Value.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToList()
                : [];

            var desc = ExtractGraphQlLeadingDescription(code, m.Index);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = CodeImportHelpers.EnsureUniqueName(typeName, parsedTypes.Select(p => p.TypeDef).ToList()),
                Namespace = ns,
                Description = desc
            };

            parsedTypes.Add(new ParsedGqlType
            {
                TypeDef = typeDef,
                RawBody = code[(openBrace + 1)..closeBrace],
                Implements = impls
            });
            localTypesByName.TryAdd(typeName, typeDef);
            localTypesByName.TryAdd(typeDef.Name, typeDef);
            pos = closeBrace + 1;
        }

        if (parsedTypes.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.GraphQl,
                ErrorMessage = localEnums.Count > 0
                    ? "Only GraphQL enum declarations were found. Include at least one type, input, or interface."
                    : "No GraphQL type, input, or interface declarations were found."
            };
        }

        var warnings = new List<string>();
        var baseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pt in parsedTypes)
        {
            if (pt.Implements.Count > 0)
            {
                baseMap[pt.TypeDef.Name] = pt.Implements;
            }
            ParseGraphQlFields(pt.RawBody, pt.TypeDef, ns, localTypesByName, localEnums, customScalars, options.ExistingCatalogTypes, warnings);
        }

        var orderedTypes = parsedTypes.Select(p => p.TypeDef).ToList();
        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, baseMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.GraphQl,
            DetectedMode = "GraphQL SDL",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static void ParseGraphQlFields(
        string body,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        HashSet<string> customScalars,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var entries = SplitGraphQlFieldEntries(body);
        foreach (var (entry, desc) in entries)
        {
            var clean = StripGraphQlDescriptionsAndComments(entry).Trim();
            if (string.IsNullOrWhiteSpace(clean)) continue;

            // Remove field arguments: field(arg: Int!): String! -> field: String!
            clean = RemoveFieldArguments(clean);

            // Remove trailing directives: @deprecated(...)
            int atIdx = FindTopLevelAt(clean);
            if (atIdx > 0)
            {
                clean = clean[..atIdx].Trim();
            }

            // Remove default value `= ...` on input fields
            int eqIdx = clean.IndexOf('=');
            bool hasDefault = eqIdx > 0;
            if (eqIdx > 0)
            {
                clean = clean[..eqIdx].Trim();
            }

            int colonIdx = clean.IndexOf(':');
            if (colonIdx <= 0) continue;

            var fieldName = clean[..colonIdx].Trim();
            var typeExpr = clean[(colonIdx + 1)..].Trim();
            if (!Regex.IsMatch(fieldName, @"^[A-Za-z_]\w*$") || string.IsNullOrWhiteSpace(typeExpr)) continue;

            var (descriptor, isNullable, enumNote) = MapGraphQlType(typeExpr, ownerType.Name, fieldName, ns, localTypes, localEnums, customScalars, existingCatalog, warnings);

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = fieldName,
                Description = !string.IsNullOrWhiteSpace(desc) ? desc : (enumNote ?? string.Empty),
                Type = descriptor,
                IsNullable = isNullable,
                IsOptional = isNullable || hasDefault
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }
    }

    private static (TypeDescriptor Descriptor, bool IsNullable, string? EnumNote) MapGraphQlType(
        string typeExpr,
        string ownerName,
        string fieldName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        HashSet<string> customScalars,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = typeExpr.Trim();
        bool isNullable = !t.EndsWith('!');
        if (!isNullable)
        {
            t = t[..^1].Trim();
        }

        if (t.StartsWith('[') && t.EndsWith(']'))
        {
            var inner = t[1..^1].Trim();
            var (elemDesc, elemNull, enumNote) = MapGraphQlType(inner, ownerName, fieldName, ns, localTypes, localEnums, customScalars, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, enumNote);
        }

        switch (t)
        {
            case "ID" or "String":
                return (TypeDescriptor.ScalarString(), isNullable, null);
            case "Boolean":
                return (TypeDescriptor.ScalarBoolean(), isNullable, null);
            case "Int":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), isNullable, null);
            case "Float":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), isNullable, null);
            case "UUID" or "GUID" or "Uuid" or "Guid":
                return (TypeDescriptor.ScalarString(StringSubtype.Uuid), isNullable, null);
            case "DateTime" or "Timestamp" or "OffsetDateTime":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), isNullable, null);
            case "Date" or "LocalDate":
                return (TypeDescriptor.ScalarString(StringSubtype.Date), isNullable, null);
            case "Time" or "LocalTime":
                return (TypeDescriptor.ScalarString(StringSubtype.Time), isNullable, null);
            case "Duration":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), isNullable, null);
            case "Email" or "EmailAddress":
                return (TypeDescriptor.ScalarString(StringSubtype.Email), isNullable, null);
            case "URL" or "URI" or "Url" or "Uri":
                return (TypeDescriptor.ScalarString(StringSubtype.Uri), isNullable, null);
            case "Decimal" or "BigDecimal":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Decimal), isNullable, null);
            case "Long" or "BigInt" or "Int64":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), isNullable, null);
            case "JSON" or "JSONObject":
                return (TypeDescriptor.ObjectOf(null), isNullable, null);
        }

        if (customScalars.Contains(t))
        {
            return (TypeDescriptor.ScalarString(StringSubtype.Custom, t), isNullable, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings, out var note);
        return (resolved, isNullable, note);
    }

    private static List<(string Entry, string Description)> SplitGraphQlFieldEntries(string body)
    {
        var list = new List<(string, string)>();
        int start = 0;
        int paren = 0, bracket = 0;
        bool inTriple = false;
        bool inQuote = false;

        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (!inQuote && i + 2 < body.Length && body[i] == '"' && body[i + 1] == '"' && body[i + 2] == '"')
            {
                inTriple = !inTriple;
                i += 2;
                continue;
            }
            if (inTriple) continue;

            if (c == '"')
            {
                if (i == 0 || body[i - 1] != '\\') inQuote = !inQuote;
                continue;
            }
            if (inQuote) continue;

            if (c == '#')
            {
                int nl = body.IndexOf('\n', i + 1);
                i = nl < 0 ? body.Length - 1 : nl;
            }

            if (body[i] == '(') paren++;
            else if (body[i] == ')' && paren > 0) paren--;
            else if (body[i] == '[') bracket++;
            else if (body[i] == ']' && bracket > 0) bracket--;

            if ((body[i] == '\n' || body[i] == ',') && paren == 0 && bracket == 0)
            {
                var slice = body[start..i];
                var cleaned = StripGraphQlDescriptionsAndComments(slice).Trim();
                if (!string.IsNullOrWhiteSpace(cleaned) && cleaned.Contains(':'))
                {
                    var desc = ExtractGraphQlLeadingDescription(body, start);
                    if (string.IsNullOrWhiteSpace(desc))
                    {
                        desc = ExtractInlineDescriptionOrComment(slice);
                    }
                    list.Add((slice, desc));
                    start = i + 1;
                }
            }
        }

        if (start < body.Length)
        {
            var slice = body[start..];
            var cleaned = StripGraphQlDescriptionsAndComments(slice).Trim();
            if (!string.IsNullOrWhiteSpace(cleaned) && cleaned.Contains(':'))
            {
                var desc = ExtractGraphQlLeadingDescription(body, start);
                if (string.IsNullOrWhiteSpace(desc))
                {
                    desc = ExtractInlineDescriptionOrComment(slice);
                }
                list.Add((slice, desc));
            }
        }

        return list;
    }

    private static string ExtractGraphQlLeadingDescription(string source, int targetIndex)
    {
        var prefix = source[..Math.Clamp(targetIndex, 0, source.Length)].TrimEnd();
        if (prefix.EndsWith("\"\"\"", StringComparison.Ordinal))
        {
            int start = prefix.LastIndexOf("\"\"\"", prefix.Length - 4, StringComparison.Ordinal);
            if (start >= 0)
            {
                return Regex.Replace(prefix[(start + 3)..^3], @"\s+", " ").Trim();
            }
        }
        else if (prefix.EndsWith('"'))
        {
            int start = prefix.LastIndexOf('"', prefix.Length - 2);
            if (start >= 0)
            {
                return prefix[(start + 1)..^1].Trim();
            }
        }

        return CodeImportHelpers.ExtractLeadingComment(source, targetIndex);
    }

    private static string ExtractInlineDescriptionOrComment(string slice)
    {
        var m = Regex.Match(slice, @"""""""([\s\S]*?)""""""");
        if (m.Success) return Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim();

        var m2 = Regex.Match(slice, @"^\s*""([^""]+)""");
        if (m2.Success) return m2.Groups[1].Value.Trim();

        int hash = slice.IndexOf('#');
        return hash >= 0 ? slice[(hash + 1)..].Trim() : string.Empty;
    }

    private static string StripGraphQlDescriptionsAndComments(string text)
    {
        var s = Regex.Replace(text, @"""""""[\s\S]*?""""""", " ");
        s = Regex.Replace(s, @"""(?:\\.|[^""\\])*""", " ");
        s = Regex.Replace(s, @"#[^\n]*", string.Empty);
        return s;
    }

    private static string RemoveFieldArguments(string fieldDecl)
    {
        int open = fieldDecl.IndexOf('(');
        int colon = fieldDecl.IndexOf(':');
        if (open > 0 && (colon < 0 || open < colon))
        {
            int close = CodeImportHelpers.FindMatchingDelimiter(fieldDecl, open, '(', ')');
            if (close > open)
            {
                return fieldDecl[..open].Trim() + fieldDecl[(close + 1)..].Trim();
            }
        }
        return fieldDecl;
    }

    private static int FindTopLevelAt(string text)
    {
        int paren = 0, bracket = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '(') paren++;
            else if (c == ')' && paren > 0) paren--;
            else if (c == '[') bracket++;
            else if (c == ']' && bracket > 0) bracket--;
            else if (c == '@' && paren == 0 && bracket == 0) return i;
        }
        return -1;
    }
}
