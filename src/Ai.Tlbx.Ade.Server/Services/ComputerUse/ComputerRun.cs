using System.Text;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using System.Buffers.Binary;
#if WINDOWS
using System.IO.Pipes;
#endif

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed class ComputerRunRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public string Window { get; set; } = "terminal";
    public string? Run { get; set; }
    public string? Until { get; set; }
    public string? Fail { get; set; }
    public int Seconds { get; set; } = 60;
    public int WaitMs { get; set; } = 10000;
    public string? Action { get; set; }
}

public sealed partial class ComputerUseService
{
    internal async Task<ComputerVisionResult> RunTerminalAsync(string? sessionId, ComputerRunRequest request,
        SessionTelemetryService telemetry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("Session required.");
        var state = await EnsureAuthorizedAsync(sessionId, true, "Run a terminal command", request.Reason, ct).ConfigureAwait(false);
        lock (state.Sync)
        {
            if (state.RemoteBackend is not null)
                throw new InvalidOperationException("computer_run launches a local desktop terminal and is not available while connected to a remote VNC/RDP session. Use hotkeys or GUI actions via computer_do on the remote desktop.");
        }
        var slot = request.Window;
        if (string.IsNullOrEmpty(slot) || slot.Length > 24 || slot.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') ||
            request.Seconds is < 1 or > 600 || request.WaitMs is < 0 or > 30000)
            throw new ArgumentException("Invalid window name, seconds or waitMs.");
        VisionWatch job;
        lock (state.Sync)
        {
            if (state.ApprovalState != "approved") throw new InvalidOperationException("Approval revoked.");
            state.Runs.TryGetValue(slot, out var previous);
            if (request.Action is "status" or "stop")
            {
                if (previous is null) return new() { Status = "idle" };
                job = previous;
                if (request.Action == "stop") job.Cancel();
            }
            else
            {
                if (request.Action is not (null or "start") || string.IsNullOrWhiteSpace(request.Run) ||
                    request.Run.Length > 32768 || request.Until?.Length > 256 || request.Fail?.Length > 256)
                    throw new ArgumentException("Supply run (up to 32768 characters) and optional matches up to 256 characters.");
                if (previous is { Result.Task.IsCompleted: false }) throw new InvalidOperationException("Window busy. Poll status or stop first.");
                if (previous is null && state.Runs.Count >= 4)
                {
                    var free = state.Runs.FirstOrDefault(pair => pair.Value.Result.Task.IsCompleted).Key;
                    if (free is null) throw new InvalidOperationException("Four terminal commands already active.");
                    state.Runs.Remove(free);
                }
                job = new VisionWatch();
                state.Runs[slot] = job;
                _ = RunAndNotifyAsync(sessionId, state, request, job, telemetry);
            }
        }
        try { return await job.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(request.WaitMs), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return new() { Status = "running" }; }
    }

