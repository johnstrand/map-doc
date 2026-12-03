namespace MapDoc.Web.Auth;

public static class AuthPolicies
{
    public const string AppAccess = "MapDoc.AppAccess";
    public const string AdminOnly = "MapDoc.AdminOnly";
    public const string AuthenticatedOnly = "MapDoc.AuthenticatedOnly";

    public const string AccessStatusClaimType = "mapdoc:access_status";
    public const string UserIdClaimType = "mapdoc:user_id";
    public const string EmailClaimType = "mapdoc:email";
    public const string DisplayNameClaimType = "mapdoc:display_name";
    public const string SubjectClaimType = "mapdoc:subject";
    public const string IdentityProviderClaimType = "mapdoc:idp";
}
