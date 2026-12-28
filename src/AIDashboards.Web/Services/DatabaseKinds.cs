using AIDashboards.Db;
using AIDashboards.Db.MySql;
using AIDashboards.Db.Postgres;
using AIDashboards.Db.SqlServer;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace AIDashboards.Web.Services;

/// <summary>A kind of database server the app can connect to.</summary>
public sealed record DatabaseKind(
    string Id, string Name, int DefaultPort, string ServerHelp, string UserHelp, string ScriptTool,
    Func<ServerSettings, string, IServerProvider> Open, Func<string, string> ReaderScript);

public static class DatabaseKinds
{
    public static readonly IReadOnlyList<DatabaseKind> All =
    [
        new("sqlserver", "SQL Server", 1433, @"For example SERVER01 or (localdb)\MSSQLLocalDB",
            "Leave empty to use the Windows account this app runs as", "SQL Server Management Studio",
            (settings, _) => new SqlServerProvider(settings), database => SqlServerAccess.ReaderScript(database)),
        new("postgres", "PostgreSQL", 5432, "For example db.example.local", "", "psql or pgAdmin, connected to your database",
            (settings, zone) => new PostgresProvider(settings, zone), database => PostgresProvider.ReaderScript(database)),
        new("mysql", "MySQL or MariaDB", 3306, "For example db.example.local", "", "the mysql or mariadb client, or MySQL Workbench",
            (settings, zone) => new MySqlProvider(settings, zone), database => MySqlProvider.ReaderScript(database)),
    ];

    public static DatabaseKind Get(string id) =>
        All.FirstOrDefault(k => k.Id == id) ?? throw new NotSupportedException("This database type is not supported.");

    /// <summary>A message that is safe to show, whichever driver failed.</summary>
    public static string Describe(Exception error) => error switch
    {
        SqlException => SqlServerProvider.Describe(error),
        NpgsqlException => PostgresProvider.Describe(error),
        MySqlException => MySqlProvider.Describe(error),
        TimeoutException => error.Message,
        _ => "Could not connect.",
    };
}
