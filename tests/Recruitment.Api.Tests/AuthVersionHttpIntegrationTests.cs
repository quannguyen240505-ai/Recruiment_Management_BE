using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

[Collection("Favorite SQL Server QA")]
public sealed class AuthVersionHttpIntegrationTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> factory;
    private readonly HttpClient client;
    private const string CandidatePath = "/api/candidate/applications";
    private const string RecruiterPath = "/api/recruiter/job-categories";

    public AuthVersionHttpIntegrationTests()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        factory = FavoriteHttpQaHost.Create(o => o.UseSqlite(connection));
        client = FavoriteHttpQaHost.Start(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Users.Add(new User { UserId = "qa-auth-user", Username = "qa-auth-user",
            Email = "auth@example.test", FullName = "QA User", RoleId = "CANDIDATE",
            PasswordHash = "qa-password-stamp" });
        db.SaveChanges();
    }

    private string Token()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>()
            .CreateToken(db.Users.AsNoTracking().Single(u => u.UserId == "qa-auth-user")).AccessToken;
    }

    // Simulate persisted administrative state changes; the mutation API is not implemented in this stage.
    private void Mutate(Action<User> action)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.Single(u => u.UserId == "qa-auth-user");
        action(user);
        db.SaveChanges();
    }

    private async Task AssertStatus(string token, HttpStatusCode expected, string path = CandidatePath)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    // Re-sign with the isolated fixture's test key to check claim validation, not signature rejection.
    private string RewriteVersion(string token, string? version)
    {
        using var scope = factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var original = new JwtSecurityTokenHandler().ReadJwtToken(token);
        var claims = original.Claims.Where(c => c.Type != "auth_version" && c.Type != "iss" &&
            c.Type != "aud" && c.Type != "exp" && c.Type != "nbf" && c.Type != "iat").ToList();
        if (version is not null) claims.Add(new Claim("auth_version", version));
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!)),
            SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(config["Jwt:Issuer"],
            config["Jwt:Audience"], claims, expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: credentials));
    }

    [Fact]
    public async Task CurrentVersion_ActiveCandidate_CanAccess()
    {
        var token = Token();
        Assert.Equal("0", new JwtSecurityTokenHandler().ReadJwtToken(token).Claims.Single(c => c.Type == "auth_version").Value);
        await AssertStatus(token, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(AccountStatus.LOCKED, false)]
    [InlineData(AccountStatus.DISABLED, false)]
    [InlineData(AccountStatus.ACTIVE, true)]
    public async Task InactiveOrDeleted_IsRejectedEvenWithoutVersionChange(AccountStatus status, bool deleted)
    {
        var token = Token();
        Mutate(u => { u.AccountStatus = status; u.DeletedAtUtc = deleted ? DateTime.UtcNow : null; });
        await AssertStatus(token, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task LockUnlock_OldTokenNeverRevives()
    {
        var old = Token();
        Mutate(u => { u.AccountStatus = AccountStatus.LOCKED; u.AuthVersion++; });
        await AssertStatus(old, HttpStatusCode.Unauthorized);
        Mutate(u => { u.AccountStatus = AccountStatus.ACTIVE; u.AuthVersion++; });
        await AssertStatus(old, HttpStatusCode.Unauthorized);
        await AssertStatus(Token(), HttpStatusCode.OK);
    }

    [Fact]
    public async Task RoleRoundTrip_OnlyLatestTokenWorks()
    {
        var candidate = Token();
        Mutate(u => { u.RoleId = "RECRUITER"; u.CompanyId = "co"; u.AuthVersion++; });
        var recruiter = Token();
        await AssertStatus(candidate, HttpStatusCode.Unauthorized);
        await AssertStatus(recruiter, HttpStatusCode.OK, RecruiterPath);
        await AssertStatus(recruiter, HttpStatusCode.Forbidden);
        Mutate(u => { u.RoleId = "CANDIDATE"; u.CompanyId = null; u.AuthVersion++; });
        await AssertStatus(recruiter, HttpStatusCode.Unauthorized, RecruiterPath);
        await AssertStatus(candidate, HttpStatusCode.Unauthorized);
        await AssertStatus(Token(), HttpStatusCode.OK);
    }

    [Fact]
    public async Task RoleMismatch_RejectsEvenIfVersionIsUnchanged()
    {
        var token = Token();
        Mutate(u => { u.RoleId = "RECRUITER"; u.CompanyId = "co"; });
        await AssertStatus(token, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    public async Task MissingOrInvalidVersion_IsRejected(string? version)
    {
        await AssertStatus(RewriteVersion(Token(), version), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PasswordChange_ExistingRevocationStillWorks()
    {
        var token = Token();
        Mutate(u => u.PasswordHash = "qa-new-password-stamp");
        await AssertStatus(token, HttpStatusCode.Unauthorized);
        await AssertStatus(Token(), HttpStatusCode.OK);
    }

    public void Dispose() { client.Dispose(); factory.Dispose(); connection.Dispose(); }
}