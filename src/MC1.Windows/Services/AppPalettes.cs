using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace MC1.Windows.Services;

/// <summary>The app's colours for light and for dark, by resource name ("Background" for App.Background). Accent colours everything that stands out.</summary>
public sealed record AppPalette(string Id, IReadOnlyDictionary<string, string> Light, IReadOnlyDictionary<string, string> Dark)
{
    public string Name => Id switch { "Spruce" => L.T("Spruce"), _ => "MeshCore" };
}

/// <summary>Colour themes for the whole app, each with a light and a dark side.</summary>
public static class AppPalettes
{
    public const string Default = "MeshCore";

    public static readonly IReadOnlyList<AppPalette> All =
    [
        new(Default,
            new Dictionary<string, string>
            {
                ["Accent"] = "#2463EB", ["Background"] = "#F3F5F9", ["Surface"] = "#FFFFFF", ["SurfaceAlt"] = "#F7F8FB", ["Sidebar"] = "#E9EDF4", ["Border"] = "#DDE2EA",
                ["Text"] = "#141A24", ["TextSecondary"] = "#5F6B7C", ["TextTertiary"] = "#8A94A4", ["BubbleIn"] = "#FFFFFF", ["BubbleInBorder"] = "#E1E6EE", ["BubbleOut"] = "#2463EB",
                ["BubbleOutText"] = "#FFFFFF", ["Selection"] = "#DCE7FD", ["Hover"] = "#EEF2F8", ["Chip"] = "#EEF1F6", ["Mention"] = "#FFF4D6",
            },
            new Dictionary<string, string>
            {
                ["Accent"] = "#2463EB", ["Background"] = "#111418", ["Surface"] = "#1A1E24", ["SurfaceAlt"] = "#161A1F", ["Sidebar"] = "#0C0F12", ["Border"] = "#2A3038",
                ["Text"] = "#E9EDF2", ["TextSecondary"] = "#A0AAB8", ["TextTertiary"] = "#6E7886", ["BubbleIn"] = "#232830", ["BubbleInBorder"] = "#2C323B", ["BubbleOut"] = "#2463EB",
                ["BubbleOutText"] = "#FFFFFF", ["Selection"] = "#1E3257", ["Hover"] = "#20252C", ["Chip"] = "#262B33", ["Mention"] = "#3A3120",
            }),
        // A warm cabin in snowy woods: MeshCore One's "Spruce".
        new("Spruce",
            new Dictionary<string, string>
            {
                ["Accent"] = "#8D641C", ["Background"] = "#F7F6F3", ["Surface"] = "#FFFFFF", ["SurfaceAlt"] = "#FAF9F7", ["Sidebar"] = "#ECEAE3", ["Border"] = "#DFDCD2",
                ["Text"] = "#1C2621", ["TextSecondary"] = "#5B6860", ["TextTertiary"] = "#87918B", ["BubbleIn"] = "#FFFFFF", ["BubbleInBorder"] = "#E4E1D8", ["BubbleOut"] = "#8D641C",
                ["BubbleOutText"] = "#FFFFFF", ["Selection"] = "#EFE3C9", ["Hover"] = "#F0EEE7", ["Chip"] = "#EDEBE3", ["Mention"] = "#DDF0E5",
            },
            new Dictionary<string, string>
            {
                ["Accent"] = "#B9812A", ["Background"] = "#1A2420", ["Surface"] = "#26332D", ["SurfaceAlt"] = "#202C27", ["Sidebar"] = "#141C19", ["Border"] = "#3A4A42",
                ["Text"] = "#ECF1EE", ["TextSecondary"] = "#ADBBB3", ["TextTertiary"] = "#82928A", ["BubbleIn"] = "#314038", ["BubbleInBorder"] = "#3D4E45", ["BubbleOut"] = "#E2A43C",
                ["BubbleOutText"] = "#1A2420", ["Selection"] = "#4B4026", ["Hover"] = "#2F3E37", ["Chip"] = "#35463D", ["Mention"] = "#2F5545",
            }),
    ];

    public static AppPalette Find(string? id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];

    /// <summary>Recolours the running app.</summary>
    public static void Apply(string? id)
    {
        if (Application.Current is not { } app) return;
        var palette = Find(id);
        foreach (var (variant, colors) in new[] { (ThemeVariant.Light, palette.Light), (ThemeVariant.Dark, palette.Dark) })
        {
            if (app.Resources is ResourceDictionary r && r.ThemeDictionaries.TryGetValue(variant, out var d) && d is ResourceDictionary brushes)
                foreach (var (name, hex) in colors) brushes["App." + name] = new SolidColorBrush(Color.Parse(hex));
            if (app.Styles.OfType<FluentTheme>().FirstOrDefault() is { } fluent && fluent.Palettes.TryGetValue(variant, out var p))
            {
                // Windows' own blue is a little lighter on dark, as before.
                p.Accent = Color.Parse(palette.Id == Default && variant == ThemeVariant.Dark ? "#3B7BFF" : colors["Accent"]);
                p.RegionColor = Color.Parse(colors["Background"]);
            }
        }
    }
}
