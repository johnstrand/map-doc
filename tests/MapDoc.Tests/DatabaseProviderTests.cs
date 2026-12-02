using System.Reflection;
using MapDoc.Data;
using MapDoc.Migrations.MySql;
using MapDoc.Migrations.PostgreSql;
using MapDoc.Migrations.Sqlite;
using MapDoc.Migrations.SqlServer;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MapDoc.Tests;

public class DatabaseProviderTests
{
    [Theory]
    [InlineData(null, DatabaseProviderKind.SqlServer)]
    [InlineData("", DatabaseProviderKind.SqlServer)]
    [InlineData("   ", DatabaseProviderKind.SqlServer)]
    [InlineData("SqlServer", DatabaseProviderKind.SqlServer)]
    [InlineData("MSSQL", DatabaseProviderKind.SqlServer)]
    [InlineData("sql", DatabaseProviderKind.SqlServer)]
    [InlineData("PostgreSql", DatabaseProviderKind.PostgreSql)]
    [InlineData("postgres", DatabaseProviderKind.PostgreSql)]
    [InlineData("Npgsql", DatabaseProviderKind.PostgreSql)]
    [InlineData("MySql", DatabaseProviderKind.MySql)]
    [InlineData("MariaDB", DatabaseProviderKind.MySql)]
    [InlineData("Sqlite", DatabaseProviderKind.Sqlite)]
    [InlineData("sqlite3", DatabaseProviderKind.Sqlite)]
    public void Parse_ResolvesSupportedProvidersAndDefaultsToSqlServer(string? raw, DatabaseProviderKind expected)
    {
        Assert.Equal(expected, DatabaseProvider.Parse(raw));
    }

    [Fact]
    public void Parse_ThrowsOnUnsupportedProvider()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => DatabaseProvider.Parse("OracleDb"));
        Assert.Contains("Unsupported database provider", ex.Message);
    }

    [Fact]
    public void ResolveConnectionString_UsesProviderSpecificOrDefaultConnection()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["DefaultConnection"] = "default-conn",
            ["PostgreSql"] = "pg-specific"
        };

        string? Lookup(string k) => values.GetValueOrDefault(k);

        Assert.Equal("default-conn", DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.SqlServer, Lookup));
        Assert.Equal("pg-specific", DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.PostgreSql, Lookup));
        Assert.Equal("default-conn", DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.MySql, Lookup));
        Assert.Equal("default-conn", DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.Sqlite, Lookup));
    }

    [Fact]
    public void ResolveConnectionString_ThrowsWhenMissingAtRuntime_AndProvidesDesignTimeFallback()
    {
        static string? EmptyLookup(string _) => null;

        Assert.Throws<InvalidOperationException>(() =>
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.SqlServer, EmptyLookup, isDesignTime: false));
        Assert.Throws<InvalidOperationException>(() =>
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.PostgreSql, EmptyLookup, isDesignTime: false));
        Assert.Throws<InvalidOperationException>(() =>
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.MySql, EmptyLookup, isDesignTime: false));

        Assert.False(string.IsNullOrWhiteSpace(
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.SqlServer, EmptyLookup, isDesignTime: true)));
        Assert.False(string.IsNullOrWhiteSpace(
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.PostgreSql, EmptyLookup, isDesignTime: true)));
        Assert.False(string.IsNullOrWhiteSpace(
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.MySql, EmptyLookup, isDesignTime: true)));

        Assert.Equal("Data Source=mapdoc.db",
            DatabaseProvider.ResolveConnectionString(DatabaseProviderKind.Sqlite, EmptyLookup, isDesignTime: false));
    }

    [Theory]
    [InlineData(typeof(SqliteMigrationsMarker))]
    [InlineData(typeof(SqlServerMigrationsMarker))]
    [InlineData(typeof(PostgreSqlMigrationsMarker))]
    [InlineData(typeof(MySqlMigrationsMarker))]
    public void AllMigrationAssemblies_ContainCompiledMigrations(Type markerType)
    {
        var migrationTypes = markerType.Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t))
            .ToList();

        Assert.NotEmpty(migrationTypes);
    }
}
