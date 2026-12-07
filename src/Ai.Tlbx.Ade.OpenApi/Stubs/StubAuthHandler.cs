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

public class StubAuthHandler : IAuthHandler
{
    public IResult Login(LoginRequest request, HttpContext ctx) =>
        Results.Json(new AuthResponse { Success = true });

    public IResult Logout(HttpContext ctx) =>
        Results.Ok();

    public IResult Refresh(HttpContext ctx) =>
        Results.NoContent();

    public IResult ChangePassword(ChangePasswordRequest request, HttpContext ctx) =>
        Results.Json(new AuthResponse { Success = true });

    public IResult GetStatus() =>
        Results.Json(new AuthStatusResponse { AuthenticationEnabled = true, PasswordSet = true });
}
