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
public sealed class AdminUserStatusHttpTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> factory;
    private readonly HttpClient client;
    private const string Path = "/api/admin/users";
    private const string Secret = "QA-hash-never-return";

    public AdminUserStatusHttpTests()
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

    [Theory]
    [InlineData(null, 401)]
    [InlineData("alice", 403)]
    [InlineData("bob", 403)]
    public async Task List_AdminOnly(string? user, int status)
    {
        using var response = await Send(HttpMethod.Get, Path, user is null ? null : Token(user));
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("alice", 403)]
    [InlineData("bob", 403)]
    public async Task Mutation_AdminOnly(string? user, int status)
    {
        using var response = await Send(HttpMethod.Patch, Path + "/alice/status", user is null ? null : Token(user),
            new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
        Assert.Equal(status, (int)response.StatusCode);
        using var detail = await Get(Path + "/alice");
        Assert.Equal("ACTIVE", (await detail.Content.ReadFromJsonAsync<AdminUserResponse>())!.AccountStatus);
    }

    [Fact]
    public async Task List_SearchFiltersAndExcludedDeleted()
    {
        using var response = await Get(Path + "?search=QA&role=CANDIDATE&accountStatus=DISABLED");
        response.EnsureSuccessStatusCode();
        var row = Assert.Single((await response.Content.ReadFromJsonAsync<AdminUserListResponse>())!.Items);
        Assert.Equal("disabled", row.UserId);
        using var all = await Get(Path);
        var data = (await all.Content.ReadFromJsonAsync<AdminUserListResponse>())!;
        Assert.Equal(5, data.TotalCount);
        Assert.DoesNotContain(data.Items, u => u.UserId == "deleted");
    }

    [Fact]
    public async Task List_PaginationStableAndHugePageSafe()
    {
        using var p1 = await Get(Path + "?page=1&pageSize=2");
        using var p2 = await Get(Path + "?page=2&pageSize=2");
        using var far = await Get(Path + "?page=2147483647&pageSize=100");
        var a = (await p1.Content.ReadFromJsonAsync<AdminUserListResponse>())!;
        var b = (await p2.Content.ReadFromJsonAsync<AdminUserListResponse>())!;
        Assert.Equal(new[] { "admin", "admin2" }, a.Items.Select(u => u.UserId));
        Assert.Equal(new[] { "alice", "bob" }, b.Items.Select(u => u.UserId));
        Assert.Empty((await far.Content.ReadFromJsonAsync<AdminUserListResponse>())!.Items);
    }

    [Fact]
    public async Task Detail_CompanyAndSafeDto()
    {
        using var response = await Get(Path + "/bob");
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(raw);
        Assert.Equal("QA Company", json.RootElement.GetProperty("companyName").GetString());
        Assert.Equal(0L, json.RootElement.GetProperty("authVersion").GetInt64());
        Assert.DoesNotContain(Secret, raw);
        Assert.Equal(11, json.RootElement.EnumerateObject().Count());
        Assert.False(json.RootElement.TryGetProperty("passwordHash", out _));
        Assert.False(json.RootElement.TryGetProperty("googleId", out _));
        Assert.EndsWith("Z", json.RootElement.GetProperty("createdAtUtc").GetString()!);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("missing")]
    public async Task DetailAndMutation_MissingOrDeleted404(string id)
    {
        using var detail = await Get(Path + "/" + id);
        using var mutation = await Patch(id, "LOCKED", 0);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, mutation.StatusCode);
    }

    [Fact]
    public async Task AssignableRoles_OnlyCandidateAndRecruiter()
    {
        using var response = await Get("/api/admin/assignable-roles");
        Assert.Equal(new[] { "CANDIDATE", "RECRUITER" }, await response.Content.ReadFromJsonAsync<string[]>());
        using var forbidden = await Get("/api/admin/assignable-roles", "alice");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Theory]
    [InlineData("?page=0")]
    [InlineData("?pageSize=101")]
    [InlineData("?role=UNKNOWN")]
    [InlineData("?accountStatus=0")]
    public async Task InvalidFilter_Returns400(string query)
    {
        using var response = await Get(Path + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("LOCKED", null)]
    [InlineData("LOCKED", -1L)]
    [InlineData("DISABLED", 0L)]
    [InlineData("1", 0L)]
    [InlineData(null, 0L)]
    public async Task InvalidMutation_Returns400(string? desired, long? version)
    {
        using var response = await Patch("alice", desired, version);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("admin2")]
    [InlineData("disabled")]
    public async Task ProtectedAccount_Returns409(string id)
    {
        using var response = await Patch(id, "LOCKED", 0);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task LockUnlock_RevokesOldToken_AndNoopPreservesVersion()
    {
        var old = Token("alice");
        using var locked = await Patch("alice", "LOCKED", 0);
        locked.EnsureSuccessStatusCode();
        var row = (await locked.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("LOCKED", row.AccountStatus);
        Assert.Equal(1L, row.AuthVersion);
        Assert.NotNull(row.UpdatedAtUtc);
        using var stale = await Patch("alice", "LOCKED", 0);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var same = await Patch("alice", "LOCKED", 1);
        Assert.Equal(row, await same.Content.ReadFromJsonAsync<AdminUserResponse>());
        using var denied = await Send(HttpMethod.Get, "/api/candidate/applications", old);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var unlocked = await Patch("alice", "ACTIVE", 1);
        var active = (await unlocked.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("ACTIVE", active.AccountStatus);
        Assert.Equal(2L, active.AuthVersion);
        using var oldDenied = await Send(HttpMethod.Get, "/api/candidate/applications", old);
        Assert.Equal(HttpStatusCode.Unauthorized, oldDenied.StatusCode);
        using var fresh = await Send(HttpMethod.Get, "/api/candidate/applications", Token("alice"));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task Recruiter_LockUnlockPreservesCompanyAndRole()
    {
        using var locked = await Patch("bob", "LOCKED", 0);
        locked.EnsureSuccessStatusCode();
        using var unlocked = await Patch("bob", "ACTIVE", 1);
        unlocked.EnsureSuccessStatusCode();
        var row = (await unlocked.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal("RECRUITER", row.Role);
        Assert.Equal("co", row.CompanyId);
        Assert.Equal("QA Company", row.CompanyName);
        Assert.Equal(2L, row.AuthVersion);
    }

    public void Dispose() { client.Dispose(); factory.Dispose(); connection.Dispose(); }
}
