using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Services.Admin;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/admin/dashboard")]
[Authorize(Policy = "RequireAdminRole")]
public sealed class AdminDashboardController : ControllerBase
{
    private readonly AdminDashboardService _service;

    public AdminDashboardController(AdminDashboardService service)
    {
        _service = service;
    }

    [HttpGet("statistics")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(AdminDashboardStatisticsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<AdminDashboardStatisticsResponse>> GetStatistics(
        CancellationToken ct = default)
    {
        var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(adminId))
            return Unauthorized();

        try
        {
            var statistics = await _service.GetStatisticsAsync(adminId, ct);
            return Ok(statistics);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }
}
