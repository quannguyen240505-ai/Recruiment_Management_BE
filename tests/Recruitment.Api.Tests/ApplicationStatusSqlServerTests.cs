using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class ApplicationStatusSqlServerTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_StatusQA_";
    private const string Sprint2Migration = "20261202160022_AllowLegacyApplicationCv";
    private const string StatusMigration = "20261209103009_AddApplicationStatusHistory";
    private string? _connectionString;
    private string? _databaseName;

    public Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("SQL Server QA connection is required.");

        var builder = new SqlConnectionStringBuilder(input);
        var source = builder.DataSource;
        if (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase))
            source = source[4..];

        var host = source.Split('\\', ',')[0];
        if (!new[] { ".", "(local)", "(localdb)", "localhost", "127.0.0.1", Environment.MachineName }
            .Contains(host, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQL Server is allowed.");

        _databaseName = Prefix + Guid.NewGuid().ToString("N");
        builder.InitialCatalog = _databaseName;
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        return Task.CompletedTask;
    }

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, options => options.CommandTimeout(120)).Options);

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@qa.invalid",
        FullName = id, RoleId = role, AccountStatus = AccountStatus.ACTIVE,
        CompanyId = role == "RECRUITER" ? "co" : null
    };

    private static async Task SeedAsync(AppDbContext db, ApplicationStatus status = ApplicationStatus.APPLIED, bool legacySchema = false)
    {
        db.Companies.Add(new Company { CompanyId = "co", Name = "Status QA" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
        if (legacySchema)
        {
            // Historical schema predates AuthVersion. Seed only columns that existed then.
            var name = db.Database.GetDbConnection().Database;
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
                throw new InvalidOperationException("Historical seed requires an isolated status QA database.");
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT CASE WHEN COL_LENGTH(N'dbo.Users',N'AuthVersion') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync());
            await db.SaveChangesAsync();
            foreach (var user in new[] { NewUser("candidate", "CANDIDATE"), NewUser("recruiter", "RECRUITER") })
            {
                var statusName = user.AccountStatus.ToString();
                var count = await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO [dbo].[Users]
([UserId],[RoleId],[Username],[Email],[FullName],[AccountStatus],[CreatedAtUtc],[CompanyId])
VALUES ({user.UserId},{user.RoleId},{user.Username},{user.Email},{user.FullName},{statusName},{user.CreatedAtUtc},{user.CompanyId})");
                Assert.Equal(1, count);
            }
        }
        else
        {
            db.Users.AddRange(NewUser("candidate", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
        }
        db.Jobs.Add(new Job
        {
            JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
            Title = "QA Job", Description = "QA", Requirements = "QA",
            Location = "QA", Experience = "1 year", NumberOfPositions = 1,
            JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
            Deadline = DateTime.UtcNow.AddDays(5)
        });
        db.CandidateCvs.Add(new CandidateCv
        {
            CvId = "cv-original", UserId = "candidate", OriginalFileName = "original.pdf",
            StorageKey = "status-qa-original.pdf", ContentType = "application/pdf",
            FileSizeBytes = 100
        });
        if (legacySchema)
        {
            await db.SaveChangesAsync();
            var appliedAtUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO [Applications] ([ApplicationId], [CandidateId], [JobId], [CvId], [CoverLetter], [Status], [AppliedAtUtc]) VALUES ({"app"}, {"candidate"}, {"job"}, {"cv-original"}, {"Original application"}, {status.ToString()}, {appliedAtUtc})");
            return;
        }

        db.Applications.Add(new Application
        {
            ApplicationId = "app", CandidateId = "candidate", JobId = "job",
            CvId = "cv-original", CoverLetter = "Original application",
            AppliedAtUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Status = status
        });
        await db.SaveChangesAsync();
    }

    private static Task<UpdateApplicationStatusResponse?> Update(AppDbContext db, string expected, string target, long version = 0)
        => new ApplicationStatusService(db).UpdateStatusAsync("recruiter", "job", "app",
            new UpdateApplicationStatusRequest { ExpectedStatus = expected, TargetStatus = target, ExpectedVersion = version });

    [ApplyLockSqlServerFact]
    public async Task FreshDatabase_AllMigrationsAndReviewWork()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        Assert.Contains(StatusMigration, await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        await SeedAsync(db);
        var result = await Update(db, "APPLIED", "UNDER_REVIEW");
        Assert.NotNull(result);
        Assert.Equal("UNDER_REVIEW", result!.Status);
        Assert.Equal(1L, result.StatusVersion);
        db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, (await db.Applications.SingleAsync()).Status);
        Assert.Single(await db.ApplicationStatusHistories.ToListAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task UpgradeFromSprint2_PreservesApplicationAndCv()
    {
        await using (var before = MakeDb())
        {
            await before.GetService<IMigrator>().MigrateAsync(Sprint2Migration);
            await SeedAsync(before, legacySchema: true);
        }

        await using var after = MakeDb();
        await after.Database.MigrateAsync();
        Assert.Contains(StatusMigration, await after.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        var application = await after.Applications.AsNoTracking().Include(a => a.Cv).SingleAsync();
        Assert.Equal("app", application.ApplicationId);
        Assert.Equal("candidate", application.CandidateId);
        Assert.Equal("job", application.JobId);
        Assert.Equal("cv-original", application.CvId);
        Assert.Equal("Original application", application.CoverLetter);
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), application.AppliedAtUtc);
        Assert.Equal("original.pdf", application.Cv!.OriginalFileName);
        Assert.Equal("status-qa-original.pdf", application.Cv.StorageKey);
        Assert.Empty(await after.ApplicationStatusHistories.ToListAsync());
    }

    private async Task VerifyRaceAsync(ApplicationStatus initial, string targetA, string targetB)
    {
        await using (var setup = MakeDb())
        {
            await setup.Database.MigrateAsync();
            await SeedAsync(setup, initial);
        }

        await using var dbA = MakeDb();
        await using var dbB = MakeDb();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string?> Attempt(AppDbContext db, string target)
        {
            await ready.Task;
            try
            {
                var result = await Update(db, initial.ToString(), target);
                Assert.NotNull(result);
                return result!.Status;
            }
            catch (ApplicationStatusConflictException)
            {
                return null;
            }
        }

        var taskA = Attempt(dbA, targetA);
        var taskB = Attempt(dbB, targetB);
        ready.SetResult(true);
        var results = await Task.WhenAll(taskA, taskB);
        var winner = Assert.Single(results.Where(x => x != null));
        Assert.Single(results.Where(x => x == null));

        await using var verify = MakeDb();
        var application = await verify.Applications.AsNoTracking().SingleAsync();
        var history = await verify.ApplicationStatusHistories.AsNoTracking().SingleAsync();
        Assert.Equal(winner, application.Status.ToString());
        Assert.Equal(1L, application.StatusVersion);
        Assert.Equal(initial, history.FromStatus);
        Assert.Equal(application.Status, history.ToStatus);
        Assert.Equal("recruiter", history.ChangedByUserId);
        Assert.Equal("cv-original", application.CvId);
        var notification = await verify.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Equal(NotificationType.APPLICATION_STATUS_CHANGED, notification.Type);
        Assert.Equal(application.CandidateId, notification.RecipientUserId);
        Assert.Equal(Recruitment.Api.Services.Notifications.NotificationEventKeys.ApplicationStatusChanged(application.ApplicationId, 1), notification.EventId);
        using var payload = System.Text.Json.JsonDocument.Parse(notification.PayloadJson);
        Assert.Equal(winner, payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(1L, payload.RootElement.GetProperty("statusVersion").GetInt64());
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentTransitions_OnlyOneSucceeds()
    {
        await VerifyRaceAsync(ApplicationStatus.UNDER_REVIEW, "SHORTLISTED", "REJECTED");
    }

    [ApplyLockSqlServerFact]
    public async Task DuplicateConcurrentReview_OnlyOneHistoryCreated()
    {
        await VerifyRaceAsync(ApplicationStatus.APPLIED, "UNDER_REVIEW", "UNDER_REVIEW");
    }

    [ApplyLockSqlServerFact]
    public async Task HistoryInsertFailure_RollsBackStatusOnSqlServer()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await SeedAsync(db);
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.ApplicationStatusHistories ADD CONSTRAINT CK_QA_RejectHistory CHECK (HistoryId = 'FORBIDDEN');");
        await Assert.ThrowsAsync<DbUpdateException>(() => Update(db, "APPLIED", "UNDER_REVIEW"));

        await using var verify = MakeDb();
        var application = await verify.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(await verify.ApplicationStatusHistories.ToListAsync());
        Assert.Empty(await verify.NotificationEvents.ToListAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task StaleVersionWithCorrectStatus_IsRejectedOnSqlServer()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await SeedAsync(db);
        await Update(db, "APPLIED", "UNDER_REVIEW");
        await Assert.ThrowsAsync<ApplicationStatusConflictException>(() =>
            Update(db, "UNDER_REVIEW", "SHORTLISTED", 0));
        await using var verify = MakeDb();
        var application = await verify.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        Assert.Single(await verify.ApplicationStatusHistories.ToListAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task SequentialTransitions_IncrementVersionOnSqlServer()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await SeedAsync(db);
        await Update(db, "APPLIED", "UNDER_REVIEW", 0);
        await Update(db, "UNDER_REVIEW", "SHORTLISTED", 1);
        await Update(db, "SHORTLISTED", "REJECTED", 2);
        await using var verify = MakeDb();
        var application = await verify.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.REJECTED, application.Status);
        Assert.Equal(3L, application.StatusVersion);
        Assert.Equal(3, await verify.ApplicationStatusHistories.CountAsync());
        var events = await verify.NotificationEvents.AsNoTracking().ToListAsync();
        Assert.Equal(3, events.Count);
        Assert.All(events, row => Assert.Equal(NotificationType.APPLICATION_STATUS_CHANGED, row.Type));
        Assert.All(new long[] { 1, 2, 3 }, version => Assert.Contains(events, row => row.EventId ==
            Recruitment.Api.Services.Notifications.NotificationEventKeys.ApplicationStatusChanged(application.ApplicationId, version)));
    }

    [ApplyLockSqlServerFact]
    public async Task UpgradeFromStatusHistory_PreservesExistingData()
    {
        await using (var before = MakeDb())
        {
            await before.GetService<IMigrator>().MigrateAsync(StatusMigration);
            await SeedAsync(before, ApplicationStatus.UNDER_REVIEW, legacySchema: true);
            before.ApplicationStatusHistories.Add(new ApplicationStatusHistory
            {
                ApplicationId = "app",
                FromStatus = ApplicationStatus.APPLIED,
                ToStatus = ApplicationStatus.UNDER_REVIEW,
                ChangedByUserId = "recruiter",
                ChangedAtUtc = DateTime.UtcNow
            });
            await before.SaveChangesAsync();
        }
        await using var after = MakeDb();
        await after.Database.MigrateAsync();
        Assert.Contains("20261214164559_AddApplicationStatusVersion", await after.Database.GetAppliedMigrationsAsync());
        var application = await after.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal("cv-original", application.CvId);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Single(await after.ApplicationStatusHistories.ToListAsync());
        var result = await Update(after, "UNDER_REVIEW", "SHORTLISTED", 0);
        Assert.NotNull(result);
        Assert.Equal(1L, result!.StatusVersion);
        Assert.Equal(2, await after.ApplicationStatusHistories.CountAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task NotificationInsertFailure_RollsBackStatusAndHistoryOnSqlServer()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await SeedAsync(db);
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.NotificationEvents ADD CONSTRAINT CK_QA_RejectStatusEvent CHECK (EventId = 'FORBIDDEN');");
        await Assert.ThrowsAsync<DbUpdateException>(() => Update(db, "APPLIED", "UNDER_REVIEW"));
        await using var verify = MakeDb();
        var application = await verify.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(ApplicationStatus.APPLIED, application.Status);
        Assert.Equal(0L, application.StatusVersion);
        Assert.Empty(await verify.ApplicationStatusHistories.ToListAsync());
        Assert.Empty(await verify.NotificationEvents.ToListAsync());
    }

    public async Task DisposeAsync()
    {
        if (_connectionString is null || _databaseName is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;
        if (name != _databaseName || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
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
        command.CommandText = $"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        _connectionString = null;
    }
}
