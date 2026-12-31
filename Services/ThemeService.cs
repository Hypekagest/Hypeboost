using System.Windows;
using System.Windows.Media;

namespace HypeBoost;

public sealed record ThemeAccentPalette(
    string Id,
    string DisplayName,
    string AccentHex,
    string AccentHoverHex,
    string AccentSoftBgHex,
    string AccentSoftBorderHex,
    string AccentTextHex);

/// <summary>
/// Manages live Windows 11 Fluent accent switching (Indigo, Crimson, Emerald, Amber)
/// without restarting HypeBoost. All DynamicResource brushes update immediately across all views.
/// </summary>
public static class ThemeService
{
    public const string DefaultAccentId = "Indigo";

    public static readonly IReadOnlyList<ThemeAccentPalette> Palettes = new[]
    {
        new ThemeAccentPalette("Indigo",  "Blu / Indaco",  "#5B7CFA", "#7391FC", "#1C233B", "#33447A", "#8DA5FF"),
        new ThemeAccentPalette("Crimson", "Rosso / Corallo", "#E04F5F", "#EC6674", "#2B191E", "#692B34", "#FF8592"),
        new ThemeAccentPalette("Emerald", "Smeraldo",      "#34C782", "#4AD694", "#142B22", "#256348", "#6BE8AC"),
        new ThemeAccentPalette("Amber",   "Ambra",         "#E59A3C", "#F0AC56", "#2C2215", "#6B4B20", "#FFCA80")
    };

    public static ThemeAccentPalette ResolvePalette(string? accentId)
    {
        if (!string.IsNullOrWhiteSpace(accentId))
        {
            var found = Palettes.FirstOrDefault(p => p.Id.Equals(accentId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return Palettes[0];
    }

    public static ThemeAccentPalette ApplyAccent(ResourceDictionary? resources, string? accentId)
    {
        var palette = ResolvePalette(accentId);
        if (resources == null) return palette;

        SetBrush(resources, "AccentBrush", palette.AccentHex);
        SetBrush(resources, "AccentHoverBrush", palette.AccentHoverHex);
        SetBrush(resources, "AccentSoftBg", palette.AccentSoftBgHex);
        SetBrush(resources, "AccentSoftBorder", palette.AccentSoftBorderHex);
        SetBrush(resources, "AccentTextBrush", palette.AccentTextHex);
        SetBrush(resources, SystemColors.HighlightBrushKey, palette.AccentHex);

        return palette;
    }

    private static void SetBrush(ResourceDictionary resources, object key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }
}
