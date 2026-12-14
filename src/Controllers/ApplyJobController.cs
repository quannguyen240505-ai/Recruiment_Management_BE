using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Applications;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/applications")]
[Authorize(Policy = "RequireCandidateRole")]
public sealed class ApplyJobController : ControllerBase
{
    private readonly IJobApplicationService _service;
    public ApplyJobController(IJobApplicationService service) => _service = service;

    [HttpPost]
    [ProducesResponseType(typeof(JobApplicationResponse), StatusCodes.Status201Created)]
    public async Task<IActionResult> Apply([FromBody] ApplyJobRequest request, CancellationToken ct)
    {
        var candidateId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(candidateId)) return Unauthorized();
        try
        {
            var result = await _service.ApplyAsync(candidateId, request.JobId, request.CvId, ct);
            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
        catch (ApplicationInputException) { return BadRequest(Problem(400, "JobId and CvId are required.")); }
        catch (ApplicationAccessException) { return Forbid(); }
        catch (ApplicationJobNotFoundException) { return NotFound(Problem(404, "Job not found.")); }
        catch (ApplicationCvNotFoundException) { return NotFound(Problem(404, "CV not found for the current Candidate.")); }
        catch (ApplicationJobUnavailableException) { return Conflict(Problem(409, "Job is closed or expired.")); }
        catch (ApplicationAlreadyExistsException) { return Conflict(Problem(409, "You have already applied for this Job.")); }
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<JobApplicationResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListMine(CancellationToken ct)
    {
        var candidateId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(candidateId)) return Unauthorized();
        try { return Ok(await _service.ListMineAsync(candidateId, ct)); }
        catch (ApplicationAccessException) { return Forbid(); }
    }

    private static ProblemDetails Problem(int status, string detail) => new()
    {
        Status = status, Title = "Application validation failed", Detail = detail
    };
}
