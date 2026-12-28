namespace AIDashboards.Db;

/// <summary>What differs between databases.</summary>
public interface ISqlDialect
{
    string Quote(string identifier);
    /// <summary>The placeholder for the value with this index, counted from zero.</summary>
    string Parameter(int index) => $"@p{index}";
    /// <summary>Rounds a calculated amount, for engines that store money as floating point.</summary>
    string Amount(string expression);
    string Average(string expression);
    /// <summary>A column about to be added up, for engines with a money type that does not mix with numbers.</summary>
    string Summable(string expression) => expression;
    /// <summary>A text label for the group. A week is labelled with its Monday on every database.</summary>
    string Bucket(string expression, string bucket, int financialYearStartMonth);
    /// <summary>Row limit written straight after SELECT, or empty.</summary>
    string LimitPrefix(int rows);
    /// <summary>Row limit written at the end, or empty.</summary>
    string LimitSuffix(int rows);
    /// <summary>Parses the statement and throws <see cref="QueryRejectedException"/> unless it is allowed.</summary>
    void Verify(CompiledQuery compiled);
}
