using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed class ComputerUseOcrService : IDisposable
{
    internal string? FindTesseractPath()
    {
        var envPath = Environment.GetEnvironmentVariable("TLBX_TESSERACT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && Path.IsPathFullyQualified(envPath) && File.Exists(envPath))
        {
            return envPath;
        }

        var candidates = new List<string>();
        var exeName = OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Path.IsPathFullyQualified(dir)) candidates.Add(Path.Combine(dir, exeName));
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (Path.IsPathFullyQualified(programFiles))
                candidates.Insert(0, Path.Combine(programFiles, "Tesseract-OCR", "tesseract.exe"));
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

    private readonly System.Threading.Channels.Channel<ComputerOcrWorker> _workers = CreateWorkers();

    private static System.Threading.Channels.Channel<ComputerOcrWorker> CreateWorkers()
    {
        var pool = System.Threading.Channels.Channel.CreateBounded<ComputerOcrWorker>(2);
        for (var i = 0; i < 2; i++)
        {
            ComputerOcrWorker? worker = null;
            try
            {
                worker = new ComputerOcrWorker();
                if (pool.Writer.TryWrite(worker)) worker = null; // channel owns the worker until drained
            }
            finally { worker?.Dispose(); }
        }
        return pool;
    }

    public void Dispose()
    {
        _workers.Writer.TryComplete();
        while (_workers.Reader.TryRead(out var worker)) worker.Dispose();
    }

    internal Task<ComputerOcrResult> RecognizeAsync(
        byte[] pngBytes, ComputerRect captureBounds, string? language, int? psm, CancellationToken ct) =>
        RecognizeCoreAsync(pngBytes, null, 0, 0, captureBounds, language, psm, ct);

    internal Task<ComputerOcrResult> RecognizeRgbaAsync(
        byte[] processed, int width, int height, ComputerRect captureBounds, string? language, int? psm, CancellationToken ct) =>
        RecognizeCoreAsync(null, processed, width, height, captureBounds, language, psm, ct);

    private static string DefaultLanguage(string? data)
    {
        if (string.IsNullOrEmpty(data)) return "eng";
        var locale = Environment.GetEnvironmentVariable("LC_ALL");
        if (string.IsNullOrWhiteSpace(locale)) locale = Environment.GetEnvironmentVariable("LC_MESSAGES");
        if (string.IsNullOrWhiteSpace(locale)) locale = Environment.GetEnvironmentVariable("LANG");
        if (string.IsNullOrWhiteSpace(locale)) locale = CultureInfo.CurrentUICulture.Name;

        var separator = locale.AsSpan().IndexOfAny("_-.@".AsSpan());
        var local = (separator < 0 ? locale : locale[..separator]).ToLowerInvariant() switch
        {
            "de" => "deu", "fr" => "fra", "it" => "ita", "es" => "spa", "pt" => "por",
            "nl" => "nld", "pl" => "pol", "ru" => "rus", "ja" => "jpn", "ko" => "kor",
            "zh" => locale.Contains("TW", StringComparison.OrdinalIgnoreCase) ? "chi_tra" : "chi_sim",
            _ => "deu"
        };
        bool Installed(string code) => File.Exists(Path.Combine(data, code + ".traineddata"));
        if (!Installed(local)) local = "deu";
        return Installed(local) ? (Installed("eng") ? "eng+" + local : local) : "eng";
    }

    private async Task<ComputerOcrResult> RecognizeCoreAsync(
        byte[]? png, byte[]? processed, int width, int height,
        ComputerRect captureBounds, string? language, int? psm, CancellationToken ct)
    {
        var path = FindTesseractPath();
        ComputerOcrResult Failure(string error) => new()
        {
            Available = path is not null,
            CaptureBounds = captureBounds,
            Language = language,
            Error = error
        };
        if (path is null)
            return Failure("TLBX_COMPUTER_OCR_UNAVAILABLE: Install Tesseract OCR or set TLBX_TESSERACT_PATH.");

        var root = Path.GetDirectoryName(path);
        var installation = ComputerOcrWorker.FindInstallation();
        var configuredData = Environment.GetEnvironmentVariable("TESSDATA_PREFIX");
        var native = installation is { } location &&
            string.Equals(root, location.Bin, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            (string.IsNullOrEmpty(configuredData) || string.Equals(configuredData, location.Data, StringComparison.Ordinal));
        var data = !string.IsNullOrEmpty(configuredData) ? configuredData :
            native ? installation?.Data : root is null ? null : Path.Combine(root, "tessdata");
        language = language?.Trim();
        if (string.IsNullOrEmpty(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            language = DefaultLanguage(data);
        if (!ComputerOcrWorker.ValidLanguage(language))
            return Failure("Invalid OCR language. Use language codes such as eng or deu+eng.");

        var pageMode = psm is >= 0 and <= 13 ? psm.Value : 3;
        var worker = await _workers.Reader.ReadAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            if (native && processed is not null && pageMode >= 3)
            {
                var tsv = await worker.TryRecognizeAsync(processed, width, height, language, pageMode, timeout.Token).ConfigureAwait(false);
                if (tsv is not null)
                {
                    var result = ParseTsv(tsv, captureBounds, language);
                    result.Engine = "tesseract-worker";
                    return result;
                }
            }

            png ??= ComputerUseImageProcessor.EncodePng(processed!, width, height);
            return await RunCliAsync(path, png, captureBounds, language, pageMode, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("Tesseract recognition timed out after 15 seconds.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ct.ThrowIfCancellationRequested();
            return Failure("Tesseract failed: " + ex.Message);
        }
        finally
        {
            if (!_workers.Writer.TryWrite(worker)) worker.Dispose();
        }
    }

    private static async Task<ComputerOcrResult> RunCliAsync(
        string path, byte[] png, ComputerRect bounds, string language, int psm, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "stdin", "stdout", "-l", language, "--psm", psm.ToString(CultureInfo.InvariantCulture), "tsv" }
        };
        psi.Environment["OMP_THREAD_LIMIT"] = "2";
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tesseract process.");
        using var registration = ct.Register(static state => ComputerOcrWorker.Stop((Process)state!), process);
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(png, ct).ConfigureAwait(false);
            }
            catch (IOException) when (process.HasExited && process.ExitCode != 0)
            {
                // Capture diagnostics for initialization failures before stdin was consumed.
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                return new ComputerOcrResult
                {
                    Available = true,
                    Language = language,
                    CaptureBounds = bounds,
                    Error = string.Create(CultureInfo.InvariantCulture, $"Tesseract exited with code {process.ExitCode}: {stderr.Trim()}")
                };
            }

            return ParseTsv(stdout, bounds, language);
        }
        finally
        {
            ComputerOcrWorker.Stop(process);
        }
    }

    internal static ComputerOcrResult ParseTsv(string tsv, ComputerRect captureBounds, string? language)
    {
        var words = new List<ComputerOcrWord>();
        var lineGroups = new Dictionary<string, List<ComputerOcrWord>>(StringComparer.Ordinal);
        var lineOrder = new List<string>();

        var rows = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < rows.Length; i++)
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
