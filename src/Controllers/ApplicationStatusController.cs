using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Auth;
using System.Security.Claims;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/recruiter/jobs/{jobId}/applications/{applicationId}/status")]
[Authorize(Policy = "RequireRecruiterRole")]
public sealed class ApplicationStatusController : ControllerBase
{
    private readonly ApplicationStatusService _service;

    public ApplicationStatusController(ApplicationStatusService service)
    {
        _service = service;
    }

    [HttpPatch]
    public async Task<IActionResult> UpdateStatus(
        string jobId,
        string applicationId,
        [FromBody] UpdateApplicationStatusRequest request,
        CancellationToken ct = default)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(recruiterId))
            return Unauthorized();

        try
        {
            var result = await _service.UpdateStatusAsync(
                recruiterId, jobId, applicationId, request, ct);

            if (result == null)
            {
                return NotFound(new ProblemDetails
                {
                    Title = "Application not found",
                    Detail = "Application does not exist or is not accessible.",
                    Status = 404
                });
            }

            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Invalid application status request",
                Detail = ex.Message,
                Status = 400
            });
        }
        catch (MutationSessionInvalidException)
        {
            return Unauthorized();
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (ApplicationStatusConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Application status conflict",
                Detail = ex.Message,
                Status = 409
            });
        }
    }
}
