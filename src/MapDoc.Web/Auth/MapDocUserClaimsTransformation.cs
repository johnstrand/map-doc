using System.Security.Claims;
using MapDoc.Core.Models;
using MapDoc.Data.Auth;
using MapDoc.Data.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace MapDoc.Web.Auth;

/// <summary>
/// Resolves an authenticated external identity against the <c>Users</c> table and attaches
/// MapDoc access-status and role claims.
/// </summary>
public sealed class MapDocUserClaimsTransformation(
    UserService userService,
    IOptions<AuthOptions> authOptions) : IClaimsTransformation
{
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        var opts = authOptions.Value;
        if (opts.GetProviderKind() == AuthProviderKind.None)
        {
            return principal;
        }

        if (principal.Identity is not ClaimsIdentity identity || !identity.IsAuthenticated)
        {
            return principal;
        }

        if (identity.HasClaim(c => c.Type == AuthPolicies.AccessStatusClaimType))
        {
            return principal;
        }

        var info = ExternalIdentityExtractor.Extract(principal, opts);
        var resolution = await userService.ResolveAccessAsync(info, opts.AllowAnyAuthenticatedUser);

        var cloned = principal.Clone();
        if (cloned.Identity is ClaimsIdentity targetIdentity)
        {
            targetIdentity.AddClaim(new Claim(AuthPolicies.AccessStatusClaimType, resolution.Outcome.ToString()));
            if (!string.IsNullOrWhiteSpace(info.SubjectId))
            {
                targetIdentity.AddClaim(new Claim(AuthPolicies.SubjectClaimType, info.SubjectId));
            }
            if (!string.IsNullOrWhiteSpace(info.Email))
            {
                targetIdentity.AddClaim(new Claim(AuthPolicies.EmailClaimType, info.Email));
            }
            if (!string.IsNullOrWhiteSpace(info.DisplayName))
            {
                targetIdentity.AddClaim(new Claim(AuthPolicies.DisplayNameClaimType, info.DisplayName));
            }
            if (!string.IsNullOrWhiteSpace(info.IdentityProvider))
            {
                targetIdentity.AddClaim(new Claim(AuthPolicies.IdentityProviderClaimType, info.IdentityProvider));
            }

            if (resolution.Outcome == UserAccessOutcome.Allowed && resolution.User is { } appUser)
            {
                targetIdentity.AddClaim(new Claim(AuthPolicies.UserIdClaimType, appUser.Id.ToString()));
                var roleValue = appUser.Role == UserRole.Admin ? nameof(UserRole.Admin) : nameof(UserRole.User);
                targetIdentity.AddClaim(new Claim(targetIdentity.RoleClaimType, roleValue));
                if (targetIdentity.RoleClaimType != ClaimTypes.Role)
                {
                    targetIdentity.AddClaim(new Claim(ClaimTypes.Role, roleValue));
                }
            }
        }

        return cloned;
    }
}
