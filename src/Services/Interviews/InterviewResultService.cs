using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Interviews;

public sealed class InterviewResultService(AppDbContext db, TimeProvider clock) : IInterviewResultQuery
{
    public Task<bool> HasRecordedResultAsync(string applicationId, CancellationToken cancellationToken = default) =>
        db.Interviews.AnyAsync(value => value.ApplicationId == applicationId &&
            value.ResultRecordedAtUtc != null, cancellationToken);

    internal async Task<(InterviewDetailResponse? Detail, InterviewConflict? Conflict, bool Forbidden)> RecordAsync(
        string recruiterId, string interviewId, string resultNote, long expectedVersion, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ownedInterview = db.Interviews.Where(value => value.InterviewId == interviewId &&
            value.Application.Job.RecruiterId == recruiterId && value.Application.Job.DeletedAtUtc == null);

        // Use the Job lock already used by Apply and Update. Resolve ownership again after acquiring it.
        if (db.Database.IsSqlServer())
        {
            var jobId = await ownedInterview.Select(value => value.Application.JobId).SingleOrDefaultAsync(ct);
            if (jobId is null) return (null, null, false);
            var job = await db.Jobs.FromSqlInterpolated(
                $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (job is null || job.RecruiterId != recruiterId || job.DeletedAtUtc is not null)
                return (null, null, false);
        }

        var canRecord = await db.Users.AnyAsync(user => user.UserId == recruiterId &&
            user.RoleId == "RECRUITER" && user.AccountStatus == AccountStatus.ACTIVE && user.DeletedAtUtc == null, ct);
        if (!canRecord) return (null, null, true);

        var interview = await ownedInterview
            .Include(value => value.Application).ThenInclude(application => application.Candidate)
            .Include(value => value.Application).ThenInclude(application => application.Job).ThenInclude(job => job.Company)
            .SingleOrDefaultAsync(ct);
        if (interview is null) return (null, null, false);

        var now = clock.GetUtcNow().UtcDateTime;
        var conflict = InterviewRules.CheckResult(interview, interview.Application.Status, expectedVersion, now);
        if (conflict is not null) return (null, conflict, false);

        interview.ResultNote = resultNote.Trim();
        interview.ResultRecordedAtUtc ??= now;
        interview.UpdatedAtUtc = now;
        interview.Version++;

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (null, InterviewConflict.StaleVersion, false);
        }

        var application = interview.Application;
        return (new InterviewDetailResponse(
            interview.InterviewId, interview.ApplicationId, application.JobId, application.Job.Title,
            application.Job.Company.Name, application.Candidate.FullName, AsUtc(interview.ScheduledAtUtc),
            interview.Mode.ToString(), interview.MeetingLink, interview.Location, interview.ConfirmationStatus.ToString(),
            interview.ConfirmedAtUtc is { } confirmedAt ? AsUtc(confirmedAt) : null,
            interview.ScheduleVersion, interview.Version, true, interview.ResultNote,
            AsUtc(interview.ResultRecordedAtUtc.Value)), null, false);
    }

    private static DateTimeOffset AsUtc(DateTime date) => new(DateTime.SpecifyKind(date, DateTimeKind.Utc));
}
