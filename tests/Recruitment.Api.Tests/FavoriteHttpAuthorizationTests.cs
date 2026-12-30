using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

// Keep real JWT authentication and real favorite service; replace only database.
internal static class FavoriteHttpQaHost
{
    internal static WebApplicationFactory<FavoriteJobsController> Create(Action<DbContextOptionsBuilder> configure)
        => new WebApplicationFactory<FavoriteJobsController>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(Settings));
            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(configure);
            });
        });

    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Jwt:Key"] = "SCRUM-173-Favorite-QA-Only-Not-Production-2026",
        ["Jwt:Issuer"] = "RecruitmentApi",
        ["Jwt:Audience"] = "RecruitmentClient",
        ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Database=NotUsedByFavoriteHttpQa;Integrated Security=True;TrustServerCertificate=True"
    };

    internal static HttpClient Start(WebApplicationFactory<FavoriteJobsController> factory)
    {
        var env = Settings.Where(p => p.Key.StartsWith("Jwt:", StringComparison.Ordinal))
            .ToDictionary(p => p.Key.Replace(":", "__"), p => p.Value);
        var old = env.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var p in env) Environment.SetEnvironmentVariable(p.Key, p.Value);
            return factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        }
        finally
        {
            foreach (var p in old) Environment.SetEnvironmentVariable(p.Key, p.Value);
        }
    }

    internal static string Token(WebApplicationFactory<FavoriteJobsController> factory, string id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.AsNoTracking().Single(u => u.UserId == id);
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
    }

    internal static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }
}

[Collection("Favorite SQL Server QA")]
public sealed class FavoriteHttpAuthorizationTests : IAsyncLifetime
{
    private SqliteConnection? _connection;
    private WebApplicationFactory<FavoriteJobsController>? _factory;
    private HttpClient? _client;
    private const string Root = "/api/favorite-jobs";
    private const string Item = Root + "/job-open";

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        try
        {
            await _connection.OpenAsync();
            _factory = FavoriteHttpQaHost.Create(o => o.UseSqlite(_connection!));
            _client = FavoriteHttpQaHost.Start(_factory);
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(db.Database.IsSqlite());
            await db.Database.EnsureCreatedAsync();
            db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
            db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
            db.Users.AddRange(NewUser("candidate-a", "CANDIDATE"), NewUser("candidate-b", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
            db.Jobs.Add(new Job
            {
                JobId = "job-open", Title = "QA Job", Description = "desc", Requirements = "req",
                Location = "Quy Nhon", Experience = "1 year", NumberOfPositions = 1,
                JobType = JobType.FULL_TIME, Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
                CompanyId = "co", CategoryId = "cat", RecruiterId = "recruiter"
            });
            await db.SaveChangesAsync();
        }
        catch { await DisposeAsync(); throw; }
    }
    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test", FullName = id,
        RoleId = role, AccountStatus = AccountStatus.ACTIVE, CompanyId = role == "RECRUITER" ? "co" : null
    };
    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
    }
    private string Token(string id) => FavoriteHttpQaHost.Token(_factory!, id);
    private async Task Status(HttpMethod method, string path, HttpStatusCode expected, string? token)
    {
        using var response = await FavoriteHttpQaHost.Send(_client!, method, path, token);
        Assert.Equal(expected, response.StatusCode);
    }
    private async Task Denied(HttpStatusCode expected, string? token)
    {
        await Status(HttpMethod.Get, Root, expected, token);
        await Status(HttpMethod.Post, Item, expected, token);
        await Status(HttpMethod.Delete, Item, expected, token);
    }
    [Fact]
    public async Task Guest_AllOperations_Return401() => await Denied(HttpStatusCode.Unauthorized, null);
    [Fact]
    public async Task Recruiter_AllOperations_Return403() => await Denied(HttpStatusCode.Forbidden, Token("recruiter"));
    [Theory]
    [InlineData("locked")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("role-changed")]
    public async Task StaleCandidateJwt_AllOperations_Return401(string scenario)
    {
        var token = Token("candidate-a");
        await Status(HttpMethod.Post, Item, HttpStatusCode.Created, token);
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.SingleAsync(u => u.UserId == "candidate-a");
            switch (scenario)
            {
                case "locked": user.AccountStatus = AccountStatus.LOCKED; break;
                case "disabled": user.AccountStatus = AccountStatus.DISABLED; break;
                case "deleted": user.DeletedAtUtc = DateTime.UtcNow; break;
                case "role-changed": user.RoleId = "RECRUITER"; break;
            }
            await db.SaveChangesAsync();
        }
        await Denied(HttpStatusCode.Unauthorized, token);
        using var verify = _factory!.Services.CreateScope();
        Assert.Single(await verify.ServiceProvider.GetRequiredService<AppDbContext>().FavoriteJobs.ToListAsync());
    }
    [Fact]
    public async Task Candidates_HaveIsolatedListsAndDeletes()
    {
        var a = Token("candidate-a"); var b = Token("candidate-b");
        await Status(HttpMethod.Post, Item, HttpStatusCode.Created, a);
        await Status(HttpMethod.Post, Item, HttpStatusCode.OK, a);
        using (var response = await FavoriteHttpQaHost.Send(_client!, HttpMethod.Get, Root, b))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(0, json.RootElement.GetArrayLength());
        }
        await Status(HttpMethod.Delete, Item, HttpStatusCode.NoContent, b);
        using (var response = await FavoriteHttpQaHost.Send(_client!, HttpMethod.Get, Root, a))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("job-open", json.RootElement[0].GetProperty("jobId").GetString());
            Assert.Equal(1, json.RootElement.GetArrayLength());
        }
        await Status(HttpMethod.Post, Item, HttpStatusCode.Created, b);
        await Status(HttpMethod.Delete, Item, HttpStatusCode.NoContent, a);
        await Status(HttpMethod.Delete, Item, HttpStatusCode.NoContent, a);
        using var verify = _factory!.Services.CreateScope();
        var row = Assert.Single(await verify.ServiceProvider.GetRequiredService<AppDbContext>().FavoriteJobs.ToListAsync());
        Assert.Equal("candidate-b", row.CandidateId);
    }
}
