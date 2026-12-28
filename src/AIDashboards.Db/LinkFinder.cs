using System.Text.RegularExpressions;

namespace AIDashboards.Db;

public sealed record LinkCandidate(TableDetail From, string Column, TableDetail To, string Key);

/// <summary>Guesses links the database does not declare. Each guess is tested against data before it is kept.</summary>
public static partial class LinkFinder
{
    [GeneratedRegex("(?<name>.+?)(_?(?i:id|no|code|key))$")]
    private static partial Regex Suffix();

    public static IEnumerable<LinkCandidate> Candidates(IReadOnlyList<TableDetail> sources, IReadOnlyList<TableDetail> targets,
        IReadOnlyList<ForeignKey> declared)
    {
        var known = declared.Select(f => (f.FromTable, f.FromColumn)).ToHashSet();
        var keyed = targets.Where(t => t.Key is not null)
            .Select(t => (Table: t, Key: t.Key!, Stem: Stem(t.ObjectName))).ToList();

        foreach (var from in sources)
            foreach (var column in from.Columns)
            {
                if (known.Contains((from.Name, column.Name)) || column == from.Key) continue;

                // A column named exactly like another table's key, such as CustomerId.
                var matches = keyed.Where(t => t.Table != from && Same(t.Key, column) &&
                    t.Key.Name.Length > 3 && Plain(t.Key.Name) == Plain(column.Name)).ToList();

                if (matches.Count == 0 && Suffix().Match(column.Name) is { Success: true } match)
                {
                    var name = Plain(match.Groups["name"].Value);
                    matches = keyed.Where(t => t.Table != from && Same(t.Key, column) && t.Stem == name).ToList();
                    // Short forms such as cust_id, only when exactly one table fits.
                    if (matches.Count == 0 && name.Length >= 4)
                    {
                        matches = keyed.Where(t => t.Table != from && Same(t.Key, column) && t.Stem.StartsWith(name, StringComparison.Ordinal)).ToList();
                        if (matches.Count > 1) matches = [];
                    }
                }

                // Two equally good targets are a guess too many.
                if (matches.Count == 1) yield return new LinkCandidate(from, column.Name, matches[0].Table, matches[0].Key.Name);
            }
    }

    private static bool Same(ColumnDetail key, ColumnDetail column) =>
        key.Kind == column.Kind && IsWhole(key.Type) == IsWhole(column.Type);

    private static bool IsWhole(string type) => type is "tinyint" or "smallint" or "int" or "bigint";

    private static string Plain(string name) => name.Replace("_", "").ToLowerInvariant();

    /// <summary>"tbl_Customers" and "Categories" become "customer" and "category".</summary>
    private static string Stem(string table)
    {
        var name = Plain(table);
        if (name.StartsWith("tbl", StringComparison.Ordinal) && name.Length > 3) name = name[3..];
        if (name.EndsWith("ies", StringComparison.Ordinal)) return name[..^3] + "y";
        if (name.EndsWith("sses", StringComparison.Ordinal) || name.EndsWith("xes", StringComparison.Ordinal)) return name[..^2];
        return name.EndsWith('s') && !name.EndsWith("ss", StringComparison.Ordinal) ? name[..^1] : name;
    }
}
