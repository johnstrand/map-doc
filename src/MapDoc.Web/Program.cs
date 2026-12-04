using System.Text;
using System.Text.Json;
using MapDoc.Core.ImportExport;
using MapDoc.Data;
using MapDoc.Data.Auth;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.MySql;
using MapDoc.Migrations.PostgreSql;
using MapDoc.Migrations.Sqlite;
using MapDoc.Migrations.SqlServer;
using MapDoc.Web.Auth;
using MapDoc.Web.Components;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

var dbProviderKind = DatabaseProvider.Parse(builder.Configuration["Database:Provider"]);

builder.Services.AddDbContextFactory<MapDocDbContext>(options =>
{
    var connStr = DatabaseProvider.ResolveConnectionString(
        dbProviderKind,
        builder.Configuration.GetConnectionString,
        EF.IsDesignTime);

    switch (dbProviderKind)
    {
        case DatabaseProviderKind.SqlServer:
            options.UseSqlServer(connStr, sql =>
            {
                sql.MigrationsAssembly(typeof(SqlServerMigrationsMarker).Assembly.FullName);
                sql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(15), errorNumbersToAdd: null);
            });
            break;

        case DatabaseProviderKind.PostgreSql:
            options.UseNpgsql(connStr, npgsql =>
            {
                npgsql.MigrationsAssembly(typeof(PostgreSqlMigrationsMarker).Assembly.FullName);
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                npgsql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(15), errorCodesToAdd: null);
            });
            break;

        case DatabaseProviderKind.MySql:
            options.UseMySQL(connStr, mysql =>
            {
                mysql.MigrationsAssembly(typeof(MySqlMigrationsMarker).Assembly.FullName);
                mysql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });
            break;

        case DatabaseProviderKind.Sqlite:
            if (!EF.IsDesignTime)
            {
                var csb = new SqliteConnectionStringBuilder(connStr);
                if (!string.IsNullOrWhiteSpace(csb.DataSource) &&
                    !string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(csb.DataSource));
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
            }

            options.UseSqlite(connStr, sqlite =>
            {
                sqlite.MigrationsAssembly(typeof(SqliteMigrationsMarker).Assembly.FullName);
                sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });
            break;
    }
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

builder.Services.AddScoped<CatalogService>();
builder.Services.AddMapDocAuthentication(builder.Configuration);

var startupAuthOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
if (!EF.IsDesignTime)
{
    startupAuthOptions.Validate();
}

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(hub =>
    {
        hub.MaximumReceiveMessageSize = 8 * 1024 * 1024; // 8 MB for large JSON Schema / bundle imports
    });

var app = builder.Build();

app.UseForwardedHeaders();

// Apply migrations & seed preset functoids (+ demo showcase in Development) unless running under EF design-time tooling
if (!EF.IsDesignTime)
{
    app.Logger.LogInformation("Using database provider: {DatabaseProvider}", dbProviderKind);
    var dbFactory = app.Services.GetRequiredService<IDbContextFactory<MapDocDbContext>>();
    var autoMigrate = app.Configuration.GetValue("Database:AutoMigrate", true);
    var seedDemo = app.Configuration.GetValue("Database:SeedDemoData", app.Environment.IsDevelopment());
    await DatabaseInitializer.InitializeAsync(dbFactory, autoMigrate, seedDemo);

    var authKind = startupAuthOptions.GetProviderKind();
    app.Logger.LogInformation(
        "Using auth provider: {AuthProvider} (AllowAnyAuthenticatedUser={AllowAny})",
        authKind,
        startupAuthOptions.AllowAnyAuthenticatedUser);

    if (authKind != AuthProviderKind.None && !string.IsNullOrWhiteSpace(startupAuthOptions.InitialAdminEmail))
    {
        using var scope = app.Services.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        await userService.SeedInitialAdminsAsync(startupAuthOptions.InitialAdminEmail);
    }
}

var useHttpsRedirection = app.Configuration.GetValue("HttpsRedirection:Enabled", true);
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    if (useHttpsRedirection)
    {
        app.UseHsts();
    }
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
if (useHttpsRedirection)
{
    app.UseHttpsRedirection();
}
app.UseAntiforgery();
if (startupAuthOptions.GetProviderKind() != AuthProviderKind.None)
{
    app.UseAuthentication();
}
app.UseAuthorization();

app.MapStaticAssets();

app.MapGet("/auth/login", (string? returnUrl, IOptions<AuthOptions> authOpts) =>
{
    var safeReturnUrl = IsSafeLocalUrl(returnUrl) ? returnUrl! : "/";
    var kind = authOpts.Value.GetProviderKind();
    return kind switch
    {
        AuthProviderKind.None => Results.Redirect(safeReturnUrl),
        AuthProviderKind.EasyAuth => Results.Challenge(
            new AuthenticationProperties { RedirectUri = safeReturnUrl },
            [EasyAuthAuthenticationHandler.SchemeName]),
        _ => Results.Challenge(
            new AuthenticationProperties { RedirectUri = safeReturnUrl },
            [OpenIdConnectDefaults.AuthenticationScheme])
    };
}).AllowAnonymous();

app.MapGet("/auth/logout", (IOptions<AuthOptions> authOpts) =>
{
    var opts = authOpts.Value;
    return opts.GetProviderKind() switch
    {
        AuthProviderKind.EasyAuth => Results.Redirect(
            string.IsNullOrWhiteSpace(opts.EasyAuth.LogoutPath) ? "/" : opts.EasyAuth.LogoutPath),
        AuthProviderKind.EntraId or AuthProviderKind.Oidc => Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]),
        _ => Results.Redirect("/")
    };
}).AllowAnonymous();

