using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Admin;
using Recruitment.Api.Services.Jobs;

namespace Recruitment.Api.Tests.Admin;

public sealed class AdminDashboardSqlServerFactAttribute : FactAttribute
{
    public AdminDashboardSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

public sealed class AdminDashboardSqlServerTheoryAttribute : TheoryAttribute
{
    public AdminDashboardSqlServerTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

public sealed class AdminDashboardSqlServerTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminDashboardQA_";
    private string? _connectionString;

    private AppDbContext MakeDb() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString!, o => o.CommandTimeout(60)).Options);

    public async Task InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException("RECRUITMENT_SQLSERVER_QA is required.");

        var builder = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = Prefix + Guid.NewGuid().ToString("N"),
            AttachDBFilename = string.Empty,
            Pooling = false,
            ConnectTimeout = 60
        };

        var server = builder.DataSource;
        if (server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        if (!server.Equals(@"(localdb)\RecruitlySCRUM219", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@"localhost\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQLEXPRESS or RecruitlySCRUM219 LocalDB is allowed.");
        _connectionString = builder.ConnectionString;

        try
        {
            await using var db = MakeDb();
            Assert.True(db.Database.IsSqlServer());
            Assert.Equal(builder.InitialCatalog, db.Database.GetDbConnection().Database);
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(CreateUser("admin", "ADMIN"));
            await db.SaveChangesAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        if (_connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;

        if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");

        builder.InitialCatalog = "master";
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 90;
        command.CommandText = $"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        _connectionString = null;
    }

    private static User CreateUser(string id, string role,
        AccountStatus status = AccountStatus.ACTIVE, bool deleted = false) => new()
    {
        UserId = id, Username = id, Email = id + "@qa.invalid",
        FullName = id, RoleId = role, AccountStatus = status,
        DeletedAtUtc = deleted ? DateTime.UtcNow : null
    };

    [AdminDashboardSqlServerFact]
    public async Task SqlServer_AdminOnly_ReturnsZeroForEmptyGroups()
    {
        await using var db = MakeDb();
        var service = new AdminDashboardService(db);
        var result = await service.GetStatisticsAsync("admin");
        Assert.Equal(1L, result.TotalUsers);
        Assert.Equal(0L, result.TotalCandidates);
        Assert.Equal(0L, result.TotalRecruiters);
        Assert.Equal(0L, result.TotalCompanies);
        Assert.Equal(0L, result.TotalJobs);
        Assert.Equal(0L, result.TotalApplications);
    }

    [AdminDashboardSqlServerFact]
    public async Task SqlServer_UserAggregation_RespectsRolesAndSoftDelete()
    {
        await using var db = MakeDb();
        db.Users.AddRange(
            CreateUser("candidate-active", "CANDIDATE"),
            CreateUser("candidate-locked", "CANDIDATE", AccountStatus.LOCKED),
            CreateUser("candidate-disabled", "CANDIDATE", AccountStatus.DISABLED),
            CreateUser("recruiter-active", "RECRUITER"),
            CreateUser("recruiter-locked", "RECRUITER", AccountStatus.LOCKED),
            CreateUser("recruiter-disabled", "RECRUITER", AccountStatus.DISABLED),
            CreateUser("deleted-candidate", "CANDIDATE", deleted: true),
            CreateUser("deleted-recruiter", "RECRUITER", deleted: true),
            CreateUser("deleted-admin", "ADMIN", deleted: true));
        await db.SaveChangesAsync();

        var result = await new AdminDashboardService(db).GetStatisticsAsync("admin");
        Assert.Equal(7L, result.TotalUsers);
        Assert.Equal(3L, result.TotalCandidates);
        Assert.Equal(3L, result.TotalRecruiters);
        Assert.Equal(10, await db.Users.CountAsync());
    }

    private static async Task SeedRecruitmentAsync(AppDbContext db)
    {
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
        var recruiter = CreateUser("recruiter", "RECRUITER");
        recruiter.CompanyId = "co";
        db.Users.AddRange(recruiter, CreateUser("candidate", "CANDIDATE"));
        await db.SaveChangesAsync();

        db.Jobs.AddRange(
            CreateJob("job-open", JobStatus.OPEN),
            CreateJob("job-paused", JobStatus.PAUSED),
            CreateJob("job-closed", JobStatus.CLOSED),
            CreateJob("job-deleted", JobStatus.CLOSED, true));
        await db.SaveChangesAsync();

        db.Applications.AddRange(
            new Application { ApplicationId = "app-1", CandidateId = "candidate", JobId = "job-open", Status = ApplicationStatus.APPLIED },
            new Application { ApplicationId = "app-2", CandidateId = "candidate", JobId = "job-closed", Status = ApplicationStatus.REJECTED });
        await db.SaveChangesAsync();
    }

    private static Job CreateJob(string id, JobStatus status, bool deleted = false) => new()
    {
        JobId = id, Title = "QA Job " + id,
        Description = "Description", Requirements = "Requirements",
        Location = "Quy Nhon", Experience = "1 year",
        NumberOfPositions = 1, JobType = JobType.FULL_TIME,
        Deadline = DateTime.UtcNow.AddDays(30),
        CategoryId = "cat", CompanyId = "co", RecruiterId = "recruiter",
        Status = status, DeletedAtUtc = deleted ? DateTime.UtcNow : null
    };

    [AdminDashboardSqlServerFact]
    public async Task SqlServer_RecruitmentStatistics_ReturnsAllSixCounts()
    {
        await using var db = MakeDb();
        await SeedRecruitmentAsync(db);
        var result = await new AdminDashboardService(db).GetStatisticsAsync("admin");
        Assert.Equal(3L, result.TotalUsers);
        Assert.Equal(1L, result.TotalCandidates);
        Assert.Equal(1L, result.TotalRecruiters);
        Assert.Equal(1L, result.TotalCompanies);
        var visibleJobCount = await db.Database.SqlQueryRaw<long>(
            "SELECT COUNT_BIG(*) AS [Value] FROM dbo.Jobs WHERE DeletedAtUtc IS NULL").SingleAsync();
        var jobList = await new AdminJobService(db).GetJobsAsync("admin");
        Assert.Equal(4, await db.Jobs.CountAsync());
        Assert.Equal(3L, visibleJobCount);
        Assert.Equal(visibleJobCount, result.TotalJobs);
        Assert.Equal(visibleJobCount, (long)jobList.TotalCount);
        Assert.Equal(new[] { "CLOSED", "OPEN", "PAUSED" },
            jobList.Items.Select(job => job.Status).OrderBy(status => status));
        Assert.Equal(2L, result.TotalApplications);
    }

    [AdminDashboardSqlServerFact]
    public async Task SqlServer_RefreshAfterIndependentDbUpdate_ReturnsFreshCounts()
    {
        await using var db = MakeDb();
        await SeedRecruitmentAsync(db);
        var service = new AdminDashboardService(db);
        var before = await service.GetStatisticsAsync("admin");

        await using (var writer = MakeDb())
        {
            writer.Users.Add(CreateUser("new-candidate", "CANDIDATE"));
            writer.Companies.Add(new Company { CompanyId = "co-2", Name = "Second Company" });
            writer.Jobs.Add(CreateJob("job-new", JobStatus.OPEN));
            await writer.SaveChangesAsync();
            writer.Applications.Add(new Application
            {
                ApplicationId = "app-new", CandidateId = "new-candidate",
                JobId = "job-new", Status = ApplicationStatus.APPLIED
            });
            await writer.SaveChangesAsync();
        }

        var after = await service.GetStatisticsAsync("admin");
        Assert.Equal(before.TotalUsers + 1, after.TotalUsers);
        Assert.Equal(before.TotalCandidates + 1, after.TotalCandidates);
        Assert.Equal(before.TotalRecruiters, after.TotalRecruiters);
        Assert.Equal(before.TotalCompanies + 1, after.TotalCompanies);
        Assert.Equal(before.TotalJobs + 1, after.TotalJobs);
        Assert.Equal(before.TotalApplications + 1, after.TotalApplications);
    }

    [AdminDashboardSqlServerTheory]
    [InlineData("CANDIDATE", AccountStatus.ACTIVE, false)]
    [InlineData("RECRUITER", AccountStatus.ACTIVE, false)]
    [InlineData("ADMIN", AccountStatus.LOCKED, false)]
    [InlineData("ADMIN", AccountStatus.DISABLED, false)]
    [InlineData("ADMIN", AccountStatus.ACTIVE, true)]
    public async Task SqlServer_InvalidAccount_RejectsStatistics(
        string role, AccountStatus status, bool deleted)
    {
        await using var db = MakeDb();
        db.Users.Add(CreateUser("forbidden", role, status, deleted));
        await db.SaveChangesAsync();
        var service = new AdminDashboardService(db);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.GetStatisticsAsync("forbidden"));
    }

    // TEST_METHODS
}
