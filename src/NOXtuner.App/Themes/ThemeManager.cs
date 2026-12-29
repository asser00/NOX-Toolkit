using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NOXtuner.App.Interop;
using WpfApplication = System.Windows.Application;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfSystemColors = System.Windows.SystemColors;

namespace NOXtuner.App.Themes;

public sealed record NoxTheme(
    string Id,
    string Name,
    string Tagline,
    bool IsLight,
    string BgDeep,
    string BgSidebar,
    string BgCard,
    string BgSurface,
    string BgInput,
    string BgRowAlt,
    string BgHover,
    string BgSelected,
    string BorderSubtle,
    string Accent,
    string AccentHover,
    string AccentSoft,
    string AccentText,
    string TextPrimary,
    string TextMuted,
    string Good,
    string Warn,
    string Danger
);

public static class ThemeManager
{
    public static IReadOnlyList<NoxTheme> Themes { get; } =
    [
        new NoxTheme(
            Id: "nox-ember",
            Name: "NOX Ember",
            Tagline: "Signature obsidian carbon & molten orange",
            IsLight: false,
            BgDeep: "#0B0D12",
            BgSidebar: "#0F1219",
            BgCard: "#141821",
            BgSurface: "#1C222E",
            BgInput: "#0E1118",
            BgRowAlt: "#121620",
            BgHover: "#1D2432",
            BgSelected: "#341F15",
            BorderSubtle: "#252D3C",
            Accent: "#FF6B2B",
            AccentHover: "#FF844D",
            AccentSoft: "#291A13",
            AccentText: "#FF9E70",
            TextPrimary: "#F3F6FA",
            TextMuted: "#8E99AB",
            Good: "#34D399",
            Warn: "#FBBF24",
            Danger: "#F87171"
        ),
        new NoxTheme(
            Id: "cyber-cyan",
            Name: "Cyber Telemetry",
            Tagline: "Midnight tactical slate & electric cyan",
            IsLight: false,
            BgDeep: "#070C14",
            BgSidebar: "#0A101B",
            BgCard: "#0F1726",
            BgSurface: "#162236",
            BgInput: "#090F1A",
            BgRowAlt: "#0D1522",
            BgHover: "#17253B",
            BgSelected: "#102D3E",
            BorderSubtle: "#1E304A",
            Accent: "#00D4FF",
            AccentHover: "#38E0FF",
            AccentSoft: "#0C2536",
            AccentText: "#67E8F9",
            TextPrimary: "#EFF6FF",
            TextMuted: "#86A0BD",
            Good: "#2DD4BF",
            Warn: "#FACC15",
            Danger: "#FB7185"
        ),
        new NoxTheme(
            Id: "emerald-matrix",
            Name: "Bio-Grid Emerald",
            Tagline: "Deep forest obsidian & razor emerald",
            IsLight: false,
            BgDeep: "#07100D",
            BgSidebar: "#0A1511",
            BgCard: "#0F1D18",
            BgSurface: "#162A23",
            BgInput: "#091310",
            BgRowAlt: "#0D1915",
            BgHover: "#183027",
            BgSelected: "#123426",
            BorderSubtle: "#1E3A2F",
            Accent: "#10B981",
            AccentHover: "#34D399",
            AccentSoft: "#0E291F",
            AccentText: "#6EE7B7",
            TextPrimary: "#ECFDF5",
            TextMuted: "#86A89B",
            Good: "#4ADE80",
            Warn: "#FBBF24",
            Danger: "#F87171"
        ),
        new NoxTheme(
            Id: "amethyst-pulse",
            Name: "Amethyst Pulse",
            Tagline: "Cosmic void indigo & electric violet",
            IsLight: false,
            BgDeep: "#0C0A15",
            BgSidebar: "#110E1D",
            BgCard: "#171327",
            BgSurface: "#221C38",
            BgInput: "#0F0C1A",
            BgRowAlt: "#141122",
            BgHover: "#251F3E",
            BgSelected: "#2E1C4A",
            BorderSubtle: "#2D2548",
            Accent: "#A855F7",
            AccentHover: "#C084FC",
            AccentSoft: "#25183C",
            AccentText: "#D8B4FE",
            TextPrimary: "#F5F3FF",
            TextMuted: "#9A91B5",
            Good: "#34D399",
            Warn: "#FBBF24",
            Danger: "#FB7185"
        ),
        new NoxTheme(
            Id: "crimson-stealth",
            Name: "Crimson Stealth",
            Tagline: "Pitch stealth charcoal & tactical red",
            IsLight: false,
            BgDeep: "#0B090B",
            BgSidebar: "#110D10",
            BgCard: "#171216",
            BgSurface: "#241B20",
            BgInput: "#0E0B0D",
            BgRowAlt: "#141013",
            BgHover: "#291E24",
            BgSelected: "#3D181E",
            BorderSubtle: "#33252C",
            Accent: "#EF4444",
            AccentHover: "#F87171",
            AccentSoft: "#2E1418",
            AccentText: "#FCA5A5",
            TextPrimary: "#FAF5F5",
            TextMuted: "#A39196",
            Good: "#34D399",
            Warn: "#FBBF24",
            Danger: "#FB7185"
        ),
        new NoxTheme(
            Id: "arctic-glass",
            Name: "Arctic Glass",
            Tagline: "Crisp frosted daylight & cobalt precision",
            IsLight: true,
            BgDeep: "#EEF2F7",
            BgSidebar: "#E4EAF2",
            BgCard: "#FFFFFF",
            BgSurface: "#F1F5F9",
            BgInput: "#F8FAFC",
            BgRowAlt: "#F4F7FB",
            BgHover: "#E2E8F0",
            BgSelected: "#DBEAFE",
            BorderSubtle: "#CBD5E1",
            Accent: "#2563EB",
            AccentHover: "#1D4ED8",
            AccentSoft: "#DBEAFE",
            AccentText: "#1D4ED8",
            TextPrimary: "#0F172A",
            TextMuted: "#475569",
            Good: "#059669",
            Warn: "#D97706",
            Danger: "#DC2626"
        )
    ];