// Export endpoints for Markdown spec, printable HTML spec, and portable .mapdoc.json bundle
app.MapGet("/api/export/mappings/{id:guid}/markdown", async (Guid id, CatalogService catalog, CancellationToken ct) =>
{
    var mapping = await catalog.GetMappingByIdAsync(id, ct);
    if (mapping is null) return Results.NotFound();

    var types = await catalog.GetTypeCatalogDictionaryAsync(ct);
    var functoids = await catalog.GetFunctoidCatalogDictionaryAsync(ct);
    var md = MappingSpecExporter.ExportMarkdown(mapping, types, functoids);
    var safeName = SanitizeFileName(mapping.Name) + ".spec.md";

    return Results.File(Encoding.UTF8.GetBytes(md), "text/markdown; charset=utf-8", safeName);
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/mappings/{id:guid}/html", async (Guid id, bool? download, CatalogService catalog, CancellationToken ct) =>
{
    var mapping = await catalog.GetMappingByIdAsync(id, ct);
    if (mapping is null) return Results.NotFound();

    var types = await catalog.GetTypeCatalogDictionaryAsync(ct);
    var functoids = await catalog.GetFunctoidCatalogDictionaryAsync(ct);
    var html = MappingSpecExporter.ExportHtml(mapping, types, functoids);

    if (download == true)
    {
        var safeName = SanitizeFileName(mapping.Name) + ".spec.html";
        return Results.File(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", safeName);
    }

    return Results.Content(html, "text/html; charset=utf-8");
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/bundle", async (CatalogService catalog, CancellationToken ct) =>
{
    var bundle = await catalog.ExportBundleAsync(ct);
    var json = JsonSerializer.Serialize(bundle, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    });
    return Results.File(
        Encoding.UTF8.GetBytes(json),
        "application/json; charset=utf-8",
        $"mapdoc-catalog-{DateTime.UtcNow:yyyyMMdd-HHmm}.mapdoc.json");
}).RequireAuthorization(AuthPolicies.AppAccess);

const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

app.MapGet("/api/export/mappings/{id:guid}/xlsx", async (Guid id, CatalogService catalog, CancellationToken ct) =>
{
    var mapping = await catalog.GetMappingByIdAsync(id, ct);
    if (mapping is null) return Results.NotFound();

    var types = await catalog.GetTypeCatalogDictionaryAsync(ct);
    var functoids = await catalog.GetFunctoidCatalogDictionaryAsync(ct);
    var bytes = ExcelCatalogExporter.ExportMapping(mapping, types, functoids);
    var safeName = SanitizeFileName(mapping.Name) + ".xlsx";

    return Results.File(bytes, XlsxContentType, safeName);
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/types/{id:guid}/xlsx", async (Guid id, CatalogService catalog, CancellationToken ct) =>
{
    var type = await catalog.GetTypeByIdAsync(id, ct);
    if (type is null) return Results.NotFound();

    var types = await catalog.GetTypeCatalogDictionaryAsync(ct);
    var bytes = ExcelCatalogExporter.ExportTypes([type], types, $"Type: {type.QualifiedName}");
    var safeName = SanitizeFileName(type.Name) + ".xlsx";

    return Results.File(bytes, XlsxContentType, safeName);
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/types/xlsx", async (string? ns, CatalogService catalog, CancellationToken ct) =>
{
    var allTypes = await catalog.GetTypesAsync(ct);
    var fullDict = allTypes.ToDictionary(t => t.Id);
    var selected = string.IsNullOrWhiteSpace(ns)
        ? allTypes
        : allTypes.Where(t => string.Equals(t.Namespace, ns.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

    var scope = string.IsNullOrWhiteSpace(ns) ? "All Types & Enums" : $"Namespace: {ns.Trim()}";
    var fileLabel = string.IsNullOrWhiteSpace(ns) ? "mapdoc-types" : $"mapdoc-types-{SanitizeFileName(ns.Trim())}";
    var bytes = ExcelCatalogExporter.ExportTypes(selected, fullDict, scope);

    return Results.File(bytes, XlsxContentType, $"{fileLabel}-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/catalog/xlsx", async (CatalogService catalog, CancellationToken ct) =>
{
    var bundle = await catalog.ExportBundleAsync(ct);
    var functoids = await catalog.GetFunctoidCatalogDictionaryAsync(ct);
    var bytes = ExcelCatalogExporter.ExportCatalog(bundle, functoids);

    return Results.File(bytes, XlsxContentType, $"mapdoc-catalog-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/api/export/template/xlsx", () =>
{
    var bytes = ExcelCatalogExporter.GenerateBlankTemplate();
    return Results.File(bytes, XlsxContentType, "mapdoc-import-template.xlsx");
}).RequireAuthorization(AuthPolicies.AppAccess);

app.MapGet("/health", () => Results.Ok(new { status = "healthy" })).AllowAnonymous();

var razorComponents = app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

if (startupAuthOptions.GetProviderKind() != AuthProviderKind.None)
{
    razorComponents.RequireAuthorization(AuthPolicies.AuthenticatedOnly);
}

app.Run();

static bool IsSafeLocalUrl(string? url) =>
    !string.IsNullOrWhiteSpace(url) &&
    url.StartsWith('/') &&
    !url.StartsWith("//", StringComparison.Ordinal) &&
    !url.StartsWith("/\\", StringComparison.Ordinal);

static string SanitizeFileName(string name)
{
    var invalid = Path.GetInvalidFileNameChars();
    var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    return string.IsNullOrWhiteSpace(cleaned) ? "mapping" : cleaned;
}
