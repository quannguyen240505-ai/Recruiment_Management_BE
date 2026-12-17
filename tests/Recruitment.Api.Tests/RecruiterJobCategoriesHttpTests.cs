using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public sealed class RecruiterJobCategoriesHttpTests : IDisposable
{
    private const string Path = "/api/recruiter/job-categories";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public RecruiterJobCategoriesHttpTests()
    {
        _connection.Open();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "Recruiter-Job-Categories-HTTP-Test-Key-2026");
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
                var worker = services.FirstOrDefault(service =>
                    service.ImplementationType == typeof(PasswordResetDeliveryWorker));
                if (worker is not null) services.Remove(worker);
            });
        });

        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Users.AddRange(CreateUser("RECRUITER"), CreateUser("CANDIDATE"));
        db.SaveChanges();
    }

    [Fact]
    public async Task Recruiter_ReceivesCatalogOrderedByNameThenId()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Categories.AddRange(
                new Category { CategoryId = "cat-01", Name = "Zulu" },
                new Category { CategoryId = "cat-03", Name = "Alpha" },
                new Category { CategoryId = "cat-02", Name = "Alpha" });
            await db.SaveChangesAsync();
        }

        using var response = await GetAsync("RECRUITER");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(new[] { "cat-02", "cat-03", "cat-01" },
            rows.Select(row => row.GetProperty("categoryId").GetString()));
        Assert.Equal(new[] { "Alpha", "Alpha", "Zulu" },
            rows.Select(row => row.GetProperty("name").GetString()));
        Assert.All(rows, row => Assert.Equal(2, row.EnumerateObject().Count()));
    }

    [Fact]
    public async Task Recruiter_ReceivesEmptyArrayWhenCatalogIsEmpty()
    {
        using var response = await GetAsync("RECRUITER");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, json.RootElement.GetArrayLength());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("CANDIDATE", HttpStatusCode.Forbidden)]
    public async Task CatalogRequiresRecruiter(string? role, HttpStatusCode expected)
    {
        using var response = await GetAsync(role);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string? role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (role is not null)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(user => user.RoleId == role);
            var tokens = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateToken(user).AccessToken);
        }
        return await _client.SendAsync(request);
    }

    private static User CreateUser(string role) => new()
    {
        UserId = role.ToLowerInvariant(),
        Username = role.ToLowerInvariant(),
        Email = $"{role.ToLowerInvariant()}@qa.invalid",
        FullName = role,
        RoleId = role,
        AccountStatus = AccountStatus.ACTIVE,
        CreatedAtUtc = DateTime.UtcNow
    };

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
