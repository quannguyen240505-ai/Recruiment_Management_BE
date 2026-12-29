using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Admin;

public sealed class AdminDashboardService
{
    private readonly AppDbContext _db;

    public AdminDashboardService(AppDbContext db)
    {
        _db = db;
    }

    public async Task<AdminDashboardStatisticsResponse> GetStatisticsAsync(
        string adminId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(adminId))
            throw new UnauthorizedAccessException("Admin identity is required.");

        var isAdmin = await _db.Users.AsNoTracking().AnyAsync(
            u => u.UserId == adminId
                && u.RoleId == "ADMIN"
                && u.AccountStatus == AccountStatus.ACTIVE
                && u.DeletedAtUtc == null, ct);

        if (!isAdmin)
            throw new UnauthorizedAccessException("Admin account is not authorized.");

        // SCRUM-75 AC2: Include all non-deleted users regardless of account status.
        var users = _db.Users.AsNoTracking()
            .Where(u => u.DeletedAtUtc == null);

        var userCounts = await users
            .GroupBy(u => 1)
            .Select(g => new
            {
                Total = g.LongCount(),
                Candidates = g.LongCount(u => u.RoleId == "CANDIDATE"),
                Recruiters = g.LongCount(u => u.RoleId == "RECRUITER")
            })
            .SingleOrDefaultAsync(ct);

        // SCRUM-75 AC2: Count existing jobs using the same soft-delete rule as Admin Job List.
        var totalCompanies = await _db.Companies.AsNoTracking().LongCountAsync(ct);
        var totalJobs = await _db.Jobs.AsNoTracking().LongCountAsync(job => job.DeletedAtUtc == null, ct);
        var totalApplications = await _db.Applications.AsNoTracking().LongCountAsync(ct);

        return new AdminDashboardStatisticsResponse
        {
            TotalUsers = userCounts?.Total ?? 0,
            TotalCandidates = userCounts?.Candidates ?? 0,
            TotalRecruiters = userCounts?.Recruiters ?? 0,
            TotalCompanies = totalCompanies,
            TotalJobs = totalJobs,
            TotalApplications = totalApplications
        };
    }
}
