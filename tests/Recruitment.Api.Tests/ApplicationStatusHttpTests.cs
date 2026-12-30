using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

public sealed class ApplicationStatusHttpTests : IDisposable
{
    private const string Path = "/api/recruiter/jobs/job/applications/app/status";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ApplicationStatusHttpTests()
    {
        _connection.Open();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "Application-Status-HTTP-Test-Key-2026");
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
                var worker = services.FirstOrDefault(service => service.ImplementationType == typeof(PasswordResetDeliveryWorker));
                if (worker is not null) services.Remove(worker);
            });
        });

        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
        db.Users.AddRange(NewUser("recruiter", "RECRUITER"), NewUser("other", "RECRUITER"), NewUser("candidate", "CANDIDATE"), NewUser("admin", "ADMIN"));
        db.Jobs.Add(new Job
        {
            JobId = "job", Title = "QA Job", Description = "Description",
            Requirements = "Requirements", Location = "Quy Nhon", Experience = "1 year",
            NumberOfPositions = 1, JobType = JobType.FULL_TIME,
            Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
            CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
        });
        db.Applications.Add(new Application
        {
            ApplicationId = "app", CandidateId = "candidate", JobId = "job",
            Status = ApplicationStatus.APPLIED
        });
        db.SaveChanges();
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@qa.invalid",
        FullName = id, RoleId = role, AccountStatus = AccountStatus.ACTIVE,
        CompanyId = role == "RECRUITER" ? "co" : null, CreatedAtUtc = DateTime.UtcNow
    };

    private async Task<HttpResponseMessage> PatchAsync(string? userId, object body, string path = Path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, path);
        request.Content = JsonContent.Create(body);
        if (userId is not null)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == userId);
            var tokens = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateToken(user).AccessToken);
        }
        return await _client.SendAsync(request);
    }

    private static object Body(string expected = "APPLIED", string target = "UNDER_REVIEW", long version = 0)
        => new { expectedStatus = expected, targetStatus = target, expectedVersion = version };

    private async Task AssertDatabase(ApplicationStatus expected, int historyCount)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var application = await db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal(expected, application.Status);
        Assert.Equal((long)historyCount, application.StatusVersion);
        Assert.Equal(historyCount, await db.ApplicationStatusHistories.CountAsync());
        var events = await db.NotificationEvents.AsNoTracking().ToListAsync();
        Assert.Equal(historyCount, events.Count);
        Assert.Equal(historyCount, events.Select(e => e.EventId).Distinct().Count());
        for (long version = 1; version <= historyCount; version++)
        {
            var evt = Assert.Single(events.Where(e => e.EventId == NotificationEventKeys.ApplicationStatusChanged("app", version)));
            Assert.Equal("candidate", evt.RecipientUserId);
            Assert.Equal("app", evt.ApplicationId);
            Assert.Equal(NotificationType.APPLICATION_STATUS_CHANGED, evt.Type);
            using var payload = JsonDocument.Parse(evt.PayloadJson);
            Assert.Equal(version, payload.RootElement.GetProperty("statusVersion").GetInt64());
            Assert.Equal("QA Job", payload.RootElement.GetProperty("jobTitle").GetString());
            if (version == historyCount)
                Assert.Equal(expected.ToString(), payload.RootElement.GetProperty("status").GetString());
        }
        // Worker intentionally not registered in this review branch.
        Assert.Empty(await db.Notifications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task OwnerReview_Returns200AndPersistsHistory()
    {
        using var response = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("app", json.RootElement.GetProperty("applicationId").GetString());
        Assert.Equal("job", json.RootElement.GetProperty("jobId").GetString());
        Assert.Equal("APPLIED", json.RootElement.GetProperty("previousStatus").GetString());
        Assert.Equal("UNDER_REVIEW", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(1L, json.RootElement.GetProperty("statusVersion").GetInt64());
        Assert.Equal("recruiter", json.RootElement.GetProperty("changedByUserId").GetString());
        await AssertDatabase(ApplicationStatus.UNDER_REVIEW, 1);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("candidate", HttpStatusCode.Forbidden)]
    [InlineData("admin", HttpStatusCode.Forbidden)]
    [InlineData("other", HttpStatusCode.NotFound)]
    public async Task UnauthorizedRequests_DoNotChangeDatabase(string? userId, HttpStatusCode expected)
    {
        using var response = await PatchAsync(userId, Body());
        Assert.Equal(expected, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Theory]
    [InlineData("999")]
    [InlineData("INVALID")]
    [InlineData("")]
    public async Task InvalidStatus_Returns400(string target)
    {
        using var response = await PatchAsync("recruiter", Body(target: target));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task MissingRequiredField_Returns400()
    {
        using var response = await PatchAsync("recruiter", new { targetStatus = "UNDER_REVIEW" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task InvalidTransition_Returns409()
    {
        using var response = await PatchAsync("recruiter", Body(target: "ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task DuplicateRequest_Returns409AndKeepsOneHistory()
    {
        using var first = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertDatabase(ApplicationStatus.UNDER_REVIEW, 1);
    }

    [Theory]
    [InlineData("/api/recruiter/jobs/job/applications/missing/status")]
    [InlineData("/api/recruiter/jobs/missing/applications/app/status")]
    public async Task UnknownResource_Returns404(string path)
    {
        using var response = await PatchAsync("recruiter", Body(), path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task ReviewShortlistReject_CompleteWorkflow()
    {
        using var review = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        using var shortlist = await PatchAsync("recruiter", Body("UNDER_REVIEW", "SHORTLISTED", 1));
        Assert.Equal(HttpStatusCode.OK, shortlist.StatusCode);
        using var reject = await PatchAsync("recruiter", Body("SHORTLISTED", "REJECTED", 2));
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);
        using var reopen = await PatchAsync("recruiter", Body("REJECTED", "UNDER_REVIEW", 3));
        Assert.Equal(HttpStatusCode.Conflict, reopen.StatusCode);
        await AssertDatabase(ApplicationStatus.REJECTED, 3);
    }

    private async Task<JsonDocument> GetJsonAsync(string userId, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == userId);
        var tokens = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.CreateToken(user).AccessToken);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task AssertTrackingAsync(string expectedStatus, long expectedVersion)
    {
        using var candidateList = await GetJsonAsync("candidate", "/api/candidate/applications");
        var candidateItem = Assert.Single(candidateList.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("app", candidateItem.GetProperty("applicationId").GetString());
        Assert.Equal(expectedStatus, candidateItem.GetProperty("status").GetString());

        using var candidateDetail = await GetJsonAsync("candidate", "/api/candidate/applications/app");
        Assert.Equal(expectedStatus, candidateDetail.RootElement.GetProperty("status").GetString());

        using var recruiterList = await GetJsonAsync("recruiter", "/api/recruiter/jobs/job/applications");
        var recruiterItem = Assert.Single(recruiterList.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("app", recruiterItem.GetProperty("applicationId").GetString());
        Assert.Equal(expectedStatus, recruiterItem.GetProperty("status").GetString());
        Assert.Equal(expectedVersion, recruiterItem.GetProperty("statusVersion").GetInt64());

        using var recruiterDetail = await GetJsonAsync("recruiter", "/api/recruiter/jobs/job/applications/app");
        Assert.Equal(expectedStatus, recruiterDetail.RootElement.GetProperty("status").GetString());
        Assert.Equal(expectedVersion, recruiterDetail.RootElement.GetProperty("statusVersion").GetInt64());
    }

    [Fact]
    public async Task StatusTracking_AllReadEndpointsReflectLatestStatus()
    {
        await AssertTrackingAsync("APPLIED", 0);

        using var review = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        await AssertTrackingAsync("UNDER_REVIEW", 1);

        using var shortlist = await PatchAsync("recruiter", Body("UNDER_REVIEW", "SHORTLISTED", 1));
        Assert.Equal(HttpStatusCode.OK, shortlist.StatusCode);
        await AssertTrackingAsync("SHORTLISTED", 2);

        using var reject = await PatchAsync("recruiter", Body("SHORTLISTED", "REJECTED", 2));
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);
        await AssertTrackingAsync("REJECTED", 3);

        await AssertDatabase(ApplicationStatus.REJECTED, 3);
    }

    [Fact]
    public async Task StatusTracking_RecruiterFilterReflectsUpdatedStatus()
    {
        using var review = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);

        using var oldList = await GetJsonAsync("recruiter", "/api/recruiter/jobs/job/applications?status=APPLIED");
        Assert.Equal(0, oldList.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Empty(oldList.RootElement.GetProperty("items").EnumerateArray());

        using var newList = await GetJsonAsync("recruiter", "/api/recruiter/jobs/job/applications?status=UNDER_REVIEW");
        Assert.Equal(1, newList.RootElement.GetProperty("totalCount").GetInt32());
        var item = Assert.Single(newList.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("app", item.GetProperty("applicationId").GetString());
        Assert.Equal("UNDER_REVIEW", item.GetProperty("status").GetString());
    }

    [Fact]
    public async Task StatusTracking_ClosedJobStillAllowsReviewAndTracking()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.Jobs.SingleAsync();
            job.Status = JobStatus.CLOSED;
            await db.SaveChangesAsync();
        }

        using var review = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        await AssertTrackingAsync("UNDER_REVIEW", 1);
        await AssertDatabase(ApplicationStatus.UNDER_REVIEW, 1);
    }

    [Fact]
    public async Task MissingVersion_Returns400()
    {
        using var response = await PatchAsync("recruiter", new { expectedStatus = "APPLIED", targetStatus = "UNDER_REVIEW" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task NullVersion_Returns400()
    {
        using var response = await PatchAsync("recruiter", new { expectedStatus = "APPLIED", targetStatus = "UNDER_REVIEW", expectedVersion = (long?)null });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public async Task NegativeVersion_Returns400(long version)
    {
        using var response = await PatchAsync("recruiter", Body(version: version));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    public async Task FutureVersion_Returns409(long version)
    {
        using var response = await PatchAsync("recruiter", Body(version: version));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertDatabase(ApplicationStatus.APPLIED, 0);
    }

    [Fact]
    public async Task StaleVersionWithCorrectStatus_Returns409()
    {
        using var first = await PatchAsync("recruiter", Body());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var stale = await PatchAsync("recruiter", Body("UNDER_REVIEW", "SHORTLISTED", 0));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await AssertDatabase(ApplicationStatus.UNDER_REVIEW, 1);
        using var fresh = await PatchAsync("recruiter", Body("UNDER_REVIEW", "SHORTLISTED", 1));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        await AssertDatabase(ApplicationStatus.SHORTLISTED, 2);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
