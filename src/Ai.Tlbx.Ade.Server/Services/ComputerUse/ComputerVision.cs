using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed partial class ComputerUseService
{
    // One recent observation per session. Fingerprints, never source pixels, survive a call.
    private sealed record VisionFrame(string Id, string? Window, int? Monitor, ComputerRect? Region,
        string? Language, ComputerRect Bounds, byte[] Hash, List<ComputerUiNode> Nodes,
        ComputerOcrResult Ocr, DateTimeOffset Created);

    private static bool SameArea(ComputerRect? a, ComputerRect? b) =>
        a?.X == b?.X && a?.Y == b?.Y && a?.Width == b?.Width && a?.Height == b?.Height;

    private static bool Inside(ComputerRect b, int x, int y) =>
        x >= b.X && y >= b.Y && x < (long)b.X + b.Width && y < (long)b.Y + b.Height;

    private static bool SameNode(ComputerUiNode a, ComputerUiNode b) =>
        a.Name == b.Name && a.ControlType == b.ControlType && a.IsEnabled == b.IsEnabled &&
        a.CenterX == b.CenterX && a.CenterY == b.CenterY;

    private static string? MatchText(VisionFrame frame, string[]? terms)
    {
        if (terms is null) return null;
        return terms.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) &&
            (frame.Ocr.FullText.Contains(t, StringComparison.OrdinalIgnoreCase) ||
             frame.Nodes.Exists(n => n.Name.Contains(t, StringComparison.OrdinalIgnoreCase))));
    }

    private static List<ComputerUiNode> MergeAnchors(ComputerRect bounds, List<ComputerUiNode> controls, ComputerOcrResult ocr)
    {
        var nodes = new List<ComputerUiNode>();
        foreach (var control in controls)
        {
            if (string.IsNullOrWhiteSpace(control.Name) || !Inside(bounds, control.CenterX, control.CenterY) ||
                control.Name.Length > 240 || nodes.Exists(n => SameNode(n, control))) continue;
            nodes.Add(control);
        }
        foreach (var line in ocr.Lines)
        {
            if (nodes.Count >= 300) break;
            if (line.Confidence < 30 || string.IsNullOrWhiteSpace(line.Text) ||
                !Inside(bounds, line.CenterX, line.CenterY) ||
                nodes.Exists(n => (Inside(n.Bounds, line.CenterX, line.CenterY) || Inside(line.Bounds, n.CenterX, n.CenterY))
                    && string.Equals(n.Name.Trim(), line.Text.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            nodes.Add(new ComputerUiNode
            {
                ControlType = "ocr", Name = line.Text, Bounds = line.Bounds,
                CenterX = line.CenterX, CenterY = line.CenterY
            });
        }
        nodes = nodes.OrderBy(n => n.CenterY).ThenBy(n => n.CenterX).ToList();
        for (var i = 0; i < nodes.Count; i++) nodes[i].Mark = i + 1;
        return nodes;
    }

    private async Task<RawScreenCapture> ObservePixelsAsync(SessionComputerState state, string? window,
        int? monitor, ComputerRect? region, CancellationToken ct)
    {
        var backend = ResolveBackend(state);
        await EnsureWindowNotProtectedAsync(state, backend, window, ct).ConfigureAwait(false);
        var raw = await backend.CaptureAsync(monitor, window, false, region, ct).ConfigureAwait(false);
        await RedactProtectedWindowsIfNeededAsync(state, backend, raw, window, ct).ConfigureAwait(false);
        return raw;
    }

    private static async Task<List<ComputerUiNode>> ControlsAsync(IComputerUseBackend backend, string? window, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(window)) return [];
        try { return await backend.GetUiTreeAsync(window, 80, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or NotSupportedException) { return []; }
    }

    // Fingerprint narrow horizontal strips. Rescan full-width lines around changes so
    // a new word does not split a label or leave half of an old sentence cached.
    private const int StripHeight = 32;

    private static byte[] Strips(RawScreenCapture raw)
    {
        var count = (raw.Height + StripHeight - 1) / StripHeight;
        var hashes = new byte[count * SHA256.HashSizeInBytes];
        var stride = raw.Width * 4 * StripHeight;
        for (var i = 0; i < count; i++)
            SHA256.HashData(raw.Rgba.AsSpan(i * stride, Math.Min(stride, raw.Rgba.Length - i * stride)),
                hashes.AsSpan(i * SHA256.HashSizeInBytes));
        return hashes;
    }

    private static ComputerRect ChangedLines(RawScreenCapture raw, byte[] hash, VisionFrame? old)
    {
        var full = new ComputerRect { Width = raw.Width, Height = raw.Height };
        if (old is null || hash.Length != old.Hash.Length || raw.Height < 400) return full;
        var top = raw.Height;
        var bottom = 0;
        for (var i = 0; i < hash.Length; i += SHA256.HashSizeInBytes)
        {
            if (hash.AsSpan(i, SHA256.HashSizeInBytes).SequenceEqual(old.Hash.AsSpan(i, SHA256.HashSizeInBytes))) continue;
            var y = i / SHA256.HashSizeInBytes * StripHeight;
            top = Math.Min(top, y);
            bottom = y + StripHeight;
        }
        if (bottom == 0) return full;
        top = Math.Max(0, top - StripHeight);
        bottom = Math.Min(raw.Height, bottom + StripHeight);
        foreach (var line in old.Ocr.Lines.OrderBy(l => l.Bounds.Y))
        {
            var start = line.Bounds.Y - raw.ScreenBounds.Y;
            var end = start + line.Bounds.Height;
            if (start < bottom && end > top)
            {
                top = Math.Max(0, Math.Min(top, start - 3));
                bottom = Math.Min(raw.Height, Math.Max(bottom, end + 3));
            }
        }
        return bottom - top > raw.Height * 0.65 ? full :
            new ComputerRect { Width = raw.Width, Y = top, Height = bottom - top };
    }

    private async Task<VisionFrame> AnalyzeAsync(IComputerUseBackend backend, RawScreenCapture raw, ComputerSeeRequest request,
        VisionFrame? previous, CancellationToken ct)
    {
        var hash = Strips(raw);
        if (previous is not null && (previous.Window != request.WindowId || previous.Monitor != request.MonitorIndex ||
            previous.Language != request.Language || !SameArea(previous.Bounds, raw.ScreenBounds) ||
            !SameArea(previous.Region, request.Region()) || previous.Ocr.Error is not null ||
            DateTimeOffset.UtcNow - previous.Created > TimeSpan.FromSeconds(60))) previous = null;
        if (previous is not null && hash.AsSpan().SequenceEqual(previous.Hash)) return previous;

        var controls = ControlsAsync(backend, request.WindowId, ct);
        var crop = ChangedLines(raw, hash, previous);
        var bounds = new ComputerRect { X = raw.ScreenBounds.X, Y = raw.ScreenBounds.Y + crop.Y, Width = crop.Width, Height = crop.Height };
        var pixels = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, crop);
        var ocr = await RunOcrOnRgbaAsync(pixels, crop.Width, crop.Height, bounds, request.Language, 11, ct).ConfigureAwait(false);
        if (previous is not null && crop.Height < raw.Height && ocr.Error is null)
        {
            ocr.Lines.AddRange(previous.Ocr.Lines.Where(line => line.Bounds.Y + line.Bounds.Height <= bounds.Y ||
                line.Bounds.Y >= bounds.Y + bounds.Height));
            ocr.Lines = ocr.Lines.OrderBy(n => n.CenterY).ThenBy(n => n.CenterX).ToList();
            ocr.FullText = string.Join('\n', ocr.Lines.Select(n => n.Text));
            ocr.CaptureBounds = raw.ScreenBounds;
        }
        ocr.Words.Clear();
        var nodes = MergeAnchors(raw.ScreenBounds, await controls.ConfigureAwait(false), ocr);
        return new VisionFrame(Guid.NewGuid().ToString("N")[..12], request.WindowId, request.MonitorIndex,
            request.Region(), request.Language, raw.ScreenBounds, hash, nodes, ocr, DateTimeOffset.UtcNow);
    }

    internal async Task<ComputerVisionResult> SeeAsync(string? sessionId, ComputerSeeRequest request,
        bool requireApproval, CancellationToken ct)
    {
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Inspect the screen and read visible text", request.Reason, ct).ConfigureAwait(false);
        using var exec = BeginExecution(sessionId, state, "see", ct);
        VisionFrame? previous;
        lock (state.Sync) previous = state.Latest;
        var raw = await ObservePixelsAsync(state, request.WindowId, request.MonitorIndex, request.Region(), exec.Token).ConfigureAwait(false);
        var frame = await AnalyzeAsync(ResolveBackend(state), raw, request, previous, exec.Token).ConfigureAwait(false);
        var fail = MatchText(frame, request.Fail);
        var success = MatchText(frame, request.Expect);
        var status = fail is not null ? "failed" : success is not null ? "matched" :
            request.Expect is { Length: > 0 } ? "missing" : ReferenceEquals(previous, frame) ? "unchanged" : "ready";
        var diff = request.Diff && previous is not null && previous.Window == frame.Window && SameArea(previous.Bounds, frame.Bounds);
        var nodes = diff ? frame.Nodes.Where(n => !previous!.Nodes.Exists(p => SameNode(p, n))).ToList() : frame.Nodes;
        var lines = nodes.Take(100).Select(n => string.Create(CultureInfo.InvariantCulture,
            $"#{n.Mark} {n.CenterX},{n.CenterY} {n.ControlType}{(n.IsEnabled ? "" : " disabled")} {n.Name.ReplaceLineEndings(" ")}"));
        var summary = string.Join('\n', lines);
        if (nodes.Count > 100) summary += "\n… narrow area for remaining anchors";
        List<ComputerMcpImagePayload>? images = null;
        var b = frame.Bounds;
        if (request.Image && (!diff || !ReferenceEquals(previous, frame)))
        {
            if (diff)
            {
                var clip = ChangedLines(raw, frame.Hash, previous);
                b = new ComputerRect { X = b.X, Y = b.Y + clip.Y, Width = clip.Width, Height = clip.Height };
                raw = raw with { Rgba = ComputerUseImageProcessor.CropRgba(raw.Rgba, raw.Width, raw.Height, clip),
                    Height = clip.Height, ScreenBounds = b };
            }
            ComputerUseImageProcessor.DrawSetOfMarks(raw.Rgba, raw.Width, raw.Height, raw.ScreenBounds, nodes.Take(100).ToArray());
            var image = ComputerUseImageProcessor.CropScaleAndEncode(raw.Rgba, raw.Width, raw.Height, raw.ScreenBounds,
                null, null, Math.Clamp(request.MaxDimension, 256, 2048), "jpeg", 76);
            images = [new() { Data = Convert.ToBase64String(image.Bytes), MimeType = image.MimeType }];
        }
        lock (state.Sync)
        {
            exec.Token.ThrowIfCancellationRequested();
            state.Latest = frame;
        }
        return new ComputerVisionResult
        {
            Status = status, Frame = frame.Id, Match = fail ?? success, Text = summary, McpImages = images,
            Bounds = [b.X, b.Y, b.Width, b.Height], Ocr = frame.Ocr.Error ?? frame.Ocr.Engine
        };
    }

    private async Task<ComputerUiNode> ResolveAnchorAsync(SessionComputerState state, string? window,
        string? frameId, string target, CancellationToken ct)
    {
        VisionFrame? old;
        lock (state.Sync) old = state.Latest;
        var numbered = target.StartsWith('#', StringComparison.Ordinal);
        if (numbered && frameId is null) throw new ArgumentException("Supply frame from computer_see for a numbered anchor.");
        if (frameId is not null && (old is null || old.Id != frameId || old.Window != window ||
            DateTimeOffset.UtcNow - old.Created > TimeSpan.FromMinutes(2)))
            throw new InvalidOperationException("Stale frame or different window. Refresh computer_see.");
        var request = new ComputerSeeRequest { WindowId = window };
        ComputerUiNode? original = null;
        if (frameId is not null && old is not null)
        {
            request.MonitorIndex = old.Monitor;
            request.Language = old.Language;
            if (old.Region is { } r) request.Area = [r.X, r.Y, r.Width, r.Height];
            if (numbered)
            {
                if (!int.TryParse(target.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var mark) ||
                    (original = old.Nodes.Find(n => n.Mark == mark)) is null)
                    throw new ArgumentException("Unknown anchor.");
                target = original.Name;
            }
        }
        var raw = await ObservePixelsAsync(state, window, request.MonitorIndex, request.Region(), ct).ConfigureAwait(false);
        var backend = ResolveBackend(state);
        var frame = await AnalyzeAsync(backend, raw, request, old, ct).ConfigureAwait(false);
        var matches = frame.Nodes.Where(n => string.Equals(n.Name.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var hit = original is not null && ReferenceEquals(frame, old) ? original :
            matches.Count == 1 ? matches[0] : throw new InvalidOperationException("Anchor absent or ambiguous. Refresh computer_see.");
        if (!hit.IsEnabled || (original is not null && original.ControlType != hit.ControlType))
            throw new InvalidOperationException("Anchor disabled or changed.");
        if (!string.IsNullOrEmpty(window) && !string.Equals(window, await backend.GetFocusedWindowIdAsync(ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Target lost focus.");
        return hit;
    }

    private sealed class VisionWatch
    {
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<ComputerVisionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Cancel()
        {
            if (!Result.Task.IsCompleted) Stop.Cancel();
        }
    }

    internal async Task<ComputerVisionResult> WatchAsync(string? sessionId, ComputerWatchRequest request,
        bool requireApproval, SessionTelemetryService telemetry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("Session required.");
        var state = await EnsureAuthorizedAsync(sessionId, requireApproval, "Watch a window for changes", request.Reason, ct).ConfigureAwait(false);
        VisionWatch watch;
        lock (state.Sync)
        {
            if (request.Action is "status" or "stop")
            {
                if (state.Watch is null) return new() { Status = "idle" };
                watch = state.Watch;
                if (request.Action == "stop") watch.Cancel();
            }
            else
            {
                if (request.Action is not (null or "start") || string.IsNullOrWhiteSpace(request.WindowId) ||
                    request.Until is not { Length: > 0 } && request.Fail is not { Length: > 0 })
                    throw new ArgumentException("Start requires windowId and until or fail terms.");
                if (state.Watch is { Result.Task.IsCompleted: false })
                    throw new InvalidOperationException("Watch active. Stop it first.");
                if (requireApproval && state.ApprovalState != "approved") throw new InvalidOperationException("Approval revoked.");
                watch = new VisionWatch();
                state.Watch = watch;
                _ = ObserveUntilAsync(sessionId, state, request, watch, telemetry);
            }
        }
        if (!watch.Result.Task.IsCompleted && request.WaitMs > 0)
        {
            try { return await watch.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(30000, request.WaitMs)), ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        return watch.Result.Task.IsCompleted ? await watch.Result.Task.ConfigureAwait(false) : new() { Status = "watching" };
    }

    private async Task ObserveUntilAsync(string sessionId, SessionComputerState state, ComputerWatchRequest request,
        VisionWatch watch, SessionTelemetryService telemetry)
    {
        await Task.Yield();
        var result = new ComputerVisionResult { Status = "timeout" };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(watch.Stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.Seconds, 1, 600)));
            using var exec = BeginExecution(sessionId, state, "watch", timeout.Token);
            var view = new ComputerSeeRequest { WindowId = request.WindowId, Area = request.Area, Language = request.Language };
            VisionFrame? last = null;
            var delay = 250;
            while (IsGlobalEnabled)
            {
                exec.Token.ThrowIfCancellationRequested();
                var raw = await ObservePixelsAsync(state, view.WindowId, null, view.Region(), exec.Token).ConfigureAwait(false);
                var frame = await AnalyzeAsync(ResolveBackend(state), raw, view, last, exec.Token).ConfigureAwait(false);
                var fail = MatchText(frame, request.Fail);
                var match = fail ?? MatchText(frame, request.Until);
                if (match is not null)
                {
                    result = new() { Status = fail is null ? "matched" : "failed", Match = match };
                    break;
                }
                if (frame.Ocr.Error is not null && frame.Nodes.Count == 0) throw new InvalidOperationException(frame.Ocr.Error);
                delay = ReferenceEquals(last, frame) ? Math.Min(delay + 150, 1500) : 250;
                last = frame;
                await Task.Delay(delay, exec.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { result = new() { Status = "error", Text = ex.Message }; }
        finally
        {
            lock (state.Sync)
            {
                if (watch.Stop.IsCancellationRequested) result = new() { Status = "stopped" };
                watch.Result.TrySetResult(result);
                watch.Stop.Dispose();
            }
        }
        if (result.Status != "stopped")
        {
            try { telemetry.TryPublishAdHocNotification(sessionId, "Computer Use", $"Watch: {result.Status}"); }
            catch (InvalidOperationException) { /* Session closed. */ }
        }
    }

    private async Task WaitForObservationAsync(SessionComputerState state, string? window, int? monitor,
        ComputerActionStep step, ComputerRect? region, CancellationToken ct)
    {
        var stable = step.Action == "stable";
        var timer = Stopwatch.StartNew();
        var limit = Math.Clamp(step.WaitTimeoutMs ?? 5000, 200, 30000);
        byte[]? lastHash = null;
        var unchanged = 0;
        var target = step.Text;
        if (!stable && string.IsNullOrWhiteSpace(target)) throw new ArgumentException("Expected text required.");
        while (timer.ElapsedMilliseconds < limit)
        {
            var raw = await ObservePixelsAsync(state, window, monitor, region, ct).ConfigureAwait(false);
            var hash = SHA256.HashData(raw.Rgba);
            if (hash.AsSpan().SequenceEqual(lastHash))
            {
                if (stable && ++unchanged >= 2) return;
            }
            else
            {
                unchanged = 0;
                lastHash = hash;
                if (!stable)
                {
                    var controls = await ControlsAsync(ResolveBackend(state), window, ct).ConfigureAwait(false);
                    if (controls.Exists(n => Inside(raw.ScreenBounds, n.CenterX, n.CenterY) && n.Name.Contains(target!, StringComparison.OrdinalIgnoreCase))) return;
                    var text = await RunOcrOnRgbaAsync(raw.Rgba, raw.Width, raw.Height, raw.ScreenBounds, step.OcrLanguage, 11, ct).ConfigureAwait(false);
                    if (text.Error is not null) throw new InvalidOperationException(text.Error);
                    if (text.FullText.Contains(target!, StringComparison.OrdinalIgnoreCase)) return;
                }
            }
            await Task.Delay(stable ? 120 : 250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(stable ? "Screen did not settle." : "Expected text not found.");
    }
}
