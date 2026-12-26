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
    private readonly Func<Task<MemoryTrimResult>>? _trimRamAsync;
    private System.Windows.Threading.DispatcherTimer? _brightnessDebounce;
    private int _pendingBrightness;
    private bool _suppress;
    private bool _isClosing;
    private bool _cpuToggleBusy;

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
        Action toggleOsd,
        Func<Task<MemoryTrimResult>>? trimRamAsync = null)
    {
        InitializeComponent();
        _getModes = getModes;
        _applyMode = applyMode;
        _getDisplayProfiles = getDisplayProfiles;
        _applyDisplayProfile = applyDisplayProfile;
        _isCpuForceActive = isCpuForceActive;
        _toggleCpuForce = toggleCpuForce;
        _toggleOsd = toggleOsd;
        _trimRamAsync = trimRamAsync;

        Closing += (_, _) => _isClosing = true;
        Closed += (_, _) => _brightnessDebounce?.Stop();
    }

    public void RefreshAndShow()
    {
        if (_isClosing) return;
        RebuildModeButtons();
        RebuildDisplayProfileButtons();
        UpdateForceCpuButton();
        LoadBrightnessAsync();
        StatusText.Text = string.Empty;
        Show();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + Math.Max(0, (wa.Width - ActualWidth) / 2.0);
        Top = wa.Top + Math.Max(0, (wa.Height - ActualHeight) / 2.0);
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
        if (_cpuToggleBusy) return;
        _cpuToggleBusy = true;
        BtnQuickForceCpu.IsEnabled = false;
        StatusText.Text = "Applying CPU cap...";

        Task.Run(_toggleCpuForce).ContinueWith(t =>
        {
            _cpuToggleBusy = false;
            if (_isClosing) return;
            BtnQuickForceCpu.IsEnabled = true;
            if (!t.IsFaulted)
            {
                StatusText.Text = t.Result;
            }
            UpdateForceCpuButton();
        }, TaskScheduler.FromCurrentSynchronizationContext());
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

    private void LoadBrightnessAsync()
    {
        Task.Run<IReadOnlyList<DetectedDisplay>>(() =>
        {
            try { return ScreenBrightnessService.DetectAllDisplays(); }
            catch { return []; }
        }).ContinueWith(t =>
        {
            if (_isClosing || t.IsFaulted) return;
            _suppress = true;
            try
            {
                var displays = t.Result;
                if (displays.Count > 0)
                {
                    SliderQuickBrightness.Value = displays[0].CurrentBrightnessPercent;
                    LblQuickBrightness.Text = $"{displays[0].CurrentBrightnessPercent}%";
                    SliderQuickBrightness.IsEnabled = true;
                }
                else
                {
                    SliderQuickBrightness.IsEnabled = false;
                    LblQuickBrightness.Text = "N/A";
                }
            }
            catch { }
            finally
            {
                _suppress = false;
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || LblQuickBrightness == null) return;
        int pct = (int)Math.Round(SliderQuickBrightness.Value);
        LblQuickBrightness.Text = $"{pct}%";
        _pendingBrightness = pct;

        if (_brightnessDebounce == null)
        {
            _brightnessDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(75)
            };
            _brightnessDebounce.Tick += (_, _) =>
            {
                _brightnessDebounce.Stop();
                int target = _pendingBrightness;
                _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(target));
            };
        }

        _brightnessDebounce.Stop();
        _brightnessDebounce.Start();
    }

    private void OnToggleOsdClick(object sender, RoutedEventArgs e) => _toggleOsd();

    private void OnTrimRamClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Trimming...";
        var task = _trimRamAsync != null
            ? _trimRamAsync()
            : Task.Run(() => MemoryOptimizerService.TrimBackgroundProcesses());
        task.ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var r = t.Result;
            StatusText.Text = r.TrimmedProcesses > 0
                ? $"Trimmed {r.TrimmedProcesses} apps — freed {r.FreedMb:F0} MB"
                : "RAM already clean";
        }, TaskScheduler.FromCurrentSynchronizationContext());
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
        if (_isClosing) return;
        Hide();
    }
}
