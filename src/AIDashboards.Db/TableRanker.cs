using System.Text.RegularExpressions;
using AIDashboards.Core;

namespace AIDashboards.Db;

/// <summary><see cref="Unknown"/> neither adds nor takes away.</summary>
public enum TableUse { Unknown, Recent, ThisYear, Old }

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
    [
        "invoice", "order", "ship", "deliver", "stock", "inventory", "customer", "client", "product", "item", "payment",
        // German, French, Spanish and Italian.
        "rechnung", "auftrag", "bestellung", "lieferung", "kunde", "artikel", "zahlung", "facture", "commande", "livraison", "produit", "paiement",
        "factura", "pedido", "entrega", "producto", "pago", "fattura", "ordine", "consegna", "prodotto", "pagamento",
    ];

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

    /// <summary>
    /// How much each table is in use, from the newest date found in some of them. The dates are compared with each
    /// other and not with today, so a copy of last year's database is ranked like the original.
    /// </summary>
    /// <param name="newest">Tables whose use cannot be told are not in it.</param>
    /// <param name="links">From one table to another.</param>
    public static Dictionary<string, TableUse> Use(IReadOnlyDictionary<string, DateOnly> newest, IReadOnlySet<(string From, string To)> links)
    {
        if (newest.Count == 0) return [];
        // One or two tables can go on by themselves in a database that is no longer used.
        var now = newest.Values.OrderDescending().ElementAt(newest.Count > 5 ? 2 : 0);
        var use = newest.ToDictionary(n => n.Key, n =>
            n.Value >= now.AddMonths(-3) ? TableUse.Recent : n.Value >= now.AddYears(-1) ? TableUse.ThisYear :
            n.Value >= now.AddYears(-2) ? TableUse.Unknown : TableUse.Old);

        // Customers added years ago are in use when this week's orders point to them.
        var pointing = links.ToLookup(l => l.To, l => use.GetValueOrDefault(l.From));
        foreach (var table in use.Where(u => u.Value == TableUse.Old).Select(u => u.Key).ToList())
            if (pointing[table].Any(u => u is TableUse.Recent or TableUse.ThisYear) || pointing[table].Count(u => u == TableUse.Unknown) > 1)
                use[table] = TableUse.Unknown;
        return use;
    }

    /// <summary>A clear name only adds points, so a table with an unclear one is not dropped for it.</summary>
    /// <param name="pointedToBy">How many tables point to it.</param>
    /// <param name="pointsTo">How many tables it points to.</param>
    public static int Score(TableDetail table, int pointedToBy, int pointsTo, TableUse use = TableUse.Unknown)
    {
        var score = Math.Min(pointedToBy, 6) * 3 + Math.Min(pointsTo, 3) * 2;
        // A header: it has lines or payments, and belongs to somebody.
        if (pointedToBy > 0 && pointsTo > 0) score += 3;
        score += use switch { TableUse.Recent => 8, TableUse.ThisYear => 4, TableUse.Old => -8, _ => 0 };
        if (table.Columns.Any(c => c.Kind == ColumnKind.Date)) score += 4;
        score += table.Rows switch { null => 1, < 10 => 0, <= 10_000_000 => 3, _ => 1 };
        if (table.Columns.Any(c => c.Kind == ColumnKind.Number && !c.IsKey)) score += 1;
        if (use != TableUse.Old && BusinessWords.Any(w => table.ObjectName.Contains(w, StringComparison.OrdinalIgnoreCase))) score += 5;
        return score;
    }
}
