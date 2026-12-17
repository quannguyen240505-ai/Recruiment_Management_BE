using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class AdminWorkflowLockHttpQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_WorkflowLockQA_";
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
                    AdminUserStatusHttpTests.NewUser("candidate", "CANDIDATE"),
                    AdminUserStatusHttpTests.NewUser("recruiter", "RECRUITER"));
                db.Jobs.Add(new Job
                {
                    JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
                    Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
                    NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
                    Deadline = DateTime.UtcNow.AddDays(7)
                });
                db.Applications.Add(new Application
                {
                    ApplicationId = "app", CandidateId = "candidate", JobId = "job",
                    Status = ApplicationStatus.APPLIED, StatusVersion = 0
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

    private async Task Change(string adminToken, string actor, string endpoint, object payload,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/users/" + actor + "/" + endpoint)
        { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var response = await client!.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task<HttpResponseMessage> Send(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/recruiter/jobs/job/applications/app/status")
        {
            Content = JsonContent.Create(new { expectedStatus = "APPLIED", targetStatus = "UNDER_REVIEW", expectedVersion = 0L })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client!.SendAsync(request);
    }

    [JobMutationSqlServerTheory]
    [InlineData("lock")]
    [InlineData("unlock")]
    [InlineData("password")]
    [InlineData("role")]
    public async Task WorkflowMutation_RespectsConcurrentAccountChange(string scenario)
    {
        const string actor = "recruiter";
        var old = Token(actor);
        var admin = Token("admin");
        gate.Arm();
        var pending = Send(old);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            if (scenario == "role")
            {
                // Existing Job ownership prohibits changing this recruiter to Candidate.
                await Change(admin, actor, "role", new { role = "CANDIDATE", expectedAuthVersion = 0L }, HttpStatusCode.Conflict);
            }
            else if (scenario == "password")
            {
                await using var db = MakeDb();
                var user = await db.Users.SingleAsync(u => u.UserId == actor);
                user.PasswordHash = "qa-only-changed-hash";
                await db.SaveChangesAsync();
            }
            else
            {
                await Change(admin, actor, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0L });
                if (scenario == "unlock") await Change(admin, actor, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1L });
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using (var response = await pending)
            Assert.Equal(scenario == "role" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, response.StatusCode);
        if (scenario != "role")
        {
            await using (var verify = MakeDb())
            {
                var app = await verify.Applications.AsNoTracking().SingleAsync();
                Assert.Equal(ApplicationStatus.APPLIED, app.Status);
                Assert.Equal(0L, app.StatusVersion);
                Assert.Empty(await verify.ApplicationStatusHistories.ToListAsync());
                Assert.Empty(await verify.NotificationEvents.ToListAsync());
            }
            if (scenario == "lock") await Change(admin, actor, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1L });
            using var accepted = await Send(Token(actor));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        await using var after = MakeDb();
        var application = await after.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, application.Status);
        Assert.Equal(1L, application.StatusVersion);
        var history = await after.ApplicationStatusHistories.AsNoTracking().SingleAsync();
        Assert.Equal(ApplicationStatus.UNDER_REVIEW, history.ToStatus);
        var evt = await after.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Equal(NotificationType.APPLICATION_STATUS_CHANGED, evt.Type);
        Assert.Equal("candidate", evt.RecipientUserId);
        Assert.Equal(NotificationEventKeys.ApplicationStatusChanged("app", 1L), evt.EventId);
        Assert.Equal("RECRUITER", (await after.Users.AsNoTracking().SingleAsync(u => u.UserId == actor)).RoleId);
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
            if (Volatile.Read(ref armed) == 1 &&
                command.CommandText.Contains("[Jobs] WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Job lock was acquired before User lock.");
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