using Ai.Tlbx.Ade.Server.Services.Android;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class AndroidAdbWireProtocolTests
{
    [Fact]
    public void ParseDeviceList_ParsesUsbEmulatorAndUnauthorizedDevices()
    {
        const string payload =
            "emulator-5554          device product:sdk_gphone64_x86_64 model:sdk_gphone64_x86_64 device:emu64xa transport_id:1\n" +
            "R5CT12345AB            device usb:1-2 product:b0qxxx model:SM_S908B device:b0q transport_id:2\n" +
            "192.168.1.50:5555      unauthorized transport_id:3\n";

        var devices = AdbWireClient.ParseDeviceList(payload);

        Assert.Equal(3, devices.Count);
        Assert.True(devices[0].IsEmulator);
        Assert.Equal("emulator-5554", devices[0].Serial);
        Assert.Equal("device", devices[0].State);
        Assert.Equal("sdk gphone64 x86 64", devices[0].Model);

        Assert.False(devices[1].IsEmulator);
        Assert.Equal("SM S908B", devices[1].Model);
        Assert.Equal("2", devices[1].TransportId);

        Assert.Equal("unauthorized", devices[2].State);
    }

    [Fact]
    public void EscapeAndroidInputText_AndResolveKeyEvent_WorkCrossPlatform()
    {
        Assert.Equal("hello%sworld\\!", AdbWireClient.EscapeAndroidInputText("hello world!"));
        Assert.Equal("KEYCODE_BACK", AdbWireClient.ResolveKeyEvent("back"));
        Assert.Equal("KEYCODE_HOME", AdbWireClient.ResolveKeyEvent("HOME"));
        Assert.Equal("KEYCODE_APP_SWITCH", AdbWireClient.ResolveKeyEvent("recents"));
        Assert.Equal("KEYCODE_STEM_PRIMARY", AdbWireClient.ResolveKeyEvent("crown"));
        Assert.Equal("KEYCODE_STEM_1", AdbWireClient.ResolveKeyEvent("side_button"));
        Assert.Equal("KEYCODE_WAKEUP", AdbWireClient.ResolveKeyEvent("wake"));
        Assert.Equal("KEYCODE_SLEEP", AdbWireClient.ResolveKeyEvent("ambient"));
        Assert.Equal("66", AdbWireClient.ResolveKeyEvent("66"));
    }

    [Fact]
    public void WearOsHelpers_DetectWatchRoundDisplayAndFormatRotaryScroll()
    {
        Assert.True(AdbWireClient.IsWatchCharacteristics("nosdcard,watch\n"));
        Assert.True(AdbWireClient.IsWatchCharacteristics("watch"));
        Assert.False(AdbWireClient.IsWatchCharacteristics("nosdcard,default"));
        Assert.False(AdbWireClient.IsWatchCharacteristics(null));

        Assert.True(AdbWireClient.IsRoundDisplayOutput("sw213dp w213dp h213dp 320dpi smll notlong round watch", 426, 426));
        Assert.False(AdbWireClient.IsRoundDisplayOutput("sw411dp w411dp h914dp 420dpi nrml long notround", 1080, 2424));
        Assert.False(AdbWireClient.IsRoundDisplayOutput("sw200dp notround watch", 400, 400));
        Assert.True(AdbWireClient.IsRoundDisplayOutput("", 426, 426));
        Assert.False(AdbWireClient.IsRoundDisplayOutput("", 320, 380));

        Assert.Equal("input rotaryencoder scroll --axis SCROLL,-2", AdbWireClient.BuildRotaryScrollCommand(-2));
        Assert.Equal("input rotaryencoder scroll --axis SCROLL,1.5", AdbWireClient.BuildRotaryScrollCommand(1.5));
        Assert.Equal("input rotaryencoder scroll --axis SCROLL,50", AdbWireClient.BuildRotaryScrollCommand(999));
        Assert.Equal("input rotaryencoder scroll --axis SCROLL,-50", AdbWireClient.BuildRotaryScrollCommand(-999));
        Assert.Throws<ArgumentException>(() => AdbWireClient.BuildRotaryScrollCommand(0));
        Assert.Throws<ArgumentException>(() => AdbWireClient.BuildRotaryScrollCommand(double.NaN));
    }

    [Fact]
    public void ParseUiHierarchy_ExtractsActionableNodesWithCenters()
    {
        const string xml = """
            <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
            <hierarchy rotation="0">
              <node index="0" text="" class="android.widget.FrameLayout" clickable="false" bounds="[0,0][1080,2400]">
                <node index="0" text="Sign In" resource-id="ai.tlbx.mobile:id/sign_in_btn" class="android.widget.Button" clickable="true" enabled="true" focused="false" bounds="[100,400][500,520]" />
                <node index="1" text="" content-desc="Settings" class="android.widget.ImageButton" clickable="true" enabled="true" focused="false" bounds="[960,80][1060,180]" />
              </node>
            </hierarchy>
            """;

        var nodes = AdbWireClient.ParseUiHierarchy(xml);

        Assert.Equal(2, nodes.Count);
        Assert.Equal("Sign In", nodes[0].Text);
        Assert.Equal("sign_in_btn", nodes[0].ResourceId);
        Assert.Equal("Button", nodes[0].ClassName);
        Assert.Equal(300, nodes[0].CenterX);
        Assert.Equal(460, nodes[0].CenterY);

        Assert.Equal("Settings", nodes[1].ContentDesc);
        Assert.Equal(1010, nodes[1].CenterX);
        Assert.Equal(130, nodes[1].CenterY);
    }

    [Fact]
    public void TryReadPngDimensions_ReadsIhdrBigEndianDimensions()
    {
        var png = new byte[24];
        png[0] = 0x89; png[1] = 0x50; png[2] = 0x4E; png[3] = 0x47;
        // 1080 = 0x00000438, 2400 = 0x00000960
        png[16] = 0x00; png[17] = 0x00; png[18] = 0x04; png[19] = 0x38;
        png[20] = 0x00; png[21] = 0x00; png[22] = 0x09; png[23] = 0x60;

        var (width, height) = AdbWireClient.TryReadPngDimensions(png);

        Assert.Equal(1080, width);
        Assert.Equal(2400, height);
    }

    [Fact]
    public void DeviceApproval_IsIsolatedAndClearedOnSessionClose()
    {
        using var svc = new AndroidDeviceService(sessionManager: null);

        Assert.False(svc.IsApprovedForSession("sess-a", "emulator-5554"));
        svc.SetSessionApproval("sess-a", "emulator-5554", true);
        Assert.True(svc.IsApprovedForSession("sess-a", "emulator-5554"));
        Assert.False(svc.IsApprovedForSession("sess-b", "emulator-5554"));

        svc.SetSessionApproval("sess-b", "emulator-5554", true);
        svc.ClearSessionApprovals("sess-a");
        Assert.False(svc.IsApprovedForSession("sess-a", "emulator-5554"));
        Assert.True(svc.IsApprovedForSession("sess-b", "emulator-5554"));

        // Explicit revoke clears the device approval.
        svc.SetSessionApproval("sess-b", "emulator-5554", false);
        Assert.False(svc.IsApprovedForSession("sess-b", "emulator-5554"));
    }

    [Fact]
    public void PruneDiskArtifacts_RemovesStaleFilesAcrossRestarts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-adb-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var staleFile = Path.Combine(tempDir, "stale.png");
            var freshFile = Path.Combine(tempDir, "fresh.png");
            File.WriteAllBytes(staleFile, [1, 2, 3]);
            File.WriteAllBytes(freshFile, [4, 5, 6]);
            File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddHours(-30));

            using var service = new AndroidDeviceService(sessionManager: null, allowlistService: null, adb: null, artifactDir: tempDir);

            Assert.False(File.Exists(staleFile));
            Assert.True(File.Exists(freshFile));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AnnexBNalParser_ExtractsCodecAndEmitsKeyframeAndDelta()
    {
        var parser = new AnnexBNalParser();
        // Delta before first keyframe should be ignored
        byte[] preDelta = [0x00, 0x00, 0x00, 0x01, 0x41, 0xAA, 0xBB];
        // SPS (profile=0x42, constraints=0xC0, level=0x28 -> avc1.42C028), PPS, IDR, Delta, trailing start code
        byte[] stream =
        [
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x28, 0x99,
            0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x01, 0x02,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9B
        ];

        Assert.Empty(parser.Push(preDelta));
        var packets = parser.Push(stream);

        Assert.Equal("avc1.42C028", parser.CodecString);
        Assert.Equal(2, packets.Count);
        Assert.True(packets[0].IsKeyFrame);
        Assert.False(packets[1].IsKeyFrame);
        Assert.True(packets[0].Payload.Length > 12);
    }

    [Fact]
    public void TryParseWmSize_PrefersOverrideOverPhysical()
    {
        var (w1, h1) = AdbWireClient.TryParseWmSize("Physical size: 1080x2424\n");
        Assert.Equal((1080, 2424), (w1, h1));

        var (w2, h2) = AdbWireClient.TryParseWmSize("Physical size: 1080x2424\nOverride size: 720x1616\n");
        Assert.Equal((720, 1616), (w2, h2));
    }

    [Fact]
    public void IosMacDeviceService_ParsesSerialPrefixes()
    {
        Assert.True(IosMacDeviceService.IsIosSerial("ios-sim:1234-ABCD"));
        Assert.True(IosMacDeviceService.IsSimulatorSerial("ios-sim:1234-ABCD"));
        Assert.Equal("1234-ABCD", IosMacDeviceService.ExtractUdid("ios-sim:1234-ABCD"));

        Assert.True(IosMacDeviceService.IsIosSerial("ios-dev:00008130-XYZ"));
        Assert.False(IosMacDeviceService.IsSimulatorSerial("ios-dev:00008130-XYZ"));
        Assert.Equal("00008130-XYZ", IosMacDeviceService.ExtractUdid("ios-dev:00008130-XYZ"));

        Assert.False(IosMacDeviceService.IsIosSerial("55131JEBF09801"));
    }

    [Fact]
    public void AnnexBNalParser_FlushEmitsTailKeyframeImmediately()
    {
        var parser = new AnnexBNalParser();
        byte[] singleBurst =
        [
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x28, 0x99,
            0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21
        ];

        // Push holds the final IDR tail until either next start code or Flush()
        Assert.Empty(parser.Push(singleBurst));
        var flushed = parser.Flush();
        Assert.Single(flushed);
        Assert.True(flushed[0].IsKeyFrame);
        Assert.False(parser.NeedsKeyframeResync);
    }

    [Fact]
    public void AnnexBNalParser_DetectsMidNalFlushTruncationAndResyncsOnNextKeyframe()
    {
        var parser = new AnnexBNalParser();
        byte[] idrBurst =
        [
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x28, 0x99,
            0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21
        ];
        Assert.Empty(parser.Push(idrBurst));
        Assert.Single(parser.Flush());

        // First half of a P-frame arrives and gets flushed early during an idle gap
        byte[] deltaFirstHalf = [0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x11, 0x22];
        Assert.Empty(parser.Push(deltaFirstHalf));
        var flushedDelta = parser.Flush();
        Assert.Single(flushedDelta);
        Assert.False(parser.NeedsKeyframeResync);

        // Second half arrives without a start code, followed by another P-frame:
        // parser must flag NeedsKeyframeResync and suppress dependent deltas.
        byte[] continuationAndNextDelta =
        [
            0x33, 0x44, 0x55,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9B, 0x66, 0x77,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9C, 0x88, 0x99
        ];
        Assert.Empty(parser.Push(continuationAndNextDelta));
        Assert.True(parser.NeedsKeyframeResync);
        Assert.Empty(parser.Flush());

        // A fresh IDR restores clean streaming and clears NeedsKeyframeResync.
        byte[] freshIdrAndDelta =
        [
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0xAA, 0xBB,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0xCC, 0xDD
        ];
        var recovered = parser.Push(freshIdrAndDelta);
        Assert.False(parser.NeedsKeyframeResync);
        Assert.Single(recovered);
        Assert.True(recovered[0].IsKeyFrame);

        var trailingDelta = parser.Flush();
        Assert.Single(trailingDelta);
        Assert.False(trailingDelta[0].IsKeyFrame);
    }

    [Fact]
    public void AnnexBNalParser_AssemblesMultiSlicePictureIntoSingleAccessUnit()
    {
        var parser = new AnnexBNalParser();
        // Multi-slice IDR (0x88 has first_mb_in_slice=0, 0x21 has first_mb_in_slice>0)
        // followed by multi-slice P-frame (0x9A first_mb=0, 0x22 continuation) and next picture header
        byte[] multiSliceStream =
        [
            0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x28, 0x99,
            0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x01, 0x02,
            0x00, 0x00, 0x00, 0x01, 0x65, 0x21, 0x03, 0x04,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x05, 0x06,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x22, 0x07, 0x08,
            0x00, 0x00, 0x00, 0x01, 0x41, 0x9B
        ];

        var packets = parser.Push(multiSliceStream);

        Assert.Equal("avc1.640028", parser.CodecString);
        Assert.Equal(2, packets.Count);
        Assert.True(packets[0].IsKeyFrame);
        Assert.False(packets[1].IsKeyFrame);
        // Keyframe contains SPS(9) + PPS(8) + IDR slice1(8) + IDR slice2(8) = 33 bytes
        Assert.Equal(33, packets[0].Payload.Length);
        // Delta contains slice1(8) + slice2(8) = 16 bytes
        Assert.Equal(16, packets[1].Payload.Length);
    }

    [Fact]
    public void BuildScaledScreenrecordSizeArg_ScalesHighResTo540MultipleOf16()
    {
        Assert.Equal(string.Empty, AndroidDeviceService.BuildScaledScreenrecordSizeArg(540, 1200));
        Assert.Equal("--size 528x1200 ", AndroidDeviceService.BuildScaledScreenrecordSizeArg(1080, 2424));
        Assert.Equal("--size 528x1200 ", AndroidDeviceService.BuildScaledScreenrecordSizeArg(1080, 2400));

        Assert.Equal(
            "screenrecord --output-format=h264 --bit-rate 4000000 --time-limit 60 -",
            AndroidDeviceService.BuildScreenrecordH264Command(426, 426));
        Assert.Equal(
            "screenrecord --output-format=h264 --size 528x1200 --bit-rate 4000000 --time-limit 60 -",
            AndroidDeviceService.BuildScreenrecordH264Command(1080, 2424));
        Assert.True(AdbWireClient.DefaultIdleFlushDelayMs >= 50);
    }

    [Fact]
    public void DeviceStreamWebSocketHandler_ClampsTargetFpsAndHashesStaticFrames()
    {
        Assert.Equal(DeviceStreamWebSocketHandler.DefaultTargetFps, DeviceStreamWebSocketHandler.ClampTargetFps(null));
        Assert.Equal(DeviceStreamWebSocketHandler.DefaultTargetFps, DeviceStreamWebSocketHandler.ClampTargetFps("abc"));
        Assert.Equal(10, DeviceStreamWebSocketHandler.ClampTargetFps("10"));
        Assert.Equal(30, DeviceStreamWebSocketHandler.ClampTargetFps("120"));

        byte[] frameA = [1, 2, 3, 4, 5, 6];
        byte[] frameB = [1, 2, 3, 4, 5, 6];
        byte[] frameC = [1, 2, 3, 4, 5, 7];
        Assert.Equal(DeviceStreamWebSocketHandler.ComputeFrameHash(frameA), DeviceStreamWebSocketHandler.ComputeFrameHash(frameB));
        Assert.NotEqual(DeviceStreamWebSocketHandler.ComputeFrameHash(frameA), DeviceStreamWebSocketHandler.ComputeFrameHash(frameC));

        // Verify AOT-safe JSON serialization (no reflection-based JsonSerializer.Serialize)
        var metaWithCodec = DeviceStreamWebSocketHandler.BuildMetaJson("h264", "android", 1080, 2400, "avc1.640020", 10);
        Assert.Contains("\"codec\":\"avc1.640020\"", metaWithCodec, StringComparison.Ordinal);
        Assert.Contains("\"targetFps\":10", metaWithCodec, StringComparison.Ordinal);

        var metaNullCodec = DeviceStreamWebSocketHandler.BuildMetaJson("h264", "android", 1080, 2400, null, 10);
        Assert.Contains("\"codec\":null", metaNullCodec, StringComparison.Ordinal);

        var errJson = DeviceStreamWebSocketHandler.BuildErrorJson("ADB \"error\"\nline2");
        Assert.Contains("\"type\":\"error\"", errJson, StringComparison.Ordinal);
        Assert.Contains("\\u0022error\\u0022", errJson, StringComparison.Ordinal);
    }

    [Fact]
    public void AndroidDeviceService_PersistsApprovalOnlyForTheOriginalSession()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-android-approval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var approvalFile = Path.Combine(tempDir, "approved-devices.json");
        try
        {
            using var first = new AndroidDeviceService(artifactDir: tempDir, approvedDevicesPath: approvalFile);
            Assert.False(first.IsApprovedForSession("session-a", "18281JECB03533"));

            first.SetSessionApproval("session-a", "18281JECB03533", true);
            Assert.True(first.IsApprovedForSession("session-a", "18281JECB03533"));
            Assert.False(first.IsApprovedForSession("session-b", "18281JECB03533"));
            Assert.True(File.Exists(approvalFile));

            // Restart and reconnect the same session.
            using var restarted = new AndroidDeviceService(artifactDir: tempDir, approvedDevicesPath: approvalFile);
            Assert.False(restarted.IsApprovedForSession("session-c", "18281JECB03533"));
            Assert.True(restarted.IsApprovedForSession("session-a", "18281JECB03533"));

            // Revoke removes persisted approval across restarts
            restarted.SetSessionApproval("session-a", "18281JECB03533", false);
            Assert.False(restarted.IsApprovedForSession("session-c", "18281JECB03533"));

            using var afterRevoke = new AndroidDeviceService(artifactDir: tempDir, approvedDevicesPath: approvalFile);
            Assert.False(afterRevoke.IsApprovedForSession("session-a", "18281JECB03533"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
