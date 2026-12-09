using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Applications;

public sealed class ApplicationStatusConflictException : Exception
{
    public ApplicationStatusConflictException(string message) : base(message) { }
}

public sealed class ApplicationStatusService
{
    private readonly AppDbContext _context;

    public ApplicationStatusService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<UpdateApplicationStatusResponse?> UpdateStatusAsync(
        string recruiterId,
        string jobId,
        string applicationId,
        UpdateApplicationStatusRequest request,
        CancellationToken ct = default)
    {
        var isActiveRecruiter = await _context.Users.AsNoTracking().AnyAsync(u =>
            u.UserId == recruiterId &&
            u.RoleId == "RECRUITER" &&
            u.AccountStatus == AccountStatus.ACTIVE &&
            u.DeletedAtUtc == null, ct);

        if (!isActiveRecruiter)
            throw new UnauthorizedAccessException("Recruiter is not authorized.");

        var expectedStatus = ParseStatus(request.ExpectedStatus);
        var targetStatus = ParseStatus(request.TargetStatus);

        var application = await _context.Applications
            .FirstOrDefaultAsync(a =>
                a.ApplicationId == applicationId &&
                a.JobId == jobId &&
                a.Job.RecruiterId == recruiterId &&
                a.Job.DeletedAtUtc == null, ct);

        if (application == null)
            return null;

        if (application.Status != expectedStatus)
            throw new ApplicationStatusConflictException("Application status has changed. Please refresh.");

        if (!ApplicationStatusPolicy.CanTransition(application.Status, targetStatus))
            throw new ApplicationStatusConflictException("Invalid application status transition.");

        var previousStatus = application.Status;
        var changedAtUtc = DateTime.UtcNow;

        var history = new ApplicationStatusHistory
        {
            ApplicationId = application.ApplicationId,
            FromStatus = previousStatus,
            ToStatus = targetStatus,
            ChangedByUserId = recruiterId,
            ChangedAtUtc = changedAtUtc
        };

        application.Status = targetStatus;
        _context.ApplicationStatusHistories.Add(history);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.Entry(history).State = EntityState.Detached;
            _context.Entry(application).State = EntityState.Detached;
            throw new ApplicationStatusConflictException("Application was updated by another request. Please refresh.");
        }

        return new UpdateApplicationStatusResponse
        {
            ApplicationId = application.ApplicationId,
            JobId = application.JobId,
            PreviousStatus = previousStatus.ToString(),
            Status = targetStatus.ToString(),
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
