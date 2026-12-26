using System.Windows;
using System.Windows.Input;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.SystemControl;

namespace NOXtuner.App;

public partial class QuickSwitcherWindow : Window
{
    private readonly Func<IReadOnlyList<ComputerModePreset>> _getModes;
    private readonly Action<ComputerModePreset> _applyMode;
    private readonly Func<IReadOnlyList<DisplayProfile>> _getDisplayProfiles;
    private readonly Action<DisplayProfile> _applyDisplayProfile;
    private readonly Func<bool> _isCpuForceActive;
    private readonly Func<string> _toggleCpuForce;
    private readonly Action _toggleOsd;
    private bool _suppress;

    private static readonly string[] FeaturedDisplayProfileNames =
    [
        "Standard / Stock",
        "OLED — True Black & Rich",
        "IPS → OLED-Like (IPS Only)",
        "Enhanced Color Vivid",
        "Night / Eye Care"
    ];

    public QuickSwitcherWindow(
        Func<IReadOnlyList<ComputerModePreset>> getModes,
        Action<ComputerModePreset> applyMode,
        Func<IReadOnlyList<DisplayProfile>> getDisplayProfiles,
        Action<DisplayProfile> applyDisplayProfile,
        Func<bool> isCpuForceActive,
        Func<string> toggleCpuForce,
        Action toggleOsd)
    {
        InitializeComponent();
        _getModes = getModes;
        _applyMode = applyMode;
        _getDisplayProfiles = getDisplayProfiles;
        _applyDisplayProfile = applyDisplayProfile;
        _isCpuForceActive = isCpuForceActive;
        _toggleCpuForce = toggleCpuForce;
        _toggleOsd = toggleOsd;

        RebuildModeButtons();
        RebuildDisplayProfileButtons();
        UpdateForceCpuButton();
        LoadBrightness();
    }

    public void RefreshAndShow()
    {
        RebuildModeButtons();
        RebuildDisplayProfileButtons();
        UpdateForceCpuButton();
        LoadBrightness();
        StatusText.Text = string.Empty;
        Show();
        Activate();
        Focus();
    }

    private void RebuildDisplayProfileButtons()
    {
        DisplayProfilesPanel.Children.Clear();
        var all = _getDisplayProfiles() ?? [];
        var featured = FeaturedDisplayProfileNames
            .Select(name => all.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .Where(p => p != null)
            .Cast<DisplayProfile>()
            .ToList();
        if (featured.Count == 0)
        {
            featured = all.Take(5).ToList();
        }

        foreach (var dp in featured)
        {
            string shortLabel = dp.Name switch
            {
                "Standard / Stock" => "Stock",
                "OLED — True Black & Rich" => "OLED",
                "IPS → OLED-Like (IPS Only)" => "IPS→OLED",
                "Enhanced Color Vivid" => "Vivid+",
                "Night / Eye Care" => "Night",
                _ => dp.Name
            };
            var btn = new System.Windows.Controls.Button
            {
                Content = shortLabel,
                ToolTip = dp.Name,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 4)
            };
            var captured = dp;
            btn.Click += (_, _) =>
            {
                _applyDisplayProfile(captured);
                StatusText.Text = $"{shortLabel} display applied";
            };
            DisplayProfilesPanel.Children.Add(btn);
        }
    }

    private void UpdateForceCpuButton()
    {
        BtnQuickForceCpu.Content = _isCpuForceActive() ? "Release CPU Cap" : "Force CPU 30%";
    }

    private void OnQuickForceCpuClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = _toggleCpuForce();
        UpdateForceCpuButton();
    }

    private void RebuildModeButtons()
    {
        ModesPanel.Children.Clear();
        foreach (var mode in _getModes())
        {
            var btn = new System.Windows.Controls.Button
            {
                Content = $"{mode.IconGlyph} {mode.Name}",
                Padding = new Thickness(11, 6, 11, 6),
                Margin = new Thickness(0, 0, 6, 4)
            };
            var captured = mode;
            btn.Click += (_, _) =>
            {
                _applyMode(captured);
                StatusText.Text = $"{captured.Name} applied";
                Hide();
            };
            ModesPanel.Children.Add(btn);
        }
    }

    private void LoadBrightness()
    {
        _suppress = true;
        try
        {
            var displays = ScreenBrightnessService.GetDisplays();
            if (displays.Count > 0)
            {
                SliderQuickBrightness.Value = displays[0].CurrentPercent;
                LblQuickBrightness.Text = $"{displays[0].CurrentPercent}%";
                SliderQuickBrightness.IsEnabled = true;
            }
            else
            {
                SliderQuickBrightness.IsEnabled = false;
                LblQuickBrightness.Text = "N/A";
            }
        }
        catch { }
        _suppress = false;
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || LblQuickBrightness == null) return;
        int pct = (int)Math.Round(SliderQuickBrightness.Value);
        LblQuickBrightness.Text = $"{pct}%";
        _ = ScreenBrightnessService.SetBrightnessAll(pct);
    }

    private void OnToggleOsdClick(object sender, RoutedEventArgs e) => _toggleOsd();

    private void OnTrimRamClick(object sender, RoutedEventArgs e)
    {
        var r = MemoryOptimizerService.TrimBackgroundProcesses();
        StatusText.Text = $"Freed ~{r.FreedMb:F0} MB";
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        Hide();
    }
}
