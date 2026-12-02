using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using System.Data.Common;
using Xunit;

namespace Recruitment.Api.Tests;

public sealed class ApplyLockSqlServerFactAttribute : FactAttribute
{
    public ApplyLockSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[CollectionDefinition("Apply lock SQL Server QA", DisableParallelization = true)]
public sealed class ApplyLockSqlServerCollection { }

[Collection("Apply lock SQL Server QA")]
public sealed class ApplyJobSqlServerLockTests : IAsyncLifetime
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
        builder.InitialCatalog = "Recruitment_ApplyLockQA_" + Guid.NewGuid().ToString("N");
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
                NewUser("candidate-b", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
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
        const string prefix = "Recruitment_ApplyLockQA_";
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

    [ApplyLockSqlServerFact]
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
        var row = Assert.Single(await verify.JobApplications.AsNoTracking().ToListAsync());
        Assert.Equal("candidate-a", row.CandidateId);
        Assert.Equal("cv-a", row.CvId);
        // A different Candidate has never applied and must be rejected specifically for CLOSED.
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() =>
            new JobApplicationService(verify).ApplyAsync("candidate-b", "job-open", "cv-b"));
        Assert.Equal(1, await verify.JobApplications.CountAsync());
    }

    [ApplyLockSqlServerFact]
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
        Assert.Empty(await verify.JobApplications.ToListAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentDuplicateApply_OnlyOneApplicationPersists()
    {
        await using var first = MakeDb();
        await using var second = MakeDb();
        var results = await Task.WhenAll(TryApplyAsync(first, "candidate-a", "cv-a"),
            TryApplyAsync(second, "candidate-a", "cv-a")).WaitAsync(Timeout);
        Assert.Equal(1, results.Count(x => x == "APPLIED"));
        Assert.Equal(1, results.Count(x => x == "DUPLICATE"));
        await using var verify = MakeDb();
        Assert.Single(await verify.JobApplications.ToListAsync());
    }

    // Simulate the conditional SQL UPDATE used by the separate Close Job service.
    // This verifies the lock contract without bringing another PR's service into this branch.
    private static Task<int> CloseRowAsync(AppDbContext db) => db.Jobs
        .Where(j => j.JobId == "job-open" && j.RecruiterId == "recruiter" &&
            j.Status == JobStatus.OPEN && j.DeletedAtUtc == null)
        .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.CLOSED));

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
}