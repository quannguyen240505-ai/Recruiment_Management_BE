using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Services.Applications;
using System.Security.Claims;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/recruiter/jobs/{jobId}/applications")]
[Authorize(Policy = "RequireRecruiterRole")]
public class RecruiterApplicationsController : ControllerBase
{
    private readonly RecruiterApplicationService _service;

    public RecruiterApplicationsController(
        RecruiterApplicationService service)
    {
        _service = service;
    }

    // GET: api/recruiter/jobs/{jobId}/applications
    [HttpGet]
    public async Task<IActionResult> GetApplications(
        string jobId,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken ct = default)
    {
        var recruiterId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(recruiterId))
            return Unauthorized();

        try
        {
            var result = await _service.GetApplicationsAsync(
                recruiterId,
                jobId,
                search,
                status,
                page,
                pageSize,
                ct);

            if (result == null)
            {
                return NotFound(new ProblemDetails
                {
                    Title = "Không tìm thấy tin tuyển dụng",
                    Detail = "Job không tồn tại hoặc không thuộc quyền truy cập.",
                    Status = 404
                });
            }

            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Tham số không hợp lệ",
                Detail = ex.Message,
                Status = 400
            });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }

    // GET: api/recruiter/jobs/{jobId}/applications/{applicationId}
    [HttpGet("{applicationId}")]
    public async Task<IActionResult> GetApplicationDetail(
        string jobId,
        string applicationId,
        CancellationToken ct = default)
    {
        var recruiterId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(recruiterId))
            return Unauthorized();

        try
        {
            var result = await _service
                .GetApplicationDetailAsync(
                    recruiterId,
                    jobId,
                    applicationId,
                    ct);

            if (result == null)
            {
                return NotFound(new ProblemDetails
                {
                    Title = "Không tìm thấy hồ sơ ứng tuyển",
                    Detail = "Application không tồn tại hoặc không thuộc quyền truy cập.",
                    Status = 404
                });
            }

            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }
}
