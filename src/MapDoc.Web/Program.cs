using System.Text;
using System.Text.Json;
using MapDoc.Core.ImportExport;
using MapDoc.Data;
using MapDoc.Data.Seeding;
using MapDoc.Data.Services;
using MapDoc.Migrations.MySql;
using MapDoc.Migrations.PostgreSql;
using MapDoc.Migrations.Sqlite;
using MapDoc.Migrations.SqlServer;
using MapDoc.Web.Components;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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

app.MapStaticAssets();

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
});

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
});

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
});

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

static string SanitizeFileName(string name)
{
    var invalid = Path.GetInvalidFileNameChars();
    var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    return string.IsNullOrWhiteSpace(cleaned) ? "mapping" : cleaned;
}
