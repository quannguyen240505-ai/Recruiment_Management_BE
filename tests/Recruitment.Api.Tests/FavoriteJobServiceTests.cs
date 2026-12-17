using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Favorites;

namespace Recruitment.Api.Tests;

public sealed class FavoriteJobServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;
    private FavoriteJobService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        _db.Companies.Add(new Company { CompanyId = "comp", Name = "Demo Company" });
        _db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
        _db.Users.AddRange(
            new User { UserId = "candidate-a", RoleId = "CANDIDATE", Username = "candidate-a", Email = "a@example.test", FullName = "A" },
            new User { UserId = "candidate-b", RoleId = "CANDIDATE", Username = "candidate-b", Email = "b@example.test", FullName = "B" },
            new User { UserId = "recruiter", RoleId = "RECRUITER", Username = "recruiter", Email = "r@example.test", FullName = "R", CompanyId = "comp" });
        _db.Jobs.AddRange(
            MakeJob("job-open", JobStatus.OPEN, DateTime.UtcNow.AddDays(7)),
            MakeJob("job-closed", JobStatus.CLOSED, DateTime.UtcNow.AddDays(7)),
            MakeJob("job-expired", JobStatus.OPEN, DateTime.UtcNow.AddDays(-2)),
            MakeJob("job-paused", JobStatus.PAUSED, DateTime.UtcNow.AddDays(7)));
        await _db.SaveChangesAsync();
        _service = new FavoriteJobService(_db);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static Job MakeJob(string id, JobStatus status, DateTime deadline) => new()
    {
        JobId = id, Title = "Developer", Description = "desc", Requirements = "req",
        Location = "Quy Nhon", Experience = "1 year", NumberOfPositions = 1,
        JobType = JobType.FULL_TIME, Deadline = deadline, Status = status,
        CompanyId = "comp", RecruiterId = "recruiter", CategoryId = "cat"
    };

    [Fact]
    public async Task Add_OpenJob_ReturnsCreatedAndShowsInList()
    {
        var created = await _service.AddAsync("candidate-a", "job-open");
        Assert.True(created.Created);
        Assert.True(created.Favorite.IsAcceptingApplications);
        var listed = Assert.Single(await _service.ListAsync("candidate-a"));
        Assert.Equal("job-open", listed.JobId);
        Assert.Equal("Demo Company", listed.CompanyName);
        Assert.Equal("OPEN", listed.Status);
    }

    [Fact]
    public async Task Add_Twice_IsIdempotentAndUnique()
    {
        Assert.True((await _service.AddAsync("candidate-a", "job-open")).Created);
        Assert.False((await _service.AddAsync("candidate-a", "job-open")).Created);
        Assert.Single(await _db.FavoriteJobs.ToListAsync());
    }

    [Fact]
    public async Task CompositePrimaryKey_RejectsDuplicatesAtDatabaseLevel()
    {
        await _service.AddAsync("candidate-a", "job-open");
        await using var concurrentDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options);
        concurrentDb.FavoriteJobs.Add(new FavoriteJob { CandidateId = "candidate-a", JobId = "job-open" });
        await Assert.ThrowsAsync<DbUpdateException>(() => concurrentDb.SaveChangesAsync());
    }

    [Fact]
    public async Task Remove_IsIdempotentAndOnlyAffectsOwner()
    {
        await _service.AddAsync("candidate-a", "job-open");
        await _service.RemoveAsync("candidate-b", "job-open");
        Assert.Single(await _service.ListAsync("candidate-a"));
        await _service.RemoveAsync("candidate-a", "job-open");
        await _service.RemoveAsync("candidate-a", "job-open");
        Assert.Empty(await _service.ListAsync("candidate-a"));
    }

    [Fact]
    public async Task SeparateCandidates_HaveIsolatedLists()
    {
        await _service.AddAsync("candidate-a", "job-open");
        Assert.Empty(await _service.ListAsync("candidate-b"));
        Assert.True((await _service.AddAsync("candidate-b", "job-open")).Created);
        Assert.Equal(2, await _db.FavoriteJobs.CountAsync());
    }

    [Fact]
    public async Task JobClosedAfterSave_RemainsVisibleWithClosedStatus()
    {
        await _service.AddAsync("candidate-a", "job-open");
        (await _db.Jobs.SingleAsync(j => j.JobId == "job-open")).Status = JobStatus.CLOSED;
        await _db.SaveChangesAsync();
        var item = Assert.Single(await _service.ListAsync("candidate-a"));
        Assert.Equal("CLOSED", item.Status);
        Assert.False(item.IsAcceptingApplications);
        Assert.False((await _service.AddAsync("candidate-a", "job-open")).Created);
    }

    [Fact]
    public async Task JobExpiresAfterSave_RemainsVisibleAsExpired()
    {
        await _service.AddAsync("candidate-a", "job-open");
        (await _db.Jobs.SingleAsync(j => j.JobId == "job-open")).Deadline = DateTime.UtcNow.AddDays(-1);
        await _db.SaveChangesAsync();
        var item = Assert.Single(await _service.ListAsync("candidate-a"));
        Assert.True(item.IsExpired);
        Assert.False(item.IsAcceptingApplications);
    }

    [Fact]
    public async Task JobSoftDeletedAfterSave_RemainsVisibleButUnavailable()
    {
        await _service.AddAsync("candidate-a", "job-open");
        (await _db.Jobs.SingleAsync(j => j.JobId == "job-open")).DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var item = Assert.Single(await _service.ListAsync("candidate-a"));
        Assert.True(item.IsDeleted);
        Assert.False(item.IsAcceptingApplications);
    }

    [Theory]
    [InlineData("job-closed")]
    [InlineData("job-paused")]
    [InlineData("job-expired")]
    public async Task UnavailableJob_CannotBeNewFavorite(string jobId)
    {
        await Assert.ThrowsAsync<FavoriteJobUnavailableException>(() =>
            _service.AddAsync("candidate-a", jobId));
        Assert.Empty(await _service.ListAsync("candidate-a"));
    }

    [Fact]
    public async Task MissingJob_ReturnsNotFound()
    {
        await Assert.ThrowsAsync<FavoriteJobNotFoundException>(() =>
            _service.AddAsync("candidate-a", "missing"));
    }

    [Fact]
    public async Task RecruiterCannotUseFavoriteService()
    {
        await Assert.ThrowsAsync<FavoriteAccessException>(() =>
            _service.ListAsync("recruiter"));
        await Assert.ThrowsAsync<FavoriteAccessException>(() =>
            _service.AddAsync("recruiter", "job-open"));
        await Assert.ThrowsAsync<FavoriteAccessException>(() =>
            _service.RemoveAsync("recruiter", "job-open"));
    }

    [Fact]
    public async Task DisabledOrDeletedCandidateCannotUseFavoriteService()
    {
        var candidate = await _db.Users.FindAsync("candidate-a");
        candidate!.AccountStatus = AccountStatus.LOCKED;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<FavoriteAccessException>(() => _service.ListAsync("candidate-a"));

        candidate.AccountStatus = AccountStatus.ACTIVE;
        candidate.DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<FavoriteAccessException>(() => _service.ListAsync("candidate-a"));
    }
}
