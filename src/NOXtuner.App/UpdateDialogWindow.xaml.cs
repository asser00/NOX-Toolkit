using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using NOXtuner.App.Interop;
using NOXtuner.Core.Services.Updates;

namespace NOXtuner.App;

public partial class UpdateDialogWindow : Window
{
    private readonly UpdateCheckResult _check;
    private bool _closed;

    public UpdateDialogWindow(UpdateCheckResult check)
    {
        InitializeComponent();
        _check = check;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.EnableDarkTitleBar(hwnd);
        };
        Closed += (_, _) => _closed = true;

        TitleVersionText.Text = string.IsNullOrWhiteSpace(check.ReleaseName)
            ? $"NOX Toolkit {check.LatestVersion}"
            : check.ReleaseName;

        string pkgLabel = check.SelectedAsset != null
            ? $"{(check.IsTinyPatch ? "Tiny Patch" : "Full Installer")}: {check.SelectedAsset.Name} ({check.SelectedAsset.SizeBytes / 1_000_000.0:F1} MB)"
            : "GitHub Release";
        SubtitleText.Text = $"Installed: v{check.CurrentVersion}  →  Latest: {check.LatestVersion}  •  {pkgLabel}";
        ReleaseNotesBox.Text = string.IsNullOrWhiteSpace(check.ReleaseNotes)
            ? "See GitHub Release for the full list of features and fixes."
            : check.ReleaseNotes;

        BtnDownloadInstall.IsEnabled = check.SelectedAsset != null;
        if (check.IsTinyPatch)
        {
            BtnDownloadInstall.Content = "Download & Apply Patch";
        }
        StatusText.Text = !string.IsNullOrWhiteSpace(check.ExpectedSha256)
            ? "SHA-256 checksum verification enabled."
            : "Verified GitHub HTTPS download.";
    }

    private async void OnDownloadInstallClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnDownloadInstall.IsEnabled = false;
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            StatusText.Text = $"Downloading {_check.SelectedAsset?.Name}...";

            var (ok, msg, path) = await AutoUpdateService.DownloadAndVerifyAsync(_check);
            if (_closed) return;

            StatusText.Text = msg;
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource(ok ? "GoodBrush" : "DangerBrush");

            if (ok && path != null)
            {
                AutoUpdateService.LaunchInstaller(path);
                Close();
            }
            else
            {
                BtnDownloadInstall.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                StatusText.Text = $"Download error: {ex.Message}";
                StatusText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
                BtnDownloadInstall.IsEnabled = true;
            }
        }
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        string url = string.IsNullOrWhiteSpace(_check.ReleaseUrl)
            ? "https://github.com/asser00/NOX-Toolkit/releases/latest"
            : _check.ReleaseUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
