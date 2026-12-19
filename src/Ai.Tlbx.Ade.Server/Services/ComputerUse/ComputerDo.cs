using System.Globalization;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

// Small MCP schema for the common screenshot -> input -> screenshot loop.
// Compile before dispatch so malformed instructions never execute a partial batch.
public sealed class ComputerDoRequest
{
    public string? SessionId { get; set; }
    public string? WindowId { get; set; }
    public required string[] Ops { get; set; }
    public bool Capture { get; set; } = true;
    public int MaxDimension { get; set; } = 1024;

    internal ComputerBatchRequest Expand(bool mac)
    {
        if (Ops is null || Ops.Length > ComputerUseService.MaxActions)
            throw new ArgumentException("Expected an array of up to 40 operations.");
        var batch = new ComputerBatchRequest
        {
            SessionId = SessionId, WindowId = WindowId,
            ActivateWindow = !string.IsNullOrWhiteSpace(WindowId) && Ops.Length > 0,
            CaptureAfter = Capture, MaxDimension = MaxDimension
        };
        var actions = batch.Actions;
        for (var i = 0; i < Ops.Length; i++)
        {
            var op = Ops[i] ?? string.Empty;
            var parts = op.Split(' ', 4);
            ArgumentException Invalid() => new(string.Create(CultureInfo.InvariantCulture, $"Invalid computer_do op at index {i}. Check the verb, spacing and integer arguments."));
            int Number(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw Invalid();
            switch (parts)
            {
                case ["click" or "double" or "right" or "move", var x, var y]:
                    actions.Add(new() { Action = parts[0] switch { "double" => "double_click", "right" => "right_click", _ => parts[0] }, X = Number(x), Y = Number(y) });
                    break;
                case ["wheel", var wx, var wy, var delta]:
                    actions.Add(new() { Action = "mousewheel", X = Number(wx), Y = Number(wy), DeltaY = Number(delta) });
                    break;
                case ["wait", var ms] when Number(ms) is >= 10 and <= 30000:
                    actions.Add(new() { Action = "wait", Ms = Number(ms) });
                    break;
                case ["key", var keys] when keys.Length > 0:
                    actions.Add(new() { Action = "hotkey", Keys = keys });
                    break;
                case ["text", _, ..] when op.Length > 5:
                    actions.Add(new() { Action = "text_input", Text = op[5..] });
                    break;
                case ["set", var fx, var fy, var value] when value.Length > 0:
                    actions.Add(new() { Action = "click", X = Number(fx), Y = Number(fy) });
                    actions.Add(new() { Action = "wait", Ms = 110 });
                    actions.Add(new() { Action = "hotkey", Keys = mac ? "Cmd+A" : "Ctrl+A" });
                    actions.Add(new() { Action = "text_input", Text = value });
                    break;
                default:
                    throw Invalid();
            }
            if (actions.Count > ComputerUseService.MaxActions)
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Op {i} exceeds 40 actions (set counts as 4). Split the batch."));
        }
        return batch;
    }
}

public sealed class ComputerDoResponse
{
    public required bool Ok { get; init; }
    public required int Done { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Bounds { get; init; }
    [JsonPropertyName("_mcpImages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputerMcpImagePayload>? McpImages { get; init; }

    internal static ComputerDoResponse From(ComputerBatchResponse result)
    {
        var failure = result.Steps.FirstOrDefault(s => !s.Success);
        var b = result.Capture?.CaptureBounds;
        return new()
        {
            Ok = result.Success,
            Done = failure?.Index ?? result.Steps.Count,
            Error = failure is null ? null : string.Create(CultureInfo.InvariantCulture, $"Action {failure.Index} ({failure.Action}): {failure.Error}"),
            Bounds = b is null ? null : [b.X, b.Y, b.Width, b.Height],
            McpImages = result.McpImages
        };
    }
}
