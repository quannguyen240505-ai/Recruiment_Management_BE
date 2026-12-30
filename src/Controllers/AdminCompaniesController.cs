using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Companies;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Controllers;

[ApiController]
[Route("api/admin/companies")]
[Authorize(Policy = "RequireAdminRole")]
public sealed class AdminCompaniesController(AppDbContext db, RequestMutationSession requestSession) : ControllerBase
{
    private static readonly Expression<Func<Company, CompanyResponse>> Project = company =>
        new CompanyResponse(company.CompanyId, company.Name, company.Website, company.Address, company.Description);

    [HttpGet]
    public async Task<ActionResult<CompanyListResponse>> Get(
        [FromQuery] CompanyListRequest request, CancellationToken cancellationToken)
    {
        var query = db.Companies.AsNoTracking();
        if (request.Search is { Length: > 0 } search)
        {
            query = query.Where(company => company.Name.Contains(search));
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var offset = (request.Page - 1L) * request.PageSize;
        if (offset >= totalCount)
        {
            return new CompanyListResponse([], request.Page, request.PageSize, totalCount);
        }

        var items = await query.OrderBy(company => company.Name)
            .ThenBy(company => company.CompanyId)
            .Skip((int)offset)
            .Take(request.PageSize)
            .Select(Project)
            .ToListAsync(cancellationToken);

        return new CompanyListResponse(items, request.Page, request.PageSize, totalCount);
    }

    [HttpGet("{companyId}")]
    public async Task<ActionResult<CompanyResponse>> GetById(string companyId, CancellationToken cancellationToken)
    {
        var company = await db.Companies.AsNoTracking()
            .Where(company => company.CompanyId == companyId)
            .Select(Project)
            .SingleOrDefaultAsync(cancellationToken);

        return company is null ? NotFound() : company;
    }

    [HttpPut("{companyId}")]
    public async Task<ActionResult<CompanyResponse>> Update(
        string companyId, UpdateCompanyRequest request, CancellationToken cancellationToken)
    {
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(actorId)) return Unauthorized();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var actor = await UserMutationLock.ForUpdate(db, actorId)
                .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            requestSession.Validate(actor, actorId, "ADMIN");

            var company = await db.Companies.SingleOrDefaultAsync(
                company => company.CompanyId == companyId, cancellationToken);
            if (company is null) return NotFound();

            company.Name = request.Name!;
            company.Website = request.Website;
            company.Address = request.Address;
            company.Description = request.Description;

            // PUT replaces all editable fields together, including unchanged values.
            var entry = db.Entry(company);
            entry.Property(value => value.Name).IsModified = true;
            entry.Property(value => value.Website).IsModified = true;
            entry.Property(value => value.Address).IsModified = true;
            entry.Property(value => value.Description).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new CompanyResponse(company.CompanyId, company.Name, company.Website, company.Address, company.Description);
        }
        catch (MutationSessionInvalidException)
        {
            return Unauthorized();
        }
    }
}
