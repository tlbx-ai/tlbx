using Ai.Tlbx.Ade.Server.Services.Policy;
using Microsoft.AspNetCore.Http;

namespace Ai.Tlbx.Ade.Server.Services.Cloud;

public static class CloudDeviceEndpoints
{
    public static void MapCloudDeviceEndpoints(WebApplication app)
    {
        app.MapGet("/api/cloud/devices", async (
            CloudDevicesService cloudDevices,
            HttpRequest request,
            CancellationToken ct) =>
        {
            var forceRefresh = string.Equals(
                request.Query["refresh"].ToString(),
                "true",
                StringComparison.OrdinalIgnoreCase);

            var response = await cloudDevices.GetDevicesAsync(forceRefresh, ct).ConfigureAwait(false);
            return Results.Json(response, CloudJsonContext.Default.CloudDevicesResponse);
        });

        app.MapPost("/api/cloud/devices/{providerId}/prepare-launch", (
            string providerId,
            CloudSessionLaunchRequest request,
            CloudDevicesService cloudDevices) =>
        {
            try
            {
                var result = cloudDevices.PrepareLaunch(providerId, request);
                return Results.Json(result, CloudJsonContext.Default.CloudSessionLaunchResponse);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    new CloudDeviceErrorResponse { Error = ex.Message },
                    CloudJsonContext.Default.CloudDeviceErrorResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new CloudDeviceErrorResponse { Error = ex.Message },
                    CloudJsonContext.Default.CloudDeviceErrorResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapPost("/api/cloud/sessions/{sessionId}/link-local", (
            string sessionId,
            CloudSessionLinkLocalRequest request,
            CloudDevicesService cloudDevices) =>
        {
            var linked = cloudDevices.LinkLocalSession(sessionId, request.LocalSessionId);
            return linked ? Results.NoContent() : Results.NotFound();
        });

        app.MapDelete("/api/cloud/sessions/{sessionId}", (
            string sessionId,
            CloudDevicesService cloudDevices) =>
        {
            var removed = cloudDevices.RemoveTrackedSession(sessionId);
            return removed ? Results.NoContent() : Results.NotFound();
        });
    }
}
