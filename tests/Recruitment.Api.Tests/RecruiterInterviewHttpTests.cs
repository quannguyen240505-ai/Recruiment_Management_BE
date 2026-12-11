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

public sealed class RecruiterInterviewHttpTests : IAsyncLifetime
{
    private const string ListRoute = "/api/recruiter/interviews";
    private const string DetailRoute = ListRoute + "/" + InterviewTestData.InterviewId;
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
            builder.UseSetting("Jwt:Key", "SCRUM-225-interview-read-test-key-2026");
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
        db.Interviews.Add(InterviewTestData.NewInterview());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OwnerCanReadOwnClosedJobInterviewWithCorrectFields()
    {
        using var list = await SendAsync("owner", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var page = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(10, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        AssertIdentity(item);
        Assert.Equal("PENDING", item.GetProperty("confirmationStatus").GetString());
        Assert.False(item.GetProperty("hasResult").GetBoolean());
        Assert.False(item.TryGetProperty("resultNote", out _));
        using var detail = await SendAsync("owner", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var json = await detail.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(17, json.EnumerateObject().Count());
        AssertIdentity(json);
        Assert.Equal("https://meet.example.test/qa", json.GetProperty("meetingLink").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("location").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("confirmedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("resultNote").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("resultRecordedAtUtc").ValueKind);
        Assert.Equal(1L, json.GetProperty("scheduleVersion").GetInt64());
        Assert.Equal(1L, json.GetProperty("version").GetInt64());
    }

    [Fact]
    public async Task OtherRecruiterCannotReadInterview()
    {
        using var list = await SendAsync("other", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var json = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, json.GetProperty("totalCount").GetInt32());
        Assert.Empty(json.GetProperty("items").EnumerateArray());
        using var detail = await SendAsync("other", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("candidate", 403)]
    [InlineData("admin", 403)]
    public async Task WrongRolesCannotRead(string? userId, int status)
    {
        using var list = await SendAsync(userId, HttpMethod.Get, ListRoute);
        using var detail = await SendAsync(userId, HttpMethod.Get, DetailRoute);
        Assert.Equal(status, (int)list.StatusCode);
        Assert.Equal(status, (int)detail.StatusCode);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("page=abc")]
    public async Task InvalidPaginationReturns400(string query)
    {
        using var response = await SendAsync("owner", HttpMethod.Get, ListRoute + "?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FarPageDoesNotOverflow()
    {
        using var response = await SendAsync("owner", HttpMethod.Get, ListRoute + "?page=2147483647&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("totalCount").GetInt32());
        Assert.Empty(json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task OrderingPaginationAndOwnershipAreAppliedBeforePaging()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (id, recruiter, time) in new[] {
                ("z-early", "owner", InterviewTestData.Scheduled.AddHours(-1)),
                ("a-tie", "owner", InterviewTestData.Scheduled),
                ("foreign", "other", InterviewTestData.Scheduled.AddHours(-2)) })
            {
                db.Jobs.Add(new Job { JobId = "job-" + id, RecruiterId = recruiter, CompanyId = "company-qa",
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
        using var first = await SendAsync("owner", HttpMethod.Get, ListRoute + "?page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var page = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(new[] { "z-early", "a-tie" }, page.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("interviewId").GetString()).ToArray());
        using var second = await SendAsync("owner", HttpMethod.Get, ListRoute + "?page=2&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var next = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(InterviewTestData.InterviewId, Assert.Single(next.GetProperty("items").EnumerateArray()).GetProperty("interviewId").GetString());
        using var foreign = await SendAsync("owner", HttpMethod.Get, ListRoute + "/foreign");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task MissingInterviewReturns404()
    {
        using var response = await SendAsync("owner", HttpMethod.Get, ListRoute + "/missing");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RecruiterSeesCandidateConfirmationAfterRealConfirmApi()
    {
        using var confirm = await SendAsync("candidate", HttpMethod.Patch,
            "/api/candidate/interviews/" + InterviewTestData.InterviewId + "/confirm", new { expectedScheduleVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        using var detail = await SendAsync("owner", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var json = await detail.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CONFIRMED", json.GetProperty("confirmationStatus").GetString());
        Assert.Equal(_clock.Now, json.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        Assert.Equal(1L, json.GetProperty("scheduleVersion").GetInt64());
        Assert.Equal(2L, json.GetProperty("version").GetInt64());
        using var list = await SendAsync("owner", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var page = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CONFIRMED", page.GetProperty("items")[0].GetProperty("confirmationStatus").GetString());
    }

    [Fact]
    public async Task RecruiterSeesRecordedResultAfterRealResultApi()
    {
        _clock.Now = InterviewTestData.Scheduled.AddMinutes(1);
        using var record = await SendAsync("owner", HttpMethod.Patch, DetailRoute + "/result",
            new { resultNote = "Passed technical review", expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        using var detail = await SendAsync("owner", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var json = await detail.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("hasResult").GetBoolean());
        Assert.Equal("Passed technical review", json.GetProperty("resultNote").GetString());
        Assert.Equal(_clock.Now, json.GetProperty("resultRecordedAtUtc").GetDateTimeOffset());
        Assert.Equal(2L, json.GetProperty("version").GetInt64());
        using var list = await SendAsync("owner", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var page = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(page.GetProperty("items")[0].GetProperty("hasResult").GetBoolean());
    }

    [Fact]
    public async Task ReadsLatestScheduleAfterPersistedFixtureChange()
    {
        // Reschedule endpoint is not available until SCRUM-219 integration.
        var next = InterviewTestData.Scheduled.AddDays(1);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Interviews.SingleAsync();
            row.ScheduledAtUtc = next.UtcDateTime;
            row.Mode = InterviewMode.OFFLINE;
            row.MeetingLink = null;
            row.Location = "QA Office";
            row.ScheduleVersion = 2;
            row.Version = 2;
            await db.SaveChangesAsync();
        }
        using var detail = await SendAsync("owner", HttpMethod.Get, DetailRoute);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var json = await detail.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(next, json.GetProperty("scheduledAtUtc").GetDateTimeOffset());
        Assert.Equal("OFFLINE", json.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("meetingLink").ValueKind);
        Assert.Equal("QA Office", json.GetProperty("location").GetString());
        Assert.Equal(2L, json.GetProperty("scheduleVersion").GetInt64());
        using var list = await SendAsync("owner", HttpMethod.Get, ListRoute);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var page = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(next, page.GetProperty("items")[0].GetProperty("scheduledAtUtc").GetDateTimeOffset());
    }

    private static void AssertIdentity(JsonElement json)
    {
        Assert.Equal(InterviewTestData.InterviewId, json.GetProperty("interviewId").GetString());
        Assert.Equal(InterviewTestData.ApplicationId, json.GetProperty("applicationId").GetString());
        Assert.Equal("job-qa", json.GetProperty("jobId").GetString());
        Assert.Equal("QA Job", json.GetProperty("jobTitle").GetString());
        Assert.Equal("QA Company", json.GetProperty("companyName").GetString());
        Assert.Equal("candidate", json.GetProperty("candidateName").GetString());
        Assert.Equal(InterviewTestData.Scheduled, json.GetProperty("scheduledAtUtc").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, json.GetProperty("scheduledAtUtc").GetDateTimeOffset().Offset);
        Assert.Equal("ONLINE", json.GetProperty("mode").GetString());
    }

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
