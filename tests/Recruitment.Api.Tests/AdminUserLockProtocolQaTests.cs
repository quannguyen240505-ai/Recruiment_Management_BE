using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Admin;
using Recruitment.Api.Services.Favorites;

namespace Recruitment.Api.Tests;

// QA-only acceptance of the narrow SQL Server Admin/Favorite lock protocol.
[Collection("Apply lock SQL Server QA")]
public sealed class AdminUserLockProtocolQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminUserLockQA_";
    private string? connectionString;
    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString!, o => o.CommandTimeout(30))
            .AddInterceptors(interceptors).Options);

    public async Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("SQL Server QA required.");
        var builder = new SqlConnectionStringBuilder(input);
        var server = builder.DataSource;
        if (server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        if (!server.Equals(@"(localdb)\RecruitlySCRUM219", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@"localhost\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQLEXPRESS or RecruitlySCRUM219 LocalDB is allowed.");
        builder.InitialCatalog = Prefix + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        connectionString = builder.ConnectionString;
        try
        {
            await using var db = MakeDb();
            await db.Database.EnsureCreatedAsync();
            db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
            db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
            db.Users.AddRange(AdminUserStatusHttpTests.NewUser("admin", "ADMIN"),
                AdminUserStatusHttpTests.NewUser("alice", "CANDIDATE"),
                AdminUserStatusHttpTests.NewUser("recruiter", "RECRUITER"));
            db.Jobs.Add(new Job
            {
                JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
                Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
                NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
                Deadline = DateTime.UtcNow.AddDays(7)
            });
            await db.SaveChangesAsync();
        }
        catch { await DisposeAsync(); throw; }
    }

    [ApplyLockSqlServerFact]
    public Task RoleFirst_DeniesFavorite() => Race(adminFirst: true, roleChange: true);

    [ApplyLockSqlServerFact]
    public Task FavoriteFirst_BlocksRoleChange() => Race(adminFirst: false, roleChange: true);

    [ApplyLockSqlServerFact]
    public Task LockFirst_DeniesFavorite() => Race(adminFirst: true, roleChange: false);

    [ApplyLockSqlServerFact]
    public Task FavoriteFirst_CommitsBeforeLock() => Race(adminFirst: false, roleChange: false);

    [ApplyLockSqlServerFact]
    public async Task LockUnlock_RejectsOldExpectedVersionEvenWhenActiveAgain()
    {
        await using (var db = MakeDb())
            Assert.NotNull(await new AdminUserService(db, TimeProvider.System)
                .ChangeStatusAsync("admin", "alice", new("LOCKED", 0)));
        await using (var db = MakeDb())
            Assert.NotNull(await new AdminUserService(db, TimeProvider.System)
                .ChangeStatusAsync("admin", "alice", new("ACTIVE", 1)));
        await using (var db = MakeDb())
            await Assert.ThrowsAsync<FavoriteAccessException>(() => new FavoriteJobService(db, 0).AddAsync("alice", "job"));
        await using (var db = MakeDb())
            await new FavoriteJobService(db, 2).AddAsync("alice", "job");
        await using var verify = MakeDb();
        Assert.Single(await verify.FavoriteJobs.AsNoTracking().ToListAsync());
        Assert.Equal(2L, (await verify.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice")).AuthVersion);
    }

    private async Task Race(bool adminFirst, bool roleChange)
    {
        var save = new SaveGate();
        var attempt = new UserLockAttempt();
        await using var first = MakeDb(save);
        await using var second = MakeDb(attempt);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        async Task<bool> Admin(AppDbContext db)
        {
            try
            {
                var service = new AdminUserService(db, TimeProvider.System);
                if (roleChange) Assert.NotNull(await service.ChangeRoleAsync("admin", "alice", new("RECRUITER", "co", 0), cts.Token));
                else Assert.NotNull(await service.ChangeStatusAsync("admin", "alice", new("LOCKED", 0), cts.Token));
                return true;
            }
            catch (AdminUserConflictException) { return false; }
        }
        async Task<bool> Favorite(AppDbContext db)
        {
            try { await new FavoriteJobService(db, 0).AddAsync("alice", "job", cts.Token); return true; }
            catch (FavoriteAccessException) { return false; }
        }
        var one = adminFirst ? Admin(first) : Favorite(first);
        Task<bool>? two = null;
        bool secondResult = false;
        try
        {
            // First writer has acquired User and paused before persistence.
            await save.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            two = adminFirst ? Favorite(second) : Admin(second);
            await attempt.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.False(two.IsCompleted);
            save.Release.TrySetResult(true);
            Assert.True(await one.WaitAsync(cts.Token));
            secondResult = await two.WaitAsync(cts.Token);
        }
        finally
        {
            save.Release.TrySetResult(true);
            await one;
            if (two is not null) await two;
        }
        Assert.Equal(!adminFirst && !roleChange, secondResult);
        await using var verify = MakeDb();
        var user = await verify.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice");
        Assert.Equal(!adminFirst, await verify.FavoriteJobs.AnyAsync(f => f.CandidateId == "alice" && f.JobId == "job"));
        Assert.Equal(roleChange && adminFirst ? "RECRUITER" : "CANDIDATE", user.RoleId);
        Assert.Equal(roleChange ? AccountStatus.ACTIVE : AccountStatus.LOCKED, user.AccountStatus);
        Assert.Equal(roleChange && !adminFirst ? 0L : 1L, user.AuthVersion);
    }

    private sealed class UserLockAttempt : DbCommandInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Users] WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase))
                Entered.TrySetResult(true);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    private sealed class SaveGate : SaveChangesInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    public async Task DisposeAsync()
    {
        if (connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(connectionString);
        var name = builder.InitialCatalog;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing non-QA cleanup.");
        builder.InitialCatalog = "master";
        builder.Pooling = false;
        builder.Enlist = false;
        await using var conn = new SqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandTimeout = 90;
        command.CommandText = $"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        connectionString = null;
    }
}