    private async Task RunAndNotifyAsync(string sessionId, SessionComputerState state, ComputerRunRequest request,
        VisionWatch job, SessionTelemetryService telemetry)
    {
        await Task.Yield();
        ComputerVisionResult result;
        try
        {
            using var exec = BeginExecution(sessionId, state, "terminal", job.Stop.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(exec.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(request.Seconds));
#if WINDOWS
            if (OperatingSystem.IsWindows())
                result = await ExecuteVisibleAsync(request, timeout.Token).ConfigureAwait(false);
            else
#endif
            {
                await using var terminal = await ComputerTerminalClient.OpenAsync(request.Window, timeout.Token).ConfigureAwait(false);
                result = await ExchangeTerminalAsync(terminal, request, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { result = new() { Status = "timeout" }; }
        catch (Exception ex) { result = new() { Status = "error", Text = ex.Message }; }
        lock (state.Sync)
        {
            if (job.Stop.IsCancellationRequested) result = new() { Status = "stopped" };
            job.Result.TrySetResult(result);
            job.Stop.Dispose();
        }
        if (result.Status != "stopped")
        {
            try { telemetry.TryPublishAdHocNotification(sessionId, "Computer Use", $"Terminal {request.Window}: {result.Status}"); }
            catch (InvalidOperationException) { }
        }
    }

#if WINDOWS
    // Only the bootstrap and random rendezvous values are passed to wt. The command travels over the pipe.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task<ComputerVisionResult> ExecuteVisibleAsync(ComputerRunRequest request, CancellationToken ct)
    {
        var name = $"tlbx-run-{Guid.NewGuid():N}";
        var nonce = Guid.NewGuid().ToByteArray();
        using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, WindowsComputerUseBackend.BuildProtectedPipeSecurity(_settingsService));
        var script = $$"""
            $ErrorActionPreference='Stop'
            $p=[IO.Pipes.NamedPipeClientStream]::new('.','{{name}}',3,[IO.Pipes.PipeOptions]::Asynchronous)
            try {
              $p.Connect(8000)
              $p.Write([Convert]::FromBase64String('{{Convert.ToBase64String(nonce)}}'))
              $reader=[IO.BinaryReader]::new($p)
              $length=$reader.ReadInt32()
              if($length -lt 1 -or $length -gt 131072){throw 'Invalid command length'}
              $bytes=$reader.ReadBytes($length)
              if($bytes.Length -ne $length){throw 'Incomplete command'}
              $cmd=[Text.Encoding]::UTF8.GetString($bytes)
              [Console]::WriteLine("PS> $cmd")
              $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
              $start.UseShellExecute=$false
              $start.CreateNoWindow=$true
              $start.RedirectStandardInput=$start.RedirectStandardOutput=$start.RedirectStandardError=$true
              $start.StandardInputEncoding=$start.StandardOutputEncoding=$start.StandardErrorEncoding=[Text.UTF8Encoding]::new($false)
              $start.Arguments='-NoLogo -NoProfile -NonInteractive -Command "[Console]::InputEncoding=[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);$ErrorActionPreference=''Stop'';$PSStyle.OutputRendering=''PlainText'';$global:LASTEXITCODE=0; & ([scriptblock]::Create([Console]::In.ReadToEnd())) *>&1 | Out-String -Stream -Width 180; exit $global:LASTEXITCODE"'
              $child=[Diagnostics.Process]::Start($start)
              $child.StandardInput.Write($cmd)
              $child.StandardInput.Close()
              $writer=[IO.BinaryWriter]::new($p)
              $disconnect=$p.ReadAsync([byte[]]::new(1),0,1)
              $streams=@($child.StandardOutput,$child.StandardError)
              $buffers=@{}
              $pending=@{}
              foreach($i in 0,1){
                $buffers[$i]=[char[]]::new(4096)
                $pending[$i]=$streams[$i].ReadAsync($buffers[$i],0,4096)
              }
              while($pending.Count -or !$child.HasExited){
                if($disconnect.IsCompleted){return}
                $ready=$false
                foreach($i in 0,1){
                  if(!$pending[$i].IsCompleted){continue}
                  $ready=$true
                  $n=$pending[$i].GetAwaiter().GetResult()
                  if(!$n){$pending.Remove($i);continue}
                  $text=[string]::new($buffers[$i],0,$n)
                  [Console]::Write($text)
                  $bytes=[Text.Encoding]::UTF8.GetBytes($text)
                  $writer.Write([int]$bytes.Length)
                  $writer.Write($bytes)
                  $pending[$i]=$streams[$i].ReadAsync($buffers[$i],0,4096)
                }
                if(!$ready){[Threading.Thread]::Sleep(20)}
              }
              if($child.ExitCode){
                $bytes=[Text.Encoding]::UTF8.GetBytes("Exit code $($child.ExitCode)")
                $writer.Write([int]$bytes.Length)
                $writer.Write($bytes)
                $writer.Write([int]-1)
              }else{$writer.Write([int]0)}
            } finally {
              if($child){if(!$child.HasExited){$child.Kill($true)};$child.Dispose()}
              $p.Dispose()
            }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        ct.ThrowIfCancellationRequested();
        await _backend.LaunchAppAsync("wt.exe", $"-w new new-tab --title \"tlbx {request.Window}\" --suppressApplicationTitle pwsh.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}", null, ct).ConfigureAwait(false);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(12));
            var proof = new byte[nonce.Length];
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(proof, connect.Token).ConfigureAwait(false);
            if (!proof.AsSpan().SequenceEqual(nonce)) throw new InvalidOperationException("Unexpected terminal client.");
        }
        return await ExchangeTerminalAsync(pipe, request, ct).ConfigureAwait(false);
    }
#endif

    private static async Task<ComputerVisionResult> ExchangeTerminalAsync(
        Stream pipe, ComputerRunRequest request, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(request.Run!);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        const int limit = 16384;
        var output = new StringBuilder();
        var buffer = new byte[65536];
        bool failure = false, matched = false;
        var overlap = Math.Max(0, Math.Max(request.Until?.Length ?? 0, request.Fail?.Length ?? 0) - 1);
        var tail = string.Empty;
        while (true)
        {
            await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (count is 0 or -1)
            {
                var status = failure || count == -1 ? "failed" : matched ? "matched" : string.IsNullOrEmpty(request.Until) ? "completed" : "missing";
                return new() { Status = status, Text = output.ToString().TrimEnd(), Match = failure ? request.Fail : matched ? request.Until : null };
            }
            if (count < 0 || count > buffer.Length) throw new InvalidOperationException("Invalid terminal frame.");
            await pipe.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            var line = Encoding.UTF8.GetString(buffer, 0, count);
            var combined = tail + line;
            failure |= !string.IsNullOrEmpty(request.Fail) && combined.Contains(request.Fail, StringComparison.OrdinalIgnoreCase);
            matched |= !string.IsNullOrEmpty(request.Until) && combined.Contains(request.Until, StringComparison.OrdinalIgnoreCase);
            tail = combined[Math.Max(0, combined.Length - overlap)..];
            if (output.Length < limit)
            {
                output.Append(line.AsSpan(0, Math.Min(limit - output.Length, line.Length)));
                if (output.Length == limit) output.Append("… [output limit]");
            }
        }
    }
}
