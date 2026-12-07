using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Job;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/recruiter/job-categories")]
[Authorize(Policy = "RequireRecruiterRole")]
public sealed class RecruiterJobCategoriesController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<JobCategoryResponse>>> Get(CancellationToken cancellationToken)
    {
        return await db.Categories
            .AsNoTracking()
            .OrderBy(category => category.Name)
            .ThenBy(category => category.CategoryId)
            .Select(category => new JobCategoryResponse(category.CategoryId, category.Name))
            .ToListAsync(cancellationToken);
    }
}
