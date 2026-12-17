using System.Diagnostics;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed partial class IosMacDeviceService
{
    internal static bool IsPhone(string? serial) => serial?.StartsWith(PhysicalPrefix, StringComparison.Ordinal) == true;

    // Cache immutable discovery results only. Approval belongs to a session, never to a phone.
    internal sealed record Iphone(string Udid, string Name, string? CoreId, bool Wired, bool Connected, bool Developer,
        bool SupportsHid)
    {
        internal string Serial => PhysicalPrefix + Udid;
        internal AndroidDeviceInfo ToDevice() => new()
        {
            Serial = Serial,
            State = Connected || Wired ? "device" : "offline",
            Model = Name,
            Device = Name,
            Platform = "ios",
            SupportsTouchControl = SupportsHid
        };
    }

    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    private IReadOnlyList<Iphone> _phones = [];
    private long _discovered;
    private const string DeviceCtl = "/Library/Developer/PrivateFrameworks/CoreDevice.framework/Versions/A/Resources/bin/devicectl";

    private static Task<string> DeviceCtlAsync(string[] args, CancellationToken ct) =>
        File.Exists(DeviceCtl)
            ? RunProcessTextAsync(DeviceCtl, args, TimeSpan.FromSeconds(8), ct)
            : RunProcessTextAsync("/usr/bin/xcrun", ["devicectl", .. args], TimeSpan.FromSeconds(8), ct);

    private async Task<IReadOnlyList<Iphone>> PhonesAsync(CancellationToken ct, bool refresh = false, int maxAgeMs = 600)
    {
        if (!OperatingSystem.IsMacOS()) return [];
        await _discoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _discovered != 0 && Stopwatch.GetElapsedTime(_discovered).TotalMilliseconds < maxAgeMs)
                return _phones;
            var json = await DeviceCtlAsync(["list", "devices", "--timeout", "6", "--quiet", "--json-output", "/dev/stdout"], ct)
                .ConfigureAwait(false);
            _phones = ParsePhones(json);
            _discovered = Stopwatch.GetTimestamp();
            return _phones;
        }
        catch (Exception ex) when (ex is JsonException or AdbProtocolException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    internal static List<Iphone> ParsePhones(string json)
    {
        static string? Value(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString() : null;

        var phones = new List<Iphone>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("devices", out var list) || list.ValueKind != JsonValueKind.Array)
            return phones;
        using var items = list.EnumerateArray();
        foreach (var item in items)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("hardwareProperties", out var hardware) ||
                Value(hardware, "deviceType") != "iPhone" || Value(hardware, "reality") == "simulated" ||
                !item.TryGetProperty("connectionProperties", out var connection) ||
                Value(connection, "pairingState") != "paired" || Value(connection, "transportType") == "sameMachine")
                continue;

            var udid = Value(hardware, "udid");
            if (string.IsNullOrEmpty(udid) || udid.Length > 64 || !udid.All(c => char.IsAsciiHexDigit(c) || c == '-')) continue;
            var id = Guid.TryParseExact(Value(item, "identifier"), "D", out var uuid) ? uuid.ToString("D") : null;
            var connected = Value(connection, "tunnelState") == "connected";
            var wired = Value(connection, "transportType") == "wired";
            item.TryGetProperty("deviceProperties", out var properties);
            var developer = Value(properties, "developerModeStatus") == "enabled";
            var hid = false;
            if (connected && developer && id is not null && item.TryGetProperty("capabilities", out var features) &&
                features.ValueKind == JsonValueKind.Array)
            {
                using var capabilities = features.EnumerateArray();
                hid = capabilities.Any(f => Value(f, "featureIdentifier") == "com.apple.coredevice.feature.remote.hid.digitizer");
            }
            phones.Add(new Iphone(udid, Value(properties, "name") ?? "iPhone", id, wired, connected, developer, hid));
        }
        return phones;
    }

    internal async Task<Iphone> ResolvePhoneAsync(string serial, CancellationToken ct, bool reconnect = false)
    {
        var phone = (await PhonesAsync(ct, maxAgeMs: reconnect ? 3000 : 600).ConfigureAwait(false)).FirstOrDefault(d => d.Serial == serial);
        // A paired USB phone can be present while Xcode has let the developer tunnel go idle.
        // Wake only the selected device. Discovery must never connect to all paired phones.
        if (phone is { Wired: true, Connected: false })
        {
            try
            {
                await DeviceCtlAsync(["device", "info", "lockState", "--device", phone.Udid, "--quiet", "--timeout", "6"], ct)
                    .ConfigureAwait(false);
            }
            catch (AdbProtocolException) { /* Re-read authoritative transport and tunnel state below. */ }
            phone = (await PhonesAsync(ct, refresh: true).ConfigureAwait(false)).FirstOrDefault(d => d.Serial == serial);
        }
        if (phone is not { Connected: true })
            throw new AdbProtocolException("iPhone unavailable. Connect and unlock the paired iPhone on the Mac.");
        return phone;
    }

    private async Task<byte[]?> TryPhoneScreenshotAsync(string serial, CancellationToken ct)
    {
        var phone = await ResolvePhoneAsync(serial, ct).ConfigureAwait(false);
        if (!phone.Developer || phone.CoreId is null) return null;
        try
        {
            await using var tool = await IphoneTool.OpenDeviceAsync(phone.CoreId, control: false, ct).ConfigureAwait(false);
            return (await tool.ReadFrameAsync(IphoneTool.Source.Png, ct).ConfigureAwait(false)).Payload;
        }
        catch (Exception ex) when (IphoneTool.IsUnavailable(ex)) { return null; }
    }
}
