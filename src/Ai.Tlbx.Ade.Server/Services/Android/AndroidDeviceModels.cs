using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed class AndroidDeviceInfo
{
    public string Serial { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? Device { get; set; }
    public string? Product { get; set; }
    public string? TransportId { get; set; }
    public bool IsEmulator { get; set; }
    public string Platform { get; set; } = "android";
    public bool SupportsTouchControl { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsHinge { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasCoverDisplay { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsWatch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsRound { get; set; }
    public bool ApprovedForSession { get; set; }

    internal AndroidDeviceInfo CopyForSession() => (AndroidDeviceInfo)MemberwiseClone();
}

public sealed class AndroidDevicesResponse
{
    public bool Available { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public string? Error { get; set; }
    public List<AndroidDeviceInfo> Devices { get; set; } = [];
}

public sealed class AndroidApprovalRequest
{
    public string Serial { get; set; } = string.Empty;
    public bool Approved { get; set; } = true;
}

public sealed class AndroidApprovalResponse
{
    public string SessionId { get; set; } = string.Empty;
    public string Serial { get; set; } = string.Empty;
    public bool Approved { get; set; }
}

public sealed class AndroidBatchStep
{
    /// <summary>Device action. A pose with no arguments reads the current simulator state.</summary>
    public string Action { get; set; } = string.Empty;
    public string? Preset { get; set; }
    public double? Angle { get; set; }
    public string? Orientation { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? X1 { get; set; }
    public int? Y1 { get; set; }
    public int? X2 { get; set; }
    public int? Y2 { get; set; }
    public int? DurationMs { get; set; }
    public double? Delta { get; set; }
    public bool? LongPress { get; set; }
    public string? Text { get; set; }
    public string? Key { get; set; }
    public string? Package { get; set; }
    public string? Activity { get; set; }
    public string? Url { get; set; }
    public int? DelayMs { get; set; }
}

public sealed class AndroidBatchRequest
{
    public string? SessionId { get; set; }
    public string? Serial { get; set; }
    public List<AndroidBatchStep> Steps { get; set; } = [];
    public bool CaptureScreenshot { get; set; } = true;
    public bool CaptureUiTree { get; set; }
}

public sealed class AndroidBatchStepResult
{
    public int Index { get; set; }
    public string Action { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public long ElapsedMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SimulatorPose? Pose { get; set; }
    public string? Error { get; set; }
}

public sealed record SimulatorPose(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Angle,
    string Orientation, string Display, int Width, int Height,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Preset = null);

public sealed class AndroidScreenshotInfo
{
    public string Serial { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Bytes { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public string ArtifactId { get; set; } = string.Empty;
    public string ArtifactUrl { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long Revision { get; set; }
}

public sealed class AndroidUiNode
{
    public int Index { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentDesc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResourceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClassName { get; set; }
    public bool Clickable { get; set; }
    public bool Enabled { get; set; }
    public bool Focused { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
    public int CenterX { get; set; }
    public int CenterY { get; set; }
}

public sealed class AndroidBatchResponse
{
    public string Serial { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public int StepsExecuted { get; set; }
    public List<AndroidBatchStepResult> Results { get; set; } = [];
    public AndroidScreenshotInfo? Screenshot { get; set; }
    public List<AndroidUiNode>? UiNodes { get; set; }
    public string? Error { get; set; }
}

public sealed class AndroidUiTreeResponse
{
    public string Serial { get; set; } = string.Empty;
    public int NodeCount { get; set; }
    public List<AndroidUiNode> Nodes { get; set; } = [];
}

public sealed class AndroidScreenrecordRequest
{
    public string? SessionId { get; set; }
    public string? Serial { get; set; }
    public int? DurationSeconds { get; set; }
    public int? BitRate { get; set; }
}

public sealed class AndroidScreenrecordResponse
{
    public string Serial { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public int Bytes { get; set; }
    public string ArtifactId { get; set; } = string.Empty;
    public string ArtifactUrl { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTimeOffset CapturedAt { get; set; }
}

public sealed class AndroidErrorResponse
{
    public string Error { get; set; } = string.Empty;
}

public sealed class AndroidLogcatResponse
{
    public string Serial { get; set; } = string.Empty;
    public int Lines { get; set; }
    public string Output { get; set; } = string.Empty;
}
