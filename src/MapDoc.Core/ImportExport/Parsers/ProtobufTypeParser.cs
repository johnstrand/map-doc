using System.Text.RegularExpressions;
using MapDoc.Core.Models;

namespace MapDoc.Core.ImportExport.Parsers;

internal sealed partial class ProtobufTypeParser : ICodeTypeParser
{
    public CodeImportLanguage Language => CodeImportLanguage.Protobuf;

    private sealed class ParsedProtoMessage
    {
        public required TypeDefinition TypeDef { get; init; }
        public required string RawBody { get; init; }
    }

    [GeneratedRegex(@"(?m)^\s*package\s+([A-Za-z_][\w.]*)\s*;")]
    private static partial Regex PackageRegex();

    [GeneratedRegex(@"\benum\s+([A-Za-z_]\w*)\s*\{")]
    private static partial Regex EnumDeclRegex();

    [GeneratedRegex(@"\bmessage\s+([A-Za-z_]\w*)\s*\{")]
    private static partial Regex MessageDeclRegex();

    [GeneratedRegex(@"\boneof\s+[A-Za-z_]\w*\s*\{")]
    private static partial Regex OneofDeclRegex();

    [GeneratedRegex(@"^(?:(repeated|optional|required)\s+)?(map<[^>]+>|[A-Za-z_][\w.]*)\s+([A-Za-z_]\w*)\s*=\s*\d+")]
    private static partial Regex FieldDeclRegex();

    public CodeImportResult Parse(string code, CodeImportOptions options)
    {
        var pkgMatch = PackageRegex().Match(code);
        var derivedNs = pkgMatch.Success ? pkgMatch.Groups[1].Value : string.Empty;
        var effectiveNs = CodeImportHelpers.ResolveNamespace(options.TargetNamespace, derivedNs);

        var localEnums = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        CollectProtoEnums(code, localEnums);

        var parsedMessages = new List<ParsedProtoMessage>();
        var localTypesByName = new Dictionary<string, TypeDefinition>(StringComparer.OrdinalIgnoreCase);

        CollectProtoMessages(code, effectiveNs, parsedMessages, localTypesByName);

        if (parsedMessages.Count == 0)
        {
            return new CodeImportResult
            {
                Success = false,
                DetectedLanguage = CodeImportLanguage.Protobuf,
                ErrorMessage = "No Protocol Buffers `message` definitions were found."
            };
        }

        var warnings = new List<string>();
        foreach (var pm in parsedMessages)
        {
            ParseMessageBody(pm.RawBody, pm.TypeDef, effectiveNs, localTypesByName, localEnums, options.ExistingCatalogTypes, warnings, forceOptional: false);
        }

        return new CodeImportResult
        {
            Success = true,
            DetectedLanguage = CodeImportLanguage.Protobuf,
            DetectedMode = "Protocol Buffers",
            GeneratedTypes = parsedMessages.Select(m => m.TypeDef).ToList(),
            Warnings = warnings
        };
    }

