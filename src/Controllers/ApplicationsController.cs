
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Services.Applications;
using System.Security.Claims;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/candidate/applications")]
[Authorize(Policy = "RequireCandidateRole")]
public class ApplicationsController : ControllerBase
{
    private readonly ApplicationService _applicationService;

    public ApplicationsController(
        ApplicationService applicationService)
    {
        _applicationService = applicationService;
    }

    // SCRUM-181: Xem danh s├ích hß╗ô s╞í cß╗ºa Candidate
    [HttpGet]
    public async Task<IActionResult> GetMyApplications(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var candidateId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(candidateId))
            return Unauthorized();

        try
        {
            var result = await _applicationService
                .GetMyApplicationsAsync(
                    candidateId, page, pageSize);

            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Tham sß╗æ kh├┤ng hß╗úp lß╗ç",
                Detail = ex.Message,
                Status = 400
            });
        }
    }

    // SCRUM-181: Xem chi tiß║┐t mß╗Öt hß╗ô s╞í ß╗⌐ng tuyß╗ân
    [HttpGet("{applicationId}")]
    public async Task<IActionResult> GetMyApplicationDetail(
        string applicationId)
    {
        var candidateId = User.FindFirstValue(
            ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(candidateId))
            return Unauthorized();

        var result = await _applicationService
            .GetMyApplicationDetailAsync(
                candidateId, applicationId);

        if (result == null)
        {
            return NotFound(new ProblemDetails
            {
                Title = "Kh├┤ng t├¼m thß║Ñy hß╗ô s╞í",
                Detail = "Application kh├┤ng tß╗ôn tß║íi hoß║╖c kh├┤ng thuß╗Öc quyß╗ün truy cß║¡p.",
                Status = 404
            });
        }

        return Ok(result);
    }
}
