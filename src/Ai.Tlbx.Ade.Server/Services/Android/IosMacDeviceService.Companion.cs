using System.Diagnostics;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed partial class IosMacDeviceService : IDisposable
{
    // The global idb companion can keep a dead framebuffer after a two-display
    // simulator reboots. Own a local socket bound to that boot only. Never
    // disconnect a companion another developer tool may still be using.
    private readonly Dictionary<string, SimulatorCompanion> _companions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _companionGate = new(1, 1);

    private async Task<string> RunIdbAsync(string[] args, CancellationToken ct)
    {
        var idb = RequireIdb();
        var index = Array.IndexOf(args, "--udid");
        if (index >= 0 && index + 1 < args.Length && SupportsHinge(SimulatorPrefix + args[index + 1]))
        {
            var binary = Path.Combine(Path.GetDirectoryName(idb)!, "idb_companion");
            if (File.Exists(binary))
            {
                var socket = await GetCompanionSocketAsync(binary, args[index + 1], ct).ConfigureAwait(false);
                args = ["--companion", socket, .. args];
            }
        }
        return await RunProcessTextAsync(idb, args, IdbTimeout, ct).ConfigureAwait(false);
    }

    private async Task<string> GetCompanionSocketAsync(string binary, string udid, CancellationToken ct)
    {
        await _companionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_companions.TryGetValue(udid, out var existing))
            {
                if (existing.Running) return existing.Socket;
                _companions.Remove(udid);
                existing.Dispose();
            }
            // The gate prevents other requests from seeing the entry until startup completes.
            _companions.Add(udid, new SimulatorCompanion());
            var companion = _companions[udid];
            try
            {
                await companion.StartAsync(binary, udid, ct).ConfigureAwait(false);
                return companion.Socket;
            }
            catch
            {
                _companions.Remove(udid);
                companion.Dispose();
                throw;
            }
        }
        finally
        {
            _companionGate.Release();
        }
    }

    public void Dispose()
    {
        foreach (var companion in _companions.Values) companion.Dispose();
        _companionGate.Dispose();
        _discoveryGate.Dispose();
    }

    private sealed class SimulatorCompanion : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tlbx-idb-");
        private readonly Process _process = new();
        private bool _started;
        public string Socket => Path.Combine(_directory.FullName, "device.sock");
        public bool Running => _started && !_process.HasExited;

        public async Task StartAsync(string binary, string udid, CancellationToken ct)
        {
            _process.StartInfo = CreateProcessInfo(binary, ["--udid", udid, "--only", "simulator", "--grpc-domain-sock", Socket,
                "--terminate-offline", "1", "--idle-shutdown-time", "90"]);
            _started = _process.Start();
            if (!_started) throw new AdbProtocolException("Failed to start idb_companion.");
            _process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(IdbTimeout);
            try
            {
                // idb_companion publishes the endpoint only after it starts listening.
                if (await _process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is null)
                    throw new AdbProtocolException("idb_companion stopped before opening the simulator connection.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AdbProtocolException("Timed out connecting to the iOS Simulator.");
            }
        }

        public void Dispose()
        {
            try { if (Running) _process.Kill(); }
            catch (InvalidOperationException) { /* Already terminated on shutdown. */ }
            _process.Dispose();
            try
            {
                File.Delete(Socket);
                _directory.Delete();
            }
            catch (IOException) { /* The companion can remove its own socket on exit. */ }
        }
    }
}
