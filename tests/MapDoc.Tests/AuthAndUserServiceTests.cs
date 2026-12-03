using System.Security.Claims;
using System.Text;
using MapDoc.Core.Models;
using MapDoc.Data;
using MapDoc.Data.Auth;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MapDoc.Tests;

public class AuthAndUserServiceTests
{
    [Theory]
    [InlineData(null, AuthProviderKind.None)]
    [InlineData("", AuthProviderKind.None)]
    [InlineData("None", AuthProviderKind.None)]
    [InlineData("EasyAuth", AuthProviderKind.EasyAuth)]
    [InlineData("AzureEasyAuth", AuthProviderKind.EasyAuth)]
    [InlineData("EntraId", AuthProviderKind.EntraId)]
    [InlineData("AzureAd", AuthProviderKind.EntraId)]
    [InlineData("Oidc", AuthProviderKind.Oidc)]
    [InlineData("OpenIdConnect", AuthProviderKind.Oidc)]
    public void AuthOptions_ParsesAllSupportedProviders(string? raw, AuthProviderKind expected)
    {
        var opts = new AuthOptions { Provider = raw ?? string.Empty };
        Assert.Equal(expected, opts.GetProviderKind());
    }

    [Fact]
    public void AuthOptions_Validate_RequiresProviderSpecificSettings()
    {
        Assert.Throws<InvalidOperationException>(() => new AuthOptions { Provider = "Invalid" }.GetProviderKind());

        var badEntra = new AuthOptions { Provider = "EntraId" };
        Assert.Throws<InvalidOperationException>(() => badEntra.Validate());

        var badOidc = new AuthOptions { Provider = "Oidc" };
        Assert.Throws<InvalidOperationException>(() => badOidc.Validate());

        var goodEntra = new AuthOptions
        {
            Provider = "EntraId",
            EntraId = new EntraIdOptions { TenantId = "tenant-1", ClientId = "client-1" }
        };
        goodEntra.Validate();

        var goodOidc = new AuthOptions
        {
            Provider = "Oidc",
            Oidc = new OidcOptions { Authority = "https://idp.example.com", ClientId = "client-1" }
        };
        goodOidc.Validate();
    }

    [Fact]
    public void EasyAuthPrincipalParser_ParsesBase64ClientPrincipalAndFallbackHeaders()
    {
        const string json = """
        {
          "auth_typ": "aad",
          "name_typ": "name",
          "role_typ": "roles",
          "claims": [
            { "typ": "http://schemas.microsoft.com/identity/claims/objectidentifier", "val": "oid-123" },
            { "typ": "preferred_username", "val": "alice@contoso.com" },
            { "typ": "name", "val": "Alice Admin" }
          ]
        }
        """;
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        var principal = EasyAuthPrincipalParser.Parse(base64, principalIdpHeader: "aad");
        Assert.NotNull(principal);

        var info = ExternalIdentityExtractor.Extract(principal!, new AuthOptions { Provider = "EasyAuth" });
        Assert.Equal("oid-123", info.SubjectId);
        Assert.Equal("alice@contoso.com", info.Email);
        Assert.Equal("Alice Admin", info.DisplayName);
        Assert.Equal("aad", info.IdentityProvider);

        var fallbackPrincipal = EasyAuthPrincipalParser.Parse(
            base64ClientPrincipal: null,
            principalIdHeader: "sub-999",
            principalNameHeader: "bob@example.com",
            principalIdpHeader: "github");
        Assert.NotNull(fallbackPrincipal);
        var fallbackInfo = ExternalIdentityExtractor.Extract(fallbackPrincipal!, new AuthOptions { Provider = "EasyAuth" });
        Assert.Equal("sub-999", fallbackInfo.SubjectId);
        Assert.Equal("bob@example.com", fallbackInfo.Email);
        Assert.Equal("github", fallbackInfo.IdentityProvider);

        Assert.Null(EasyAuthPrincipalParser.Parse(null));
    }

