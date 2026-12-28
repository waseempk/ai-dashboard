using System.Text.Json;
using AIDashboards.Db;

namespace AIDashboards.Ai;

/// <summary>
/// What the AI is told about the database, and how its ids map back to real names.
/// Names, types, keys and links only: no rows, counts or dates. Values appear only when the owner allowed it,
/// and then only the few names a status or type column holds.
/// </summary>
public sealed class SchemaPayload
{
    private readonly Dictionary<string, TableDetail> _tables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TableDetail Table, ColumnDetail Column)> _columns = new(StringComparer.Ordinal);

    private readonly IReadOnlyDictionary<(string, string), List<ValueOption>> _values;

    public string Json { get; }

    /// <summary>The values that were sent for a column, or null.</summary>
    public List<ValueOption>? Values(string table, string column) => _values.GetValueOrDefault((table, column));

    /// <summary>Whether this payload already holds the value, which it does only with the owner's permission.</summary>
    /// <param name="column">The table and column, as an answer is remembered: "Orders.Status".</param>
    public bool Holds(string column, string value) =>
        _columns.Values.Any(c => $"{c.Table.Name}.{c.Column.Name}" == column &&
                                 Values(c.Table.Name, c.Column.Name) is { } held && held.Any(v => v.Value == value));

    public SchemaPayload(DatabaseStructure structure, IEnumerable<string> chosen, IEnumerable<Link> links,
        IReadOnlyDictionary<(string, string), List<ValueOption>>? values = null)
    {
        _values = values ?? new Dictionary<(string, string), List<ValueOption>>();
        var names = chosen.ToHashSet(StringComparer.Ordinal);
        var columnIds = new Dictionary<(string, string), string>();
        var tables = new List<object>();
        foreach (var table in structure.Tables.Where(t => names.Contains(t.Name)).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var id = $"t{_tables.Count + 1}";
            _tables[id] = table;
            var columns = new List<object>();
            foreach (var column in table.Columns)
            {
                var columnId = $"c{_columns.Count + 1}";
                _columns[columnId] = (table, column);
                columnIds[(table.Name, column.Name)] = columnId;
                var entry = new Dictionary<string, object> { ["id"] = columnId, ["name"] = column.Name, ["type"] = column.Type };
                if (column.IsKey) entry["pk"] = true;
                if (Values(table.Name, column.Name) is { } held)
                    entry["values"] = held.Select(v => v.Label is null
                        ? (object)new { value = v.Value }
                        : new { value = v.Value, means = v.Label }).ToList();
                columns.Add(entry);
            }
            tables.Add(new { id, name = table.Schema is null ? table.ObjectName : $"{table.Schema}.{table.ObjectName}", columns });
        }

        var joins = links
            .Where(l => columnIds.ContainsKey((l.FromTable, l.FromColumn)) && columnIds.ContainsKey((l.ToTable, l.ToColumn)))
            .Select(l => new { from = columnIds[(l.FromTable, l.FromColumn)], to = columnIds[(l.ToTable, l.ToColumn)], inferred = l.Doubtful })
            .ToList();

        Json = JsonSerializer.Serialize(new { tables, links = joins });
    }

    public TableDetail? Table(string id) => _tables.GetValueOrDefault(id);

    public (TableDetail Table, ColumnDetail Column)? Column(string id) => _columns.TryGetValue(id, out var found) ? found : null;
}
