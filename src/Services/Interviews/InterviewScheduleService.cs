using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Services.Interviews;

public sealed class InterviewScheduleService(AppDbContext db, TimeProvider clock,
    ApplicationTransitionService transition, INotificationEventWriter events,
    RequestMutationSession requestSession)
{
    internal async Task<(InterviewDetailResponse? Detail, InterviewConflict? Conflict)> CreateAsync(
        string recruiterId, string jobId, string applicationId, InterviewSchedule schedule,
        long expectedApplicationVersion, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await ValidateActorAsync(recruiterId, ct);
        if (!await LockOwnedJobAsync(recruiterId, jobId, ct)) return (null, null);

        var application = await db.Applications.Include(a => a.Candidate)
            .Include(a => a.Job).ThenInclude(j => j.Company)
            .SingleOrDefaultAsync(a => a.ApplicationId == applicationId && a.JobId == jobId &&
                a.Job.RecruiterId == recruiterId && a.Job.DeletedAtUtc == null, ct);
        if (application is null) return (null, null);
        if (application.StatusVersion != expectedApplicationVersion || application.StatusVersion == long.MaxValue)
            return (null, InterviewConflict.StaleVersion);

        var exists = await db.Interviews.AnyAsync(i => i.ApplicationId == applicationId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var (interview, conflict) = InterviewRules.Create(application, exists, Canonical(schedule), now);
        if (conflict is not null) return (null, conflict);
        try
        {
            // Shared transition stages the status event exactly once. The caller owns the transaction.
            transition.StageTransition(application, recruiterId, ApplicationStatus.SHORTLISTED,
                ApplicationStatus.INTERVIEW, expectedApplicationVersion, hasScheduledInterview: true);
            interview!.Application = application;
            db.Interviews.Add(interview);
            events.EnqueueInterviewScheduled(application, application.Job.Title, Snapshot(interview), now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (ToResponse(interview), null);
        }
        catch (ApplicationStatusConflictException)
        {
            db.ChangeTracker.Clear();
            return (null, InterviewConflict.StaleVersion);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return (null, InterviewConflict.StaleVersion);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    internal async Task<(InterviewDetailResponse? Detail, InterviewConflict? Conflict)> RescheduleAsync(
        string recruiterId, string interviewId, InterviewSchedule schedule, long expectedVersion, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await ValidateActorAsync(recruiterId, ct);
        var owned = db.Interviews.Where(i => i.InterviewId == interviewId &&
            i.Application.Job.RecruiterId == recruiterId && i.Application.Job.DeletedAtUtc == null);
        var jobId = await owned.Select(i => i.Application.JobId).SingleOrDefaultAsync(ct);
        if (jobId is null || !await LockOwnedJobAsync(recruiterId, jobId, ct)) return (null, null);
        var interview = await owned.Include(i => i.Application).ThenInclude(a => a.Candidate)
            .Include(i => i.Application).ThenInclude(a => a.Job).ThenInclude(j => j.Company)
            .SingleOrDefaultAsync(ct);
        if (interview is null) return (null, null);
        if (interview.Version == long.MaxValue || interview.ScheduleVersion == long.MaxValue)
            return (null, InterviewConflict.StaleVersion);
        var now = clock.GetUtcNow().UtcDateTime;
        var (changed, conflict) = InterviewRules.Reschedule(interview, interview.Application.Status,
            expectedVersion, Canonical(schedule), now);
        if (conflict is not null) return (null, conflict);
        try
        {
            if (changed)
            {
                events.EnqueueInterviewRescheduled(interview.Application, interview.Application.Job.Title,
                    Snapshot(interview), now);
                await db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);
            return (ToResponse(interview), null);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return (null, InterviewConflict.StaleVersion);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task ValidateActorAsync(string recruiterId, CancellationToken ct)
    {
        var actor = await UserMutationLock.ForUpdate(db, recruiterId).AsNoTracking().SingleOrDefaultAsync(ct);
        requestSession.Validate(actor, recruiterId, "RECRUITER");
    }

    private async Task<bool> LockOwnedJobAsync(string recruiterId, string jobId, CancellationToken ct)
    {
        var job = db.Database.IsSqlServer()
            ? await db.Jobs.FromSqlInterpolated(
                $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking().SingleOrDefaultAsync(ct)
            : await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.JobId == jobId, ct);
        return job is not null && job.RecruiterId == recruiterId && job.DeletedAtUtc == null;
    }

    private static InterviewSchedule Canonical(InterviewSchedule schedule) => schedule with
    {
        MeetingLink = schedule.Mode == InterviewMode.ONLINE ? schedule.MeetingLink : null,
        Location = schedule.Mode == InterviewMode.OFFLINE ? schedule.Location : null
    };

    private static NotificationScheduleSnapshot Snapshot(Interview i) => new(i.InterviewId, i.ScheduleVersion,
        DateTime.SpecifyKind(i.ScheduledAtUtc, DateTimeKind.Utc), i.Mode.ToString(), i.MeetingLink, i.Location);

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTimeOffset? OptionalUtc(DateTime? value) => value is { } date ? Utc(date) : null;
    private static InterviewDetailResponse ToResponse(Interview i) => new(i.InterviewId, i.ApplicationId,
        i.Application.JobId, i.Application.Job.Title, i.Application.Job.Company.Name, i.Application.Candidate.FullName,
        Utc(i.ScheduledAtUtc), i.Mode.ToString(), i.MeetingLink, i.Location, i.ConfirmationStatus.ToString(),
        OptionalUtc(i.ConfirmedAtUtc), i.ScheduleVersion, i.Version, i.ResultRecordedAtUtc.HasValue,
        i.ResultNote, OptionalUtc(i.ResultRecordedAtUtc));
}
