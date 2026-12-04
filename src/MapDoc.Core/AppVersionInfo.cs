using System.Reflection;

namespace MapDoc.Core;

/// <summary>
/// Extracts clean display and informational version strings from an assembly's metadata.
/// </summary>
public static class AppVersionInfo
{
    public static string GetFullVersion(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return infoVersion.Trim();
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public static string GetDisplayVersion(Assembly assembly) =>
        ParseDisplayVersion(GetFullVersion(assembly));

    public static string ParseDisplayVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return "0.0.0";
        }

        var trimmed = rawVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        trimmed = trimmed.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? "0.0.0" : trimmed;
    }
}