    private static void CollectProtoEnums(string text, Dictionary<string, List<string>> enums)
    {
        foreach (Match em in EnumDeclRegex().Matches(text))
        {
            var enumName = em.Groups[1].Value;
            int open = text.IndexOf('{', em.Index);
            int close = CodeImportHelpers.FindMatchingDelimiter(text, open, '{', '}');
            if (close < 0) continue;

            var body = CodeImportHelpers.StripComments(text[(open + 1)..close]);
            var values = body.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split('=')[0].Trim())
                .Where(s => Regex.IsMatch(s, @"^[A-Za-z_]\w*$") && s != "option" && s != "reserved")
                .ToList();
            enums[enumName] = values;
        }
    }

    private static void CollectProtoMessages(
        string block,
        string ns,
        List<ParsedProtoMessage> parsedMessages,
        Dictionary<string, TypeDefinition> localTypesByName)
    {
        int pos = 0;
        while (pos < block.Length)
        {
            var m = MessageDeclRegex().Match(block, pos);
            if (!m.Success) break;

            var msgName = m.Groups[1].Value;
            int openBrace = m.Index + m.Length - 1;
            int closeBrace = CodeImportHelpers.FindMatchingDelimiter(block, openBrace, '{', '}');
            if (closeBrace < 0)
            {
                pos = openBrace + 1;
                continue;
            }

            var doc = CodeImportHelpers.ExtractLeadingComment(block, m.Index);
            var uniqueName = CodeImportHelpers.EnsureUniqueName(msgName, parsedMessages.Select(p => p.TypeDef).ToList());
            var typeDef = new TypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = uniqueName,
                Namespace = ns,
                Description = doc
            };

            var rawBody = block[(openBrace + 1)..closeBrace];
            var cleanedBody = ExtractNestedBlocks(rawBody, ns, parsedMessages, localTypesByName);

            parsedMessages.Add(new ParsedProtoMessage
            {
                TypeDef = typeDef,
                RawBody = cleanedBody
            });
            localTypesByName.TryAdd(msgName, typeDef);
            localTypesByName.TryAdd(uniqueName, typeDef);

            pos = closeBrace + 1;
        }
    }

    private static string ExtractNestedBlocks(
        string body,
        string ns,
        List<ParsedProtoMessage> parsedMessages,
        Dictionary<string, TypeDefinition> localTypesByName)
    {
        var spans = new List<(int Start, int Length)>();

        // Extract nested messages
        int pos = 0;
        while (pos < body.Length)
        {
            var m = MessageDeclRegex().Match(body, pos);
            if (!m.Success) break;
            int open = m.Index + m.Length - 1;
            int close = CodeImportHelpers.FindMatchingDelimiter(body, open, '{', '}');
            if (close < 0) { pos = open + 1; continue; }

            CollectProtoMessages(body[m.Index..(close + 1)], ns, parsedMessages, localTypesByName);
            spans.Add((m.Index, close - m.Index + 1));
            pos = close + 1;
        }

        // Remove nested enums from body (already collected globally)
        pos = 0;
        while (pos < body.Length)
        {
            var em = EnumDeclRegex().Match(body, pos);
            if (!em.Success) break;
            int open = em.Index + em.Length - 1;
            int close = CodeImportHelpers.FindMatchingDelimiter(body, open, '{', '}');
            if (close < 0) { pos = open + 1; continue; }

            spans.Add((em.Index, close - em.Index + 1));
            pos = close + 1;
        }

        if (spans.Count == 0) return body;

        var result = body;
        foreach (var (s, l) in spans.OrderByDescending(x => x.Start))
        {
            result = result.Remove(s, l);
        }
        return result;
    }

    private static void ParseMessageBody(
        string body,
        TypeDefinition ownerType,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings,
        bool forceOptional)
    {
        // First handle any `oneof` blocks
        var oneofSpans = new List<(int Start, int Length)>();
        int pos = 0;
        while (pos < body.Length)
        {
            var om = OneofDeclRegex().Match(body, pos);
            if (!om.Success) break;
            int open = om.Index + om.Length - 1;
            int close = CodeImportHelpers.FindMatchingDelimiter(body, open, '{', '}');
            if (close < 0) { pos = open + 1; continue; }

            ParseMessageBody(body[(open + 1)..close], ownerType, ns, localTypes, localEnums, existingCatalog, warnings, forceOptional: true);
            oneofSpans.Add((om.Index, close - om.Index + 1));
            pos = close + 1;
        }

        var remaining = body;
        foreach (var (s, l) in oneofSpans.OrderByDescending(x => x.Start))
        {
            remaining = remaining.Remove(s, l);
        }

        var statements = remaining.Split(';');
        foreach (var rawStmt in statements)
        {
            var clean = CodeImportHelpers.StripComments(rawStmt).Trim();
            if (string.IsNullOrWhiteSpace(clean)) continue;
            if (clean.StartsWith("option ", StringComparison.Ordinal) ||
                clean.StartsWith("reserved ", StringComparison.Ordinal) ||
                clean.StartsWith("extensions ", StringComparison.Ordinal))
            {
                continue;
            }

            var fm = FieldDeclRegex().Match(clean);
            if (!fm.Success) continue;

            var modifier = fm.Groups[1].Value;
            var protoType = fm.Groups[2].Value.Trim();
            var fieldName = fm.Groups[3].Value.Trim();

            var doc = CodeImportHelpers.ExtractLeadingComment(rawStmt, rawStmt.IndexOf(fieldName, StringComparison.Ordinal));
            var (descriptor, wrapperNullable, enumNote) = MapProtoType(protoType, ownerType.Name, fieldName, ns, localTypes, localEnums, existingCatalog, warnings);

            bool isRepeated = modifier == "repeated";
            bool isOptional = forceOptional || modifier == "optional" || wrapperNullable;

            if (isRepeated)
            {
                descriptor = TypeDescriptor.ArrayOf(descriptor, wrapperNullable);
            }

            var prop = new PropertyDefinition
            {
                Id = Guid.NewGuid(),
                OwnerTypeId = ownerType.Id,
                Name = fieldName,
                Description = !string.IsNullOrWhiteSpace(doc) ? doc : (enumNote ?? string.Empty),
                Type = descriptor,
                IsNullable = !isRepeated && (isOptional || wrapperNullable),
                IsOptional = !isRepeated && isOptional
            };
            prop.SyncReferencedType();
            ownerType.Properties.Add(prop);
        }
    }

    private static (TypeDescriptor Descriptor, bool WrapperNullable, string? EnumNote) MapProtoType(
        string protoType,
        string ownerName,
        string fieldName,
        string ns,
        IReadOnlyDictionary<string, TypeDefinition> localTypes,
        IReadOnlyDictionary<string, List<string>> localEnums,
        IReadOnlyList<TypeDefinition>? existingCatalog,
        List<string> warnings)
    {
        if (protoType.StartsWith("map<", StringComparison.Ordinal))
        {
            return (TypeDescriptor.ObjectOf(null), false, null);
        }

        switch (protoType)
        {
            case "string":
                return (TypeDescriptor.ScalarString(), false, null);
            case "bytes":
                return (TypeDescriptor.ScalarString(StringSubtype.Base64), false, null);
            case "bool":
                return (TypeDescriptor.ScalarBoolean(), false, null);
            case "int32" or "sint32" or "sfixed32" or "uint32" or "fixed32":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), false, null);
            case "int64" or "sint64" or "sfixed64" or "uint64" or "fixed64":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), false, null);
            case "float":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), false, null);
            case "double":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), false, null);
            case "google.protobuf.Timestamp":
                return (TypeDescriptor.ScalarString(StringSubtype.DateTime), false, null);
            case "google.protobuf.Duration":
                return (TypeDescriptor.ScalarString(StringSubtype.Duration), false, null);
            case "google.protobuf.Struct" or "google.protobuf.Any" or "google.protobuf.Value":
                return (TypeDescriptor.ObjectOf(null), false, null);
            case "google.protobuf.StringValue":
                return (TypeDescriptor.ScalarString(), true, null);
            case "google.protobuf.BoolValue":
                return (TypeDescriptor.ScalarBoolean(), true, null);
            case "google.protobuf.Int32Value" or "google.protobuf.UInt32Value":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int32), true, null);
            case "google.protobuf.Int64Value" or "google.protobuf.UInt64Value":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Int64), true, null);
            case "google.protobuf.FloatValue":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Float), true, null);
            case "google.protobuf.DoubleValue":
                return (TypeDescriptor.ScalarNumber(NumberSubtype.Double), true, null);
            case "google.protobuf.BytesValue":
                return (TypeDescriptor.ScalarString(StringSubtype.Base64), true, null);
        }

        var resolved = CodeImportHelpers.ResolveNamedType(protoType, ownerName, fieldName, ns, localTypes, localEnums, existingCatalog, warnings, out var enumNote);
        return (resolved, false, enumNote);
    }
}
