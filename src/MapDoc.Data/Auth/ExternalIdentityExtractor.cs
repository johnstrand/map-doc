using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MapDoc.Data.Auth;

/// <summary>
/// Normalized external identity attributes extracted from Entra ID, OIDC, or Azure Easy Auth claims.
/// </summary>
public sealed record ExternalIdentityInfo(
    string? SubjectId,
    string? Email,
    string DisplayName,
    string IdentityProvider);

/// <summary>
/// Extracts normalized identity fields from an authenticated <see cref="ClaimsPrincipal"/>.
/// </summary>
public static class ExternalIdentityExtractor
{
    private const string EntraOidUri = "http://schemas.microsoft.com/identity/claims/objectidentifier";
    private const string EntraIdpUri = "http://schemas.microsoft.com/identity/claims/identityprovider";

    public static ExternalIdentityInfo Extract(ClaimsPrincipal principal, AuthOptions options)
    {
        var subjectId = FindFirstNonEmpty(
            principal,
            options.Oidc.SubjectClaimType,
            "oid",
            EntraOidUri,
            "sub",
            ClaimTypes.NameIdentifier);

        var email = FindFirstNonEmpty(
            principal,
            options.Oidc.EmailClaimType,
            "email",
            ClaimTypes.Email,
            "preferred_username",
            "upn",
            ClaimTypes.Upn,
            "emails");

        var displayName = FindFirstNonEmpty(
            principal,
            options.Oidc.NameClaimType,
            "name",
            ClaimTypes.Name,
            "preferred_username",
            email,
            subjectId) ?? "Authenticated User";

        // If preferred_username was used when email wasn't explicit, only keep if it looks like an email or fallback cleanly
        var provider = FindFirstNonEmpty(
            principal,
            "idp",
            EntraIdpUri)
            ?? principal.Identity?.AuthenticationType
            ?? options.GetProviderKind().ToString();

        return new ExternalIdentityInfo(
            SubjectId: subjectId?.Trim(),
            Email: email?.Trim(),
            DisplayName: displayName.Trim(),
            IdentityProvider: provider.Trim());
    }

    private static string? FindFirstNonEmpty(ClaimsPrincipal principal, params string?[] claimTypes)
    {
        foreach (var type in claimTypes)
        {
            if (string.IsNullOrWhiteSpace(type)) continue;
            var val = principal.FindFirst(type)?.Value;
            if (!string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
        }
        return null;
    }
}

/// <summary>
/// Decodes Azure App Service / Container Apps Easy Auth headers (<c>X-MS-CLIENT-PRINCIPAL*</c>) into a <see cref="ClaimsPrincipal"/>.
/// </summary>
public static class EasyAuthPrincipalParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class ClientPrincipalDto
    {
        [JsonPropertyName("auth_typ")]
        public string? AuthType { get; set; }

        [JsonPropertyName("name_typ")]
        public string? NameType { get; set; }

        [JsonPropertyName("role_typ")]
        public string? RoleType { get; set; }

        [JsonPropertyName("claims")]
        public List<ClientPrincipalClaimDto>? Claims { get; set; }
    }

    private sealed class ClientPrincipalClaimDto
    {
        [JsonPropertyName("typ")]
        public string? Type { get; set; }

        [JsonPropertyName("val")]
        public string? Value { get; set; }
    }

    public static ClaimsPrincipal? Parse(
        string? base64ClientPrincipal,
        string? principalIdHeader = null,
        string? principalNameHeader = null,
        string? principalIdpHeader = null)
    {
        var claims = new List<Claim>();
        string authType = "EasyAuth";
        string nameType = ClaimTypes.Name;
        string roleType = ClaimTypes.Role;

        if (!string.IsNullOrWhiteSpace(base64ClientPrincipal))
        {
            try
            {
                var bytes = Convert.FromBase64String(base64ClientPrincipal.Trim());
                var json = Encoding.UTF8.GetString(bytes);
                var dto = JsonSerializer.Deserialize<ClientPrincipalDto>(json, JsonOptions);
                if (dto is not null)
                {
                    if (!string.IsNullOrWhiteSpace(dto.AuthType)) authType = dto.AuthType;
                    if (!string.IsNullOrWhiteSpace(dto.NameType)) nameType = dto.NameType;
                    if (!string.IsNullOrWhiteSpace(dto.RoleType)) roleType = dto.RoleType;

                    if (dto.Claims is not null)
                    {
                        foreach (var c in dto.Claims)
                        {
                            if (!string.IsNullOrWhiteSpace(c.Type) && c.Value is not null)
                            {
                                claims.Add(new Claim(c.Type, c.Value));
                            }
                        }
                    }
                }
            }
            catch (FormatException)
            {
                // Ignore malformed base64 payload and fall back to individual headers if provided
            }
            catch (JsonException)
            {
                // Ignore malformed JSON payload
            }
        }

        if (!string.IsNullOrWhiteSpace(principalIdHeader) &&
            !claims.Any(c => c.Type is ClaimTypes.NameIdentifier or "sub" or "oid"))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, principalIdHeader.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(principalNameHeader))
        {
            var trimmedName = principalNameHeader.Trim();
            if (!claims.Any(c => string.Equals(c.Type, nameType, StringComparison.OrdinalIgnoreCase) || c.Type is "name" or ClaimTypes.Name))
            {
                claims.Add(new Claim(nameType, trimmedName));
            }
            if (trimmedName.Contains('@', StringComparison.Ordinal) &&
                !claims.Any(c => c.Type is "email" or ClaimTypes.Email or "preferred_username"))
            {
                claims.Add(new Claim(ClaimTypes.Email, trimmedName));
            }
        }

        if (!string.IsNullOrWhiteSpace(principalIdpHeader))
        {
            var idp = principalIdpHeader.Trim();
            if (!claims.Any(c => c.Type == "idp"))
            {
                claims.Add(new Claim("idp", idp));
            }
            if (authType == "EasyAuth")
            {
                authType = idp;
            }
        }

        if (claims.Count == 0)
        {
            return null;
        }

        var identity = new ClaimsIdentity(claims, authType, nameType, roleType);
        return new ClaimsPrincipal(identity);
    }
}
