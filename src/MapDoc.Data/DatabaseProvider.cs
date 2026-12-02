namespace MapDoc.Data;

/// <summary>
/// Supported EF Core relational database providers for MapDoc.
/// </summary>
public enum DatabaseProviderKind
{
    SqlServer,
    PostgreSql,
    MySql,
    Sqlite
}

/// <summary>
/// Resolves database provider selection and connection strings from configuration.
/// </summary>
public static class DatabaseProvider
{
    /// <summary>
    /// Parses a provider name (defaulting to <see cref="DatabaseProviderKind.SqlServer"/> when omitted).
    /// </summary>
    public static DatabaseProviderKind Parse(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return DatabaseProviderKind.SqlServer;
        }

        return provider.Trim().ToLowerInvariant() switch
        {
            "sqlserver" or "mssql" or "sql" => DatabaseProviderKind.SqlServer,
            "postgresql" or "postgres" or "npgsql" or "pgsql" => DatabaseProviderKind.PostgreSql,
            "mysql" or "mariadb" => DatabaseProviderKind.MySql,
            "sqlite" or "sqlite3" => DatabaseProviderKind.Sqlite,
            _ => throw new InvalidOperationException(
                $"Unsupported database provider '{provider}'. Supported values: SqlServer (or MSSQL), PostgreSql (or Postgres), MySql, Sqlite.")
        };
    }

    /// <summary>
    /// Resolves the connection string for <paramref name="provider"/>, falling back to <c>DefaultConnection</c>
    /// (and safe placeholders when running under EF design-time tooling).
    /// </summary>
    public static string ResolveConnectionString(
        DatabaseProviderKind provider,
        Func<string, string?> getConnectionString,
        bool isDesignTime = false)
    {
        string? FirstNonEmpty(params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = getConnectionString(key);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
            return null;
        }

        return provider switch
        {
            DatabaseProviderKind.SqlServer => FirstNonEmpty("SqlServer", "MsSql", "DefaultConnection")
                ?? (isDesignTime
                    ? "Server=localhost;Database=MapDocDb;Trusted_Connection=True;TrustServerCertificate=True;"
                    : throw new InvalidOperationException(
                        "A SQL Server connection string is required when Database:Provider is SqlServer/MSSQL. Set ConnectionStrings__DefaultConnection or ConnectionStrings__SqlServer.")),

            DatabaseProviderKind.PostgreSql => FirstNonEmpty("PostgreSql", "Postgres", "Npgsql", "DefaultConnection")
                ?? (isDesignTime
                    ? "Host=localhost;Database=mapdoc;Username=postgres;Password=postgres"
                    : throw new InvalidOperationException(
                        "A PostgreSQL connection string is required when Database:Provider is PostgreSql. Set ConnectionStrings__DefaultConnection or ConnectionStrings__PostgreSql.")),

            DatabaseProviderKind.MySql => FirstNonEmpty("MySql", "MariaDb", "DefaultConnection")
                ?? (isDesignTime
                    ? "Server=localhost;Database=mapdoc;Uid=root;Pwd=root;"
                    : throw new InvalidOperationException(
                        "A MySQL connection string is required when Database:Provider is MySql. Set ConnectionStrings__DefaultConnection or ConnectionStrings__MySql.")),

            DatabaseProviderKind.Sqlite => FirstNonEmpty("Sqlite", "DefaultConnection") ?? "Data Source=mapdoc.db",

            _ => throw new InvalidOperationException($"Unsupported database provider '{provider}'.")
        };
    }
}
