namespace AIDashboards.Ai;

/// <summary>A thing the business keeps track of, such as customers or invoices, and the tables that hold it.</summary>
public sealed record BusinessEntity(string Name, string Description, List<string> Tables)
{
    /// <summary>False when the owner took it out.</summary>
    public bool Use { get; set; } = true;
    /// <summary>Added by a person and not by the AI.</summary>
    public bool ByHand { get; init; }
}

/// <summary>Something the dashboard could show.</summary>
public sealed record BusinessGoal(string Title, string Description)
{
    public bool Use { get; set; }
}

/// <summary>What the app understands about a business, as the owner has corrected it.</summary>
public sealed record BusinessProfile
{
    /// <summary>How many topics are shown and ticked to start with.</summary>
    public const int FirstTopics = 5;

    public string SystemType { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>The areas of the catalogue whose checklist applies.</summary>
    public List<string> Areas { get; set; } = [];
    public List<BusinessEntity> Entities { get; set; } = [];
    public List<BusinessGoal> Goals { get; set; } = [];
    /// <summary>Adds a topic by hand. One the AI found and that is mainly about the same table is ticked instead.</summary>
    public void Add(string name, string table)
    {
        var known = Entities.FindIndex(e => !e.Use && e.Tables.FirstOrDefault() == table);
        if (known >= 0) Entities[known] = Entities[known] with { Use = true, ByHand = true };
        else Entities.Add(new BusinessEntity(name, "Added by you.", [table]) { ByHand = true });
    }

    /// <summary>The topics to show at once, and those to keep under "Show more". A ticked one is never hidden.</summary>
    public (List<BusinessEntity> First, List<BusinessEntity> More) Topics()
    {
        var shown = Entities.Select((e, i) => (Topic: e, First: i < FirstTopics || e.Use)).ToList();
        return (shown.Where(x => x.First).Select(x => x.Topic).ToList(), shown.Where(x => !x.First).Select(x => x.Topic).ToList());
    }

    /// <summary>Anything else the owner wants, in their words.</summary>
    public string Note { get; set; } = "";
}
