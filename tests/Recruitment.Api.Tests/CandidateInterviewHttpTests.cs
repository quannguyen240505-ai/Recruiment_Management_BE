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
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Tests;

public sealed class CandidateInterviewHttpTests : IAsyncLifetime
{
    private const string ListRoute = "/api/candidate/interviews";
    private const string DetailRoute = ListRoute + "/" + InterviewTestData.InterviewId;
    private const string ConfirmRoute = DetailRoute + "/confirm";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly InterviewTestClock _clock = new(InterviewTestData.Scheduled.AddMinutes(-1));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "SCRUM-222-interview-confirm-test-key-2026");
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
        db.Users.Add(new User
        {
            UserId = "candidate-other", Username = "candidate-other", FullName = "Other candidate",
            Email = "candidate-other@example.test", RoleId = "CANDIDATE"
        });
        db.Interviews.Add(InterviewTestData.NewInterview());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OwnListAndDetailReturnScheduleWithoutInternalNotes()
    {
        await ChangeAsync(row => { row.ResultNote = "private recruiter note"; row.ResultRecordedAtUtc = _clock.Now.UtcDateTime; });
        using var list = await SendAsync("candidate", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var json = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, json.GetProperty("page").GetInt32());
        Assert.Equal(10, json.GetProperty("pageSize").GetInt32());
        AssertSchedule(json.GetProperty("items")[0]);
        using var detail = await SendAsync("candidate", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        AssertSchedule(await detail.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Fact]
    public async Task OtherCandidateListIsEmptyAndCannotReadOrConfirm()
    {
        using var list = await SendAsync("candidate-other", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var json = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, json.GetProperty("totalCount").GetInt32());
        Assert.Empty(json.GetProperty("items").EnumerateArray());
        using var detail = await SendAsync("candidate-other", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        using var confirm = await ConfirmAsync("candidate-other", 1);
        Assert.Equal(HttpStatusCode.NotFound, confirm.StatusCode);
        await AssertPendingAsync();
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("owner", 403)]
    [InlineData("admin", 403)]
    public async Task GuestAndWrongRolesAreRejectedOnAllEndpoints(string? userId, int expected)
    {
        using var list = await SendAsync(userId, HttpMethod.Get, ListRoute);
        using var detail = await SendAsync(userId, HttpMethod.Get, DetailRoute);
        using var confirm = await ConfirmAsync(userId, 1);
        Assert.Equal(expected, (int)list.StatusCode);
        Assert.Equal(expected, (int)detail.StatusCode);
        Assert.Equal(expected, (int)confirm.StatusCode);
        await AssertPendingAsync();
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("page=abc")]
    public async Task InvalidPaginationReturns400(string query)
    {
        using var response = await SendAsync("candidate", HttpMethod.Get, ListRoute + "?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FarPageIsEmptyAndDoesNotOverflow()
    {
        using var response = await SendAsync("candidate", HttpMethod.Get, ListRoute + "?page=2147483647&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("totalCount").GetInt32());
        Assert.Empty(json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ListOrdersByTimeThenIdAndPaginates()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (id, time) in new[] { ("z-early", InterviewTestData.Scheduled.AddHours(-1)), ("a-tie", InterviewTestData.Scheduled) })
            {
                db.Jobs.Add(new Job { JobId = "job-" + id, RecruiterId = "owner", CompanyId = "company-qa",
                    CategoryId = "category-qa", Title = id, Status = JobStatus.CLOSED, Deadline = time.UtcDateTime });
                db.Applications.Add(new Application { ApplicationId = "app-" + id, CandidateId = "candidate",
                    JobId = "job-" + id, Status = ApplicationStatus.INTERVIEW, AppliedAtUtc = time.AddDays(-1).UtcDateTime });
                var row = InterviewTestData.NewInterview();
                row.InterviewId = id;
                row.ApplicationId = "app-" + id;
                row.ScheduledAtUtc = time.UtcDateTime;
                db.Interviews.Add(row);
            }
            await db.SaveChangesAsync();
        }
        using var first = await SendAsync("candidate", HttpMethod.Get, ListRoute + "?page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var json = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, json.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { "z-early", "a-tie" }, json.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("interviewId").GetString()).ToArray());
        using var second = await SendAsync("candidate", HttpMethod.Get, ListRoute + "?page=2&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var next = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(InterviewTestData.InterviewId, next.GetProperty("items")[0].GetProperty("interviewId").GetString());
        Assert.Equal(1, next.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task ConfirmPersistsAndRepeatIsIdempotentBeforeCutoff()
    {
        var confirmedAt = _clock.Now;
        using var first = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var json = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CONFIRMED", json.GetProperty("confirmationStatus").GetString());
        Assert.Equal(confirmedAt, json.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        _clock.Now = InterviewTestData.Scheduled.AddSeconds(-30);
        using var repeated = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var repeatedJson = await repeated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(confirmedAt, repeatedJson.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        using var read = await SendAsync("candidate", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("CONFIRMED", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("confirmationStatus").GetString());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Interviews.SingleAsync();
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, row.ConfirmationStatus);
        Assert.Equal(confirmedAt.UtcDateTime, row.ConfirmedAtUtc);
        Assert.Equal(confirmedAt.UtcDateTime, row.UpdatedAtUtc);
        Assert.Equal((1L, 2L), (row.ScheduleVersion, row.Version));
        Assert.Equal(ApplicationStatus.INTERVIEW, (await db.Applications.SingleAsync()).Status);
        Assert.Empty(await db.NotificationEvents.ToListAsync());
        Assert.Empty(await db.ApplicationStatusHistories.ToListAsync());
        // Recruiter-side read endpoint is SCRUM-225; state is verified in the shared database.
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ConfirmedRetryAtOrAfterScheduledTimeReturns409WithoutMutation(int minutes)
    {
        var confirmedAt = _clock.Now;
        using var first = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        _clock.Now = InterviewTestData.Scheduled.AddMinutes(minutes);
        using var repeated = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal("INTERVIEW_ALREADY_STARTED",
            (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var read = await SendAsync("candidate", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var readJson = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CONFIRMED", readJson.GetProperty("confirmationStatus").GetString());
        Assert.Equal(confirmedAt, readJson.GetProperty("confirmedAtUtc").GetDateTimeOffset());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Interviews.SingleAsync();
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, row.ConfirmationStatus);
        Assert.Equal(confirmedAt.UtcDateTime, row.ConfirmedAtUtc);
        Assert.Equal(confirmedAt.UtcDateTime, row.UpdatedAtUtc);
        Assert.Equal((1L, 2L), (row.ScheduleVersion, row.Version));
        Assert.Equal(ApplicationStatus.INTERVIEW, (await db.Applications.SingleAsync()).Status);
        Assert.Empty(await db.NotificationEvents.ToListAsync());
        Assert.Empty(await db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task ChangedScheduleRejectsOldVersionAndAcceptsCurrentVersion()
    {
        await ChangeAsync(row => { row.ScheduleVersion = 2; row.Version = 3; row.ScheduledAtUtc = InterviewTestData.Scheduled.AddDays(1).UtcDateTime; });
        using var stale = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("STALE_VERSION", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertPendingAsync(2, 3);
        using var current = await ConfirmAsync("candidate", 2);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Interviews.SingleAsync();
        Assert.Equal((2L, 4L), (row.ScheduleVersion, row.Version));
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, row.ConfirmationStatus);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task PendingAtOrAfterScheduledTimeReturns409(int minutes)
    {
        _clock.Now = InterviewTestData.Scheduled.AddMinutes(minutes);
        using var response = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("INTERVIEW_ALREADY_STARTED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertPendingAsync();
    }

    [Fact]
    public async Task RecordedResultCannotBeConfirmed()
    {
        await ChangeAsync(row => { row.ResultNote = "private"; row.ResultRecordedAtUtc = _clock.Now.UtcDateTime; });
        using var response = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("INTERVIEW_RESULT_RECORDED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertPendingAsync();
    }

    [Fact]
    public async Task TerminalApplicationCannotBeConfirmed()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Applications.SingleAsync()).Status = ApplicationStatus.ACCEPTED;
            await db.SaveChangesAsync();
        }
        using var response = await ConfirmAsync("candidate", 1);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("INVALID_APPLICATION_STATUS", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertPendingAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task InvalidVersionReturns400(long? version)
    {
        using var response = await ConfirmAsync("candidate", version);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertPendingAsync();
    }

    [Fact]
    public async Task MissingInterviewReturns404()
    {
        using var detail = await SendAsync("candidate", HttpMethod.Get, ListRoute + "/missing");
        using var confirm = await SendAsync("candidate", HttpMethod.Patch, ListRoute + "/missing/confirm", new { expectedScheduleVersion = 1 });
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, confirm.StatusCode);
        await AssertPendingAsync();
    }

    private static void AssertSchedule(JsonElement json)
    {
        Assert.Equal(InterviewTestData.InterviewId, json.GetProperty("interviewId").GetString());
        Assert.Equal(InterviewTestData.ApplicationId, json.GetProperty("applicationId").GetString());
        Assert.Equal("job-qa", json.GetProperty("jobId").GetString());
        Assert.Equal("QA Job", json.GetProperty("jobTitle").GetString());
        Assert.Equal("QA Company", json.GetProperty("companyName").GetString());
        Assert.Equal(InterviewTestData.Scheduled, json.GetProperty("scheduledAtUtc").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, json.GetProperty("scheduledAtUtc").GetDateTimeOffset().Offset);
        Assert.Equal("ONLINE", json.GetProperty("mode").GetString());
        Assert.Equal("https://meet.example.test/qa", json.GetProperty("meetingLink").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("location").ValueKind);
        Assert.Equal("PENDING", json.GetProperty("confirmationStatus").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("confirmedAtUtc").ValueKind);
        Assert.Equal(1L, json.GetProperty("scheduleVersion").GetInt64());
        Assert.True(json.GetProperty("hasResult").GetBoolean());
        Assert.False(json.TryGetProperty("resultNote", out _));
        Assert.False(json.TryGetProperty("resultRecordedAtUtc", out _));
        Assert.False(json.TryGetProperty("candidateName", out _));
    }

    private async Task ChangeAsync(Action<Interview> change)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        change(await db.Interviews.SingleAsync());
        await db.SaveChangesAsync();
    }

    private async Task AssertPendingAsync(long scheduleVersion = 1, long version = 1)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Interviews.SingleAsync();
        Assert.Equal(InterviewConfirmationStatus.PENDING, row.ConfirmationStatus);
        Assert.Null(row.ConfirmedAtUtc);
        Assert.Equal((scheduleVersion, version), (row.ScheduleVersion, row.Version));
    }

    private Task<HttpResponseMessage> ConfirmAsync(string? userId, long? version) =>
        SendAsync(userId, HttpMethod.Patch, ConfirmRoute, new { expectedScheduleVersion = version });

    private async Task<HttpResponseMessage> SendAsync(string? userId, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (userId is not null)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(value => value.UserId == userId);
            var token = scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await _client.SendAsync(request);
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
