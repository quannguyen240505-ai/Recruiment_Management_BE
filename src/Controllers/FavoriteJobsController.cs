using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Services.Favorites;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/favorite-jobs")]
[Authorize(Policy = "RequireCandidateRole")]
public sealed class FavoriteJobsController : ControllerBase
{
    private readonly IFavoriteJobService _service;

    public FavoriteJobsController(IFavoriteJobService service) => _service = service;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return Unauthorized();
        try { return Ok(await _service.ListAsync(id, ct)); }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
        catch (FavoriteAccessException) { return Forbid(); }
    }

    [HttpPost("{jobId}")]
    public async Task<IActionResult> Add(string jobId, CancellationToken ct)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return Unauthorized();
        try
        {
            var result = await _service.AddAsync(id, jobId, ct);
            if (result.Created) return StatusCode(201, result.Favorite);
            return Ok(result.Favorite);
        }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
        catch (FavoriteAccessException) { return Forbid(); }
        catch (FavoriteJobNotFoundException ex)
        {
            return NotFound(new ProblemDetails { Title = "Job not found", Detail = ex.Message, Status = 404 });
        }
        catch (FavoriteJobUnavailableException ex)
        {
            return Conflict(new ProblemDetails { Title = "Job unavailable", Detail = ex.Message, Status = 409 });
        }
    }

    [HttpDelete("{jobId}")]
    public async Task<IActionResult> Remove(string jobId, CancellationToken ct)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return Unauthorized();
        try
        {
            await _service.RemoveAsync(id, jobId, ct);
            return NoContent();
        }
        catch (MutationSessionInvalidException) { return Unauthorized(); }
        catch (FavoriteAccessException) { return Forbid(); }
        catch (FavoriteJobNotFoundException ex)
        {
            return NotFound(new ProblemDetails { Title = "Job not found", Detail = ex.Message, Status = 404 });
        }
    }
}
