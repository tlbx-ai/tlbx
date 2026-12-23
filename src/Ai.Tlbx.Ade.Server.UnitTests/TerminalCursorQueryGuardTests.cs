using System.Text;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class TerminalCursorQueryGuardTests
{
    [Fact]
    public void LiveQuery_AllowsOnlyOneResponseAcrossBrowsers()
    {
        var guard = new TerminalCursorQueryGuard(new FakeTimeProvider());
        guard.ObservePtyOutput("\u001b[6n"u8);
        Assert.Null(guard.FilterResponse("\u001b[1;1R"u8));
        Assert.Empty(guard.FilterResponse("\u001b[1;1R"u8)!);
    }

    [Fact]
    public void ReplayedQuery_CannotAuthorizeAnotherResponse()
    {
        var time = new FakeTimeProvider();
        var guard = new TerminalCursorQueryGuard(time);
        guard.ObservePtyOutput("\u001b[6n"u8);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(guard.FilterResponse("\u001b[1;1R"u8)!);
        guard.ObservePtyOutput("\u001b[6n"u8);
        Assert.Null(guard.FilterResponse("\u001b[30;120R"u8));
    }

    [Fact]
    public void SplitQueryAndPrivateReports_AreSupported()
    {
        var guard = new TerminalCursorQueryGuard();
        foreach (var part in new[] { "text\u001b", "[?", "6", "ntext" })
            guard.ObservePtyOutput(Encoding.ASCII.GetBytes(part));
        Assert.Empty(guard.FilterResponse("\u001b[1;1R"u8)!);
        Assert.Null(guard.FilterResponse("\u001b[?2;3R"u8));
        Assert.Empty(guard.FilterResponse("\u001b[?2;3R"u8)!);
    }

    [Fact]
    public void StaleReports_AreRemovedWithoutDroppingOtherResponses()
    {
        var guard = new TerminalCursorQueryGuard();
        Assert.Equal("before\u001b[I\u001b[?1;2cafter", Encoding.ASCII.GetString(
            guard.FilterResponse("before\u001b[1;1R\u001b[I\u001b[?1;2c\u001b[?10;20Rafter"u8)!));
        Assert.Null(guard.FilterResponse("\u001bOR\u001b[A\u001b[;R\u001b[2;R"u8));
    }

    [Fact]
    public void DecrpmReplies_AreSuppressedOnConPtyEvenForFreshQueries()
    {
        var guard = new TerminalCursorQueryGuard(new FakeTimeProvider(), suppressConPtyBrokenReplies: true);
        guard.ObservePtyOutput("\u001b[?2004$p\u001b[?9001$p"u8);

        Assert.Empty(guard.FilterResponse("\u001b[?2004;1$y\u001b[?9001;0$y"u8)!);
        Assert.Empty(guard.FilterResponse("\u001b[2004;1$y\u001b[9001;0$y"u8)!);
        Assert.Equal("keep", Encoding.ASCII.GetString(
            guard.FilterResponse("ke\u001b[?2004;1$yep"u8)!));
    }

    [Fact]
    public void DecrpmReplies_OnUnixAllowOneFreshReplyAndDropDuplicatesOrReplays()
    {
        var time = new FakeTimeProvider();
        var guard = new TerminalCursorQueryGuard(time, suppressConPtyBrokenReplies: false);
        foreach (var chunk in new[] { "\u001b[?20", "04$p", "\u001b[?9001$p" })
        {
            guard.ObservePtyOutput(Encoding.ASCII.GetBytes(chunk));
        }

        // First fresh replies for each queried mode pass once
        Assert.Null(guard.FilterResponse("\u001b[?2004;1$y\u001b[?9001;0$y"u8));
        // Second browser tab / duplicate reply is suppressed
        Assert.Empty(guard.FilterResponse("\u001b[?2004;1$y\u001b[?9001;0$y"u8)!);

        // Stale reply after probe window is suppressed
        guard.ObservePtyOutput("\u001b[?2004$p"u8);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(guard.FilterResponse("\u001b[?2004;1$y"u8)!);
    }

    [Fact]
    public void KittyKeyboardReplies_AreGuardedAcrossConPtyAndUnix()
    {
        var conPty = new TerminalCursorQueryGuard(new FakeTimeProvider(), suppressConPtyBrokenReplies: true);
        conPty.ObservePtyOutput("\u001b[?u"u8);
        Assert.Empty(conPty.FilterResponse("\u001b[?0u"u8)!);

        var time = new FakeTimeProvider();
        var unix = new TerminalCursorQueryGuard(time, suppressConPtyBrokenReplies: false);
        Assert.Empty(unix.FilterResponse("\u001b[?0u"u8)!);
        unix.ObservePtyOutput("\u001b[?u"u8);
        Assert.Null(unix.FilterResponse("\u001b[?0u"u8));
        Assert.Empty(unix.FilterResponse("\u001b[?0u"u8)!);
    }
}
