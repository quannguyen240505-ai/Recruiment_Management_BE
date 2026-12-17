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
        var dataSource = builder.DataSource;
        if (dataSource.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ||
            dataSource.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase))
            dataSource = dataSource[4..];
        var host = dataSource.Split('\\', ',')[0];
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

    // Historical schemas must not be seeded using future User entity columns.
    // Keep this restricted to synthetic migration QA databases; no DDL or history changes.
    private static async Task InsertHistoricalUserAsync(AppDbContext db, User user)
    {
        var name = db.Database.GetDbConnection().Database;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Historical seed requires an isolated migration QA database.");

        var hasAuthVersion = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN COL_LENGTH(N'dbo.Users',N'AuthVersion') IS NULL THEN 0 ELSE 1 END AS [Value]")
            .SingleAsync();
        Assert.Equal(0, hasAuthVersion);
        var status = user.AccountStatus.ToString();
        var count = await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[Users]
([UserId],[RoleId],[Username],[Email],[FullName],[AccountStatus],[CreatedAtUtc],[CompanyId])
VALUES ({user.UserId},{user.RoleId},{user.Username},{user.Email},{user.FullName},{status},{user.CreatedAtUtc},{user.CompanyId})");
        Assert.Equal(1, count);
    }

    private static async Task SeedAsync(AppDbContext db, bool retiredCv, bool includeCv = true, bool historicalSchema = false)
    {
        db.Companies.Add(new Company { CompanyId = "co", Name = "Migration QA" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
        if (historicalSchema)
        {
            // Save principal Company/Category rows before the parameterized User inserts.
            await db.SaveChangesAsync();
            await InsertHistoricalUserAsync(db, NewUser("candidate", "CANDIDATE"));
            await InsertHistoricalUserAsync(db, NewUser("recruiter", "RECRUITER"));
        }
        else
        {
            // FreshDatabase must use the current EF model and require all new migrations.
            db.Users.AddRange(NewUser("candidate", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
        }
        db.Jobs.Add(new Job
        {
            JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
            Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
            NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
            Deadline = DateTime.UtcNow.AddDays(5)
        });
        if (includeCv) db.CandidateCvs.Add(new CandidateCv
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
            await SeedAsync(before, true, historicalSchema: true);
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
            Assert.NotNull(row.Cv!.DeletedAtUtc);
            Assert.Equal("migration-qa-original.pdf", row.Cv!.StorageKey);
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
        await SeedAsync(db, true, historicalSchema: true);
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
    public async Task SangLegacyOnly_FiveApplications_PreservesEveryFieldWithoutFakeCv()
    {
        const string passwordMigration = "20261125132057_AddPasswordResetRequests";
        var expected = Enumerable.Range(1, 5).Select(i => new
        {
            Id = $"SCRUM185-TEST-{i:000}", Candidate = i == 1 ? "candidate" : $"candidate-{i}",
            Cv = $"TEST-CV-{i:000}", Status = i <= 3 ? ApplicationStatus.APPLIED : ApplicationStatus.UNDER_REVIEW,
            Letter = i == 2 ? null : $"Synthetic QA letter {i}", Time = LegacyTime.AddMinutes(i)
        }).ToArray();
        await using (var before = MakeDb())
        {
            var migrations = before.Database.GetMigrations().ToArray();
            var index = Array.IndexOf(migrations, passwordMigration);
            Assert.True(index > 0);
            await before.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);
            Assert.Equal(_name, before.Database.GetDbConnection().Database);
            await SeedAsync(before, false, includeCv: false, historicalSchema: true);
            foreach (var x in expected.Skip(1))
                await InsertHistoricalUserAsync(before, NewUser(x.Candidate, "CANDIDATE"));
            var legacy = new LegacyFixtures.LegacySangApplicationsMigration();
            foreach (var command in before.GetService<IMigrationsSqlGenerator>().Generate(legacy.UpOperations))
                await before.Database.ExecuteSqlRawAsync(command.CommandText);
            // Simulate the already-applied Sang migration in this unique QA DB only.
            await before.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO dbo.__EFMigrationsHistory
                (MigrationId,ProductVersion) VALUES ({SangMigration},{"8.0.34"})");
            foreach (var x in expected)
                await before.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO dbo.Applications
                    (ApplicationId,CandidateId,JobId,CvId,CoverLetter,Status,AppliedAtUtc)
                    VALUES ({x.Id},{x.Candidate},{"job"},{x.Cv},{x.Letter},{x.Status.ToString()},{x.Time})");
            Assert.Equal(5, await before.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM dbo.Applications").SingleAsync());
            foreach (var x in expected)
            {
                var count = await before.Database.SqlQuery<int>($@"SELECT COUNT(*) AS [Value] FROM dbo.Applications
                    WHERE ApplicationId={x.Id} AND CandidateId={x.Candidate} AND JobId={"job"} AND CvId={x.Cv}
                    AND Status={x.Status.ToString()} AND AppliedAtUtc={x.Time}
                    AND (CoverLetter={x.Letter} OR (CoverLetter IS NULL AND {x.Letter} IS NULL))").SingleAsync();
                Assert.Equal(1, count);
            }
            Assert.Equal(0, await before.Database.SqlQueryRaw<int>(@"SELECT CASE WHEN OBJECT_ID(N'dbo.CandidateCvs',N'U') IS NULL AND OBJECT_ID(N'dbo.JobApplications',N'U') IS NULL AND OBJECT_ID(N'dbo.PasswordResetRequests',N'U') IS NULL AND OBJECT_ID(N'dbo.CandidateProfiles',N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync());
        }
        await using var after = MakeDb();
        await after.Database.MigrateAsync();
        await after.Database.MigrateAsync(); // second invocation must not duplicate rows
        var rows = await after.Applications.AsNoTracking().OrderBy(a => a.ApplicationId).ToListAsync();
        Assert.Equal(5, rows.Count);
        Assert.Equal(3, rows.Count(a => a.Status == ApplicationStatus.APPLIED));
        Assert.Equal(2, rows.Count(a => a.Status == ApplicationStatus.UNDER_REVIEW));
        Assert.Empty(await after.CandidateCvs.ToListAsync());
        for (var i = 0; i < expected.Length; i++)
        {
            var x = expected[i]; var a = rows[i];
            Assert.Equal(x.Id, a.ApplicationId);
            Assert.Equal(x.Candidate, a.CandidateId);
            Assert.Equal("job", a.JobId);
            Assert.Equal(x.Cv, a.LegacyCvId);
            Assert.Null(a.CvId);
            Assert.Equal(x.Status, a.Status);
            Assert.Equal(x.Letter, a.CoverLetter);
            Assert.Equal(x.Time, a.AppliedAtUtc);
            var mine = await new ApplicationService(after).GetMyApplicationDetailAsync(x.Candidate, x.Id);
            Assert.NotNull(mine); Assert.Null(mine.CvId); Assert.Equal(x.Id, mine.ApplicationId);
            var recruiter = await new RecruiterApplicationService(after).GetApplicationDetailAsync("recruiter", "job", x.Id);
            Assert.NotNull(recruiter); Assert.Null(recruiter.CvId); Assert.Equal(x.Id, recruiter.ApplicationId);
        }
        Assert.Contains(SangMigration, await after.Database.GetAppliedMigrationsAsync());
        Assert.Contains(NewMigration, await after.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await after.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.JobApplications',N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task BothTables_DisjointApplications_ArePreservedWithoutAutoLinkingLegacyCv()
    {
        await PrepareLegacyDatabaseAsync(true);
        await using (var before = MakeDb())
        {
            await InsertHistoricalUserAsync(before, NewUser("candidate-other", "CANDIDATE"));
            await before.Database.ExecuteSqlInterpolatedAsync($@"UPDATE dbo.Applications SET CandidateId={"candidate-other"} WHERE ApplicationId={LegacyId}");
        }
        await using var after = MakeDb();
        await after.Database.MigrateAsync();
        var rows = await after.Applications.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        var legacy = rows.Single(a => a.ApplicationId == LegacyId);
        Assert.Null(legacy.CvId); Assert.Equal("cv-original", legacy.LegacyCvId);
        Assert.Equal("candidate-other", legacy.CandidateId); Assert.Equal(LegacyLetter, legacy.CoverLetter);
        var original = rows.Single(a => a.ApplicationId == ApplyId);
        Assert.Equal("cv-original", original.CvId); Assert.Null(original.LegacyCvId);
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task PreviouslyUnifiedCheckpoint_UpgradesWithoutLosingVerifiedCv()
    {
        await using (var before = MakeDb())
        {
            await before.GetService<IMigrator>().MigrateAsync(OldMigration);
            await SeedAsync(before, true, historicalSchema: true);
            await before.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO dbo.JobApplications
                (ApplicationId,CandidateId,JobId,CvId,Status,AppliedAtUtc)
                VALUES ({ApplyId},{"candidate"},{"job"},{"cv-original"},{"APPLIED"},{LegacyTime})");
            var original = new LegacyFixtures.PreviousUnifyApplicationsMigration();
            foreach (var command in before.GetService<IMigrationsSqlGenerator>().Generate(original.UpOperations))
                await before.Database.ExecuteSqlRawAsync(command.CommandText);
            await before.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO dbo.__EFMigrationsHistory
                (MigrationId,ProductVersion) VALUES ({NewMigration},{"8.0.34"})");
        }
        await using var after = MakeDb();
        await after.Database.MigrateAsync();
        await VerifyHistoryAsync(after);
        var a = Assert.Single(await after.Applications.AsNoTracking().ToListAsync());
        Assert.Equal(ApplyId, a.ApplicationId); Assert.Equal("cv-original", a.CvId);
        Assert.Null(a.LegacyCvId); Assert.Equal(LegacyTime, a.AppliedAtUtc);
    }

    [ApplyLockSqlServerFact]
    public Task BothApplicationTables_UpgradeStopsWith51002_AndPreservesConflictingRows()
        => VerifyGuardAndDataAsync(true);

    [ApplyLockSqlServerFact]
    public void UnifyApplicationsTargetModel_MatchesLegacyCvSchema()
    {
        using var db = MakeDb();
        var assembly = db.GetService<IMigrationsAssembly>();
        var provider = db.Database.ProviderName!;
        var model = assembly.CreateMigration(assembly.Migrations[NewMigration], provider).TargetModel;
        var application = model.FindEntityType(typeof(Application).FullName!)!;
        Assert.Equal("Applications", application.GetTableName());
        Assert.Null(application.GetSchema());
        Assert.True(application.FindProperty(nameof(Application.CvId))!.IsNullable);

        var legacyCvId = application.FindProperty(nameof(Application.LegacyCvId));
        Assert.NotNull(legacyCvId);
        Assert.True(legacyCvId.IsNullable);
        Assert.Equal("nvarchar(max)", legacyCvId.GetColumnType());

        var cvForeignKey = Assert.Single(application.GetForeignKeys(),
            fk => fk.PrincipalEntityType.Name == typeof(CandidateCv).FullName);
        Assert.Equal(nameof(Application.CvId), Assert.Single(cvForeignKey.Properties).Name);
        Assert.False(cvForeignKey.IsRequired);
        Assert.Equal(DeleteBehavior.Restrict, cvForeignKey.DeleteBehavior);

        const string compatibilityMigration = "20261202160022_AllowLegacyApplicationCv";
        var expected = assembly.CreateMigration(assembly.Migrations[compatibilityMigration], provider).TargetModel;
        Assert.Equal(expected.ToDebugString(MetadataDebugStringOptions.LongDefault),
            model.ToDebugString(MetadataDebugStringOptions.LongDefault));
    }

    [ApplyLockSqlServerFact]
    public void HistoricalMigrationDesigners_ContainAllPreviouslyCreatedEntities()
    {
        using var db = MakeDb();
        var assembly = db.GetService<IMigrationsAssembly>();
        var common = new[] { "Category", "Company", "Job", "JobSkill", "Role", "Skill", "User", "PasswordResetRequest", "CandidateCv" };
        var profile = common.Concat(new[] { "CandidateProfile", "CandidateSkill", "Education", "Experience" }).ToArray();
        var favorite = profile.Append("FavoriteJob").ToArray();
        var expected = new Dictionary<string, string[]>
        {
            ["20261125183717_AddCandidateCvSchema"] = common,
            ["20261130072123_AddCandidateProfiles"] = profile,
            ["20261130095810_AddFavoriteJobSchema"] = favorite,
            [OldMigration] = favorite.Append("JobApplication").ToArray()
        };
        foreach (var pair in expected)
        {
            var model = assembly.CreateMigration(assembly.Migrations[pair.Key], db.Database.ProviderName!).TargetModel;
            var names = model.GetEntityTypes().Select(e => e.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(pair.Value.Select(x => "Recruitment.Api.Entities." + x).OrderBy(x => x, StringComparer.Ordinal).ToArray(), names);
        }
    }

    [ApplyLockSqlServerFact]
    public async Task FailureAfterLegacyDrop_RollsBackBothTablesDataAndHistory_AndCanRetry()
    {
        await PrepareLegacyDatabaseAsync(true);
        string[] historyBefore;
        await using (var before = MakeDb())
        {
            // Remove the deliberate duplicate in the legacy fixture so the guard permits the DROP.
            await InsertHistoricalUserAsync(before, NewUser("candidate-other", "CANDIDATE"));
            Assert.Equal(1, await before.Database.ExecuteSqlInterpolatedAsync($@"UPDATE dbo.Applications SET CandidateId={"candidate-other"} WHERE ApplicationId={LegacyId}"));
            historyBefore = (await before.Database.GetAppliedMigrationsAsync()).OrderBy(x => x).ToArray();
            Assert.Contains(SangMigration, historyBefore);
            Assert.Contains(OldMigration, historyBefore);
            Assert.DoesNotContain(NewMigration, historyBefore);
            // A QA-only database DDL trigger fails on the first ALTER TABLE after the real legacy DROP.
            // 51003 can only be thrown while Applications is absent and JobApplications is still present.
            await before.Database.ExecuteSqlRawAsync(@"
CREATE TRIGGER QA_AbortAfterLegacyDrop ON DATABASE FOR ALTER_TABLE
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID(N'dbo.Applications', N'U') IS NULL
       AND OBJECT_ID(N'dbo.JobApplications', N'U') IS NOT NULL
    BEGIN
        THROW 51003, 'QA injected failure after legacy DROP TABLE', 1;
    END;
END;");
        }
        await using (var upgrade = MakeDb())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => upgrade.GetService<IMigrator>().MigrateAsync(NewMigration));
            Assert.Contains(ex.Errors.Cast<SqlError>(), e => e.Number == 51003 && e.Message.Contains("QA injected failure after legacy DROP TABLE"));
        }
        await using (var verify = MakeDb())
        {
            Assert.Equal(_name, verify.Database.GetDbConnection().Database);
            Assert.Equal(historyBefore, (await verify.Database.GetAppliedMigrationsAsync()).OrderBy(x => x).ToArray());
            Assert.Contains(NewMigration, await verify.Database.GetPendingMigrationsAsync());
            Assert.Equal(1, await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM dbo.Applications").SingleAsync());
            Assert.Equal(1, await verify.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM dbo.JobApplications").SingleAsync());
            Assert.Equal(1, await verify.Database.SqlQuery<int>($@"SELECT COUNT(*) AS [Value] FROM dbo.Applications
                WHERE ApplicationId={LegacyId} AND CandidateId={"candidate-other"} AND JobId={"job"}
                AND CvId={"cv-original"} AND CoverLetter={LegacyLetter} AND Status={"SHORTLISTED"} AND AppliedAtUtc={LegacyTime}").SingleAsync());
            Assert.Equal(1, await verify.Database.SqlQuery<int>($@"SELECT COUNT(*) AS [Value] FROM dbo.JobApplications
                WHERE ApplicationId={ApplyId} AND CandidateId={"candidate"} AND JobId={"job"}
                AND CvId={"cv-original"} AND Status={"APPLIED"} AND AppliedAtUtc={LegacyTime.AddDays(1)}").SingleAsync());
            Assert.Equal(1, await verify.Database.SqlQueryRaw<int>(@"SELECT CASE WHEN COL_LENGTH(N'dbo.Applications',N'CvId')=-1
                AND COL_LENGTH(N'dbo.Applications',N'LegacyCvId') IS NULL
                AND COL_LENGTH(N'dbo.JobApplications',N'CvId')=64 THEN 1 ELSE 0 END AS [Value]").SingleAsync());
            Assert.Equal(5, await verify.Database.SqlQueryRaw<int>(@"SELECT COUNT(*) AS [Value] FROM sys.foreign_keys
                WHERE parent_object_id IN (OBJECT_ID(N'dbo.Applications'),OBJECT_ID(N'dbo.JobApplications'))
                AND is_disabled=0 AND is_not_trusted=0").SingleAsync());
            Assert.Equal(2, await verify.Database.SqlQueryRaw<int>(@"SELECT COUNT(*) AS [Value] FROM sys.indexes
                WHERE (object_id=OBJECT_ID(N'dbo.Applications') AND name=N'IX_Applications_CandidateId_JobId'
                OR object_id=OBJECT_ID(N'dbo.JobApplications') AND name=N'IX_JobApplications_CandidateId_JobId')
                AND is_unique=1 AND is_disabled=0").SingleAsync());
            await verify.Database.ExecuteSqlRawAsync("DROP TRIGGER QA_AbortAfterLegacyDrop ON DATABASE;");
        }
        await using var retry = MakeDb();
        await retry.Database.MigrateAsync();
        var rows = await retry.Applications.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        var legacy = rows.Single(x => x.ApplicationId == LegacyId);
        Assert.Equal("candidate-other", legacy.CandidateId);
        Assert.Equal("job", legacy.JobId); Assert.Null(legacy.CvId);
        Assert.Equal("cv-original", legacy.LegacyCvId); Assert.Equal(LegacyLetter, legacy.CoverLetter);
        Assert.Equal(ApplicationStatus.SHORTLISTED, legacy.Status); Assert.Equal(LegacyTime, legacy.AppliedAtUtc);
        var original = rows.Single(x => x.ApplicationId == ApplyId);
        Assert.Equal("candidate", original.CandidateId); Assert.Equal("job", original.JobId);
        Assert.Equal("cv-original", original.CvId); Assert.Null(original.LegacyCvId);
        Assert.Equal(ApplicationStatus.APPLIED, original.Status); Assert.Equal(LegacyTime.AddDays(1), original.AppliedAtUtc);
        Assert.Contains(NewMigration, await retry.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await retry.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await retry.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.JobApplications',N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync());
    }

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
