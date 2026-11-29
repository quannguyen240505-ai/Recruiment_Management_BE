
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public class MyApplicationsHttpIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public MyApplicationsHttpIntegrationTests()
    {
        // SQLite in-memory: database riêng cho mỗi test.
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");

                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["Jwt:Key"] =
                                "SCRUM-183-Application-Tracking-Test-Key-2026",
                            ["Jwt:Issuer"] = "RecruitmentApi",
                            ["Jwt:Audience"] = "RecruitmentClient"
                        });
                });

                builder.ConfigureTestServices(services =>
                {
                    // Thay SQL Server bằng SQLite cho test.
                    services.RemoveAll<DbContextOptions<AppDbContext>>();
                    services.RemoveAll<AppDbContext>();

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

        SeedDatabase();
    }

    private void SeedDatabase()
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        db.Database.EnsureCreated();

        db.Companies.Add(new Company
        {
            CompanyId = "COMP-01",
            Name = "Test Company"
        });

        db.Categories.Add(new Category
        {
            CategoryId = "CAT-01",
            Name = "Information Technology"
        });

        // Tạo 1 Recruiter và 3 Candidate.
        db.Users.AddRange(
            new User
            {
                UserId = "REC-01",
                Username = "recruiter-test",
                Email = "recruiter@test.com",
                FullName = "Recruiter Test",
                RoleId = "RECRUITER",
                CompanyId = "COMP-01"
            },
            new User
            {
                UserId = "CAN-01",
                Username = "candidate-a",
                Email = "candidate-a@test.com",
                FullName = "Candidate A",
                RoleId = "CANDIDATE"
            },
            new User
            {
                UserId = "CAN-02",
                Username = "candidate-b",
                Email = "candidate-b@test.com",
                FullName = "Candidate B",
                RoleId = "CANDIDATE"
            },
            new User
            {
                UserId = "CAN-EMPTY",
                Username = "candidate-empty",
                Email = "candidate-empty@test.com",
                FullName = "Candidate Empty",
                RoleId = "CANDIDATE"
            }
        );

        db.SaveChanges();

        db.Jobs.AddRange(
            CreateJob("JOB-01", "Backend Developer"),
            CreateJob("JOB-02", "Frontend Developer")
        );

        db.SaveChanges();

        // Candidate A có 2 Application.
        // Candidate B có 1 Application.
        // Candidate Empty chưa ứng tuyển.
        db.Applications.AddRange(
            new Application
            {
                ApplicationId = "APP-A1",
                CandidateId = "CAN-01",
                JobId = "JOB-01",
                CvId = "CV-A1",
                CoverLetter = "Backend application",
                Status = ApplicationStatus.APPLIED,
                AppliedAtUtc = new DateTime(
                    2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new Application
            {
                ApplicationId = "APP-A2",
                CandidateId = "CAN-01",
                JobId = "JOB-02",
                CvId = "CV-A2",
                CoverLetter = "Frontend application",
                Status = ApplicationStatus.SHORTLISTED,
                AppliedAtUtc = new DateTime(
                    2026, 11, 3, 0, 0, 0, DateTimeKind.Utc)
            },
            new Application
            {
                ApplicationId = "APP-B1",
                CandidateId = "CAN-02",
                JobId = "JOB-01",
                CvId = "CV-B1",
                Status = ApplicationStatus.UNDER_REVIEW,
                AppliedAtUtc = new DateTime(
                    2026, 11, 2, 0, 0, 0, DateTimeKind.Utc)
            }
        );

        db.SaveChanges();
    }

    private static Job CreateJob(string jobId, string title)
    {
        return new Job
        {
            JobId = jobId,
            Title = title,
            Description = "Job description",
            Requirements = "Programming skills",
            Location = "Ho Chi Minh City",
            Experience = "2 years",
            NumberOfPositions = 2,
            RecruiterId = "REC-01",
            CompanyId = "COMP-01",
            CategoryId = "CAT-01",
            Status = JobStatus.OPEN,
            Deadline = DateTime.UtcNow.AddDays(30)
        };
    }

    // Tạo JWT thông qua service thật của Backend.
    private string CreateToken(string userId)
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var user = db.Users
            .AsNoTracking()
            .Single(x => x.UserId == userId);

        var tokenService = scope.ServiceProvider
            .GetRequiredService<JwtTokenService>();

        return tokenService.CreateToken(user).AccessToken;
    }

    // Gửi request GET qua HTTP TestServer.
    private async Task<HttpResponseMessage> GetAsync(
        string path,
        string? userId = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, path);

        if (userId != null)
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer", CreateToken(userId));
        }

        return await _client.SendAsync(request);
    }

    // TEST 1: Guest không được xem lịch sử ứng tuyển.
    [Fact]
    public async Task Guest_List_Returns401()
    {
        using var response = await GetAsync(
            "/api/candidate/applications");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TEST 2: Recruiter không được xem API Candidate.
    [Fact]
    public async Task Recruiter_List_Returns403()
    {
        using var response = await GetAsync(
            "/api/candidate/applications", "REC-01");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    // TEST 3: Candidate A chỉ thấy Application của mình.
    [Fact]
    public async Task CandidateA_List_ReturnsOnlyOwnApplications()
    {
        using var response = await GetAsync(
            "/api/candidate/applications", "CAN-01");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal(2, data.TotalCount);
        Assert.Equal(2, data.Items.Count);

        Assert.All(data.Items, item =>
            Assert.StartsWith("APP-A", item.ApplicationId));

        Assert.DoesNotContain(data.Items,
            item => item.ApplicationId == "APP-B1");
    }

    // TEST 4: Candidate B không thấy đơn của A.
    [Fact]
    public async Task CandidateB_List_ReturnsOnlyOwnApplication()
    {
        using var response = await GetAsync(
            "/api/candidate/applications", "CAN-02");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal(1, data.TotalCount);

        var item = Assert.Single(data.Items);
        Assert.Equal("APP-B1", item.ApplicationId);
        Assert.Equal("UNDER_REVIEW", item.Status);
    }

    // TEST 5: Candidate chưa ứng tuyển nhận danh sách rỗng.
    [Fact]
    public async Task EmptyCandidate_List_Returns200AndEmptyItems()
    {
        using var response = await GetAsync(
            "/api/candidate/applications", "CAN-EMPTY");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Empty(data.Items);
        Assert.Equal(0, data.TotalCount);
        Assert.Equal(1, data.Page);
        Assert.Equal(10, data.PageSize);
    }

    // TEST 6: API trả thông tin Job, Company và trạng thái.
    [Fact]
    public async Task List_ReturnsCorrectJobCompanyAndStatus()
    {
        using var response = await GetAsync(
            "/api/candidate/applications", "CAN-01");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationsResponse>();

        Assert.NotNull(data);

        var item = Assert.Single(data.Items,
            x => x.ApplicationId == "APP-A1");

        Assert.Equal("Backend Developer", item.JobTitle);
        Assert.Equal("Test Company", item.CompanyName);
        Assert.Equal("CV-A1", item.CvId);
        Assert.Equal("APPLIED", item.Status);
    }

    // TEST 7: Danh sách có phân trang, mới nhất trước.
    [Fact]
    public async Task List_Pagination_ReturnsCorrectPage()
    {
        using var response = await GetAsync(
            "/api/candidate/applications?page=2&pageSize=1",
            "CAN-01");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationsResponse>();

        Assert.NotNull(data);
        Assert.Equal(2, data.TotalCount);
        Assert.Equal(2, data.Page);
        Assert.Equal(1, data.PageSize);

        var item = Assert.Single(data.Items);
        Assert.Equal("APP-A1", item.ApplicationId);
    }

    // TEST 8: Phân trang sai phải trả 400.
    [Theory]
    [InlineData("?page=0&pageSize=10")]
    [InlineData("?page=-1&pageSize=10")]
    [InlineData("?page=1&pageSize=0")]
    [InlineData("?page=1&pageSize=101")]
    public async Task List_InvalidPagination_Returns400(
        string query)
    {
        using var response = await GetAsync(
            "/api/candidate/applications" + query,
            "CAN-01");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);
    }

    // TEST 9: Candidate xem chi tiết đơn của mình.
    [Fact]
    public async Task CandidateA_Detail_Returns200()
    {
        using var response = await GetAsync(
            "/api/candidate/applications/APP-A2",
            "CAN-01");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var data = await response.Content
            .ReadFromJsonAsync<MyApplicationDetailResponse>();

        Assert.NotNull(data);
        Assert.Equal("APP-A2", data.ApplicationId);
        Assert.Equal("Frontend Developer", data.JobTitle);
        Assert.Equal("SHORTLISTED", data.Status);
        Assert.Equal("Frontend application", data.CoverLetter);
    }

    // TEST 10: Candidate B không xem được chi tiết đơn A.
    [Fact]
    public async Task CandidateB_ForeignDetail_Returns404()
    {
        using var response = await GetAsync(
            "/api/candidate/applications/APP-A1",
            "CAN-02");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 11: Application không tồn tại trả 404.
    [Fact]
    public async Task MissingApplication_Detail_Returns404()
    {
        using var response = await GetAsync(
            "/api/candidate/applications/NOT-EXIST",
            "CAN-01");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 12: Guest không được xem chi tiết.
    [Fact]
    public async Task Guest_Detail_Returns401()
    {
        using var response = await GetAsync(
            "/api/candidate/applications/APP-A1");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TEST 13: Recruiter không được xem chi tiết.
    [Fact]
    public async Task Recruiter_Detail_Returns403()
    {
        using var response = await GetAsync(
            "/api/candidate/applications/APP-A1",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
