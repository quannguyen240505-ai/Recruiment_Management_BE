using System.Data.Common;
using System.Net;
using Recruitment.Api.Services.Auth;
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

public sealed class JobMutationSqlServerTheoryAttribute : TheoryAttribute
{
    public JobMutationSqlServerTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[Collection("Apply lock SQL Server QA")]
public sealed class AdminJobLockHttpQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminJobLockQA_";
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
                    AdminUserStatusHttpTests.NewUser("alice", "RECRUITER"),
                    AdminUserStatusHttpTests.NewUser("recruiter", "RECRUITER"));
                db.Jobs.Add(new Job
                {
                    JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
                    Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
                    NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
                    Deadline = DateTime.UtcNow.AddDays(7)
                });
                db.Skills.AddRange(new Skill { SkillId = "angular", Name = "Angular" }, new Skill { SkillId = "java", Name = "Java" });
                db.JobSkills.Add(new JobSkill { JobId = "job", SkillId = "java" });
                await db.SaveChangesAsync();
            }
            factory = FavoriteHttpQaHost.Create(o => o.UseSqlServer(connectionString!, sql => sql.CommandTimeout(30)).AddInterceptors(gate));
            client = FavoriteHttpQaHost.Start(factory);
            client.Timeout = TimeSpan.FromSeconds(90);
        }
        catch { await DisposeAsync(); throw; }
    }

    private string Token(string id) => FavoriteHttpQaHost.Token(factory!, id);

    private async Task Change(string adminToken, string actor, string endpoint, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/users/" + actor + "/" + endpoint)
        { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var response = await client!.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static object Payload() => new
    {
        title = "Updated QA Job", description = "QA job description with valid content", requirements = "QA requirements with valid content",
        location = "Quy Nhon", experience = "1 year", numberOfPositions = 2,
        jobType = "FULL_TIME", deadline = DateTime.UtcNow.AddDays(10), categoryId = "cat",
        skillIds = new[] { "angular" }, salaryMin = 1000, salaryMax = 2000
    };

    private async Task<HttpResponseMessage> Send(string token, string operation)
    {
        var (method, path) = operation switch
        {
            "create" => (HttpMethod.Post, "/api/jobs"),
            "update" => (HttpMethod.Put, "/api/recruiter/jobs/job"),
            "close" => (HttpMethod.Patch, "/api/recruiter/jobs/job/close"),
            _ => throw new InvalidOperationException("Unknown operation.")
        };
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (operation != "close") request.Content = JsonContent.Create(Payload());
        return await client!.SendAsync(request);
    }

    [JobMutationSqlServerTheory]
    [InlineData("create", "lock")]
    [InlineData("create", "unlock")]
    [InlineData("create", "password")]
    [InlineData("create", "role")]
    [InlineData("update", "lock")]
    [InlineData("update", "unlock")]
    [InlineData("update", "password")]
    [InlineData("close", "lock")]
    [InlineData("close", "unlock")]
    [InlineData("close", "password")]
    public async Task StaleJobMutation_DeniedWithoutChanges(string operation, string scenario)
    {
        var actor = operation == "create" ? "alice" : "recruiter";
        var old = Token(actor);
        var admin = Token("admin");
        gate.Arm();
        var pending = Send(old, operation);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            if (scenario == "role")
                await Change(admin, actor, "role", new { role = "CANDIDATE", expectedAuthVersion = 0 });
            else if (scenario == "password")
            {
                await using var db = MakeDb();
                var user = await db.Users.SingleAsync(u => u.UserId == actor);
                user.PasswordHash = "qa-only-changed-hash";
                await db.SaveChangesAsync();
            }
            else
            {
                await Change(admin, actor, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
                if (scenario == "unlock") await Change(admin, actor, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using (var response = await pending) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var verify = MakeDb())
        {
            var job = Assert.Single(await verify.Jobs.AsNoTracking().ToListAsync());
            Assert.Equal("job", job.JobId);
            Assert.Equal("QA", job.Title);
            Assert.Equal(JobStatus.OPEN, job.Status);
            Assert.Equal("recruiter", job.RecruiterId);
            Assert.Equal("java", (await verify.JobSkills.AsNoTracking().SingleAsync()).SkillId);
            Assert.Empty(await verify.Applications.ToListAsync());
        }
        if (scenario == "role") return;
        if (scenario == "lock") await Change(admin, actor, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
        using var accepted = await Send(Token(actor), operation);
        Assert.Equal(operation == "create" ? HttpStatusCode.Created : HttpStatusCode.OK, accepted.StatusCode);
        await using var after = MakeDb();
        if (operation == "create")
        {
            var created = await after.Jobs.SingleAsync(j => j.RecruiterId == actor);
            Assert.Equal("Updated QA Job", created.Title);
            Assert.Equal("angular", (await after.JobSkills.SingleAsync(s => s.JobId == created.JobId)).SkillId);
        }
        else if (operation == "update")
        {
            Assert.Equal("Updated QA Job", (await after.Jobs.SingleAsync()).Title);
            Assert.Equal("angular", (await after.JobSkills.SingleAsync()).SkillId);
        }
        else Assert.Equal(JobStatus.CLOSED, (await after.Jobs.SingleAsync()).Status);
    }

    [JobMutationSqlServerTheory]
    [InlineData("password")]
    [InlineData("version")]
    [InlineData("locked")]
    public async Task AdminClose_RevalidatesSessionUnderUserLock(string scenario)
    {
        var oldToken = Token("admin");
        gate.Arm();
        async Task<HttpResponseMessage> Close(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/jobs/job/close")
            { Content = JsonContent.Create(new { expectedStatus = "OPEN" }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client!.SendAsync(request);
        }

        var pending = Close(oldToken);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            await using var db = MakeDb();
            var actor = await db.Users.SingleAsync(u => u.UserId == "admin");
            if (scenario == "password") actor.PasswordHash = "qa-only-changed-admin-hash";
            else if (scenario == "version") actor.AuthVersion++;
            else { actor.AccountStatus = AccountStatus.LOCKED; actor.AuthVersion++; }
            await db.SaveChangesAsync();
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }

        using (var response = await pending) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var verify = MakeDb())
        {
            Assert.Equal(JobStatus.OPEN, (await verify.Jobs.AsNoTracking().SingleAsync()).Status);
            if (scenario == "locked")
            {
                var actor = await verify.Users.SingleAsync(u => u.UserId == "admin");
                actor.AccountStatus = AccountStatus.ACTIVE;
                actor.AuthVersion++;
                await verify.SaveChangesAsync();
            }
        }

        using var accepted = await Close(Token("admin"));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await using var after = MakeDb();
        Assert.Equal(JobStatus.CLOSED, (await after.Jobs.AsNoTracking().SingleAsync()).Status);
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
                Assert.NotNull(command.Transaction);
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