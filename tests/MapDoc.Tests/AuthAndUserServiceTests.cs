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

    [Fact]
    public async Task UserService_AccessRequests_Grant_Deny_Reapply_AndSilentConversion_Work()
    {
        Assert.False(new AuthOptions().AllowAuthenticatedUserAccessRequest);

        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);

        var userService = new UserService(factory);
        await userService.SeedInitialAdminsAsync("admin@example.com");

        var bob = new ExternalIdentityInfo("sub-bob", "bob@example.com", "Bob", "EntraId");
        var carol = new ExternalIdentityInfo("sub-carol", "carol@example.com", "Carol", "EntraId");
        var dave = new ExternalIdentityInfo("sub-dave", "dave@example.com", "Dave", "EntraId");
        var eve = new ExternalIdentityInfo("sub-eve", "eve@example.com", "Eve", "Oidc");

        // Flag false or open-tenant mode blocks new requests
        var (blockedFlag, _, blockedFlagErr) = await userService.SubmitAccessRequestAsync(
            bob, "Need access", allowRequests: false, allowAnyAuthenticatedUser: false);
        Assert.False(blockedFlag);
        Assert.Contains("disabled", blockedFlagErr, StringComparison.OrdinalIgnoreCase);

        var (blockedOpen, _, _) = await userService.SubmitAccessRequestAsync(
            bob, "Need access", allowRequests: true, allowAnyAuthenticatedUser: true);
        Assert.False(blockedOpen);

        // Submit pending requests for Bob & Carol
        var (bobSubOk, bobPending, bobErr) = await userService.SubmitAccessRequestAsync(
            bob, "  Need access for CRM mapping  ", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(bobSubOk, bobErr);
        Assert.Equal(UserAccessStatus.PendingApproval, bobPending!.AccessStatus);
        Assert.Equal("Need access for CRM mapping", bobPending.AccessRequestNote);

        // Idempotent re-submit while pending
        var (bobResubOk, bobPendingAgain, _) = await userService.SubmitAccessRequestAsync(
            bob, "Duplicate", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(bobResubOk);
        Assert.Equal(bobPending.Id, bobPendingAgain!.Id);

        var (carolSubOk, carolPending, _) = await userService.SubmitAccessRequestAsync(
            carol, null, allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(carolSubOk);

        // Pending users resolve to PendingApproval, excluded from GetUsersAsync(), included in Grants
        var bobRes = await userService.ResolveAccessAsync(bob, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.PendingApproval, bobRes.Outcome);

        var activeUsers = await userService.GetUsersAsync();
        Assert.Single(activeUsers); // only admin@example.com
        var pendingList = await userService.GetAccessRequestsAsync(UserAccessStatus.PendingApproval);
        Assert.Equal(2, pendingList.Count);
        var (pendingCount, deniedCount) = await userService.GetAccessRequestCountsAsync();
        Assert.Equal(2, pendingCount);
        Assert.Equal(0, deniedCount);

        // Approve Carol as Admin -> becomes Active and Allowed
        var (approveCarolOk, approveCarolErr) = await userService.ApproveAccessRequestAsync(
            carolPending!.Id, UserRole.Admin, "admin@example.com");
        Assert.True(approveCarolOk, approveCarolErr);
        var carolRes = await userService.ResolveAccessAsync(carol, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, carolRes.Outcome);
        Assert.Equal(UserRole.Admin, carolRes.User!.Role);

        // Deny Bob -> visible only in Denied Grants, resolves to Denied, cannot re-apply
        var (denyBobOk, denyBobErr) = await userService.DenyAccessRequestAsync(bobPending.Id, "admin@example.com");
        Assert.True(denyBobOk, denyBobErr);

        Assert.DoesNotContain(await userService.GetUsersAsync(), u => u.Id == bobPending.Id);
        Assert.Empty(await userService.GetAccessRequestsAsync(UserAccessStatus.PendingApproval));
        Assert.Single(await userService.GetAccessRequestsAsync(UserAccessStatus.Denied));

        var bobDeniedRes = await userService.ResolveAccessAsync(bob, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Denied, bobDeniedRes.Outcome);

        var (bobReapplyOk, _, bobReapplyErr) = await userService.SubmitAccessRequestAsync(
            bob, "Retry", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.False(bobReapplyOk);
        Assert.Contains("denied", bobReapplyErr, StringComparison.OrdinalIgnoreCase);

        // Denied user stays Denied even if AllowAnyAuthenticatedUser flips to true
        var bobDeniedOpen = await userService.ResolveAccessAsync(bob, allowAnyAuthenticatedUser: true);
        Assert.Equal(UserAccessOutcome.Denied, bobDeniedOpen.Outcome);

        // Admin manually adds previously Denied Bob -> silently converted to Active user
        var (silentAddBobOk, convertedBob, silentAddBobErr) = await userService.AddAllowedUserAsync(
            "BOB@example.com", "Bob Converted", UserRole.User, "admin@example.com");
        Assert.True(silentAddBobOk, silentAddBobErr);
        Assert.Equal(bobPending.Id, convertedBob!.Id);
        Assert.Equal(UserAccessStatus.Active, convertedBob.AccessStatus);
        Assert.True(convertedBob.IsEnabled);
        Assert.Equal("Bob Converted", convertedBob.DisplayName);
        Assert.Empty(await userService.GetAccessRequestsAsync(UserAccessStatus.Denied));
        var bobAfterConvert = await userService.ResolveAccessAsync(bob, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, bobAfterConvert.Outcome);

        // Submit Dave & Eve, deny Dave, then disable flag -> new users blocked, existing pending/denied preserved
        var (daveSubOk, davePending, _) = await userService.SubmitAccessRequestAsync(
            dave, "Dave note", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(daveSubOk);
        await userService.DenyAccessRequestAsync(davePending!.Id, "admin@example.com");

        var (eveSubOk, evePending, _) = await userService.SubmitAccessRequestAsync(
            eve, "Eve note", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(eveSubOk);

        // Switching flag back to false blocks new requests while existing pending/denied records remain
        var (frankBlocked, _, _) = await userService.SubmitAccessRequestAsync(
            new ExternalIdentityInfo("sub-frank", "frank@example.com", "Frank", "Oidc"),
            "After disable",
            allowRequests: false,
            allowAnyAuthenticatedUser: false);
        Assert.False(frankBlocked);
        Assert.Equal((1, 1), await userService.GetAccessRequestCountsAsync());

        // Deleting denied Dave allows Dave to request again
        var (delDaveOk, _) = await userService.DeleteUserAsync(davePending.Id);
        Assert.True(delDaveOk);
        var (daveReapplyOk, davePending2, _) = await userService.SubmitAccessRequestAsync(
            dave, "Second try", allowRequests: true, allowAnyAuthenticatedUser: false);
        Assert.True(daveReapplyOk);
        Assert.NotEqual(davePending.Id, davePending2!.Id);

        // Admin manually adding Pending user (Dave) silently converts to Active
        var (addPendingOk, convertedDave, _) = await userService.AddAllowedUserAsync(
            "dave@example.com", string.Empty, UserRole.User, "admin@example.com");
        Assert.True(addPendingOk);
        Assert.Equal(UserAccessStatus.Active, convertedDave!.AccessStatus);

        // AllowAnyAuthenticatedUser == true auto-promotes remaining PendingApproval user (Eve)
        var eveAuto = await userService.ResolveAccessAsync(eve, allowAnyAuthenticatedUser: true);
        Assert.Equal(UserAccessOutcome.Allowed, eveAuto.Outcome);
        Assert.Equal(UserAccessStatus.Active, eveAuto.User!.AccessStatus);
    }

    [Fact]
    public async Task UserService_SeedInitialAdmins_PromotesPreviouslyDeniedOrPendingUser()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var factory = new TestDbContextFactory(conn);
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: false);

        var userService = new UserService(factory);
        await userService.SeedInitialAdminsAsync("bootstrap@example.com");

        var target = new ExternalIdentityInfo("sub-target", "futureadmin@example.com", "Future Admin", "EntraId");
        var (_, pending, _) = await userService.SubmitAccessRequestAsync(
            target, "Please promote", allowRequests: true, allowAnyAuthenticatedUser: false);
        await userService.DenyAccessRequestAsync(pending!.Id, "bootstrap@example.com");

        await userService.SeedInitialAdminsAsync("futureadmin@example.com");
        var resolved = await userService.ResolveAccessAsync(target, allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, resolved.Outcome);
        Assert.Equal(UserRole.Admin, resolved.User!.Role);
        Assert.Equal(UserAccessStatus.Active, resolved.User.AccessStatus);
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
