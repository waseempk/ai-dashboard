using System.Text.RegularExpressions;
using AIDashboards.Core;

namespace AIDashboards.Db;

/// <summary>Decides which tables are worth studying, from metadata only.</summary>
public static partial class TableRanker
{
    public const int MaximumChosen = 60;

    [GeneratedRegex(@"(?i)(_bak|_backup|_old|_copy|_archive|_\d{6,8})$|(?i:^(bak|backup|copy)_)")]
    private static partial Regex Backup();

    [GeneratedRegex(@"(?i:^(tmp|temp|stg|staging)_|_(tmp|temp|staging)$)")]
    private static partial Regex Temporary();

    // "ErrorLog" and "audit_log" are logs; "Catalog" is not.
    [GeneratedRegex(@"(Log|Logs)$|(?i:(^|_)(log|logs|audit)($|_))")]
    private static partial Regex Log();

    private static readonly string[] BusinessWords =
        ["invoice", "order", "ship", "deliver", "stock", "inventory", "customer", "client", "product", "item", "payment"];

    public static string? WhyLeftOut(TableDetail table)
    {
        if (table.ObjectName.StartsWith("sys", StringComparison.OrdinalIgnoreCase) && table.ObjectName.Contains("diagram", StringComparison.OrdinalIgnoreCase))
            return "System table";
        if (table.Rows == 0) return "Empty";
        if (Backup().IsMatch(table.ObjectName)) return "Looks like a backup or copy";
        if (Temporary().IsMatch(table.ObjectName)) return "Looks temporary";
        if (Log().IsMatch(table.ObjectName)) return "Looks like a log";
        return null;
    }

    /// <summary>Names only add points, so a table with an unclear name is not dropped for it.</summary>
    public static int Score(TableDetail table, int links)
    {
        var score = Math.Min(links, 6) * 3;
        if (table.Columns.Any(c => c.Kind == ColumnKind.Date)) score += 4;
        score += table.Rows switch { null => 1, < 10 => 0, <= 10_000_000 => 3, _ => 1 };
        if (table.Columns.Any(c => c.Kind == ColumnKind.Number && !c.IsKey)) score += 1;
        if (BusinessWords.Any(w => table.ObjectName.Contains(w, StringComparison.OrdinalIgnoreCase))) score += 5;
        return score;
    }
}
