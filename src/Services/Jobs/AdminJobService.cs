using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Services.Jobs;

public class AdminJobService
{
    private readonly AppDbContext _context;
    private readonly RequestMutationSession? _requestSession;

    public AdminJobService(AppDbContext context, RequestMutationSession? requestSession = null)
    {
        _context = context;
        _requestSession = requestSession;
    }

    private async Task EnsureActiveAdminAsync(string adminId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(adminId) ||
            !await _context.Users.AsNoTracking().AnyAsync(u =>
                u.UserId == adminId &&
                u.RoleId == "ADMIN" &&
                u.AccountStatus == AccountStatus.ACTIVE &&
                u.DeletedAtUtc == null, ct))
        {
            throw new UnauthorizedAccessException("Active Admin account required.");
        }
    }

    private static JobStatus ParseStatus(string value)
    {
        var name = Enum.GetNames<JobStatus>().FirstOrDefault(x =>
            string.Equals(x, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name == null)
            throw new ArgumentException("Invalid job status.");
        return Enum.Parse<JobStatus>(name);
    }

    public async Task<PagedResult<JobSummaryResponse>> GetJobsAsync(
        string adminId, string? search = null, string? status = null,
        int page = 1, int pageSize = 10, CancellationToken ct = default)
    {
        await EnsureActiveAdminAsync(adminId, ct);

        if (page < 1 || pageSize < 1 || pageSize > 100)
            throw new ArgumentException("Invalid pagination.");

        long skip = ((long)page - 1) * pageSize;
        if (skip > int.MaxValue)
            throw new ArgumentException("Page exceeds pagination limit.");

        var query = _context.Jobs.AsNoTracking()
            .Where(j => j.DeletedAtUtc == null);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var keyword = search.Trim().ToLowerInvariant();
            query = query.Where(j =>
                j.Title.ToLower().Contains(keyword) ||
                j.Company.Name.ToLower().Contains(keyword));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsedStatus = ParseStatus(status);
            query = query.Where(j => j.Status == parsedStatus);
        }

        var totalCount = await query.CountAsync(ct);

        var jobs = await query
            .OrderByDescending(j => j.CreatedAt)
            .ThenBy(j => j.JobId)
            .Skip((int)skip)
            .Take(pageSize)
            .Select(j => new
            {
                j.JobId,
                j.Title,
                j.Status,
                CompanyName = j.Company.Name,
                j.Deadline,
                j.CreatedAt
            }).ToListAsync(ct);

        return new PagedResult<JobSummaryResponse>
        {
            Items = jobs.Select(j => new JobSummaryResponse
            {
                JobId = j.JobId,
                Title = j.Title,
                Status = j.Status.ToString(),
                CompanyName = j.CompanyName,
                Deadline = j.Deadline,
                CreatedAt = j.CreatedAt
            }).ToList(),
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<JobDetailResponse?> GetJobDetailAsync(
        string adminId, string jobId, CancellationToken ct = default)
    {
        await EnsureActiveAdminAsync(adminId, ct);

        var job = await _context.Jobs.AsNoTracking()
            .Include(j => j.Company)
            .Include(j => j.JobSkills).ThenInclude(js => js.Skill)
            .FirstOrDefaultAsync(j => j.JobId == jobId &&
                j.DeletedAtUtc == null, ct);

        if (job == null) return null;

        return new JobDetailResponse
        {
            JobId = job.JobId,
            CategoryId = job.CategoryId,
            Title = job.Title,
            Description = job.Description,
            Requirements = job.Requirements,
            Location = job.Location,
            JobType = job.JobType.ToString(),
            Experience = job.Experience,
            NumberOfPositions = job.NumberOfPositions,
            SalaryMin = job.SalaryMin,
            SalaryMax = job.SalaryMax,
            Deadline = job.Deadline,
            Status = job.Status.ToString(),
            CreatedAt = job.CreatedAt,
            Company = new JobCompanyResponse
            {
                CompanyId = job.Company.CompanyId,
                Name = job.Company.Name,
                Website = job.Company.Website,
                Address = job.Company.Address,
                Description = job.Company.Description
            },
            Skills = job.JobSkills.Select(js => new JobSkillResponse
            {
                SkillId = js.SkillId,
                Name = js.Skill.Name
            }).OrderBy(s => s.Name).ToList()
        };
    }

    public async Task<CloseJobResponse?> CloseJobAsync(
        string adminId, string jobId, AdminCloseJobRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(adminId))
            throw new UnauthorizedAccessException("Active Admin account required.");

        // The caller's authenticated session must remain valid under the shared User-first lock.
        // Only the transaction owner may commit or dispose the transaction.
        await using var transaction = _context.Database.IsSqlServer() && _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(ct) : null;
        var actor = await UserMutationLock.ForUpdate(_context, adminId)
            .AsNoTracking().SingleOrDefaultAsync(ct);
        _requestSession?.Validate(actor, adminId, "ADMIN");
        if (actor is null || actor.RoleId != "ADMIN" ||
            actor.AccountStatus != AccountStatus.ACTIVE || actor.DeletedAtUtc != null)
            throw new UnauthorizedAccessException("Active Admin account required.");

        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("Invalid JobId.");

        var expected = ParseStatus(request.ExpectedStatus);

        var query = _context.Jobs.Where(j =>
            j.JobId == jobId && j.DeletedAtUtc == null);

        var current = await query.AsNoTracking()
            .Select(j => (JobStatus?)j.Status).FirstOrDefaultAsync(ct);

        if (current == null) return null;

        if (current == JobStatus.CLOSED)
            return ClosedResponse(jobId, true);

        if (current != expected ||
            (expected != JobStatus.OPEN && expected != JobStatus.PAUSED))
            throw new AdminJobConflictException();

        var affected = await query
            .Where(j => j.Status == expected &&
                _context.Users.Any(u => u.UserId == adminId &&
                    u.RoleId == "ADMIN" &&
                    u.AccountStatus == AccountStatus.ACTIVE &&
                    u.DeletedAtUtc == null))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, JobStatus.CLOSED), ct);

        if (affected == 1)
        {
            if (transaction is not null) await transaction.CommitAsync(ct);
            return ClosedResponse(jobId, false);
        }

        await EnsureActiveAdminAsync(adminId, ct);

        current = await query.AsNoTracking()
            .Select(j => (JobStatus?)j.Status).FirstOrDefaultAsync(ct);

        if (current == null) return null;

        if (current == JobStatus.CLOSED)
            return ClosedResponse(jobId, true);

        throw new AdminJobConflictException();
    }

    private static CloseJobResponse ClosedResponse(string jobId, bool alreadyClosed)
    {
        return new CloseJobResponse
        {
            JobId = jobId,
            Status = "CLOSED",
            AlreadyClosed = alreadyClosed
        };
    }
}

public sealed class AdminJobConflictException : Exception
{
    public AdminJobConflictException()
        : base("Job status has changed. Please refresh and try again.")
    {
    }
}
