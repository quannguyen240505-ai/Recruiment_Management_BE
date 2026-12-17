using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

/// <summary>Additional boundary and lifecycle coverage for SCRUM-179.</summary>
public sealed class JobApplicationBoundaryTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;
    private JobApplicationService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.Companies.Add(new Company { CompanyId = "co", Name = "Test Company" });
        _db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
        _db.Users.AddRange(
            new User { UserId = "candidate", Username = "candidate",
                Email = "candidate@tests.example", FullName = "Candidate", RoleId = "CANDIDATE" },
            new User { UserId = "recruiter", Username = "recruiter",
                Email = "recruiter@tests.example", FullName = "Recruiter", RoleId = "RECRUITER", CompanyId = "co" });
        _db.Jobs.AddRange(MakeJob("today", DateTime.UtcNow.Date),
                          MakeJob("tomorrow", DateTime.UtcNow.Date.AddDays(1)),
                          MakeJob("later", DateTime.UtcNow.Date.AddDays(7)));
        _db.CandidateCvs.Add(new CandidateCv {
            CvId = "cv-1", UserId = "candidate", OriginalFileName = "cv.pdf",
            ContentType = "application/pdf", StorageKey = "boundary-cv-key",
            FileSizeBytes = 1024
        });
        await _db.SaveChangesAsync();
        _service = new JobApplicationService(_db);
    }

    private static Job MakeJob(string id, DateTime deadline) => new()
    {
        JobId = id, Title = id, Description = "Test", Requirements = "Test",
        Location = "Quy Nhon", Experience = "1 year", NumberOfPositions = 1,
        JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
        Deadline = deadline, RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat"
    };

    [Fact]
    public async Task DeadlineToday_Rejects_WithoutPersistingApplication()
    {
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() =>
            _service.ApplyAsync("candidate", "today", "cv-1"));
        Assert.Equal(0, await _db.Applications.CountAsync());
    }

    [Fact]
    public async Task DeadlineTomorrow_Allows_WhenStillOpen()
    {
        var created = await _service.ApplyAsync("candidate", "tomorrow", "cv-1");
        Assert.Equal("APPLIED", created.Status);
        Assert.Equal(1, await _db.Applications.CountAsync());
    }

    [Fact]
    public async Task ClosingJobAfterSubmission_DoesNotEraseExistingApplication()
    {
        var created = await _service.ApplyAsync("candidate", "later", "cv-1");
        var job = await _db.Jobs.SingleAsync(j => j.JobId == "later");
        job.Status = JobStatus.CLOSED;
        await _db.SaveChangesAsync();
        var list = await _service.ListMineAsync("candidate");
        Assert.Contains(list, a => a.ApplicationId == created.ApplicationId && a.Status == "APPLIED");
        await Assert.ThrowsAsync<ApplicationAlreadyExistsException>(() =>
            _service.ApplyAsync("candidate", "later", "cv-1"));
        Assert.Equal(1, await _db.Applications.CountAsync());
    }

    [Fact]
    public async Task UnknownCandidate_CannotCreateApplication()
    {
        await Assert.ThrowsAsync<ApplicationAccessException>(() =>
            _service.ApplyAsync("unknown-user", "later", "cv-1"));
        Assert.Equal(0, await _db.Applications.CountAsync());
    }

    [Fact]
    public async Task ClosedJob_RejectsAnotherCandidateWithValidCv()
    {
        _db.Users.Add(new User
        {
            UserId = "candidate-b",
            Username = "candidate-b",
            Email = "candidate-b@tests.example",
            FullName = "Candidate B",
            RoleId = "CANDIDATE",
            AccountStatus = AccountStatus.ACTIVE
        });

        _db.CandidateCvs.Add(new CandidateCv
        {
            CvId = "cv-2",
            UserId = "candidate-b",
            OriginalFileName = "cv-b.pdf",
            ContentType = "application/pdf",
            StorageKey = "boundary-cv-b-key",
            FileSizeBytes = 1024
        });

        await _db.SaveChangesAsync();

        var created = await _service.ApplyAsync(
            "candidate", "later", "cv-1");

        var job = await _db.Jobs.SingleAsync(
            j => j.JobId == "later");

        job.Status = JobStatus.CLOSED;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(
            () => _service.ApplyAsync(
                "candidate-b", "later", "cv-2"));

        var rows = await _db.Applications
            .AsNoTracking().ToListAsync();

        var existing = Assert.Single(rows);

        Assert.Equal(created.ApplicationId, existing.ApplicationId);
        Assert.Equal("candidate", existing.CandidateId);
        Assert.Equal("cv-1", existing.CvId);
        Assert.Equal(ApplicationStatus.APPLIED, existing.Status);

        Assert.Empty(await _service.ListMineAsync("candidate-b"));
    }
    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
