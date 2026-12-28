using System.Globalization;
using System.Text.Json;
using AIDashboards.Core;
using AIDashboards.Db;

namespace AIDashboards.Ai;

/// <summary>A question the owner must answer before a card can be trusted.</summary>
public sealed record Question
{
    public string Id { get; init; } = "";
    /// <summary>values, confirm or link.</summary>
    public string Kind { get; init; } = "";
    public string Text { get; init; } = "";
    public string Table { get; init; } = "";
    public string Column { get; init; } = "";
    public string Meaning { get; init; } = "";
    public string ToTable { get; init; } = "";
    public string ToColumn { get; init; } = "";
    /// <summary>Null until answered. For confirm and link questions it holds "yes".</summary>
    public List<string>? Answer { get; set; }
    /// <summary>The values the AI thinks fit. They count only after the app has checked they exist.</summary>
    public List<string> Suggested { get; init; } = [];
    /// <summary>True when the answer is the AI's and the owner has not changed it.</summary>
    public bool ByAi { get; set; }
    /// <summary>Readable names of the picked values, for the rule text.</summary>
    public Dictionary<string, string> Labels { get; set; } = [];

    /// <summary>The key under which the answer is remembered, or null when it belongs to one card only.</summary>
    public (string Topic, string Object)? Memory => Kind switch
    {
        "values" => ($"values:{Meaning.Trim().ToLowerInvariant()}", $"{Table}.{Column}"),
        "link" => ("link", $"{Table}.{Column}>{ToTable}.{ToColumn}"),
        _ => null,
    };
}

public sealed record MappedCard(CardDefinition Definition, List<Question> Questions, List<string> Errors)
{
    /// <summary>What the app itself took for granted, to be shown with the card.</summary>
    public List<string> Assumptions { get; init; } = [];
}

