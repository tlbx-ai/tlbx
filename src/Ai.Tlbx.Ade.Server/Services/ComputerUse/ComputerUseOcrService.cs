using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed class ComputerUseOcrService
{
    internal string? FindTesseractPath()
    {
        var envPath = Environment.GetEnvironmentVariable("TLBX_TESSERACT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return envPath;
        }

        var candidates = new List<string>();
        var exeName = OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(dir, exeName));
        }

        if (OperatingSystem.IsWindows())
        {
            candidates.Add(@"C:\Program Files\Tesseract-OCR\tesseract.exe");
            candidates.Add(@"C:\Program Files (x86)\Tesseract-OCR\tesseract.exe");
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Tesseract-OCR", "tesseract.exe"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add("/opt/homebrew/bin/tesseract");
            candidates.Add("/usr/local/bin/tesseract");
        }
        else
        {
            candidates.Add("/usr/bin/tesseract");
            candidates.Add("/usr/local/bin/tesseract");
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore inaccessible PATH entries
            }
        }

        return null;
    }

    internal async Task<ComputerOcrResult> RecognizeAsync(
        byte[] pngBytes,
        ComputerRect captureBounds,
        string? language,
        int? psm,
        CancellationToken ct)
    {
        var tesseractPath = FindTesseractPath();
        if (string.IsNullOrWhiteSpace(tesseractPath))
        {
            return new ComputerOcrResult
            {
                Available = false,
                Engine = "tesseract",
                CaptureBounds = captureBounds,
                Error = "TLBX_COMPUTER_OCR_UNAVAILABLE: tesseract CLI was not found on PATH or standard install locations. Install Tesseract OCR (or set TLBX_TESSERACT_PATH) to enable OCR."
            };
        }

        var tempPng = Path.Combine(Path.GetTempPath(), $"tlbx-cu-ocr-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(tempPng, pngBytes, ct).ConfigureAwait(false);
            var psi = new ProcessStartInfo
            {
                FileName = tesseractPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add(tempPng);
            psi.ArgumentList.Add("stdout");
            if (!string.IsNullOrWhiteSpace(language))
            {
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(language.Trim());
            }
            psi.ArgumentList.Add("--psm");
            psi.ArgumentList.Add((psm is >= 0 and <= 13 ? psm.Value : 3).ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("tsv");

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tesseract process.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                return new ComputerOcrResult
                {
                    Available = true,
                    Engine = "tesseract",
                    Language = language,
                    CaptureBounds = captureBounds,
                    Error = string.Create(CultureInfo.InvariantCulture, $"Tesseract exited with code {process.ExitCode}: {stderr.Trim()}")
                };
            }

            return ParseTsv(stdout, captureBounds, language);
        }
        finally
        {
            try { File.Delete(tempPng); } catch { }
        }
    }

    internal static ComputerOcrResult ParseTsv(string tsv, ComputerRect captureBounds, string? language)
    {
        var words = new List<ComputerOcrWord>();
        var lineGroups = new Dictionary<string, List<ComputerOcrWord>>(StringComparer.Ordinal);
        var lineOrder = new List<string>();

        var rows = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < rows.Length; i++)
        {
            var cols = rows[i].TrimEnd('\r').Split('\t');
            if (cols.Length < 12)
            {
                continue;
            }

            var text = cols[11].Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (!int.TryParse(cols[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var left) ||
                !int.TryParse(cols[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var top) ||
                !int.TryParse(cols[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ||
                !int.TryParse(cols[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
            {
                continue;
            }

            _ = double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var conf);
            var lineKey = $"{cols[1]}:{cols[2]}:{cols[3]}:{cols[4]}";
            if (!lineGroups.TryGetValue(lineKey, out var group))
            {
                group = [];
                lineGroups[lineKey] = group;
                lineOrder.Add(lineKey);
            }

            var absX = captureBounds.X + left;
            var absY = captureBounds.Y + top;
            var word = new ComputerOcrWord
            {
                Text = text,
                Confidence = conf,
                LineIndex = lineOrder.Count - 1,
                Bounds = new ComputerRect { X = absX, Y = absY, Width = width, Height = height },
                CenterX = absX + (width / 2),
                CenterY = absY + (height / 2)
            };
            words.Add(word);
            group.Add(word);
        }

        var lines = new List<ComputerOcrLine>(lineOrder.Count);
        var fullText = new StringBuilder();
        foreach (var key in lineOrder)
        {
            var group = lineGroups[key];
            if (group.Count == 0) continue;

            var minX = group.Min(static w => w.Bounds.X);
            var minY = group.Min(static w => w.Bounds.Y);
            var maxX = group.Max(static w => w.Bounds.X + w.Bounds.Width);
            var maxY = group.Max(static w => w.Bounds.Y + w.Bounds.Height);
            var lineText = string.Join(' ', group.Select(static w => w.Text));
            var avgConf = group.Average(static w => w.Confidence);

            lines.Add(new ComputerOcrLine
            {
                Text = lineText,
                Confidence = Math.Round(avgConf, 1),
                Bounds = new ComputerRect { X = minX, Y = minY, Width = maxX - minX, Height = maxY - minY },
                CenterX = (minX + maxX) / 2,
                CenterY = (minY + maxY) / 2
            });

            if (fullText.Length > 0) fullText.Append('\n');
            fullText.Append(lineText);
        }

        return new ComputerOcrResult
        {
            Available = true,
            Engine = "tesseract",
            Language = language,
            FullText = fullText.ToString(),
            CaptureBounds = captureBounds,
            Lines = lines,
            Words = words
        };
    }

    internal static (int CenterX, int CenterY, string MatchedText)? FindTextMatch(
        ComputerOcrResult ocr,
        string query,
        string? matchMode,
        int occurrence)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var mode = (matchMode ?? "contains").Trim().ToLowerInvariant();
        var targetIndex = Math.Max(1, occurrence) - 1;
        var matches = new List<(int X, int Y, string Text)>();

        bool IsMatch(string candidate) => mode switch
        {
            "exact" => string.Equals(candidate.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase),
            "regex" => Regex.IsMatch(candidate, query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)),
            _ => candidate.Contains(query, StringComparison.OrdinalIgnoreCase)
        };

        // Check words first for single-word precision, then lines for multi-word phrases
        var hasSpace = query.Trim().Contains(' ', StringComparison.Ordinal);
        if (!hasSpace)
        {
            foreach (var word in ocr.Words)
            {
                if (IsMatch(word.Text))
                {
                    matches.Add((word.CenterX, word.CenterY, word.Text));
                }
            }
        }

        if (matches.Count <= targetIndex)
        {
            matches.Clear();
            foreach (var line in ocr.Lines)
            {
                if (IsMatch(line.Text))
                {
                    matches.Add((line.CenterX, line.CenterY, line.Text));
                }
            }
        }

        return targetIndex < matches.Count ? matches[targetIndex] : null;
    }
}
