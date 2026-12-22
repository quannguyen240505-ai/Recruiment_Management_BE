using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Applications;

public sealed class ApplicationTransitionService
{
    private readonly AppDbContext _context;

    public ApplicationTransitionService(AppDbContext context)
    {
        _context = context;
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

        application.Status = targetStatus;
        application.StatusVersion = nextVersion;
        _context.ApplicationStatusHistories.Add(history);

        return history;
    }
}
