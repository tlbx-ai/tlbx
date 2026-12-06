using Microsoft.AspNetCore.Routing;

namespace Ai.Tlbx.Ade.Api.Endpoints;

public static class EndpointExtensions
{
    public static IEndpointRouteBuilder MapAllApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapAuthApiEndpoints();
        app.MapSecurityApiEndpoints();
        app.MapSessionApiEndpoints();
        app.MapBrowserApiEndpoints();
        app.MapWebPreviewApiEndpoints();
        app.MapPowerApiEndpoints();
        app.MapHistoryApiEndpoints();
        app.MapFileApiEndpoints();
        app.MapLogApiEndpoints();
        app.MapShareApiEndpoints();
        app.MapSystemApiEndpoints();

        return app;
    }
}
