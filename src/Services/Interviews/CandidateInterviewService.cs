using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Services.Interviews;

public sealed class CandidateInterviewService(AppDbContext db, TimeProvider clock, RequestMutationSession? requestSession = null)
{
    internal Task<bool> IsActiveCandidateAsync(string candidateId, CancellationToken ct) =>
        db.Users.AnyAsync(user => user.UserId == candidateId && user.RoleId == "CANDIDATE" &&
            user.AccountStatus == AccountStatus.ACTIVE && user.DeletedAtUtc == null, ct);

    private IQueryable<Interview> Owned(string candidateId) =>
        db.Interviews.Where(value => value.Application.CandidateId == candidateId);

    private static IQueryable<Interview> WithDetails(IQueryable<Interview> query) =>
        query.Include(value => value.Application).ThenInclude(application => application.Job)
            .ThenInclude(job => job.Company);

    internal async Task<CandidateInterviewPage> ListAsync(string candidateId, int page, int pageSize, CancellationToken ct)
    {
        var query = Owned(candidateId).AsNoTracking();
        var total = await query.CountAsync(ct);
        var offset = ((long)page - 1) * pageSize;
        if (offset >= total) return new CandidateInterviewPage([], page, pageSize, total);

        var rows = await WithDetails(query.OrderBy(value => value.ScheduledAtUtc)
            .ThenBy(value => value.InterviewId).Skip((int)offset).Take(pageSize)).ToListAsync(ct);
        return new CandidateInterviewPage(rows.Select(ToResponse).ToArray(), page, pageSize, total);
    }

    internal async Task<CandidateInterviewResponse?> DetailAsync(string candidateId, string interviewId, CancellationToken ct)
    {
        var row = await WithDetails(Owned(candidateId).AsNoTracking())
            .SingleOrDefaultAsync(value => value.InterviewId == interviewId, ct);
        return row is null ? null : ToResponse(row);
    }

    internal async Task<(CandidateInterviewResponse? Detail, InterviewConflict? Conflict, bool Forbidden)> ConfirmAsync(
        string candidateId, string interviewId, long expectedScheduleVersion, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Lock the actor before any Job/Application/Interview lookup.
        var actor = await UserMutationLock.ForUpdate(db, candidateId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (requestSession is not null)
            requestSession.Validate(actor, candidateId, "CANDIDATE");
        else if (actor is null || actor.RoleId != "CANDIDATE" ||
                 actor.AccountStatus != AccountStatus.ACTIVE || actor.DeletedAtUtc != null)
            return (null, null, true);

        var owned = Owned(candidateId).Where(value => value.InterviewId == interviewId);

        // Match the Job lock used by InterviewResultService and existing Job/Application writes.
        // Read the interview again after the lock, never mutate a pre-lock tracked snapshot.
        if (db.Database.IsSqlServer())
        {
            var jobId = await owned.Select(value => value.Application.JobId).SingleOrDefaultAsync(ct);
            if (jobId is null) return (null, null, false);
            var job = await db.Jobs.FromSqlInterpolated(
                $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (job is null) return (null, null, false);
        }

        var interview = await WithDetails(owned).SingleOrDefaultAsync(ct);
        if (interview is null) return (null, null, false);

        var (changed, conflict) = InterviewRules.Confirm(interview, interview.Application.Status,
            expectedScheduleVersion, clock.GetUtcNow().UtcDateTime);
        if (conflict is not null) return (null, conflict, false);

        try
        {
            if (changed) await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (null, InterviewConflict.StaleVersion, false);
        }

        return (ToResponse(interview), null, false);
    }

    private static CandidateInterviewResponse ToResponse(Interview value) => new(
        value.InterviewId, value.ApplicationId, value.Application.JobId, value.Application.Job.Title,
        value.Application.Job.Company.Name, AsUtc(value.ScheduledAtUtc), value.Mode.ToString(),
        value.MeetingLink, value.Location, value.ConfirmationStatus.ToString(),
        value.ConfirmedAtUtc is { } confirmedAt ? AsUtc(confirmedAt) : null,
        value.ScheduleVersion, value.ResultRecordedAtUtc.HasValue);

    private static DateTimeOffset AsUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
