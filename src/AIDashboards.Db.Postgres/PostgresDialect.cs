namespace AIDashboards.Db.Postgres;

public sealed class PostgresDialect : ISqlDialect
{
    public string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public string Parameter(int index) => $"${index + 1}";

    public string Amount(string expression) => $"ROUND(CAST({expression} AS numeric), 4)";

    public string Summable(string expression) => $"CAST({expression} AS numeric)";

    public string Average(string expression) => $"AVG(CAST({expression} AS numeric))";

    public string Bucket(string expression, string bucket, int financialYearStartMonth)
    {
        var start = financialYearStartMonth;
        var month = $"CAST(EXTRACT(MONTH FROM {expression}) AS integer)";
        var year = $"(CAST(EXTRACT(YEAR FROM {expression}) AS integer) * 12 + {month} - {start}) / 12";
        return bucket switch
        {
            "day" => $"to_char({expression}, 'YYYY-MM-DD')",
            // date_trunc starts a week on Monday.
            "week" => $"to_char(date_trunc('week', {expression}), 'YYYY-MM-DD')",
            "month" => $"to_char({expression}, 'YYYY-MM')",
            "year" => $"CAST({year} AS text)",
            "quarter" => $"CONCAT({year}, '-Q', (({month} + 12 - {start}) % 12) / 3 + 1)",
            _ => throw new InvalidOperationException($"Unknown grouping '{bucket}'."),
        };
    }

    public string LimitPrefix(int rows) => "";

    public string LimitSuffix(int rows) => $"LIMIT {rows}";

    public void Verify(CompiledQuery compiled) => PostgresGuard.Check(compiled);
}
