using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

public sealed class JobApplicationServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;
    private JobApplicationService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = MakeDb();
        await _db.Database.EnsureCreatedAsync();

        _db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        _db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
        _db.Users.AddRange(
            NewUser("candidate-a", "CANDIDATE"),
            NewUser("candidate-b", "CANDIDATE"),
            NewUser("recruiter", "RECRUITER"));
        _db.Jobs.AddRange(
            NewJob("job-open", JobStatus.OPEN, DateTime.UtcNow.AddDays(5)),
            NewJob("job-closed", JobStatus.CLOSED, DateTime.UtcNow.AddDays(5)),
            NewJob("job-paused", JobStatus.PAUSED, DateTime.UtcNow.AddDays(5)),
            NewJob("job-expired", JobStatus.OPEN, DateTime.UtcNow.AddDays(-1)),
            NewJob("job-second", JobStatus.OPEN, DateTime.UtcNow.AddDays(6)));
        _db.CandidateCvs.AddRange(
            NewCv("cv-a", "candidate-a"),
            NewCv("cv-a2", "candidate-a"),
            NewCv("cv-b", "candidate-b"),
            NewCv("cv-deleted", "candidate-a", DateTime.UtcNow));
        await _db.SaveChangesAsync();
        _service = new JobApplicationService(_db);
    }

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlite(_connection).Options);

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, RoleId = role, Email = id + "@example.test",
        FullName = id, CompanyId = role == "RECRUITER" ? "co" : null
    };

    private static Job NewJob(string id, JobStatus status, DateTime deadline) => new()
    {
        JobId = id, Title = id, Description = "description", Requirements = "requirements",
        Location = "Quy Nhon", Experience = "1 year", NumberOfPositions = 2,
        JobType = JobType.FULL_TIME, Deadline = deadline, Status = status,
        CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
    };

    private static CandidateCv NewCv(string id, string userId, DateTime? deleted = null) => new()
    {
        CvId = id, UserId = userId, OriginalFileName = id + ".pdf",
        StorageKey = Guid.NewGuid().ToString("N") + ".pdf",
        ContentType = "application/pdf", FileSizeBytes = 100, DeletedAtUtc = deleted
    };

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task Apply_ValidJobAndOwnCv_CreatesAppliedRecord()
    {
        var result = await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        Assert.Equal("APPLIED", result.Status);
        Assert.Equal("job-open", result.JobId);
        Assert.Equal("cv-a", result.CvId);
        Assert.NotEqual(default, result.AppliedAtUtc);
        Assert.Equal(32, result.ApplicationId.Length);
        Assert.Single(await _db.JobApplications.ToListAsync());
    }

    [Fact]
    public async Task DuplicateJobWithSameCv_ReturnsConflictAndKeepsOne()
    {
        await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        await Assert.ThrowsAsync<ApplicationAlreadyExistsException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a"));
        Assert.Equal(1, await _db.JobApplications.CountAsync());
    }

    [Fact]
    public async Task DuplicateJobWithDifferentCv_StillConflicts()
    {
        await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        await Assert.ThrowsAsync<ApplicationAlreadyExistsException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a2"));
        Assert.Equal(1, await _db.JobApplications.CountAsync());
    }

    [Fact]
    public async Task TwoCandidates_CanApplySameJob_WithoutSeeingEachOthersData()
    {
        await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        await _service.ApplyAsync("candidate-b", "job-open", "cv-b");
        Assert.Equal(2, await _db.JobApplications.CountAsync());
        Assert.Single(await _service.ListMineAsync("candidate-a"));
        Assert.Single(await _service.ListMineAsync("candidate-b"));
        Assert.NotEqual((await _service.ListMineAsync("candidate-a"))[0].ApplicationId,
            (await _service.ListMineAsync("candidate-b"))[0].ApplicationId);
    }

    [Fact]
    public async Task ForeignCv_IsIndistinguishableFromMissingCv()
    {
        await Assert.ThrowsAsync<ApplicationCvNotFoundException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-b"));
        await Assert.ThrowsAsync<ApplicationCvNotFoundException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-missing"));
        Assert.Empty(await _db.JobApplications.ToListAsync());
    }

    [Theory]
    [InlineData("cv-deleted")]
    [InlineData("cv-missing")]
    public async Task InactiveOrMissingCv_IsRejected(string id)
    {
        await Assert.ThrowsAsync<ApplicationCvNotFoundException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", id));
        Assert.Empty(await _db.JobApplications.ToListAsync());
    }

    [Theory]
    [InlineData("job-closed")]
    [InlineData("job-paused")]
    [InlineData("job-expired")]
    public async Task UnavailableJob_IsRejected(string jobId)
    {
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() =>
            _service.ApplyAsync("candidate-a", jobId, "cv-a"));
        Assert.Empty(await _db.JobApplications.ToListAsync());
    }

    [Fact]
    public async Task DeletedOrMissingJob_IsNotFound()
    {
        (await _db.Jobs.SingleAsync(j => j.JobId == "job-open")).DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ApplicationJobNotFoundException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a"));
        await Assert.ThrowsAsync<ApplicationJobNotFoundException>(() =>
            _service.ApplyAsync("candidate-a", "job-absent", "cv-a"));
    }

    [Fact]
    public async Task MissingInputs_AreRejected()
    {
        await Assert.ThrowsAsync<ApplicationInputException>(() =>
            _service.ApplyAsync("candidate-a", "", "cv-a"));
        await Assert.ThrowsAsync<ApplicationInputException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", ""));
    }

    [Fact]
    public async Task RecruiterCannotApplyOrList()
    {
        await Assert.ThrowsAsync<ApplicationAccessException>(() =>
            _service.ApplyAsync("recruiter", "job-open", "cv-a"));
        await Assert.ThrowsAsync<ApplicationAccessException>(() =>
            _service.ListMineAsync("recruiter"));
    }

    [Fact]
    public async Task DisabledOrDeletedCandidateCannotApply()
    {
        var user = await _db.Users.FindAsync("candidate-a");
        user!.AccountStatus = AccountStatus.LOCKED;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ApplicationAccessException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a"));
        user.AccountStatus = AccountStatus.ACTIVE;
        user.DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ApplicationAccessException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a"));
    }

    [Fact]
    public async Task DatabaseCompositeUniqueIndex_BlocksCompetingInsert()
    {
        await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        await using var other = MakeDb();
        other.JobApplications.Add(new JobApplication
        {
            CandidateId = "candidate-a", JobId = "job-open", CvId = "cv-a2"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(1, await _db.JobApplications.CountAsync());
    }

    [Fact]
    public async Task ApplicationKeepsOriginalCvVersionAfterReplaceOrDelete()
    {
        var applied = await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        var cv = await _db.CandidateCvs.FindAsync("cv-a");
        cv!.DeletedAtUtc = DateTime.UtcNow;
        cv.ReplacedByCvId = "cv-a2";
        await _db.SaveChangesAsync();
        var stored = await _db.JobApplications.SingleAsync();
        Assert.Equal(applied.CvId, stored.CvId);
        Assert.Equal("cv-a", stored.CvId);
    }

    [Fact]
    public async Task FailedSave_RollsBackApplicationInsert()
    {
        // Inject an invalid pending row to force SaveChanges to fail after validation.
        // EF Core relational SaveChanges rolls the whole batch back.
        _db.FavoriteJobs.Add(new FavoriteJob
        {
            CandidateId = "candidate-a", JobId = "nonexistent-job"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            _service.ApplyAsync("candidate-a", "job-open", "cv-a"));
        await using var verification = MakeDb();
        Assert.Equal(0, await verification.JobApplications.CountAsync());
    }

    [Fact]
    public async Task ApplyDifferentJobs_ListOwnReturnsBoth()
    {
        await _service.ApplyAsync("candidate-a", "job-open", "cv-a");
        await _service.ApplyAsync("candidate-a", "job-second", "cv-a2");
        var list = await _service.ListMineAsync("candidate-a");
        Assert.Equal(2, list.Count);
    }
}
