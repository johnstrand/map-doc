using System.Text;
using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal static partial class CodeImportHelpers
{
    [GeneratedRegex(@"<summary>\s*([\s\S]*?)\s*</summary>", RegexOptions.IgnoreCase)]
    private static partial Regex XmlSummaryRegex();

    [GeneratedRegex(@"^\s*(?:///|//|\*|#|--)\s?")]
    private static partial Regex CommentLinePrefixRegex();

    /// <summary>
    /// Finds the matching closing delimiter starting at <paramref name="openIndex"/>,
    /// skipping string literals and comments.
    /// </summary>
    public static int FindMatchingDelimiter(
        string text,
        int openIndex,
        char openChar,
        char closeChar,
        bool supportHashComments = false,
        bool supportSqlComments = false)
    {
        if (openIndex < 0 || openIndex >= text.Length || text[openIndex] != openChar)
        {
            return -1;
        }

        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];

            // C# verbatim string @"..."
            if (c == '@' && i + 1 < text.Length && text[i + 1] == '"')
            {
                i += 2;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                continue;
            }

            // Triple-quoted strings """...""" or '''...'''
            if ((c == '"' || c == '\'') && i + 2 < text.Length && text[i + 1] == c && text[i + 2] == c)
            {
                string quote = new(c, 3);
                int end = text.IndexOf(quote, i + 3, StringComparison.Ordinal);
                i = end < 0 ? text.Length - 1 : end + 2;
                continue;
            }

            // Single/double/backtick string literals
            if (c is '"' or '\'' or '`')
            {
                char quote = c;
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && quote != '`')
                    {
                        i += 2;
                        continue;
                    }
                    if (text[i] == quote)
                    {
                        break;
                    }
                    i++;
                }
                continue;
            }

            // // line comment
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl < 0 ? text.Length - 1 : nl;
                continue;
            }

            // /* block comment */
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length - 1 : end + 1;
                continue;
            }

            // # line comment
            if (supportHashComments && c == '#')
            {
                int nl = text.IndexOf('\n', i + 1);
                i = nl < 0 ? text.Length - 1 : nl;
                continue;
            }

            // -- SQL line comment
            if (supportSqlComments && c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl < 0 ? text.Length - 1 : nl;
                continue;
            }

            if (c == openChar)
            {
                depth++;
            }
            else if (c == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Splits <paramref name="text"/> on <paramref name="separator"/> only at nesting depth 0
    /// across (), [], {}, &lt;&gt;, and string literals.
    /// </summary>
    public static List<string> SplitTopLevel(string text, char separator, bool ignoreAngleBrackets = false)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;

        int paren = 0, bracket = 0, brace = 0, angle = 0;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (c is '"' or '\'' or '`')
            {
                char q = c;
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && q != '`')
                    {
                        i += 2;
                        continue;
                    }
                    if (text[i] == q) break;
                    i++;
                }
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                i = nl < 0 ? text.Length - 1 : nl;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length - 1 : end + 1;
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
                case '<' when !ignoreAngleBrackets: angle++; break;
                case '>' when !ignoreAngleBrackets:
                    // Ignore arrow `=>`
                    if (i > 0 && text[i - 1] == '=') break;
                    if (angle > 0) angle--;
                    break;
            }

            if (c == separator && paren == 0 && bracket == 0 && brace == 0 && angle == 0)
            {
                result.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (start <= text.Length)
        {
            result.Add(text[start..]);
        }

        return result;
    }

    public static string StripComments(string text, bool stripHash = false, bool stripSql = false)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '@' && i + 1 < text.Length && text[i + 1] == '"')
            {
                int start = i;
                i += 2;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        break;
                    }
                    i++;
                }
                int end = Math.Min(i + 1, text.Length);
                sb.Append(text, start, end - start);
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                int start = i;
                char q = c;
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && q != '`')
                    {
                        i += 2;
                        continue;
                    }
                    if (text[i] == q) break;
                    i++;
                }
                int end = Math.Min(i + 1, text.Length);
                sb.Append(text, start, end - start);
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                int nl = text.IndexOf('\n', i + 2);
                if (nl < 0) break;
                sb.Append('\n');
                i = nl;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) break;
                sb.Append(' ');
                i = end + 1;
                continue;
            }

            if (stripHash && c == '#')
            {
                int nl = text.IndexOf('\n', i + 1);
                if (nl < 0) break;
                sb.Append('\n');
                i = nl;
                continue;
            }

            if (stripSql && c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                int nl = text.IndexOf('\n', i + 2);
                if (nl < 0) break;
                sb.Append('\n');
                i = nl;
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    public static string ExtractLeadingComment(string source, int targetIndex)
    {
        var lines = source[..Math.Clamp(targetIndex, 0, source.Length)].Split('\n');
        var collected = new List<string>();
        bool inBlock = false;
        var blockLines = new List<string>();

        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (collected.Count == 0 && !inBlock && string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (!inBlock && line.EndsWith("*/", StringComparison.Ordinal))
            {
                inBlock = true;
                blockLines.Add(line);
                if (line.Contains("/*", StringComparison.Ordinal))
                {
                    inBlock = false;
                    blockLines.Reverse();
                    collected.InsertRange(0, blockLines);
                    blockLines.Clear();
                }
                continue;
            }

            if (inBlock)
            {
                blockLines.Add(line);
                if (line.Contains("/*", StringComparison.Ordinal))
                {
                    inBlock = false;
                    blockLines.Reverse();
                    collected.InsertRange(0, blockLines);
                    blockLines.Clear();
                }
                continue;
            }

            if (line.StartsWith("//", StringComparison.Ordinal) ||
                line.StartsWith('#') ||
                line.StartsWith("--", StringComparison.Ordinal))
            {
                collected.Insert(0, line);
                continue;
            }

            // Allow attributes/decorators between doc comment and declaration
            if ((line.StartsWith('[') && line.EndsWith(']')) ||
                line.StartsWith('@'))
            {
                continue;
            }

            break;
        }

        return CleanDocComment(string.Join('\n', collected));
    }

    public static string CleanDocComment(string rawComment)
    {
        if (string.IsNullOrWhiteSpace(rawComment)) return string.Empty;

        var working = rawComment.Trim();
        var summaryMatch = XmlSummaryRegex().Match(working);
        if (summaryMatch.Success)
        {
            working = summaryMatch.Groups[1].Value;
        }

        working = working
            .Replace("/**", string.Empty, StringComparison.Ordinal)
            .Replace("/*", string.Empty, StringComparison.Ordinal)
            .Replace("*/", string.Empty, StringComparison.Ordinal);

        var cleanedLines = working
            .Split('\n')
            .Select(l => CommentLinePrefixRegex().Replace(l.Trim(), string.Empty).Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l));

        var joined = string.Join(' ', cleanedLines);
        // Strip remaining simple XML doc tags like <remarks> or <para>
        joined = Regex.Replace(joined, @"</?(?:remarks|para|c|code|see[^>]*)>", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(joined, @"\s+", " ").Trim();
    }

    public static TypeDescriptor ResolveNamedType(
        string rawTypeName,
        string ownerTypeName,
        string propertyName,
        string currentNamespace,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes,
        List<string> warnings,
        out string? enumNote)
    {
        enumNote = null;
        var clean = rawTypeName.Trim();
        // Strip generic arguments if unresolved wrapper like Custom<T>
        int genericIdx = clean.IndexOf('<');
        if (genericIdx > 0)
        {
            clean = clean[..genericIdx].Trim();
        }

        var simple = clean.Contains('.') ? clean[(clean.LastIndexOf('.') + 1)..] : clean;

        if (localTypes.TryGetValue(clean, out var exactLocal) ||
            localTypes.TryGetValue(simple, out exactLocal))
        {
            return exactLocal.IsEnum
                ? TypeDescriptor.EnumOf(exactLocal.Id)
                : TypeDescriptor.ObjectOf(exactLocal.Id);
        }

        if (localEnums.TryGetValue(clean, out var enumMembers) ||
            localEnums.TryGetValue(simple, out enumMembers))
        {
            if (enumMembers.Count > 0)
            {
                enumNote = $"Enum {simple}: {string.Join(", ", enumMembers.Take(12))}";
            }
            return TypeDescriptor.ScalarString(StringSubtype.Custom, simple);
        }

        if (existingCatalogTypes is { Count: > 0 })
        {
            var match = existingCatalogTypes.FirstOrDefault(t =>
                            string.Equals(t.QualifiedName, clean, StringComparison.OrdinalIgnoreCase))
                        ?? existingCatalogTypes.FirstOrDefault(t =>
                            !string.IsNullOrWhiteSpace(currentNamespace) &&
                            string.Equals(t.Namespace, currentNamespace, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase))
                        ?? existingCatalogTypes.FirstOrDefault(t =>
                            string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                return match.IsEnum
                    ? TypeDescriptor.EnumOf(match.Id)
                    : TypeDescriptor.ObjectOf(match.Id);
            }
        }

        warnings.Add($"Unresolved type '{rawTypeName.Trim()}' on '{ownerTypeName}.{propertyName}' mapped as untyped object.");
        return TypeDescriptor.ObjectOf(null);
    }

    public static void ApplyInheritance(
        IReadOnlyList<TypeDefinition> orderedLocalTypes,
        IReadOnlyDictionary<string, TypeDefinition> localTypesByName,
        IReadOnlyDictionary<string, List<string>> baseTypeNamesByType,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes)
    {
        var inheritedPropsCache = new Dictionary<string, List<PropertyDefinition>>(StringComparer.OrdinalIgnoreCase);

        foreach (var type in orderedLocalTypes)
        {
            if (!baseTypeNamesByType.TryGetValue(type.Name, out var baseNames) || baseNames.Count == 0)
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { type.Name };
            var collectedBaseProps = new List<PropertyDefinition>();
            var existingPropNames = type.Properties.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var baseName in baseNames)
            {
                CollectBaseProperties(
                    baseName,
                    type.Namespace,
                    localTypesByName,
                    baseTypeNamesByType,
                    existingCatalogTypes,
                    visited,
                    collectedBaseProps,
                    inheritedPropsCache);
            }

            var toPrepend = new List<PropertyDefinition>();
            foreach (var bp in collectedBaseProps)
            {
                if (existingPropNames.Add(bp.Name))
                {
                    var cloned = new PropertyDefinition
                    {
                        Id = Guid.NewGuid(),
                        OwnerTypeId = type.Id,
                        Name = bp.Name,
                        Description = bp.Description,
                        Type = bp.Type.Clone(),
                        IsNullable = bp.IsNullable,
                        IsOptional = bp.IsOptional
                    };
                    cloned.SyncReferencedType();
                    toPrepend.Add(cloned);
                }
            }

            if (toPrepend.Count > 0)
            {
                type.Properties.InsertRange(0, toPrepend);
            }
        }
    }

    private static void CollectBaseProperties(
        string baseName,
        string currentNamespace,
        IReadOnlyDictionary<string, TypeDefinition> localTypesByName,
        IReadOnlyDictionary<string, List<string>> baseTypeNamesByType,
        IReadOnlyList<TypeDefinition>? existingCatalogTypes,
        HashSet<string> visited,
        List<PropertyDefinition> destination,
        Dictionary<string, List<PropertyDefinition>> cache)
    {
        var clean = baseName.Trim();
        int gen = clean.IndexOf('<');
        if (gen > 0) clean = clean[..gen].Trim();
        var simple = clean.Contains('.') ? clean[(clean.LastIndexOf('.') + 1)..] : clean;

        if (!visited.Add(simple)) return;

        if (localTypesByName.TryGetValue(clean, out var localBase) ||
            localTypesByName.TryGetValue(simple, out localBase))
        {
            if (baseTypeNamesByType.TryGetValue(localBase.Name, out var grandBases))
            {
                foreach (var gb in grandBases)
                {
                    CollectBaseProperties(gb, localBase.Namespace, localTypesByName, baseTypeNamesByType, existingCatalogTypes, visited, destination, cache);
                }
            }

            destination.AddRange(localBase.Properties);
            return;
        }

        if (existingCatalogTypes is not null)
        {
            var catalogBase = existingCatalogTypes.FirstOrDefault(t =>
                                  string.Equals(t.QualifiedName, clean, StringComparison.OrdinalIgnoreCase))
                              ?? existingCatalogTypes.FirstOrDefault(t =>
                                  !string.IsNullOrWhiteSpace(currentNamespace) &&
                                  string.Equals(t.Namespace, currentNamespace, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase))
                              ?? existingCatalogTypes.FirstOrDefault(t =>
                                  string.Equals(t.Name, simple, StringComparison.OrdinalIgnoreCase));

            if (catalogBase is not null)
            {
                destination.AddRange(catalogBase.Properties);
            }
        }
    }

    public static string EnsureUniqueName(string desired, ICollection<TypeDefinition> existing)
    {
        var baseName = string.IsNullOrWhiteSpace(desired) ? "GeneratedType" : desired;
        var candidate = baseName;
        int suffix = 2;
        while (existing.Any(t => string.Equals(t.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseName}{suffix++}";
        }
        return candidate;
    }

    public static string ResolveNamespace(string? explicitTargetNamespace, string? derivedNamespace)
    {
        if (!string.IsNullOrWhiteSpace(explicitTargetNamespace))
        {
            return explicitTargetNamespace.Trim();
        }
        return derivedNamespace?.Trim() ?? string.Empty;
    }

    public static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    public static string MakeSingularChildName(string parentTypeName, string propName)
    {
        var pascalProp = JsonTypeImporter.ToPascalIdentifier(propName);
        var combined = $"{parentTypeName}{pascalProp}";
        if (combined.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && combined.Length > 4)
        {
            return combined[..^3] + "y";
        }
        if (combined.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !combined.EndsWith("ss", StringComparison.OrdinalIgnoreCase) &&
            combined.Length > 3)
        {
            return combined[..^1];
        }
        return $"{combined}Item";
    }
}
