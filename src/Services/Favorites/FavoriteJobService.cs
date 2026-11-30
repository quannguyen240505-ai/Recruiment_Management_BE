using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Favorites;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Favorites;

public sealed class FavoriteJobService : IFavoriteJobService
{
    private readonly AppDbContext _db;

    public FavoriteJobService(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<FavoriteJobResponse>> ListAsync(
        string candidateId, CancellationToken ct = default)
    {
        await VerifyCandidateAsync(candidateId, ct);

        // Do NOT filter OPEN/expired jobs: saved jobs must retain their real status.
        var favorites = await _db.FavoriteJobs
            .AsNoTracking()
            .Include(f => f.Job).ThenInclude(j => j.Company)
            .Where(f => f.CandidateId == candidateId)
            .OrderByDescending(f => f.SavedAtUtc)
            .ThenBy(f => f.JobId)
            .ToListAsync(ct);

        return favorites.Select(ToResponse).ToList();
    }

    public async Task<FavoriteSaveResult> AddAsync(
        string candidateId, string jobId, CancellationToken ct = default)
    {
        await VerifyCandidateAsync(candidateId, ct);
        if (string.IsNullOrWhiteSpace(jobId))
            throw new FavoriteJobNotFoundException();

        // Query the existing favorite before the status check: saving the same job
        // remains idempotent even after that job has closed.
        bool exists = await _db.FavoriteJobs.AsNoTracking().AnyAsync(
            f => f.CandidateId == candidateId && f.JobId == jobId, ct);

        var job = await _db.Jobs.AsNoTracking()
            .Include(j => j.Company)
            .SingleOrDefaultAsync(j => j.JobId == jobId, ct);
        if (job is null) throw new FavoriteJobNotFoundException();

        if (exists)
        {
            var old = await _db.FavoriteJobs.AsNoTracking().SingleAsync(
                f => f.CandidateId == candidateId && f.JobId == jobId, ct);
            return new FavoriteSaveResult(false, ToResponse(old, job));
        }

        if (!IsAcceptingApplications(job))
            throw new FavoriteJobUnavailableException();

        var favorite = new FavoriteJob
        {
            CandidateId = candidateId,
            JobId = jobId,
            SavedAtUtc = DateTime.UtcNow
        };
        _db.FavoriteJobs.Add(favorite);

        try
        {
            await _db.SaveChangesAsync(ct);
            return new FavoriteSaveResult(true, ToResponse(favorite, job));
        }
        catch (DbUpdateException)
        {
            // A competing request may have won the composite-key insert.
            // Only treat the error as an idempotent success if the row now exists.
            _db.Entry(favorite).State = EntityState.Detached;
            var stored = await _db.FavoriteJobs.AsNoTracking().SingleOrDefaultAsync(
                f => f.CandidateId == candidateId && f.JobId == jobId, ct);
            if (stored is null) throw;
            return new FavoriteSaveResult(false, ToResponse(stored, job));
        }
    }

    public async Task RemoveAsync(string candidateId, string jobId, CancellationToken ct = default)
    {
        await VerifyCandidateAsync(candidateId, ct);
        if (string.IsNullOrWhiteSpace(jobId))
            throw new FavoriteJobNotFoundException();

        // Scoped by authenticated candidate; another candidate's favorite is untouched.
        // Idempotent DELETE: removing a missing favorite is also a 204.
        await _db.FavoriteJobs
            .Where(f => f.CandidateId == candidateId && f.JobId == jobId)
            .ExecuteDeleteAsync(ct);
    }

    private async Task VerifyCandidateAsync(string candidateId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(candidateId) ||
            !await _db.Users.AsNoTracking().AnyAsync(u =>
                u.UserId == candidateId &&
                u.RoleId == "CANDIDATE" &&
                u.AccountStatus == AccountStatus.ACTIVE &&
                u.DeletedAtUtc == null, ct))
            throw new FavoriteAccessException();
    }

    private static bool IsExpired(Job job) =>
        job.Deadline < DateTime.UtcNow.Date.AddDays(1);

    private static bool IsAcceptingApplications(Job job) =>
        job.Status == JobStatus.OPEN &&
        job.DeletedAtUtc == null &&
        !IsExpired(job);

    private static FavoriteJobResponse ToResponse(FavoriteJob item) => ToResponse(item, item.Job);

    private static FavoriteJobResponse ToResponse(FavoriteJob item, Job job) => new(
        job.JobId,
        job.Title,
        job.Company.Name,
        job.Location,
        job.JobType.ToString(),
        job.Status.ToString(),
        job.Deadline,
        item.SavedAtUtc,
        IsExpired(job),
        job.DeletedAtUtc != null,
        IsAcceptingApplications(job));
}
