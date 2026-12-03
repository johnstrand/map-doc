using MapDoc.Core.ImportExport;
using MapDoc.Core.Models;
using MapDoc.Core.Validation;
using MapDoc.Data;
using MapDoc.Data.Auth;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.MySql;
using MapDoc.Migrations.PostgreSql;
using MapDoc.Migrations.SqlServer;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace MapDoc.Tests.Integration;

[Trait("Category", "Integration")]
public class DatabaseProviderIntegrationTests
{
    [DockerFact]
    [Trait("Provider", "SqlServer")]
    public async Task SqlServer_FullMigrationSeedCrudAndBundleRoundtrip_Succeeds()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();

        var factory = new DelegateDbContextFactory(() =>
        {
            var opts = new DbContextOptionsBuilder<MapDocDbContext>()
                .UseSqlServer(container.GetConnectionString(), sql =>
                {
                    sql.MigrationsAssembly(typeof(SqlServerMigrationsMarker).Assembly.FullName);
                    sql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                    sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(15), errorNumbersToAdd: null);
                })
                .Options;
            return new MapDocDbContext(opts);
        });

        await RunFullProviderSuiteAsync(factory);
    }

    [DockerFact]
    [Trait("Provider", "PostgreSql")]
    public async Task PostgreSql_FullMigrationSeedCrudAndBundleRoundtrip_Succeeds()
    {
        await using var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await container.StartAsync();

        var factory = new DelegateDbContextFactory(() =>
        {
            var opts = new DbContextOptionsBuilder<MapDocDbContext>()
                .UseNpgsql(container.GetConnectionString(), npgsql =>
                {
                    npgsql.MigrationsAssembly(typeof(PostgreSqlMigrationsMarker).Assembly.FullName);
                    npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                    npgsql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(15), errorCodesToAdd: null);
                })
                .Options;
            return new MapDocDbContext(opts);
        });

        await RunFullProviderSuiteAsync(factory);
    }

    [DockerFact]
    [Trait("Provider", "MySql")]
    public async Task MySql_FullMigrationSeedCrudAndBundleRoundtrip_Succeeds()
    {
        await using var container = new MySqlBuilder("mysql:8.4").Build();
        await container.StartAsync();

        var factory = new DelegateDbContextFactory(() =>
        {
            var opts = new DbContextOptionsBuilder<MapDocDbContext>()
                .UseMySQL(container.GetConnectionString(), mysql =>
                {
                    mysql.MigrationsAssembly(typeof(MySqlMigrationsMarker).Assembly.FullName);
                    mysql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                })
                .Options;
            return new MapDocDbContext(opts);
        });

        await RunFullProviderSuiteAsync(factory);
    }

    private static async Task RunFullProviderSuiteAsync(IDbContextFactory<MapDocDbContext> factory)
    {
        // 1. Initial migration + preset & demo seeding
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);

        var catalog = new CatalogService(factory);
        var summary = await catalog.GetDashboardSummaryAsync();
        Assert.Equal(8, summary.TypeCount);
        Assert.Equal(1, summary.CustomFunctoidCount);
        Assert.True(summary.PresetFunctoidCount >= 35);
        Assert.Equal(1, summary.MappingCount);

        // 2. Migration & seeding idempotency
        await DatabaseInitializer.InitializeAsync(factory, autoMigrate: true, seedDemoData: true);
        var secondSummary = await catalog.GetDashboardSummaryAsync();
        Assert.Equal(summary.TypeCount, secondSummary.TypeCount);
        Assert.Equal(summary.CustomFunctoidCount, secondSummary.CustomFunctoidCount);
        Assert.Equal(summary.PresetFunctoidCount, secondSummary.PresetFunctoidCount);
        Assert.Equal(summary.MappingCount, secondSummary.MappingCount);

        // 3. Validate seeded demo mapping
        var mappings = await catalog.GetMappingsAsync();
        var demoMapping = await catalog.GetMappingByIdAsync(mappings[0].Id);
        Assert.NotNull(demoMapping);
        Assert.Equal(2, demoMapping.GridPages.Count);

        var typeDict = await catalog.GetTypeCatalogDictionaryAsync();
        var fnDict = await catalog.GetFunctoidCatalogDictionaryAsync();
        var report = MappingValidator.Validate(demoMapping, typeDict, fnDict);
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(1, report.WarningCount);

        // 4. Import self-referential & mutually recursive types via CodeTypeImporter and persist
        const string csharpRecursive = """
        namespace IntegrationOrg;

        public class Employee
        {
            public Guid Id { get; set; }
            public string Name { get; set; } = "";
            public Employee? Manager { get; set; }
            public List<Employee> DirectReports { get; set; } = [];
            public Department? Department { get; set; }
        }

        public class Department
        {
            public string Code { get; set; } = "";
            public Employee? Lead { get; set; }
        }
        """;

        var importRes = CodeTypeImporter.Import(csharpRecursive);
        Assert.True(importRes.Success);
        Assert.Equal(2, importRes.GeneratedTypes.Count);

        await catalog.SaveImportedTypesAsync(importRes.GeneratedTypes);

        var allTypes = await catalog.GetTypesAsync();
        var emp = allTypes.Single(t => t.QualifiedName == "IntegrationOrg.Employee");
        var dept = allTypes.Single(t => t.QualifiedName == "IntegrationOrg.Department");

        Assert.Equal(emp.Id, emp.Properties.Single(p => p.Name == "Manager").ReferencedTypeId);
        Assert.Equal(emp.Id, emp.Properties.Single(p => p.Name == "DirectReports").ReferencedTypeId);
        Assert.Equal(dept.Id, emp.Properties.Single(p => p.Name == "Department").ReferencedTypeId);
        Assert.Equal(emp.Id, dept.Properties.Single(p => p.Name == "Lead").ReferencedTypeId);

        // 5. Create mapping, add functoid + link, test delete guard, and clean up
        var createdMapping = await catalog.CreateMappingAsync(
            "Employee_To_Department",
            "IntegrationOrg",
            "Integration test mapping",
            emp.Id,
            dept.Id);

        var fnDef = fnDict.Values.First();
        var page = createdMapping.GridPages[0];
        var fnInstance = new MappingFunctoidInstance
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            FunctoidDefinitionId = fnDef.Id,
            X = 120,
            Y = 80,
            Comment = "Integration test functoid"
        };
        page.FunctoidInstances.Add(fnInstance);
        page.Links.Add(new MappingLink
        {
            Id = Guid.NewGuid(),
            GridPageId = page.Id,
            SourcePropertyPath = emp.Properties.Single(p => p.Name == "Name").Id.ToString(),
            TargetPropertyPath = dept.Properties.Single(p => p.Name == "Code").Id.ToString(),
            Comment = "Direct wire"
        });

        await catalog.SaveMappingGraphAsync(createdMapping);

        var (deletedWhileMapped, reasons) = await catalog.DeleteTypeAsync(emp.Id);
        Assert.False(deletedWhileMapped);
        Assert.NotEmpty(reasons);

        await catalog.DeleteMappingAsync(createdMapping.Id);

        // Department references Employee, so delete Department first or break mutual ref
        dept.Properties.Clear();
        await catalog.SaveTypeAsync(dept);

        var (deletedEmp, empReasons) = await catalog.DeleteTypeAsync(emp.Id);
        Assert.True(deletedEmp, string.Join("; ", empReasons));

        var (deletedDept, deptReasons) = await catalog.DeleteTypeAsync(dept.Id);
        Assert.True(deletedDept, string.Join("; ", deptReasons));

        // 6. Export bundle and verify idempotent re-import
        var bundle = await catalog.ExportBundleAsync();
        var (addedTypes, addedFns, addedMaps) = await catalog.ImportBundleAsync(bundle);
        Assert.Equal(0, addedTypes);
        Assert.Equal(0, addedFns);
        Assert.Equal(0, addedMaps);

        // 7. Users table, seeding, allowlist resolution, subject binding & last-admin protection
        var userService = new UserService(factory);
        Assert.False(await userService.HasAnyUsersAsync());

        await userService.SeedInitialAdminsAsync("admin@integration.test");
        Assert.True(await userService.HasAnyUsersAsync());

        var (addedUserOk, _, addUserErr) = await userService.AddAllowedUserAsync("member@integration.test", "Member", UserRole.User);
        Assert.True(addedUserOk, addUserErr);

        var memberLogin = await userService.ResolveAccessAsync(
            new ExternalIdentityInfo("sub-member-1", "MEMBER@integration.test", "Member", "Oidc"),
            allowAnyAuthenticatedUser: false);
        Assert.Equal(UserAccessOutcome.Allowed, memberLogin.Outcome);
        Assert.Equal("sub-member-1", memberLogin.User!.ExternalSubjectId);

        var users = await userService.GetUsersAsync();
        Assert.Equal(2, users.Count);
        var adminUser = users.Single(u => u.Role == UserRole.Admin);

        var (demoteOk, _) = await userService.UpdateUserRoleAsync(adminUser.Id, UserRole.User);
        Assert.False(demoteOk);

        var (delMemberOk, delMemberErr) = await userService.DeleteUserAsync(memberLogin.User.Id);
        Assert.True(delMemberOk, delMemberErr);
    }

    private sealed class DelegateDbContextFactory(Func<MapDocDbContext> factory) : IDbContextFactory<MapDocDbContext>
    {
        public MapDocDbContext CreateDbContext() => factory();
    }
}
