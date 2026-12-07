using Ai.Tlbx.Ade.Api.Handlers;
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
namespace Ai.Tlbx.Ade.OpenApi.Stubs;

public class StubLogHandler : ILogHandler
{
    public IResult GetLogFiles() =>
        Results.Json(new LogFilesResponse());

    public IResult ReadLogFile(string file, int? lines, bool? fromEnd) =>
        Results.Json(new LogReadResponse { FileName = file });

    public IResult TailLogFile(string file, long? position) =>
        Results.Json(new LogReadResponse { FileName = file });
}
