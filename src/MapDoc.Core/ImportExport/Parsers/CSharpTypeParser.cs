using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class CSharpTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.CSharp;

    private sealed class ParsedCSharpType
    {
        public required TypeDefinition TypeDef { get; init; }
        public string RawParams { get; init; } = string.Empty;
        public string RawBody { get; init; } = string.Empty;
        public List<string> BaseTypes { get; init; } = [];
    }

    [GeneratedRegex(@"(?m)^\s*namespace\s+([A-Za-z_][\w.]*)\s*(?:;|\{)")]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"(?m)\b(?:(?:public|internal|private|protected|file|new)\s+)*enum\s+([A-Za-z_]\w*)(?:\s*:\s*([A-Za-z_][\w.]*))?\s*\{")]
    private static partial Regex EnumDeclRegex();

    [GeneratedRegex(@"(?:(?:public|internal|private|protected|file|static|sealed|abstract|partial|readonly|new)\s+)*\b(record\s+class|record\s+struct|record|class|struct|interface)\s+([A-Za-z_]\w*)(?:<[^>]+>)?\s*(?:\(([^)]*)\))?(?:\s*:\s*([^{;]+?))?(?:\s*where\b[^{;]+?)?\s*(\{|;)")]
    private static partial Regex TypeDeclRegex();

    [GeneratedRegex(@"\[JsonPropertyName\s*\(\s*""([^""]+)""\s*\)\]")]
    private static partial Regex JsonPropNameAttrRegex();

    [GeneratedRegex(@"\[JsonProperty\s*\(\s*""([^""]+)""\s*\)\]")]
    private static partial Regex NewtonsoftPropAttrRegex();

    [GeneratedRegex(@"\[Description\s*\(\s*""([^""]+)""\s*\)\]")]
    private static partial Regex DescriptionAttrRegex();

    [GeneratedRegex(@"\[EmailAddress\b")]
    private static partial Regex EmailAttrRegex();

    [GeneratedRegex(@"\[Url\b")]
    private static partial Regex UrlAttrRegex();

    [GeneratedRegex(@"\[Required\b")]
    private static partial Regex RequiredAttrRegex();

    [GeneratedRegex(@"^Nullable<\s*(.+)\s*>$", RegexOptions.IgnoreCase)]
    private static partial Regex NullableGenericRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var nsMatch = NamespaceRegex().Match(code);
        var derivedNs = nsMatch.Success ? nsMatch.Groups[1].Value : string.Empty;
        var effectiveNs = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, derivedNs);

        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var enumTypes = new List<TypeDefinition>();
        var parsedTypes = new List<ParsedCSharpType>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        CollectEnums(code, effectiveNs, enumTypes, localTypesByName, localEnums);
        CollectTypesInBlock(code, effectiveNs, parsedTypes, localTypesByName);

        // Bare property snippet fallback (only if no enum-only declarations were found)
        if (parsedTypes.Count == 0 && enumTypes.Count == 0 && !string.IsNullOrWhiteSpace(code))
        {
            var fallbackName = JsonTypeImporter.ToPascalIdentifier(options.FallbackRootTypeName);
            var fallbackDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = fallbackName,
                Namespace = effectiveNs,
                Description = "Derived from C# snippet."
            };
            parsedTypes.Add(new ParsedCSharpType
            {
                TypeDef = fallbackDef,
                RawBody = code
            });
            localTypesByName[fallbackDef.Name] = fallbackDef;
        }

        if (parsedTypes.Count == 0 && enumTypes.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.CSharp,
                ErrorMessage = "No C# classes, records, interfaces, enums, or properties were found."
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
                ParsePrimaryConstructorParams(pt.RawParams, pt.TypeDef, effectiveNs, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
            }

            if (!string.IsNullOrWhiteSpace(pt.RawBody))
            {
                ParseTypeBodyMembers(pt.RawBody, pt.TypeDef, effectiveNs, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings);
            }
        }

        // Remove bare fallback if it produced zero properties
        if (parsedTypes.Count == 1 && enumTypes.Count == 0 && parsedTypes[0].TypeDef.Properties.Count == 0 && !TypeDeclRegex().IsMatch(code))
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.CSharp,
                ErrorMessage = "Could not extract any C# properties from the provided snippet."
            };
        }

        var orderedTypes = parsedTypes.Select(p => p.TypeDef).Concat(enumTypes).ToList();
        CodeImportHelpers.ApplyInheritance(orderedTypes, localTypesByName, baseMap, options.ExistingCatalogTypes);

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.CSharp,
            DetectedMode = "C#",
            GeneratedTypes = orderedTypes,
            Warnings = warnings
        };
    }

    private static void CollectEnums(
        string text,
        string ns,
        List<TypeDefinition> enumTypes,
        Dictionary<string, TypeDefinition> localTypesByName,
        Dictionary<string, List<string>> legacyEnumNames)
    {
        foreach (Match m in EnumDeclRegex().Matches(text))
        {
            int lineStart = m.Index > 0 ? text.LastIndexOf('\n', m.Index - 1) + 1 : 0;
            var linePrefix = text[lineStart..m.Index].TrimStart();
            if (linePrefix.StartsWith("//", StringComparison.Ordinal) || linePrefix.StartsWith('*'))
            {
                continue;
            }

            var enumName = m.Groups[1].Value;
            int openBrace = text.IndexOf('{', m.Index);
            int closeBrace = CodeImportHelpers.FindMatchingDelimiter(text, openBrace, '{', '}');
            if (closeBrace < 0) continue;

            bool isFlags = HasFlagsAttributeBefore(text, m.Index);
            var docComment = CodeImportHelpers.ExtractLeadingComment(text, m.Index);
            var rawBody = text[(openBrace + 1)..closeBrace];

            var members = ParseEnumMembers(rawBody);
            var uniqueName = CodeImportHelpers.EnsureUniqueName(enumName, localTypesByName.Values.ToList());

            var enumType = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Kind = TypeDefinitionKind.Enum,
                IsFlagsEnum = isFlags,
                Name = uniqueName,
                Namespace = ns,
                Description = docComment,
                EnumMembers = members
            };

            enumTypes.Add(enumType);
            localTypesByName.TryAdd(enumName, enumType);
            localTypesByName.TryAdd(uniqueName, enumType);
            legacyEnumNames[enumName] = members.Select(x => x.Name).ToList();
        }
    }

    private static bool HasFlagsAttributeBefore(string text, int declIndex)
    {
        var lines = text[..Math.Clamp(declIndex, 0, text.Length)].Split('\n');
        var attrText = new System.Text.StringBuilder();

        // Check trailing text on the declaration's own line first (e.g., "[Flags] public enum Foo")
        if (lines.Length > 0)
        {
            attrText.AppendLine(lines[^1]);
        }

        for (int i = lines.Length - 2; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith("*", StringComparison.Ordinal) ||
                trimmed.EndsWith("*/", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                attrText.AppendLine(trimmed);
                continue;
            }

            break;
        }

        return Regex.IsMatch(attrText.ToString(), @"\[\s*(?:System\.)?Flags(?:Attribute)?(?:\s*\(\s*\))?\s*\]", RegexOptions.IgnoreCase);
    }

    private static List<EnumMemberDefinition> ParseEnumMembers(string rawBody)
    {
        var members = new List<EnumMemberDefinition>();
        var resolved = new Dictionary<string, long>(StringComparer.Ordinal);
        long nextValue = 0;

        foreach (var rawSegment in CodeImportHelpers.SplitTopLevel(rawBody, ',', ignoreAngleBrackets: true))
        {
            int declIndex = FindFirstNonCommentIndex(rawSegment);
            var docComment = CodeImportHelpers.ExtractLeadingComment(rawSegment, declIndex);
            var cleanSegment = CodeImportHelpers.StripComments(rawSegment).Trim();
            if (string.IsNullOrWhiteSpace(cleanSegment)) continue;

            var (attrBlock, remainder) = ExtractLeadingAttributes(cleanSegment);
            var decl = remainder.Trim();
            if (string.IsNullOrWhiteSpace(decl)) continue;

            string memberName;
            long value;
            if (TrySplitTopLevelEquals(decl, out var lhs, out var rhs))
            {
                memberName = lhs.Trim().TrimStart('@');
                if (TryEvaluateEnumExpr(rhs.Trim(), resolved, out var parsedVal))
                {
                    value = parsedVal;
                }
                else
                {
                    value = nextValue;
                }
            }
            else
            {
                memberName = decl.Trim().TrimStart('@');
                value = nextValue;
            }

            if (string.IsNullOrWhiteSpace(memberName) || !Regex.IsMatch(memberName, @"^[A-Za-z_]\w*$"))
            {
                continue;
            }

            var descAttr = DescriptionAttrRegex().Match(attrBlock);
            var description = !string.IsNullOrWhiteSpace(docComment)
                ? docComment
                : (descAttr.Success ? descAttr.Groups[1].Value : string.Empty);

            members.Add(new EnumMemberDefinition
            {
                Name = memberName,
                Value = value,
                Description = description
            });

            resolved[memberName] = value;
            nextValue = unchecked(value + 1);
        }

        return members;
    }

    private static int FindFirstNonCommentIndex(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl < 0 ? text.Length : nl + 1;
                continue;
            }
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                continue;
            }
            break;
        }
        return i;
    }

    private static bool TryEvaluateEnumExpr(string expr, IReadOnlyDictionary<string, long> symbols, out long result)
    {
        var parser = new EnumExprParser(expr, symbols);
        if (parser.TryParse(out result) && parser.AtEnd)
        {
            return true;
        }
        result = 0;
        return false;
    }

    private ref struct EnumExprParser(string input, IReadOnlyDictionary<string, long> symbols)
    {
        private readonly string _input = input;
        private readonly IReadOnlyDictionary<string, long> _symbols = symbols;
        private int _pos = 0;

        public bool AtEnd
        {
            get
            {
                SkipWs();
                return _pos >= _input.Length;
            }
        }

        public bool TryParse(out long value) => TryParseOr(out value);

        private bool TryParseOr(out long value)
        {
            if (!TryParseXor(out value)) return false;
            while (Match('|'))
            {
                if (!TryParseXor(out var rhs)) return false;
                value |= rhs;
            }
            return true;
        }

        private bool TryParseXor(out long value)
        {
            if (!TryParseAnd(out value)) return false;
            while (Match('^'))
            {
                if (!TryParseAnd(out var rhs)) return false;
                value ^= rhs;
            }
            return true;
        }

        private bool TryParseAnd(out long value)
        {
            if (!TryParseShift(out value)) return false;
            while (Match('&'))
            {
                if (!TryParseShift(out var rhs)) return false;
                value &= rhs;
            }
            return true;
        }

        private bool TryParseShift(out long value)
        {
            if (!TryParseAdditive(out value)) return false;
            while (true)
            {
                if (Match("<<"))
                {
                    if (!TryParseAdditive(out var rhs)) return false;
                    value <<= (int)rhs;
                }
                else if (Match(">>"))
                {
                    if (!TryParseAdditive(out var rhs)) return false;
                    value >>= (int)rhs;
                }
                else
                {
                    break;
                }
            }
            return true;
        }

        private bool TryParseAdditive(out long value)
        {
            if (!TryParseUnary(out value)) return false;
            while (true)
            {
                if (Match('+'))
                {
                    if (!TryParseUnary(out var rhs)) return false;
                    value = unchecked(value + rhs);
                }
                else if (Match('-'))
                {
                    if (!TryParseUnary(out var rhs)) return false;
                    value = unchecked(value - rhs);
                }
                else
                {
                    break;
                }
            }
            return true;
        }

        private bool TryParseUnary(out long value)
        {
            if (Match('+')) return TryParseUnary(out value);
            if (Match('-'))
            {
                if (!TryParseUnary(out var v)) { value = 0; return false; }
                value = unchecked(-v);
                return true;
            }
            if (Match('~'))
            {
                if (!TryParseUnary(out var v)) { value = 0; return false; }
                value = ~v;
                return true;
            }
            return TryParsePrimary(out value);
        }

        private bool TryParsePrimary(out long value)
        {
            SkipWs();
            value = 0;
            if (_pos >= _input.Length) return false;

            if (Match('('))
            {
                if (!TryParseOr(out value)) return false;
                return Match(')');
            }

            // Qualified or simple member identifier (e.g. Read or FlagsEnum.Read)
            if (char.IsLetter(_input[_pos]) || _input[_pos] == '_')
            {
                int start = _pos;
                while (_pos < _input.Length && (char.IsLetterOrDigit(_input[_pos]) || _input[_pos] is '_' or '.'))
                {
                    _pos++;
                }
                var ident = _input[start.._pos];
                var simple = ident.Contains('.') ? ident[(ident.LastIndexOf('.') + 1)..] : ident;
                return _symbols.TryGetValue(ident, out value) || _symbols.TryGetValue(simple, out value);
            }

            // Integer literal (decimal, 0x hex, 0b binary, underscores, U/L suffixes)
            if (char.IsDigit(_input[_pos]))
            {
                int start = _pos;
                while (_pos < _input.Length && (char.IsLetterOrDigit(_input[_pos]) || _input[_pos] == '_'))
                {
                    _pos++;
                }
                var token = _input[start.._pos].Replace("_", string.Empty, StringComparison.Ordinal).TrimEnd('u', 'U', 'l', 'L');
                if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return ulong.TryParse(token[2..], System.Globalization.NumberStyles.HexNumber, null, out var uhex) && AssignUnchecked(uhex, out value);
                }
                if (token.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        value = unchecked((long)Convert.ToUInt64(token[2..], 2));
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }
                return long.TryParse(token, out value) ||
                       (ulong.TryParse(token, out var udec) && AssignUnchecked(udec, out value));
            }

            return false;
        }

        private static bool AssignUnchecked(ulong u, out long value)
        {
            value = unchecked((long)u);
            return true;
        }

        private void SkipWs()
        {
            while (_pos < _input.Length && char.IsWhiteSpace(_input[_pos])) _pos++;
        }

        private bool Match(char ch)
        {
            SkipWs();
            if (_pos < _input.Length && _input[_pos] == ch)
            {
                _pos++;
                return true;
            }
            return false;
        }

        private bool Match(string op)
        {
            SkipWs();
            if (_pos + op.Length <= _input.Length && _input.AsSpan(_pos, op.Length).SequenceEqual(op))
            {
                _pos += op.Length;
                return true;
            }
            return false;
        }
    }

    private static void CollectTypesInBlock(
        string blockText,
        string ns,
        List<ParsedCSharpType> parsedTypes,
        Dictionary<string, TypeDefinition> localTypesByName)
    {
        int pos = 0;
        while (pos < blockText.Length)
        {
            var m = TypeDeclRegex().Match(blockText, pos);
            if (!m.Success) break;

            // Ensure match isn't inside a comment or string by checking if line starts with comment
            int lineStart = m.Index > 0 ? blockText.LastIndexOf('\n', m.Index - 1) + 1 : 0;
            var linePrefix = blockText[lineStart..m.Index].TrimStart();
            if (linePrefix.StartsWith("//", StringComparison.Ordinal) || linePrefix.StartsWith('*'))
            {
                pos = m.Index + m.Length;
                continue;
            }

            var typeName = m.Groups[2].Value;
            var rawParams = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
            var rawBases = m.Groups[4].Success ? m.Groups[4].Value : string.Empty;
            var terminator = m.Groups[5].Value;

            var docComment = CodeImportHelpers.ExtractLeadingComment(blockText, m.Index);
            var baseList = string.IsNullOrWhiteSpace(rawBases)
                ? []
                : CodeImportHelpers.SplitTopLevel(rawBases, ',')
                    .Select(b => b.Trim())
                    .Where(b => !string.IsNullOrWhiteSpace(b))
                    .ToList();

            string body = string.Empty;
            int nextPos = m.Index + m.Length;

            if (terminator == "{")
            {
                int openBrace = m.Index + m.Length - 1;
                int closeBrace = CodeImportHelpers.FindMatchingDelimiter(blockText, openBrace, '{', '}');
                if (closeBrace > openBrace)
                {
                    body = blockText[(openBrace + 1)..closeBrace];
                    nextPos = closeBrace + 1;
                }
            }

            // Skip static/empty wrapper classes only if they look like a namespace block? No, namespace uses keyword `namespace`.
            var uniqueName = CodeImportHelpers.EnsureUniqueName(typeName, parsedTypes.Select(p => p.TypeDef).ToList());
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = uniqueName,
                Namespace = ns,
                Description = docComment
            };

            // Extract nested types from body and remove their text so they aren't parsed as properties
            var cleanedBody = ExtractAndRemoveNestedTypes(body, ns, parsedTypes, localTypesByName);

            var parsed = new ParsedCSharpType
            {
                TypeDef = typeDef,
                RawParams = rawParams,
                RawBody = cleanedBody,
                BaseTypes = baseList
            };

            parsedTypes.Add(parsed);
            localTypesByName.TryAdd(typeName, typeDef);
            localTypesByName.TryAdd(uniqueName, typeDef);

            pos = nextPos;
        }
    }

    private static string ExtractAndRemoveNestedTypes(
        string body,
        string ns,
        List<ParsedCSharpType> parsedTypes,
        Dictionary<string, TypeDefinition> localTypesByName)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        var spansToRemove = new List<(int Start, int Length)>();
        int pos = 0;
        while (pos < body.Length)
        {
            var m = TypeDeclRegex().Match(body, pos);
            if (!m.Success) break;

            int lineStart = m.Index > 0 ? body.LastIndexOf('\n', m.Index - 1) + 1 : 0;
            var linePrefix = body[lineStart..m.Index].TrimStart();
            if (linePrefix.StartsWith("//", StringComparison.Ordinal) || linePrefix.StartsWith('*'))
            {
                pos = m.Index + m.Length;
                continue;
            }

            int endIdx = m.Index + m.Length;
            if (m.Groups[5].Value == "{")
            {
                int openBrace = m.Index + m.Length - 1;
                int closeBrace = CodeImportHelpers.FindMatchingDelimiter(body, openBrace, '{', '}');
                if (closeBrace > openBrace)
                {
                    endIdx = closeBrace + 1;
                }
            }

            var nestedSnippet = body[m.Index..endIdx];
            CollectTypesInBlock(nestedSnippet, ns, parsedTypes, localTypesByName);
            spansToRemove.Add((m.Index, endIdx - m.Index));
            pos = endIdx;
        }

        if (spansToRemove.Count == 0) return body;

        var result = body;
        for (int i = spansToRemove.Count - 1; i >= 0; i--)
        {
            var (start, len) = spansToRemove[i];
            result = result.Remove(start, len);
        }
        return result;
    }

    private static void ParsePrimaryConstructorParams(
        string rawParams,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var items = CodeImportHelpers.SplitTopLevel(rawParams, ',');
        foreach (var rawItem in items)
        {
            var item = CodeImportHelpers.StripComments(rawItem).Trim();
            if (string.IsNullOrWhiteSpace(item)) continue;

            var (attrBlock, remainder) = ExtractLeadingAttributes(item);
            bool hasDefault = TrySplitTopLevelEquals(remainder, out var leftPart, out var defaultExpr);
            var decl = leftPart.Trim();

            var (propTypeStr, propName) = SplitTypeAndName(decl);
            if (string.IsNullOrWhiteSpace(propTypeStr) || string.IsNullOrWhiteSpace(propName)) continue;

            AddCSharpProperty(ownerType, propName, propTypeStr, attrBlock, string.Empty, hasRequiredKeyword: false, hasDefault: hasDefault, defaultIsNull: defaultExpr.Trim() == "null", ns, localTypes, localEnums, existingCatalog, warnings);
        }
    }

    private static void ParseTypeBodyMembers(
        string rawBody,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var statements = SplitCSharpMembers(rawBody);
        foreach (var (rawStatement, docComment) in statements)
        {
            var stmt = CodeImportHelpers.StripComments(rawStatement).Trim();
            if (string.IsNullOrWhiteSpace(stmt)) continue;

            // Skip nested enum declarations left in body
            if (Regex.IsMatch(stmt, @"\benum\s+[A-Za-z_]\w*\s*(?::|\{)")) continue;

            var (attrBlock, withoutAttr) = ExtractLeadingAttributes(stmt);
            var clean = withoutAttr.Trim();

            // Skip static, const, events, indexers, operators, finalizers
            if (Regex.IsMatch(clean, @"\b(?:static|const|event|operator|delegate)\b")) continue;
            if (clean.Contains("this[", StringComparison.Ordinal)) continue;
            if (clean.StartsWith('~')) continue;

            // Skip methods / constructors: find top-level '(' before '{' or '=>' or ';'
            if (LooksLikeMethodOrConstructor(clean)) continue;

            string declPart;
            bool hasDefault = false;
            bool defaultIsNull = false;

            int braceIdx = FindTopLevelChar(clean, '{');
            int arrowIdx = FindTopLevelArrow(clean);

            if (braceIdx > 0 && (arrowIdx < 0 || braceIdx < arrowIdx))
            {
                declPart = clean[..braceIdx].Trim();
                int closeBrace = CodeImportHelpers.FindMatchingDelimiter(clean, braceIdx, '{', '}');
                if (closeBrace >= 0 && closeBrace + 1 < clean.Length)
                {
                    var tail = clean[(closeBrace + 1)..].Trim();
                    if (tail.StartsWith('='))
                    {
                        hasDefault = true;
                        defaultIsNull = tail[1..].Trim().TrimEnd(';').Trim() is "null" or "default" or "default!";
                    }
                }
            }
            else if (arrowIdx > 0)
            {
                declPart = clean[..arrowIdx].Trim();
            }
            else
            {
                // Field: Type Name [= expr];
                var noSemi = clean.TrimEnd(';').Trim();
                if (TrySplitTopLevelEquals(noSemi, out var lhs, out var rhs))
                {
                    declPart = lhs.Trim();
                    hasDefault = true;
                    defaultIsNull = rhs.Trim() is "null" or "default" or "default!";
                }
                else
                {
                    declPart = noSemi;
                }
            }

            if (string.IsNullOrWhiteSpace(declPart)) continue;

            bool hasRequired = Regex.IsMatch(declPart, @"\brequired\b");
            declPart = Regex.Replace(
                declPart,
                @"\b(?:public|private|protected|internal|required|virtual|override|abstract|sealed|new|readonly|volatile|unsafe)\b",
                " ").Trim();

            var (propTypeStr, propName) = SplitTypeAndName(declPart);
            if (string.IsNullOrWhiteSpace(propTypeStr) || string.IsNullOrWhiteSpace(propName)) continue;

            // Avoid duplicate if primary constructor already added same property name
            if (ownerType.Properties.Any(p => string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            AddCSharpProperty(ownerType, propName, propTypeStr, attrBlock, docComment, hasRequired, hasDefault, defaultIsNull, ns, localTypes, localEnums, existingCatalog, warnings);
        }
    }

    private static void AddCSharpProperty(
        TypeDefinition ownerType,
        string rawPropName,
        string propTypeStr,
        string attrBlock,
        string docComment,
        bool hasRequiredKeyword,
        bool hasDefault,
        bool defaultIsNull,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var effectiveName = rawPropName.Trim().TrimStart('@');
        var jsonAttr = JsonPropNameAttrRegex().Match(attrBlock);
        if (!jsonAttr.Success) jsonAttr = NewtonsoftPropAttrRegex().Match(attrBlock);
        if (jsonAttr.Success)
        {
            effectiveName = jsonAttr.Groups[1].Value;
        }

        var descAttr = DescriptionAttrRegex().Match(attrBlock);
        var description = !string.IsNullOrWhiteSpace(docComment)
            ? docComment
            : (descAttr.Success ? descAttr.Groups[1].Value : string.Empty);

        var (descriptor, isNullable, enumNote) = MapCSharpType(
            propTypeStr,
            ownerType.Name,
            effectiveName,
            ns,
            localTypes,
            localEnums,
            existingCatalog,
            warnings);

        if (EmailAttrRegex().IsMatch(attrBlock) && descriptor.BaseKind == BaseTypeKind.String && descriptor.StringSubtype == StringSubtype.None)
        {
            descriptor.StringSubtype = StringSubtype.Email;
        }
        else if (UrlAttrRegex().IsMatch(attrBlock) && descriptor.BaseKind == BaseTypeKind.String && descriptor.StringSubtype == StringSubtype.None)
        {
            descriptor.StringSubtype = StringSubtype.Uri;
        }

        if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrWhiteSpace(enumNote))
        {
            description = enumNote;
        }

        bool isRequired = hasRequiredKeyword || RequiredAttrRegex().IsMatch(attrBlock);
        bool isOptional = !isRequired && (hasDefault && defaultIsNull || hasDefault);

        var prop = new PropertyDefinition
        {
            Id = Guid.NewGuid(),
            OwnerTypeId = ownerType.Id,
            Name = effectiveName,
            Description = description,
            Type = descriptor,
            IsNullable = isNullable,
            IsOptional = isOptional
        };
        prop.SyncReferencedType();
        ownerType.Properties.Add(prop);
    }

    private static (TypeDescriptor Descriptor, bool IsNullable, string? EnumNote) MapCSharpType(
        string rawType,
        string ownerName,
        string propName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        var t = Regex.Replace(rawType.Trim(), @"\s+", " ");
        bool isNullable = false;

        if (t.EndsWith('?'))
        {
            isNullable = true;
            t = t[..^1].Trim();
        }

        var nullableMatch = NullableGenericRegex().Match(t);
        if (nullableMatch.Success)
        {
            isNullable = true;
            t = nullableMatch.Groups[1].Value.Trim();
        }

        if (t.Equals("byte[]", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("System.Byte[]", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("ReadOnlyMemory<byte>", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Memory<byte>", StringComparison.OrdinalIgnoreCase))
        {
            return (TypeDescriptor.ScalarString(StringSubtype.Base64), isNullable, null);
        }

        if (t.EndsWith("[]", StringComparison.Ordinal))
        {
            var elemRaw = t[..^2].Trim();
            var (elemDesc, elemNull, elemNote) = MapCSharpType(elemRaw, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
            return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, elemNote);
        }

        int lt = t.IndexOf('<');
        if (lt > 0 && t.EndsWith('>'))
        {
            var outer = t[..lt].Trim();
            var outerSimple = outer.Contains('.') ? outer[(outer.LastIndexOf('.') + 1)..] : outer;
            var inner = t[(lt + 1)..^1].Trim();

            if (outerSimple is "List" or "IList" or "IEnumerable" or "ICollection" or "IReadOnlyList" or "IReadOnlyCollection"
                or "HashSet" or "ISet" or "IReadOnlySet" or "ImmutableArray" or "ImmutableList" or "Collection"
                or "ObservableCollection" or "ArrayList")
            {
                var (elemDesc, elemNull, elemNote) = MapCSharpType(inner, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings);
                return (TypeDescriptor.ArrayOf(elemDesc, elemNull), isNullable, elemNote);
            }

            if (outerSimple is "Dictionary" or "IDictionary" or "IReadOnlyDictionary" or "ConcurrentDictionary" or "SortedDictionary")
            {
                return (TypeDescriptor.ObjectOf(null), isNullable, null);
            }
        }

        var simple = t.Contains('.') ? t[(t.LastIndexOf('.') + 1)..] : t;

        switch (simple)
        {
            case "string" or "String" or "char" or "Char":
                return (TypeDescriptor.ScalarString(), isNullable, null);
            case "Guid":
                return (TypeDescriptor.ScalarString(StringSubtype.Uuid), isNullable, null);
            case "DateOnly":
                return (TypeDescriptor.ScalarString(StringSubtype.Date), isNullable, null);
            case "TimeOnly":
                return (TypeDescriptor.ScalarString(StringSubtype.Time), isNullable, null);
            case "DateTime" or "DateTimeOffset":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), isNullable, null);
            case "TimeSpan":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), isNullable, null);
            case "Uri":
                return (TypeDescriptor.ScalarString(StringSubtype.Uri), isNullable, null);
            case "bool" or "Boolean":
                return (TypeDescriptor.ScalarBoolean(), isNullable, null);
            case "int" or "Int32" or "uint" or "UInt32" or "short" or "Int16" or "ushort" or "UInt16" or "byte" or "Byte" or "sbyte" or "SByte":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), isNullable, null);
            case "long" or "Int64" or "ulong" or "UInt64" or "BigInteger":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), isNullable, null);
            case "float" or "Single":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), isNullable, null);
            case "double" or "Double":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), isNullable, null);
            case "decimal" or "Decimal":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Decimal), isNullable, null);
            case "object" or "Object" or "dynamic" or "JsonElement" or "JsonNode" or "JsonObject" or "JObject" or "ExpandoObject":
                return (TypeDescriptor.ObjectOf(null), isNullable, null);
            case "JsonArray" or "JArray":
                return (TypeDescriptor.ArrayOf(TypeDescriptor.ObjectOf(null)), isNullable, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(t, ownerName, propName, ns, localTypes, localEnums, existingCatalog, warnings, out var enumNote);
        return (resolved, isNullable, enumNote);
    }

    private static List<(string Statement, string DocComment)> SplitCSharpMembers(string body)
    {
        var members = new List<(string, string)>();
        int start = 0;
        int paren = 0, bracket = 0, brace = 0, angle = 0;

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
                case '<': angle++; break;
                case '>': if (i > 0 && body[i - 1] != '=' && angle > 0) angle--; break;
                case '{': brace++; break;
                case '}':
                    if (brace > 0) brace--;
                    if (brace == 0 && paren == 0 && bracket == 0)
                    {
                        // Check if auto-property has trailing initializer like `{ get; set; } = ...;`
                        int j = i + 1;
                        while (j < body.Length && char.IsWhiteSpace(body[j])) j++;
                        if (j < body.Length && body[j] == '=')
                        {
                            // Wait for terminating ';'
                            continue;
                        }

                        // If it looks like a method body or property with get/set block without trailing '=', finalize here
                        var candidate = body[start..(i + 1)];
                        int firstNonWs = start;
                        while (firstNonWs < i && char.IsWhiteSpace(body[firstNonWs])) firstNonWs++;
                        var doc = CodeImportHelpers.ExtractLeadingComment(body, firstNonWs);
                        members.Add((candidate, doc));
                        start = i + 1;
                    }
                    break;
                case ';':
                    if (brace == 0 && paren == 0 && bracket == 0 && angle == 0)
                    {
                        var candidate = body[start..(i + 1)];
                        int firstNonWs = start;
                        while (firstNonWs < i && char.IsWhiteSpace(body[firstNonWs])) firstNonWs++;
                        var doc = CodeImportHelpers.ExtractLeadingComment(body, firstNonWs);
                        members.Add((candidate, doc));
                        start = i + 1;
                    }
                    break;
            }
        }

        return members;
    }

    private static (string Attributes, string Remainder) ExtractLeadingAttributes(string text)
    {
        int i = 0;
        var attrs = new System.Text.StringBuilder();
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i < text.Length && text[i] == '[')
            {
                int close = CodeImportHelpers.FindMatchingDelimiter(text, i, '[', ']');
                if (close < 0) break;
                attrs.Append(text, i, close - i + 1).Append(' ');
                i = close + 1;
            }
            else
            {
                break;
            }
        }
        return (attrs.ToString(), i < text.Length ? text[i..] : string.Empty);
    }

    private static bool TrySplitTopLevelEquals(string text, out string left, out string right)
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
                case '=' when paren == 0 && bracket == 0 && brace == 0 && angle == 0:
                    if (i + 1 < text.Length && text[i + 1] == '>') break;
                    left = text[..i];
                    right = text[(i + 1)..];
                    return true;
            }
        }
        left = text;
        right = string.Empty;
        return false;
    }

    private static bool LooksLikeMethodOrConstructor(string clean)
    {
        int paren = 0, bracket = 0, brace = 0, angle = 0;
        for (int i = 0; i < clean.Length; i++)
        {
            char c = clean[i];
            switch (c)
            {
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '<': angle++; break;
                case '>': if (i > 0 && clean[i - 1] != '=' && angle > 0) angle--; break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
                case '(' when brace == 0 && bracket == 0 && angle == 0:
                    // Check if '=' appeared before '(' (field initializer like List<int> X = new(...))
                    if (clean[..i].Contains('=')) return false;
                    return true;
                case '=':
                    if (brace == 0 && paren == 0 && bracket == 0 && angle == 0)
                    {
                        return false;
                    }
                    break;
            }
        }
        return false;
    }

    private static int FindTopLevelChar(string text, char target)
    {
        int paren = 0, bracket = 0, angle = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == target && paren == 0 && bracket == 0 && angle == 0) return i;
            switch (c)
            {
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case '<': angle++; break;
                case '>': if (i > 0 && text[i - 1] != '=' && angle > 0) angle--; break;
            }
        }
        return -1;
    }

    private static int FindTopLevelArrow(string text)
    {
        int paren = 0, bracket = 0, brace = 0, angle = 0;
        for (int i = 0; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c == '=' && text[i + 1] == '>' && paren == 0 && bracket == 0 && brace == 0 && angle == 0) return i;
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

    private static (string TypeStr, string Name) SplitTypeAndName(string decl)
    {
        var trimmed = Regex.Replace(decl.Trim(), @"\s+", " ");
        trimmed = Regex.Replace(trimmed, @"\b(?:public|private|protected|internal|required|readonly)\b", " ").Trim();
        int lastSpace = -1;
        int angle = 0, paren = 0, bracket = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            switch (c)
            {
                case '<': angle++; break;
                case '>': if (angle > 0) angle--; break;
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case '[': bracket++; break;
                case ']': if (bracket > 0) bracket--; break;
                case ' ' when angle == 0 && paren == 0 && bracket == 0:
                    lastSpace = i;
                    break;
            }
        }

        if (lastSpace <= 0) return (string.Empty, string.Empty);
        var typePart = trimmed[..lastSpace].Trim();
        var namePart = trimmed[(lastSpace + 1)..].Trim();
        if (!Regex.IsMatch(namePart, @"^@?[A-Za-z_]\w*$")) return (string.Empty, string.Empty);
        return (typePart, namePart);
    }
}
