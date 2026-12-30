using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Notifications;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

[Collection("Favorite SQL Server QA")]
public sealed class NotificationsHttpIntegrationTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController> factory;
    private readonly HttpClient client;
    private static readonly DateTime Now = new(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc);
    public NotificationsHttpIntegrationTests()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        factory = FavoriteHttpQaHost.Create(o => o.UseSqlite(connection));
        client = FavoriteHttpQaHost.Start(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "QA Category" });
        db.Users.AddRange(NewUser("a", "CANDIDATE"), NewUser("b", "CANDIDATE"),
            NewUser("empty", "CANDIDATE"), NewUser("rec", "RECRUITER"), NewUser("admin", "ADMIN"));
        db.Jobs.Add(new Job { JobId = "job", Title = "Developer", Description = "QA description",
            Requirements = "QA", Location = "QA", Experience = "1 year", NumberOfPositions = 1,
            JobType = JobType.FULL_TIME, Deadline = Now.AddDays(7), Status = JobStatus.OPEN,
            CategoryId = "cat", RecruiterId = "rec", CompanyId = "co" });
        var a = new Application { ApplicationId = "app-a", CandidateId = "a", JobId = "job", AppliedAtUtc = Now };
        var b = new Application { ApplicationId = "app-b", CandidateId = "b", JobId = "job", AppliedAtUtc = Now };
        db.Applications.AddRange(a, b);

        db.Interviews.Add(new Interview
        {
            InterviewId = "int-a",
            ApplicationId = a.ApplicationId,
            ScheduledAtUtc = Now.AddDays(2),
            Mode = InterviewMode.ONLINE,
            MeetingLink = "https://example.test/private-meeting",
            ConfirmationStatus = InterviewConfirmationStatus.PENDING,
            ScheduleVersion = 1,
            Version = 1,
            CreatedAtUtc = Now.AddMinutes(2),
            UpdatedAtUtc = Now.AddMinutes(2)
        });
        var writer = new NotificationEventWriter(db);
        writer.EnqueueApplicationSubmitted(a, "Developer");
        writer.EnqueueApplicationStatusChanged(a, "Developer", ApplicationStatus.UNDER_REVIEW, 1, Now.AddMinutes(1));
        writer.EnqueueInterviewScheduled(a, "Developer", new NotificationScheduleSnapshot("int-a", 1,
            Now.AddDays(2), "ONLINE", "https://example.test/private-meeting", null), Now.AddMinutes(2));
        writer.EnqueueApplicationSubmitted(b, "Developer");
        db.SaveChanges();
        AddDelivered(db, NotificationEventKeys.ApplicationSubmitted(a.ApplicationId), "00000000000000000000000000000001", Now);
        AddDelivered(db, NotificationEventKeys.ApplicationStatusChanged(a.ApplicationId, 1), "00000000000000000000000000000002", Now);
        AddDelivered(db, NotificationEventKeys.InterviewSchedule("int-a", 1), "00000000000000000000000000000003", Now.AddMinutes(2));
        AddDelivered(db, NotificationEventKeys.ApplicationSubmitted(b.ApplicationId), "00000000000000000000000000000004", Now.AddMinutes(3));
        // This pending event must never appear in the public notification API.
        writer.EnqueueApplicationStatusChanged(b, "Developer", ApplicationStatus.UNDER_REVIEW, 1, Now.AddMinutes(4));
        db.SaveChanges();
    }
    private static User NewUser(string id, string role) => new() { UserId = id, Username = id,
        Email = id + "@example.test", FullName = id, RoleId = role, CompanyId = role == "RECRUITER" ? "co" : null };
    private static void AddDelivered(AppDbContext db, string eventId, string id, DateTime created)
    {
        var evt = db.NotificationEvents.Single(e => e.EventId == eventId);
        evt.DeliveredAtUtc = created;
        db.Notifications.Add(new Notification { NotificationId = id, EventId = eventId,
            RecipientUserId = evt.RecipientUserId, ApplicationId = evt.ApplicationId, InterviewId = evt.InterviewId,
            Type = evt.Type, Title = "QA title", Message = "QA message", CreatedAtUtc = created });
    }
    private string Token(string id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>()
            .CreateToken(db.Users.AsNoTracking().Single(u => u.UserId == id)).AccessToken;
    }
    private async Task<HttpResponseMessage> Get(string path, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }
    private const string Path = "/api/notifications";
    private const string OwnId = "00000000000000000000000000000003";
    [Theory]
    [InlineData("")]
    [InlineData("/00000000000000000000000000000003")]
    public async Task Guest_Returns401(string suffix)
    {
        using var r = await Get(Path + suffix); Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
    [Fact]
    public async Task InvalidToken_Returns401()
    {
        using var r = await Get(Path, "invalid-token"); Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
    [Fact]
    public async Task List_OwnOnly_StableNewestOrder_AndUtc()
    {
        using var r = await Get(Path + "?recipientUserId=b", Token("a"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var data = (await r.Content.ReadFromJsonAsync<NotificationListResponse>())!;
        Assert.Equal(3, data.TotalCount); Assert.Equal(1, data.Page); Assert.Equal(10, data.PageSize);
        Assert.Equal(new[] { OwnId, "00000000000000000000000000000002", "00000000000000000000000000000001" },
            data.Items.Select(n => n.NotificationId).ToArray());
        Assert.All(data.Items, n => { Assert.Equal("app-a", n.ApplicationId); Assert.Equal(DateTimeKind.Utc, n.CreatedAtUtc.Kind); });
        Assert.Equal("INTERVIEW_SCHEDULED", data.Items[0].Type);
        Assert.Equal("int-a", data.Items[0].InterviewId);
    }
    [Fact]
    public async Task List_SecondPageAndHugePage()
    {
        var token = Token("a");
        using var r = await Get(Path + "?page=2&pageSize=1", token);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var data = (await r.Content.ReadFromJsonAsync<NotificationListResponse>())!;
        Assert.Equal(3, data.TotalCount); Assert.Equal(2, data.Page);
        Assert.Equal("00000000000000000000000000000002", Assert.Single(data.Items).NotificationId);
        using var huge = await Get(Path + "?page=2147483647&pageSize=100", token);
        Assert.Equal(HttpStatusCode.OK, huge.StatusCode);
        var empty = (await huge.Content.ReadFromJsonAsync<NotificationListResponse>())!;
        Assert.Empty(empty.Items); Assert.Equal(3, empty.TotalCount);
    }
    [Theory]
    [InlineData("?page=0")]
    [InlineData("?page=-1")]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=101")]
    [InlineData("?page=abc")]
    public async Task InvalidPagination_Returns400(string query)
    {
        using var r = await Get(Path + query, Token("a")); Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }
    [Theory]
    [InlineData("empty")]
    [InlineData("rec")]
    [InlineData("admin")]
    public async Task AuthenticatedWithoutNotifications_ReturnsEmpty(string user)
    {
        using var r = await Get(Path, Token(user)); Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var data = (await r.Content.ReadFromJsonAsync<NotificationListResponse>())!;
        Assert.Empty(data.Items); Assert.Equal(0, data.TotalCount);
    }
    [Fact]
    public async Task PendingEvent_NotExposed()
    {
        using var r = await Get(Path, Token("b")); Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var data = (await r.Content.ReadFromJsonAsync<NotificationListResponse>())!;
        Assert.Equal(1, data.TotalCount); Assert.Equal("APPLICATION_SUBMITTED", Assert.Single(data.Items).Type);
    }
    [Fact]
    public async Task Detail_OnlyPublicFields_NoPayloadOrPrivateLink()
    {
        using var r = await Get(Path + "/" + OwnId, Token("a")); Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var item = doc.RootElement;
        Assert.Equal(OwnId, item.GetProperty("notificationId").GetString());
        Assert.Equal("int-a", item.GetProperty("interviewId").GetString());
        Assert.Equal("INTERVIEW_SCHEDULED", item.GetProperty("type").GetString());
        Assert.EndsWith("Z", item.GetProperty("createdAtUtc").GetString()!);
        Assert.Equal(7, item.EnumerateObject().Count());
        Assert.DoesNotContain("private-meeting", item.GetRawText());
        Assert.False(item.TryGetProperty("payloadJson", out _));
    }
    [Theory]
    [InlineData("b", OwnId)]
    [InlineData("a", "missing")]
    [InlineData("rec", OwnId)]
    [InlineData("admin", OwnId)]
    public async Task ForeignOrMissing_Returns404(string user, string id)
    {
        using var r = await Get(Path + "/" + id, Token(user)); Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }
    [Theory]
    [InlineData(AccountStatus.LOCKED, false)]
    [InlineData(AccountStatus.DISABLED, false)]
    [InlineData(AccountStatus.ACTIVE, true)]
    public async Task InactiveOrDeletedUser_CannotReadWithOldToken(AccountStatus status, bool deleted)
    {
        var token = Token("a");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = db.Users.Single(u => u.UserId == "a");
            user.AccountStatus = status;
            user.DeletedAtUtc = deleted ? Now : null;
            db.SaveChanges();
        }
        using var list = await Get(Path, token); Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        using var detail = await Get(Path + "/" + OwnId, token); Assert.Equal(HttpStatusCode.Unauthorized, detail.StatusCode);
    }
    public void Dispose() { client.Dispose(); factory.Dispose(); connection.Dispose(); }
}
