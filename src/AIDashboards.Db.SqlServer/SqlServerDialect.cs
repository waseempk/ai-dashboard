namespace AIDashboards.Db.SqlServer;

public sealed class SqlServerDialect : ISqlDialect
{
    public string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    public string Amount(string expression) => $"ROUND({expression}, 4)";

    // AVG of an int column returns an int in SQL Server, which would silently cut the decimals.
    public string Average(string expression) => $"AVG(CAST({expression} AS decimal(38, 6)))";

    public string Bucket(string expression, string bucket, int financialYearStartMonth)
    {
        var start = financialYearStartMonth;
        var year = $"(YEAR({expression}) * 12 + MONTH({expression}) - {start}) / 12";
        return bucket switch
        {
            "day" => $"CONVERT(varchar(10), {expression}, 23)",
            // Day 0 is 1 January 1900, a Monday. This does not depend on the server's DATEFIRST setting.
            "week" => $"CONVERT(varchar(10), DATEADD(day, DATEDIFF(day, 0, {expression}) / 7 * 7, 0), 23)",
            "month" => $"CONVERT(varchar(7), {expression}, 23)",
            "year" => $"CONVERT(varchar(4), {year})",
            "quarter" => $"CONCAT({year}, '-Q', ((MONTH({expression}) + 12 - {start}) % 12) / 3 + 1)",
            _ => throw new InvalidOperationException($"Unknown grouping '{bucket}'."),
        };
    }

    public string LimitPrefix(int rows) => $"TOP ({rows})";

    public string LimitSuffix(int rows) => "";

    public void Verify(CompiledQuery compiled) => ScriptDomGuard.Check(compiled);
}
