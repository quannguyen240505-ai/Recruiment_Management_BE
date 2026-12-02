using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Xunit;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public class RecruiterApplicationsIntegrationTests
    : IAsyncLifetime
{
    private const string JwtKey =
        "SCRUM187-TestOnly-Jwt-Key-2026-NotForProduction";

    private const string JwtIssuer = "RecruitmentApi";
    private const string JwtAudience = "RecruitmentClient";

    private const string BaseUrl =
        "/api/recruiter/jobs";

    private SqliteConnection _connection = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection(
            "Data Source=:memory:");

        await _connection.OpenAsync();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");

                builder.UseSetting("Jwt:Key", JwtKey);
                builder.UseSetting("Jwt:Issuer", JwtIssuer);
                builder.UseSetting("Jwt:Audience", JwtAudience);

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<AppDbContext>();

                    services.RemoveAll<
                        DbContextOptions<AppDbContext>>();

                    services.RemoveAll<DbContextOptions>();

                    services.AddDbContext<AppDbContext>(
                        options => options.UseSqlite(_connection));
                });
            });

        _client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

        using var scope = _factory.Services.CreateScope();

        var context = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        await context.Database.EnsureCreatedAsync();

        await SeedDataAsync(context);
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        _factory?.Dispose();

        if (_connection != null)
        {
            await _connection.DisposeAsync();
        }
    }

    private static async Task SeedDataAsync(
        AppDbContext context)
    {
        context.Companies.Add(new Company
        {
            CompanyId = "COMP-01",
            Name = "Integration Test Company"
        });

        context.Categories.Add(new Category
        {
            CategoryId = "CAT-01",
            Name = "IT"
        });

        context.Users.AddRange(
            CreateUser("R1", "RECRUITER"),
            CreateUser("R2", "RECRUITER"),
            CreateUser("C1", "CANDIDATE"),
            CreateUser("C2", "CANDIDATE")
        );

        await context.SaveChangesAsync();

        context.Jobs.AddRange(
            CreateJob("J1", "R1"),
            CreateJob("J2", "R2"),
            CreateJob("J3", "R1")
        );

        await context.SaveChangesAsync();

        context.Applications.AddRange(
            new Application
            {
                ApplicationId = "A1",
                CandidateId = "C1",
                JobId = "J1",
                CvId = "CV-01",
                Status = ApplicationStatus.APPLIED,
                CoverLetter = "Test cover letter",
                AppliedAtUtc = new DateTime(
                    2026, 1, 1, 8, 0, 0,
                    DateTimeKind.Utc)
            },

            new Application
            {
                ApplicationId = "A2",
                CandidateId = "C2",
                JobId = "J1",
                CvId = "CV-02",
                Status = ApplicationStatus.UNDER_REVIEW,
                AppliedAtUtc = new DateTime(
                    2026, 1, 2, 8, 0, 0,
                    DateTimeKind.Utc)
            },

            new Application
            {
                ApplicationId = "A3",
                CandidateId = "C1",
                JobId = "J2",
                CvId = "CV-03",
                Status = ApplicationStatus.APPLIED
            }
        );

        await context.SaveChangesAsync();
    }

    private static User CreateUser(
        string id,
        string role)
    {
        return new User
        {
            UserId = id,
            Username = id.ToLowerInvariant(),
            Email = $"{id.ToLowerInvariant()}@example.com",
            FullName = $"Test User {id}",
            PhoneNumber = "0912345678",
            RoleId = role,
            AccountStatus = AccountStatus.ACTIVE,
            CompanyId = role == "RECRUITER"
                ? "COMP-01"
                : null
        };
    }

    private static Job CreateJob(
        string id,
        string recruiterId)
    {
        return new Job
        {
            JobId = id,
            RecruiterId = recruiterId,
            CompanyId = "COMP-01",
            CategoryId = "CAT-01",
            Title = $"Test Job {id}",
            Description = "Test Description",
            Requirements = "Test Requirements",
            Location = "Vietnam",
            Experience = "1 year",
            JobType = JobType.FULL_TIME,
            Status = JobStatus.OPEN,
            NumberOfPositions = 1,
            Deadline = DateTime.UtcNow.AddDays(30)
        };
    }

    private string CreateToken(
    string userId,
    string role,
    bool expired = false,
    string? signingKey = null)
    {
        using var scope = _factory.Services.CreateScope();

        var context = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var user = context.Users.AsNoTracking()
            .Single(u => u.UserId == userId);

        var jwtService = scope.ServiceProvider
            .GetRequiredService<JwtTokenService>();

        var validToken = jwtService.CreateToken(user).AccessToken;

        // JWT hợp lệ được tạo bằng service thực tế.
        if (!expired && signingKey == null)
        {
            return validToken;
        }

        // Giữ các trường hợp kiểm thử JWT hết hạn
        // và chữ ký không hợp lệ.
        var handler = new JwtSecurityTokenHandler();
        var originalToken = handler.ReadJwtToken(validToken);

        var claims = originalToken.Claims
            .Where(c => c.Type != "exp"
                     && c.Type != "nbf"
                     && c.Type != "iat"
                     && c.Type != "iss"
                     && c.Type != "aud")
            .ToArray();

        var key = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(signingKey ?? JwtKey));

        var credentials = new SigningCredentials(
            key,
            SecurityAlgorithms.HmacSha256);

        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: JwtIssuer,
            audience: JwtAudience,
            claims: claims,
            notBefore: expired
                ? now.AddHours(-2)
                : now.AddMinutes(-1),
            expires: expired
                ? now.AddHours(-1)
                : now.AddMinutes(30),
            signingCredentials: credentials);

        return handler.WriteToken(token);
    }

    private void Authenticate(
        string userId = "R1",
        string role = "RECRUITER",
        bool expired = false,
        string? signingKey = null)
    {
        var token = CreateToken(
            userId,
            role,
            expired,
            signingKey);

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                token);
    }

    // TC01: Authenticated recruiter can get applications
    [Fact]
    public async Task GetApplications_Recruiter_Returns200()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<RecruiterApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal("J1", data.JobId);
        Assert.Equal(2, data.TotalCount);
        Assert.Equal(2, data.Items.Count);
        Assert.Equal("A2", data.Items[0].ApplicationId);
        Assert.Equal("A1", data.Items[1].ApplicationId);
    }

    // TC02: Anonymous request
    [Fact]
    public async Task GetApplications_Guest_Returns401()
    {
        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TC03: Candidate role is forbidden
    [Fact]
    public async Task GetApplications_Candidate_Returns403()
    {
        Authenticate("C1", "CANDIDATE");

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    // TC04: Access another recruiter's job
    [Fact]
    public async Task GetApplications_ForeignJob_Returns404()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J2/applications");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TC05: Search by candidate email
    [Fact]
    public async Task GetApplications_Search_ReturnsMatchingItem()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications?search=c1%40example.com");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<RecruiterApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal(1, data.TotalCount);

        Assert.Equal(
            "A1",
            Assert.Single(data.Items).ApplicationId);
    }

    // TC06: Filter application status
    [Fact]
    public async Task GetApplications_StatusFilter_ReturnsMatchingItem()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications?status=UNDER_REVIEW");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<RecruiterApplicationsResponse>();

        Assert.NotNull(data);

        Assert.Equal(
            "A2",
            Assert.Single(data.Items).ApplicationId);
    }

    // TC07: Pagination
    [Fact]
    public async Task GetApplications_Pagination_ReturnsCorrectPage()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications?page=2&pageSize=1");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<RecruiterApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal(2, data.Page);
        Assert.Equal(1, data.PageSize);
        Assert.Equal(2, data.TotalCount);
        Assert.Equal(2, data.TotalPages);

        Assert.Equal(
            "A1",
            Assert.Single(data.Items).ApplicationId);
    }

    // TC08: Invalid request parameters
    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("status=INVALID")]
    [InlineData("page=abc")]
    public async Task GetApplications_InvalidQuery_Returns400(
        string query)
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications?{query}");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);
    }

    // TC09: Empty job
    [Fact]
    public async Task GetApplications_EmptyJob_Returns200()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J3/applications");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<RecruiterApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Empty(data.Items);
        Assert.Equal(0, data.TotalCount);
    }

    // TC10: Get application detail
    [Fact]
    public async Task GetApplicationDetail_Returns200()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications/A1");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<
                RecruiterApplicationDetailResponse>();

        Assert.NotNull(data);
        Assert.Equal("A1", data.ApplicationId);
        Assert.Equal("J1", data.JobId);
        Assert.Equal("C1", data.CandidateId);
        Assert.Equal("CV-01", data.CvId);
        Assert.Equal("Test cover letter", data.CoverLetter);
        Assert.Equal("APPLIED", data.Status);
    }

    // TC11: Unknown application
    [Fact]
    public async Task GetApplicationDetail_Unknown_Returns404()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications/UNKNOWN");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TC12: Application belongs to another recruiter
    [Fact]
    public async Task GetApplicationDetail_ForeignJob_Returns404()
    {
        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J2/applications/A3");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TC13: Guest cannot view application detail
    [Fact]
    public async Task GetApplicationDetail_Guest_Returns401()
    {
        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications/A1");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TC14: Candidate cannot view application detail
    [Fact]
    public async Task GetApplicationDetail_Candidate_Returns403()
    {
        Authenticate("C1", "CANDIDATE");

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications/A1");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    // TC15: Expired JWT token
    [Fact]
    public async Task GetApplications_ExpiredToken_Returns401()
    {
        Authenticate(expired: true);

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TC16: Invalid JWT signature
    [Fact]
    public async Task GetApplications_InvalidSignature_Returns401()
    {
        Authenticate(
            signingKey:
            "Invalid-Signing-Key-SCRUM187-Testing-Only-2026");

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TC17: Locked recruiter
    [Fact]
    public async Task GetApplications_LockedRecruiter_Returns403()
    {
        using var scope = _factory.Services.CreateScope();

        var context = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var recruiter = await context.Users.FindAsync("R1");

        Assert.NotNull(recruiter);

        recruiter.AccountStatus = AccountStatus.LOCKED;

        await context.SaveChangesAsync();

        Authenticate();

        var response = await _client.GetAsync(
            $"{BaseUrl}/J1/applications");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }
}
