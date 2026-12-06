using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class StateWebSocketDeduplicationTests
{
    [Fact]
    public void SerializeStateForDeduplication_IgnoresWallClockTextActivityAgeMs_AndPreservesDtoValue()
    {
        var lastTextAt = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        var first = CreateState(lastTextAt, textActivityAgeMs: 125.4, state: "idle-prompt");
        var second = CreateState(lastTextAt, textActivityAgeMs: 9876.5, state: "idle-prompt");

        var firstBytes = StateWebSocketHandler.SerializeStateForDeduplication(first);
        var secondBytes = StateWebSocketHandler.SerializeStateForDeduplication(second);

        Assert.Equal(firstBytes, secondBytes);
        Assert.Equal(125.4, first.Sessions!.Sessions[0].Supervisor!.TextActivityAgeMs);
        Assert.Equal(9876.5, second.Sessions!.Sessions[0].Supervisor!.TextActivityAgeMs);
    }

    [Fact]
    public void SerializeStateForDeduplication_DetectsActualSupervisorChanges()
    {
        var lastTextAt = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        var idle = CreateState(lastTextAt, textActivityAgeMs: 125.4, state: "idle-prompt");
        var busy = CreateState(lastTextAt, textActivityAgeMs: 125.4, state: "busy-turn");

        var idleBytes = StateWebSocketHandler.SerializeStateForDeduplication(idle);
        var busyBytes = StateWebSocketHandler.SerializeStateForDeduplication(busy);

        Assert.NotEqual(idleBytes, busyBytes);
    }

    private static StateUpdate CreateState(DateTimeOffset lastTextAt, double? textActivityAgeMs, string state)
    {
        return new StateUpdate
        {
            Sessions = new SessionListDto
            {
                Sessions =
                [
                    new SessionInfoDto
                    {
                        Id = "session-1",
                        Name = "Jpa",
                        Supervisor = new SessionSupervisorInfoDto
                        {
                            State = state,
                            Profile = "antigravity",
                            LastTextOutputAt = lastTextAt,
                            TextActivityAgeMs = textActivityAgeMs
                        }
                    }
                ]
            }
        };
    }
}
