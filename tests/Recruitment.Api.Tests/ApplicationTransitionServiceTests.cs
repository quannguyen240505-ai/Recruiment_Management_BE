using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Notifications;
using System.Text.Json;

namespace Recruitment.Api.Tests;

public sealed class ApplicationTransitionServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;
    private ApplicationTransitionService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _service = new ApplicationTransitionService(_db);
    }

    private Application Track(ApplicationStatus status = ApplicationStatus.APPLIED, long version = 0)
    {
        var application = new Application
        {
            ApplicationId = "app",
            JobId = "job",
            CandidateId = "candidate",
            Job = new Job { JobId = "job", Title = "QA Job" },
            Status = status,
            StatusVersion = version
        };
        _db.Applications.Attach(application);
        return application;
    }

    [Fact]
    public async Task StageTransition_StagesStatusVersionAndHistoryWithoutSaving()
    {
        var application = Track();
        var history = _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, 0);
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        Assert.Equal(ApplicationStatus.APPLIED, history.FromStatus);
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, history.ToStatus);
        Assert.Equal("app", history.ApplicationId);
        Assert.Equal("recruiter", history.ChangedByUserId);
        Assert.NotEqual(default, history.ChangedAtUtc);
        Assert.Equal(EntityState.Added, _db.Entry(history).State);
        Assert.Equal(EntityState.Modified, _db.Entry(application).State);
        var evt = Assert.Single(_db.ChangeTracker.Entries<NotificationEvent>());
        Assert.Equal(EntityState.Added, evt.State);
        Assert.Equal(NotificationEventKeys.ApplicationStatusChanged("app", 1), evt.Entity.EventId);
        Assert.Equal(NotificationType.APPLICATION_STATUS_CHANGED, evt.Entity.Type);
        Assert.Equal("candidate", evt.Entity.RecipientUserId);
        Assert.Equal(history.ChangedAtUtc, evt.Entity.OccurredAtUtc);
        using var payload = JsonDocument.Parse(evt.Entity.PayloadJson);
        Assert.Equal("QA Job", payload.RootElement.GetProperty("jobTitle").GetString());
        Assert.Equal("UNDER_REVIEW", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(1L, payload.RootElement.GetProperty("statusVersion").GetInt64());
        Assert.Empty(await _db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.Applications.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterviewTransition_RequiresScheduledInterview(bool scheduled)
    {
        var application = Track(ApplicationStatus.SHORTLISTED, 2);
        if (scheduled)
        {
            var history = _service.StageTransition(application, "recruiter", ApplicationStatus.SHORTLISTED, ApplicationStatus.INTERVIEW, 2, hasScheduledInterview: true);
            Assert.Equal(ApplicationStatus.INTERVIEW, application.Status);
            Assert.Equal(3L, application.StatusVersion);
            Assert.Equal(ApplicationStatus.INTERVIEW, history.ToStatus);
        }
        else
        {
            Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.SHORTLISTED, ApplicationStatus.INTERVIEW, 2));
            Assert.Equal(ApplicationStatus.SHORTLISTED, application.Status);
            Assert.Equal(2L, application.StatusVersion);
            Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
            Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
        }
    }

    [Theory]
    [InlineData(ApplicationStatus.ACCEPTED, false)]
    [InlineData(ApplicationStatus.ACCEPTED, true)]
    [InlineData(ApplicationStatus.REJECTED, false)]
    [InlineData(ApplicationStatus.REJECTED, true)]
    public void InterviewOutcome_RequiresRecordedResult(ApplicationStatus target, bool recorded)
    {
        var application = Track(ApplicationStatus.INTERVIEW, 3);
        if (recorded)
        {
            _service.StageTransition(application, "recruiter", ApplicationStatus.INTERVIEW, target, 3, hasInterviewResult: true);
            Assert.Equal(target, application.Status);
            Assert.Equal(4L, application.StatusVersion);
            Assert.Single(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        }
        else
        {
            Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.INTERVIEW, target, 3));
            Assert.Equal(ApplicationStatus.INTERVIEW, application.Status);
            Assert.Equal(3L, application.StatusVersion);
            Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
            Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(2L)]
    [InlineData(long.MaxValue)]
    public void MismatchedVersion_DoesNotStageChanges(long expectedVersion)
    {
        var application = Track(ApplicationStatus.UNDER_REVIEW, 1);
        Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED, expectedVersion));
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        Assert.Equal(EntityState.Unchanged, _db.Entry(application).State);
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void VersionOverflow_DoesNotStageChanges()
    {
        var application = Track(ApplicationStatus.APPLIED, long.MaxValue);
        Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, long.MaxValue));
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(long.MaxValue, application.StatusVersion);
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void DetachedEntity_IsRejected()
    {
        var application = new Application { ApplicationId = "app", Status = ApplicationStatus.APPLIED };
        Assert.Throws<InvalidOperationException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, 0));
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void ModifiedEntity_IsRejected()
    {
        var application = Track();
        application.CoverLetter = "Modified";
        Assert.Throws<InvalidOperationException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, 0));
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void DuplicateStaging_IsRejected()
    {
        var application = Track();
        _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, 0);
        Assert.Throws<InvalidOperationException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED, 1));
        Assert.Equal(1L, application.StatusVersion);
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Single(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
    }

    [Theory]
    [InlineData(ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.CANCELLED)]
    public void TerminalStatus_CannotBeReopened(ApplicationStatus status)
    {
        var application = Track(status, 5);
        Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", status, ApplicationStatus.UNDER_REVIEW, 5, true, true));
        Assert.Equal(status, application.Status);
        Assert.Equal(5L, application.StatusVersion);
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void NegativeVersion_IsRejected()
    {
        var application = Track();
        Assert.Throws<ArgumentOutOfRangeException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, -1));
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void IncorrectExpectedStatus_IsRejected()
    {
        var application = Track();
        Assert.Throws<ApplicationStatusConflictException>(() => _service.StageTransition(application, "recruiter", ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED, 0));
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    [Fact]
    public void MissingJobTitle_DoesNotStageChanges()
    {
        var application = Track();
        application.Job.Title = string.Empty;
        Assert.Throws<InvalidOperationException>(() =>
            _service.StageTransition(application, "recruiter", ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW, 0));
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
