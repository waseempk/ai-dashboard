using System.Text;
using System.Text.Json;

namespace AIDashboards.Ai;

/// <summary>
/// What senior management needs from each kind of system: items that need action now, and trends that need
/// action when they move the wrong way. It is a checklist for the AI, never a limit on what it may propose.
/// It is the application's own text and holds nothing from any customer's database.
/// </summary>
public static class Catalogue
{
    public sealed record Item(string Name, string Means, string Who, string Needs, string Rule = "");
    public sealed record Worse(string Name, string Bad);
    public sealed record Area(string Name, List<Item> Now, List<Item> Trends, List<Worse> Worse);
    public sealed record Across(string Name, string Means, string Needs);
    public sealed record Definition(string Term, string Use);
    private sealed record Content(List<Area> Systems, List<Across> Across, List<Definition> Definitions);

    private static readonly Content All = Load();

    public static IReadOnlyList<Area> Areas => All.Systems;
    public static IReadOnlyList<string> Names { get; } = All.Systems.Select(a => a.Name).ToList();

    private static Content Load()
    {
        using var stream = typeof(Catalogue).Assembly.GetManifestResourceStream("AIDashboards.Ai.Catalogue.json")!;
        return JsonSerializer.Deserialize<Content>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    // Words in a system type that point to an area, for a database identified before areas were asked for.
    private static readonly (string Word, string[] Areas)[] Words =
    [
        ("commerce", ["E-commerce", "Inventory", "Shipping"]), ("shop", ["E-commerce", "Inventory"]),
        ("erp", ["ERP and finance", "Inventory", "Procurement"]), ("account", ["ERP and finance"]),
        ("finance", ["ERP and finance"]), ("crm", ["CRM"]), ("customer relationship", ["CRM"]),
        ("warehouse", ["Warehouse management", "Inventory"]), ("inventory", ["Inventory"]), ("stock", ["Inventory"]),
        ("shipping", ["Shipping"]), ("logistics", ["Shipping", "Warehouse management"]),
        ("point of sale", ["Point of sale", "Inventory"]), ("retail", ["Point of sale", "Inventory"]),
        ("procure", ["Procurement"]), ("purchas", ["Procurement"]), ("manufactur", ["Manufacturing", "Inventory"]),
        ("payroll", ["HR and payroll"]), ("human resource", ["HR and payroll"]), ("marketing", ["Marketing"]),
        ("support", ["Customer support"]), ("helpdesk", ["Customer support"]), ("project", ["Projects"]),
    ];

    public static List<string> Guess(string systemType) => Words
        .Where(w => systemType.Contains(w.Word, StringComparison.OrdinalIgnoreCase))
        .SelectMany(w => w.Areas).Distinct().ToList();

    /// <summary>
    /// The checklist sent with a request. With known areas it is complete for them; with none it is the
    /// names of the urgent items of every area, so the AI can still recognise what it is looking at.
    /// </summary>
    public static string Checklist(IReadOnlyCollection<string> areas)
    {
        var chosen = All.Systems.Where(a => areas.Contains(a.Name)).ToList();
        var text = new StringBuilder();
        if (chosen.Count == 0)
        {
            foreach (var area in All.Systems)
                text.AppendLine($"{area.Name}: {string.Join("; ", area.Now.Select(i => $"{i.Name} [{i.Rule}]"))}.");
            return text.ToString().TrimEnd();
        }

        foreach (var area in chosen)
        {
            text.AppendLine($"## {area.Name}");
            text.AppendLine("Needs attention now (rule in brackets):");
            foreach (var item in area.Now) text.AppendLine($"- {item.Name} [{item.Rule}]: {item.Means}");
            if (area.Worse.Count > 0)
                text.AppendLine("Needs attention when it gets worse: " +
                                string.Join("; ", area.Worse.Select(w => $"{w.Name} (bad when it goes {w.Bad})")) + ".");
            text.AppendLine("Trends, which need attention when they get worse or cross a limit:");
            foreach (var item in area.Trends) text.AppendLine($"- {item.Name}: {item.Means}");
        }

        text.AppendLine("## Measures that join several areas");
        foreach (var item in All.Across) text.AppendLine($"- {item.Name}: {item.Means}");
        text.AppendLine("## How to define terms that have more than one meaning");
        foreach (var item in All.Definitions) text.AppendLine($"- {item.Term}: {item.Use}");
        return text.ToString().TrimEnd();
    }
}
