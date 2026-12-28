namespace AIDashboards.Ai;

/// <summary>A thing the business keeps track of, such as customers or invoices, and the tables that hold it.</summary>
public sealed record BusinessEntity(string Name, string Description, List<string> Tables)
{
    /// <summary>False when the owner took it out.</summary>
    public bool Use { get; set; } = true;
}

/// <summary>Something the dashboard could show.</summary>
public sealed record BusinessGoal(string Title, string Description)
{
    public bool Use { get; set; }
}

/// <summary>What the app understands about a business, as the owner has corrected it.</summary>
public sealed record BusinessProfile
{
    public string SystemType { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>The areas of the catalogue whose checklist applies.</summary>
    public List<string> Areas { get; set; } = [];
    public List<BusinessEntity> Entities { get; set; } = [];
    public List<BusinessGoal> Goals { get; set; } = [];
    /// <summary>Anything else the owner wants, in their words.</summary>
    public string Note { get; set; } = "";
}
