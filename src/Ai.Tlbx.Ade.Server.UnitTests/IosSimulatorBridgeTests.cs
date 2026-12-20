using Ai.Tlbx.Ade.Server.Services.Android;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class IosSimulatorBridgeTests
{
    [Fact]
    public void ParseSimctlDevicesJsonReturnsBootedFirstAndAvailableShutdownSimulators()
    {
        const string json = """
            {
              "devices": {
                "com.apple.CoreSimulator.SimRuntime.iOS-18-2": [
                  {
                    "udid": "AAA-111",
                    "name": "iPhone 16 Pro",
                    "state": "Shutdown",
                    "isAvailable": true
                  },
                  {
                    "udid": "BBB-222",
                    "name": "iPhone 16",
                    "state": "Booted",
                    "isAvailable": true
                  },
                  {
                    "udid": "CCC-333",
                    "name": "Unavailable Sim",
                    "state": "Shutdown",
                    "isAvailable": false
                  }
                ],
                "com.apple.CoreSimulator.SimRuntime.watchOS-11-0": [
                  {
                    "udid": "DDD-444",
                    "name": "Apple Watch",
                    "state": "Shutdown",
                    "isAvailable": true
                  }
                ]
              }
            }
            """;

        var parsed = IosMacDeviceService.ParseSimctlDevicesJson(json);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("ios-sim:BBB-222", parsed[0].Serial);
        Assert.Equal("device", parsed[0].State);
        Assert.Equal("ios", parsed[0].Platform);
        Assert.True(parsed[0].SupportsTouchControl);

        Assert.Equal("ios-sim:AAA-111", parsed[1].Serial);
        Assert.Equal("shutdown", parsed[1].State);
        Assert.Equal("iPhone 16 Pro · iOS 18.2", parsed[1].Model);
    }

    [Fact]
    public void ParseIdbUiTreeJsonMapsBoundsAndCenters()
    {
        const string json = """
            [
              {
                "AXLabel": "Settings",
                "type": "Button",
                "enabled": true,
                "frame": { "x": 20, "y": 40, "width": 100, "height": 50 }
              },
              {
                "title": "Wi-Fi",
                "type": "Cell",
                "enabled": true,
                "frame": { "x": 0, "y": 100, "width": 390, "height": 44 }
              }
            ]
            """;

        var nodes = IosMacDeviceService.ParseIdbUiTreeJson(json);
        Assert.Equal(2, nodes.Count);
        Assert.Equal("Settings", nodes[0].Text);
        Assert.Equal("Button", nodes[0].ClassName);
        Assert.True(nodes[0].Clickable);
        Assert.Equal(70, nodes[0].CenterX);
        Assert.Equal(65, nodes[0].CenterY);
        Assert.Equal("Wi-Fi", nodes[1].Text);
        Assert.Equal(195, nodes[1].CenterX);
        Assert.Equal(122, nodes[1].CenterY);
    }

    [Fact]
    public void PairedIphoneControlRequiresAnActiveDeveloperDigitizer()
    {
        const string payload = """
            {"result":{"devices":[
              {
                "identifier":"13af6215-701b-41fd-b632-d9f7f06daeeb",
                "hardwareProperties":{"deviceType":"iPhone","udid":"0011-AABB"},
                "connectionProperties":{"pairingState":"paired","tunnelState":"connected","transportType":"wired"},
                "deviceProperties":{"name":"Lab phone","developerModeStatus":"enabled"},
                "capabilities":[{"featureIdentifier":"com.apple.coredevice.feature.remote.hid.digitizer"}]
              },
              {
                "hardwareProperties":{"deviceType":"iPhone","udid":"0022-CCDD"},
                "connectionProperties":{"pairingState":"unpaired","transportType":"wired"}
              },
              {
                "hardwareProperties":{"deviceType":"iPhone","udid":"0033-EEFF","reality":"simulated"},
                "connectionProperties":{"pairingState":"paired","tunnelState":"connected"}
              }
            ]}}
            """;
        var target = Assert.Single(IosMacDeviceService.ParsePhones(payload));
        Assert.Equal("ios-dev:0011-AABB", target.Serial);
        Assert.True(target.ToDevice().SupportsTouchControl);
        Assert.False(target.ToDevice().ApprovedForSession);

        foreach (var missing in new[] { "digitizer", "enabled", "connected", "identifier" })
        {
            var phone = Assert.Single(IosMacDeviceService.ParsePhones(payload.Replace(missing, "unknown", StringComparison.Ordinal)));
            Assert.False(phone.ToDevice().SupportsTouchControl);
            Assert.Equal("device", phone.ToDevice().State);
        }
    }

    [Fact]
    public void ScaledIphoneFeedPreservesTouchPixelsAcrossOrientationChanges()
    {
        Assert.Equal((828, 1792), IphoneInput.UsbTouchSize((828, 1792), 540, 1168));
        Assert.Equal((1792, 828), IphoneInput.UsbTouchSize((828, 1792), 1168, 540));
        Assert.Throws<InvalidDataException>(() => IphoneInput.UsbTouchSize((828, 1792), 640, 480));
        var hold = new AndroidBatchStep { Action = "tap", X = 630, Y = 1404, DurationMs = 800 };
        Assert.Equal("touch 828 1792 630 1404 630 1404 800", IphoneInput.BuildCommand(hold, 828, 1792));
    }

    [Fact]
    public void IphoneKeyboardEncodesCompleteHidReportsOrRejectsTheWholeString()
    {
        static string Keys(string text) => IphoneInput.BuildCommand(new AndroidBatchStep { Action = "text", Text = text }, 0, 0);

        Assert.Equal("keys 260 536 24 534 40 31", Keys("Aüß\r\n2"));
        Assert.Throws<ArgumentException>(() => Keys("prefix\0suffix"));
        Assert.Throws<ArgumentException>(() => Keys("prefix☀"));
        Assert.Throws<ArgumentException>(() => Keys(new string('a', 513)));
    }

    [Fact]
    public void SerialHelpersIdentifySimulatorAndPhysicalIosDevices()
    {
        Assert.True(IosMacDeviceService.IsIosSerial("ios-sim:1234"));
        Assert.True(IosMacDeviceService.IsSimulatorSerial("ios-sim:1234"));
        Assert.Equal("1234", IosMacDeviceService.ExtractUdid("ios-sim:1234"));

        Assert.True(IosMacDeviceService.IsIosSerial("ios-dev:ABCD"));
        Assert.False(IosMacDeviceService.IsSimulatorSerial("ios-dev:ABCD"));
        Assert.Equal("ABCD", IosMacDeviceService.ExtractUdid("ios-dev:ABCD"));

        Assert.False(IosMacDeviceService.IsIosSerial("emulator-5554"));
    }
}
