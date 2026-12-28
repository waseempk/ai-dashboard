using Microsoft.AspNetCore.Components;

namespace AIDashboards.Web.Components;

/// <summary>Pages that share one entry in the menu.</summary>
public static class SiteMap
{
    public static readonly IReadOnlyList<(string Href, string Text)> Settings =
    [
        ("/connect", "Databases"), ("/analyse", "Tables and links"), ("/ai", "AI settings"),
        ("/users", "Users"), ("/audit", "Audit log"), ("/backup", "Backup"),
    ];

    public static readonly IReadOnlyList<(string Href, string Text)> AddCards =
        [("/add", "Describe a card"), ("/suggest", "Let the AI suggest")];

    /// <summary>The first part of the address, without what follows it: "users" for /users?a=b.</summary>
    public static string Section(NavigationManager navigation) =>
        navigation.ToBaseRelativePath(navigation.Uri).Split('?', '#', '/')[0].ToLowerInvariant();

    public static bool Has(this IReadOnlyList<(string Href, string Text)> pages, string section) => pages.Any(p => p.Href == $"/{section}");
}
