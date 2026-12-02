using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class ApplicationMigrationSqlServerTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_MigrationQA_";
    private const string OldMigration = "20261201055149_AddJobApplicationSchema";
    private const string NewMigration = "20261202133230_UnifyApplicationsPreserveData";
    private string? _connectionString;
    private string? _name;

    public Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("SQL Server QA is required.");
        var builder = new SqlConnectionStringBuilder(input);
        var host = builder.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split('\\', ',')[0];
        if (!new[] { ".", "(local)", "(localdb)", "localhost", "127.0.0.1", Environment.MachineName }
                .Contains(host, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only a local SQL Server is allowed for this QA test.");
        _name = Prefix + Guid.NewGuid().ToString("N");
        builder.InitialCatalog = _name;
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        return Task.CompletedTask;
    }

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, o => o.CommandTimeout(120)).Options);

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test", FullName = id,
        RoleId = role, AccountStatus = AccountStatus.ACTIVE,
        CompanyId = role == "RECRUITER" ? "co" : null
    };

    private static async Task SeedAsync(AppDbContext db, bool retiredCv)
    {
        db.Companies.Add(new Company { CompanyId = "co", Name = "Migration QA" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
        db.Users.AddRange(NewUser("candidate", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
        db.Jobs.Add(new Job
        {
            JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
            Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
            NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
            Deadline = DateTime.UtcNow.AddDays(5)
        });
        db.CandidateCvs.Add(new CandidateCv
        {
            CvId = "cv-original", UserId = "candidate", OriginalFileName = "original.pdf",
            StorageKey = "migration-qa-original.pdf", ContentType = "application/pdf", FileSizeBytes = 100,
            DeletedAtUtc = retiredCv ? DateTime.UtcNow : null
        });
        await db.SaveChangesAsync();
    }

    private async Task VerifyHistoryAsync(AppDbContext db)
    {
        Assert.Equal(_name, db.Database.GetDbConnection().Database);
        var history = await db.Database.GetAppliedMigrationsAsync();
        Assert.Contains(OldMigration, history);
        Assert.Contains(NewMigration, history);
        Assert.DoesNotContain("20261129041147_AddApplicationsSchema", history);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var oldExists = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.JobApplications', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
            .SingleAsync();
        Assert.Equal(0, oldExists);
    }

    [ApplyLockSqlServerFact]
    public async Task FreshDatabase_AllMigrationsRun_AndApplyWorks()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await VerifyHistoryAsync(db);
        await SeedAsync(db, false);
        var result = await new JobApplicationService(db).ApplyAsync("candidate", "job", "cv-original");
        var row = Assert.Single(await db.Applications.AsNoTracking().ToListAsync());
        Assert.Equal(result.ApplicationId, row.ApplicationId);
        Assert.Equal("cv-original", row.CvId);
        Assert.Equal(ApplicationStatus.APPLIED, row.Status);
    }

    [ApplyLockSqlServerFact]
    public async Task UpgradeFromJobApplications_PreservesHistoricalApplicationAndCv()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        var appliedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        await using (var before = MakeDb())
        {
            // Real EF migrations, not EnsureCreated. No data from the development DB is copied.
            await before.GetService<IMigrator>().MigrateAsync(OldMigration);
            Assert.Equal(_name, before.Database.GetDbConnection().Database);
            await SeedAsync(before, true);
            var inserted = await before.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[JobApplications] ([ApplicationId],[CandidateId],[JobId],[CvId],[Status],[AppliedAtUtc])
VALUES ({id},{"candidate"},{"job"},{"cv-original"},{"APPLIED"},{appliedAt})");
            Assert.Equal(1, inserted);
        }
        await using (var after = MakeDb())
        {
            await after.Database.MigrateAsync();
            await VerifyHistoryAsync(after);
            var row = Assert.Single(await after.Applications.AsNoTracking().Include(a => a.Cv).ToListAsync());
            Assert.Equal(id, row.ApplicationId);
            Assert.Equal("candidate", row.CandidateId);
            Assert.Equal("job", row.JobId);
            Assert.Equal("cv-original", row.CvId);
            Assert.Equal(ApplicationStatus.APPLIED, row.Status);
            Assert.Equal(appliedAt, row.AppliedAtUtc);
            Assert.Null(row.CoverLetter);
            Assert.NotNull(row.Cv.DeletedAtUtc);
            Assert.Equal("migration-qa-original.pdf", row.Cv.StorageKey);
        }
    }

    private const string SangMigration = "20261129041147_AddApplicationsSchema";
    private const string LegacyId = "11111111-1111-1111-1111-111111111111";
    private const string ApplyId = "22222222222222222222222222222222";
    private const string LegacyLetter = "QA legacy cover letter";
    private static readonly DateTime LegacyTime = new(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);

    private async Task PrepareLegacyDatabaseAsync(bool bothTables)
    {
        await using var db = MakeDb();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.IndexOf(migrations, OldMigration);
        Assert.True(index > 0);
        // Use the real prerequisite chain, then execute the unmodified SCRUM-181 Up operations.
        // This is a synthetic QA database, not a clone of Sang's actual DB.
        await db.GetService<IMigrator>().MigrateAsync(bothTables ? OldMigration : migrations[index - 1]);
        Assert.Equal(_name, db.Database.GetDbConnection().Database);
        Assert.StartsWith(Prefix, _name!);
        await SeedAsync(db, true);
        var original = new LegacyFixtures.LegacySangApplicationsMigration();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        foreach (var command in generator.Generate(original.UpOperations))
            await db.Database.ExecuteSqlRawAsync(command.CommandText);
        // Mark the simulated legacy migration as applied ONLY in this unique QA database.
        await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES ({SangMigration}, {"8.0.34"})");
        await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[Applications]
([ApplicationId],[CandidateId],[JobId],[CvId],[CoverLetter],[Status],[AppliedAtUtc])
VALUES ({LegacyId},{"candidate"},{"job"},{"cv-original"},{LegacyLetter},{"SHORTLISTED"},{LegacyTime})");
        if (bothTables)
        {
            // Deliberately conflicting CandidateId/JobId, different application IDs/status.
            await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[JobApplications]
([ApplicationId],[CandidateId],[JobId],[CvId],[Status],[AppliedAtUtc])
VALUES ({ApplyId},{"candidate"},{"job"},{"cv-original"},{"APPLIED"},{LegacyTime.AddDays(1)})");
        }
        var oldExists = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.JobApplications', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
            .SingleAsync();
        Assert.Equal(bothTables ? 1 : 0, oldExists);
    }

    private async Task VerifyGuardAndDataAsync(bool bothTables)
    {
        await PrepareLegacyDatabaseAsync(bothTables);
        await using (var upgrade = MakeDb())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => upgrade.Database.MigrateAsync());
            Assert.Equal(51002, ex.Number);
        }
        await using var verify = MakeDb();
        Assert.Equal(_name, verify.Database.GetDbConnection().Database);
        var history = (await verify.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.Contains(SangMigration, history);
        Assert.DoesNotContain(NewMigration, history);
        Assert.Contains(NewMigration, await verify.Database.GetPendingMigrationsAsync());
        // Every legacy field, including CoverLetter and the historical CV reference, survives.
        var count = await verify.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS [Value] FROM [dbo].[Applications]").SingleAsync();
        Assert.Equal(1, count);
        var preserved = await verify.Database.SqlQuery<int>($@"
SELECT COUNT(*) AS [Value] FROM [dbo].[Applications]
WHERE ApplicationId={LegacyId} AND CandidateId={"candidate"} AND JobId={"job"}
AND CvId={"cv-original"} AND CoverLetter={LegacyLetter}
AND Status={"SHORTLISTED"} AND AppliedAtUtc={LegacyTime}").SingleAsync();
        Assert.Equal(1, preserved);
        var cv = await verify.CandidateCvs.AsNoTracking().SingleAsync(x => x.CvId == "cv-original");
        Assert.Equal("candidate", cv.UserId);
        Assert.NotNull(cv.DeletedAtUtc);
        var oldExists = await verify.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.JobApplications', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
            .SingleAsync();
        // EF can commit a prerequisite migration before the guard fails. Record and verify the actual state.
        if (oldExists == 1)
        {
            Assert.Contains(OldMigration, history);
            var oldCount = await verify.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM [dbo].[JobApplications]").SingleAsync();
            Assert.Equal(bothTables ? 1 : 0, oldCount);
            if (bothTables)
            {
                var oldPreserved = await verify.Database.SqlQuery<int>($@"
SELECT COUNT(*) AS [Value] FROM [dbo].[JobApplications]
WHERE ApplicationId={ApplyId} AND CandidateId={"candidate"} AND JobId={"job"}
AND CvId={"cv-original"} AND Status={"APPLIED"} AND AppliedAtUtc={LegacyTime.AddDays(1)}").SingleAsync();
                Assert.Equal(1, oldPreserved);
            }
        }
        else
        {
            Assert.False(bothTables);
            Assert.DoesNotContain(OldMigration, history);
        }
    }

    [ApplyLockSqlServerFact]
    public Task SangLegacyOnly_UpgradeStopsWith51002_AndPreservesApplication()
        => VerifyGuardAndDataAsync(false);

    [ApplyLockSqlServerFact]
    public Task BothApplicationTables_UpgradeStopsWith51002_AndPreservesConflictingRows()
        => VerifyGuardAndDataAsync(true);

    public async Task DisposeAsync()
    {
        if (_connectionString is null || _name is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;
        if (name != _name || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");
        builder.InitialCatalog = "master";
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = $@"IF DB_ID(@name) IS NOT NULL
BEGIN
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        _connectionString = null;
    }
}
