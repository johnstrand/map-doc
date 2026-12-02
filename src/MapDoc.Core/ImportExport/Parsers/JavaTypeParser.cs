using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class JavaTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.Java;

    private sealed class ParsedJavaType
    {
        public required TypeDefinition TypeDef { get; init; }
        public string RawParams { get; init; } = string.Empty;
        public string RawBody { get; init; } = string.Empty;
        public List<string> BaseTypes { get; init; } = [];
    }

    [GeneratedRegex(@"(?m)^\s*package\s+([A-Za-z_][\w.]*)\s*;")]
    private static partial Regex PackageRegex();

    [GeneratedRegex(@"(?m)\b(?:public|protected|private)?\s*(?:static\s+)?enum\s+([A-Za-z_]\w*)(?:\s+implements\s+[^{]+)?\s*\{")]
    private static partial Regex EnumDeclRegex();

    [GeneratedRegex(@"(?:public|protected|private|static|final|abstract|sealed|non-sealed|\s)*\b(record|class|interface)\s+([A-Za-z_]\w*)(?:<[^>]+>)?\s*(?:\(([^)]*)\))?(?:\s+extends\s+([^{;\n]+?))?(?:\s+implements\s+[^{;\n]+?)?(?:\s+permits\s+[^{;\n]+?)?\s*\{")]
    private static partial Regex TypeDeclRegex();

    [GeneratedRegex(@"@(?:JsonProperty|SerializedName)\s*\(\s*(?:value\s*=\s*)?""([^""]+)""\s*\)")]
    private static partial Regex JsonPropAttrRegex();

    [GeneratedRegex(@"@(?:Nullable|CheckForNull)\b")]
    private static partial Regex NullableAttrRegex();

    [GeneratedRegex(@"@(?:NotNull|NonNull|Nonnull|NotBlank|NotEmpty)\b")]
    private static partial Regex NotNullAttrRegex();

    [GeneratedRegex(@"@Email\b")]
    private static partial Regex EmailAttrRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var pkgMatch = PackageRegex().Match(code);
        var derivedNs = pkgMatch.Success ? pkgMatch.Groups[1].Value : string.Empty;
        var effectiveNs = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, derivedNs);

        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match em in EnumDeclRegex().Matches(code))
        {
            var enumName = em.Groups[1].Value;
            int open = code.IndexOf('{', em.Index);
            int close = CodeImportHelpers.FindMatchingDelimiter(code, open, '{', '}');
            if (close < 0) continue;

            var body = CodeImportHelpers.StripComments(code[(open + 1)..close]);
            int semi = body.IndexOf(';');
            if (semi >= 0) body = body[..semi];
            var members = CodeImportHelpers.SplitTopLevel(body, ',')
                .Select(s => s.Split('(')[0].Trim())
                .Where(s => Regex.IsMatch(s, @"^[A-Za-z_]\w*$"))
                .ToList();
            localEnums[enumName] = members;
        }

        var parsedTypes = new List<ParsedJavaType>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        int pos = 0;
        while (pos < code.Length)
        {
            var m = TypeDeclRegex().Match(code, pos);
            if (!m.Success) break;

            int openBrace = m.Index + m.Length - 1;
            int closeBrace = CodeImportHelpers.FindMatchingDelimiter(code, openBrace, '{', '}');
            if (closeBrace < 0)
            {
                pos = openBrace + 1;
                continue;
            }

            var typeName = m.Groups[2].Value;
            var rawParams = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
            var rawBases = m.Groups[4].Success ? m.Groups[4].Value : string.Empty;

            var baseList = string.IsNullOrWhiteSpace(rawBases)
                ? []
                : CodeImportHelpers.SplitTopLevel(rawBases, ',').Select(b => b.Trim()).Where(b => b.Length > 0).ToList();

            var doc = CodeImportHelpers.ExtractLeadingComment(code, m.Index);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = CodeImportHelpers.EnsureUniqueName(typeName, parsedTypes.Select(p => p.TypeDef).ToList()),
                Namespace = effectiveNs,
                Description = doc
            };

            parsedTypes.Add(new ParsedJavaType
            {
                TypeDef = typeDef,
                RawParams = rawParams,
                RawBody = code[(openBrace + 1)..closeBrace],
                BaseTypes = baseList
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
                DetectedLanguage = CodeImportLanguage.Java,
                ErrorMessage = localEnums.Count > 0
                    ? "Only Java enum declarations were found. Include at least one class or record."
                    : "No Java class, record, or interface declarations were found."
            };
        }

        var warnings = new List<string>();
        var baseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pt in parsedTypes)
        {
            if (pt.BaseTypes.Count > 0)
            {
                baseMap[pt.TypeDef.Name] = pt.BaseTypes;
            }

            if (!string.IsNullOrWhiteSpace(pt.RawParams))
            {
                foreach (var param in CodeImportHelpers.SplitTopLevel(pt.RawParams, ','))
                {
                    ParseJavaDeclaration(param, string.Empty, pt.TypeDef, effectiveNs, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
                }
            }

            ParseJavaBody(pt.RawBody, pt.TypeDef, effectiveNs, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
        }

        var orderedTypes = parsedTypes.Select(p => p.TypeDef).ToList();
        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, baseMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Java,
            DetectedMode = "Java",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static void ParseJavaBody(
        string body,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        int start = 0;
        int paren = 0, brace = 0, bracket = 0;

        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c is '"' or '\'')
            {
                char q = c;
                i++;
                while (i < body.Length)
                {
                    if (body[i] == '\\') { i += 2; continue; }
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
                case '}':
                    if (brace > 0) brace--;
                    if (brace == 0 && paren == 0)
                    {
                        // End of method/constructor/nested block — skip it
                        start = i + 1;
                    }
                    break;
                case ';' when brace == 0 && paren == 0 && bracket == 0:
                    var stmt = body[start..i];
                    int firstNonWs = start;
                    while (firstNonWs < i && char.IsWhiteSpace(body[firstNonWs])) firstNonWs++;
                    var doc = CodeImportHelpers.ExtractLeadingComment(body, firstNonWs);
                    ParseJavaDeclaration(stmt, doc, ownerType, ns, localTypes, localEnums, existingCatalog, warnings);
                    start = i + 1;
                    break;
            }
        }
    }

    private static void ParseJavaDeclaration(
        string rawDecl,
        string docComment,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var clean = CodeImportHelpers.StripComments(rawDecl).Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;

        // Skip static / methods
        if (Regex.IsMatch(clean, @"\bstatic\b")) return;

        // Extract annotations
        var (annots, withoutAnnots) = ExtractLeadingAnnotations(clean);
        var decl = withoutAnnots.Trim();
        if (string.IsNullOrWhiteSpace(decl)) return;

        // Strip initializer `= ...`
        int eqIdx = FindTopLevelEquals(decl);
        bool hasInitializer = eqIdx > 0;
        if (eqIdx > 0)
        {
            decl = decl[..eqIdx].Trim();
        }

        // Skip abstract method signatures like `String getName()`
        if (decl.Contains('(')) return;

        decl = Regex.Replace(decl, @"\b(?:public|private|protected|final|transient|volatile)\b", " ").Trim();
        var (typeStr, fieldName) = SplitJavaTypeAndName(decl);
        if (string.IsNullOrWhiteSpace(typeStr) || string.IsNullOrWhiteSpace(fieldName)) return;

        var jsonAttr = JsonPropAttrRegex().Match(annots);
        if (jsonAttr.Success)
        {
            fieldName = jsonAttr.Groups[1].Value;
        }

        var (descriptor, isOptionalWrapper, isBoxedOrRefNullable, enumNote) = MapJavaType(
            typeStr,
            ownerType.Name,
            fieldName,
            ns,
            localTypes,
            localEnums,
            existingCatalog,
            warnings);

        if (EmailAttrRegex().IsMatch(annots) && descriptor.BaseKind == BaseTypeKind.String && descriptor.StringSubtype == StringSubtype.None)
        {
            descriptor.StringSubtype = StringSubtype.Email;
        }

        bool isNullable = isOptionalWrapper || NullableAttrRegex().IsMatch(annots) || (isBoxedOrRefNullable && !NotNullAttrRegex().IsMatch(annots));
        bool isOptional = isOptionalWrapper || (hasInitializer && !NotNullAttrRegex().IsMatch(annots));

        var prop = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = ownerType.Id,
            Name = fieldName,
            Description = !string.IsNullOrWhiteSpace(docComment) ? docComment : (enumNote ?? string.Empty),
            Type = descriptor,
            IsNullable = isNullable,
            IsOptional = isOptional
        };
        prop.SyncReferencedType();
        ownerType.Properties.Add(prop);
    }

    private static (TypeDescriptor Descriptor, bool IsOptionalWrapper, bool IsNullableDefault, string? EnumNote) MapJavaType(
        string rawType,
        string ownerName,
        string fieldName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = Regex.Replace(rawType.Trim(), @"\s+", " ");

        if (t == "byte[]")
        {
            return (TypeDescriptor.ScalarString(StringSubtype.Base64), false, true, null);
        }

        if (t.EndsWith("[]", StringComparison.Ordinal))
        {
            var elem = t[..^2].Trim();
            var (elemDesc, _, elemNull, note) = MapJavaType(elem, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), false, true, note);
        }

        int lt = t.IndexOf('<');
        if (lt > 0 && t.EndsWith('>'))
        {
            var outer = t[..lt].Trim();
            var outerSimple = outer.Contains('.') ? outer[(outer.LastIndexOf('.') + 1)..] : outer;
            var inner = t[(lt + 1)..^1].Trim();

            if (outerSimple == "Optional")
            {
                var (innerDesc, _, _, note) = MapJavaType(inner, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (innerDesc, true, true, note);
            }

            if (outerSimple is "List" or "ArrayList" or "LinkedList" or "Set" or "HashSet" or "LinkedHashSet" or "TreeSet" or "Collection" or "Iterable" or "Stream")
            {
                var (elemDesc, _, elemNull, note) = MapJavaType(inner, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), false, true, note);
            }

            if (outerSimple is "Map" or "HashMap" or "LinkedHashMap" or "TreeMap" or "ConcurrentHashMap")
            {
                return (TypeDescriptor.ObjectOf(null), false, true, null);
            }
        }

        var simple = t.Contains('.') ? t[(t.LastIndexOf('.') + 1)..] : t;

        switch (simple)
        {
            case "boolean":
                return (TypeDescriptor.ScalarBoolean(), false, false, null);
            case "Boolean":
                return (TypeDescriptor.ScalarBoolean(), false, true, null);
            case "byte" or "short" or "int":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), false, false, null);
            case "Byte" or "Short" or "Integer":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), false, true, null);
            case "long":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), false, false, null);
            case "Long" or "BigInteger":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), false, true, null);
            case "float":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), false, false, null);
            case "Float":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), false, true, null);
            case "double":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), false, false, null);
            case "Double":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), false, true, null);
            case "BigDecimal":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Decimal), false, true, null);
            case "char" or "Character" or "String" or "CharSequence":
                return (TypeDescriptor.ScalarString(), false, simple != "char", null);
            case "UUID":
                return (TypeDescriptor.ScalarString(StringSubtype.Uuid), false, true, null);
            case "LocalDate":
                return (TypeDescriptor.ScalarString(StringSubtype.Date), false, true, null);
            case "LocalTime" or "OffsetTime":
                return (TypeDescriptor.ScalarString(StringSubtype.Time), false, true, null);
            case "LocalDateTime" or "OffsetDateTime" or "ZonedDateTime" or "Instant" or "Date" or "Timestamp":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), false, true, null);
            case "Duration":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), false, true, null);
            case "URI" or "URL":
                return (TypeDescriptor.ScalarString(StringSubtype.Uri), false, true, null);
            case "Object" or "JsonNode" or "ObjectNode" or "JsonObject":
                return (TypeDescriptor.ObjectOf(null), false, true, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings, out var enumNote);
        return (resolved, false, true, enumNote);
    }

    private static (string Annotations, string Remainder) ExtractLeadingAnnotations(string text)
    {
        int i = 0;
        var sb = new System.Text.StringBuilder();
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i < text.Length && text[i] == '@')
            {
                int start = i;
                i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '.')) i++;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i < text.Length && text[i] == '(')
                {
                    int close = CodeImportHelpers.FindMatchingDelimiter(text, i, '(', ')');
                    if (close > i) i = close + 1;
                }
                sb.Append(text, start, i - start).Append(' ');
            }
            else
            {
                break;
            }
        }
        return (sb.ToString(), i < text.Length ? text[i..] : string.Empty);
    }

    private static int FindTopLevelEquals(string text)
    {
        int angle = 0, paren = 0, bracket = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '<': angle++; break;
                case '>': if (angle > 0) angle--; break;
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '=' when angle == 0 && paren == 0 && bracket == 0:
                    return i;
            }
        }
        return -1;
    }

    private static (string TypeStr, string Name) SplitJavaTypeAndName(string decl)
    {
        var trimmed = Regex.Replace(decl.Trim(), @"\s+", " ");
        int lastSpace = -1;
        int angle = 0, bracket = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            switch (c)
            {
                case '<': angle++; break;
                case '>': if (angle > 0) angle--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case ' ' when angle == 0 && bracket == 0:
                    lastSpace = i;
                    break;
            }
        }
        if (lastSpace <= 0) return (string.Empty, string.Empty);
        var typePart = trimmed[..lastSpace].Trim();
        var namePart = trimmed[(lastSpace + 1)..].Trim();
        if (!Regex.IsMatch(namePart, @"^[A-Za-z_]\w*$")) return (string.Empty, string.Empty);
        return (typePart, namePart);
    }
}
