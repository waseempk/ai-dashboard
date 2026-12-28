using AIDashboards.Data;

namespace AIDashboards.Web.Services;

/// <summary>Which databases a person may use.</summary>
public static class Access
{
    /// <summary>
    /// Administrators may use all of them, others the ones an administrator ticked. The sample business is made up,
    /// so it is open to everyone.
    /// </summary>
    public static IQueryable<int> Databases(AppDbContext db, Me me)
    {
        var (all, user) = (me.IsAdmin, me.Id);
        return db.Connections.Where(c => all || c.DbType == "sqlite" ||
            db.ConnectionAccess.Any(a => a.UserId == user && a.ConnectionId == c.Id)).Select(c => c.Id);
    }

    /// <summary>
    /// The cards a person may manage: their own, on databases they may use. Without the database their cards are
    /// hidden from them, not deleted. People they shared a card with keep it.
    /// </summary>
    public static IQueryable<Card> Own(AppDbContext db, Me me)
    {
        var (databases, user) = (Databases(db, me), me.Id);
        return db.Cards.Where(c => c.OwnerId == user && c.State != CardState.Removed && databases.Contains(c.ConnectionId));
    }
}
