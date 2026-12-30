using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Services.Jobs;
using Recruitment.Api.Services.Auth;
using System.Security.Claims;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/admin/jobs")]
[Authorize(Policy = "RequireAdminRole")]
public class AdminJobsController : ControllerBase
{
    private readonly AdminJobService _service;

    public AdminJobsController(AdminJobService service)
    {
        _service = service;
    }

    [HttpGet]
    public async Task<IActionResult> GetJobs(
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken ct = default)
    {
        var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(adminId)) return Unauthorized();

        try
        {
            return Ok(await _service.GetJobsAsync(
                adminId, search, status, page, pageSize, ct));
        }
        catch (UnauthorizedAccessException)
        {
            return Problem(statusCode: 403, title: "Access denied");
        }
        catch (ArgumentException ex)
        {
            return Problem(statusCode: 400, title: "Invalid request", detail: ex.Message);
        }
    }

    [HttpGet("{jobId}")]
    public async Task<IActionResult> GetJobDetail(string jobId, CancellationToken ct)
    {
        var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(adminId)) return Unauthorized();

        try
        {
            var result = await _service.GetJobDetailAsync(adminId, jobId, ct);
            if (result == null)
                return Problem(statusCode: 404, title: "Job not found");
            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return Problem(statusCode: 403, title: "Access denied");
        }
    }

    [HttpPatch("{jobId}/close")]
    public async Task<IActionResult> CloseJob(
        string jobId, [FromBody] AdminCloseJobRequest request, CancellationToken ct)
    {
        var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(adminId)) return Unauthorized();

        try
        {
            var result = await _service.CloseJobAsync(adminId, jobId, request, ct);
            if (result == null)
                return Problem(statusCode: 404, title: "Job not found");
            return Ok(result);
        }
        catch (MutationSessionInvalidException)
        {
            return Unauthorized();
        }
        catch (UnauthorizedAccessException)
        {
            return Problem(statusCode: 403, title: "Access denied");
        }
        catch (ArgumentException ex)
        {
            return Problem(statusCode: 400, title: "Invalid request", detail: ex.Message);
        }
        catch (AdminJobConflictException ex)
        {
            return Problem(statusCode: 409, title: "Job status conflict", detail: ex.Message);
        }
    }
}
