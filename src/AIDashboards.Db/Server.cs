namespace AIDashboards.Db;

/// <summary>Built from separate fields, so typed text can never add connection settings.</summary>
public sealed record ServerSettings(
    string Server, string Database, string? User = null, string? Password = null,
    bool TrustServerCertificate = false, int? Port = null)
{
    /// <summary>Traffic to this computer does not cross a network, so a server without TLS is accepted.</summary>
    public bool IsLocal => Server.ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1";

    // The default record text would include the password.
    public override string ToString() => "Database server settings";
}

/// <summary>What a login may do beyond reading. An empty list means it can only read.</summary>
public sealed record WriteCheckResult(IReadOnlyList<string> Reasons)
{
    public const string Administrator = "It is a server administrator.";

    /// <summary>A check lists no more reasons than this.</summary>
    public const int MaximumReasons = 20;

    public const string Unchecked = "The permissions could not be checked, so assume it can write.";

    public bool CanWrite => Reasons.Count > 0;

    public bool IsAdministrator => Reasons.Contains(Administrator);

    /// <summary>
    /// SQL Server only. True for the common login made with the built-in reader roles: a role owns the schema of
    /// the same name, so its members can create objects there, but cannot change any table.
    /// </summary>
    public bool OnlyBuiltInRoleSchemas => CanWrite && Reasons.Count < MaximumReasons && Reasons.All(reason =>
        reason.StartsWith("Schema db_datareader:", StringComparison.Ordinal) ||
        reason.StartsWith("Schema db_denydatawriter:", StringComparison.Ordinal));
}

/// <summary>A database on a server, as opposed to the SQLite sample file.</summary>
public interface IServerProvider : IAnalysisProvider
{
    /// <summary>Asks the server what the login is allowed to do. Never tries to write.</summary>
    Task<WriteCheckResult> CheckWriteAsync(CancellationToken cancel = default);
}

/// <summary>Placeholder in the read-only login scripts.</summary>
public static class ReaderScripts
{
    public const string PasswordPlaceholder = "<strong password>";

    /// <summary>Line breaks are removed so a name cannot start a new statement or batch.</summary>
    public static string OneLine(string name) => name.Replace("\r", "").Replace("\n", "");
}
