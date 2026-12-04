namespace MapDoc.Core.Models;

/// <summary>
/// Isolated draft copy of mapping header properties for modal editing.
/// </summary>
public sealed class MappingSettingsDraft
{
    public string Name { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public Guid SourceTypeId { get; set; }
    public Guid TargetTypeId { get; set; }
    public string Description { get; set; } = string.Empty;

    public static MappingSettingsDraft FromMapping(MappingDefinition m) => new()
    {
        Name = m.Name,
        Namespace = m.Namespace,
        Tags = m.Tags,
        SourceTypeId = m.SourceTypeId,
        TargetTypeId = m.TargetTypeId,
        Description = m.Description
    };
}

/// <summary>
/// Structural equality checks between editable UI drafts and their clean saved baselines
/// so undoing edits back to the original values automatically clears dirty state.
/// </summary>
public static class DirtyStateComparer
{
    public static bool AreTypesEqual(TypeDefinition? a, TypeDefinition? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.Id != b.Id ||
            a.Kind != b.Kind ||
            a.IsFlagsEnum != b.IsFlagsEnum ||
            !NormEq(a.Name, b.Name) ||
            !NormEq(a.Namespace, b.Namespace) ||
            !NormEq(a.Tags, b.Tags) ||
            !NormEq(a.Description, b.Description))
        {
            return false;
        }

        if (a.Kind == TypeDefinitionKind.Enum)
        {
            if (a.EnumMembers.Count != b.EnumMembers.Count) return false;
            for (int i = 0; i < a.EnumMembers.Count; i++)
            {
                var ma = a.EnumMembers[i];
                var mb = b.EnumMembers[i];
                if (!NormEq(ma.Name, mb.Name) ||
                    ma.Value != mb.Value ||
                    !NormEq(ma.Description, mb.Description))
                {
                    return false;
                }
            }
            return true;
        }

        if (a.Properties.Count != b.Properties.Count) return false;
        for (int i = 0; i < a.Properties.Count; i++)
        {
            var pa = a.Properties[i];
            var pb = b.Properties[i];
            if (pa.Id != pb.Id ||
                !NormEq(pa.Name, pb.Name) ||
                !NormEq(pa.Description, pb.Description) ||
                pa.IsNullable != pb.IsNullable ||
                pa.IsOptional != pb.IsOptional ||
                !pa.Type.Equals(pb.Type))
            {
                return false;
            }
        }
        return true;
    }

    public static bool AreFunctoidsEqual(FunctoidDefinition? a, FunctoidDefinition? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        if (a.Id != b.Id ||
            a.IsPreset != b.IsPreset ||
            !NormEq(a.Name, b.Name) ||
            a.Category != b.Category ||
            !NormEq(NormSymbol(a.Symbol), NormSymbol(b.Symbol)) ||
            !NormEq(a.Description, b.Description) ||
            a.IsVariadic != b.IsVariadic ||
            !NormEq(a.VariadicInputName, b.VariadicInputName) ||
            !PortTypeSpecEquals(a.VariadicInputType, b.VariadicInputType) ||
            !PortTypeSpecEquals(a.OutputType, b.OutputType) ||
            a.OutputInference != b.OutputInference ||
            a.OutputInferencePinIndex != b.OutputInferencePinIndex ||
            a.AggregatesRepeatingInput != b.AggregatesRepeatingInput)
        {
            return false;
        }

        if (a.Inputs.Count != b.Inputs.Count) return false;
        for (int i = 0; i < a.Inputs.Count; i++)
        {
            var ia = a.Inputs[i];
            var ib = b.Inputs[i];
            if (!NormEq(ia.Name, ib.Name) ||
                !NormEq(ia.Description, ib.Description) ||
                ia.IsOptional != ib.IsOptional ||
                !PortTypeSpecEquals(ia.TypeSpec, ib.TypeSpec))
            {
                return false;
            }
        }

        if (a.ConfigParams.Count != b.ConfigParams.Count) return false;
        for (int i = 0; i < a.ConfigParams.Count; i++)
        {
            var ca = a.ConfigParams[i];
            var cb = b.ConfigParams[i];
            if (!NormEq(ca.Key, cb.Key) ||
                !NormEq(ca.Label, cb.Label) ||
                !NormEq(ca.Placeholder, cb.Placeholder) ||
                !string.Equals(ca.DefaultValue, cb.DefaultValue, StringComparison.Ordinal) ||
                !NormEq(ca.Description, cb.Description) ||
                ca.IsRequired != cb.IsRequired)
            {
                return false;
            }
        }

        return true;
    }

    public static bool AreMappingSettingsEqual(MappingSettingsDraft? draft, MappingDefinition? mapping)
    {
        if (draft is null || mapping is null) return true;

        return NormEq(draft.Name, mapping.Name) &&
               NormEq(draft.Namespace, mapping.Namespace) &&
               NormEq(draft.Tags, mapping.Tags) &&
               NormEq(draft.Description, mapping.Description) &&
               draft.SourceTypeId == mapping.SourceTypeId &&
               draft.TargetTypeId == mapping.TargetTypeId;
    }

    private static bool PortTypeSpecEquals(PortTypeSpec? a, PortTypeSpec? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Wildcard != b.Wildcard) return false;
        if (a.Wildcard != PortWildcardKind.None) return true;
        if (a.SpecificType is null && b.SpecificType is null) return true;
        if (a.SpecificType is null || b.SpecificType is null) return false;
        return a.SpecificType.Equals(b.SpecificType);
    }

    private static string NormSymbol(string? symbol) =>
        string.IsNullOrWhiteSpace(symbol) ? "fx" : symbol.Trim();

    private static bool NormEq(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.Ordinal);
}
