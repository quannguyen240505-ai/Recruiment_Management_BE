using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Dtos.Auth;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

[Collection("Favorite SQL Server QA")]
public sealed class AdminUserLoginHttpTests : IDisposable
{
    private const string Password = "QA-Only-Password-123!";
    private const string Subject = "qa-google-alice";
    private const string CandidatePath = "/api/candidate/applications";
    private const string RecruiterPath = "/api/recruiter/job-categories";
    private const string UsersPath = "/api/admin/users";
    private readonly SqliteConnection connection;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> baseFactory;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> factory;
    private readonly HttpClient client;

    public AdminUserLoginHttpTests()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        baseFactory = FavoriteHttpQaHost.Create(o => o.UseSqlite(connection));
        factory = baseFactory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGoogleTokenValidator>();
            services.AddSingleton<IGoogleTokenValidator>(new FakeGoogleValidator());
        }));
        client = FavoriteHttpQaHost.Start(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.IsSqlite());
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        var alice = new User { UserId = "alice", Username = "alice", Email = "alice@example.test",
            FullName = "QA Alice", RoleId = "CANDIDATE", GoogleId = Subject };
        alice.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>()
            .HashPassword(alice, Password);
        db.Users.AddRange(alice, new User { UserId = "admin", Username = "admin",
            Email = "admin@example.test", FullName = "QA Admin", RoleId = "ADMIN" });
        db.SaveChanges();
    }

    // Only the external Google signature verifier is replaced. AuthController, AuthService,
    // Google account resolution/linking, JWT issuance/validation and Admin mutations are real.
    private sealed class FakeGoogleValidator : IGoogleTokenValidator
    {
        public Task<GoogleJsonWebSignature.Payload> ValidateAsync(string idToken)
        {
            if (idToken != "qa-google-token") throw new UnauthorizedAccessException();
            return Task.FromResult(new GoogleJsonWebSignature.Payload
            {
                Subject = Subject, Email = "alice@example.test", EmailVerified = true, Name = "QA Alice"
            });
        }
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private string AdminToken() => FavoriteHttpQaHost.Token(factory, "admin");
    private Task<HttpResponseMessage> Login(string mode) => mode == "local"
        ? Send(HttpMethod.Post, "/api/auth/login", body: new { username = "alice", password = Password })
        : Send(HttpMethod.Post, "/api/auth/google-login", body: new { idToken = "qa-google-token" });

    private async Task<string> LoginToken(string mode, string role, long version)
    {
        using var response = await Login(mode);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.Equal("alice", result.UserId);
        Assert.Equal("alice", result.Username);
        Assert.Equal(role, result.Role);
        Assert.False(string.IsNullOrWhiteSpace(result.AccessToken));
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(result.AccessToken);
        Assert.Equal(version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            jwt.Claims.Single(c => c.Type == "auth_version").Value);
        Assert.Contains(jwt.Claims, c => c.Type == "password_session");
        return result.AccessToken;
    }

    private async Task Access(string path, string token, HttpStatusCode expected)
    {
        using var response = await Send(HttpMethod.Get, path, token);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task ChangeRole(string role, string? company, long version)
    {
        using var response = await Send(HttpMethod.Patch, UsersPath + "/alice/role", AdminToken(),
            new { role, companyId = company, expectedAuthVersion = version });
        response.EnsureSuccessStatusCode();
        var user = (await response.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal(role, user.Role);
        Assert.Equal(company, user.CompanyId);
        Assert.Equal(version + 1, user.AuthVersion);
    }

    private async Task ChangeStatus(string status, long version)
    {
        using var response = await Send(HttpMethod.Patch, UsersPath + "/alice/status", AdminToken(),
            new { accountStatus = status, expectedAuthVersion = version });
        response.EnsureSuccessStatusCode();
        var user = (await response.Content.ReadFromJsonAsync<AdminUserResponse>())!;
        Assert.Equal(status, user.AccountStatus);
        Assert.Equal(version + 1, user.AuthVersion);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("google")]
    public async Task RoleRoundTrip_RealLoginIssuesCurrentRoleAndNeverRevivesOldTokens(string mode)
    {
        var original = await LoginToken(mode, "CANDIDATE", 0);
        await Access(CandidatePath, original, HttpStatusCode.OK);
        await ChangeRole("RECRUITER", "co", 0);
        await Access(CandidatePath, original, HttpStatusCode.Unauthorized);
        var middle = await LoginToken(mode, "RECRUITER", 1);
        await Access(RecruiterPath, middle, HttpStatusCode.OK);
        await Access(CandidatePath, middle, HttpStatusCode.Forbidden);
        await ChangeRole("CANDIDATE", null, 1);
        await Access(CandidatePath, original, HttpStatusCode.Unauthorized);
        await Access(RecruiterPath, middle, HttpStatusCode.Unauthorized);
        var current = await LoginToken(mode, "CANDIDATE", 2);
        await Access(CandidatePath, current, HttpStatusCode.OK);
        await Access(RecruiterPath, current, HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("google")]
    public async Task LockUnlock_BlocksLoginAndOldTokenRemainsRevoked(string mode)
    {
        var old = await LoginToken(mode, "CANDIDATE", 0);
        await ChangeStatus("LOCKED", 0);
        using (var denied = await Login(mode)) Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        await Access(CandidatePath, old, HttpStatusCode.Unauthorized);
        await ChangeStatus("ACTIVE", 1);
        await Access(CandidatePath, old, HttpStatusCode.Unauthorized);
        await Access(CandidatePath, await LoginToken(mode, "CANDIDATE", 2), HttpStatusCode.OK);
    }

    [Fact]
    public async Task GoogleLinksExistingLocalAccountAfterRoleChange_WithoutRevertingRoleOrVersion()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var alice = await db.Users.SingleAsync(u => u.UserId == "alice");
            alice.GoogleId = null;
            await db.SaveChangesAsync();
        }
        var original = await LoginToken("local", "CANDIDATE", 0);
        await ChangeRole("RECRUITER", "co", 0);
        var linked = await LoginToken("google", "RECRUITER", 1);
        await Access(RecruiterPath, linked, HttpStatusCode.OK);
        await Access(CandidatePath, original, HttpStatusCode.Unauthorized);
        using var verify = factory.Services.CreateScope();
        var check = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await check.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice");
        Assert.Equal(Subject, user.GoogleId);
        Assert.Equal("RECRUITER", user.RoleId);
        Assert.Equal(1L, user.AuthVersion);
        Assert.Equal("co", user.CompanyId);
        Assert.Equal(PasswordVerificationResult.Success,
            verify.ServiceProvider.GetRequiredService<IPasswordHasher<User>>().VerifyHashedPassword(user, user.PasswordHash!, Password));
        Assert.Equal(2, await check.Users.CountAsync());
        await Access(RecruiterPath, await LoginToken("local", "RECRUITER", 1), HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(200, 200)]
    [InlineData(201, 400)]
    public async Task Search_TrimmedLengthMatchesContract(int length, int status)
    {
        var query = Uri.EscapeDataString("  " + new string('x', length) + "  ");
        using var response = await Send(HttpMethod.Get, UsersPath + "?search=" + query, AdminToken());
        Assert.Equal(status, (int)response.StatusCode);
        if (status == 200)
        {
            var result = (await response.Content.ReadFromJsonAsync<AdminUserListResponse>())!;
            Assert.Empty(result.Items);
        }
    }

    public void Dispose() { client.Dispose(); factory.Dispose(); baseFactory.Dispose(); connection.Dispose(); }
}
