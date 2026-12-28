using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIDashboards.Core;

/// <summary>
/// Checks a definition against the live catalog. Nothing is compiled unless this returns no errors,
/// so a removed or renamed column shows up here and the card is marked "Needs fix".
/// </summary>
public static partial class CardValidator
{
    public const int MaximumSteps = 3;
    private static readonly HashSet<string> Functions = ["count", "countDistinct", "sum", "avg", "min", "max"];
    private static readonly HashSet<string> Buckets = ["day", "week", "month", "quarter", "year"];
    private static readonly HashSet<string> DateTokens = ["today", "startOfMonth", "startOfFinancialYear"];

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,30}$")]
    private static partial Regex Identifier();

    public static List<string> Validate(CardDefinition card, SchemaCatalog catalog)
    {
        var errors = new List<string>();
        if (card.Version != 1) errors.Add($"Unsupported card version {card.Version}.");

        var source = catalog.Table(card.Source);
        if (source is null)
        {
            errors.Add($"The table '{card.Source}' is gone.");
            return errors;
        }

        // Field name -> kind, for everything a filter or measure may refer to.
        var fields = source.Columns.ToDictionary(c => c.Name, c => c.Kind, StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "s", "b" };

        void CheckName(string name)
        {
            if (!Identifier().IsMatch(name)) errors.Add($"'{name}' is not a valid name.");
            else if (!names.Add(name)) errors.Add($"The name '{name}' is used twice.");
        }

        // How many links each lookup is from the source.
        var depth = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var lookup in card.Lookups)
        {
            CheckName(lookup.Name);
            var target = catalog.Table(lookup.Table);
            if (target is null) { errors.Add($"The table '{lookup.Table}' is gone."); continue; }
            if (lookup.On.Length != 2) { errors.Add($"Link '{lookup.Name}' needs two columns."); continue; }
            // A link starts at the source, or continues from a lookup listed before this one.
            var dot = lookup.On[0].IndexOf('.');
            var previous = dot < 0 ? null : card.Lookups.FirstOrDefault(l => l.Name == lookup.On[0][..dot]);
            if (dot < 0)
            {
                if (source.Column(lookup.On[0]) is null) errors.Add(Missing(source.Name, lookup.On[0]));
                depth[lookup.Name] = 1;
            }
            else if (previous is null || !depth.TryGetValue(previous.Name, out var before))
                errors.Add($"Link '{lookup.Name}' must continue from a link listed before it.");
            else
            {
                if (before >= MaximumSteps) errors.Add($"Link '{lookup.Name}' is more than {MaximumSteps} steps away.");
                if (catalog.Table(previous.Table) is { } from && from.Column(lookup.On[0][(dot + 1)..]) is null)
                    errors.Add(Missing(from.Name, lookup.On[0][(dot + 1)..]));
                depth[lookup.Name] = before + 1;
            }
            var key = target.Column(lookup.On[1]);
            if (key is null) errors.Add(Missing(target.Name, lookup.On[1]));
            // Joining to a non-unique column would repeat rows and inflate totals.
            else if (!key.IsUnique) errors.Add($"'{target.Name}.{key.Name}' is not unique, so it cannot be used as a link.");
            foreach (var column in target.Columns) fields[$"{lookup.Name}.{column.Name}"] = column.Kind;
        }

        foreach (var related in card.Related)
        {
            CheckName(related.Name);
            var child = catalog.Table(related.Table);
            if (child is null) { errors.Add($"The table '{related.Table}' is gone."); continue; }
            if (related.On.Length != 2) { errors.Add($"Total '{related.Name}' needs two columns."); continue; }
            var key = source.Column(related.On[0]);
            if (key is null) errors.Add(Missing(source.Name, related.On[0]));
            else if (!key.IsUnique) errors.Add($"'{source.Name}.{key.Name}' is not unique, so totals cannot be attached to it.");
            if (child.Column(related.On[1]) is null) errors.Add(Missing(child.Name, related.On[1]));
            var sum = child.Column(related.Sum);
            if (sum is null) errors.Add(Missing(child.Name, related.Sum));
            else if (sum.Kind != ColumnKind.Number) errors.Add($"'{child.Name}.{sum.Name}' is not a number.");
            var childFields = child.Columns.ToDictionary(c => c.Name, c => c.Kind, StringComparer.Ordinal);
            foreach (var filter in related.Filters) CheckFilter(filter, childFields, errors, child.Name);
            fields[related.Name] = ColumnKind.Number;
        }

        foreach (var computed in card.Computed)
        {
            CheckName(computed.Name);
            if (fields.ContainsKey(computed.Name)) errors.Add($"'{computed.Name}' is already a column.");
            if (computed.Expr.Length % 2 == 0) errors.Add($"'{computed.Name}' is not a complete calculation.");
            for (var i = 0; i < computed.Expr.Length; i++)
            {
                var token = computed.Expr[i];
                if (i % 2 == 1)
                {
                    if (token is not ("+" or "-" or "*")) errors.Add($"'{token}' is not an allowed operator.");
                }
                else if (!IsNumber(token) && (!fields.TryGetValue(token, out var kind) || kind != ColumnKind.Number))
                    errors.Add($"'{token}' is not a number that exists in '{source.Name}'.");
            }
            fields[computed.Name] = ColumnKind.Number;
        }

        foreach (var filter in card.Filters) CheckFilter(filter, fields, errors, source.Name, card.Computed);

        if (card.Measures.Count == 0 && card.Kind != CardKind.Table) errors.Add("The card has nothing to count or add up.");
        foreach (var measure in card.Measures)
        {
            if (!Identifier().IsMatch(measure.Name)) errors.Add($"'{measure.Name}' is not a valid name.");
            if (!Functions.Contains(measure.Fn)) errors.Add($"'{measure.Fn}' is not an allowed function.");
            if (measure.Fn != "count")
            {
                if (measure.Of is null || !fields.TryGetValue(measure.Of, out var kind))
                    errors.Add(Missing(source.Name, measure.Of ?? "(none)"));
                else if (measure.Fn is "sum" or "avg" && kind != ColumnKind.Number)
                    errors.Add($"'{measure.Of}' is not a number.");
            }
        }

        if (card.GroupBy is { } group)
        {
            if (!fields.TryGetValue(group.Field, out var kind)) errors.Add(Missing(source.Name, group.Field));
            else if (group.Bucket is not null && (kind != ColumnKind.Date || !Buckets.Contains(group.Bucket)))
                errors.Add($"'{group.Field}' cannot be grouped by {group.Bucket}.");
            if (group.Key is not null && !fields.ContainsKey(group.Key)) errors.Add(Missing(source.Name, group.Key));
        }
        else if (card.Kind is CardKind.Bar or CardKind.Line) errors.Add("A chart needs something to group by.");

        if (card.Money is not null && !card.Measures.Any(m => m.Name == card.Money && m.Fn == "sum"))
            errors.Add("The money at risk must be one of the card's totals.");
        if (card.Watch is { } watch)
        {
            if (card.GroupBy is not { Bucket: "month" }) errors.Add("A watched number needs a date grouped by month.");
            if (card.Category != CardCategory.GettingWorse) errors.Add("A watched number belongs to the getting worse category.");
            if (watch.Bad is not ("up" or "down")) errors.Add("A watched number must say whether up or down is bad.");
            if (watch.Percent is < 1 or > 500) errors.Add("The change that counts must be between 1 and 500 percent.");
            if (watch.Per is not null && card.Measures.Skip(1).All(m => m.Name != watch.Per))
                errors.Add("A rate needs a second measure to divide by.");
        }
        else if (card.Category == CardCategory.GettingWorse) errors.Add("A getting worse card must say what is watched.");

        if (card.Currency is not null && !fields.ContainsKey(card.Currency)) errors.Add(Missing(source.Name, card.Currency));
        if (card.AgeFrom is not null && (!fields.TryGetValue(card.AgeFrom, out var age) || age != ColumnKind.Date))
            errors.Add(Missing(source.Name, card.AgeFrom));
        foreach (var column in card.Detail)
            if (!fields.ContainsKey(column)) errors.Add(Missing(source.Name, column));
        if (card.Detail.Count == 0) errors.Add("The card has no columns to show rows with.");
        if (card.Limit is < 1 or > 1000) errors.Add("The limit must be between 1 and 1000.");

        return errors;
    }

    private static string Missing(string table, string column) => $"The column '{column}' is missing from '{table}'.";

    private static bool IsNumber(string token) =>
        decimal.TryParse(token, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _);

    private static void CheckFilter(Filter filter, Dictionary<string, ColumnKind> fields, List<string> errors,
        string table, List<Computed>? computed = null)
    {
        if (filter.Any is not null)
        {
            if (filter.Field is not null || filter.Any.Count == 0) errors.Add("An 'any' filter must hold only a list.");
            var computedNames = computed?.Select(c => c.Name).ToHashSet() ?? [];
            // Computed values are filtered in an outer query, so they cannot be mixed into an OR with plain columns.
            if (filter.Any.Any(f => f.Any is not null || (f.Field is not null && computedNames.Contains(f.Field))))
                errors.Add("An 'any' filter cannot use calculated values or nest.");
            foreach (var inner in filter.Any) CheckFilter(inner, fields, errors, table);
            return;
        }

        if (filter.Field is null || !fields.TryGetValue(filter.Field, out var kind))
        {
            errors.Add(Missing(table, filter.Field ?? "(none)"));
            return;
        }
        if (filter.Op is null || !FilterOps.All.Contains(filter.Op))
        {
            errors.Add($"'{filter.Op}' is not an allowed comparison.");
            return;
        }
        if (filter.Op is "isNull" or "notNull") return;
        if (filter.Value is not { } value) { errors.Add($"The filter on '{filter.Field}' has no value."); return; }

        if (filter.Op is "in" or "notIn")
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0 ||
                !value.EnumerateArray().All(v => Fits(v, kind)))
                errors.Add($"The list for '{filter.Field}' does not match the column type.");
        }
        else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("field", out var other))
        {
            if (other.GetString() is not { } name || !fields.TryGetValue(name, out var otherKind))
                errors.Add(Missing(table, other.ToString()));
            else if (otherKind != kind) errors.Add($"'{filter.Field}' and '{name}' cannot be compared.");
        }
        else if (DateToken.TryRead(value) is { } token)
        {
            if (kind != ColumnKind.Date || !DateTokens.Contains(token.Date))
                errors.Add($"'{filter.Field}' cannot be compared with a date.");
        }
        else if (!Fits(value, kind)) errors.Add($"The value for '{filter.Field}' does not match the column type.");
    }

    private static bool Fits(JsonElement value, ColumnKind kind) => kind switch
    {
        ColumnKind.Number => value.ValueKind == JsonValueKind.Number,
        ColumnKind.Text => value.ValueKind == JsonValueKind.String,
        ColumnKind.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false,
    };
}
