using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

/// <summary>
/// Native stdio adapter only. Run as the authenticated caller, never as the server/service.
/// No shell interpolation, launch manifests, terminal history, artifacts or process logs.
/// </summary>
internal static class VaultProcess
{
    private const int OutputLimit = 64 * 1024;
    private const int CaptureLimit = 8 * 1024 * 1024;

    internal static async Task<JsonObject> RunAsync(
        Func<string, CancellationToken, Task<VaultEntry>> resolve,
        JsonObject args, string workingDirectory, CancellationToken ct)
    {
        var start = CreateStartInfo(args, workingDirectory);
        var entries = new Dictionary<string, VaultEntry>(StringComparer.Ordinal);
        var masks = new HashSet<string>(StringComparer.Ordinal);

        async Task<byte[]> ResolveAsync(JsonNode? reference, bool environment)
        {
            const string prefix = "secret://";
            var uri = reference?.GetValue<string>() ?? "";
            var separator = uri.IndexOf("/", Math.Min(prefix.Length, uri.Length), StringComparison.Ordinal);
            if (!uri.StartsWith(prefix, StringComparison.Ordinal) || separator <= prefix.Length ||
                separator == uri.Length - 1 || uri.AsSpan(separator + 1).Contains('/'))
                throw new ArgumentException("Expected secret://name/field with URL-escaped segments.");

            var name = Uri.UnescapeDataString(uri[prefix.Length..separator]);
            var field = Uri.UnescapeDataString(uri[(separator + 1)..]);
            if (!entries.TryGetValue(name, out var entry))
                entries.Add(name, entry = await resolve(name, ct).ConfigureAwait(false));
            if (!entry.Fields.TryGetValue(field, out var value))
                throw new KeyNotFoundException("Secret field not found.");

            var binary = entry.BinaryFields.Contains(field, StringComparer.Ordinal);
            if (environment && (binary || value.AsSpan().Contains('\0')))
                throw new ArgumentException("Use stdin or files for binary data or embedded NUL.");
            var bytes = binary ? Convert.FromBase64String(value) : Encoding.UTF8.GetBytes(value);
            if (binary) masks.Add(value);
            var text = binary ? Encoding.UTF8.GetString(bytes) : value;
            if (text.Length != 0)
            {
                masks.Add(text);
                // CLI tools often normalize line endings and strip terminal newlines.
                var trimmed = text.TrimEnd('\r', '\n');
                if (trimmed.Length != 0 && (text.Length != trimmed.Length || trimmed.AsSpan().ContainsAny('\r', '\n')))
                {
                    masks.Add(trimmed.ReplaceLineEndings("\n"));
                    masks.Add(trimmed.ReplaceLineEndings("\r\n"));
                }
            }
            return bytes;
        }

        var inputs = args["env"]?.AsObject() ?? [];
        var files = args["files"]?.AsObject() ?? [];
        if (inputs.Count + files.Count > 64)
            throw new ArgumentException("At most 64 environment and file references are supported.");
        var keys = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var key in inputs.Select(p => p.Key).Concat(files.Select(p => p.Key)))
            if (string.IsNullOrWhiteSpace(key) || key.AsSpan().ContainsAny('=', '\0') || !keys.Add(key))
                throw new ArgumentException("Invalid or duplicate environment variable name.");

        foreach (var (key, reference) in inputs)
            start.Environment[key] = Encoding.UTF8.GetString(await ResolveAsync(reference, true).ConfigureAwait(false));
        var stdin = args["stdin"] is { } input ? await ResolveAsync(input, false).ConfigureAwait(false) : null;

