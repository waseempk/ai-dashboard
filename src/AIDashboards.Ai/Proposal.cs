namespace AIDashboards.Ai;

// The AI's reply. It speaks in ids and every field is present, which keeps the output schema simple.

public sealed record AiReplyCards
{
    public List<AiCard> Cards { get; init; } = [];
    public List<NotPossible> NotPossible { get; init; } = [];
}

public sealed record NotPossible(string Idea, string Missing);

/// <summary>The reviewer's changes. A card it does not mention stays as proposed.</summary>
public sealed record AiReview
{
    public List<AiFixed> Fixed { get; init; } = [];
    public List<AiDropped> Drop { get; init; } = [];
}

public sealed record AiFixed(string Was, AiCard Card);

public sealed record AiDropped(string Title, string Reason);

public sealed record AiCard
{
    public string Title { get; init; } = "";
    public AiDefinition Definition { get; init; } = new();
    public List<AiQuestion> Questions { get; init; } = [];
    public List<string> Assumptions { get; init; } = [];
}

public sealed record AiDefinition
{
    public string Kind { get; init; } = "number";
    public string Category { get; init; } = "insight";
    public string Noun { get; init; } = "";
    public string Source { get; init; } = "";
    public List<AiLookup> Lookups { get; init; } = [];
    public List<AiRelated> Related { get; init; } = [];
    public List<AiComputed> Computed { get; init; } = [];
    public List<AiFilter> Filters { get; init; } = [];
    public List<AiMeasure> Measures { get; init; } = [];
    public AiGroup GroupBy { get; init; } = new("", "", "");
    public string Currency { get; init; } = "";
    public string AgeFrom { get; init; } = "";
    public List<string> Detail { get; init; } = [];
    public int Limit { get; init; }
    public string Money { get; init; } = "";
    public AiWatch Watch { get; init; } = new("", 0, "");
}

/// <summary><see cref="Bad"/> is "up" or "down", or empty when the card watches nothing.</summary>
public sealed record AiWatch(string Bad, int Percent, string Per);

public sealed record AiLookup(string Name, string Table, string From, string To);

public sealed record AiRelated
{
    public string Name { get; init; } = "";
    public string Table { get; init; } = "";
    public string Key { get; init; } = "";
    public string ChildColumn { get; init; } = "";
    public string Sum { get; init; } = "";
    public List<AiFilter> Filters { get; init; } = [];
}

public sealed record AiComputed(string Name, List<string> Expr);

public sealed record AiFilter
{
    public string Field { get; init; } = "";
    public string Op { get; init; } = "";
    public string ValueType { get; init; } = "none";
    public List<string> Values { get; init; } = [];
    public int OffsetDays { get; init; }
    public int OffsetMonths { get; init; }
    public int OrGroup { get; init; }
}

public sealed record AiMeasure(string Name, string Fn, string Of);

public sealed record AiGroup(string Field, string Bucket, string Key);

public sealed record AiQuestion(string Id, string Kind, string Column, string Meaning, string Text, List<string>? Suggested = null);
