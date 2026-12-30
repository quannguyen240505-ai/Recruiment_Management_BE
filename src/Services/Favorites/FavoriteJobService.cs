using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Favorites;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Services.Favorites;

public sealed class FavoriteJobService : IFavoriteJobService
{
    private readonly AppDbContext _db;

    private readonly long? _expectedAuthVersion;
    private readonly RequestMutationSession? _requestSession;

    public FavoriteJobService(AppDbContext db) : this(db, null) { }

    // QA prototype: callers may supply the already authenticated version explicitly.
    // Production JWT-to-service wiring is intentionally not part of this proof.
    public FavoriteJobService(AppDbContext db, long? expectedAuthVersion, RequestMutationSession? requestSession = null)
    {
        _db = db;
        _expectedAuthVersion = expectedAuthVersion;
        _requestSession = requestSession;
    }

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

    // SQL Server serializes mutations for a job using the same lock order as Apply.
    private IQueryable<Job> JobsForMutation(string jobId) => _db.Database.IsSqlServer()
        ? _db.Jobs.FromSqlInterpolated($"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
        : _db.Jobs.Where(j => j.JobId == jobId);

    public async Task<FavoriteSaveResult> AddAsync(
        string candidateId, string jobId, CancellationToken ct = default)
    {
        // HTTP mutations validate the original session under the transaction lock.
        if (_requestSession is null) await VerifyCandidateAsync(candidateId, ct);
        if (string.IsNullOrWhiteSpace(jobId))
            throw new FavoriteJobNotFoundException();

        await using var transaction = _db.Database.IsSqlServer()
            ? await _db.Database.BeginTransactionAsync(ct) : null;
        await VerifyCandidateForMutationAsync(candidateId, ct);
        var job = await JobsForMutation(jobId).AsNoTracking()
            .Include(j => j.Company).SingleOrDefaultAsync(ct);
        if (job is null) throw new FavoriteJobNotFoundException();

        // Read once: no AnyAsync -> SingleAsync race when a favorite is removed.
        var old = await _db.FavoriteJobs.AsNoTracking().SingleOrDefaultAsync(
            f => f.CandidateId == candidateId && f.JobId == jobId, ct);
        if (old is not null)
        {
            if (transaction is not null) await transaction.CommitAsync(ct);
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
            if (transaction is not null) await transaction.CommitAsync(ct);
            return new FavoriteSaveResult(true, ToResponse(favorite, job));
        }
        catch (DbUpdateException)
        {
            _db.Entry(favorite).State = EntityState.Detached;
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
            // Preserve existing duplicate fallback for non-SQL Server test providers.
            var stored = await _db.FavoriteJobs.AsNoTracking().SingleOrDefaultAsync(
                f => f.CandidateId == candidateId && f.JobId == jobId, ct);
            if (stored is null) throw;
            return new FavoriteSaveResult(false, ToResponse(stored, job));
        }
    }

    public async Task RemoveAsync(string candidateId, string jobId, CancellationToken ct = default)
    {
        // HTTP mutations validate the original session under the transaction lock.
        if (_requestSession is null) await VerifyCandidateAsync(candidateId, ct);
        if (string.IsNullOrWhiteSpace(jobId))
            throw new FavoriteJobNotFoundException();
        await using var transaction = _db.Database.IsSqlServer()
            ? await _db.Database.BeginTransactionAsync(ct) : null;
        await VerifyCandidateForMutationAsync(candidateId, ct);
        if (transaction is not null)
            await JobsForMutation(jobId).AsNoTracking().SingleOrDefaultAsync(ct);
        await _db.FavoriteJobs.Where(f => f.CandidateId == candidateId && f.JobId == jobId)
            .ExecuteDeleteAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    private async Task VerifyCandidateForMutationAsync(string candidateId, CancellationToken ct)
    {
        var user = await UserMutationLock.ForUpdate(_db, candidateId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (_requestSession is not null)
        {
            _requestSession.Validate(user, candidateId, "CANDIDATE");
            return;
        }
        if (user is null || user.RoleId != "CANDIDATE" || user.AccountStatus != AccountStatus.ACTIVE ||
            user.DeletedAtUtc != null || (_expectedAuthVersion is long expected && user.AuthVersion != expected))
            throw new FavoriteAccessException();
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
