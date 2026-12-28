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
            Primary = "#14665C",
            Secondary = "#0F3D3A",
            Error = "#B3261E",
            Warning = "#9A5B00",
            Success = "#1E7A46",
            Info = "#2B5F8A",
            Background = "#F4F6F6",
            Surface = "#FFFFFF",
            TextPrimary = "#16212B",
            TextSecondary = "#55636E",
            LinesDefault = "#DCE3E4",
            TableLines = "#E6EBEC",
            LinesInputs = "#B7C3C6",
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "8px" },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = Text, FontSize = ".9375rem" },
            Button = new ButtonTypography { FontFamily = Text, TextTransform = "none", FontWeight = "600", LetterSpacing = "0" },
        },
    };
}