    [Fact]
    public void ExternalIdentityExtractor_SupportsCustomOidcClaimTypes()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("custom_sub", "user-42"),
            new Claim("custom_mail", "carol@example.org"),
            new Claim("custom_name", "Carol")
        ], "oidc");
        var principal = new ClaimsPrincipal(identity);

        var opts = new AuthOptions
        {
            Provider = "Oidc",
            Oidc = new OidcOptions
            {
                SubjectClaimType = "custom_sub",
                EmailClaimType = "custom_mail",
                NameClaimType = "custom_name"
            }
        };

        var info = ExternalIdentityExtractor.Extract(principal, opts);
        Assert.Equal("user-42", info.SubjectId);
        Assert.Equal("carol@example.org", info.Email);
        Assert.Equal("Carol", info.DisplayName);
    }

    [Fact]
    public async Task UserService_FirstAdminClaim_Allowlist_Binding_AndLastAdminGuard_Work()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);

        var userService = new UserService(factory);
        var aliceId = new ExternalIdentityInfo("sub-alice", "Alice@Example.com", "Alice", "EntraId");
        var bobId = new ExternalIdentityInfo("sub-bob", "bob@example.com", "Bob", "EntraId");

        // 1. Empty table -> NeedsInitialAdminSetup
        var initial = await userService.ResolveAccessAsync(aliceId, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.NeedsInitialAdminSetup, initial.Outcome);

        // 2. Claim initial admin once; second attempt blocked
        var (claimed1, admin, err1) = await userService.ClaimInitialAdminAsync(aliceId);
        Assert.True(claimed1, err1);
        Assert.Equal(UserRole.Admin, admin!.Role);

        var (claimed2, _, _) = await userService.ClaimInitialAdminAsync(bobId);
        Assert.False(claimed2);

        // 3. Unknown user rejected in allowlist mode
        var bobDenied = await userService.ResolveAccessAsync(bobId, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.NotAllowed, bobDenied.Outcome);

        // 4. Admin adds Bob by email (no SubjectId yet) -> Bob signs in -> SubjectId binds automatically
        var (added, invitedBob, addErr) = await userService.AddAllowedUserAsync("BOB@example.com", "Bob", UserRole.User);
        Assert.True(added, addErr);
        Assert.Null(invitedBob!.ExternalSubjectId);

        var bobAllowed = await userService.ResolveAccessAsync(bobId, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, bobAllowed.Outcome);
        Assert.Equal("sub-bob", bobAllowed.User!.ExternalSubjectId);

        // 5. Subsequent login matches by ExternalSubjectId even if email changes
        var bobRenamedEmail = new ExternalIdentityInfo("sub-bob", "bob.new@example.com", "Bob", "EntraId");
        var bobBySub = await userService.ResolveAccessAsync(bobRenamedEmail, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, bobBySub.Outcome);
        Assert.Equal(bobAllowed.User.Id, bobBySub.User!.Id);

        // 6. Disabling user denies access
        var (disabledOk, _) = await userService.SetUserEnabledAsync(bobAllowed.User.Id, false);
        Assert.True(disabledOk);
        var bobDisabled = await userService.ResolveAccessAsync(bobId, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Disabled, bobDisabled.Outcome);

        // 7. Last-admin protection prevents demoting, disabling, or deleting Alice
        var (demotedLast, demoteErr) = await userService.UpdateUserRoleAsync(admin.Id, UserRole.User);
        Assert.False(demotedLast);
        Assert.Contains("last enabled Admin", demoteErr);

        var (disabledLast, disableErr) = await userService.SetUserEnabledAsync(admin.Id, false);
        Assert.False(disabledLast);
        Assert.Contains("last enabled Admin", disableErr);

        var (deletedLast, deleteErr) = await userService.DeleteUserAsync(admin.Id);
        Assert.False(deletedLast);
        Assert.Contains("last enabled Admin", deleteErr);
    }

    [Fact]
    public async Task UserService_SeedInitialAdmins_AndAllowAnyAuthenticatedUser_Work()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);

        var userService = new UserService(factory);
        await userService.SeedInitialAdminsAsync("admin1@contoso.com; admin2@contoso.com");
        await userService.SeedInitialAdminsAsync("admin1@contoso.com"); // idempotent

        var users = await userService.GetUsersAsync();
        Assert.Equal(2, users.Count);
        Assert.All(users, u => Assert.Equal(UserRole.Admin, u.Role));

        // AllowAnyAuthenticatedUser auto-provisions new user as User
        var dave = new ExternalIdentityInfo("sub-dave", "dave@contoso.com", "Dave", "Oidc");
        var res = await userService.ResolveAccessAsync(dave, allowAnyAuthenticatedUser: true);
        Assert.Equal(UserAccessOutcome.Allowed, res.Outcome);
        Assert.Equal(UserRole.User, res.User!.Role);

        // Disabling Dave still blocks even when AllowAnyAuthenticatedUser=true
        await userService.SetUserEnabledAsync(res.User.Id, false);
        var resDisabled = await userService.ResolveAccessAsync(dave, allowAnyAuthenticatedUser: true);
        Assert.Equal(UserAccessOutcome.Disabled, resDisabled.Outcome);
    }

    private sealed class TestDbContextFactory(SqliteConnection connection) : IDbContextFactory<MapDocDbContext>
    {
        public MapDocDbContext CreateDbContext()
        {
            var opts = new DbContextOptionsBuilder<MapDocDbContext>()
                .UseSqlite(connection, b =>
                {
                    b.MigrationsAssembly(typeof(SqliteMigrationsMarker).Assembly.FullName);
                    b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                })
                .Options;
            return new MapDocDbContext(opts);
        }
    }
}