    public static NoxTheme CurrentTheme { get; private set; } = Themes[0];

    public static NoxTheme Resolve(string? themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId)) return Themes[0];
        return Themes.FirstOrDefault(t => t.Id.Equals(themeId, StringComparison.OrdinalIgnoreCase)) ?? Themes[0];
    }

    public static NoxTheme ApplyTheme(string? themeId)
    {
        var theme = Resolve(themeId);
        CurrentTheme = theme;

        var res = WpfApplication.Current?.Resources;
        if (res != null)
        {
            SetBrush(res, "BgDeep", theme.BgDeep);
            SetBrush(res, "BgSidebar", theme.BgSidebar);
            SetBrush(res, "BgCard", theme.BgCard);
            SetBrush(res, "BgSurface", theme.BgSurface);
            SetBrush(res, "BgInput", theme.BgInput);
            SetBrush(res, "BgRowAlt", theme.BgRowAlt);
            SetBrush(res, "BgHover", theme.BgHover);
            SetBrush(res, "BgSelected", theme.BgSelected);
            SetBrush(res, "BorderSubtle", theme.BorderSubtle);
            SetBrush(res, "AccentBrush", theme.Accent);
            SetBrush(res, "AccentHoverBrush", theme.AccentHover);
            SetBrush(res, "AccentSoftBrush", theme.AccentSoft);
            SetBrush(res, "AccentTextBrush", theme.AccentText);
            SetBrush(res, "TextPrimary", theme.TextPrimary);
            SetBrush(res, "TextMuted", theme.TextMuted);
            SetBrush(res, "GoodBrush", theme.Good);
            SetBrush(res, "WarnBrush", theme.Warn);
            SetBrush(res, "DangerBrush", theme.Danger);

            SetBrush(res, WpfSystemColors.ControlTextBrushKey, theme.TextPrimary);
            SetBrush(res, WpfSystemColors.WindowTextBrushKey, theme.TextPrimary);
        }

        if (WpfApplication.Current != null)
        {
            foreach (Window win in WpfApplication.Current.Windows)
            {
                try
                {
                    var hwnd = new WindowInteropHelper(win).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        Win32Interop.EnableDarkTitleBar(hwnd, !theme.IsLight);
                    }
                }
                catch
                {
                    // Ignore non-initialized windows
                }
            }
        }

        return theme;
    }

    private static void SetBrush(ResourceDictionary res, object key, string hex)
    {
        var color = (WpfColor)WpfColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }
}