/// <summary>Turns the AI's ids into real names. Anything it cannot account for is an error.</summary>
public static class CardMapper
{
    public static MappedCard Map(AiCard card, SchemaPayload schema, IReadOnlyList<Link> links)
    {
        var errors = new List<string>();
        var d = card.Definition;
        var lookupNames = d.Lookups.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var ownNames = d.Computed.Select(c => c.Name).Concat(d.Related.Select(r => r.Name)).ToHashSet(StringComparer.Ordinal);
        var source = schema.Table(d.Source);
        if (source is null) return new MappedCard(new CardDefinition(), [], [$"Unknown table id '{d.Source}'."]);

        ColumnDetail? Column(string id, TableDetail table)
        {
            if (schema.Column(id) is { } found && found.Table == table) return found.Column;
            errors.Add($"'{id}' is not a column of '{table.Name}'.");
            return null;
        }

        // A source column, lookup.column, or a name the card made itself.
        (string Name, TableDetail? Table, ColumnDetail? Column) Field(string text)
        {
            if (ownNames.Contains(text)) return (text, null, null);
            var dot = text.IndexOf('.');
            if (dot > 0 && lookupNames.Contains(text[..dot]))
            {
                var lookup = d.Lookups.First(l => l.Name == text[..dot]);
                if (schema.Table(lookup.Table) is { } target && Column(text[(dot + 1)..], target) is { } linked)
                    return ($"{lookup.Name}.{linked.Name}", target, linked);
                errors.Add($"Unknown field '{text}'.");
                return (text, null, null);
            }
            var column = Column(text, source);
            return (column?.Name ?? text, source, column);
        }

        var questions = new List<Question>();
        foreach (var q in card.Questions)
        {
            if (q.Kind == "values")
            {
                var (_, table, column) = Field(q.Column);
                if (table is null || column is null) errors.Add($"Question '{q.Id}' must name a column.");
                else questions.Add(new Question
                {
                    Id = q.Id, Kind = "values", Text = Short(q.Text, 200), Table = table.Name, Column = column.Name,
                    Meaning = Short(q.Meaning, 30), Suggested = q.Suggested ?? [],
                });
            }
            else questions.Add(new Question { Id = q.Id, Kind = "confirm", Text = Short(q.Text, 200) });
        }
        if (questions.Select(q => q.Id).Distinct().Count() != questions.Count) errors.Add("Question ids repeat.");

        var assumptions = new List<string>();
        void CheckLink(TableDetail from, ColumnDetail fromColumn, TableDetail to, ColumnDetail toColumn)
        {
            var link = links.FirstOrDefault(l => l.FromTable == from.Name && l.FromColumn == fromColumn.Name &&
                                                 l.ToTable == to.Name && l.ToColumn == toColumn.Name);
            if (link is null) errors.Add($"'{from.Name}.{fromColumn.Name}' is not linked to '{to.Name}.{toColumn.Name}'.");
            else if (link.Inferred && link.Strong)
            {
                var words = RuleText.Words(from.Name);
                assumptions.Add($"{char.ToUpperInvariant(words[0])}{words[1..]} are matched to {RuleText.Words(to.Name)} by \"{fromColumn.Name}\". The app worked this out from your data.");
            }
            else if (link.Doubtful && !questions.Any(x => x.Kind == "link" && x.Table == from.Name && x.Column == fromColumn.Name))
                questions.Add(new Question
                {
                    Id = $"link{questions.Count + 1}", Kind = "link", Table = from.Name, Column = fromColumn.Name,
                    ToTable = to.Name, ToColumn = toColumn.Name,
                    Text = $"Does \"{fromColumn.Name}\" in {RuleText.Words(from.Name)} say which one of {RuleText.Words(to.Name)} it belongs to? " +
                           $"The app is not sure. {link.MatchPercent}% of the recent values match.",
                });
        }

        var lookups = new List<Lookup>();
        // A link may continue from another ("order.c5"), so each waits until the one before it is known.
        var reached = new Dictionary<string, TableDetail>(StringComparer.Ordinal);
        var waiting = d.Lookups.ToList();
        while (waiting.Count > 0)
        {
            var next = waiting.FirstOrDefault(l => !l.From.Contains('.') || reached.ContainsKey(l.From[..l.From.IndexOf('.')]));
            if (next is null)
            {
                errors.Add($"Link '{waiting[0].Name}' continues from a link that is not there.");
                break;
            }
            waiting.Remove(next);
            if (schema.Table(next.Table) is not { } target) { errors.Add($"Unknown table id '{next.Table}'."); continue; }
            var dot = next.From.IndexOf('.');
            var start = dot < 0 ? source : reached[next.From[..dot]];
            var from = Column(next.From[(dot + 1)..], start);
            var to = Column(next.To, target);
            if (from is null || to is null) continue;
            CheckLink(start, from, target, to);
            reached[next.Name] = target;
            lookups.Add(new Lookup(next.Name, target.Name,
                [dot < 0 ? from.Name : $"{next.From[..dot]}.{from.Name}", to.Name]));
        }

        Filter? Plain(AiFilter f, string name, ColumnDetail? column)
        {
            var listOp = f.Op is "=" or "!=" or "in" or "notIn";
            object? value = null;
            switch (f.ValueType)
            {
                case "none":
                    break;
                case "number" or "text" when listOp:
                    errors.Add($"The values for '{name}' must be asked as a question.");
                    return null;
                case "number" when f.Values.Count == 1 && decimal.TryParse(f.Values[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var number):
                    value = number;
                    break;
                case "text" when f.Values.Count == 1:
                    value = f.Values[0];
                    break;
                case "bool" when f.Values.Count == 1 && bool.TryParse(f.Values[0], out var flag):
                    value = flag;
                    break;
                case "date" when f.Values.Count == 1:
                    value = new DateToken(f.Values[0], f.OffsetDays, f.OffsetMonths);
                    break;
                case "field" when f.Values.Count == 1:
                    value = new { field = Field(f.Values[0]).Name };
                    break;
                case "answer" when f.Values.Count == 1 && listOp:
                    var question = questions.FirstOrDefault(x => x.Id == f.Values[0] && x.Kind == "values");
                    if (question is null || column is null || question.Column != column.Name)
                    {
                        errors.Add($"The filter on '{name}' needs a values question about that column.");
                        return null;
                    }
                    value = new { answer = question.Id };
                    break;
                default:
                    errors.Add($"The filter on '{name}' has an unusable value.");
                    return null;
            }
            return new Filter
            {
                Field = name,
                Op = f.Op,
                Value = value is null ? null : JsonSerializer.SerializeToElement(value, CardDefinition.Json),
            };
        }

        List<Filter> Filters(List<AiFilter> items, Func<AiFilter, Filter?> map)
        {
            var result = items.Where(f => f.OrGroup <= 0).Select(map).OfType<Filter>().ToList();
            foreach (var group in items.Where(f => f.OrGroup > 0).GroupBy(f => f.OrGroup))
                result.Add(new Filter { Any = group.Select(map).OfType<Filter>().ToList() });
            return result;
        }

        var related = new List<Related>();
        foreach (var r in d.Related)
        {
            if (schema.Table(r.Table) is not { } child) { errors.Add($"Unknown table id '{r.Table}'."); continue; }
            var key = Column(r.Key, source);
            var pointer = Column(r.ChildColumn, child);
            var sum = Column(r.Sum, child);
            if (key is null || pointer is null || sum is null) continue;
            CheckLink(child, pointer, source, key);
            related.Add(new Related
            {
                Name = r.Name, Table = child.Name, On = [key.Name, pointer.Name], Sum = sum.Name,
                Filters = Filters(r.Filters, f => Column(f.Field, child) is { } c ? Plain(f, c.Name, c) : null),
            });
        }

        var computed = d.Computed.Select(c => new Computed(c.Name,
            c.Expr.Select((token, i) => i % 2 == 1 || decimal.TryParse(token, NumberStyles.Number, CultureInfo.InvariantCulture, out _)
                ? token
                : Field(token).Name).ToArray())).ToList();

        var filters = Filters(d.Filters, f =>
        {
            var (name, _, column) = Field(f.Field);
            return Plain(f, name, column);
        });

        string? Optional(string text) => text.Length == 0 ? null : Field(text).Name;

        if (!Enum.TryParse<CardKind>(d.Kind, true, out var kind)) errors.Add($"Unknown card kind '{d.Kind}'.");
        if (!Enum.TryParse<CardCategory>(d.Category, true, out var category)) errors.Add($"Unknown category '{d.Category}'.");

        var measures = d.Measures.Select(m => new Measure(m.Name, m.Fn, m.Fn == "count" ? null : Optional(m.Of))).ToList();
        var watch = d.Watch.Bad.Length == 0 ? null
            : new Watch(d.Watch.Bad, d.Watch.Percent <= 0 ? 10 : d.Watch.Percent, d.Watch.Per.Length == 0 ? null : d.Watch.Per);
        // A watched number is always judged month by month, whatever else was asked.
        if (watch is not null) (kind, category) = (CardKind.Line, CardCategory.GettingWorse);

        var definition = new CardDefinition
        {
            Kind = kind,
            Category = category,
            Title = Short(card.Title, 60),
            Noun = Short(d.Noun.Length == 0 ? "Items" : d.Noun, 30),
            Source = source.Name,
            Lookups = lookups,
            Related = related,
            Computed = computed,
            Filters = filters,
            Measures = measures,
            GroupBy = d.GroupBy.Field.Length == 0 ? null : new GroupBy(Field(d.GroupBy.Field).Name,
                watch is not null ? "month" : d.GroupBy.Bucket.Length == 0 ? null : d.GroupBy.Bucket,
                watch is null && d.GroupBy.Bucket.Length == 0 ? Optional(d.GroupBy.Key) : null),
            // Only a total can be money. Anything else the AI named is ignored.
            Money = measures.Any(m => m.Name == d.Money && m.Fn == "sum") ? d.Money : null,
            Watch = watch,
            Currency = Optional(d.Currency),
            AgeFrom = watch is null ? Optional(d.AgeFrom) : null,
            Detail = d.Detail.Select(x => Field(x).Name).ToList(),
            Limit = d.Limit <= 0 || watch is not null ? null : d.Limit,
        };
        return new MappedCard(definition, questions, errors) { Assumptions = assumptions };
    }

    private static string Short(string text, int length)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= length ? line : line[..length];
    }

