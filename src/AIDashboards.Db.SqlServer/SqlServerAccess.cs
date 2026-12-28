using Microsoft.Data.SqlClient;

namespace AIDashboards.Db.SqlServer;

public static class SqlServerAccess
{
    // Anything that is not one of these counts as more than reading, including permissions added by
    // future versions of SQL Server.
    private const string ReadOnly = """
        (p.permission_name IN (N'SELECT', N'CONNECT', N'CONNECT SQL') OR p.permission_name LIKE N'VIEW %')
        """;

    // Permission names and object names can have different collations, so each branch is forced to one.
    // Ordered with the widest rights first.
    private const string Sql = $"""
        SELECT TOP (20) reason FROM (
            SELECT CAST(N'It is a server administrator.' AS nvarchar(400)) COLLATE DATABASE_DEFAULT AS reason WHERE IS_SRVROLEMEMBER(N'sysadmin') = 1
            UNION SELECT CAST(N'Server: ' + p.permission_name AS nvarchar(400)) COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, N'SERVER') p WHERE NOT {ReadOnly}
            UNION SELECT CAST(N'Database: ' + p.permission_name AS nvarchar(400)) COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, N'DATABASE') p WHERE NOT {ReadOnly}
            UNION SELECT CAST(N'Schema ' + s.name + N': ' + p.permission_name AS nvarchar(400)) COLLATE DATABASE_DEFAULT
                FROM sys.schemas s CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.name), N'SCHEMA') p WHERE NOT {ReadOnly}
            UNION SELECT CAST(s.name + N'.' + o.name + N': ' + p.permission_name AS nvarchar(400)) COLLATE DATABASE_DEFAULT
                FROM sys.objects o
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), N'OBJECT') p
                WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','P','PC','FN','IF','TF','FS','FT','AF','SN') AND NOT {ReadOnly}
            UNION SELECT CAST(N'It can act as user ' + u.name AS nvarchar(400)) COLLATE DATABASE_DEFAULT
                FROM sys.database_principals u CROSS APPLY sys.fn_my_permissions(QUOTENAME(u.name), N'USER') p
                WHERE u.type IN ('S','U','G') AND u.name <> USER_NAME() AND p.permission_name IN (N'IMPERSONATE', N'CONTROL')
        ) found
        ORDER BY CASE WHEN reason LIKE N'It is a server%' THEN 0 WHEN reason LIKE N'Server:%' THEN 1
                      WHEN reason LIKE N'Database:%' THEN 2 ELSE 3 END, reason;
        """;

    /// <summary>Asks SQL Server what the login is allowed to do. Never tries to write.</summary>
    public static async Task<WriteCheckResult> CheckAsync(SqlServerProvider provider, CancellationToken cancel = default)
    {
        // A failure to connect is the caller's problem; only a failed check is treated as "can write".
        await using var connection = await provider.OpenAsync(cancel);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Sql;
            command.CommandTimeout = 30;
            var reasons = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel)) reasons.Add(reader.GetString(0));
            return new WriteCheckResult(reasons);
        }
        catch (SqlException)
        {
            return new WriteCheckResult([WriteCheckResult.Unchecked]);
        }
    }

    public const string PasswordPlaceholder = ReaderScripts.PasswordPlaceholder;

    /// <summary>A script for a database administrator. The app never runs it.</summary>
    public static string ReaderScript(string database, string login = "aidash_reader")
    {
        var db = Bracket(string.IsNullOrWhiteSpace(database) ? "YourDatabase" : database);
        var user = Bracket(login);
        return $"""
            USE [master];
            CREATE LOGIN {user} WITH PASSWORD = '{PasswordPlaceholder}';
            GO
            USE {db};
            CREATE USER {user} FOR LOGIN {user};
            GRANT SELECT TO {user};
            DENY INSERT, UPDATE, DELETE TO {user};
            """;

        static string Bracket(string name) =>
            "[" + ReaderScripts.OneLine(name).Replace("]", "]]") + "]";
    }
}
