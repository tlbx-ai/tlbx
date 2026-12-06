namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed class SessionAppServerControlHeatSnapshot
{
    public static SessionAppServerControlHeatSnapshot Cold { get; } = new();

    public bool IsDedicatedSession { get; init; }
    public bool IsBusy { get; init; }
    public double CurrentHeat { get; init; }
    public DateTimeOffset? LastActivityAt { get; init; }
}
