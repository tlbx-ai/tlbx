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
        Assert.Equal(145, wordMatch.Value.CenterX); // 100 + 10 + 70/2
        Assert.Equal(270, wordMatch.Value.CenterY); // 200 + 60 + 20/2

        var phraseMatch = ComputerUseOcrService.FindTextMatch(parsed, "Save Changes", "contains", 1);
        Assert.NotNull(phraseMatch);
        Assert.Equal(185, phraseMatch.Value.CenterX); // (110 + 260) / 2
        Assert.Equal(230, phraseMatch.Value.CenterY);
    }

    [Fact]
    public async Task SecurityGateRequiresGlobalOptInAndPerSessionApprovalAndSupportsKillSwitch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-cu-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsService = new SettingsService(tempDir);
            var allowlist = new SessionPathAllowlistService();
            var backend = new FakeComputerUseBackend();
            using var svc = new ComputerUseService(settingsService, allowlist, backend, new ComputerUseOcrService());
            var stateEvents = new List<ComputerSessionStateMessage>();
            svc.OnStateChanged += msg => stateEvents.Add(msg);

            // 1. Default global setting is OFF -> TLBX_COMPUTER_DISABLED
            var disabledEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_DISABLED", disabledEx.ErrorCode);

            // 2. Enable globally, but session is not approved yet -> transitions to pending & blocks
            var settings = settingsService.Load();
            settings.ComputerUseEnabled = true;
            settingsService.Save(settings);

            var pendingEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_APPROVAL_REQUIRED", pendingEx.ErrorCode);
            Assert.Contains(stateEvents, e => e.SessionId == "sess-1" && e.ApprovalState == "pending");

            // 3. Approve session -> allows capture + chained batch with window-relative coordinates
            var approvedMsg = svc.SetSessionApproval("sess-1", approved: true);
            Assert.Equal("approved", approvedMsg.ApprovalState);

            var cap = await svc.CaptureAsync("sess-1", new ComputerCaptureRequest
            {
                Section = "top-left",
                Format = "jpeg",
                ReturnImage = true
            }, requireApproval: true, CancellationToken.None);
            Assert.True(File.Exists(cap.FilePath));
            Assert.Equal("image/jpeg", cap.MimeType);
            Assert.NotNull(cap.McpImages);
            Assert.Single(cap.McpImages);

            var batch = await svc.ExecuteBatchAsync("sess-1", new ComputerBatchRequest
            {
                WindowId = "0x1234",
                ActivateWindow = true,
                CaptureAfter = true,
                ReturnImage = true,
                Actions =
                [
                    new ComputerActionStep { Action = "click", X = 10, Y = 20 },
                    new ComputerActionStep { Action = "drag", FromX = 5, FromY = 5, ToX = 50, ToY = 60 },
                    new ComputerActionStep { Action = "mousewheel", X = 15, Y = 25, DeltaY = -3 },
                    new ComputerActionStep { Action = "text_input", Text = "hello", PressEnter = true },
                    new ComputerActionStep { Action = "hotkey", Keys = "Ctrl+Shift+P" }
                ]
            }, requireApproval: true, CancellationToken.None);

            Assert.True(batch.Success);
            Assert.Equal(5, batch.Steps.Count);
            Assert.NotNull(batch.Capture);
            Assert.NotNull(batch.McpImages);
            // Window bounds in fake backend are (100, 200) -> click (10,20) becomes screen (110,220)
            Assert.Equal(110, batch.Steps[0].ClickedX);
            Assert.Equal(220, batch.Steps[0].ClickedY);

            // 4. Kill switch revokes approval & releases input
            var killed = svc.KillSession("sess-1");
            Assert.Equal("unapproved", killed.ApprovalState);
            Assert.True(backend.ReleasedInputCount > 0);

            var postKillEx = await Assert.ThrowsAsync<ComputerUseAccessException>(() =>
                svc.ListWindowsAsync("sess-1", null, null, false, requireApproval: true, CancellationToken.None));
            Assert.Equal("TLBX_COMPUTER_APPROVAL_REQUIRED", postKillEx.ErrorCode);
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
        Assert.Contains("computer_windows", ops);
        Assert.Contains("computer_capture", ops);
        Assert.Contains("computer_ocr", ops);
        Assert.Contains("computer_batch", ops);
        Assert.Equal("computer", TlbxMcpCatalog.ClassifyDomain("computer_batch"));
    }

    private sealed class FakeComputerUseBackend : IComputerUseBackend
    {
        public string PlatformName => "fake";
        public int ReleasedInputCount { get; private set; }

        public Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct) =>
            Task.FromResult(new List<ComputerMonitorInfo>
            {
                new() { Index = 0, Name = "FAKE1", IsPrimary = true, Bounds = new ComputerRect { X = 0, Y = 0, Width = 800, Height = 600 }, WorkArea = new ComputerRect { X = 0, Y = 0, Width = 800, Height = 600 }, ScaleFactor = 1.0 }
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
                        IsVisible = true,
                        IsFocused = true
                    }
                ]
            });

        public Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct) =>
            Task.FromResult<ComputerWindowInfo?>(new ComputerWindowInfo
            {
                Id = windowId,
                Title = "Demo Window",
                ProcessName = "demo",
                Pid = 42,
                Bounds = bounds ?? new ComputerRect { X = 100, Y = 200, Width = 400, Height = 300 },
                IsVisible = true,
                IsFocused = true
            });

        public Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
        {
            const int w = 64;
            const int h = 64;
            var rgba = new byte[w * h * 4];
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = 40;
                rgba[i + 1] = 120;
                rgba[i + 2] = 200;
                rgba[i + 3] = 255;
            }
            return Task.FromResult(new RawScreenCapture(rgba, w, h, new ComputerRect { X = 0, Y = 0, Width = w, Height = h }, windowId, windowId is not null ? "Demo Window" : null));
        }

        public Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct) =>
            Task.CompletedTask;

        public void ReleaseAllInput() => ReleasedInputCount++;
    }
}
