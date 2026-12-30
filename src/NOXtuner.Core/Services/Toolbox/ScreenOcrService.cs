using System.Diagnostics;
using System.Text;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record OcrExtractionResult(
    bool Success,
    string ExtractedText,
    int LineCount,
    string StatusMessage);

/// <summary>
/// v4.3.0 — PowerToys-Style Windows OCR Text Extractor (100% opt-in, 0 MB idle RAM).
/// Uses Windows 10/11 built-in WinRT Windows.Media.Ocr.OcrEngine via exact System32 PowerShell
/// so NOXToolkit.exe stays ultra-light without loading WinRT projection assemblies into memory.
/// </summary>
public static class ScreenOcrService
{
    private static readonly string SystemPowerShellPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>
    /// Runs built-in Windows OCR on an image file (PNG/BMP/JPG) and returns the recognized text.
    /// </summary>
    public static async Task<OcrExtractionResult> RecognizeImageFileAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return new OcrExtractionResult(false, string.Empty, 0, "Captured image file not found.");

        if (!File.Exists(SystemPowerShellPath))
            return new OcrExtractionResult(false, string.Empty, 0, "Windows PowerShell runtime not found.");

        // Escaped single-quoted path for PowerShell literal string
        string safePath = imagePath.Replace("'", "''");

        // Invokes built-in Windows 10/11 WinRT OcrEngine with user profile languages
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
                $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
            })[0]
            function Await-WinRt($op, $resultType) {
                $m = $asTaskGeneric.MakeGenericMethod($resultType)
                $t = $m.Invoke($null, @($op))
                $t.Wait() | Out-Null
                return $t.Result
            }
            $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
            $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
            $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
            $ocr = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
            if ($null -eq $ocr) { throw 'No Windows OCR language pack installed.' }
            $file = Await-WinRt ([Windows.Storage.StorageFile]::GetFileFromPathAsync('{{safePath}}')) ([Windows.Storage.StorageFile])
            $stream = Await-WinRt ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
            $decoder = Await-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $bitmap = Await-WinRt ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
            $result = Await-WinRt ($ocr.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
            foreach ($line in $result.Lines) { Write-Output $line.Text }
            """;

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(SystemPowerShellPath, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };

            p.Start();
            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(15_000);
            await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (p.ExitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? $"OCR exited with code {p.ExitCode}" : stderr.Trim().Split('\n')[0];
                return new OcrExtractionResult(false, string.Empty, 0, $"Windows OCR failed: {err}");
            }

            string normalized = NormalizeExtractedText(stdout);
            if (string.IsNullOrWhiteSpace(normalized))
                return new OcrExtractionResult(true, string.Empty, 0, "No readable text detected in the selected region.");

            int lines = normalized.Split('\n').Length;
            return new OcrExtractionResult(true, normalized, lines, $"Extracted {lines} line(s) ({normalized.Length} chars) via Windows OCR — copied to clipboard.");
        }
        catch (OperationCanceledException)
        {
            return new OcrExtractionResult(false, string.Empty, 0, "OCR timed out.");
        }
        catch (Exception ex)
        {
            return new OcrExtractionResult(false, string.Empty, 0, $"OCR error: {ex.Message}");
        }
    }

    public static string NormalizeExtractedText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var lines = raw
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l));
        return string.Join(Environment.NewLine, lines);
    }
}
