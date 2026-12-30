using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Dtos.Candidate;
using Recruitment.Api.Services.Candidate;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Authorize(Policy = "RequireCandidateRole")]
[Route("api/candidate/profile")]
public sealed class CandidateProfileController(CandidateProfileService service) : ControllerBase
{
    private async Task<IActionResult> Execute(Func<string, Task<IActionResult>> action)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(id)) return Unauthorized();
        try { return await action(id); }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
        catch (CandidateProfileException ex) { return StatusCode(ex.Status, new { code = ex.Code, message = ex.Message }); }
        catch (ValidationException ex) { return BadRequest(new { code = "VALIDATION_ERROR", message = ex.Message }); }
    }

    [HttpGet]
    public Task<IActionResult> Get(CancellationToken ct) => Execute(async id => Ok(await service.GetAsync(id, ct)));
    [HttpPost]
    public Task<IActionResult> Create(ProfileRequest request, CancellationToken ct) =>
        Execute(async id => Created("/api/candidate/profile", await service.CreateAsync(id, request, ct)));
    [HttpPut]
    public Task<IActionResult> Update(ProfileRequest request, CancellationToken ct) =>
        Execute(async id => Ok(await service.UpdateAsync(id, request, ct)));

    [HttpPost("educations")]
    public Task<IActionResult> AddEducation(EducationRequest request, CancellationToken ct) => Execute(async id =>
    {
        var result = await service.SaveEducationAsync(id, null, request, ct);
        return StatusCode(201, result);
    });
    [HttpPut("educations/{educationId:long}")]
    public Task<IActionResult> UpdateEducation(long educationId, EducationRequest request, CancellationToken ct) =>
        Execute(async id => Ok(await service.SaveEducationAsync(id, educationId, request, ct)));
    [HttpDelete("educations/{educationId:long}")]
    public Task<IActionResult> DeleteEducation(long educationId, CancellationToken ct) => Execute(async id =>
    { await service.DeleteEducationAsync(id, educationId, ct); return NoContent(); });

    [HttpPost("experiences")]
    public Task<IActionResult> AddExperience(ExperienceRequest request, CancellationToken ct) =>
        Execute(async id => StatusCode(201, await service.SaveExperienceAsync(id, null, request, ct)));
    [HttpPut("experiences/{experienceId:long}")]
    public Task<IActionResult> UpdateExperience(long experienceId, ExperienceRequest request, CancellationToken ct) =>
        Execute(async id => Ok(await service.SaveExperienceAsync(id, experienceId, request, ct)));
    [HttpDelete("experiences/{experienceId:long}")]
    public Task<IActionResult> DeleteExperience(long experienceId, CancellationToken ct) => Execute(async id =>
    { await service.DeleteExperienceAsync(id, experienceId, ct); return NoContent(); });

    [HttpPut("skills")]
    public Task<IActionResult> ReplaceSkills(ReplaceSkillsRequest request, CancellationToken ct) =>
        Execute(async id => Ok(await service.ReplaceSkillsAsync(id, request, ct)));
}

[ApiController]
[Route("api/skills")]
public sealed class SkillsController(CandidateProfileService service) : ControllerBase
{
    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> Search([FromQuery] string? q, CancellationToken ct,
        [FromQuery, Range(1, 100)] int limit = 50) =>
        Ok(await service.SearchSkillsAsync(q, ct, limit));
}
