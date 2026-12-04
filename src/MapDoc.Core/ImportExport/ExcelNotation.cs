using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MapDoc.Core.Models;
using MapDoc.Core.Validation;

namespace MapDoc.Core.ImportExport;

/// <summary>
/// Canonical string formatting and parsing helpers shared between Excel export (#15) and Excel import (#16).
/// </summary>
internal static partial class ExcelNotation
{
    [GeneratedRegex(@"^string\s*:\s*custom\s*\(\s*(.+?)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex CustomStringColonRegex();

    [GeneratedRegex(@"^(?:string|str)\s*\(\s*([^)]+)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayStringParensRegex();

    [GeneratedRegex(@"^number\s*\(\s*([^)]+)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayNumberParensRegex();

    [GeneratedRegex(@"^enum\s*(?::|\()\s*([^)]+?)\s*\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex EnumNotationRegex();

    [GeneratedRegex(@"^(?:List|IList|IEnumerable|ICollection|IReadOnlyList|IReadOnlyCollection|Array)<\s*(.+)\s*>$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericCollectionRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-]*$")]
    private static partial Regex IdentifierTokenRegex();

    public sealed record FormattedLinkExpression(
        string SourcePaths,
        string SourceTypes,
        string Expression,
        string Comments);

    public sealed record ExprCall(string FunctionName, List<ExprArg> Arguments);

    public abstract record ExprArg
    {
        public sealed record NamedConfig(string Key, string Value) : ExprArg;
        public sealed record StringLiteral(string Value) : ExprArg;
        public sealed record NestedCall(ExprCall Call) : ExprArg;
        public sealed record PathOrValue(string Token) : ExprArg;
    }

    public static string FormatTypeDescriptor(
        TypeDescriptor? descriptor,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog)
    {
        if (descriptor is null) return "string";

        return descriptor.BaseKind switch
        {
            BaseTypeKind.String => descriptor.StringSubtype switch
            {
                StringSubtype.None => "string",
                StringSubtype.Custom => string.IsNullOrWhiteSpace(descriptor.CustomSubtype)
                    ? "string:custom"
                    : $"string:custom({descriptor.CustomSubtype.Trim()})",
                _ => $"string:{TypeDescriptor.FormatStringSubtype(descriptor.StringSubtype)}"
            },
            BaseTypeKind.Boolean => "boolean",
            BaseTypeKind.Number => descriptor.NumberSubtype == NumberSubtype.None
                ? "number"
                : TypeDescriptor.FormatNumberSubtype(descriptor.NumberSubtype),
            BaseTypeKind.Enum => descriptor.EnumTypeId is Guid eid && typeCatalog.TryGetValue(eid, out var et)
                ? $"enum:{et.QualifiedName}"
                : "enum",
            BaseTypeKind.Object => descriptor.ObjectTypeId is Guid oid && typeCatalog.TryGetValue(oid, out var ot)
                ? ot.QualifiedName
                : "object",
            BaseTypeKind.Array => descriptor.ElementType is null
                ? "object[]"
                : $"{FormatTypeDescriptor(descriptor.ElementType, typeCatalog)}{(descriptor.ElementIsNullable ? "?" : "")}[]",
            _ => "string"
        };
    }

    public static TypeDescriptor ParseTypeDescriptor(
        string? rawType,
        string currentNamespace,
        Func<string, string, TypeDefinitionKind, TypeDefinition?> resolveType,
        List<string> warnings,
        string contextLabel)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return TypeDescriptor.ScalarString();
        }

        var trimmed = rawType.Trim();

        // Array notation: Elem[], Elem?[], or List<Elem>
        if (trimmed.EndsWith("[]", StringComparison.Ordinal) &&
            !trimmed.Equals("byte[]", StringComparison.OrdinalIgnoreCase))
        {
            var inner = trimmed[..^2].Trim();
            bool elemNullable = false;
            if (inner.EndsWith('?'))
            {
                elemNullable = true;
                inner = inner[..^1].Trim();
            }

            var elemDesc = ParseTypeDescriptor(inner, currentNamespace, resolveType, warnings, contextLabel);
            return TypeDescriptor.ArrayOf(elemDesc, elemNullable);
        }

        var genericMatch = GenericCollectionRegex().Match(trimmed);
        if (genericMatch.Success)
        {
            var inner = genericMatch.Groups[1].Value.Trim();
            bool elemNullable = false;
            if (inner.EndsWith('?'))
            {
                elemNullable = true;
                inner = inner[..^1].Trim();
            }

            var elemDesc = ParseTypeDescriptor(inner, currentNamespace, resolveType, warnings, contextLabel);
            return TypeDescriptor.ArrayOf(elemDesc, elemNullable);
        }

        if (trimmed.EndsWith('?'))
        {
            trimmed = trimmed[..^1].Trim();
        }

        var customMatch = CustomStringColonRegex().Match(trimmed);
        if (customMatch.Success)
        {
            return TypeDescriptor.ScalarString(StringSubtype.Custom, customMatch.Groups[1].Value.Trim());
        }

        // Handle DisplayFormat like "string (uuid)" or "number (int32)"
        var dispStr = DisplayStringParensRegex().Match(trimmed);
        if (dispStr.Success)
        {
            trimmed = $"string:{dispStr.Groups[1].Value.Trim()}";
        }
        else
        {
            var dispNum = DisplayNumberParensRegex().Match(trimmed);
            if (dispNum.Success)
            {
                trimmed = dispNum.Groups[1].Value.Trim();
            }
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "string" or "str" or "text" or "char":
                return TypeDescriptor.ScalarString();
            case "string:uuid" or "str:uuid" or "uuid" or "guid":
                return TypeDescriptor.ScalarString(StringSubtype.Uuid);
            case "string:date" or "str:date" or "date" or "dateonly":
                return TypeDescriptor.ScalarString(StringSubtype.Date);
            case "string:time" or "str:time" or "time" or "timeonly":
                return TypeDescriptor.ScalarString(StringSubtype.Time);
            case "string:datetime" or "str:datetime" or "datetime" or "datetimeoffset" or "timestamp":
                return TypeDescriptor.ScalarString(StringSubtype.DateTime);
            case "string:duration" or "str:duration" or "duration" or "timespan":
                return TypeDescriptor.ScalarString(StringSubtype.Duration);
            case "string:uri" or "str:uri" or "uri" or "url":
                return TypeDescriptor.ScalarString(StringSubtype.Uri);
            case "string:email" or "str:email" or "email":
                return TypeDescriptor.ScalarString(StringSubtype.Email);
            case "string:base64" or "str:base64" or "base64" or "byte[]" or "bytes":
                return TypeDescriptor.ScalarString(StringSubtype.Base64);
            case "string:custom" or "str:custom":
                return TypeDescriptor.ScalarString(StringSubtype.Custom);
            case "boolean" or "bool" or "bit":
                return TypeDescriptor.ScalarBoolean();
            case "number" or "num":
                return TypeDescriptor.ScalarNumber(NumberSubtype.None);
            case "int32" or "int" or "integer" or "int16" or "short" or "byte" or "sbyte":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Int32);
            case "int64" or "long" or "bigint":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Int64);
            case "float" or "single":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Float);
            case "double":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Double);
            case "decimal" or "money" or "numeric":
                return TypeDescriptor.ScalarNumber(NumberSubtype.Decimal);
            case "object" or "obj:any" or "object (untyped)" or "any" or "json":
                return TypeDescriptor.ObjectOf(null);
            case "enum" or "enum (untyped)":
                return TypeDescriptor.EnumOf(null);
        }

        var enumMatch = EnumNotationRegex().Match(trimmed);
        if (enumMatch.Success)
        {
            var enumTarget = enumMatch.Groups[1].Value.Trim();
            var resolvedEnum = resolveType(enumTarget, currentNamespace, TypeDefinitionKind.Enum);
            if (resolvedEnum is not null)
            {
                return TypeDescriptor.EnumOf(resolvedEnum.Id);
            }

            warnings.Add($"Unresolved enum '{enumTarget}' in {contextLabel} mapped as untyped enum.");
            return TypeDescriptor.EnumOf(null);
        }

        // Try matching an Object first, then fall back to Enum if one exists by that name
        var resolvedObj = resolveType(trimmed, currentNamespace, TypeDefinitionKind.Object);
        if (resolvedObj is not null)
        {
            return resolvedObj.IsEnum
                ? TypeDescriptor.EnumOf(resolvedObj.Id)
                : TypeDescriptor.ObjectOf(resolvedObj.Id);
        }

        var fallbackEnum = resolveType(trimmed, currentNamespace, TypeDefinitionKind.Enum);
        if (fallbackEnum is not null)
        {
            return TypeDescriptor.EnumOf(fallbackEnum.Id);
        }

        warnings.Add($"Unresolved type '{trimmed}' in {contextLabel} mapped as untyped object.");
        return TypeDescriptor.ObjectOf(null);
    }

    public static FormattedLinkExpression FormatLinkForExcel(
        MappingLink link,
        MappingGridPage page,
        TypeDefinition? sourceType,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog)
    {
        var functoidMap = page.FunctoidInstances.ToDictionary(f => f.Id);
        var sources = new List<string>();
        var sourceTypes = new List<string>();
        var comments = new List<string>();

        if (!string.IsNullOrWhiteSpace(link.Comment))
        {
            comments.Add(link.Comment.Trim());
        }

        string expression;
        if (!string.IsNullOrWhiteSpace(link.SourcePropertyPath))
        {
            var src = PropertyPathResolver.Resolve(sourceType, link.SourcePropertyPath, typeCatalog);
            if (src.IsValid)
            {
                sources.Add(src.DisplayPath);
                sourceTypes.Add(FormatTypeDescriptor(src.Type, typeCatalog));
            }
            else
            {
                sources.Add(link.SourcePropertyPath);
                sourceTypes.Add("unknown");
            }
            expression = "Direct Copy";
        }
        else if (link.SourceFunctoidInstanceId is Guid sfId)
        {
            expression = DescribeUpstreamCall(
                sfId,
                page,
                functoidMap,
                sourceType,
                typeCatalog,
                functoidCatalog,
                sources,
                sourceTypes,
                comments,
                new HashSet<Guid>());
        }
        else
        {
            expression = string.Empty;
        }

        return new FormattedLinkExpression(
            SourcePaths: sources.Count > 0 ? string.Join(", ", sources) : "(generator)",
            SourceTypes: sourceTypes.Count > 0 ? string.Join(", ", sourceTypes) : "—",
            Expression: expression,
            Comments: comments.Count > 0 ? string.Join(" | ", comments.Distinct()) : string.Empty);
    }

    private static string DescribeUpstreamCall(
        Guid instanceId,
        MappingGridPage page,
        Dictionary<Guid, MappingFunctoidInstance> functoidMap,
        TypeDefinition? sourceType,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog,
        IReadOnlyDictionary<Guid, FunctoidDefinition> functoidCatalog,
        List<string> collectedSources,
        List<string> collectedSourceTypes,
        List<string> collectedComments,
        HashSet<Guid> visited)
    {
        if (!visited.Add(instanceId)) return "(cycle)";
        if (!functoidMap.TryGetValue(instanceId, out var inst)) return "(missing functoid)";

        var def = inst.FunctoidDefinition ?? (functoidCatalog.TryGetValue(inst.FunctoidDefinitionId, out var d) ? d : null);
        var fname = def?.Name ?? "Functoid";

        if (!string.IsNullOrWhiteSpace(inst.Comment))
        {
            collectedComments.Add($"[{fname}] {inst.Comment.Trim()}");
        }

        var args = new List<string>();
        var incoming = page.Links
            .Where(l => l.TargetFunctoidInstanceId == instanceId)
            .OrderBy(l => l.TargetInputIndex ?? 0)
            .ToList();

        foreach (var inLink in incoming)
        {
            if (!string.IsNullOrWhiteSpace(inLink.Comment))
            {
                collectedComments.Add(inLink.Comment.Trim());
            }

            if (!string.IsNullOrWhiteSpace(inLink.SourcePropertyPath))
            {
                var src = PropertyPathResolver.Resolve(sourceType, inLink.SourcePropertyPath, typeCatalog);
                var label = src.IsValid ? src.DisplayPath : inLink.SourcePropertyPath!;
                if (!collectedSources.Contains(label, StringComparer.Ordinal))
                {
                    collectedSources.Add(label);
                    collectedSourceTypes.Add(src.IsValid ? FormatTypeDescriptor(src.Type, typeCatalog) : "unknown");
                }
                args.Add(label);
            }
            else if (inLink.SourceFunctoidInstanceId is Guid upId)
            {
                args.Add(DescribeUpstreamCall(
                    upId,
                    page,
                    functoidMap,
                    sourceType,
                    typeCatalog,
                    functoidCatalog,
                    collectedSources,
                    collectedSourceTypes,
                    collectedComments,
                    visited));
            }
        }

        if (def?.PresetKey == "preset.constant" && ConstantFunctoidHelper.IsEnumConstant(inst, out _, out _))
        {
            var enumDef = ConstantFunctoidHelper.ResolveReferencedEnum(inst, typeCatalog);
            var enumTypeLabel = enumDef?.QualifiedName ?? "unknown";
            var val = inst.ConfigValues.GetValueOrDefault(ConstantFunctoidHelper.KeyValue, string.Empty).Trim();
            if (!string.IsNullOrEmpty(val))
            {
                args.Add($"value=\"{EscapeQuoted(val)}\"");
            }
            args.Add($"type=\"enum:{EscapeQuoted(enumTypeLabel)}\"");
        }
        else
        {
            foreach (var (k, v) in inst.ConfigValues)
            {
                if (!string.IsNullOrEmpty(v))
                {
                    args.Add($"{k}=\"{EscapeQuoted(v)}\"");
                }
            }
        }

        visited.Remove(instanceId);
        return $"{fname}({string.Join(", ", args)})";
    }

    public static bool TryParseFunctoidExpression(string? rawExpression, out ExprCall? call)
    {
        call = null;
        if (string.IsNullOrWhiteSpace(rawExpression)) return false;

        var trimmed = rawExpression.Trim();
        if (string.Equals(trimmed, "Direct Copy", StringComparison.OrdinalIgnoreCase) || trimmed == "—")
        {
            return false;
        }

        int openParen = trimmed.IndexOf('(');
        if (openParen <= 0 || !trimmed.EndsWith(')'))
        {
            return false;
        }

        var funcName = trimmed[..openParen].Trim();
        if (!IdentifierTokenRegex().IsMatch(funcName))
        {
            return false;
        }

        int matchingClose = FindMatchingParen(trimmed, openParen);
        if (matchingClose != trimmed.Length - 1)
        {
            return false;
        }

        var inner = trimmed[(openParen + 1)..matchingClose];
        var rawArgs = SplitTopLevelArgs(inner);
        var parsedArgs = new List<ExprArg>(rawArgs.Count);

        foreach (var rawArg in rawArgs)
        {
            var arg = rawArg.Trim();
            if (string.IsNullOrEmpty(arg)) continue;

            if (TrySplitNamedConfig(arg, out var cfgKey, out var cfgVal))
            {
                parsedArgs.Add(new ExprArg.NamedConfig(cfgKey, Unquote(cfgVal)));
                continue;
            }

            if (IsQuotedString(arg))
            {
                parsedArgs.Add(new ExprArg.StringLiteral(Unquote(arg)));
                continue;
            }

            if (TryParseFunctoidExpression(arg, out var nested) && nested is not null)
            {
                parsedArgs.Add(new ExprArg.NestedCall(nested));
                continue;
            }

            parsedArgs.Add(new ExprArg.PathOrValue(arg));
        }

        call = new ExprCall(funcName, parsedArgs);
        return true;
    }

    public static bool TryInferLiteralConstantType(string token, out string inferredType)
    {
        if (string.Equals(token, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "false", StringComparison.OrdinalIgnoreCase))
        {
            inferredType = "boolean";
            return true;
        }

        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            inferredType = "int32";
            return true;
        }

        if (decimal.TryParse(token, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
        {
            inferredType = "decimal";
            return true;
        }

        inferredType = "string";
        return false;
    }

    public static bool ParseYesNo(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLowerInvariant() is "yes" or "true" or "1" or "y";
    }

    private static int FindMatchingParen(string text, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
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

            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevelArgs(string inner)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(inner)) return args;

        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '"' or '\'')
            {
                char q = c;
                i++;
                while (i < inner.Length)
                {
                    if (inner[i] == '\\') { i += 2; continue; }
                    if (inner[i] == q) break;
                    i++;
                }
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                args.Add(inner[start..i]);
                start = i + 1;
            }
        }

        if (start <= inner.Length)
        {
            args.Add(inner[start..]);
        }

        return args;
    }

