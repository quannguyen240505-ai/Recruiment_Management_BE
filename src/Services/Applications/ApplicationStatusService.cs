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
    private readonly ApplicationTransitionService _transition;

    public ApplicationStatusService(AppDbContext context)
        : this(context, new ApplicationTransitionService(context))
    {
    }

    public ApplicationStatusService(
        AppDbContext context,
        ApplicationTransitionService transition)
    {
        _context = context;
        _transition = transition;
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

        if (_context.Database.IsSqlServer())
        {
            await _context.Jobs
                .FromSqlInterpolated(
                    $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct);
        }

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

        var history = _transition.StageTransition(
            application,
            recruiterId,
            expectedStatus,
            targetStatus,
            request.ExpectedVersion.Value);

        var previousStatus = history.FromStatus;
        var changedAtUtc = history.ChangedAtUtc;

        try
        {
            await _context.SaveChangesAsync(ct);

            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.Entry(history).State = EntityState.Detached;
            _context.Entry(application).State = EntityState.Detached;
            throw new ApplicationStatusConflictException("Application was updated by another request. Please refresh.");
        }
        catch
        {
            _context.Entry(history).State = EntityState.Detached;
            _context.Entry(application).State = EntityState.Detached;
            throw;
        }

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
