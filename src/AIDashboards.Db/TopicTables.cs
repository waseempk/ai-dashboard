namespace AIDashboards.Db;

/// <summary>Chooses the tables to study for the things a business keeps track of.</summary>
public static class TopicTables
{
    public const int MaximumPerTopic = 15;

    /// <summary>
    /// The tables of every topic come first, then the ones they point to by how near they are. A card can follow
    /// links that far, for example from an order to its products and their categories.
    /// </summary>
    /// <param name="topics">The tables of each topic, most important topic and table first.</param>
    /// <param name="kept">Chosen whatever the limits are. They count towards the limit for all topics together.</param>
    /// <param name="score">Decides between tables that are equally near.</param>
    public static HashSet<string> Choose(IReadOnlyList<IReadOnlyList<string>> topics, IReadOnlySet<string> kept,
        IEnumerable<(string From, string To)> links, IReadOnlySet<string> usable, Func<string, int> score,
        int steps, int maximum = TableRanker.MaximumChosen)
    {
        var pointsTo = links.Where(l => usable.Contains(l.To)).ToLookup(l => l.From, l => l.To);
        var near = topics.Select(own => Near(own, pointsTo, score, steps)).ToList();

        var chosen = kept.ToHashSet();
        for (var step = 0; step <= steps; step++)
            // One table of each topic in turn, so that a large topic does not push out the others.
            for (var place = 0; place < MaximumPerTopic; place++)
                foreach (var table in near.Select(n => n[step]).Where(t => t.Count > place).Select(t => t[place]))
                {
                    if (chosen.Count >= maximum) return chosen;
                    chosen.Add(table);
                }
        return chosen;
    }

    /// <summary>The tables of one topic by the number of links to them, within its limit.</summary>
    private static List<List<string>> Near(IReadOnlyList<string> own, ILookup<string, string> pointsTo, Func<string, int> score, int steps)
    {
        var seen = new HashSet<string>();
        var levels = new List<List<string>>();
        var level = own;
        for (var step = 0; step <= steps; step++)
        {
            var taken = level.Where(t => !seen.Contains(t)).Distinct().Take(MaximumPerTopic - seen.Count).ToList();
            seen.UnionWith(taken);
            levels.Add(taken);
            level = taken.SelectMany(t => pointsTo[t]).OrderByDescending(score).ThenBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        }
        return levels;
    }
}
