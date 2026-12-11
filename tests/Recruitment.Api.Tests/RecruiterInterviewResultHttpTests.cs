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

public sealed class RecruiterInterviewResultHttpTests : IAsyncLifetime
{
    private const string Route = "/api/recruiter/interviews/" + InterviewTestData.InterviewId + "/result";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly InterviewTestClock _clock = new(InterviewTestData.Scheduled.AddMinutes(1));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Jwt:Key", "SCRUM-219-interview-result-test-key-2026");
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
    public async Task OwnerRecordsAndUpdatesResultWithExactResponseAndPreservesApplication()
    {
        await AssertRecordedAsync(false);
        using var first = await RecordAsync("owner", new { resultNote = "  First note  ", expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var json = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(17, json.EnumerateObject().Count());
        Assert.Equal(InterviewTestData.InterviewId, json.GetProperty("interviewId").GetString());
        Assert.Equal(InterviewTestData.ApplicationId, json.GetProperty("applicationId").GetString());
        Assert.Equal("job-qa", json.GetProperty("jobId").GetString());
        Assert.Equal("QA Job", json.GetProperty("jobTitle").GetString());
        Assert.Equal("QA Company", json.GetProperty("companyName").GetString());
        Assert.Equal("candidate", json.GetProperty("candidateName").GetString());
        Assert.Equal(InterviewTestData.Scheduled, json.GetProperty("scheduledAtUtc").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, json.GetProperty("scheduledAtUtc").GetDateTimeOffset().Offset);
        Assert.Equal("ONLINE", json.GetProperty("mode").GetString());
        Assert.Equal("https://meet.example.test/qa", json.GetProperty("meetingLink").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("location").ValueKind);
        Assert.Equal("PENDING", json.GetProperty("confirmationStatus").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("confirmedAtUtc").ValueKind);
        Assert.Equal(1, json.GetProperty("scheduleVersion").GetInt64());
        Assert.Equal(2, json.GetProperty("version").GetInt64());
        Assert.True(json.GetProperty("hasResult").GetBoolean());
        Assert.Equal("First note", json.GetProperty("resultNote").GetString());
        Assert.Equal(_clock.Now, json.GetProperty("resultRecordedAtUtc").GetDateTimeOffset());

        var firstRecordedAt = _clock.Now;
        _clock.Now = _clock.Now.AddMinutes(1);
        using var second = await RecordAsync("owner", new { resultNote = "Updated note", expectedVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await AssertRecordedAsync(true);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Interviews.SingleAsync();
        Assert.Equal("Updated note", row.ResultNote);
        Assert.Equal((1L, 3L), (row.ScheduleVersion, row.Version));
        Assert.Equal(firstRecordedAt.UtcDateTime, row.ResultRecordedAtUtc);
        Assert.Equal(_clock.Now.UtcDateTime, row.UpdatedAtUtc);
        var application = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.INTERVIEW, application.Status);
        Assert.Equal("legacy-cv", application.LegacyCvId);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("candidate", 403)]
    [InlineData("admin", 403)]
    [InlineData("other", 404)]
    public async Task GuestOtherRolesAndNonOwnerCannotUpdate(string? userId, int expected)
    {
        using var response = await RecordAsync(userId, new { resultNote = "No write", expectedVersion = 1 });
        Assert.Equal(expected, (int)response.StatusCode);
        await AssertRecordedAsync(false);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("   ", 1)]
    [InlineData("valid", null)]
    [InlineData("valid", 0)]
    public async Task ValidationRejectsMissingFieldsAndVersion(string? note, int? version)
    {
        using var response = await RecordAsync("owner", new { resultNote = note, expectedVersion = version });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        await AssertRecordedAsync(false);
    }

    [Fact]
    public async Task RejectsOverlongResultAndAllowsMaximum()
    {
        using var bad = await RecordAsync("owner", new { resultNote = new string('x', 2001), expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        await AssertRecordedAsync(false);

        using var valid = await RecordAsync("owner", new { resultNote = new string('x', 2000), expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        await AssertRecordedAsync(true);
    }

    [Fact]
    public async Task MissingResultTargetReturns404()
    {
        using var response = await RecordAsync("owner", new { resultNote = "No write", expectedVersion = 1 },
            "/api/recruiter/interviews/missing/result");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertRecordedAsync(false);
    }

    [Fact]
    public async Task RejectsAtCutoffStaleVersionAndTerminalApplication()
    {
        _clock.Now = InterviewTestData.Scheduled;
        await AssertConflictAsync(1, "INTERVIEW_NOT_FINISHED");

        _clock.Now = InterviewTestData.Scheduled.AddTicks(1);
        await AssertConflictAsync(2, "STALE_VERSION");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var application = await db.Applications.SingleAsync();
            application.Status = ApplicationStatus.ACCEPTED;
            await db.SaveChangesAsync();
        }
        await AssertConflictAsync(1, "INVALID_APPLICATION_STATUS");
    }

    private async Task AssertConflictAsync(int version, string code)
    {
        using var response = await RecordAsync("owner", new { resultNote = "No write", expectedVersion = version });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, json.GetProperty("code").GetString());
        await AssertRecordedAsync(false);
    }

    private async Task AssertRecordedAsync(bool expected)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<IInterviewResultQuery>();
        Assert.Equal(expected, await query.HasRecordedResultAsync(InterviewTestData.ApplicationId));
        Assert.False(await query.HasRecordedResultAsync("missing"));
        if (expected) return;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var interview = await db.Interviews.SingleAsync();
        Assert.Null(interview.ResultNote);
        Assert.Null(interview.ResultRecordedAtUtc);
        Assert.Equal((1L, 1L), (interview.ScheduleVersion, interview.Version));
    }

    private async Task<HttpResponseMessage> RecordAsync(string? userId, object body, string path = Route)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, path) { Content = JsonContent.Create(body) };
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
