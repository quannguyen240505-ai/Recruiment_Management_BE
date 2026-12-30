using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Services.Applications;

public sealed class ApplicationStatusConflictException : Exception
{
    public ApplicationStatusConflictException(string message) : base(message) { }
}

public sealed class ApplicationStatusService
{
    private readonly AppDbContext _context;
    private readonly ApplicationTransitionService _transition;
    private readonly RequestMutationSession? _requestSession;
    private readonly IInterviewResultQuery _interviewResults;

    // Direct construction remains available to trusted non-HTTP callers and legacy tests.
    // The production registration always supplies RequestMutationSession.
    public ApplicationStatusService(AppDbContext context)
        : this(context, new ApplicationTransitionService(context), null)
    {
    }

    public ApplicationStatusService(
        AppDbContext context,
        ApplicationTransitionService transition)
        : this(context, transition, null)
    {
    }

    public ApplicationStatusService(
        AppDbContext context,
        ApplicationTransitionService transition,
        RequestMutationSession? requestSession,
        IInterviewResultQuery? interviewResults = null)
    {
        _context = context;
        _transition = transition;
        _requestSession = requestSession;
        _interviewResults = interviewResults ?? new InterviewResultService(context, TimeProvider.System);
    }

    public async Task<UpdateApplicationStatusResponse?> UpdateStatusAsync(
        string recruiterId,
        string jobId,
        string applicationId,
        UpdateApplicationStatusRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!request.ExpectedVersion.HasValue || request.ExpectedVersion.Value < 0)
            throw new ArgumentException("A non-negative expected version is required.");

        await using var transaction = _context.Database.IsSqlServer()
            ? await _context.Database.BeginTransactionAsync(ct)
            : null;

        // User -> Job -> Application -> Notification Event, in the caller's transaction.
        var actor = await UserMutationLock.ForUpdate(_context, recruiterId)
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (_requestSession is not null)
            _requestSession.Validate(actor, recruiterId, "RECRUITER");
        else if (actor is null || actor.RoleId != "RECRUITER" ||
                 actor.AccountStatus != AccountStatus.ACTIVE || actor.DeletedAtUtc != null)
            throw new UnauthorizedAccessException("Recruiter is not authorized.");

        if (_context.Database.IsSqlServer())
        {
            await _context.Jobs
                .FromSqlInterpolated(
                    $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct);
        }

        var expectedStatus = ParseStatus(request.ExpectedStatus);
        var targetStatus = ParseStatus(request.TargetStatus);

        var application = await _context.Applications
            .Include(a => a.Job)
            .FirstOrDefaultAsync(a =>
                a.ApplicationId == applicationId &&
                a.JobId == jobId &&
                a.Job.RecruiterId == recruiterId &&
                a.Job.DeletedAtUtc == null, ct);

        if (application == null)
            return null;

        var hasInterviewResult =
            application.Status == ApplicationStatus.INTERVIEW &&
            targetStatus is (ApplicationStatus.ACCEPTED or ApplicationStatus.REJECTED) &&
            await _interviewResults.HasRecordedResultAsync(application.ApplicationId, ct);

        var eventsBefore = _context.ChangeTracker.Entries<NotificationEvent>()
            .Select(entry => entry.Entity).ToHashSet();
        ApplicationStatusHistory? history = null;
        try
        {
            history = _transition.StageTransition(
                application,
                recruiterId,
                expectedStatus,
                targetStatus,
                request.ExpectedVersion.Value,
                hasInterviewResult: hasInterviewResult);

            await _context.SaveChangesAsync(ct);

            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            DetachFailedTransition();
            throw new ApplicationStatusConflictException("Application was updated by another request. Please refresh.");
        }
        catch
        {
            DetachFailedTransition();
            throw;
        }

        void DetachFailedTransition()
        {
            foreach (var entry in _context.ChangeTracker.Entries<NotificationEvent>()
                         .Where(entry => !eventsBefore.Contains(entry.Entity)).ToList())
                entry.State = EntityState.Detached;
            if (history is not null)
            {
                _context.Entry(history).State = EntityState.Detached;
                _context.Entry(application).State = EntityState.Detached;
            }
        }

        var previousStatus = history!.FromStatus;
        var changedAtUtc = history.ChangedAtUtc;

        return new UpdateApplicationStatusResponse
        {
            ApplicationId = application.ApplicationId,
            JobId = application.JobId,
            PreviousStatus = previousStatus.ToString(),
            Status = targetStatus.ToString(),
            StatusVersion = application.StatusVersion,
            ChangedByUserId = recruiterId,
            ChangedAtUtc = changedAtUtc
        };
    }

    private static ApplicationStatus ParseStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Enum.GetNames<ApplicationStatus>().Any(name =>
                string.Equals(name, value.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            !Enum.TryParse<ApplicationStatus>(value.Trim(), true, out var status))
        {
            throw new ArgumentException("Invalid application status.");
        }

        return status;
    }
}