        DirectoryInfo? directory = null;
        var paths = new List<string>();
        try
        {
            if (files.Count > 0)
            {
                directory = Directory.CreateTempSubdirectory("tlbx-");
                FileRecoveryStorage.EnsurePrivate(directory.FullName);
                foreach (var (key, reference) in files)
                {
                    var bytes = await ResolveAsync(reference, false).ConfigureAwait(false);
                    var path = Path.Combine(directory.FullName, Path.GetRandomFileName());
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    await using var file = new FileStream(path, options);
                    paths.Add(path);
                    await file.WriteAsync(bytes, ct).ConfigureAwait(false);
                    start.Environment[key] = path;
                }
            }

            var result = await ExecuteAsync(start, args, stdin, capture: false, ct).ConfigureAwait(false);
            return new JsonObject
            {
                ["exitCode"] = result.ExitCode,
                ["stdout"] = Redact(result.Output, masks),
                ["stderr"] = Redact(result.Error, masks),
                ["stdoutTruncated"] = result.Output is null,
                ["stderrTruncated"] = result.Error is null
            };
        }
        finally
        {
            if (directory is not null)
            {
                // Never recursively delete a tree a child process could have populated.
                foreach (var path in paths)
                {
                    try { File.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                // A failed cleanup must be visible to the caller.
                directory.Delete();
            }
        }
    }

    internal static async Task<byte[]> CaptureAsync(JsonObject args, string workingDirectory, CancellationToken ct)
    {
        var result = await ExecuteAsync(CreateStartInfo(args, workingDirectory), args, null, capture: true, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Secret producer returned a nonzero exit code. Nothing was imported.");
        return result.Output ?? throw new InvalidOperationException("Secret producer exceeded the 8 MiB stdout limit.");
    }

    private static ProcessStartInfo CreateStartInfo(JsonObject args, string workingDirectory)
    {
        var executable = args["executable"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(executable) || executable.AsSpan().Contains('\0'))
            throw new ArgumentException("A valid executable is required.");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetFullPath(workingDirectory),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment.Remove("MT_API_KEY");
        start.Environment.Remove("MT_TOKEN");
        start.Environment.Remove("TLBX_MCP_BOOTSTRAP");
        foreach (var item in args["arguments"]?.AsArray() ?? [])
        {
            if (item?.GetValue<string>() is not { } arg || arg.AsSpan().Contains('\0'))
                throw new ArgumentException("Arguments must be strings without NUL.");
            start.ArgumentList.Add(arg);
        }
        return start;
    }

    private static async Task<(int ExitCode, byte[]? Output, byte[]? Error)> ExecuteAsync(
        ProcessStartInfo start, JsonObject args, byte[]? stdin, bool capture, CancellationToken ct)
    {
        var seconds = args["timeoutSeconds"]?.GetValue<int>() ?? 60;
        if (seconds is < 1 or > 600) throw new ArgumentException("timeoutSeconds must be between 1 and 600.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the caller's process.");
        try
        {
            var output = DrainAsync(process.StandardOutput.BaseStream, capture ? CaptureLimit : OutputLimit, timeout.Token);
            var error = DrainAsync(process.StandardError.BaseStream, capture ? 0 : OutputLimit, timeout.Token);
            var input = WriteInputAsync(process, stdin, timeout.Token);
            await Task.WhenAll(output, error, input, process.WaitForExitAsync(timeout.Token))
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
            }
            if (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                throw new TimeoutException("The secret process timed out.");
            throw;
        }
    }

    private static async Task WriteInputAsync(Process process, byte[]? input, CancellationToken ct)
    {
        // Signal EOF even for commands with no input. The caller owns the Process.
        try
        {
            if (input is not null) await process.StandardInput.BaseStream.WriteAsync(input, ct).ConfigureAwait(false);
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    private static async Task<byte[]?> DrainAsync(Stream source, int limit, CancellationToken ct)
    {
        using var retained = new MemoryStream();
        var buffer = new byte[16384];
        var overflow = false;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (retained.Length + read > limit) overflow = true;
            if (!overflow) retained.Write(buffer, 0, read);
        }
        // Never return a prefix that could end in the middle of a secret.
        return overflow ? null : retained.ToArray();
    }

    private static string Redact(byte[]? output, HashSet<string> masks)
    {
        if (output is null) return "";
        var text = Encoding.UTF8.GetString(output);
        foreach (var mask in masks.Where(m => m.Length > 0 && m.Length <= text.Length).OrderByDescending(m => m.Length))
            text = text.Replace(mask, "█", StringComparison.Ordinal);
        return text;
    }
}
