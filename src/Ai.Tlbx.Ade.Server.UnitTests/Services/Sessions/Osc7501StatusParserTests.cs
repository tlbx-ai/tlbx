using System.Text;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.Sessions;

public sealed class Osc7501StatusParserTests
{
    [Fact]
    public void Parse_HandlesWorkingBlockedDoneErrorAndClearAcrossSplitChunks()
    {
        var parser = new Osc7501StatusParser();
        var now = DateTimeOffset.UtcNow;

        // 1. Working with progress (BEL terminated)
        var working = Encoding.UTF8.GetBytes("\x1b]7501;state=working:app=claude:progress=42\x07");
        Assert.True(parser.Parse(working, now, out var status, out var cleared));
        Assert.False(cleared);
        Assert.NotNull(status);
        Assert.Equal("working", status.State);
        Assert.Equal("claude", status.App);
        Assert.Equal(42, status.Progress);

        // 2. Split chunk blocked with permission + base64 msg (ST terminated)
        var msgB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Allow running git push?"));
        var blocked = Encoding.UTF8.GetBytes($"\x1b]7501;state=blocked:kind=permission:msg={msgB64}\x1b\\");
        var mid = blocked.Length / 2;
        Assert.False(parser.Parse(blocked.AsSpan(0, mid), now, out _, out _));
        Assert.True(parser.Parse(blocked.AsSpan(mid), now, out status, out cleared));
        Assert.False(cleared);
        Assert.NotNull(status);
        Assert.Equal("blocked", status.State);
        Assert.Equal("permission", status.Kind);
        Assert.Equal("Allow running git push?", status.Message);

        // 3. Support query
        var query = Encoding.UTF8.GetBytes("\x1b]7501;?\x1b\\");
        Assert.False(parser.Parse(query, now, out _, out _));
        Assert.True(parser.QueryReceived);

        // 4. Clear
        var clear = Encoding.UTF8.GetBytes("\x1b]7501;state=clear\x07");
        Assert.True(parser.Parse(clear, now, out status, out cleared));
        Assert.True(cleared);
        Assert.Null(status);
    }

    [Fact]
    public void SessionSupervisorService_UsesOsc7501StateOverHeuristics()
    {
        var telemetry = new SessionTelemetryService();
        var heat = new SessionHeatService(telemetry, new NullAppServerControlHeatSource());
        var supervisor = new SessionSupervisorService(heat, new AiCliProfileService());
        var session = new SessionInfoDto
        {
            Id = "tui-osc-1",
            IsRunning = true,
            AgentControlled = false,
            ProfileHint = "shell"
        };

        telemetry.RecordOutput(session.Id, Encoding.UTF8.GetBytes("\x1b]7501;state=working:app=codex:progress=75\x1b\\"));
        var workingDesc = supervisor.Describe(session);
        Assert.Equal(SessionSupervisorService.BusyTurnState, workingDesc.State);
        Assert.Equal("working", workingDesc.ProgramState);
        Assert.Equal("codex", workingDesc.ProgramApp);
        Assert.Equal(75, workingDesc.ProgramProgress);
        Assert.False(workingDesc.NeedsAttention);

        telemetry.RecordOutput(session.Id, Encoding.UTF8.GetBytes("\x1b]7501;state=blocked:kind=permission\x07"));
        var blockedDesc = supervisor.Describe(session);
        Assert.Equal(SessionSupervisorService.BlockedState, blockedDesc.State);
        Assert.True(blockedDesc.NeedsAttention);
        Assert.Equal("permission-required", blockedDesc.AttentionReason);
        Assert.Equal("blocked", blockedDesc.ProgramState);
        Assert.Equal("permission", blockedDesc.ProgramKind);

        telemetry.RecordOutput(session.Id, Encoding.UTF8.GetBytes("\x1b]7501;state=done\x07"));
        var doneDesc = supervisor.Describe(session);
        Assert.Equal(SessionSupervisorService.IdlePromptState, doneDesc.State);
        Assert.False(doneDesc.NeedsAttention);
        Assert.Equal("done", doneDesc.ProgramState);
    }

    private sealed class NullAppServerControlHeatSource : ISessionAppServerControlHeatSource
    {
        public SessionAppServerControlHeatSnapshot GetHeatSnapshot(string sessionId) => new();
    }
}
