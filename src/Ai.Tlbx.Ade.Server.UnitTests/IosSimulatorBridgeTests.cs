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
        Assert.Contains("off", parsed[1].Model, StringComparison.OrdinalIgnoreCase);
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
