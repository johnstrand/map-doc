using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class TypeScriptTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.TypeScript;

    private sealed class ParsedTsType
    {
        public required TypeDefinition TypeDef { get; init; }
        public required string RawBody { get; init; }
        public bool IsClass { get; init; }
        public List<string> BaseTypes { get; init; } = [];
    }

    [GeneratedRegex(@"(?m)\b(?:export\s+)?enum\s+([A-Za-z_]\w*)\s*\{")]
    private static partial Regex EnumDeclRegex();

    [GeneratedRegex(@"(?m)\b(?:export\s+)?type\s+([A-Za-z_]\w*)(?:<[^>]+>)?\s*=\s*([^;{\n]+);?")]
    private static partial Regex StringUnionAliasRegex();

    [GeneratedRegex(@"\b(?:export\s+)?(?:(?:declare|abstract)\s+)?(interface|class|type)\s+([A-Za-z_]\w*)(?:<[^>]+>)?")]
    private static partial Regex TsDeclStartRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var ns = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, null);
        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // 1. Collect enums
        foreach (Match em in EnumDeclRegex().Matches(code))
        {
            var enumName = em.Groups[1].Value;
            int open = code.IndexOf('{', em.Index);
            int close = CodeImportHelpers.FindMatchingDelimiter(code, open, '{', '}');
            if (close < 0) continue;

            var body = CodeImportHelpers.StripComments(code[(open + 1)..close]);
            var members = CodeImportHelpers.SplitTopLevel(body, ',')
                .Select(s => s.Split('=')[0].Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            localEnums[enumName] = members;
        }

        // 2. Collect string literal union aliases: type Status = 'Open' | 'Closed';
        foreach (Match um in StringUnionAliasRegex().Matches(code))
        {
            var aliasName = um.Groups[1].Value;
            var rhs = um.Groups[2].Value.Trim();
            if (rhs.Contains('{') || rhs.Contains('&')) continue;
            var parts = CodeImportHelpers.SplitTopLevel(rhs, '|')
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            if (parts.Count > 0 && parts.All(p => (p.StartsWith('\'') && p.EndsWith('\'')) || (p.StartsWith('"') && p.EndsWith('"'))))
            {
                localEnums[aliasName] = parts.Select(p => p[1..^1]).ToList();
            }
        }

        // 3. Collect interfaces, object type aliases, and classes
        var parsedTypes = new List<ParsedTsType>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        int pos = 0;
        while (pos < code.Length)
        {
            var m = TsDeclStartRegex().Match(code, pos);
            if (!m.Success) break;

            int lineStart = code.LastIndexOf('\n', m.Index) + 1;
            var linePrefix = code[lineStart..m.Index].TrimStart();
            if (linePrefix.StartsWith("//", StringComparison.Ordinal) || linePrefix.StartsWith('*'))
            {
                pos = m.Index + m.Length;
                continue;
            }

            var kind = m.Groups[1].Value;
            var typeName = m.Groups[2].Value;
            var doc = CodeImportHelpers.ExtractLeadingComment(code, m.Index);
            int cursor = m.Index + m.Length;

            if (kind == "type")
            {
                // Skip whitespace and expect '='
                while (cursor < code.Length && char.IsWhiteSpace(code[cursor])) cursor++;
                if (cursor >= code.Length || code[cursor] != '=')
                {
                    pos = cursor;
                    continue;
                }
                cursor++;

                // Read until ';' or top-level '{'
                var baseTypes = new List<string>();
                int eqStart = cursor;
                int openBrace = -1;
                while (cursor < code.Length)
                {
                    char c = code[cursor];
                    if (c == '{')
                    {
                        openBrace = cursor;
                        break;
                    }
                    if (c == ';' || c == '\n' && !code[eqStart..cursor].Contains('&'))
                    {
                        break;
                    }
                    cursor++;
                }

                if (openBrace < 0)
                {
                    pos = Math.Max(cursor + 1, m.Index + m.Length);
                    continue;
                }

                var prefixExpr = code[eqStart..openBrace].Trim();
                if (!string.IsNullOrWhiteSpace(prefixExpr))
                {
                    foreach (var part in prefixExpr.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmedPart = part.Trim();
                        if (Regex.IsMatch(trimmedPart, @"^[A-Za-z_][\w.]*$"))
                        {
                            baseTypes.Add(trimmedPart);
                        }
                    }
                }

                int closeBrace = CodeImportHelpers.FindMatchingDelimiter(code, openBrace, '{', '}');
                if (closeBrace < 0)
                {
                    pos = openBrace + 1;
                    continue;
                }

                var typeDef = new TypeDefinition
                {
                    Id = Guid.NewGuid(),
                    Name = CodeImportHelpers.EnsureUniqueName(typeName, parsedTypes.Select(p => p.TypeDef).ToList()),
                    Namespace = ns,
                    Description = doc
                };

                parsedTypes.Add(new ParsedTsType
                {
                    TypeDef = typeDef,
                    RawBody = code[(openBrace + 1)..closeBrace],
                    IsClass = false,
                    BaseTypes = baseTypes
                });
                localTypesByName.TryAdd(typeName, typeDef);
                localTypesByName.TryAdd(typeDef.Name, typeDef);
                pos = closeBrace + 1;
            }
            else
            {
                // interface or class
                int openBrace = FindOpenBraceBeforeSemicolon(code, cursor);
                if (openBrace < 0)
                {
                    pos = cursor;
                    continue;
                }

                var headerClause = code[cursor..openBrace];
                var baseTypes = ExtractExtendsClause(headerClause);

                int closeBrace = CodeImportHelpers.FindMatchingDelimiter(code, openBrace, '{', '}');
                if (closeBrace < 0)
                {
                    pos = openBrace + 1;
                    continue;
                }

                var typeDef = new TypeDefinition
                {
                    Id = Guid.NewGuid(),
                    Name = CodeImportHelpers.EnsureUniqueName(typeName, parsedTypes.Select(p => p.TypeDef).ToList()),
                    Namespace = ns,
                    Description = doc
                };

                parsedTypes.Add(new ParsedTsType
                {
                    TypeDef = typeDef,
                    RawBody = code[(openBrace + 1)..closeBrace],
                    IsClass = kind == "class",
                    BaseTypes = baseTypes
                });
                localTypesByName.TryAdd(typeName, typeDef);
                localTypesByName.TryAdd(typeDef.Name, typeDef);
                pos = closeBrace + 1;
            }
        }

        // Bare property snippet fallback
        if (parsedTypes.Count == 0 && !string.IsNullOrWhiteSpace(code))
        {
            var fallbackDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = JsonTypeImporter.ToPascalIdentifier(options.FallbackRootTypeName),
                Namespace = ns,
                Description = "Derived from TypeScript snippet."
            };
            parsedTypes.Add(new ParsedTsType
            {
                TypeDef = fallbackDef,
                RawBody = code
            });
            localTypesByName[fallbackDef.Name] = fallbackDef;
        }

        var orderedTypes = parsedTypes.Select(p => p.TypeDef).ToList();
        var warnings = new List<string>();
        var baseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pt in parsedTypes)
        {
            if (pt.BaseTypes.Count > 0)
            {
                baseMap[pt.TypeDef.Name] = pt.BaseTypes;
            }

            ParseObjectBody(pt.RawBody, pt.TypeDef, pt.IsClass, ns, orderedTypes, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
        }

        if (orderedTypes.Count == 1 && orderedTypes[0].Properties.Count == 0 && !TsDeclStartRegex().IsMatch(code))
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.TypeScript,
                ErrorMessage = localEnums.Count > 0
                    ? "Only TypeScript enum/union declarations were found. Include at least one interface, object type, or class."
                    : "Could not derive any TypeScript properties from the snippet."
            };
        }

        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, baseMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.TypeScript,
            DetectedMode = "TypeScript",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static void ParseObjectBody(
        string body,
        TypeDefinition ownerType,
        bool isClass,
        string ns,
        List<TypeDefinition> orderedTypes,
        Dictionary<string, TypeDefinition> localTypesByName,
        Dictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        // If class has constructor parameter properties: constructor(public id: string, private readonly name: string)
        if (isClass)
        {
            var ctorMatch = Regex.Match(body, @"\bconstructor\s*\(");
            if (ctorMatch.Success)
            {
                int openParen = body.IndexOf('(', ctorMatch.Index);
                int closeParen = CodeImportHelpers.FindMatchingDelimiter(body, openParen, '(', ')');
                if (closeParen > openParen)
                {
                    var ctorParams = body[(openParen + 1)..closeParen];
                    foreach (var p in CodeImportHelpers.SplitTopLevel(ctorParams, ','))
                    {
                        var trimmed = CodeImportHelpers.StripComments(p).Trim();
                        if (Regex.IsMatch(trimmed, @"^(?:public|private|protected|readonly)\b"))
                        {
                            ParsePropertyEntry(trimmed, string.Empty, ownerType, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
                        }
                    }
                }
            }
        }

        var entries = SplitTsMembers(body);
        foreach (var (rawEntry, doc) in entries)
        {
            ParsePropertyEntry(rawEntry, doc, ownerType, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
        }
    }

    private static void ParsePropertyEntry(
        string rawEntry,
        string docComment,
        TypeDefinition ownerType,
        string ns,
        List<TypeDefinition> orderedTypes,
        Dictionary<string, TypeDefinition> localTypesByName,
        Dictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var clean = CodeImportHelpers.StripComments(rawEntry).Trim().TrimEnd(';', ',').Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;

        // Skip methods, index signatures [key: string]: ..., static, constructor, getters/setters
        if (clean.StartsWith('[')) return;
        if (Regex.IsMatch(clean, @"^(?:static|constructor\b|get\s+\w+\s*\(|set\s+\w+\s*\()")) return;

        int colonIdx = FindTopLevelColon(clean);
        if (colonIdx <= 0) return;

        var lhs = clean[..colonIdx].Trim();
        var rhs = clean[(colonIdx + 1)..].Trim();

        // Skip method signatures like foo(x: number): void
        if (lhs.Contains('(')) return;

        // Strip modifiers (readonly, public, private, protected, abstract, override, static)
        lhs = Regex.Replace(lhs, @"^(?:(?:public|private|protected|readonly|abstract|override|declare)\s+)+", string.Empty).Trim();

        bool isOptional = lhs.EndsWith('?');
        if (isOptional)
        {
            lhs = lhs[..^1].Trim();
        }

        // Unquote property names like 'kebab-key' or "first_name"
        if ((lhs.StartsWith('\'') && lhs.EndsWith('\'')) || (lhs.StartsWith('"') && lhs.EndsWith('"')))
        {
            lhs = lhs[1..^1];
        }

        if (string.IsNullOrWhiteSpace(lhs)) return;

        // Strip class property initializer if present (e.g., `string = "abc"`)
        rhs = StripTopLevelInitializer(rhs);

        var (descriptor, isNullable, unionOptional, inlineNote) = MapTsType(
            rhs,
            ownerType.Name,
            lhs,
            ns,
            orderedTypes,
            localTypesByName,
            localEnums,
            existingCatalog,
            warnings);

        if (ownerType.Properties.Any(p => string.Equals(p.Name, lhs, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var description = !string.IsNullOrWhiteSpace(docComment) ? docComment : (inlineNote ?? string.Empty);

        var prop = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = ownerType.Id,
            Name = lhs,
            Description = description,
            Type = descriptor,
            IsNullable = isNullable,
            IsOptional = isOptional || unionOptional
        };
        prop.SyncReferencedType();
        ownerType.Properties.Add(prop);
    }

    private static (TypeDescriptor Descriptor, bool IsNullable, bool IsOptional, string? InlineNote) MapTsType(
        string rawType,
        string ownerName,
        string propName,
        string ns,
        List<TypeDefinition> orderedTypes,
        Dictionary<string, TypeDefinition> localTypesByName,
        Dictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = rawType.Trim();
        if (t.StartsWith("readonly ", StringComparison.Ordinal))
        {
            t = t["readonly ".Length..].Trim();
        }

        // Check top-level union (A | null | undefined)
        var unionParts = CodeImportHelpers.SplitTopLevel(t, '|')
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        bool isNullable = false;
        bool isOptional = false;
        if (unionParts.Count > 1)
        {
            var nonNullParts = new List<string>();
            foreach (var part in unionParts)
            {
                if (part == "null") isNullable = true;
                else if (part == "undefined") isOptional = true;
                else nonNullParts.Add(part);
            }

            if (nonNullParts.Count == 0)
            {
                return (TypeDescriptor.ScalarString(), true, isOptional, null);
            }

            if (nonNullParts.All(p => (p.StartsWith('\'') && p.EndsWith('\'')) || (p.StartsWith('"') && p.EndsWith('"'))))
            {
                var literals = nonNullParts.Select(p => p[1..^1]).ToList();
                return (TypeDescriptor.ScalarString(), isNullable, isOptional, $"Allowed values: {string.Join(", ", literals)}");
            }

            t = nonNullParts[0];
        }

        // Strip wrapping parentheses e.g. (string | null)[]
        if (t.StartsWith('(') && t.EndsWith(')') && CodeImportHelpers.FindMatchingDelimiter(t, 0, '(', ')') == t.Length - 1)
        {
            var (innerDesc, innerNull, innerOpt, innerNote) = MapTsType(t[1..^1], ownerName, propName, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
            return (innerDesc, isNullable || innerNull, isOptional || innerOpt, innerNote);
        }

        // Trailing []
        if (t.EndsWith("[]", StringComparison.Ordinal))
        {
            var elemRaw = t[..^2].Trim();
            if (elemRaw.StartsWith('(') && elemRaw.EndsWith(')') && CodeImportHelpers.FindMatchingDelimiter(elemRaw, 0, '(', ')') == elemRaw.Length - 1)
            {
                elemRaw = elemRaw[1..^1].Trim();
            }

            var childNameHint = CodeImportHelpers.MakeSingularChildName(ownerName, propName);
            var (elemDesc, elemNull, _, elemNote) = MapTsType(elemRaw, ownerName, childNameHint, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, isOptional, elemNote);
        }

        // Generic syntax: Array<T>, ReadonlyArray<T>, Set<T>, Partial<T>, Required<T>, Readonly<T>, Record<K, V>
        int lt = t.IndexOf('<');
        if (lt > 0 && t.EndsWith('>'))
        {
            var outer = t[..lt].Trim();
            var inner = t[(lt + 1)..^1].Trim();

            if (outer is "Array" or "ReadonlyArray" or "Set" or "ReadonlySet")
            {
                var childNameHint = CodeImportHelpers.MakeSingularChildName(ownerName, propName);
                var (elemDesc, elemNull, _, elemNote) = MapTsType(inner, ownerName, childNameHint, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, isOptional, elemNote);
            }

            if (outer is "Partial" or "Required" or "Readonly")
            {
                return MapTsType(inner, ownerName, propName, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
            }

            if (outer is "Pick" or "Omit")
            {
                var firstArg = CodeImportHelpers.SplitTopLevel(inner, ',').FirstOrDefault()?.Trim() ?? inner;
                return MapTsType(firstArg, ownerName, propName, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
            }

            if (outer is "Record" or "Map" or "WeakMap")
            {
                return (TypeDescriptor.ObjectOf(null), isNullable, isOptional, null);
            }
        }

        // Inline object literal: { street: string; city: string }
        if (t.StartsWith('{') && t.EndsWith('}') && CodeImportHelpers.FindMatchingDelimiter(t, 0, '{', '}') == t.Length - 1)
        {
            var innerBody = t[1..^1].Trim();
            if (string.IsNullOrWhiteSpace(innerBody) || innerBody.StartsWith('['))
            {
                return (TypeDescriptor.ObjectOf(null), isNullable, isOptional, null);
            }

            var desiredName = propName.StartsWith(ownerName, StringComparison.OrdinalIgnoreCase)
                ? JsonTypeImporter.ToPascalIdentifier(propName)
                : $"{ownerName}{JsonTypeImporter.ToPascalIdentifier(propName)}";

            var childName = CodeImportHelpers.EnsureUniqueName(desiredName, orderedTypes);
            var childType = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = childName,
                Namespace = ns,
                Description = $"Inline TypeScript object from {ownerName}.{propName}."
            };
            orderedTypes.Add(childType);
            localTypesByName[childName] = childType;

            ParseObjectBody(innerBody, childType, false, ns, orderedTypes, localTypesByName, localEnums, existingCatalog, warnings);
            return (TypeDescriptor.ObjectOf(childType.Id), isNullable, isOptional, null);
        }

        // String literal single value
        if ((t.StartsWith('\'') && t.EndsWith('\'')) || (t.StartsWith('"') && t.EndsWith('"')))
        {
            return (TypeDescriptor.ScalarString(), isNullable, isOptional, null);
        }

        switch (t)
        {
            case "string":
                return (TypeDescriptor.ScalarString(), isNullable, isOptional, null);
            case "number":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), isNullable, isOptional, null);
            case "bigint":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), isNullable, isOptional, null);
            case "boolean":
                return (TypeDescriptor.ScalarBoolean(), isNullable, isOptional, null);
            case "Date":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), isNullable, isOptional, null);
            case "Uint8Array" or "Buffer" or "ArrayBuffer":
                return (TypeDescriptor.ScalarString(StringSubtype.Base64), isNullable, isOptional, null);
            case "object" or "any" or "unknown" or "never" or "void":
                return (TypeDescriptor.ObjectOf(null), isNullable, isOptional, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, propName, ns, localTypesByName, localEnums, existingCatalog, warnings, out var enumNote);
        return (resolved, isNullable, isOptional, enumNote);
    }

    private static List<(string Entry, string DocComment)> SplitTsMembers(string body)
    {
        var list = new List<(string, string)>();
        int start = 0;
        int paren = 0, bracket = 0, brace = 0, angle = 0;

        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c is '"' or '\'' or '`')
            {
                char q = c;
                i++;
                while (i < body.Length)
                {
                    if (body[i] == '\\' && q != '`') { i += 2; continue; }
                    if (body[i] == q) break;
                    i++;
                }
                continue;
            }
            if (c == '/' && i + 1 < body.Length && body[i + 1] == '/')
            {
                int nl = body.IndexOf('\n', i + 2);
                i = nl < 0 ? body.Length - 1 : nl;
                continue;
            }
            if (c == '/' && i + 1 < body.Length && body[i + 1] == '*')
            {
                int end = body.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? body.Length - 1 : end + 1;
                continue;
            }

            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
                case '<': angle++; break;
                case '>': if (i > 0 && body[i - 1] != '=' && angle > 0) angle--; break;
                case ';' or ',' when paren == 0 && bracket == 0 && brace == 0 && angle == 0:
                    AddEntry(body, start, i, list);
                    start = i + 1;
                    break;
                case '\n' when paren == 0 && bracket == 0 && brace == 0 && angle == 0:
                    var slice = CodeImportHelpers.StripComments(body[start..i]).Trim();
                    if (!string.IsNullOrWhiteSpace(slice) && slice.Contains(':') && !slice.EndsWith('|') && !slice.EndsWith('&'))
                    {
                        AddEntry(body, start, i, list);
                        start = i + 1;
                    }
                    break;
            }
        }

        if (start < body.Length)
        {
            AddEntry(body, start, body.Length, list);
        }

        return list;

        static void AddEntry(string src, int s, int e, List<(string, string)> dst)
        {
            var raw = src[s..e];
            if (string.IsNullOrWhiteSpace(CodeImportHelpers.StripComments(raw))) return;
            int firstNonWs = s;
            while (firstNonWs < e && char.IsWhiteSpace(src[firstNonWs])) firstNonWs++;
            var doc = CodeImportHelpers.ExtractLeadingComment(src, firstNonWs);
            dst.Add((raw, doc));
        }
    }

    private static int FindOpenBraceBeforeSemicolon(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] == '{') return i;
            if (text[i] == ';') return -1;
        }
        return -1;
    }

    private static List<string> ExtractExtendsClause(string headerClause)
    {
        var list = new List<string>();
        var m = Regex.Match(headerClause, @"\bextends\s+(.+?)(?:\bimplements\b|$)");
        if (!m.Success) return list;

        foreach (var part in CodeImportHelpers.SplitTopLevel(m.Groups[1].Value, ','))
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed)) list.Add(trimmed);
        }
        return list;
    }

    private static int FindTopLevelColon(string text)
    {
        int paren = 0, bracket = 0, brace = 0, angle = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'')
            {
                char q = c;
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\') { i += 2; continue; }
                    if (text[i] == q) break;
                    i++;
                }
                continue;
            }
            if (c == ':' && paren == 0 && bracket == 0 && brace == 0 && angle == 0) return i;
            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
                case '<': angle++; break;
                case '>': if (i > 0 && text[i - 1] != '=' && angle > 0) angle--; break;
            }
        }
        return -1;
    }

    private static string StripTopLevelInitializer(string typeAndDefault)
    {
        int paren = 0, bracket = 0, brace = 0, angle = 0;
        for (int i = 0; i < typeAndDefault.Length; i++)
        {
            char c = typeAndDefault[i];
            if (c is '"' or '\'')
            {
                char q = c;
                i++;
                while (i < typeAndDefault.Length)
                {
                    if (typeAndDefault[i] == '\\') { i += 2; continue; }
                    if (typeAndDefault[i] == q) break;
                    i++;
                }
                continue;
            }
            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
                case '<': angle++; break;
                case '>': if (i > 0 && typeAndDefault[i - 1] != '=' && angle > 0) angle--; break;
                case '=' when paren == 0 && bracket == 0 && brace == 0 && angle == 0:
                    if (i + 1 < typeAndDefault.Length && typeAndDefault[i + 1] == '>') break;
                    return typeAndDefault[..i].Trim();
            }
        }
        return typeAndDefault.Trim();
    }
}
