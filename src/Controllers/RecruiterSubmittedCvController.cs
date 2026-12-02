using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Services.Cvs;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/recruiter/jobs/{jobId}/applications/{applicationId}/cv/download")]
[Authorize(Policy = "RequireRecruiterRole")]
public sealed class RecruiterSubmittedCvController : ControllerBase
{
    private readonly ICvService _service;
    public RecruiterSubmittedCvController(ICvService service) => _service = service;

    [HttpGet]
    public async Task<IActionResult> Download(string jobId, string applicationId, CancellationToken ct)
    {
        var recruiterId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(recruiterId)) return Unauthorized();
        try
        {
            var cv = await _service.GetSubmittedDownloadAsync(recruiterId, jobId, applicationId, ct);
            if (cv is null) return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Cache-Control"] = "private, no-store";
            return PhysicalFile(cv.Path, cv.ContentType, cv.OriginalFileName, enableRangeProcessing: false);
        }
        catch (SubmittedCvAccessException) { return Forbid(); }
    }
}
