using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Admin;

namespace Recruitment.Api.Tests.Admin;

public sealed class AdminDashboardServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private AppDbContext _db = null!;
    private AdminDashboardService _service = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options;
        _db = new AppDbContext(options);
        await _db.Database.EnsureCreatedAsync();
        _service = new AdminDashboardService(_db);
        _db.Users.Add(CreateUser("admin", "ADMIN"));
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static User CreateUser(
        string id, string role,
        AccountStatus status = AccountStatus.ACTIVE,
        bool deleted = false)
    {
        return new User
        {
            UserId = id,
            Username = id,
            Email = id + "@example.test",
            FullName = id,
            RoleId = role,
            AccountStatus = status,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };
    }

    [Fact]
    public async Task GetStatistics_AdminOnly_ReturnsZeroForEmptyGroups()
    {
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(1L, result.TotalUsers);
        Assert.Equal(0L, result.TotalCandidates);
        Assert.Equal(0L, result.TotalRecruiters);
        Assert.Equal(0L, result.TotalCompanies);
        Assert.Equal(0L, result.TotalJobs);
        Assert.Equal(0L, result.TotalApplications);
    }

    [Theory]
    [InlineData("ADMIN", AccountStatus.ACTIVE)]
    [InlineData("ADMIN", AccountStatus.LOCKED)]
    [InlineData("ADMIN", AccountStatus.DISABLED)]
    [InlineData("CANDIDATE", AccountStatus.ACTIVE)]
    [InlineData("CANDIDATE", AccountStatus.LOCKED)]
    [InlineData("CANDIDATE", AccountStatus.DISABLED)]
    [InlineData("RECRUITER", AccountStatus.ACTIVE)]
    [InlineData("RECRUITER", AccountStatus.LOCKED)]
    [InlineData("RECRUITER", AccountStatus.DISABLED)]
    public async Task GetStatistics_IncludesNonDeletedUsers(string role, AccountStatus status)
    {
        _db.Users.Add(CreateUser("extra", role, status));
        await _db.SaveChangesAsync();
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(2L, result.TotalUsers);
        Assert.Equal(role == "CANDIDATE" ? 1L : 0L, result.TotalCandidates);
        Assert.Equal(role == "RECRUITER" ? 1L : 0L, result.TotalRecruiters);
    }

    [Theory]
    [InlineData("ADMIN", AccountStatus.ACTIVE)]
    [InlineData("ADMIN", AccountStatus.LOCKED)]
    [InlineData("ADMIN", AccountStatus.DISABLED)]
    [InlineData("CANDIDATE", AccountStatus.ACTIVE)]
    [InlineData("CANDIDATE", AccountStatus.LOCKED)]
    [InlineData("CANDIDATE", AccountStatus.DISABLED)]
    [InlineData("RECRUITER", AccountStatus.ACTIVE)]
    [InlineData("RECRUITER", AccountStatus.LOCKED)]
    [InlineData("RECRUITER", AccountStatus.DISABLED)]
    public async Task GetStatistics_ExcludesDeletedUsers(string role, AccountStatus status)
    {
        _db.Users.Add(CreateUser("deleted", role, status, true));
        await _db.SaveChangesAsync();
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(1L, result.TotalUsers);
        Assert.Equal(0L, result.TotalCandidates);
        Assert.Equal(0L, result.TotalRecruiters);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("missing-user")]
    public async Task GetStatistics_InvalidIdentity_ThrowsUnauthorized(string id)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.GetStatisticsAsync(id));
    }

    [Theory]
    [InlineData("CANDIDATE", AccountStatus.ACTIVE, false)]
    [InlineData("RECRUITER", AccountStatus.ACTIVE, false)]
    [InlineData("ADMIN", AccountStatus.LOCKED, false)]
    [InlineData("ADMIN", AccountStatus.DISABLED, false)]
    [InlineData("ADMIN", AccountStatus.ACTIVE, true)]
    public async Task GetStatistics_ForbiddenAccount_ThrowsUnauthorized(
        string role, AccountStatus status, bool deleted)
    {
        _db.Users.Add(CreateUser("forbidden", role, status, deleted));
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.GetStatisticsAsync("forbidden"));
    }

    [Fact]
    public async Task GetStatistics_AdminRoleChanged_RejectsAccess()
    {
        await _service.GetStatisticsAsync("admin");
        var admin = await _db.Users.SingleAsync(u => u.UserId == "admin");
        admin.RoleId = "CANDIDATE";
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.GetStatisticsAsync("admin"));
    }

    [Fact]
    public async Task GetStatistics_CancelledRequest_ThrowsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.GetStatisticsAsync("admin", cts.Token));
    }

    private async Task SeedRecruitmentDataAsync()
    {
        _db.Companies.AddRange(
            new Company { CompanyId = "company-1", Name = "Alpha Technology" },
            new Company { CompanyId = "company-2", Name = "Beta Software" });

        _db.Categories.Add(new Category
        {
            CategoryId = "category-1",
            Name = "Information Technology"
        });

        var recruiter1 = CreateUser("recruiter-1", "RECRUITER");
        recruiter1.CompanyId = "company-1";
        var recruiter2 = CreateUser("recruiter-2", "RECRUITER");
        recruiter2.CompanyId = "company-2";

        _db.Users.AddRange(recruiter1, recruiter2,
            CreateUser("candidate-1", "CANDIDATE"),
            CreateUser("candidate-2", "CANDIDATE"));

        await _db.SaveChangesAsync();

        _db.Jobs.AddRange(
            CreateJob("job-1", "company-1", "recruiter-1", JobStatus.OPEN),
            CreateJob("job-2", "company-1", "recruiter-1", JobStatus.PAUSED),
            CreateJob("job-3", "company-2", "recruiter-2", JobStatus.CLOSED),
            CreateJob("job-4", "company-2", "recruiter-2", JobStatus.CLOSED, true));

        await _db.SaveChangesAsync();

        _db.Applications.AddRange(
            new Application { ApplicationId = "app-1", CandidateId = "candidate-1", JobId = "job-1", Status = ApplicationStatus.APPLIED },
            new Application { ApplicationId = "app-2", CandidateId = "candidate-2", JobId = "job-2", Status = ApplicationStatus.UNDER_REVIEW },
            new Application { ApplicationId = "app-3", CandidateId = "candidate-1", JobId = "job-3", Status = ApplicationStatus.REJECTED });

        await _db.SaveChangesAsync();
    }

    private static Job CreateJob(
        string id, string companyId, string recruiterId,
        JobStatus status, bool deleted = false)
    {
        return new Job
        {
            JobId = id,
            Title = "Software Developer " + id,
            Description = "Test job description",
            Requirements = "Test requirements",
            Location = "Quy Nhon",
            JobType = JobType.FULL_TIME,
            Experience = "1 year",
            NumberOfPositions = 1,
            SalaryMin = 10000000,
            SalaryMax = 20000000,
            Deadline = DateTime.UtcNow.AddDays(30),
            CategoryId = "category-1",
            CompanyId = companyId,
            RecruiterId = recruiterId,
            Status = status,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };
    }

    [Fact]
    public async Task GetStatistics_WithRecruitmentData_ReturnsAllSixCounts()
    {
        await SeedRecruitmentDataAsync();
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(5L, result.TotalUsers);
        Assert.Equal(2L, result.TotalCandidates);
        Assert.Equal(2L, result.TotalRecruiters);
        Assert.Equal(2L, result.TotalCompanies);
        Assert.Equal(4L, result.TotalJobs);
        Assert.Equal(3L, result.TotalApplications);
    }

    [Theory]
    [InlineData(JobStatus.OPEN)]
    [InlineData(JobStatus.PAUSED)]
    [InlineData(JobStatus.CLOSED)]
    public async Task GetStatistics_CountsJobsRegardlessOfStatus(JobStatus status)
    {
        await SeedRecruitmentDataAsync();
        _db.Jobs.Add(CreateJob("extra-job", "company-1", "recruiter-1", status));
        await _db.SaveChangesAsync();
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(5L, result.TotalJobs);
    }

    [Theory]
    [InlineData(ApplicationStatus.APPLIED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW)]
    [InlineData(ApplicationStatus.SHORTLISTED)]
    [InlineData(ApplicationStatus.INTERVIEW)]
    [InlineData(ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.CANCELLED)]
    public async Task GetStatistics_CountsApplicationsRegardlessOfStatus(ApplicationStatus status)
    {
        await SeedRecruitmentDataAsync();
        _db.Applications.Add(new Application
        {
            ApplicationId = "extra-application",
            CandidateId = "candidate-2",
            JobId = "job-3",
            Status = status
        });
        await _db.SaveChangesAsync();
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(4L, result.TotalApplications);
    }

    [Fact]
    public async Task GetStatistics_IncludesPersistedSoftDeletedJobs()
    {
        await SeedRecruitmentDataAsync();
        var deletedCount = await _db.Jobs.CountAsync(j => j.DeletedAtUtc != null);
        Assert.Equal(1, deletedCount);
        var result = await _service.GetStatisticsAsync("admin");
        Assert.Equal(4L, result.TotalJobs);
    }

    [Fact]
    public async Task GetStatistics_AfterInsert_ReturnsFreshCounts()
    {
        await SeedRecruitmentDataAsync();
        var before = await _service.GetStatisticsAsync("admin");

        _db.Users.Add(CreateUser("candidate-3", "CANDIDATE"));
        _db.Companies.Add(new Company { CompanyId = "company-3", Name = "Gamma IT" });
        _db.Jobs.Add(CreateJob("job-5", "company-1", "recruiter-1", JobStatus.OPEN));
        await _db.SaveChangesAsync();

        _db.Applications.Add(new Application
        {
            ApplicationId = "app-4",
            CandidateId = "candidate-3",
            JobId = "job-5",
            Status = ApplicationStatus.APPLIED
        });
        await _db.SaveChangesAsync();

        var after = await _service.GetStatisticsAsync("admin");
        Assert.Equal(before.TotalUsers + 1, after.TotalUsers);
        Assert.Equal(before.TotalCandidates + 1, after.TotalCandidates);
        Assert.Equal(before.TotalRecruiters, after.TotalRecruiters);
        Assert.Equal(before.TotalCompanies + 1, after.TotalCompanies);
        Assert.Equal(before.TotalJobs + 1, after.TotalJobs);
        Assert.Equal(before.TotalApplications + 1, after.TotalApplications);
    }

    [Fact]
    public async Task GetStatistics_AfterUserSoftDelete_UpdatesCounts()
    {
        await SeedRecruitmentDataAsync();
        var before = await _service.GetStatisticsAsync("admin");
        var candidate = await _db.Users.SingleAsync(u => u.UserId == "candidate-1");
        candidate.DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var after = await _service.GetStatisticsAsync("admin");
        Assert.Equal(before.TotalUsers - 1, after.TotalUsers);
        Assert.Equal(before.TotalCandidates - 1, after.TotalCandidates);
        Assert.Equal(before.TotalApplications, after.TotalApplications);
    }

    [Fact]
    public async Task GetStatistics_AfterRoleChange_UpdatesRoleSubsets()
    {
        await SeedRecruitmentDataAsync();
        var before = await _service.GetStatisticsAsync("admin");
        var candidate = await _db.Users.SingleAsync(u => u.UserId == "candidate-1");
        candidate.RoleId = "RECRUITER";
        candidate.CompanyId = "company-1";
        await _db.SaveChangesAsync();
        var after = await _service.GetStatisticsAsync("admin");
        Assert.Equal(before.TotalUsers, after.TotalUsers);
        Assert.Equal(before.TotalCandidates - 1, after.TotalCandidates);
        Assert.Equal(before.TotalRecruiters + 1, after.TotalRecruiters);
    }

    [Fact]
    public async Task GetStatistics_AfterJobClose_PreservesTotals()
    {
        await SeedRecruitmentDataAsync();
        var before = await _service.GetStatisticsAsync("admin");
        var job = await _db.Jobs.SingleAsync(j => j.JobId == "job-1");
        job.Status = JobStatus.CLOSED;
        await _db.SaveChangesAsync();
        var after = await _service.GetStatisticsAsync("admin");
        Assert.Equal(before.TotalJobs, after.TotalJobs);
        Assert.Equal(before.TotalApplications, after.TotalApplications);
    }

    // TEST_METHODS
}
