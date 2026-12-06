using System.Text.Json;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http;

using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.Api.Handlers;

public interface ISystemHandler
{
    IResult GetBootstrap();
    IResult GetBootstrapLogin();
    IResult GetSystem();
    IResult GetVersion();
    IResult GetHealth();
    IResult GetVersionDetails();
    IResult GetCertificateInfo();
    IResult DownloadCertificatePem();
    IResult DownloadMobileConfig(HttpContext context);
    IResult GetSharePacket(HttpContext context);
    IResult GetNetworks();
    IResult GetShells();
    IResult GetAgentControllerInstallations();
    IResult GetUsers();
    IResult GetSettings();
    IResult UpdateSettings(MidTermSettingsPublic settings);
    IResult PatchSettings(JsonElement patch);
    IResult ReloadSettings();
    IResult GetPaths();
    Task<IResult> CheckUpdateAsync();
    Task<IResult> ApplyUpdateAsync(string? source, bool forceFull = false);
    IResult GetUpdateResult(bool clear);
    IResult DeleteUpdateResult();
    IResult GetUpdateLog();
}
