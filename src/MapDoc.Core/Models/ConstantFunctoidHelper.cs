namespace MapDoc.Core.Models;

/// <summary>
/// Resolves scalar and catalog-enum configurations on the built-in <c>preset.constant</c> functoid.
/// </summary>
public static class ConstantFunctoidHelper
{
    public const string KeyValue = "value";
    public const string KeyType = "type";
    public const string KeyEnumTypeId = "enumTypeId";

    public static bool IsEnumConstant(
        MappingFunctoidInstance inst,
        out Guid? enumTypeId,
        out string? enumNameToken)
    {
        enumTypeId = null;
        enumNameToken = null;

        Guid? explicitId = inst.ConfigValues.TryGetValue(KeyEnumTypeId, out var rawEid) &&
                           Guid.TryParse(rawEid.Trim(), out var parsedEid)
            ? parsedEid
            : null;

        if (inst.ConfigValues.TryGetValue(KeyType, out var rawType) && !string.IsNullOrWhiteSpace(rawType))
        {
            var trimmed = rawType.Trim();
            if (string.Equals(trimmed, "enum", StringComparison.OrdinalIgnoreCase))
            {
                enumTypeId = explicitId;
                return true;
            }

            if (trimmed.StartsWith("enum:", StringComparison.OrdinalIgnoreCase))
            {
                var arg = trimmed["enum:".Length..].Trim();
                if (Guid.TryParse(arg, out var embeddedId))
                {
                    enumTypeId = embeddedId;
                }
                else
                {
                    enumTypeId = explicitId;
                    if (!string.IsNullOrWhiteSpace(arg))
                    {
                        enumNameToken = arg;
                    }
                }
                return true;
            }
        }

        if (explicitId.HasValue)
        {
            enumTypeId = explicitId;
            return true;
        }

        return false;
    }

    public static TypeDefinition? ResolveReferencedEnum(
        MappingFunctoidInstance inst,
        IReadOnlyDictionary<Guid, TypeDefinition>? typeCatalog)
    {
        if (!IsEnumConstant(inst, out var enumTypeId, out var enumNameToken) || typeCatalog is null)
        {
            return null;
        }

        if (enumTypeId is Guid eid)
        {
            return typeCatalog.TryGetValue(eid, out var byId) && byId.IsEnum ? byId : null;
        }

        if (!string.IsNullOrWhiteSpace(enumNameToken))
        {
            return typeCatalog.Values.FirstOrDefault(t =>
                       t.IsEnum && string.Equals(t.QualifiedName, enumNameToken, StringComparison.OrdinalIgnoreCase))
                   ?? typeCatalog.Values.FirstOrDefault(t =>
                       t.IsEnum && string.Equals(t.Name, enumNameToken, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public static TypeDescriptor ResolveOutputType(
        MappingFunctoidInstance inst,
        IReadOnlyDictionary<Guid, TypeDefinition>? typeCatalog = null)
    {
        if (IsEnumConstant(inst, out var enumTypeId, out _))
        {
            var resolved = ResolveReferencedEnum(inst, typeCatalog);
            return TypeDescriptor.EnumOf(resolved?.Id ?? enumTypeId);
        }

        var raw = inst.ConfigValues.TryGetValue(KeyType, out var t) ? t.Trim().ToLowerInvariant() : "string";
        return raw switch
        {
            "bool" or "boolean" => TypeDescriptor.ScalarBoolean(),
            "int" or "int32" or "integer" => TypeDescriptor.ScalarNumber(NumberSubtype.Int32),
            "long" or "int64" => TypeDescriptor.ScalarNumber(NumberSubtype.Int64),
            "float" => TypeDescriptor.ScalarNumber(NumberSubtype.Float),
            "double" => TypeDescriptor.ScalarNumber(NumberSubtype.Double),
            "decimal" => TypeDescriptor.ScalarNumber(NumberSubtype.Decimal),
            "number" => TypeDescriptor.ScalarNumber(NumberSubtype.None),
            "uuid" or "guid" => TypeDescriptor.ScalarString(StringSubtype.Uuid),
            "date" => TypeDescriptor.ScalarString(StringSubtype.Date),
            "time" => TypeDescriptor.ScalarString(StringSubtype.Time),
            "datetime" => TypeDescriptor.ScalarString(StringSubtype.DateTime),
            "duration" => TypeDescriptor.ScalarString(StringSubtype.Duration),
            "uri" or "url" => TypeDescriptor.ScalarString(StringSubtype.Uri),
            "email" => TypeDescriptor.ScalarString(StringSubtype.Email),
            "base64" => TypeDescriptor.ScalarString(StringSubtype.Base64),
            _ => TypeDescriptor.ScalarString()
        };
    }

    public static List<string> ParseFlagOrMemberTokens(string? rawValue, bool isFlags)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return [];
        }

        if (!isFlags)
        {
            return [rawValue.Trim()];
        }

        return rawValue
            .Split([',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (bool IsValid, string? ErrorMessage) ValidateEnumConstant(
        MappingFunctoidInstance inst,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog)
    {
        if (!IsEnumConstant(inst, out _, out _))
        {
            return (true, null);
        }

        var enumDef = ResolveReferencedEnum(inst, typeCatalog);
        if (enumDef is null)
        {
            return (false, "Constant functoid references an enum type that no longer exists in the catalog.");
        }

        var rawVal = inst.ConfigValues.GetValueOrDefault(KeyValue, string.Empty).Trim();
        if (string.IsNullOrEmpty(rawVal))
        {
            // Missing required value is reported cleanly via MissingRequiredConfigParam
            return (true, null);
        }

        var tokens = ParseFlagOrMemberTokens(rawVal, enumDef.IsFlagsEnum);
        var validNames = enumDef.EnumMembers.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var tok in tokens)
        {
            if (!validNames.Contains(tok))
            {
                var sample = validNames.Count > 0
                    ? $" (valid: {string.Join(", ", enumDef.EnumMembers.Select(m => m.Name))})"
                    : " (enum defines no members)";
                return (false, $"Constant value '{tok}' is not a defined member of enum '{enumDef.QualifiedName}'{sample}.");
            }
        }

        return (true, null);
    }

    public static string FormatInlineSummary(
        MappingFunctoidInstance inst,
        IReadOnlyDictionary<Guid, TypeDefinition> typeCatalog)
    {
        var enumDef = ResolveReferencedEnum(inst, typeCatalog);
        var enumName = enumDef?.Name ?? "Enum";
        var val = inst.ConfigValues.GetValueOrDefault(KeyValue, string.Empty).Trim();
        return string.IsNullOrEmpty(val) ? $"enum: {enumName}" : $"{enumName}.{val}";
    }
}
