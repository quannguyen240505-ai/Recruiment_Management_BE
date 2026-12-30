using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

[Collection("Favorite SQL Server QA")]
public sealed class AdminUserRoleHttpTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> factory;
    private readonly HttpClient client;
    private const string Path = "/api/admin/users";
    private const string Secret = "QA-hash-never-return";

    public AdminUserRoleHttpTests()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        factory = FavoriteHttpQaHost.Create(o => o.UseSqlite(connection));
        client = FavoriteHttpQaHost.Start(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Users.AddRange(NewUser("admin", "ADMIN"), NewUser("admin2", "ADMIN"),
            NewUser("alice", "CANDIDATE"), NewUser("bob", "RECRUITER"),
            NewUser("disabled", "CANDIDATE", AccountStatus.DISABLED),
            NewUser("deleted", "CANDIDATE", deleted: true));
        db.SaveChanges();
    }

    internal static User NewUser(string id, string role, AccountStatus status = AccountStatus.ACTIVE, bool deleted = false) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test", FullName = "QA " + id,
        RoleId = role, AccountStatus = status, CompanyId = role == "RECRUITER" ? "co" : null,
        CreatedAtUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        DeletedAtUtc = deleted ? DateTime.UtcNow : null, PasswordHash = Secret
    };

    private string Token(string id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>()
            .CreateToken(db.Users.AsNoTracking().Single(u => u.UserId == id)).AccessToken;
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Get(string path, string user = "admin") => Send(HttpMethod.Get, path, Token(user));
    private Task<HttpResponseMessage> Patch(string id, string? status, long? version, string actor = "admin") =>
        Send(HttpMethod.Patch, Path + "/" + id + "/status", Token(actor), new { accountStatus = status, expectedAuthVersion = version });

    private Task<HttpResponseMessage> Role(string id, string? role, string? company, long? version, string actor = "admin") =>
        Send(HttpMethod.Patch, Path + "/" + id + "/role", Token(actor),
            new { role, companyId = company, expectedAuthVersion = version });

    [Fact]
    public async Task RoundTrip_RevokesTokensAndPreservesIdentity()
    {
        var original = Token("alice");
        using var changed = await Role("alice", "RECRUITER", "co", 0);
        changed.EnsureSuccessStatusCode();
        var recruiter = (await changed.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("RECRUITER", recruiter.Role);
        Assert.Equal("co", recruiter.CompanyId);
        Assert.Equal("QA Company", recruiter.CompanyName);
        Assert.Equal(1L, recruiter.AuthVersion);
        using var rejected = await Send(HttpMethod.Get, "/api/candidate/applications", original);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        var middle = Token("alice");
        using var wrongRole = await Send(HttpMethod.Get, "/api/candidate/applications", middle);
        Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        using var reverted = await Role("alice", "CANDIDATE", null, 1);
        reverted.EnsureSuccessStatusCode();
        var candidate = (await reverted.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("CANDIDATE", candidate.Role);
        Assert.Null(candidate.CompanyId);
        Assert.Null(candidate.CompanyName);
        Assert.Equal(2L, candidate.AuthVersion);
        Assert.Equal(recruiter.UserId, candidate.UserId);
        Assert.Equal(recruiter.Email, candidate.Email);
        foreach (var token in new[] { original, middle })
        {
            using var stale = await Send(HttpMethod.Get, "/api/candidate/applications", token);
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        }
        using var fresh = await Send(HttpMethod.Get, "/api/candidate/applications", Token("alice"));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("alice", 403)]
    [InlineData("bob", 403)]
    public async Task Role_AdminOnly(string? actor, int status)
    {
        using var response = await Send(HttpMethod.Patch, Path + "/alice/role", actor is null ? null : Token(actor),
            new { role = "RECRUITER", companyId = "co", expectedAuthVersion = 0 });
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Theory]
    [InlineData("ADMIN", null, 0L)]
    [InlineData("UNKNOWN", null, 0L)]
    [InlineData("RECRUITER", null, 0L)]
    [InlineData("RECRUITER", "missing", 0L)]
    [InlineData("CANDIDATE", "co", 0L)]
    [InlineData("RECRUITER", "co", null)]
    [InlineData("RECRUITER", "co", -1L)]
    public async Task InvalidRoleRequest_Returns400(string role, string? company, long? version)
    {
        using var response = await Role("alice", role, company, version);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var detail = await Get(Path + "/alice");
        var row = (await detail.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("CANDIDATE", row.Role);
        Assert.Equal(0L, row.AuthVersion);
    }

    [Theory]
    [InlineData("admin", 409)]
    [InlineData("admin2", 409)]
    [InlineData("disabled", 409)]
    [InlineData("deleted", 404)]
    [InlineData("missing", 404)]
    public async Task ProtectedOrMissing_ReturnsExpected(string id, int status)
    {
        using var response = await Role(id, "RECRUITER", "co", 0);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task LockedUser_CannotChangeRole()
    {
        using var locked = await Patch("alice", "LOCKED", 0);
        locked.EnsureSuccessStatusCode();
        using var change = await Role("alice", "RECRUITER", "co", 1);
        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
    }

    [Fact]
    public async Task NoopAndStaleVersion_RespectContract()
    {
        using var initial = await Get(Path + "/bob");
        var before = (await initial.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        using var same = await Role("bob", "RECRUITER", "co", 0);
        Assert.Equal(before, await same.Content.ReadFromJsonAsync<AdminUserResponse>());
        using var stale = await Role("bob", "RECRUITER", "co", 1);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var changed = await Role("bob", "CANDIDATE", null, 0);
        changed.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task SameRoleCannotReassignCompany()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Companies.Add(new Company { CompanyId = "co2", Name = "Other" });
            await db.SaveChangesAsync();
        }
        using var response = await Role("bob", "RECRUITER", "co2", 0);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Theory]
    [InlineData("application")]
    [InlineData("cv")]
    [InlineData("retiredCv")]
    [InlineData("profile")]
    [InlineData("favorite")]
    [InlineData("closedJob")]
    [InlineData("deletedJob")]
    public async Task HistoricalData_BlocksRoleChange(string kind)
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Categories.Add(new Category { CategoryId = "cat", Name = "QA" });
            db.Jobs.Add(new Job { JobId = "job", Title = "QA Job", Description = "QA", Requirements = "QA",
                Location = "QA", Experience = "QA", NumberOfPositions = 1, JobType = JobType.FULL_TIME,
                Deadline = DateTime.UtcNow.AddDays(10), Status = JobStatus.CLOSED, CategoryId = "cat",
                RecruiterId = "bob", CompanyId = "co", DeletedAtUtc = kind == "deletedJob" ? DateTime.UtcNow : null });
            switch (kind)
            {
                case "application": db.Applications.Add(new Application { CandidateId = "alice", JobId = "job" }); break;
                case "cv": case "retiredCv": db.CandidateCvs.Add(new CandidateCv { UserId = "alice", CvId = "cv",
                    OriginalFileName = "qa.pdf", StorageKey = "qa.pdf", ContentType = "application/pdf", FileSizeBytes = 10,
                    DeletedAtUtc = kind == "retiredCv" ? DateTime.UtcNow : null }); break;
                case "profile": db.CandidateProfiles.Add(new CandidateProfile { UserId = "alice" }); break;
                case "favorite": db.FavoriteJobs.Add(new FavoriteJob { CandidateId = "alice", JobId = "job" }); break;
            }
            await db.SaveChangesAsync();
        }
        var recruiter = kind is "closedJob" or "deletedJob";
        var id = recruiter ? "bob" : "alice";
        using var response = await Role(id, recruiter ? "CANDIDATE" : "RECRUITER", recruiter ? null : "co", 0);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var detail = await Get(Path + "/" + id);
        var row = (await detail.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal(recruiter ? "RECRUITER" : "CANDIDATE", row.Role);
        Assert.Equal(0L, row.AuthVersion);
        using var verify = factory.Services.CreateScope();
        var check = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await check.Jobs.CountAsync());
        if (kind == "application") Assert.Equal(1, await check.Applications.CountAsync());
        if (kind is "cv" or "retiredCv") Assert.Equal(1, await check.CandidateCvs.CountAsync());
        if (kind == "profile") Assert.Equal(1, await check.CandidateProfiles.CountAsync());
        if (kind == "favorite") Assert.Equal(1, await check.FavoriteJobs.CountAsync());
    }

    public void Dispose() { client.Dispose(); factory.Dispose(); connection.Dispose(); }
}
