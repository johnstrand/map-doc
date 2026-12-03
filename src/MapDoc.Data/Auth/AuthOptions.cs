namespace MapDoc.Data.Auth;

/// <summary>
/// Supported authentication mechanisms for MapDoc.
/// </summary>
public enum AuthProviderKind
{
    None = 0,
    EasyAuth = 1,
    EntraId = 2,
    Oidc = 3
}

/// <summary>
/// Root configuration section (<c>Auth</c>) controlling authentication and user allowlist behavior.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Provider { get; set; } = "None";
    public bool AllowAnyAuthenticatedUser { get; set; }
    public bool AllowAuthenticatedUserAccessRequest { get; set; }
    public string InitialAdminEmail { get; set; } = string.Empty;

    public EasyAuthOptions EasyAuth { get; set; } = new();
    public EntraIdOptions EntraId { get; set; } = new();
    public OidcOptions Oidc { get; set; } = new();

    public AuthProviderKind GetProviderKind()
    {
        if (string.IsNullOrWhiteSpace(Provider))
        {
            return AuthProviderKind.None;
        }

        return Provider.Trim().ToLowerInvariant() switch
        {
            "none" or "disabled" or "off" => AuthProviderKind.None,
            "easyauth" or "azureeasyauth" or "appservice" => AuthProviderKind.EasyAuth,
            "entraid" or "entra" or "azuread" or "azureentra" => AuthProviderKind.EntraId,
            "oidc" or "openidconnect" => AuthProviderKind.Oidc,
            _ => throw new InvalidOperationException(
                $"Unsupported Auth:Provider '{Provider}'. Supported values: None, EasyAuth, EntraId, Oidc.")
        };
    }

    public void Validate()
    {
        var kind = GetProviderKind();
        switch (kind)
        {
            case AuthProviderKind.EntraId:
                if (string.IsNullOrWhiteSpace(EntraId.TenantId))
                {
                    throw new InvalidOperationException(
                        "Auth:EntraId:TenantId is required when Auth:Provider is EntraId (set Auth__EntraId__TenantId).");
                }
                if (string.IsNullOrWhiteSpace(EntraId.ClientId))
                {
                    throw new InvalidOperationException(
                        "Auth:EntraId:ClientId is required when Auth:Provider is EntraId (set Auth__EntraId__ClientId).");
                }
                break;

            case AuthProviderKind.Oidc:
                if (string.IsNullOrWhiteSpace(Oidc.Authority))
                {
                    throw new InvalidOperationException(
                        "Auth:Oidc:Authority is required when Auth:Provider is Oidc (set Auth__Oidc__Authority).");
                }
                if (string.IsNullOrWhiteSpace(Oidc.ClientId))
                {
                    throw new InvalidOperationException(
                        "Auth:Oidc:ClientId is required when Auth:Provider is Oidc (set Auth__Oidc__ClientId).");
                }
                break;
        }
    }
}

public sealed class EasyAuthOptions
{
    public string LoginPath { get; set; } = string.Empty;
    public string LogoutPath { get; set; } = "/.auth/logout";
}

public sealed class EntraIdOptions
{
    public string Instance { get; set; } = "https://login.microsoftonline.com/";
    public string TenantId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string CallbackPath { get; set; } = "/signin-oidc";
    public string SignedOutCallbackPath { get; set; } = "/signout-callback-oidc";
    public string Scopes { get; set; } = "openid profile email";
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string CallbackPath { get; set; } = "/signin-oidc";
    public string SignedOutCallbackPath { get; set; } = "/signout-callback-oidc";
    public string Scopes { get; set; } = "openid profile email";
    public bool RequireHttpsMetadata { get; set; } = true;
    public string EmailClaimType { get; set; } = string.Empty;
    public string NameClaimType { get; set; } = string.Empty;
    public string SubjectClaimType { get; set; } = string.Empty;
}
