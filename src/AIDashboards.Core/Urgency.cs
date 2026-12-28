namespace AIDashboards.Core;

public static class Urgency
{
    /// <summary>The owner's own order first. Then the most money at risk, then the item that has waited longest.</summary>
    public static IEnumerable<T> Order<T>(IEnumerable<T> cards, Func<T, CardCategory> category,
        Func<T, DateOnly?> oldest, Func<T, int> userOrder, Func<T, decimal>? atRisk = null) =>
        cards.OrderBy(userOrder).ThenByDescending(c => atRisk?.Invoke(c) ?? 0)
            .ThenBy(c => oldest(c) ?? DateOnly.MaxValue).ThenBy(category);
}