    private static bool TrySplitNamedConfig(string arg, out string key, out string rawValue)
    {
        key = string.Empty;
        rawValue = string.Empty;

        bool inQuotes = false;
        char quoteChar = '\0';
        int parenDepth = 0;

        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (inQuotes)
            {
                if (c == '\\') { i++; continue; }
                if (c == quoteChar) inQuotes = false;
                continue;
            }

            if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
                continue;
            }

            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (parenDepth == 0 && c is '=' or ':')
            {
                var candidateKey = arg[..i].Trim();
                if (!IdentifierTokenRegex().IsMatch(candidateKey)) return false;
                key = candidateKey;
                rawValue = arg[(i + 1)..].Trim();
                return true;
            }
        }

        return false;
    }

    private static bool IsQuotedString(string text) =>
        text.Length >= 2 &&
        ((text.StartsWith('"') && text.EndsWith('"')) ||
         (text.StartsWith('\'') && text.EndsWith('\'')));

    private static string Unquote(string text)
    {
        var t = text.Trim();
        if (!IsQuotedString(t)) return t;
        var inner = t[1..^1];
        var sb = new StringBuilder(inner.Length);
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length)
            {
                sb.Append(inner[i + 1] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => inner[i + 1]
                });
                i++;
            }
            else
            {
                sb.Append(inner[i]);
            }
        }
        return sb.ToString();
    }

    private static string EscapeQuoted(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
