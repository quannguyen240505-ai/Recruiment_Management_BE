using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Services.Admin;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireAdminRole")]
[Route("api/admin/users")]
public sealed class AdminUsersController(AdminUserService service) : ControllerBase
{
    private string? Actor => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? search = null, [FromQuery] string? role = null,
        [FromQuery] string? accountStatus = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 10,
        CancellationToken ct = default)
    {
        if (Actor is not string actor || !await service.IsActiveAdminAsync(actor, ct)) return Unauthorized();
        try { return Ok(await service.ListAsync(search, role, accountStatus, page, pageSize, ct)); }
        catch (ArgumentException ex) { return Problem(statusCode: 400, title: ex.Message); }
    }

    [HttpGet("{userId}")]
    public async Task<IActionResult> Detail(string userId, CancellationToken ct = default)
    {
        if (Actor is not string actor || !await service.IsActiveAdminAsync(actor, ct)) return Unauthorized();
        var row = await service.DetailAsync(userId, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("/api/admin/assignable-roles")]
    public async Task<IActionResult> AssignableRoles(CancellationToken ct = default)
    {
        if (Actor is not string actor || !await service.IsActiveAdminAsync(actor, ct)) return Unauthorized();
        return Ok(new[] { "CANDIDATE", "RECRUITER" });
    }

    [HttpPatch("{userId}/status")]
    public async Task<IActionResult> ChangeStatus(string userId, [FromBody] ChangeAccountStatusRequest request,
        CancellationToken ct = default)
    {
        if (Actor is not string actor) return Unauthorized();
        try
        {
            var row = await service.ChangeStatusAsync(actor, userId, request, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (ArgumentException ex) { return Problem(statusCode: 400, title: ex.Message); }
        catch (AdminUserConflictException ex) { return Problem(statusCode: 409, title: ex.Message); }
    }

    [HttpPatch("{userId}/role")]
    public async Task<IActionResult> ChangeRole(string userId, [FromBody] ChangeUserRoleRequest request,
        CancellationToken ct = default)
    {
        if (Actor is not string actor) return Unauthorized();
        try
        {
            var row = await service.ChangeRoleAsync(actor, userId, request, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (ArgumentException ex) { return Problem(statusCode: 400, title: ex.Message); }
        catch (AdminUserConflictException ex) { return Problem(statusCode: 409, title: ex.Message); }
    }
}
