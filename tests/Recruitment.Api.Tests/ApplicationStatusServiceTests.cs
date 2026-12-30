using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

public sealed class ApplicationStatusServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;
    private ApplicationStatusService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        _db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
        _db.Users.AddRange(NewUser("recruiter", "RECRUITER"), NewUser("other", "RECRUITER"), NewUser("candidate", "CANDIDATE"));
        _db.Jobs.Add(new Job
        {
            JobId = "job", Title = "QA Job", Description = "Description",
            Requirements = "Requirements", Location = "Quy Nhon", Experience = "1 year",
            NumberOfPositions = 1, JobType = JobType.FULL_TIME,
            Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
            CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
        });
        _db.CandidateCvs.Add(new CandidateCv
        {
            CvId = "cv", UserId = "candidate", OriginalFileName = "cv.pdf",
            StorageKey = Guid.NewGuid().ToString("N") + ".pdf",
            ContentType = "application/pdf", FileSizeBytes = 100
        });
        _db.Applications.Add(new Application
        {
            ApplicationId = "app", CandidateId = "candidate", JobId = "job",
            CvId = "cv", CoverLetter = "Original cover letter",
            Status = ApplicationStatus.APPLIED
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _service = new ApplicationStatusService(_db);
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test",
        FullName = id, RoleId = role, AccountStatus = AccountStatus.ACTIVE,
        CompanyId = role == "RECRUITER" ? "co" : null
    };

    private Task<UpdateApplicationStatusResponse?> Update(string expected, string target, string recruiter = "recruiter", string job = "job", string app = "app", long? version = 0)
        => _service.UpdateStatusAsync(recruiter, job, app, new UpdateApplicationStatusRequest
        { ExpectedStatus = expected, TargetStatus = target, ExpectedVersion = version });

    private async Task SetStatus(ApplicationStatus status)
    {
        var app = await _db.Applications.SingleAsync();
        app.Status = status;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.SHORTLISTED, ApplicationStatus.REJECTED)]
    public async Task ValidTransition_UpdatesStatusAndHistory(ApplicationStatus from, ApplicationStatus to)
    {
        await SetStatus(from);
        var original = await _db.Applications.AsNoTracking().SingleAsync();
        var result = await Update(from.ToString(), to.ToString());
        Assert.NotNull(result);
        Assert.Equal(to.ToString(), result!.Status);
        Assert.Equal(from.ToString(), result.PreviousStatus);
        _db.ChangeTracker.Clear();
        var app = await _db.Applications.SingleAsync();
        var history = await _db.ApplicationStatusHistories.SingleAsync();
        Assert.Equal(to, app.Status);
        Assert.Equal(original.StatusVersion + 1, app.StatusVersion);
        Assert.Equal(app.StatusVersion, result.StatusVersion);
        Assert.Equal(original.AppliedAtUtc, app.AppliedAtUtc);
        Assert.Equal(original.CvId, app.CvId);
        Assert.Equal(original.JobId, app.JobId);
        Assert.Equal(original.CandidateId, app.CandidateId);
        Assert.Equal(original.CoverLetter, app.CoverLetter);
        Assert.Equal("app", history.ApplicationId);
        Assert.Equal(from, history.FromStatus);
        Assert.Equal(to, history.ToStatus);
        Assert.Equal("recruiter", history.ChangedByUserId);
        Assert.Equal(result.ChangedAtUtc, history.ChangedAtUtc);
        Assert.NotEqual(default, history.ChangedAtUtc);
    }

    [Fact]
    public async Task StaleRequest_DoesNotOverwriteStatus()
    {
        await SetStatus(ApplicationStatus.UNDER_REVIEW);
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("APPLIED", "UNDER_REVIEW"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, (await _db.Applications.SingleAsync()).Status);
    }

    [Fact]
    public async Task DuplicateRequest_CreatesOnlyOneHistory()
    {
        await Update("APPLIED", "UNDER_REVIEW");
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("APPLIED", "UNDER_REVIEW"));
        Assert.Single(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task InvalidTransition_DoesNotChangeData()
    {
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("APPLIED", "ACCEPTED"));
        Assert.Equal(ApplicationStatus.APPLIED, (await _db.Applications.SingleAsync()).Status);
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task OtherRecruiter_CannotUpdateApplication()
    {
        Assert.Null(await Update("APPLIED", "UNDER_REVIEW", recruiter: "other"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task Candidate_CannotUpdateApplication()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Update("APPLIED", "UNDER_REVIEW", recruiter: "candidate"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task UnknownApplication_ReturnsNull()
    {
        Assert.Null(await Update("APPLIED", "UNDER_REVIEW", app: "missing"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task WrongJob_ReturnsNull()
    {
        Assert.Null(await Update("APPLIED", "UNDER_REVIEW", job: "missing"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task ClosedJob_AllowsExistingApplicationReview()
    {
        var job = await _db.Jobs.SingleAsync();
        job.Status = JobStatus.CLOSED;
        await _db.SaveChangesAsync();
        var result = await Update("APPLIED", "UNDER_REVIEW");
        Assert.NotNull(result);
        Assert.Equal("UNDER_REVIEW", result!.Status);
        Assert.Single(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Theory]
    [InlineData("999")]
    [InlineData("0")]
    [InlineData("INVALID")]
    [InlineData("")]
    public async Task InvalidStatus_ReturnsArgumentException(string target)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Update("APPLIED", target));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task InterviewWithoutIntegration_IsRejected()
    {
        await SetStatus(ApplicationStatus.SHORTLISTED);
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("SHORTLISTED", "INTERVIEW"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentContexts_StaleUpdate_ThrowsConflict()
    {
        await SetStatus(ApplicationStatus.UNDER_REVIEW);
        await using var secondDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        var staleApplication = await secondDb.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, staleApplication.Status);

        await Update("UNDER_REVIEW", "SHORTLISTED");

        var secondService = new ApplicationStatusService(secondDb);
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() =>
            secondService.UpdateStatusAsync("recruiter", "job", "app",
                new UpdateApplicationStatusRequest
                {
                    ExpectedStatus = "UNDER_REVIEW",
                    ExpectedVersion = 0,
                    TargetStatus = "REJECTED"
                }));

        _db.ChangeTracker.Clear();
        var application = await _db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.SHORTLISTED, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        var history = await _db.ApplicationStatusHistories.SingleAsync();
        Assert.Equal(ApplicationStatus.SHORTLISTED, history.ToStatus);
    }

    [Fact]
    public async Task HistoryInsertFailure_RollsBackApplicationStatus()
    {
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectHistoryInsert BEFORE INSERT ON ApplicationStatusHistories BEGIN SELECT RAISE(ABORT, 'Forced history failure'); END;");

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            Update("APPLIED", "UNDER_REVIEW"));
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
        Assert.Empty(await _db.NotificationEvents.AsNoTracking().ToListAsync());

        _db.ChangeTracker.Clear();
        var application = await _db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task SequentialTransitions_PreserveCompleteHistory()
    {
        await Update("APPLIED", "UNDER_REVIEW");
        await Update("UNDER_REVIEW", "SHORTLISTED", version: 1);
        await Update("SHORTLISTED", "REJECTED", version: 2);

        _db.ChangeTracker.Clear();
        var application = await _db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.REJECTED, application.Status);
        Assert.Equal(3L, application.StatusVersion);
        var histories = await _db.ApplicationStatusHistories.ToListAsync();
        Assert.Equal(3, histories.Count);
        Assert.Contains(histories, h => h.FromStatus == ApplicationStatus.APPLIED && h.ToStatus == ApplicationStatus.UNDER_REVIEW);
        Assert.Contains(histories, h => h.FromStatus == ApplicationStatus.UNDER_REVIEW && h.ToStatus == ApplicationStatus.SHORTLISTED);
        Assert.Contains(histories, h => h.FromStatus == ApplicationStatus.SHORTLISTED && h.ToStatus == ApplicationStatus.REJECTED);
        Assert.All(histories, h => Assert.Equal("recruiter", h.ChangedByUserId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public async Task MissingVersion_ThrowsArgumentException(long? version)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Update("APPLIED", "UNDER_REVIEW", version: version));
        Assert.Equal(0L, (await _db.Applications.SingleAsync()).StatusVersion);
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    public async Task FutureVersion_ThrowsConflict(long version)
    {
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("APPLIED", "UNDER_REVIEW", version: version));
        Assert.Equal(ApplicationStatus.APPLIED, (await _db.Applications.SingleAsync()).Status);
        Assert.Equal(0L, (await _db.Applications.SingleAsync()).StatusVersion);
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task CorrectStatusButStaleVersion_ThrowsConflict()
    {
        await Update("APPLIED", "UNDER_REVIEW");
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() => Update("UNDER_REVIEW", "SHORTLISTED", version: 0));
        _db.ChangeTracker.Clear();
        var application = await _db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        Assert.Single(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task NotificationInsertFailure_RollsBackStatusVersionAndHistory()
    {
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectNotificationEvent BEFORE INSERT ON NotificationEvents BEGIN SELECT RAISE(ABORT, 'Forced event failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => Update("APPLIED", "UNDER_REVIEW"));
        Assert.Empty(_db.ChangeTracker.Entries<NotificationEvent>());
        Assert.Empty(_db.ChangeTracker.Entries<ApplicationStatusHistory>());
        _db.ChangeTracker.Clear();
        var application = await _db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(await _db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.Notifications.AsNoTracking().ToListAsync());

        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER RejectNotificationEvent;");
        await Update("APPLIED", "UNDER_REVIEW");
        Assert.Single(await _db.ApplicationStatusHistories.AsNoTracking().ToListAsync());
        var evt = Assert.Single(await _db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Equal(NotificationEventKeys.ApplicationStatusChanged("app", 1), evt.EventId);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
