using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireRecruiterRole")]
[Route("api/recruiter/interviews")]
public sealed class RecruiterInterviewsController(RecruiterInterviewQueryService service) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<RecruiterInterviewPage>> List(
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery, Range(1, 100)] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();
        if (!await service.IsActiveRecruiterAsync(recruiterId, cancellationToken)) return Forbid();
        return Ok(await service.ListAsync(recruiterId, page, pageSize, cancellationToken));
    }

    [HttpGet("{interviewId}")]
    public async Task<ActionResult<InterviewDetailResponse>> Detail(string interviewId, CancellationToken cancellationToken)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();
        if (!await service.IsActiveRecruiterAsync(recruiterId, cancellationToken)) return Forbid();
        var detail = await service.DetailAsync(recruiterId, interviewId, cancellationToken);
        if (detail is null) return NotFound();
        return Ok(detail);
    }
}
