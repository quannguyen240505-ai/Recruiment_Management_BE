using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireRecruiterRole")]
[Route("api/recruiter")]
public sealed class RecruiterInterviewSchedulesController(InterviewScheduleService service) : ControllerBase
{
    [HttpPost("jobs/{jobId}/applications/{applicationId}/interview")]
    public async Task<ActionResult<InterviewDetailResponse>> Create(string jobId, string applicationId,
        CreateInterviewRequest request, CancellationToken ct)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();
        try
        {
            var result = await service.CreateAsync(recruiterId, jobId, applicationId,
                request.ToSchedule(), request.ExpectedApplicationVersion!.Value, ct);
            if (result.Conflict is { } conflict) return InterviewConflictResponse(conflict);
            if (result.Detail is null) return NotFound();
            return CreatedAtAction(nameof(RecruiterInterviewsController.Detail), "RecruiterInterviews",
                new { interviewId = result.Detail.InterviewId }, result.Detail);
        }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
    }

    [HttpPatch("interviews/{interviewId}/schedule")]
    public async Task<ActionResult<InterviewDetailResponse>> Reschedule(string interviewId,
        RescheduleInterviewRequest request, CancellationToken ct)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();
        try
        {
            var result = await service.RescheduleAsync(recruiterId, interviewId, request.ToSchedule(),
                request.ExpectedVersion!.Value, ct);
            if (result.Conflict is { } conflict) return InterviewConflictResponse(conflict);
            if (result.Detail is null) return NotFound();
            return Ok(result.Detail);
        }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
    }

    private ConflictObjectResult InterviewConflictResponse(InterviewConflict conflict)
    {
        var (code, detail) = conflict switch
        {
            InterviewConflict.StaleVersion => ("STALE_VERSION", "The application or interview version has changed."),
            InterviewConflict.DuplicateSchedule => ("INTERVIEW_ALREADY_SCHEDULED", "An interview already exists for this application."),
            InterviewConflict.ScheduleNotFuture => ("INTERVIEW_NOT_FUTURE", "The scheduled time must be in the future."),
            InterviewConflict.ScheduleStarted => ("INTERVIEW_ALREADY_STARTED", "The interview has reached its scheduled time."),
            InterviewConflict.ResultAlreadyRecorded => ("INTERVIEW_RESULT_RECORDED", "The interview already has a recorded result."),
            _ => ("INVALID_APPLICATION_STATUS", "The application status does not allow this interview operation.")
        };
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, statusCode: 409, detail: detail);
        problem.Extensions["code"] = code;
        return Conflict(problem);
    }
}
