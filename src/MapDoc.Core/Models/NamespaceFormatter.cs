namespace MapDoc.Core.Models;

/// <summary>
/// Deterministic namespace formatting helpers for keeping type names readable when namespaces are deeply nested.
/// </summary>
public static class NamespaceFormatter
{
    /// <summary>
    /// Shortens long dotted namespaces by compacting leading segments to single-letter initials
    /// while preserving trailing segments (or truncating with an ellipsis if a single segment exceeds the budget).
    /// </summary>
    public static string Abbreviate(string? ns, int maxLength = 28)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return string.Empty;
        }

        var trimmed = ns.Trim();
        if (maxLength <= 0 || trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length <= 1)
        {
            return maxLength == 1
                ? trimmed[..1]
                : string.Concat(trimmed.AsSpan(0, Math.Min(trimmed.Length, maxLength - 1)), "…");
        }

        var working = (string[])segments.Clone();
        for (int i = 0; i < working.Length - 1; i++)
        {
            working[i] = working[i][..1];
            var candidate = string.Join('.', working);
            if (candidate.Length <= maxLength)
            {
                return candidate;
            }
        }

        var compacted = string.Join('.', working);
        if (compacted.Length <= maxLength)
        {
            return compacted;
        }

        return maxLength == 1
            ? compacted[..1]
            : string.Concat(compacted.AsSpan(0, maxLength - 1), "…");
    }

    /// <summary>
    /// Formats <c>Namespace.Name</c> using an abbreviated namespace prefix while preserving the full type or mapping name.
    /// </summary>
    public static string FormatQualifiedAbbreviated(string? ns, string name, int maxNamespaceLength = 24)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return name;
        }

        return $"{Abbreviate(ns, maxNamespaceLength)}.{name}";
    }
}
