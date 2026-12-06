using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SetSessionNotesRequest
{
    [JsonRequired]
    public string? Notes { get; init; }
}