    /// <summary>Puts the owner's picked values into the definition. Unanswered ones get a stand-in of the right type.</summary>
    public static CardDefinition Resolve(CardDefinition card, IReadOnlyList<Question> questions, SchemaCatalog catalog)
    {
        Filter Fill(Filter filter)
        {
            if (filter.Any is not null) return filter with { Any = filter.Any.Select(Fill).ToList() };
            if (filter.Value is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("answer", out var id))
                return filter;
            var question = questions.First(q => q.Id == id.GetString());
            var kind = catalog.Table(question.Table)?.Column(question.Column)?.Kind ?? ColumnKind.Other;
            var picked = question.Answer is { Count: > 0 } ? question.Answer : [kind == ColumnKind.Text ? "" : "0"];
            var typed = picked.Select(v => kind switch
            {
                ColumnKind.Number => (object)decimal.Parse(v, CultureInfo.InvariantCulture),
                ColumnKind.Bool => v is "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase),
                _ => v,
            }).ToList();
            return filter with
            {
                Op = filter.Op is "=" or "in" ? "in" : "notIn",
                Value = JsonSerializer.SerializeToElement(typed),
            };
        }

        return card with
        {
            Filters = card.Filters.Select(Fill).ToList(),
            Related = card.Related.Select(r => r with { Filters = r.Filters.Select(Fill).ToList() }).ToList(),
        };
    }
}
