using System.Net.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Favorites;
using System.Data.Common;
using Xunit;

namespace Recruitment.Api.Tests;

public sealed class FavoriteSqlServerFactAttribute : FactAttribute
{
    public FavoriteSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[CollectionDefinition("Favorite SQL Server QA", DisableParallelization = true)]
public sealed class FavoriteSqlServerQaCollection { }

[Collection("Favorite SQL Server QA")]
public sealed class FavoriteSqlServerConcurrencyTests : IAsyncLifetime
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
        builder.InitialCatalog = "Recruitment_FavoriteQA_" + Guid.NewGuid().ToString("N");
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

    public async Task DisposeAsync()
    {
        if (_connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;
        const string prefix = "Recruitment_FavoriteQA_";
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

    [FavoriteSqlServerFact]
    public async Task ConcurrentAdd_OneCreatedOneExisting_OneRow()
    {
        await using var first = MakeDb();
        await using var second = MakeDb();
        var results = await Task.WhenAll(
            new FavoriteJobService(first).AddAsync("candidate-a", "job-open"),
            new FavoriteJobService(second).AddAsync("candidate-a", "job-open"));
        Assert.Single(results.Where(r => r.Created));
        Assert.Single(results.Where(r => !r.Created));
        await using var verify = MakeDb();
        Assert.Single(await verify.FavoriteJobs.ToListAsync());
    }

    [FavoriteSqlServerFact]
    public async Task AddFirst_ConcurrentRemove_WaitsThenRemoves()
    {
        var gate = new SaveGate();
        var probe = new CommandProbe("UPDLOCK");
        await using var addDb = MakeDb(gate);
        await using var removeDb = MakeDb(probe);
        var add = new FavoriteJobService(addDb).AddAsync("candidate-a", "job-open");
        Task? remove = null;
        try
        {
            await gate.Entered.Task.WaitAsync(Timeout);
            remove = new FavoriteJobService(removeDb).RemoveAsync("candidate-a", "job-open");
            await probe.Entered.Task.WaitAsync(Timeout);
            Assert.NotSame(remove, await Task.WhenAny(remove, Task.Delay(500)));
            gate.Release.TrySetResult(true);
            Assert.True((await add.WaitAsync(Timeout)).Created);
            await remove.WaitAsync(Timeout);
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (remove is not null) await Task.WhenAll(add, remove);
            else await add;
        }
        await using var verify = MakeDb();
        Assert.Empty(await verify.FavoriteJobs.ToListAsync());
    }

    [FavoriteSqlServerFact]
    public async Task RemoveFirst_ConcurrentAdd_CreatesOneNewRow()
    {
        await using (var seed = MakeDb())
            await new FavoriteJobService(seed).AddAsync("candidate-a", "job-open");
        // Hold the job lock in a separate transaction and delete the old favorite.
        await using var removeDb = MakeDb();
        await using var tx = await removeDb.Database.BeginTransactionAsync();
        var jobId = "job-open";
        await removeDb.Jobs.FromSqlInterpolated(
            $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
            .AsNoTracking().SingleAsync();
        await removeDb.FavoriteJobs.Where(f => f.CandidateId == "candidate-a" && f.JobId == "job-open")
            .ExecuteDeleteAsync();
        var probe = new CommandProbe("UPDLOCK");
        await using var addDb = MakeDb(probe);
        var add = new FavoriteJobService(addDb).AddAsync("candidate-a", "job-open");
        try
        {
            await probe.Entered.Task.WaitAsync(Timeout);
            Assert.NotSame(add, await Task.WhenAny(add, Task.Delay(500)));
        }
        finally
        {
            await tx.CommitAsync();
            await add;
        }
        Assert.True((await add.WaitAsync(Timeout)).Created);
        await using var verify = MakeDb();
        Assert.Single(await verify.FavoriteJobs.ToListAsync());
    }

    [FavoriteSqlServerFact]
    public async Task ConcurrentAddHttp_Returns201And200_ExactlyOneRow()
    {
        await using var factory = FavoriteHttpQaHost.Create(o => o.UseSqlServer(_connectionString!));
        using var client = FavoriteHttpQaHost.Start(factory);
        var token = FavoriteHttpQaHost.Token(factory, "candidate-a");
        const string path = "/api/favorite-jobs/job-open";
        var responses = await Task.WhenAll(
            FavoriteHttpQaHost.Send(client, HttpMethod.Post, path, token),
            FavoriteHttpQaHost.Send(client, HttpMethod.Post, path, token));
        try
        {
            Assert.Single(responses.Where(r => r.StatusCode == System.Net.HttpStatusCode.Created));
            Assert.Single(responses.Where(r => r.StatusCode == System.Net.HttpStatusCode.OK));
            await using var verify = MakeDb();
            var favorite = Assert.Single(await verify.FavoriteJobs.ToListAsync());
            Assert.Equal("candidate-a", favorite.CandidateId);
            Assert.Equal("job-open", favorite.JobId);
        }
        finally { foreach (var response in responses) response.Dispose(); }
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