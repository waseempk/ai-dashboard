using MudBlazor;

namespace AIDashboards.Web.Components;

public static class AppTheme
{
    // Fonts that ship with the operating system: nothing is fetched from another server.
    private static readonly string[] Text = ["Segoe UI Variable Text", "Segoe UI", "-apple-system", "Helvetica Neue", "sans-serif"];

    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            // The dark colours are in app.css, which the browser applies before this app is connected.
            Primary = "#14665C",
            Secondary = "#0F3D3A",
            Error = "#B3261E",
            Warning = "#8F5500",
            Success = "#1E7A46",
            Info = "#2B5F8A",
            Background = "#F4F6F6",
            Surface = "#FFFFFF",
            TextPrimary = "#16212B",
            TextSecondary = "#55636E",
            LinesDefault = "#DCE3E4",
            TableLines = "#E6EBEC",
            LinesInputs = "#7F8D94",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "8px" },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = Text, FontSize = ".9375rem" },
            Button = new ButtonTypography { FontFamily = Text, TextTransform = "none", FontWeight = "600", LetterSpacing = "0" },
        },
    };
}
