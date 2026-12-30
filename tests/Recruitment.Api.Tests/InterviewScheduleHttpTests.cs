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
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

public sealed class InterviewScheduleHttpTests : IAsyncLifetime
{
    private const string AppRoute = "/api/recruiter/jobs/job-qa/applications/" + InterviewTestData.ApplicationId;
    private const string CreateRoute = AppRoute + "/interview";
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=True");
    private readonly InterviewTestClock _clock = new(InterviewTestData.Scheduled.AddMinutes(-10));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "SCRUM-219-interview-schedule-test-key-2026");
            builder.UseSetting("Jwt:Issuer", "RecruitmentApi");
            builder.UseSetting("Jwt:Audience", "RecruitmentClient");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                services.Remove(services.Single(service => service.ImplementationType == typeof(PasswordResetDeliveryWorker)));
            });
        });
        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();
        await InterviewTestData.SeedApplicationAsync(db);
        var app = await db.Applications.SingleAsync();
        app.Status = ApplicationStatus.SHORTLISTED;
        await db.SaveChangesAsync();
    }

    private object CreateBody(long version = 0, DateTimeOffset? scheduled = null) => new
    {
        scheduledAtUtc = (scheduled ?? InterviewTestData.Scheduled).ToString("O"),
        mode = "ONLINE", meetingLink = "https://meet.example.test/qa", expectedApplicationVersion = version
    };

    private object ScheduleBody(long version, DateTimeOffset scheduled, bool offline = false) => new
    {
        scheduledAtUtc = scheduled.ToString("O"), mode = offline ? "OFFLINE" : "ONLINE",
        meetingLink = offline ? null : "https://meet.example.test/qa", location = offline ? "QA Room" : null,
        expectedVersion = version
    };

    private async Task<HttpResponseMessage> SendAsync(string? userId, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (userId is not null)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == userId);
            var token = scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await _client.SendAsync(request);
    }

    private async Task<string> CreateAsync()
    {
        using var response = await SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = json.GetProperty("interviewId").GetString()!;
        Assert.NotEmpty(id);
        Assert.Equal(1L, json.GetProperty("scheduleVersion").GetInt64());
        Assert.Equal(1L, json.GetProperty("version").GetInt64());
        Assert.Equal("PENDING", json.GetProperty("confirmationStatus").GetString());
        Assert.NotNull(response.Headers.Location);
        return id;
    }

    private async Task AssertUnchangedAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var app = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.SHORTLISTED, app.Status);
        Assert.Equal(0L, app.StatusVersion);
        Assert.Empty(await db.Interviews.ToListAsync());
        Assert.Empty(await db.ApplicationStatusHistories.ToListAsync());
        Assert.Empty(await db.NotificationEvents.ToListAsync());
    }

    [Fact]
    public async Task CreateCommitsScheduleStatusHistoryAndExactlyTwoEvents()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var detail = await scope.ServiceProvider.GetRequiredService<RecruiterApplicationService>()
                .GetApplicationDetailAsync("owner", "job-qa", InterviewTestData.ApplicationId);
            Assert.True(detail!.CanScheduleInterview);
            Assert.Null(detail.InterviewId);
        }
        var id = await CreateAsync();
        using var duplicate = await SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var app = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.INTERVIEW, app.Status);
        Assert.Equal(1L, app.StatusVersion);
        Assert.Equal(id, (await db.Interviews.SingleAsync()).InterviewId);
        Assert.Single(await db.ApplicationStatusHistories.ToListAsync());
        var events = await db.NotificationEvents.ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Single(events.Where(e => e.Type == NotificationType.APPLICATION_STATUS_CHANGED));
        Assert.Equal(id, Assert.Single(events.Where(e => e.Type == NotificationType.INTERVIEW_SCHEDULED)).InterviewId);
        Assert.All(events, e => Assert.Equal("candidate", e.RecipientUserId));
        var updated = await verify.ServiceProvider.GetRequiredService<RecruiterApplicationService>()
            .GetApplicationDetailAsync("owner", "job-qa", InterviewTestData.ApplicationId);
        Assert.False(updated!.CanScheduleInterview);
        Assert.Equal(id, updated.InterviewId);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("candidate", 403)]
    [InlineData("admin", 403)]
    [InlineData("other", 404)]
    public async Task CreateRejectsUnauthorizedAndOutOfScope(string? actor, int status)
    {
        using var response = await SendAsync(actor, HttpMethod.Post, CreateRoute, CreateBody());
        Assert.Equal(status, (int)response.StatusCode);
        await AssertUnchangedAsync();
    }

    [Fact]
    public async Task StaleVersionAndNonFutureScheduleDoNotWrite()
    {
        using var stale = await SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody(1));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var past = await SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody(0, _clock.Now));
        Assert.Equal(HttpStatusCode.Conflict, past.StatusCode);
        await AssertUnchangedAsync();
    }

    [Fact]
    public async Task InvalidScheduleReturns400WithoutWrites()
    {
        using var response = await SendAsync("owner", HttpMethod.Post, CreateRoute,
            new { scheduledAtUtc = "2026-12-10T02:00:00", mode = "ONLINE", expectedApplicationVersion = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertUnchangedAsync();
    }

    [Fact]
    public async Task RescheduleResetsConfirmationAndNoOpDoesNotDuplicateEvent()
    {
        var id = await CreateAsync();
        var route = "/api/recruiter/interviews/" + id + "/schedule";
        using var confirmed = await SendAsync("candidate", HttpMethod.Patch, "/api/candidate/interviews/" + id + "/confirm",
            new { expectedScheduleVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        using var stale = await SendAsync("owner", HttpMethod.Patch, route, ScheduleBody(1, InterviewTestData.Scheduled.AddHours(1), true));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var changed = await SendAsync("owner", HttpMethod.Patch, route, ScheduleBody(2, InterviewTestData.Scheduled.AddHours(1), true));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var retry = await SendAsync("owner", HttpMethod.Patch, route, ScheduleBody(3, InterviewTestData.Scheduled.AddHours(1), true));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var oldConfirm = await SendAsync("candidate", HttpMethod.Patch, "/api/candidate/interviews/" + id + "/confirm",
            new { expectedScheduleVersion = 1 });
        Assert.Equal(HttpStatusCode.Conflict, oldConfirm.StatusCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Interviews.SingleAsync();
        Assert.Equal((2L, 3L), (row.ScheduleVersion, row.Version));
        Assert.Equal(InterviewConfirmationStatus.PENDING, row.ConfirmationStatus);
        Assert.Null(row.ConfirmedAtUtc);
        Assert.Null(row.MeetingLink);
        Assert.Equal("QA Room", row.Location);
        Assert.Equal(1L, (await db.Applications.SingleAsync()).StatusVersion);
        Assert.Single(await db.ApplicationStatusHistories.ToListAsync());
        Assert.Equal(3, await db.NotificationEvents.CountAsync());
        Assert.Single(await db.NotificationEvents.Where(e => e.Type == NotificationType.INTERVIEW_RESCHEDULED).ToListAsync());
    }

    [Fact]
    public async Task TerminalWorkflowRequiresRecordedResult()
    {
        var id = await CreateAsync();
        var body = new { expectedStatus = "INTERVIEW", targetStatus = "ACCEPTED", expectedVersion = 1 };
        using var blocked = await SendAsync("owner", HttpMethod.Patch, AppRoute + "/status", body);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        _clock.Now = InterviewTestData.Scheduled.AddMinutes(1);
        using var result = await SendAsync("owner", HttpMethod.Patch, "/api/recruiter/interviews/" + id + "/result",
            new { resultNote = "Pass", expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using var accepted = await SendAsync("owner", HttpMethod.Patch, AppRoute + "/status", body);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await using var verify = _factory.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        var app = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.ACCEPTED, app.Status);
        Assert.Equal(2L, app.StatusVersion);
        Assert.Equal(2, await db.ApplicationStatusHistories.CountAsync());
        Assert.Equal(3, await db.NotificationEvents.CountAsync());
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
