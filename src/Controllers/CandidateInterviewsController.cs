using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Services.Interviews;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireCandidateRole")]
[Route("api/candidate/interviews")]
public sealed class CandidateInterviewsController(CandidateInterviewService service) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CandidateInterviewPage>> List(
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery, Range(1, 100)] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var candidateId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(candidateId)) return Unauthorized();
        if (!await service.IsActiveCandidateAsync(candidateId, cancellationToken)) return Forbid();
        return Ok(await service.ListAsync(candidateId, page, pageSize, cancellationToken));
    }

    [HttpGet("{interviewId}")]
    public async Task<ActionResult<CandidateInterviewResponse>> Detail(string interviewId, CancellationToken cancellationToken)
    {
        var candidateId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(candidateId)) return Unauthorized();
        if (!await service.IsActiveCandidateAsync(candidateId, cancellationToken)) return Forbid();
        var detail = await service.DetailAsync(candidateId, interviewId, cancellationToken);
        if (detail is null) return NotFound();
        return Ok(detail);
    }

    [HttpPatch("{interviewId}/confirm")]
    public async Task<ActionResult<CandidateInterviewResponse>> Confirm(
        string interviewId, ConfirmInterviewRequest request, CancellationToken cancellationToken)
    {
        var candidateId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(candidateId)) return Unauthorized();
        (CandidateInterviewResponse? Detail, InterviewConflict? Conflict, bool Forbidden) result;
        try
        {
            result = await service.ConfirmAsync(candidateId, interviewId,
                request.ExpectedScheduleVersion!.Value, cancellationToken);
        }
        catch (MutationSessionInvalidException)
        {
            return Unauthorized();
        }
        if (result.Forbidden) return Forbid();
        if (result.Conflict is { } conflict)
        {
            var (code, detail) = conflict switch
            {
                InterviewConflict.StaleVersion => ("STALE_VERSION", "The interview or schedule version has changed."),
                InterviewConflict.ScheduleStarted => ("INTERVIEW_ALREADY_STARTED", "The interview has reached its scheduled time."),
                InterviewConflict.ResultAlreadyRecorded => ("INTERVIEW_RESULT_RECORDED", "The interview already has a recorded result."),
                _ => ("INVALID_APPLICATION_STATUS", "Only an application in INTERVIEW can be confirmed.")
            };
            var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, statusCode: 409, detail: detail);
            problem.Extensions["code"] = code;
            return Conflict(problem);
        }
        if (result.Detail is null) return NotFound();
        return Ok(result.Detail);
    }
}
