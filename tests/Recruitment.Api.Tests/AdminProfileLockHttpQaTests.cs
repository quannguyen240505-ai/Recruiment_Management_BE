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

public sealed class ProfileSqlServerTheoryAttribute : TheoryAttribute
{
    public ProfileSqlServerTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[Collection("Apply lock SQL Server QA")]
public sealed class AdminProfileLockHttpQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminProfileLockQA_";
    private const string Item = "/api/candidate/profile";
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
                db.Skills.Add(new Skill { SkillId = "angular", Name = "Angular" });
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

    private async Task<HttpResponseMessage> Send(string token, HttpMethod method, string path, object? payload = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client!.SendAsync(request);
    }

    private async Task<string> Expect(string token, HttpMethod method, string path, HttpStatusCode status, object? payload = null)
    {
        using var response = await Send(token, method, path, payload);
        Assert.Equal(status, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static readonly object Profile = new { fullName = "Alice QA", headline = "Developer" };
    private static readonly object Education = new { schoolName = "University", startDate = "2023-09-01" };
    private static readonly object Experience = new { companyName = "Company", jobTitle = "Intern", startDate = "2025-01-01" };

    [ProfileSqlServerTheory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("education-add")]
    [InlineData("education-update")]
    [InlineData("education-delete")]
    [InlineData("experience-add")]
    [InlineData("experience-update")]
    [InlineData("experience-delete")]
    [InlineData("skills")]
    public Task LockUnlockAfterAuthentication_RejectsEveryMutation(string operation) => Race(operation, "unlock");

    [ApplyLockSqlServerFact]
    public Task RoleChangeAfterAuthentication_DeniesProfileCreate() => Race("create", "role");
    [ApplyLockSqlServerFact]
    public Task PasswordChangeAfterAuthentication_DeniesProfileUpdate() => Race("update", "password");
    [ApplyLockSqlServerFact]
    public Task LockAfterAuthentication_DeniesSkillsReplace() => Race("skills", "lock");

    private async Task Race(string operation, string scenario)
    {
        var old = Token("alice");
        var admin = Token("admin");
        string? before = null;
        long eid = 0, xid = 0;
        if (operation != "create")
        {
            await Expect(old, HttpMethod.Post, Item, HttpStatusCode.Created, Profile);
            var e = await Expect(old, HttpMethod.Post, Item + "/educations", HttpStatusCode.Created, Education);
            var x = await Expect(old, HttpMethod.Post, Item + "/experiences", HttpStatusCode.Created, Experience);
            using var ej = System.Text.Json.JsonDocument.Parse(e);
            using var xj = System.Text.Json.JsonDocument.Parse(x);
            eid = ej.RootElement.GetProperty("educationId").GetInt64();
            xid = xj.RootElement.GetProperty("experienceId").GetInt64();
            await Expect(old, HttpMethod.Put, Item + "/skills", HttpStatusCode.OK,
                new { skills = new[] { new { skillId = "angular", proficiency = "Basic" } } });
            before = await Expect(old, HttpMethod.Get, Item, HttpStatusCode.OK);
        }
        (HttpMethod method, string path, object? payload, HttpStatusCode success) = operation switch
        {
            "create" => (HttpMethod.Post, Item, Profile, HttpStatusCode.Created),
            "update" => (HttpMethod.Put, Item, new { fullName = "Changed Alice" }, HttpStatusCode.OK),
            "education-add" => (HttpMethod.Post, Item + "/educations", Education, HttpStatusCode.Created),
            "education-update" => (HttpMethod.Put, Item + $"/educations/{eid}", new { schoolName = "Changed School", startDate = "2023-09-01" }, HttpStatusCode.OK),
            "education-delete" => (HttpMethod.Delete, Item + $"/educations/{eid}", null, HttpStatusCode.NoContent),
            "experience-add" => (HttpMethod.Post, Item + "/experiences", Experience, HttpStatusCode.Created),
            "experience-update" => (HttpMethod.Put, Item + $"/experiences/{xid}", new { companyName = "Changed Company", jobTitle = "Engineer", startDate = "2025-01-01" }, HttpStatusCode.OK),
            "experience-delete" => (HttpMethod.Delete, Item + $"/experiences/{xid}", null, HttpStatusCode.NoContent),
            "skills" => (HttpMethod.Put, Item + "/skills", new { skills = Array.Empty<object>() }, HttpStatusCode.OK),
            _ => throw new InvalidOperationException("Unknown operation.")
        };
        gate.Arm();
        var pending = Send(old, method, path, payload);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            switch (scenario)
            {
                case "role":
                    await Change(admin, "role", new { role = "RECRUITER", companyId = "co", expectedAuthVersion = 0 });
                    break;
                case "lock":
                case "unlock":
                    await Change(admin, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
                    if (scenario == "unlock") await Change(admin, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
                    break;
                case "password":
                    await using (var db = MakeDb())
                    {
                        var user = await db.Users.SingleAsync(u => u.UserId == "alice");
                        user.PasswordHash = "qa-only-changed-hash";
                        await db.SaveChangesAsync();
                    }
                    break;
                default: throw new InvalidOperationException("Unknown scenario.");
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using (var response = await pending)
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var verify = MakeDb())
        {
            Assert.Equal(operation == "create" ? 0 : 1, await verify.CandidateProfiles.CountAsync());
            var user = await verify.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice");
            Assert.Equal(scenario == "unlock" ? 2L : scenario == "password" ? 0L : 1L, user.AuthVersion);
            Assert.Equal(scenario == "role" ? "RECRUITER" : "CANDIDATE", user.RoleId);
            Assert.Equal(scenario == "lock" ? AccountStatus.LOCKED : AccountStatus.ACTIVE, user.AccountStatus);
        }
        if (scenario == "role") return;
        if (scenario == "lock") await Change(admin, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
        var fresh = Token("alice");
        if (operation == "create") await Expect(fresh, HttpMethod.Get, Item, HttpStatusCode.NotFound);
        else Assert.Equal(before, await Expect(fresh, HttpMethod.Get, Item, HttpStatusCode.OK));
        await Expect(fresh, method, path, success, payload);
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