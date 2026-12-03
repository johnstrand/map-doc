using MapDoc.Core.Models;
using MapDoc.Data.Auth;
using MapDoc.Data.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace MapDoc.Web.Auth;

public static class AuthServiceCollectionExtensions
{
    public static IServiceCollection AddMapDocAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.SectionName));
        services.AddScoped<UserService>();
        services.AddScoped<IClaimsTransformation, MapDocUserClaimsTransformation>();
        services.AddCascadingAuthenticationState();

        var authOptions = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        var provider = authOptions.GetProviderKind();

        switch (provider)
        {
            case AuthProviderKind.EasyAuth:
                services.AddAuthentication(EasyAuthAuthenticationHandler.SchemeName)
                    .AddScheme<EasyAuthSchemeOptions, EasyAuthAuthenticationHandler>(
                        EasyAuthAuthenticationHandler.SchemeName,
                        opts => opts.LoginPath = authOptions.EasyAuth.LoginPath);
                break;

            case AuthProviderKind.EntraId:
                services.AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie(options =>
                    {
                        options.Cookie.Name = "MapDoc.Auth";
                        options.Cookie.HttpOnly = true;
                        options.Cookie.SameSite = SameSiteMode.Lax;
                    })
                    .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
                    {
                        var instance = authOptions.EntraId.Instance.TrimEnd('/');
                        options.Authority = $"{instance}/{authOptions.EntraId.TenantId.Trim()}/v2.0";
                        options.ClientId = authOptions.EntraId.ClientId.Trim();
                        if (!string.IsNullOrWhiteSpace(authOptions.EntraId.ClientSecret))
                        {
                            options.ClientSecret = authOptions.EntraId.ClientSecret;
                        }
                        options.CallbackPath = authOptions.EntraId.CallbackPath;
                        options.SignedOutCallbackPath = authOptions.EntraId.SignedOutCallbackPath;
                        ConfigureOidcCommon(options, authOptions.EntraId.Scopes);
                    });
                break;

            case AuthProviderKind.Oidc:
                services.AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie(options =>
                    {
                        options.Cookie.Name = "MapDoc.Auth";
                        options.Cookie.HttpOnly = true;
                        options.Cookie.SameSite = SameSiteMode.Lax;
                    })
                    .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
                    {
                        options.Authority = authOptions.Oidc.Authority.Trim();
                        options.ClientId = authOptions.Oidc.ClientId.Trim();
                        if (!string.IsNullOrWhiteSpace(authOptions.Oidc.ClientSecret))
                        {
                            options.ClientSecret = authOptions.Oidc.ClientSecret;
                        }
                        options.RequireHttpsMetadata = authOptions.Oidc.RequireHttpsMetadata;
                        options.CallbackPath = authOptions.Oidc.CallbackPath;
                        options.SignedOutCallbackPath = authOptions.Oidc.SignedOutCallbackPath;
                        ConfigureOidcCommon(options, authOptions.Oidc.Scopes);
                    });
                break;
        }

        services.AddAuthorization(options =>
        {
            if (provider == AuthProviderKind.None)
            {
                options.AddPolicy(AuthPolicies.AuthenticatedOnly, p => p.RequireAssertion(_ => true));
                options.AddPolicy(AuthPolicies.AppAccess, p => p.RequireAssertion(_ => true));
                options.AddPolicy(AuthPolicies.AdminOnly, p => p.RequireAssertion(_ => true));
            }
            else
            {
                options.AddPolicy(AuthPolicies.AuthenticatedOnly, p => p.RequireAuthenticatedUser());
                options.AddPolicy(AuthPolicies.AppAccess, p =>
                    p.RequireAuthenticatedUser()
                        .RequireClaim(AuthPolicies.AccessStatusClaimType, nameof(UserAccessOutcome.Allowed)));
                options.AddPolicy(AuthPolicies.AdminOnly, p =>
                    p.RequireAuthenticatedUser()
                        .RequireClaim(AuthPolicies.AccessStatusClaimType, nameof(UserAccessOutcome.Allowed))
                        .RequireRole(nameof(UserRole.Admin)));
            }
        });

        return services;
    }

    private static void ConfigureOidcCommon(OpenIdConnectOptions options, string rawScopes)
    {
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.MapInboundClaims = false;

        options.Scope.Clear();
        foreach (var scope in rawScopes.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            options.Scope.Add(scope);
        }
        if (!options.Scope.Contains("openid"))
        {
            options.Scope.Add("openid");
        }
    }
}
