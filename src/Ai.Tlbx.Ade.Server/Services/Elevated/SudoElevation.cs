using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Common.Logging;

namespace Ai.Tlbx.Ade.Server.Services.Elevated;

/// <summary>
/// Runs approved commands through sudo when tlbx itself is an unprivileged process.
/// Agents share that user account, so nothing between approval and execution may live in a
/// user-writable file: the script travels over stdin into a root-only directory. An unprivileged
/// parent cannot signal root processes either, so closing stdin tells the runner to stop the command.
/// </summary>
internal sealed class SudoElevation : ISudoElevation
{
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    // Arguments: marker, script length, script extension, working directory, interpreter, interpreter args.
    // Everything before the marker is discarded, because sudo leaves the password unread when it needs none.
    internal static readonly string RunnerScript = """
        marker=$1 length=$2 extension=$3 directory=$4
        shift 4
        line=
        until [ "$line" = "$marker" ]; do IFS= read -r line || exit 125; done
        line=
        PATH=/usr/sbin:/usr/bin:/sbin:/bin:$PATH
        HOME=~root
        export PATH HOME
        mask=$(umask)
        umask 077
        private=$(mktemp -d /tmp/tlbx-elevated.XXXXXXXX) || exit 125
        trap 'rm -rf "$private"' EXIT
        head -c "$length" > "$private/script$extension" || exit 125
        [ "$(wc -c < "$private/script$extension")" -eq "$length" ] || exit 125
        umask "$mask"
        [ -z "$directory" ] || cd "$directory" || exit 1
        stop_tree() {
            kill -STOP "$1"
            for descendant in $(ps -A -o pid= -o ppid= | awk -v parent="$1" '$2 == parent { print $1 }'); do
                stop_tree "$descendant"
            done
            kill -KILL "$1"
        }
        exec 3<&0
        "$@" "$private/script$extension" </dev/null 3<&- &
        command=$!
        { cat <&3; stop_tree "$command"; } >/dev/null 2>&1 &
        watcher=$!
        wait "$command"
        code=$?
        exec 2>/dev/null
        stop_tree "$watcher"
        exit "$code"
        """.ReplaceLineEndings("\n");

    private readonly string? _sudoPath;

    internal SudoElevation(string? sudoPath)
    {
        _sudoPath = sudoPath;
    }

    internal static SudoElevation Detect()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return new SudoElevation(null);
        }

        // Fixed locations only: a sudo found through PATH could be a password-stealing wrapper.
        return new SudoElevation(new[] { "/usr/bin/sudo", "/run/wrappers/bin/sudo" }.FirstOrDefault(File.Exists));
    }

    public bool IsAvailable => _sudoPath is not null;

    public async Task<string?> VerifyAsync(string? password, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(VerifyTimeout);
        using var process = Start(password, ["/bin/sh", "-c", ":"]);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await WriteAsync(process, password, [], timeout.Token).ConfigureAwait(false);
            CloseInput(process);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            var message = await stderr.ConfigureAwait(false);
            if (process.ExitCode == 0) return null;
            return message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
                ?? string.Create(CultureInfo.InvariantCulture, $"sudo exited with code {process.ExitCode}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            CloseInput(process);
            throw new TimeoutException("sudo did not answer in time.");
        }
    }

    public async Task<ElevatedExecutionService.ProcessRunOutcome> RunAsync(string? password, SudoCommand command, CancellationToken ct)
    {
        var marker = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var process = Start(password,
        [
            "/bin/sh", "-c", RunnerScript, "tlbx-elevated",
            marker,
            command.Script.Length.ToString(CultureInfo.InvariantCulture),
            command.ScriptExtension,
            command.WorkingDirectory ?? string.Empty,
            command.Interpreter,
            .. command.InterpreterArgs,
        ]);
        var stdout = ElevatedExecutionService.ReadBoundedAsync(process.StandardOutput, ct);
        var stderr = ElevatedExecutionService.ReadBoundedAsync(process.StandardError, ct);
        try
        {
            await WriteAsync(process, password, [.. Encoding.ASCII.GetBytes(marker + "\n"), .. command.Script], ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var (output, outputTruncated) = await stdout.ConfigureAwait(false);
            var (error, errorTruncated) = await stderr.ConfigureAwait(false);
            return new ElevatedExecutionService.ProcessRunOutcome(process.ExitCode, output, error, outputTruncated || errorTruncated);
        }
        catch (OperationCanceledException)
        {
            CloseInput(process);
            using var grace = new CancellationTokenSource(StopTimeout);
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Warn(() => "[Elevated] sudo command did not stop in time and may still be running.");
            }

            throw;
        }
    }

    // -k with a command ignores and never refreshes cached credentials, so an approval cannot be
    // reused by another process of the same user. -n never prompts for hosts that need no password.
    private Process Start(string? password, string[] command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _sudoPath ?? throw new InvalidOperationException("sudo is not available."),
            WorkingDirectory = "/",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in (string[])["-k", password is null ? "-n" : "-S", "-p", "", "--", .. command])
        {
            psi.ArgumentList.Add(arg);
        }

        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start sudo.");
    }

    private static async Task WriteAsync(Process process, string? password, byte[] payload, CancellationToken ct)
    {
        byte[] input = password is null ? payload : [.. Encoding.UTF8.GetBytes(password + "\n"), .. payload];
        try
        {
            var stream = process.StandardInput.BaseStream;
            await stream.WriteAsync(input, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // sudo exited before reading everything; its exit code and stderr carry the reason.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static void CloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
    }
}
