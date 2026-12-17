using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class AdminUserLockHttpQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminHttpLockQA_";
    private const string Item = "/api/favorite-jobs/job";
    private string? connectionString;
    private WebApplicationFactory<FavoriteJobsController>? factory;
    private HttpClient? client;
    private readonly BeforeUserLockGate gate = new();
    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(connectionString!, o => o.CommandTimeout(30)).Options);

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
            await using (var db = MakeDb())
            {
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
            factory = FavoriteHttpQaHost.Create(o => o.UseSqlServer(connectionString!, sql => sql.CommandTimeout(30)).AddInterceptors(gate));
            client = FavoriteHttpQaHost.Start(factory);
            client.Timeout = TimeSpan.FromSeconds(90);
        }
        catch { await DisposeAsync(); throw; }
    }

    private string Token(string id) => FavoriteHttpQaHost.Token(factory!, id);

    private async Task Change(string adminToken, string endpoint, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/users/alice/" + endpoint)
        { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var response = await client!.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [ApplyLockSqlServerFact]
    public Task LockAfterAuthentication_DeniesAdd() => Race("lock", false);
    [ApplyLockSqlServerFact]
    public Task RoleChangeAfterAuthentication_DeniesAdd() => Race("role", false);
    [ApplyLockSqlServerFact]
    public Task LockUnlockAfterAuthentication_DeniesOldAdd() => Race("unlock", false);
    [ApplyLockSqlServerFact]
    public Task PasswordChangeAfterAuthentication_DeniesAdd() => Race("password", false);
    [ApplyLockSqlServerFact]
    public Task LockUnlockAfterAuthentication_DeniesOldDelete() => Race("unlock", true);

    private async Task Race(string scenario, bool remove)
    {
        var old = Token("alice");
        var admin = Token("admin");
        if (remove)
        {
            using var created = await FavoriteHttpQaHost.Send(client!, HttpMethod.Post, Item, old);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        // This hook is reached only after the real JWT middleware/policy and transaction start.
        // It pauses immediately before the SQL User lock so Admin can win the ordering.
        gate.Arm();
        var pending = FavoriteHttpQaHost.Send(client!, remove ? HttpMethod.Delete : HttpMethod.Post, Item, old);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            switch (scenario)
            {
                case "lock":
                    await Change(admin, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
                    break;
                case "role":
                    await Change(admin, "role", new { role = "RECRUITER", companyId = "co", expectedAuthVersion = 0 });
                    break;
                case "unlock":
                    await Change(admin, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
                    await Change(admin, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
                    break;
                case "password":
                    // Isolate credential-stamp invalidation independently of AuthVersion.
                    // This is a test-only direct DB update, not a test of password change endpoint.
                    await using (var db = MakeDb())
                    {
                        var user = await db.Users.SingleAsync(u => u.UserId == "alice");
                        user.PasswordHash = "qa-only-changed-hash";
                        await db.SaveChangesAsync();
                    }
                    break;
                default: throw new InvalidOperationException("Unknown test scenario.");
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            // Drain the request even when an assertion fails, before fixture cleanup.
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using (var response = await pending)
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var verify = MakeDb())
        {
            Assert.Equal(remove ? 1 : 0, await verify.FavoriteJobs.CountAsync(f => f.CandidateId == "alice"));
            var user = await verify.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice");
            Assert.Equal(scenario == "unlock" ? 2L : scenario == "password" ? 0L : 1L, user.AuthVersion);
            Assert.Equal(scenario == "role" ? "RECRUITER" : "CANDIDATE", user.RoleId);
            Assert.Equal(scenario == "lock" ? AccountStatus.LOCKED : AccountStatus.ACTIVE, user.AccountStatus);
        }
        if (scenario == "unlock" || scenario == "password")
        {
            var fresh = Token("alice");
            using var response = await FavoriteHttpQaHost.Send(client!, remove ? HttpMethod.Delete : HttpMethod.Post, Item, fresh);
            Assert.Equal(remove ? HttpStatusCode.NoContent : HttpStatusCode.Created, response.StatusCode);
            await using var verify = MakeDb();
            Assert.Equal(remove ? 0 : 1, await verify.FavoriteJobs.CountAsync(f => f.CandidateId == "alice"));
        }
    }

    private sealed class BeforeUserLockGate : DbCommandInterceptor
    {
        private int armed;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Users] WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Entered.TrySetResult(true);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
            return result;
        }
    }

    public async Task DisposeAsync()
    {
        gate.Release.TrySetResult(true);
        client?.Dispose();
        if (factory is not null) await factory.DisposeAsync();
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