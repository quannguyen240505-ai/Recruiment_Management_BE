using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Services.Interviews;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireRecruiterRole")]
[Route("api/recruiter/interviews")]
public sealed class RecruiterInterviewResultsController(InterviewResultService service) : ControllerBase
{
    [HttpPatch("{interviewId}/result")]
    public async Task<ActionResult<InterviewDetailResponse>> Record(
        string interviewId, RecordInterviewResultRequest request, CancellationToken cancellationToken)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();

        (InterviewDetailResponse? Detail, InterviewConflict? Conflict, bool Forbidden) result;
        try
        {
            result = await service.RecordAsync(
                recruiterId, interviewId, request.ResultNote!, request.ExpectedVersion!.Value, cancellationToken);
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
                InterviewConflict.StaleVersion => ("STALE_VERSION", "The interview version has changed."),
                InterviewConflict.ResultTooEarly => ("INTERVIEW_NOT_FINISHED", "The interview result can only be recorded after its scheduled time."),
                _ => ("INVALID_APPLICATION_STATUS", "Only an application in INTERVIEW can have its interview result recorded.")
            };
            var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, statusCode: 409, detail: detail);
            problem.Extensions["code"] = code;
            return Conflict(problem);
        }

        return result.Detail is null ? NotFound() : result.Detail;
    }
}
