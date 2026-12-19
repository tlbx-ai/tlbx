using System.Diagnostics;
using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal static class UnixCaptureProcess
{
    internal static async Task<byte[]> ReadPngAsync(string command, string[] arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start '{command}'.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var stop = timeout.Token.Register(static state =>
        {
            try { ((Process)state!).Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }, process);

        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        using var png = new MemoryStream();
        var output = process.StandardOutput.BaseStream;
        var buffer = new byte[65536];
        int read;
        while ((read = await output.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (png.Length + read > 128L * 1024 * 1024)
            {
                await timeout.CancelAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Screen capture exceeds the 128 MiB PNG limit.");
            }
            png.Write(buffer, 0, read);
        }
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0 || png.Length == 0)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{command} returned no usable capture (exit {process.ExitCode}): {error.Trim()}"));
        }
        return png.ToArray();
    }
}
