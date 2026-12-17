using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Services.Applications;

public sealed class ApplicationTransitionService
{
    private readonly AppDbContext _context;
    private readonly INotificationEventWriter _notificationEvents;

    public ApplicationTransitionService(AppDbContext context)
        : this(context, new NotificationEventWriter(context))
    {
    }

    public ApplicationTransitionService(AppDbContext context, INotificationEventWriter notificationEvents)
    {
        _context = context;
        _notificationEvents = notificationEvents;
    }

    public ApplicationStatusHistory StageTransition(
        Application application,
        string actorUserId,
        ApplicationStatus expectedStatus,
        ApplicationStatus targetStatus,
        long expectedVersion,
        bool hasScheduledInterview = false,
        bool hasInterviewResult = false)
    {
        ArgumentNullException.ThrowIfNull(application);

        if (string.IsNullOrWhiteSpace(actorUserId))
            throw new ArgumentException("Actor user ID is required.", nameof(actorUserId));

        if (expectedVersion < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedVersion));

        var entry = _context.Entry(application);

        if (entry.State != EntityState.Unchanged)
            throw new InvalidOperationException("Application must be tracked and unchanged before transition.");

        if (application.Status != expectedStatus || application.StatusVersion != expectedVersion)
            throw new ApplicationStatusConflictException("Application has changed. Please refresh.");

        if (!ApplicationStatusPolicy.CanTransition(
                application.Status, targetStatus, hasScheduledInterview, hasInterviewResult))
            throw new ApplicationStatusConflictException("Invalid application status transition.");

        if (application.StatusVersion == long.MaxValue)
            throw new ApplicationStatusConflictException("Application status version limit reached.");

        var nextVersion = checked(application.StatusVersion + 1);

        var history = new ApplicationStatusHistory
        {
            ApplicationId = application.ApplicationId,
            FromStatus = application.Status,
            ToStatus = targetStatus,
            ChangedByUserId = actorUserId,
            ChangedAtUtc = DateTime.UtcNow
        };

        // Caller must load the owning Job in the same DbContext/transaction.
        // Do not query, SaveChanges, or commit here. The caller owns all locks.
        var job = application.Job;
        if (job is null || job.JobId != application.JobId || string.IsNullOrWhiteSpace(job.Title))
            throw new InvalidOperationException("The owning Job with its title must be loaded before transition.");

        // The single shared hook for every successful status transition, including Create Interview.
        // Stage before changing Status so a writer validation failure cannot advance the version.
        _notificationEvents.EnqueueApplicationStatusChanged(
            application, job.Title, targetStatus, nextVersion, history.ChangedAtUtc);
        application.Status = targetStatus;
        application.StatusVersion = nextVersion;
        _context.ApplicationStatusHistories.Add(history);

        return history;
    }
}
