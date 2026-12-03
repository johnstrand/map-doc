using System.Text.Encodings.Web;
using MapDoc.Data.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace MapDoc.Web.Auth;

public sealed class EasyAuthSchemeOptions : AuthenticationSchemeOptions
{
    public string LoginPath { get; set; } = string.Empty;
}

/// <summary>
/// Authenticates requests using Azure App Service / Container Apps Easy Auth headers (<c>X-MS-CLIENT-PRINCIPAL*</c>).
/// </summary>
public sealed class EasyAuthAuthenticationHandler(
    IOptionsMonitor<EasyAuthSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<EasyAuthSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "EasyAuth";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var base64Principal = Request.Headers["X-MS-CLIENT-PRINCIPAL"].FirstOrDefault();
        var idHeader = Request.Headers["X-MS-CLIENT-PRINCIPAL-ID"].FirstOrDefault();
        var nameHeader = Request.Headers["X-MS-CLIENT-PRINCIPAL-NAME"].FirstOrDefault();
        var idpHeader = Request.Headers["X-MS-CLIENT-PRINCIPAL-IDP"].FirstOrDefault();

        var principal = EasyAuthPrincipalParser.Parse(base64Principal, idHeader, nameHeader, idpHeader);
        if (principal is null)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!string.IsNullOrWhiteSpace(Options.LoginPath) &&
            !Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            var redirectUri = properties.RedirectUri ?? $"{Request.PathBase}{Request.Path}{Request.QueryString}";
            var sep = Options.LoginPath.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var target = $"{Options.LoginPath}{sep}post_login_redirect_uri={Uri.EscapeDataString(redirectUri)}";
            Response.Redirect(target);
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }
}
