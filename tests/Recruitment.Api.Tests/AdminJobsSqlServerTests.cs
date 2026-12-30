using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using System.Data.Common;
using Xunit;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Services.Jobs;

namespace Recruitment.Api.Tests;

public sealed class AdminJobsSqlServerFactAttribute : FactAttribute
{
    public AdminJobsSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[CollectionDefinition("Admin jobs SQL Server QA", DisableParallelization = true)]
public sealed class AdminJobsSqlServerCollection { }

[Collection("Admin jobs SQL Server QA")]
public sealed class AdminJobsSqlServerTests : IAsyncLifetime
{
    private string? _connectionString;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString!, o => o.CommandTimeout(30))
            .AddInterceptors(interceptors).Options);

    public async Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")!;
        var builder = new SqlConnectionStringBuilder(input);
        var server = builder.DataSource;
        if (server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        if (!server.Equals(@"(localdb)\RecruitlySCRUM219", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@"localhost\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQLEXPRESS or RecruitlySCRUM219 LocalDB is allowed.");
        builder.InitialCatalog = "Recruitment_AdminJobsQA_" + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        try
        {
            await using var db = MakeDb();
            await db.Database.EnsureCreatedAsync();
            db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
            db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
            db.Users.AddRange(NewUser("candidate-a", "CANDIDATE"),
                NewUser("candidate-b", "CANDIDATE"), NewUser("recruiter", "RECRUITER"), NewUser("admin-a", "ADMIN"), NewUser("admin-b", "ADMIN"));
            db.Jobs.Add(new Job
            {
                JobId = "job-open", Title = "QA Job", Description = "description",
                Requirements = "requirements", Location = "Quy Nhon", Experience = "1 year",
                NumberOfPositions = 2, JobType = JobType.FULL_TIME,
                Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
                CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
            });
            db.CandidateCvs.AddRange(NewCv("cv-a", "candidate-a"), NewCv("cv-b", "candidate-b"));
            await db.SaveChangesAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, RoleId = role, Email = id + "@example.test",
        FullName = id, CompanyId = role == "RECRUITER" ? "co" : null,
        AccountStatus = AccountStatus.ACTIVE
    };

    private static CandidateCv NewCv(string id, string userId) => new()
    {
        CvId = id, UserId = userId, OriginalFileName = id + ".pdf",
        StorageKey = Guid.NewGuid().ToString("N") + ".pdf",
        ContentType = "application/pdf", FileSizeBytes = 100
    };

    public async Task DisposeAsync()
    {
        if (_connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;
        const string prefix = "Recruitment_AdminJobsQA_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");

        // Only this test's unique database is eligible for cleanup.
        // All test DbContexts have been disposed before xUnit calls this method.
        builder.InitialCatalog = "master";
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        await using var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 90;
            command.CommandText = $@"IF DB_ID(@name) IS NOT NULL
BEGIN
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END";
            command.Parameters.AddWithValue("@name", name);
            await command.ExecuteNonQueryAsync();
            _connectionString = null;
        }
        catch (SqlException ex)
        {
            // Never silently ignore failed cleanup or sweep other databases.
            throw new InvalidOperationException($"QA cleanup failed for {name}; SQL error {ex.Number}.", ex);
        }
    }

    [AdminJobsSqlServerFact]
    public async Task ApplyFirst_CloseWaits_ApplicationIsPreserved()
    {
        var gate = new SaveGate();
        var probe = new CommandProbe("UPDATE");
        await using var applyDb = MakeDb(gate);
        await using var closeDb = MakeDb(probe);
        var apply = new JobApplicationService(applyDb)
            .ApplyAsync("candidate-a", "job-open", "cv-a");
        Task? close = null;
        try
        {
            // Apply has already read OPEN and holds the transaction lock, but has not inserted.
            await gate.Entered.Task.WaitAsync(Timeout);
            var closing = CloseRowAsync(closeDb);
            close = closing;
            await probe.Entered.Task.WaitAsync(Timeout);
            Assert.NotSame(closing, await Task.WhenAny(closing, Task.Delay(750)));
            gate.Release.TrySetResult(true);
            var applied = await apply.WaitAsync(Timeout);
            var closed = await closing.WaitAsync(Timeout);
            Assert.Equal("APPLIED", applied.Status);
            Assert.Equal(1, closed);
        }
        finally
        {
            gate.Release.TrySetResult(true);
            // Drain both operations before disposing their DbContexts.
            if (close is not null) await Task.WhenAll(apply, close);
            else await apply;
        }
        await using var verify = MakeDb();
        Assert.Equal(JobStatus.CLOSED, (await verify.Jobs.SingleAsync()).Status);
        var row = Assert.Single(await verify.Applications.AsNoTracking().ToListAsync());
        Assert.Equal("candidate-a", row.CandidateId);
        Assert.Equal("cv-a", row.CvId);
        // A different Candidate has never applied and must be rejected specifically for CLOSED.
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() =>
            new JobApplicationService(verify).ApplyAsync("candidate-b", "job-open", "cv-b"));
        Assert.Equal(1, await verify.Applications.CountAsync());
    }

    [AdminJobsSqlServerFact]
    public async Task CloseFirst_ApplyWaits_ThenRejectsWithoutInsert()
    {
        var probe = new CommandProbe("UPDLOCK");
        await using var closeDb = MakeDb();
        await using var applyDb = MakeDb(probe);
        await using var tx = await closeDb.Database.BeginTransactionAsync();
        var closed = await CloseRowAsync(closeDb);
        Assert.Equal(1, closed);
        // Close's UPDATE is executed but deliberately not committed yet.
        var apply = TryApplyAsync(applyDb, "candidate-a", "cv-a");
        try
        {
            await probe.Entered.Task.WaitAsync(Timeout);
            Assert.NotSame(apply, await Task.WhenAny(apply, Task.Delay(750)));
        }
        finally
        {
            await tx.CommitAsync();
            await apply;
        }
        Assert.Equal("UNAVAILABLE", await apply);
        await using var verify = MakeDb();
        Assert.Equal(JobStatus.CLOSED, (await verify.Jobs.SingleAsync()).Status);
        Assert.Empty(await verify.Applications.ToListAsync());
    }

    [AdminJobsSqlServerFact]
    public async Task ConcurrentDuplicateApply_OnlyOneApplicationPersists()
    {
        await using var first = MakeDb();
        await using var second = MakeDb();
        var results = await Task.WhenAll(TryApplyAsync(first, "candidate-a", "cv-a"),
            TryApplyAsync(second, "candidate-a", "cv-a")).WaitAsync(Timeout);
        Assert.Equal(1, results.Count(x => x == "APPLIED"));
        Assert.Equal(1, results.Count(x => x == "DUPLICATE"));
        await using var verify = MakeDb();
        Assert.Single(await verify.Applications.ToListAsync());
    }

    // Call the actual SCRUM-20 Admin service using the same intercepted context.
    private static async Task<int> CloseRowAsync(AppDbContext db)
    {
        var result = await new AdminJobService(db)
            .CloseJobAsync("admin-a", "job-open", new AdminCloseJobRequest { ExpectedStatus = "OPEN" });
        Assert.NotNull(result);
        Assert.Equal("CLOSED", result.Status);
        Assert.False(result.AlreadyClosed);
        return 1;
    }

    private static async Task<string> TryApplyAsync(AppDbContext db, string candidate, string cv)
    {
        try { await new JobApplicationService(db).ApplyAsync(candidate, "job-open", cv); return "APPLIED"; }
        catch (ApplicationAlreadyExistsException) { return "DUPLICATE"; }
        catch (ApplicationJobUnavailableException) { return "UNAVAILABLE"; }
    }

    private sealed class SaveGate : SaveChangesInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(Timeout, cancellationToken);
            return result;
        }
    }

    private sealed class CommandProbe(string marker) : DbCommandInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private void Observe(DbCommand command)
        {
            if (command.CommandText.Contains(marker, StringComparison.OrdinalIgnoreCase))
                Entered.TrySetResult(true);
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Observe(command); return ValueTask.FromResult(result); }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Observe(command); return ValueTask.FromResult(result); }
    }

    // =============================================
    // SCRUM-20 ADMIN JOB MANAGEMENT
    // UPDATE JOB AND CLOSE JOB CONCURRENCY TESTS
    // =============================================

    private async Task<Application> SeedUpdateCloseDataAsync()
    {
        await using var db = MakeDb();

        db.Skills.AddRange(
            new Skill
            {
                SkillId = "skill-old",
                Name = "Java"
            },
            new Skill
            {
                SkillId = "skill-new",
                Name = "CSharp"
            }
        );

        db.JobSkills.Add(new JobSkill
        {
            JobId = "job-open",
            SkillId = "skill-old"
        });

        await db.SaveChangesAsync();

        // Use the real Apply Job service to create
        // an existing submitted application.
        await new JobApplicationService(db)
            .ApplyAsync(
                "candidate-a",
                "job-open",
                "cv-a"
            );

        return await db.Applications
            .AsNoTracking()
            .SingleAsync();
    }

    private static UpdateJobRequest CreateUpdateRequest()
    {
        return new UpdateJobRequest
        {
            Title = "Updated QA Job",
            Description = "Updated description",
            Requirements = "Updated requirements",
            Location = "Da Nang",
            Experience = "3 years",
            NumberOfPositions = 5,
            JobType = JobType.FULL_TIME,
            SalaryMin = 1000,
            SalaryMax = 3000,
            Deadline = DateTime.UtcNow.AddDays(30),
            CategoryId = "cat",
            SkillIds = new List<string>
            {
                "skill-new"
            }
        };
    }

    private static async Task AssertApplicationPreservedAsync(
        AppDbContext db,
        Application original)
    {
        var application = Assert.Single(
            await db.Applications
                .AsNoTracking()
                .ToListAsync()
        );

        Assert.Equal(
            original.ApplicationId,
            application.ApplicationId
        );

        Assert.Equal(
            original.CandidateId,
            application.CandidateId
        );

        Assert.Equal(
            original.JobId,
            application.JobId
        );

        Assert.Equal(
            original.CvId,
            application.CvId
        );

        Assert.Equal(
            original.Status,
            application.Status
        );

        Assert.Equal(
            original.AppliedAtUtc,
            application.AppliedAtUtc
        );
    }

    private static async Task AssertCloseIdempotencyAsync(
        AppDbContext db)
    {
        var response = await new AdminJobService(db)
            .CloseJobAsync("admin-b", "job-open",
                new AdminCloseJobRequest { ExpectedStatus = "OPEN" });

        Assert.NotNull(response);

        Assert.Equal(
            "CLOSED",
            response.Status
        );

        Assert.True(response.AlreadyClosed);
    }

    // TEST 1:
    // Update wins the lock.
    // Close must wait until Update commits.
    // Job and JobSkills are updated correctly.
    // Existing Application remains unchanged.

    [AdminJobsSqlServerFact]
    public async Task UpdateFirst_CloseWaits_ChangesAndApplicationArePreserved()
    {
        var originalApplication =
            await SeedUpdateCloseDataAsync();

        var request = CreateUpdateRequest();

        var gate = new SaveGate();

        var closeProbe = new CommandProbe("UPDATE");

        await using var updateDb = MakeDb(gate);

        await using var closeDb = MakeDb(closeProbe);

        var updateService = new JobService(updateDb);

        var updateTask = updateService.UpdateJobAsync(
            "job-open",
            request,
            "recruiter"
        );

        Task<int>? closeTask = null;

        try
        {
            // Update has acquired the Job lock
            // and reached SaveChangesAsync.
            await gate.Entered.Task.WaitAsync(Timeout);

            // Start Close while Update is paused.
            closeTask = CloseRowAsync(closeDb);

            // Wait until Close reaches its conditional UPDATE.
            await closeProbe.Entered.Task.WaitAsync(Timeout);

            // Close must not finish while Update holds the lock.
            Assert.NotSame(
                closeTask,
                await Task.WhenAny(
                    closeTask,
                    Task.Delay(750)
                )
            );

            // Allow Update to save Job and JobSkills.
            gate.Release.TrySetResult(true);

            var updated = await updateTask.WaitAsync(Timeout);

            var closed = await closeTask.WaitAsync(Timeout);

            Assert.Equal(
                "Updated QA Job",
                updated.Title
            );

            Assert.Equal(
                "OPEN",
                updated.Status
            );

            Assert.Equal(1, closed);
        }
        finally
        {
            gate.Release.TrySetResult(true);

            // Drain operations before disposing DbContexts.
            if (closeTask is not null)
            {
                await Task.WhenAll(
                    updateTask,
                    closeTask
                );
            }
            else
            {
                await updateTask;
            }
        }

        // Verify final persisted data using a fresh context.
        await using var verify = MakeDb();

        var job = await verify.Jobs
            .AsNoTracking()
            .SingleAsync(j => j.JobId == "job-open");

        Assert.Equal(
            JobStatus.CLOSED,
            job.Status
        );

        Assert.Equal(request.Title, job.Title);

        Assert.Equal(
            request.Description,
            job.Description
        );

        Assert.Equal(
            request.Requirements,
            job.Requirements
        );

        Assert.Equal(
            request.Location,
            job.Location
        );

        Assert.Equal(
            request.Experience,
            job.Experience
        );

        Assert.Equal(
            request.NumberOfPositions,
            job.NumberOfPositions
        );

        Assert.Equal(
            request.SalaryMin,
            job.SalaryMin
        );

        Assert.Equal(
            request.SalaryMax,
            job.SalaryMax
        );

        Assert.Equal(
            request.Deadline,
            job.Deadline
        );

        Assert.Equal(
            "recruiter",
            job.RecruiterId
        );

        Assert.Equal(
            "co",
            job.CompanyId
        );

        var skillIds = await verify.JobSkills
            .AsNoTracking()
            .Where(js => js.JobId == "job-open")
            .Select(js => js.SkillId)
            .ToListAsync();

        Assert.Equal(
            "skill-new",
            Assert.Single(skillIds)
        );

        await AssertApplicationPreservedAsync(
            verify,
            originalApplication
        );

        await AssertCloseIdempotencyAsync(verify);
    }

    // TEST 2:
    // Close wins the lock.
    // Update must wait and reject the CLOSED Job.
    // Neither Job data nor JobSkills may change.
    // Existing Application remains unchanged.

    [AdminJobsSqlServerFact]
    public async Task CloseFirst_UpdateWaits_ThenRejectsWithoutChangingData()
    {
        var originalApplication =
            await SeedUpdateCloseDataAsync();

        var request = CreateUpdateRequest();

        Dictionary<string, object?> originalJobValues;

        await using (var snapshotDb = MakeDb())
        {
            var originalJob = await snapshotDb.Jobs
                .SingleAsync(j => j.JobId == "job-open");

            // Capture all mapped Job properties.
            var values = snapshotDb
                .Entry(originalJob)
                .CurrentValues;

            originalJobValues = values.Properties
                .Where(p => p.Name != nameof(Job.Status))
                .ToDictionary(
                    p => p.Name,
                    p => values[p.Name]
                );
        }

        var updateProbe = new CommandProbe("UPDLOCK");

        await using var closeDb = MakeDb();

        await using var updateDb = MakeDb(updateProbe);

        await using var transaction =
            await closeDb.Database.BeginTransactionAsync();

        // Close updates the row but deliberately
        // keeps the transaction uncommitted.
        var closed = await CloseRowAsync(closeDb);

        Assert.Equal(1, closed);

        var updateService = new JobService(updateDb);

        var updateTask = Record.ExceptionAsync(async () =>
        {
            await updateService.UpdateJobAsync(
                "job-open",
                request,
                "recruiter"
            );
        });

        try
        {
            // Confirm Update reaches the SQL Server locking query.
            await updateProbe.Entered.Task.WaitAsync(Timeout);

            // Update must wait for the Close transaction.
            Assert.NotSame(
                updateTask,
                await Task.WhenAny(
                    updateTask,
                    Task.Delay(750)
                )
            );
        }
        finally
        {
            // Release the Close transaction and drain Update.
            await transaction.CommitAsync();

            await updateTask.WaitAsync(Timeout);
        }

        var exception = await updateTask;

        var conflict = Assert.IsType<InvalidOperationException>(
            exception
        );

        Assert.Contains(
            "Job đã đóng",
            conflict.Message
        );

        // Verify the persisted Job using a fresh DbContext.
        await using var verify = MakeDb();

        var job = await verify.Jobs
            .SingleAsync(j => j.JobId == "job-open");

        Assert.Equal(
            JobStatus.CLOSED,
            job.Status
        );

        var currentValues = verify
            .Entry(job)
            .CurrentValues;

        // Every mapped Job property except Status
        // must remain unchanged.
        foreach (var original in originalJobValues)
        {
            Assert.Equal(
                original.Value,
                currentValues[original.Key]
            );
        }

        // Original JobSkills must remain unchanged.
        var skillIds = await verify.JobSkills
            .AsNoTracking()
            .Where(js => js.JobId == "job-open")
            .Select(js => js.SkillId)
            .ToListAsync();

        Assert.Equal(
            "skill-old",
            Assert.Single(skillIds)
        );

        Assert.DoesNotContain(
            "skill-new",
            skillIds
        );

        await AssertApplicationPreservedAsync(
            verify,
            originalApplication
        );

        await AssertCloseIdempotencyAsync(verify);
    }


    [AdminJobsSqlServerFact]
    public async Task ConcurrentAdmins_OnlyOneCloseUpdatesJob()
    {
        await using var firstDb = MakeDb();
        await using var secondDb = MakeDb();
        var first = new AdminJobService(firstDb).CloseJobAsync(
            "admin-a", "job-open", new AdminCloseJobRequest { ExpectedStatus = "OPEN" });
        var second = new AdminJobService(secondDb).CloseJobAsync(
            "admin-b", "job-open", new AdminCloseJobRequest { ExpectedStatus = "OPEN" });
        var results = await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.All(results, result => Assert.NotNull(result));
        Assert.Single(results.Where(r => r!.AlreadyClosed == false));
        Assert.Single(results.Where(r => r!.AlreadyClosed == true));
        Assert.All(results, result => Assert.Equal("CLOSED", result!.Status));
        await using var verify = MakeDb();
        Assert.Equal(JobStatus.CLOSED, await verify.Jobs.Select(j => j.Status).SingleAsync());
    }


    [AdminJobsSqlServerFact]
    public async Task AdminClose_PreservesApplicationAndCv()
    {
        var original = await SeedUpdateCloseDataAsync();
        Dictionary<string, object?> cvSnapshot;
        await using (var before = MakeDb())
        {
            var cv = await before.CandidateCvs.SingleAsync(x => x.CvId == "cv-a");
            var values = before.Entry(cv).CurrentValues;
            cvSnapshot = values.Properties.ToDictionary(p => p.Name, p => values[p.Name]);
        }
        await using (var closeDb = MakeDb())
        {
            Assert.Equal(1, await CloseRowAsync(closeDb));
        }
        await using var verify = MakeDb();
        await AssertApplicationPreservedAsync(verify, original);
        var savedCv = await verify.CandidateCvs.SingleAsync(x => x.CvId == "cv-a");
        var current = verify.Entry(savedCv).CurrentValues;
        foreach (var property in cvSnapshot)
            Assert.Equal(property.Value, current[property.Key]);
        Assert.Equal(2, await verify.CandidateCvs.CountAsync());
        Assert.Equal(JobStatus.CLOSED, await verify.Jobs.Select(j => j.Status).SingleAsync());
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() =>
            new JobApplicationService(verify).ApplyAsync("candidate-b", "job-open", "cv-b"));
        Assert.Equal(1, await verify.Applications.CountAsync());
    }


    [AdminJobsSqlServerFact]
    public async Task AdminClose_StaleStatusDoesNotOverwrite()
    {
        await using var db = MakeDb();
        await db.Jobs.Where(j => j.JobId == "job-open")
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.PAUSED));
        var service = new AdminJobService(db);
        await Assert.ThrowsAsync<AdminJobConflictException>(() =>
            service.CloseJobAsync("admin-a", "job-open",
                new AdminCloseJobRequest { ExpectedStatus = "OPEN" }));
        await using var verify = MakeDb();
        Assert.Equal(JobStatus.PAUSED, await verify.Jobs.Select(j => j.Status).SingleAsync());
    }

    [AdminJobsSqlServerFact]
    public async Task AdminClose_PausedJobPersistsClosed()
    {
        await using var db = MakeDb();
        await db.Jobs.Where(j => j.JobId == "job-open")
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.PAUSED));
        var result = await new AdminJobService(db).CloseJobAsync(
            "admin-a", "job-open", new AdminCloseJobRequest { ExpectedStatus = "PAUSED" });
        Assert.NotNull(result);
        Assert.False(result.AlreadyClosed);
        Assert.Equal("CLOSED", result.Status);
        await using var verify = MakeDb();
        Assert.Equal(JobStatus.CLOSED, await verify.Jobs.Select(j => j.Status).SingleAsync());
    }

}