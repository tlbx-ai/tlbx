using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.ComputerUse;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ComputerUseTests
{
    [Fact]
    public void SectionAndGridResolutionComputesExactSubRects()
    {
        var (tl, tlLabel) = ComputerUseImageProcessor.ResolveSectionCrop(1920, 1080, "top-left", null);
        Assert.Equal("top-left", tlLabel);
        Assert.Equal(0, tl.X);
        Assert.Equal(0, tl.Y);
        Assert.Equal(960, tl.Width);
        Assert.Equal(540, tl.Height);

        var (br, brLabel) = ComputerUseImageProcessor.ResolveSectionCrop(1920, 1080, "bottom-right", null);
        Assert.Equal("bottom-right", brLabel);
        Assert.Equal(960, br.X);
        Assert.Equal(540, br.Y);
        Assert.Equal(960, br.Width);
        Assert.Equal(540, br.Height);

        var (cell5, gridLabel) = ComputerUseImageProcessor.ResolveSectionCrop(
            1200,
            600,
            null,
            new ComputerGridSpec { Cols = 3, Rows = 2, Cell = 5 });
        Assert.Equal("grid:3x2#5", gridLabel);
        Assert.Equal(400, cell5.X);
        Assert.Equal(300, cell5.Y);
        Assert.Equal(400, cell5.Width);
        Assert.Equal(300, cell5.Height);
    }

    [Fact]
    public void OcrTsvParserMapsCoordinatesAndMatchesText()
    {
        const string tsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
            "5\t1\t1\t1\t1\t1\t10\t20\t60\t20\t95.5\tSave\n" +
            "5\t1\t1\t1\t1\t2\t80\t20\t80\t20\t92.0\tChanges\n" +
            "5\t1\t1\t1\t2\t1\t10\t60\t70\t20\t98.0\tCancel\n";

        var bounds = new ComputerRect { X = 100, Y = 200, Width = 400, Height = 300 };
        var parsed = ComputerUseOcrService.ParseTsv(tsv, bounds, "eng");

        Assert.True(parsed.Available);
        Assert.Equal(3, parsed.Words.Count);
        Assert.Equal(2, parsed.Lines.Count);
        Assert.Equal("Save Changes\nCancel", parsed.FullText);

        var wordMatch = ComputerUseOcrService.FindTextMatch(parsed, "Cancel", "exact", 1);
        Assert.NotNull(wordMatch);
        Assert.Equal(145, wordMatch.Value.CenterX);
        Assert.Equal(270, wordMatch.Value.CenterY);

        var phraseMatch = ComputerUseOcrService.FindTextMatch(parsed, "Save Changes", "contains", 1);
        Assert.NotNull(phraseMatch);
        Assert.Equal(185, phraseMatch.Value.CenterX);
        Assert.Equal(230, phraseMatch.Value.CenterY);
    }

    [Fact]
    public void ImageProcessorRedactsAndPreprocessesDarkUiForOcr()
    {
        // Dark UI 16x16 image -> PreprocessForOcr should invert dark pixels to light & upscale 2x
        var rgba = new byte[16 * 16 * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 20;
            rgba[i + 1] = 20;
            rgba[i + 2] = 20;
            rgba[i + 3] = 255;
        }
        var (processed, w, h, scale) = ComputerUseImageProcessor.PreprocessForOcr(rgba, 16, 16);
        Assert.Equal(2, scale);
        Assert.Equal(32, w);
        Assert.Equal(32, h);
        Assert.True(processed[0] > 200);

        // RedactRects draws a red border on the perimeter and blacks out the interior
        var bright = new byte[16 * 16 * 4];
        Array.Fill(bright, (byte)255);
        ComputerUseImageProcessor.RedactRects(
            bright,
            16,
            16,
            new ComputerRect { X = 0, Y = 0, Width = 16, Height = 16 },
            [new ComputerRect { X = 0, Y = 0, Width = 8, Height = 8 }]);
        Assert.Equal(220, bright[0]); // red border at (0,0)
        Assert.True(bright[(4 * 16 + 4) * 4] < 20); // redacted dark interior at (4,4)
        Assert.Equal(255, bright[(12 * 16 + 12) * 4]); // untouched outside rect
    }

    [Fact]
    public async Task SecurityGateRequiresGlobalOptInAndPerSessionApprovalAndSupportsKillSwitch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-cu-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(tempDir);
            var backend = new FakeComputerUseBackend();
            using var svc = new ComputerUseService(settingsService, backend, TimeSpan.FromMilliseconds(50));
            var stateEvents = new List<ComputerSessionStateMessage>();
            svc.OnStateChanged += msg => stateEvents.Add(msg);

            var disabledEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_DISABLED", disabledEx.ErrorCode);

            var settings = settingsService.Load();
            settings.ComputerUseEnabled = true;
            settingsService.Save(settings);

            using var waitingSvc = new ComputerUseService(settingsService, backend, TimeSpan.FromSeconds(5));
            var waitEvents = new List<ComputerSessionStateMessage>();
            waitingSvc.OnStateChanged += msg => waitEvents.Add(msg);
            var waitingTask = waitingSvc.ListWindowsAsync("sess-wait", null, null, false, requireApproval: true, CancellationToken.None);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.False(waitingTask.IsCompleted);
            Assert.Contains(waitEvents, e => e.SessionId == "sess-wait" && e.ApprovalState == "pending");
            waitingSvc.SetSessionApproval("sess-wait", approved: true);
            var waitResult = await waitingTask;
            Assert.Equal(2, waitResult.Windows.Count);

            var pendingEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_APPROVAL_REQUIRED", pendingEx.ErrorCode);
            Assert.Contains(stateEvents, e => e.SessionId == "sess-1" && e.ApprovalState == "pending");

            var approvedMsg = svc.SetSessionApproval("sess-1", approved: true);
            Assert.Equal("approved", approvedMsg.ApprovalState);
            Assert.True(approvedMsg.ProtectSensitiveWindows);

            var cap = await svc.CaptureAsync("sess-1", new ComputerCaptureRequest
            {
                Section = "top-left",
                Format = "jpeg",
                ReturnImage = true,
                DrawCursor = true,
                DrawGrid = true,
                DrawMarks = true
            }, requireApproval: true, CancellationToken.None);
            Assert.NotEmpty(Convert.FromBase64String(Assert.Single(cap.McpImages!).Data));
            Assert.Equal("image/jpeg", cap.MimeType);
            Assert.NotNull(cap.McpImages);
            Assert.NotNull(cap.Marks);
            Assert.Equal(2, cap.Marks.Count);

            var batch = await svc.ExecuteBatchAsync("sess-1", new ComputerBatchRequest
            {
                WindowId = "0x1234",
                ActivateWindow = true,
                CaptureAfter = true,
                ReturnImage = true,
                Actions =
                [
                    new ComputerActionStep { Action = "launch_app", Command = "calc", TitleContains = "Demo|Rechner" },
                    new ComputerActionStep { Action = "click", X = 10, Y = 20 },
                    new ComputerActionStep { Action = "drag", FromX = 5, FromY = 5, ToX = 50, ToY = 60 },
                    new ComputerActionStep { Action = "mousewheel", X = 15, Y = 25, DeltaY = -3 },
                    new ComputerActionStep { Action = "text_input", Text = "hello", PressEnter = true },
                    new ComputerActionStep { Action = "hotkey", Keys = "Ctrl+Shift+P" }
                ]
            }, requireApproval: true, CancellationToken.None);

            Assert.True(batch.Success);
            Assert.Equal(6, batch.Steps.Count);
            Assert.Equal("calc", backend.LastLaunchedCommand);
            Assert.NotNull(batch.Capture);
            Assert.NotNull(batch.McpImages);
            Assert.Equal(110, batch.Steps[1].ClickedX);
            Assert.Equal(220, batch.Steps[1].ClickedY);

            // Global kill hotkey immediately revokes active sessions
            backend.TriggerGlobalKillHotkey();
            var postKillEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_APPROVAL_REQUIRED", postKillEx.ErrorCode);
            Assert.True(backend.ReleasedInputCount > 0);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProtectedWindowsPreferredMonitorUiInvokeAndClipboardWorkAsDesigned()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-cu-v2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(tempDir);
            var settings = settingsService.Load();
            settings.ComputerUseEnabled = true;
            settingsService.Save(settings);

            var backend = new FakeComputerUseBackend();
            using var svc = new ComputerUseService(settingsService, backend, TimeSpan.FromMilliseconds(50));

            // Approve with preferredMonitorIndex = 1 and protectSensitiveWindows = true (default)
            var approval = svc.SetSessionApproval("sess-v2", approved: true, preferredMonitorIndex: 1, protectSensitiveWindows: true);
            Assert.Equal(1, approval.PreferredMonitorIndex);
            Assert.True(approval.ProtectSensitiveWindows);

            // Read-only window listing still sees ALL monitors and flags 1Password as protected
            var windows = await svc.ListWindowsAsync("sess-v2", null, null, false, requireApproval: true, CancellationToken.None);
            Assert.Contains(windows.Windows, w => w.Id == "0x9999" && w.IsProtected);
            Assert.Contains(windows.Windows, w => w.Id == "0x1234" && !w.IsProtected && w.MonitorIndex == 0);

            // Direct capture of protected 1Password window is blocked
            var protEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.CaptureAsync("sess-v2", new ComputerCaptureRequest { WindowId = "0x9999" }, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_WINDOW_PROTECTED", protEx.ErrorCode);

            // Opt-out allows capturing protected window
            svc.SetSessionApproval("sess-v2", approved: true, preferredMonitorIndex: 1, protectSensitiveWindows: false);
            var allowedCap = await svc.CaptureAsync("sess-v2", new ComputerCaptureRequest { WindowId = "0x9999" }, requireApproval: true, CancellationToken.None);
            Assert.Equal("0x9999", allowedCap.WindowId);

            // Write action (activate_window) auto-moves window from monitor 0 to preferred monitor 1 (X >= 1920)
            var batch = await svc.ExecuteBatchAsync("sess-v2", new ComputerBatchRequest
            {
                Actions =
                [
                    new ComputerActionStep { Action = "activate_window", WindowId = "0x1234" },
                    new ComputerActionStep { Action = "ui_tree", WindowId = "0x1234" },
                    new ComputerActionStep { Action = "click_mark", Mark = 1, PreferNoCursor = true },
                    new ComputerActionStep { Action = "clipboard_write", Text = "hello-clip" },
                    new ComputerActionStep { Action = "clipboard_read" },
                    new ComputerActionStep { Action = "wait_for_screen_change", WaitTimeoutMs = 1500 }
                ]
            }, requireApproval: true, CancellationToken.None);

            Assert.True(batch.Success);
            Assert.NotNull(backend.LastActivatedBounds);
            Assert.True(backend.LastActivatedBounds!.X >= 1920);
            Assert.Equal(1, backend.UiInvokeCount);
            Assert.Contains("cursor-less", batch.Steps[2].Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("hello-clip", batch.Steps[4].ClipboardText);
            Assert.Contains("changed", batch.Steps[5].Detail, StringComparison.OrdinalIgnoreCase);

            // V2.1 efficiency & chaining: fill_control (ValuePattern), read_control, optional skip, draw_path, uiTreeAfter
            var v21Batch = await svc.ExecuteBatchAsync("sess-v2", new ComputerBatchRequest
            {
                CaptureAfter = false,
                UiTreeAfter = true,
                Actions =
                [
                    new ComputerActionStep { Action = "fill_control", AutomationId = "SearchBox", Text = "42" },
                    new ComputerActionStep { Action = "read_control", AutomationId = "SearchBox" },
                    new ComputerActionStep { Action = "click_control", NameContains = "NonExistentCookieBanner", Optional = true },
                    new ComputerActionStep { Action = "draw_path", Points = [[10, 10], [20, 20], [30, 15]] },
                    new ComputerActionStep { Action = "window_action", WindowId = "0x1234", WindowOp = "maximize" }
                ]
            }, requireApproval: true, CancellationToken.None);

            Assert.True(v21Batch.Success);
            Assert.Equal("42", backend.LastSetUiValue);
            Assert.Equal("42", v21Batch.Steps[1].MatchedText);
            Assert.True(v21Batch.Steps[2].Skipped);
            Assert.Contains("3 points", v21Batch.Steps[3].Detail, StringComparison.Ordinal);
            Assert.Equal("maximize", backend.LastWindowOp);
            Assert.NotNull(v21Batch.CompactTree);
            Assert.Contains("SearchBox", v21Batch.CompactTree, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void McpCatalogRegistersAllComputerUseToolsInComputerDomain()
    {
        var ops = TlbxMcpApiTools.Operations().Where(static o => o.Name.StartsWith("computer_", StringComparison.Ordinal)).Select(static o => o.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("computer_status", ops);
        Assert.Contains("computer_remote", ops);
        Assert.Equal("computer", TlbxMcpCatalog.ClassifyDomain("computer_remote"));
        Assert.Contains("computer_windows", ops);
        Assert.Contains("computer_capture", ops);
        Assert.Contains("computer_ocr", ops);
        Assert.Contains("computer_ui_tree", ops);
        Assert.Contains("computer_clipboard", ops);
        Assert.Contains("computer_batch", ops);
        Assert.Equal("computer", TlbxMcpCatalog.ClassifyDomain("computer_batch"));
        Assert.Equal("computer", TlbxMcpCatalog.ClassifyDomain("computer_ui_tree"));
        Assert.Contains("computer_see", ops);
        Assert.Contains("computer_watch", ops);
        Assert.Contains("computer_do", ops);
    }

    [Fact]
    public void CompactRowsRespectActionLimitAndKeepInputLiteral()
    {
        var request = new ComputerDoRequest { Ops = ["fill $1|$2"], Rows = [["Field", "click #7 | $1"]] };
        var expanded = request.Expand(mac: false);
        Assert.Equal("click_anchor", expanded.Actions[0].Action);
        Assert.Equal("Field", expanded.Actions[0].Text);
        Assert.Equal("text_input", expanded.Actions[3].Action);
        Assert.Equal("click #7 | $1", expanded.Actions[3].Text);
        request.Rows = Enumerable.Repeat(new[] { "Field", "Value" }, 11).ToArray();
        Assert.Throws<ArgumentException>(() => request.Expand(mac: false));
    }

    private sealed class FakeComputerUseBackend : IComputerUseBackend
    {
        private int _captureCounter;
        private string _clipboard = string.Empty;
        private (int X, int Y) _cursor = (50, 50);

        public string PlatformName => "fake";
        public int ReleasedInputCount { get; private set; }
        public int UiInvokeCount { get; private set; }
        public string? LastSetUiValue { get; private set; }
        public string? LastWindowOp { get; private set; }
        public string? LastLaunchedCommand { get; private set; }
        public ComputerRect? LastActivatedBounds { get; private set; }

        public event Action? OnGlobalKillHotkey;

        public void TriggerGlobalKillHotkey() => OnGlobalKillHotkey?.Invoke();

        public Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct) =>
            Task.FromResult(new List<ComputerMonitorInfo>
            {
                new() { Index = 0, Name = "FAKE0", IsPrimary = true, Bounds = new ComputerRect { X = 0, Y = 0, Width = 1920, Height = 1080 }, WorkArea = new ComputerRect { X = 0, Y = 0, Width = 1920, Height = 1040 }, ScaleFactor = 1.0 },
                new() { Index = 1, Name = "FAKE1", IsPrimary = false, Bounds = new ComputerRect { X = 1920, Y = 0, Width = 1920, Height = 1080 }, WorkArea = new ComputerRect { X = 1920, Y = 0, Width = 1920, Height = 1040 }, ScaleFactor = 1.0 }
            });

        public Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct) =>
            Task.FromResult(new ComputerWindowsResponse
            {
                Platform = "fake",
                FocusedWindowId = "0x1234",
                Windows =
                [
                    new ComputerWindowInfo
                    {
                        Id = "0x1234",
                        Title = "Demo Window",
                        ProcessName = "demo",
                        Pid = 42,
                        Bounds = new ComputerRect { X = 100, Y = 200, Width = 400, Height = 300 },
                        MonitorIndex = 0,
                        IsVisible = true,
                        IsFocused = true
                    },
                    new ComputerWindowInfo
                    {
                        Id = "0x9999",
                        Title = "1Password Vault",
                        ProcessName = "1password",
                        Pid = 99,
                        Bounds = new ComputerRect { X = 20, Y = 20, Width = 20, Height = 20 },
                        MonitorIndex = 0,
                        IsVisible = true,
                        IsFocused = false
                    }
                ]
            });

        public Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
        {
            if (bounds is not null)
            {
                LastActivatedBounds = bounds;
            }
            return Task.FromResult<ComputerWindowInfo?>(new ComputerWindowInfo
            {
                Id = windowId,
                Title = "Demo Window",
                ProcessName = "demo",
                Pid = 42,
                Bounds = bounds ?? new ComputerRect { X = 100, Y = 200, Width = 400, Height = 300 },
                MonitorIndex = bounds is { X: >= 1920 } ? 1 : 0,
                IsVisible = true,
                IsFocused = true
            });
        }

        public Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
        {
            LastLaunchedCommand = command;
            return Task.CompletedTask;
        }

        public Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
        {
            var seq = Interlocked.Increment(ref _captureCounter);
            const int w = 64;
            const int h = 64;
            var rgba = new byte[w * h * 4];
            var r = (byte)((40 + seq * 17) % 255);
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = r;
                rgba[i + 1] = 120;
                rgba[i + 2] = 200;
                rgba[i + 3] = 255;
            }
            return Task.FromResult(new RawScreenCapture(rgba, w, h, new ComputerRect { X = 0, Y = 0, Width = w, Height = h }, windowId, windowId is not null ? "Demo Window" : null));
        }

        public Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
        {
            if (toScreenX.HasValue && toScreenY.HasValue)
            {
                _cursor = (toScreenX.Value, toScreenY.Value);
            }
            else if (screenX.HasValue && screenY.HasValue)
            {
                _cursor = (screenX.Value, screenY.Value);
            }
            return Task.CompletedTask;
        }

        public Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct) => Task.FromResult(_cursor);

        public Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
        {
            _cursor = (x, y);
            return Task.CompletedTask;
        }

        public Task<string?> GetFocusedWindowIdAsync(CancellationToken ct) => Task.FromResult<string?>("0x1234");

        public Task<string> ReadClipboardTextAsync(CancellationToken ct) => Task.FromResult(_clipboard);

        public Task WriteClipboardTextAsync(string text, CancellationToken ct)
        {
            _clipboard = text;
            return Task.CompletedTask;
        }

        public Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct) =>
            Task.FromResult(new List<ComputerUiNode>
            {
                new()
                {
                    Mark = 1,
                    Name = "OK",
                    ControlType = "Button",
                    Bounds = new ComputerRect { X = 10, Y = 10, Width = 30, Height = 20 },
                    CenterX = 25,
                    CenterY = 20,
                    IsEnabled = true,
                    CanInvoke = true
                },
                new()
                {
                    Mark = 2,
                    Name = "Search",
                    ControlType = "Edit",
                    AutomationId = "SearchBox",
                    Value = LastSetUiValue ?? string.Empty,
                    Bounds = new ComputerRect { X = 50, Y = 10, Width = 120, Height = 24 },
                    CenterX = 110,
                    CenterY = 22,
                    IsEnabled = true,
                    CanSetValue = true
                }
            });

        public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct)
        {
            UiInvokeCount++;
            return Task.FromResult(true);
        }

        public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct)
        {
            LastSetUiValue = value;
            return Task.FromResult(true);
        }

        public Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
        {
            LastWindowOp = windowOp;
            return Task.FromResult(true);
        }

        public void ReleaseAllInput() => ReleasedInputCount++;
    }
}
