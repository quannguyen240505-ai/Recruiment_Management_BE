using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests.Admin;

public sealed class AdminDashboardHttpIntegrationTests : IDisposable
{
    private const string Path = "/api/admin/dashboard/statistics";
    private const string JwtKey = "Admin-Dashboard-HTTP-Integration-Test-Key-2026";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public AdminDashboardHttpIntegrationTests()
    {
        _connection.Open();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", JwtKey);
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
                var worker = services.FirstOrDefault(s =>
                    s.ImplementationType == typeof(PasswordResetDeliveryWorker));
                if (worker is not null) services.Remove(worker);
            });
        });

        _client = _factory.CreateClient(new()
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.IsSqlite());
        db.Database.EnsureCreated();
        db.Users.AddRange(
            CreateUser("admin", "ADMIN"),
            CreateUser("candidate", "CANDIDATE"),
            CreateUser("recruiter", "RECRUITER"));
        db.SaveChanges();
    }

    private static User CreateUser(string id, string role) => new()
    {
        UserId = id,
        Username = id,
        Email = id + "@qa.invalid",
        FullName = id,
        RoleId = role,
        AccountStatus = AccountStatus.ACTIVE,
        PasswordHash = "test-password-hash"
    };

    private string CreateToken(string userId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.AsNoTracking().Single(u => u.UserId == userId);
        var tokens = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
        return tokens.CreateToken(user).AccessToken;
    }

    private async Task<HttpResponseMessage> GetAsync(string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Admin_WithValidToken_Returns200()
    {
        using var response = await GetAsync(CreateToken("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Guest_WithoutToken_Returns401()
    {
        using var response = await GetAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("invalid-token")]
    [InlineData("abc.def.ghi")]
    public async Task InvalidToken_Returns401(string token)
    {
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("recruiter")]
    public async Task NonAdmin_WithValidToken_Returns403(string userId)
    {
        using var response = await GetAsync(CreateToken(userId));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private string ReissueToken(
        string signingKey, DateTime expires,
        string issuer = "RecruitmentApi",
        string audience = "RecruitmentClient",
        bool removeSession = false)
    {
        var handler = new JwtSecurityTokenHandler();
        var original = handler.ReadJwtToken(CreateToken("admin"));
        var claims = original.Claims.Where(c =>
            c.Type != "exp" && c.Type != "nbf" &&
            c.Type != "iat" && c.Type != "iss" && c.Type != "aud" &&
            (!removeSession || c.Type != "password_session"));

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: expires,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
                SecurityAlgorithms.HmacSha256));

        return handler.WriteToken(token);
    }

    [Fact]
    public async Task ExpiredToken_Returns401()
    {
        var token = ReissueToken(JwtKey, DateTime.UtcNow.AddHours(-1));
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongSignature_Returns401()
    {
        var token = ReissueToken("Different-HTTP-Test-Signing-Key-2026-Invalid", DateTime.UtcNow.AddHours(1));
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongIssuer_Returns401()
    {
        var token = ReissueToken(JwtKey, DateTime.UtcNow.AddHours(1), issuer: "InvalidIssuer");
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongAudience_Returns401()
    {
        var token = ReissueToken(JwtKey, DateTime.UtcNow.AddHours(1), audience: "InvalidAudience");
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MissingPasswordSession_Returns401()
    {
        var token = ReissueToken(JwtKey, DateTime.UtcNow.AddHours(1), removeSession: true);
        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("LOCKED", HttpStatusCode.Unauthorized)]
    [InlineData("DISABLED", HttpStatusCode.Unauthorized)]
    [InlineData("DELETED", HttpStatusCode.Unauthorized)]
    [InlineData("CANDIDATE", HttpStatusCode.Unauthorized)]
    [InlineData("RECRUITER", HttpStatusCode.Unauthorized)]
    [InlineData("PASSWORD_CHANGED", HttpStatusCode.Unauthorized)]
    [InlineData("HARD_DELETED", HttpStatusCode.Unauthorized)]
    public async Task ExistingAdminToken_AfterAccountChange_IsRejected(
        string change, HttpStatusCode expected)
    {
        var token = CreateToken("admin");
        using var before = await GetAsync(token);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var admin = await db.Users.SingleAsync(u => u.UserId == "admin");
            switch (change)
            {
                case "LOCKED": admin.AccountStatus = AccountStatus.LOCKED; break;
                case "DISABLED": admin.AccountStatus = AccountStatus.DISABLED; break;
                case "DELETED": admin.DeletedAtUtc = DateTime.UtcNow; break;
                case "CANDIDATE": admin.RoleId = "CANDIDATE"; break;
                case "RECRUITER": admin.RoleId = "RECRUITER"; break;
                case "PASSWORD_CHANGED": admin.PasswordHash = "new-password-hash"; break;
                case "HARD_DELETED": db.Users.Remove(admin); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
            await db.SaveChangesAsync();
        }

        using var after = await GetAsync(token);
        Assert.Equal(expected, after.StatusCode);
        var body = await after.Content.ReadAsStringAsync();
        Assert.DoesNotContain("totalUsers", body);
    }

    [Fact]
    public async Task Statistics_ReturnsExactJsonContract()
    {
        using var response = await GetAsync(CreateToken("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);

        var expected = new[]
        {
            "totalUsers", "totalCandidates", "totalRecruiters",
            "totalCompanies", "totalJobs", "totalApplications"
        };

        Assert.Equal(expected.OrderBy(x => x).ToArray(),
            root.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray());

        foreach (var field in expected)
        {
            var value = root.GetProperty(field);
            Assert.Equal(JsonValueKind.Number, value.ValueKind);
            Assert.True(value.TryGetInt64(out var count));
            Assert.True(count >= 0);
        }
    }

    [Fact]
    public async Task Statistics_EmptyRecruitmentData_ReturnsActualZeros()
    {
        using var response = await GetAsync(CreateToken("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(3L, root.GetProperty("totalUsers").GetInt64());
        Assert.Equal(1L, root.GetProperty("totalCandidates").GetInt64());
        Assert.Equal(1L, root.GetProperty("totalRecruiters").GetInt64());
        Assert.Equal(0L, root.GetProperty("totalCompanies").GetInt64());
        Assert.Equal(0L, root.GetProperty("totalJobs").GetInt64());
        Assert.Equal(0L, root.GetProperty("totalApplications").GetInt64());
    }

    [Fact]
    public async Task Statistics_ResponseDisablesCaching()
    {
        using var response = await GetAsync(CreateToken("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.CacheControl);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    private async Task SeedRecruitmentDataAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Companies.Add(new Company
        {
            CompanyId = "company-1", Name = "HTTP Test Company"
        });
        db.Categories.Add(new Category
        {
            CategoryId = "category-1", Name = "Information Technology"
        });

        var recruiter = await db.Users.SingleAsync(u => u.UserId == "recruiter");
        recruiter.CompanyId = "company-1";

        var locked = CreateUser("locked-candidate", "CANDIDATE");
        locked.AccountStatus = AccountStatus.LOCKED;
        var disabled = CreateUser("disabled-recruiter", "RECRUITER");
        disabled.AccountStatus = AccountStatus.DISABLED;
        var deleted = CreateUser("deleted-candidate", "CANDIDATE");
        deleted.DeletedAtUtc = DateTime.UtcNow;
        db.Users.AddRange(locked, disabled, deleted);
        await db.SaveChangesAsync();

        db.Jobs.AddRange(
            CreateJob("job-1", JobStatus.OPEN),
            CreateJob("job-2", JobStatus.PAUSED),
            CreateJob("job-3", JobStatus.CLOSED),
            CreateJob("job-4", JobStatus.CLOSED, true));
        await db.SaveChangesAsync();

        db.Applications.AddRange(
            new Application { ApplicationId = "app-1", CandidateId = "candidate", JobId = "job-1", Status = ApplicationStatus.APPLIED },
            new Application { ApplicationId = "app-2", CandidateId = "candidate", JobId = "job-3", Status = ApplicationStatus.REJECTED });
        await db.SaveChangesAsync();
    }

    private static Job CreateJob(string id, JobStatus status, bool deleted = false) => new()
    {
        JobId = id,
        Title = "HTTP Test Job " + id,
        Description = "Description",
        Requirements = "Requirements",
        Location = "Quy Nhon",
        Experience = "1 year",
        NumberOfPositions = 1,
        JobType = JobType.FULL_TIME,
        Deadline = DateTime.UtcNow.AddDays(30),
        CategoryId = "category-1",
        CompanyId = "company-1",
        RecruiterId = "recruiter",
        Status = status,
        DeletedAtUtc = deleted ? DateTime.UtcNow : null
    };

    [Fact]
    public async Task Statistics_WithRecruitmentData_ReturnsCorrectCounts()
    {
        await SeedRecruitmentDataAsync();
        using var response = await GetAsync(CreateToken("admin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(5L, root.GetProperty("totalUsers").GetInt64());
        Assert.Equal(2L, root.GetProperty("totalCandidates").GetInt64());
        Assert.Equal(2L, root.GetProperty("totalRecruiters").GetInt64());
        Assert.Equal(1L, root.GetProperty("totalCompanies").GetInt64());
        Assert.Equal(4L, root.GetProperty("totalJobs").GetInt64());
        Assert.Equal(2L, root.GetProperty("totalApplications").GetInt64());
    }

    [Fact]
    public async Task Statistics_AfterDatabaseUpdate_ReturnsFreshCounts()
    {
        await SeedRecruitmentDataAsync();
        var token = CreateToken("admin");

        using var before = await GetAsync(token);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using var beforeJson = JsonDocument.Parse(await before.Content.ReadAsStringAsync());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(CreateUser("new-candidate", "CANDIDATE"));
            db.Companies.Add(new Company { CompanyId = "company-2", Name = "New Company" });
            db.Jobs.Add(CreateJob("job-5", JobStatus.OPEN));
            await db.SaveChangesAsync();

            db.Applications.Add(new Application
            {
                ApplicationId = "app-3",
                CandidateId = "new-candidate",
                JobId = "job-5",
                Status = ApplicationStatus.APPLIED
            });
            await db.SaveChangesAsync();
        }

        using var after = await GetAsync(token);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        using var afterJson = JsonDocument.Parse(await after.Content.ReadAsStringAsync());

        var oldData = beforeJson.RootElement;
        var newData = afterJson.RootElement;
        foreach (var field in new[] { "totalUsers", "totalCandidates", "totalCompanies", "totalJobs", "totalApplications" })
        {
            Assert.Equal(oldData.GetProperty(field).GetInt64() + 1,
                newData.GetProperty(field).GetInt64());
        }
        Assert.Equal(oldData.GetProperty("totalRecruiters").GetInt64(),
            newData.GetProperty("totalRecruiters").GetInt64());
    }

    [Fact]
    public async Task Statistics_DatabaseFailure_Returns500WithoutFakeCounts()
    {
        var token = CreateToken("admin");
        using var before = await GetAsync(token);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE Jobs;";
            await command.ExecuteNonQueryAsync();
        }

        using var response = await GetAsync(token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("totalUsers", body);
        Assert.DoesNotContain("totalJobs", body);
        Assert.DoesNotContain("SQLite Error", body);
    }

    // TEST_METHODS
}
