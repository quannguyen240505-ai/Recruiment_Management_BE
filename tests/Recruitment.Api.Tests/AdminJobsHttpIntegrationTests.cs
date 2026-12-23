using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

[Collection("Favorite SQL Server QA")]
public class AdminJobsHttpIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly WebApplicationFactory<FavoriteJobsController> _factory;
    private readonly HttpClient _client;

    public AdminJobsHttpIntegrationTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _factory = FavoriteHttpQaHost.Create(options => options.UseSqlite(_connection));
        _client = FavoriteHttpQaHost.Start(_factory);
        SeedDatabase();
    }

    private static User NewUser(string id, string role, string? company = null, AccountStatus status = AccountStatus.ACTIVE)
        => new User
        {
            UserId = id, Username = id, Email = id + "@example.test",
            FullName = id, RoleId = role, CompanyId = company, AccountStatus = status
        };

    private static Job NewJob(string id, string title, string recruiter, string company, JobStatus status, bool deleted = false)
        => new Job
        {
            JobId = id, Title = title, Description = "Description",
            Requirements = "CSharp", Location = "Quy Nhon", Experience = "2 years",
            NumberOfPositions = 2, JobType = JobType.FULL_TIME,
            CategoryId = "CAT-01", RecruiterId = recruiter, CompanyId = company,
            Status = status, Deadline = DateTime.UtcNow.AddDays(30),
            CreatedAt = new DateTime(2026, 1, 1),
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };

    private void SeedDatabase()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.IsSqlite());
        db.Database.EnsureCreated();
        db.Companies.AddRange(
            new Company { CompanyId = "CO-01", Name = "Alpha Technology" },
            new Company { CompanyId = "CO-02", Name = "Beta Software" });
        db.Categories.Add(new Category { CategoryId = "CAT-01", Name = "IT" });
        db.Users.AddRange(
            NewUser("ADMIN-01", "ADMIN"),
            NewUser("ADMIN-02", "ADMIN"),
            NewUser("ADMIN-LOCKED", "ADMIN", status: AccountStatus.LOCKED),
            NewUser("ADMIN-DISABLED", "ADMIN", status: AccountStatus.DISABLED),
            NewUser("REC-01", "RECRUITER", "CO-01"),
            NewUser("REC-02", "RECRUITER", "CO-02"),
            NewUser("CAN-01", "CANDIDATE"));
        var deletedAdmin = NewUser("ADMIN-DELETED", "ADMIN");
        deletedAdmin.DeletedAtUtc = DateTime.UtcNow;
        db.Users.Add(deletedAdmin);
        db.Jobs.AddRange(
            NewJob("JOB-01", "Backend Developer", "REC-01", "CO-01", JobStatus.OPEN),
            NewJob("JOB-02", "Frontend Developer", "REC-02", "CO-02", JobStatus.PAUSED),
            NewJob("JOB-03", "QA Engineer", "REC-02", "CO-02", JobStatus.CLOSED),
            NewJob("JOB-04", "Deleted Job", "REC-01", "CO-01", JobStatus.OPEN, true));
        db.SaveChanges();
    }

    private string CreateToken(string userId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.AsNoTracking().Single(u => u.UserId == userId);
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? userId = "ADMIN-01", object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (userId != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(userId));
        if (body != null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> CloseAsync(string jobId, string expected, string? userId = "ADMIN-01")
        => SendAsync(HttpMethod.Patch, $"/api/admin/jobs/{jobId}/close", userId, new { expectedStatus = expected });

    private async Task<JobStatus> ReadStatusAsync(string jobId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Jobs.AsNoTracking().Where(j => j.JobId == jobId).Select(j => j.Status).SingleAsync();
    }

    [Fact]
    public async Task Guest_CannotAccessAdminEndpoints()
    {
        using var list = await SendAsync(HttpMethod.Get, "/api/admin/jobs", null);
        using var detail = await SendAsync(HttpMethod.Get, "/api/admin/jobs/JOB-01", null);
        using var close = await CloseAsync("JOB-01", "OPEN", null);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, detail.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, close.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("REC-01")]
    [InlineData("REC-02")]
    [InlineData("CAN-01")]
    [InlineData("ADMIN-LOCKED")]
    [InlineData("ADMIN-DISABLED")]
    [InlineData("ADMIN-DELETED")]
    public async Task UnauthorizedAccount_CannotAccessAdminEndpoints(string userId)
    {
        using var list = await SendAsync(HttpMethod.Get, "/api/admin/jobs", userId);
        using var detail = await SendAsync(HttpMethod.Get, "/api/admin/jobs/JOB-01", userId);
        using var close = await CloseAsync("JOB-01", "OPEN", userId);
        // The integrated JWT validator rejects inactive/deleted accounts before authorization.
        var expected = userId.StartsWith("ADMIN-", StringComparison.Ordinal)
            ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
        Assert.Equal(expected, list.StatusCode);
        Assert.Equal(expected, detail.StatusCode);
        Assert.Equal(expected, close.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task InvalidJwt_Returns401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-token");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_ListJobs_ReturnsAllCompanies()
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/admin/jobs");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PagedResult<JobSummaryResponse>>();
        Assert.NotNull(body);
        Assert.Equal(3, body.TotalCount);
        Assert.Equal(3, body.Items.Count());
        Assert.Contains(body.Items, j => j.CompanyName == "Alpha Technology");
        Assert.Contains(body.Items, j => j.CompanyName == "Beta Software");
        Assert.DoesNotContain(body.Items, j => j.JobId == "JOB-04");
    }

    [Theory]
    [InlineData("search=backend", "JOB-01")]
    [InlineData("status=PAUSED", "JOB-02")]
    [InlineData("search=Beta%20Software&status=CLOSED", "JOB-03")]
    public async Task Admin_SearchAndFilter_ReturnsExpectedJob(string query, string jobId)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/admin/jobs?" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PagedResult<JobSummaryResponse>>();
        Assert.NotNull(body);
        Assert.Equal(1, body.TotalCount);
        Assert.Equal(jobId, Assert.Single(body.Items).JobId);
    }

    [Fact]
    public async Task Admin_Pagination_ReturnsExpectedPage()
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/admin/jobs?page=2&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PagedResult<JobSummaryResponse>>();
        Assert.NotNull(body);
        Assert.Equal(3, body.TotalCount);
        Assert.Equal(2, body.Page);
        Assert.Equal(1, body.PageSize);
        Assert.Equal("JOB-02", Assert.Single(body.Items).JobId);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("status=999")]
    [InlineData("page=abc")]
    public async Task InvalidQuery_Returns400(string query)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/admin/jobs?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("JOB-01", "OPEN")]
    [InlineData("JOB-02", "PAUSED")]
    [InlineData("JOB-03", "CLOSED")]
    public async Task Admin_ReadDetail_Returns200(string jobId, string status)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/admin/jobs/" + jobId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobDetailResponse>();
        Assert.NotNull(body);
        Assert.Equal(jobId, body.JobId);
        Assert.Equal(status, body.Status);
        Assert.NotNull(body.Company);
    }

    [Theory]
    [InlineData("JOB-04")]
    [InlineData("UNKNOWN")]
    public async Task MissingOrDeletedJob_Returns404(string jobId)
    {
        using var detail = await SendAsync(HttpMethod.Get, "/api/admin/jobs/" + jobId);
        using var close = await CloseAsync(jobId, "OPEN");
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, close.StatusCode);
    }

    [Theory]
    [InlineData("JOB-01", "OPEN")]
    [InlineData("JOB-02", "PAUSED")]
    public async Task Admin_CloseJob_PersistsClosed(string jobId, string expected)
    {
        using var response = await CloseAsync(jobId, expected);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CloseJobResponse>();
        Assert.NotNull(body);
        Assert.Equal(jobId, body.JobId);
        Assert.Equal("CLOSED", body.Status);
        Assert.False(body.AlreadyClosed);
        Assert.Equal(JobStatus.CLOSED, await ReadStatusAsync(jobId));
    }

    [Fact]
    public async Task Admin_CloseTwice_IsIdempotent()
    {
        using var first = await CloseAsync("JOB-01", "OPEN");
        using var second = await CloseAsync("JOB-01", "OPEN", "ADMIN-02");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<CloseJobResponse>();
        var secondBody = await second.Content.ReadFromJsonAsync<CloseJobResponse>();
        Assert.NotNull(firstBody);
        Assert.NotNull(secondBody);
        Assert.False(firstBody.AlreadyClosed);
        Assert.True(secondBody.AlreadyClosed);
        Assert.Equal(JobStatus.CLOSED, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("JOB-01", "PAUSED", JobStatus.OPEN)]
    [InlineData("JOB-02", "OPEN", JobStatus.PAUSED)]
    public async Task StaleStatus_Returns409WithoutMutation(string jobId, string expected, JobStatus actual)
    {
        using var response = await CloseAsync(jobId, expected);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(actual, await ReadStatusAsync(jobId));
    }

    [Theory]
    [InlineData("INVALID")]
    [InlineData("0")]
    [InlineData("")]
    public async Task InvalidExpectedStatus_Returns400(string expected)
    {
        using var response = await CloseAsync("JOB-01", expected);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task MissingExpectedStatus_Returns400()
    {
        using var response = await SendAsync(HttpMethod.Patch, "/api/admin/jobs/JOB-01/close", body: new { unrelated = "OPEN" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task MissingBodyAndContentType_Returns415()
    {
        using var response = await SendAsync(HttpMethod.Patch, "/api/admin/jobs/JOB-01/close");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task EmptyJsonBody_Returns400()
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/jobs/JOB-01/close");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("ADMIN-01"));
        request.Content = new StringContent("", System.Text.Encoding.UTF8, "application/json");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
