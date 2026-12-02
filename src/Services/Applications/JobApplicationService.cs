using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Applications;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Applications;

public sealed class JobApplicationService : IJobApplicationService
{
    private readonly AppDbContext _db;
    public JobApplicationService(AppDbContext db) => _db = db;

    public async Task<JobApplicationResponse> ApplyAsync(
        string candidateId, string jobId, string cvId, CancellationToken ct = default)
    {
        await VerifyCandidateAsync(candidateId, ct);

        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(cvId))
            throw new ApplicationInputException();

        // Serialize Apply and Close operations on the same SQL Server Job.
        // Keep the existing behavior for SQLite-based tests.
        await using var transaction = _db.Database.IsSqlServer()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;

        var job = _db.Database.IsSqlServer()
            ? await _db.Jobs
                .FromSqlInterpolated(
                    $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct)
            : await _db.Jobs.AsNoTracking().SingleOrDefaultAsync(
                j => j.JobId == jobId, ct);

        // Preserve duplicate submission behavior even for closed Jobs.
        if (await _db.Applications.AsNoTracking().AnyAsync(a =>
            a.CandidateId == candidateId && a.JobId == jobId, ct))
            throw new ApplicationAlreadyExistsException();

        if (job is null || job.DeletedAtUtc != null)
            throw new ApplicationJobNotFoundException();
        if (job.Status != JobStatus.OPEN || job.Deadline < DateTime.UtcNow.Date.AddDays(1))
            throw new ApplicationJobUnavailableException();

        // Do not leak the existence or ownership of another Candidate's CV.
        var validCv = await _db.CandidateCvs.AsNoTracking().AnyAsync(cv =>
            cv.CvId == cvId && cv.UserId == candidateId && cv.DeletedAtUtc == null, ct);
        if (!validCv) throw new ApplicationCvNotFoundException();

        var application = new Application
        {
            CandidateId = candidateId,
            JobId = jobId,
            CvId = cvId,
            Status = ApplicationStatus.APPLIED,
            AppliedAtUtc = DateTime.UtcNow
        };
        _db.Applications.Add(application);

        try
        {
            // SaveChanges is transactional: no partial Application persists on failure.
            // The UNIQUE CandidateId/JobId index remains authoritative for races.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Detach the failed insert to avoid later accidental re-submission.
            _db.Entry(application).State = EntityState.Detached;

            if (transaction is not null)
                await transaction.RollbackAsync(ct);

            // Only reinterpret the exception if a competing request actually won.
            bool alreadyApplied = await _db.Applications.AsNoTracking().AnyAsync(a =>
                a.CandidateId == candidateId && a.JobId == jobId, ct);
            if (alreadyApplied) throw new ApplicationAlreadyExistsException();
            throw;
        }

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return ToResponse(application);
    }

    public async Task<IReadOnlyList<JobApplicationResponse>> ListMineAsync(
        string candidateId, CancellationToken ct = default)
    {
        await VerifyCandidateAsync(candidateId, ct);
        var rows = await _db.Applications.AsNoTracking()
            .Where(a => a.CandidateId == candidateId)
            .OrderByDescending(a => a.AppliedAtUtc)
            .ThenBy(a => a.ApplicationId)
            .ToListAsync(ct);
        return rows.Select(ToResponse).ToArray();
    }

    private async Task VerifyCandidateAsync(string candidateId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(candidateId) ||
            !await _db.Users.AsNoTracking().AnyAsync(u =>
                u.UserId == candidateId && u.RoleId == "CANDIDATE" &&
                u.AccountStatus == AccountStatus.ACTIVE && u.DeletedAtUtc == null, ct))
            throw new ApplicationAccessException();
    }

    private static JobApplicationResponse ToResponse(Application a) => new(
        a.ApplicationId, a.JobId, a.CvId, a.Status.ToString(), a.AppliedAtUtc);
}
