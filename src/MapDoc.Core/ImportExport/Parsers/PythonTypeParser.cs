using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class PythonTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.Python;

    private sealed class ParsedPyClass
    {
        public required TypeDefinition TypeDef { get; init; }
        public required List<string> BodyLines { get; init; }
        public List<string> BaseTypes { get; init; } = [];
    }

    private static readonly HashSet<string> FrameworkBaseClasses = new(StringComparer.Ordinal)
    {
        "BaseModel", "TypedDict", "NamedTuple", "object", "ABC", "Generic", "Protocol",
        "Enum", "IntEnum", "StrEnum", "Flag", "IntFlag"
    };

    [GeneratedRegex(@"^(\s*)class\s+([A-Za-z_]\w*)(?:\s*\(([^)]*)\))?\s*:")]
    private static partial Regex ClassHeaderRegex();

    [GeneratedRegex(@"Field\s*\((.*)\)", RegexOptions.Singleline)]
    private static partial Regex PydanticFieldRegex();

    [GeneratedRegex(@"alias\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex FieldAliasRegex();

    [GeneratedRegex(@"description\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex FieldDescRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var ns = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, null);
        var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var parsedClasses = new List<ParsedPyClass>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < lines.Length; i++)
        {
            var m = ClassHeaderRegex().Match(lines[i]);
            if (!m.Success) continue;

            int classIndent = m.Groups[1].Value.Length;
            // Only collect top-level classes (or indented class blocks that are not nested Config)
            var className = m.Groups[2].Value;
            var rawBases = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
            var bases = CodeImportHelpers.SplitTopLevel(rawBases, ',')
                .Select(b => b.Trim())
                .Where(b => !string.IsNullOrWhiteSpace(b) && !b.StartsWith("metaclass=", StringComparison.Ordinal))
                .ToList();

            var bodyLines = new List<string>();
            int j = i + 1;
            while (j < lines.Length)
            {
                var line = lines[j];
                if (string.IsNullOrWhiteSpace(line))
                {
                    bodyLines.Add(line);
                    j++;
                    continue;
                }

                int indent = CountLeadingSpaces(line);
                if (indent <= classIndent)
                {
                    break;
                }

                bodyLines.Add(line);
                j++;
            }

            if (className is "Config" or "Meta" && classIndent > 0)
            {
                i = j - 1;
                continue;
            }

            bool isEnum = bases.Any(b => b is "Enum" or "IntEnum" or "StrEnum" or "Flag" or "IntFlag" || b.EndsWith(".Enum", StringComparison.Ordinal));
            if (isEnum)
            {
                var enumMembers = new List<string>();
                foreach (var bl in bodyLines)
                {
                    var trimmed = bl.Trim();
                    if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith("\"\"\"") || trimmed.StartsWith("'''")) continue;
                    var eq = trimmed.IndexOf('=');
                    if (eq > 0)
                    {
                        var memberName = trimmed[..eq].Trim();
                        if (Regex.IsMatch(memberName, @"^[A-Za-z_]\w*$")) enumMembers.Add(memberName);
                    }
                }
                localEnums[className] = enumMembers;
                i = j - 1;
                continue;
            }

            var filteredBases = bases.Where(b =>
            {
                var simple = b.Contains('[') ? b[..b.IndexOf('[')] : b;
                simple = simple.Contains('.') ? simple[(simple.LastIndexOf('.') + 1)..] : simple;
                return !FrameworkBaseClasses.Contains(simple);
            }).ToList();

            var classDoc = ExtractPythonDocstring(bodyLines);
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = CodeImportHelpers.EnsureUniqueName(className, parsedClasses.Select(c => c.TypeDef).ToList()),
                Namespace = ns,
                Description = classDoc
            };

            parsedClasses.Add(new ParsedPyClass
            {
                TypeDef = typeDef,
                BodyLines = bodyLines,
                BaseTypes = filteredBases
            });
            localTypesByName.TryAdd(className, typeDef);
            localTypesByName.TryAdd(typeDef.Name, typeDef);
            i = j - 1;
        }

        // Bare annotated attributes fallback
        if (parsedClasses.Count == 0 && !string.IsNullOrWhiteSpace(code))
        {
            var fallbackDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = JsonTypeImporter.ToPascalIdentifier(options.FallbackRootTypeName),
                Namespace = ns,
                Description = "Derived from Python snippet."
            };
            parsedClasses.Add(new ParsedPyClass
            {
                TypeDef = fallbackDef,
                BodyLines = lines.ToList()
            });
            localTypesByName[fallbackDef.Name] = fallbackDef;
        }

        var warnings = new List<string>();
        var baseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pc in parsedClasses)
        {
            if (pc.BaseTypes.Count > 0)
            {
                baseMap[pc.TypeDef.Name] = pc.BaseTypes;
            }

            ParsePythonBody(pc.BodyLines, pc.TypeDef, ns, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
        }

        if (parsedClasses.Count == 1 && parsedClasses[0].TypeDef.Properties.Count == 0 && !ClassHeaderRegex().IsMatch(code))
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Python,
                ErrorMessage = localEnums.Count > 0
                    ? "Only Python Enum classes were found. Include at least one dataclass, BaseModel, or TypedDict class."
                    : "No Python class fields or type annotations were found."
            };
        }

        var orderedTypes = parsedClasses.Select(p => p.TypeDef).ToList();
        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, baseMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Python,
            DetectedMode = "Python",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static void ParsePythonBody(
        List<string> bodyLines,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        bool inDocstring = false;
        string? docDelimiter = null;
        int? bodyBaseIndent = null;

        for (int i = 0; i < bodyLines.Count; i++)
        {
            var rawLine = bodyLines[i];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            if (inDocstring)
            {
                if (trimmed.Contains(docDelimiter!, StringComparison.Ordinal))
                {
                    inDocstring = false;
                }
                continue;
            }

            if (trimmed.StartsWith("\"\"\"", StringComparison.Ordinal) || trimmed.StartsWith("'''", StringComparison.Ordinal))
            {
                var delim = trimmed[..3];
                if (trimmed.Length == 3 || trimmed.IndexOf(delim, 3, StringComparison.Ordinal) < 0)
                {
                    inDocstring = true;
                    docDelimiter = delim;
                }
                continue;
            }

            if (trimmed.StartsWith('#') || trimmed.StartsWith('@')) continue;

            int indent = CountLeadingSpaces(rawLine);
            bodyBaseIndent ??= indent;
            if (indent > bodyBaseIndent.Value) continue;

            // Skip methods and nested classes (e.g. class Config:)
            if (trimmed.StartsWith("def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("async def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("class ", StringComparison.Ordinal))
            {
                // Advance past indented block
                int k = i + 1;
                while (k < bodyLines.Count && (string.IsNullOrWhiteSpace(bodyLines[k]) || CountLeadingSpaces(bodyLines[k]) > indent))
                {
                    k++;
                }
                i = k - 1;
                continue;
            }

            // Accumulate multiline annotation if brackets/parens are unbalanced
            var combined = trimmed;
            while (HasUnbalancedDelimiters(combined) && i + 1 < bodyLines.Count)
            {
                i++;
                combined += " " + bodyLines[i].Trim();
            }

            var inlineComment = ExtractInlineHashComment(combined);
            var noComment = StripInlineHashComment(combined).Trim();

            int colonIdx = FindTopLevelColon(noComment);
            if (colonIdx <= 0) continue;

            var propName = noComment[..colonIdx].Trim();
            if (!Regex.IsMatch(propName, @"^[A-Za-z_]\w*$")) continue;
            if (propName is "model_config") continue;

            var rhs = noComment[(colonIdx + 1)..].Trim();
            string typeExpr = rhs;
            string defaultExpr = string.Empty;
            bool hasDefault = TrySplitTopLevelEquals(rhs, out var lhsType, out var rhsDefault);
            if (hasDefault)
            {
                typeExpr = lhsType.Trim();
                defaultExpr = rhsDefault.Trim();
            }

            // Unwrap ClassVar[...] -> skip class variables
            if (typeExpr.StartsWith("ClassVar", StringComparison.Ordinal)) continue;

            // Unwrap Annotated[T, ...]
            if (typeExpr.StartsWith("Annotated[", StringComparison.Ordinal) && typeExpr.EndsWith(']'))
            {
                var inner = typeExpr["Annotated[".Length..^1];
                typeExpr = CodeImportHelpers.SplitTopLevel(inner, ',').FirstOrDefault()?.Trim() ?? typeExpr;
            }

            string description = inlineComment;
            bool isOptional = hasDefault;

            if (!string.IsNullOrWhiteSpace(defaultExpr))
            {
                var fieldMatch = PydanticFieldRegex().Match(defaultExpr);
                if (fieldMatch.Success)
                {
                    var fieldArgs = fieldMatch.Groups[1].Value;
                    var aliasMatch = FieldAliasRegex().Match(fieldArgs);
                    if (aliasMatch.Success)
                    {
                        propName = aliasMatch.Groups[1].Value;
                    }
                    var descMatch = FieldDescRegex().Match(fieldArgs);
                    if (descMatch.Success && string.IsNullOrWhiteSpace(description))
                    {
                        description = descMatch.Groups[1].Value;
                    }
                    // Field(...) means required in Pydantic
                    if (Regex.IsMatch(fieldArgs, @"^\s*\.\.\.\s*(?:,|$)") ||
                        Regex.IsMatch(fieldArgs, @"\bdefault\s*=\s*\.\.\."))
                    {
                        isOptional = false;
                    }
                }
            }

            var (descriptor, isNullable, note) = MapPythonType(
                typeExpr,
                ownerType.Name,
                propName,
                ns,
                localTypes,
                localEnums,
                existingCatalog,
                warnings);

            if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrWhiteSpace(note))
            {
                description = note;
            }

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = propName,
                Description = description,
                Type = descriptor,
                IsNullable = isNullable,
                IsOptional = isOptional
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }
    }

    private static (TypeDescriptor Descriptor, bool IsNullable, string? Note) MapPythonType(
        string rawType,
        string ownerName,
        string propName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = rawType.Trim();

        // Forward reference string e.g. "OrderItem"
        if ((t.StartsWith('"') && t.EndsWith('"')) || (t.StartsWith('\'') && t.EndsWith('\'')))
        {
            t = t[1..^1].Trim();
        }

        // Union with | (Python 3.10+): str | None, None | str
        var pipeParts = CodeImportHelpers.SplitTopLevel(t, '|').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        bool isNullable = false;
        if (pipeParts.Count > 1)
        {
            var nonNone = pipeParts.Where(p => p is not "None" and not "NoneType").ToList();
            if (nonNone.Count < pipeParts.Count) isNullable = true;
            if (nonNone.Count == 0) return (TypeDescriptor.ScalarString(), true, null);
            t = nonNone[0];
        }

        // Bracketed generic types: Optional[T], Union[T, None], list[T], List[T], Sequence[T], set[T], dict[K,V], Literal[...]
        int lb = t.IndexOf('[');
        if (lb > 0 && t.EndsWith(']'))
        {
            var outer = t[..lb].Trim();
            var outerSimple = outer.Contains('.') ? outer[(outer.LastIndexOf('.') + 1)..] : outer;
            var inner = t[(lb + 1)..^1].Trim();

            if (outerSimple == "Optional")
            {
                var (innerDesc, _, note) = MapPythonType(inner, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (innerDesc, true, note);
            }

            if (outerSimple == "Union")
            {
                var parts = CodeImportHelpers.SplitTopLevel(inner, ',').Select(p => p.Trim()).ToList();
                bool hasNone = parts.Any(p => p is "None" or "NoneType");
                var firstNonNone = parts.FirstOrDefault(p => p is not "None" and not "NoneType") ?? "str";
                var (innerDesc, innerNull, note) = MapPythonType(firstNonNone, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (innerDesc, isNullable || hasNone || innerNull, note);
            }

            if (outerSimple is "list" or "List" or "Sequence" or "Iterable" or "Collection" or "set" or "Set" or "frozenset" or "FrozenSet")
            {
                var (elemDesc, elemNull, note) = MapPythonType(inner, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, note);
            }

            if (outerSimple is "tuple" or "Tuple")
            {
                var parts = CodeImportHelpers.SplitTopLevel(inner, ',').Select(p => p.Trim()).ToList();
                var elemType = parts.FirstOrDefault() ?? "str";
                var (elemDesc, elemNull, note) = MapPythonType(elemType, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, note);
            }

            if (outerSimple is "dict" or "Dict" or "Mapping" or "MutableMapping")
            {
                return (TypeDescriptor.ObjectOf(null), isNullable, null);
            }

            if (outerSimple == "Literal")
            {
                var literals = CodeImportHelpers.SplitTopLevel(inner, ',').Select(p => p.Trim().Trim('"', '\'')).ToList();
                return (TypeDescriptor.ScalarString(), isNullable, $"Literal values: {string.Join(", ", literals)}");
            }
        }

        var simple = t.Contains('.') ? t[(t.LastIndexOf('.') + 1)..] : t;
        switch (simple)
        {
            case "str":
                return (TypeDescriptor.ScalarString(), isNullable, null);
            case "UUID":
                return (TypeDescriptor.ScalarString(StringSubtype.Uuid), isNullable, null);
            case "date":
                return (TypeDescriptor.ScalarString(StringSubtype.Date), isNullable, null);
            case "time":
                return (TypeDescriptor.ScalarString(StringSubtype.Time), isNullable, null);
            case "datetime" or "AwareDatetime" or "NaiveDatetime":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), isNullable, null);
            case "timedelta":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), isNullable, null);
            case "EmailStr" or "NameEmail":
                return (TypeDescriptor.ScalarString(StringSubtype.Email), isNullable, null);
            case "AnyUrl" or "HttpUrl" or "AnyHttpUrl" or "PostgresDsn" or "RedisDsn":
                return (TypeDescriptor.ScalarString(StringSubtype.Uri), isNullable, null);
            case "bytes" or "bytearray":
                return (TypeDescriptor.ScalarString(StringSubtype.Base64), isNullable, null);
            case "bool":
                return (TypeDescriptor.ScalarBoolean(), isNullable, null);
            case "int" or "PositiveInt" or "NonNegativeInt":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), isNullable, null);
            case "float":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), isNullable, null);
            case "Decimal":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Decimal), isNullable, null);
            case "dict" or "Dict" or "Any" or "object" or "JsonValue":
                return (TypeDescriptor.ObjectOf(null), isNullable, null);
            case "list" or "List" or "set" or "Set" or "tuple" or "Tuple":
                return (TypeDescriptor.ArrayOf(TypeDescriptor.ScalarString()), isNullable, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings, out var enumNote);
        return (resolved, isNullable, enumNote);
    }

    private static string ExtractPythonDocstring(List<string> bodyLines)
    {
        for (int i = 0; i < bodyLines.Count; i++)
        {
            var trimmed = bodyLines[i].Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#')) continue;
            if (trimmed.StartsWith("\"\"\"", StringComparison.Ordinal) || trimmed.StartsWith("'''", StringComparison.Ordinal))
            {
                var delim = trimmed[..3];
                var rest = trimmed[3..];
                int closeIdx = rest.IndexOf(delim, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    return rest[..closeIdx].Trim();
                }

                var parts = new List<string> { rest.Trim() };
                for (int j = i + 1; j < bodyLines.Count; j++)
                {
                    var line = bodyLines[j].Trim();
                    int end = line.IndexOf(delim, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        parts.Add(line[..end].Trim());
                        break;
                    }
                    parts.Add(line);
                }
                return string.Join(' ', parts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
            }
            break;
        }
        return string.Empty;
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        foreach (char c in line)
        {
            if (c == ' ') count++;
            else if (c == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static bool HasUnbalancedDelimiters(string text)
    {
        int paren = 0, bracket = 0, brace = 0;
        bool inStr = false;
        char q = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr)
            {
                if (c == '\\') { i++; continue; }
                if (c == q) inStr = false;
                continue;
            }
            if (c is '"' or '\'') { inStr = true; q = c; continue; }
            if (c == '#') break;
            switch (c)
            {
                case '(': paren++; break;
                case ')': paren--; break;
                case '[': bracket++; break;
                case ']': bracket--; break;
                case '{': brace++; break;
                case '}': brace--; break;
            }
        }
        return paren > 0 || bracket > 0 || brace > 0;
    }

    private static string ExtractInlineHashComment(string line)
    {
        bool inStr = false;
        char q = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inStr)
            {
                if (c == '\\') { i++; continue; }
                if (c == q) inStr = false;
                continue;
            }
            if (c is '"' or '\'') { inStr = true; q = c; continue; }
            if (c == '#') return line[(i + 1)..].Trim();
        }
        return string.Empty;
    }

    private static string StripInlineHashComment(string line)
    {
        bool inStr = false;
        char q = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inStr)
            {
                if (c == '\\') { i++; continue; }
                if (c == q) inStr = false;
                continue;
            }
            if (c is '"' or '\'') { inStr = true; q = c; continue; }
            if (c == '#') return line[..i];
        }
        return line;
    }

    private static int FindTopLevelColon(string text)
    {
        int paren = 0, bracket = 0, brace = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ':' && paren == 0 && bracket == 0 && brace == 0) return i;
            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
            }
        }
        return -1;
    }

    private static bool TrySplitTopLevelEquals(string text, out string left, out string right)
    {
        int paren = 0, bracket = 0, brace = 0;
        bool inStr = false;
        char q = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr)
            {
                if (c == '\\') { i++; continue; }
                if (c == q) inStr = false;
                continue;
            }
            if (c is '"' or '\'') { inStr = true; q = c; continue; }
            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
                case '=' when paren == 0 && bracket == 0 && brace == 0:
                    left = text[..i];
                    right = text[(i + 1)..];
                    return true;
            }
        }
        left = text;
        right = string.Empty;
        return false;
    }
}
