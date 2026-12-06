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

public interface IHistoryHandler
{
    IResult GetHistory();
    IResult CreateHistoryEntry(CreateHistoryRequest request);
    IResult PatchHistoryEntry(string id, HistoryPatchRequest request);
    IResult ToggleStar(string id);
    IResult DeleteHistoryEntry(string id);
    IResult ReorderHistory(HistoryReorderRequest request);
}
