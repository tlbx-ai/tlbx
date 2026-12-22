using Ai.Tlbx.Ade.Common.Ipc;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class AppServerControlHostEndpointTests
{
    [Theory]
    [InlineData("8a6e27a8")]
    [InlineData("warm-c759a4ab96494fc2b5c550a1efbb9cba")]
    public void ParseEndpointRoundTripsSessionIdsIncludingFormerStandbyHosts(string sessionId)
    {
        var parsed = AppServerControlHostEndpoint.ParseEndpoint(
            AppServerControlHostEndpoint.BuildEndpointName("9cfff726166c5f3f", sessionId, 4242));

        Assert.Equal(("9cfff726166c5f3f", sessionId, 4242), parsed);
    }
}
