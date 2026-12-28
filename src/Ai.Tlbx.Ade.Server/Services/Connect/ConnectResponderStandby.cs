using System.Diagnostics;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// After a browser signs in, prepare at most one unused process for its next
/// connection. Every peer still gets fresh ICE credentials, keys and login checks.
/// </summary>
internal sealed class ConnectResponderStandby(string settingsDirectory, CancellationToken lifetime) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private Reservation? _next;
    private bool _disposed;

    private sealed class Reservation
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Work { get; set; } = Task.CompletedTask;
        public Process? Child { get; set; }
        public bool Claimed { get; set; }
    }

    public void Prepare()
    {
        lock (_gate)
        {
            if (_disposed || _next is not null || lifetime.IsCancellationRequested) return;
            var reservation = new Reservation();
            _next = reservation;
            reservation.Work = Task.Run(() => PrepareAsync(reservation), CancellationToken.None);
        }
    }

    public Process? TryTake()
    {
        Process? claimed = null;
        lock (_gate)
        {
            if (_disposed || _next is not { Child: { } child } reservation) return null;
            reservation.Claimed = !child.HasExited && !lifetime.IsCancellationRequested;
            _next = null;
            reservation.Finished.TrySetResult();
            if (reservation.Claimed) claimed = child;
        }
        // Immediately replenish the warm standby worker in the background so retries
        // or back-to-back reconnects never pay a cold .NET + native DLL startup stall.
        if (claimed is not null) Prepare();
        return claimed;
    }

    private async Task PrepareAsync(Reservation reservation)
    {
        Process? child = null;
        try
        {
            var start = ConnectWebRtcTransport.StartInfo();
            start.Environment[SettingsService.TlbxSettingsDirectoryEnvironmentVariable] = settingsDirectory;
            child = Process.Start(start);
            if (child is null) return;
            lock (_gate) reservation.Child = child;
            await reservation.Finished.Task.WaitAsync(TimeSpan.FromMinutes(60), lifetime);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // An unavailable or expired spare leaves ordinary on-demand startup intact.
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_next, reservation)) _next = null;
            }
            if (child is not null && !reservation.Claimed)
            {
                using (child) await ConnectWebRtcTransport.StopWorkerAsync(child).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? work;
        lock (_gate)
        {
            _disposed = true;
            work = _next?.Work;
            _next?.Finished.TrySetResult();
        }
        if (work is not null) await work;
    }
}
