using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

// Small MCP schema for the common screenshot -> input -> screenshot loop.
// Compile before dispatch so malformed instructions never execute a partial batch.
public sealed class ComputerDoRequest
{
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
    public string? WindowId { get; set; }
    public string? Frame { get; set; }
    public string[][]? Rows { get; set; }
    public required string[] Ops { get; set; }
    public bool Capture { get; set; } = true;
    public bool OnError { get; set; }
    public int MaxDimension { get; set; } = 1024;

    internal ComputerBatchRequest Expand(bool mac)
    {
        if (Ops is null || Ops.Length > ComputerUseService.MaxActions)
            throw new ArgumentException("Expected an array of up to 40 operations.");
        if (Rows is not null && (Rows.Length is 0 or > ComputerUseService.MaxActions || Ops.Length == 0))
            throw new ArgumentException("Expected 1-40 rows and at least one operation.");
        var batch = new ComputerBatchRequest
        {
            SessionId = SessionId, Reason = Reason, WindowId = WindowId, Frame = Frame,
            ActivateWindow = !string.IsNullOrWhiteSpace(WindowId) && Ops.Length > 0,
            CaptureAfter = Capture, CaptureOnFailure = OnError, MaxDimension = MaxDimension
        };
        if (Rows is null)
        {
            AppendRow(batch.Actions, null, mac);
        }
        else
        {
            foreach (var row in Rows)
                AppendRow(batch.Actions, row ?? throw new ArgumentException("Invalid null row."), mac);
        }
        return batch;
    }

    private void AppendRow(List<ComputerActionStep> actions, string[]? row, bool mac)
    {
        void ReplaceField(string value)
        {
            actions.Add(new() { Action = "wait", Ms = 110 });
            actions.Add(new() { Action = "hotkey", Keys = mac ? "Cmd+A" : "Ctrl+A" });
            actions.Add(new() { Action = "text_input", Text = Payload(value, row, allowSpaces: true) });
        }

        for (var i = 0; i < Ops.Length; i++)
        {
            var op = Ops[i] ?? string.Empty;
            var parts = op.Split(' ', 4);
            ArgumentException Invalid() => new(string.Create(CultureInfo.InvariantCulture, $"Invalid computer_do op at index {i}. Check the verb, spacing and integer arguments."));
            int Number(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw Invalid();
            switch (parts)
            {
                case ["stable"]:
                    actions.Add(new() { Action = "stable" });
                    break;
                case ["dialog", _, ..] when !string.IsNullOrWhiteSpace(op[7..]):
                    actions.Add(new() { Action = "window_action", WindowOp = "wait_for_window", TitleContains = op[7..] });
                    break;
                case ["expect", _, ..]:
                    actions.Add(new() { Action = "expect", Text = Payload(op[7..], row) });
                    break;
                case ["click", var cx, var cy] when int.TryParse(cx, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var px)
                    && int.TryParse(cy, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var py):
                    actions.Add(new() { Action = "click", X = px, Y = py });
                    break;
                case ["click", _, ..]:
                    actions.Add(new() { Action = "click_anchor", Text = Payload(op[6..], row) });
                    break;
                case ["double" or "right" or "move", var x, var y]:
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
                    actions.Add(new() { Action = "text_input", Text = Payload(op[5..], row, allowSpaces: true) });
                    break;
                case ["secret", var secretRef] when secretRef.StartsWith("secret://", StringComparison.Ordinal):
                    actions.Add(new() { Action = "secret_input", SecretRef = Payload(secretRef, row) });
                    break;
                case ["secret", var secretRef, "enter"] when secretRef.StartsWith("secret://", StringComparison.Ordinal):
                    actions.Add(new() { Action = "secret_input", SecretRef = Payload(secretRef, row), PressEnter = true });
                    break;
                case ["set", var fx, var fy, var value] when value.Length > 0:
                    actions.Add(new() { Action = "click", X = Number(fx), Y = Number(fy) });
                    ReplaceField(value);
                    break;
                case ["fill", _, ..]:
                    var divider = op.IndexOf('|', StringComparison.Ordinal);
                    if (divider < 0) throw Invalid();
                    actions.Add(new() { Action = "click_anchor", Text = Payload(op[5..divider], row) });
                    ReplaceField(op[(divider + 1)..]);
                    break;
                default:
                    throw Invalid();
            }
            if (actions.Count > ComputerUseService.MaxActions)
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Op {i} exceeds 40 actions (set and fill count as 4). Split the batch."));
        }
    }

    // Only substitute after parsing the op and its delimiters. Never reparse substituted
    // values as commands or expand a placeholder contained in a row value.
    private static string Payload(string template, string[]? row, bool allowSpaces = false)
    {
        if (row is not null && template.AsSpan().Contains('$'))
        {
            const int limit = 65536;
            var output = new StringBuilder();
            for (var i = 0; i < template.Length;)
            {
                if (template[i] != '$' || i + 1 == template.Length || !char.IsAsciiDigit(template[i + 1]))
                {
                    if (output.Length >= limit) throw new ArgumentException("Expanded payload exceeds 65536 characters.");
                    output.Append(template[i++]);
                    continue;
                }

                var start = ++i;
                while (i < template.Length && char.IsAsciiDigit(template[i])) i++;
                if (!int.TryParse(template.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out var column)
                    || column < 1 || column > row.Length || row[column - 1] is not { } value)
                    throw new ArgumentException("Missing row value. Columns start at $1.");
                if (value.AsSpan().ContainsAny('\r', '\n', '\0') || value.Length > limit - output.Length)
                    throw new ArgumentException("Expected single-line row data and at most 65536 expanded characters.");
                output.Append(value);
            }
            template = output.ToString();
        }
        if (template.Length == 0 || (!allowSpaces && string.IsNullOrWhiteSpace(template)))
            throw new ArgumentException("Expected a non-empty payload.");
        return template;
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
