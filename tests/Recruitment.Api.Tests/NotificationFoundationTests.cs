using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

public sealed class NotificationFoundationTests : IAsyncLifetime
{
    private SqliteConnection connection = null!;
    private AppDbContext db = null!;
    private static readonly DateTime Now = new(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc);
    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    public async Task InitializeAsync()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        db = MakeDb();
        await db.Database.EnsureCreatedAsync();
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "QA Category" });
        db.Users.AddRange(
            new User { UserId = "candidate", Username = "candidate", Email = "candidate@example.test", FullName = "Candidate", RoleId = "CANDIDATE" },
            new User { UserId = "recruiter", Username = "recruiter", Email = "recruiter@example.test", FullName = "Recruiter", RoleId = "RECRUITER", CompanyId = "co" });
        db.Jobs.Add(new Job
        {
            JobId = "job", Title = "Developer", Description = "Description", Requirements = "Requirements",
            Location = "QA", Experience = "1 year", NumberOfPositions = 1, JobType = JobType.FULL_TIME,
            Deadline = Now.AddDays(7), Status = JobStatus.OPEN, CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
        });
        await db.SaveChangesAsync();
    }

    private static Application NewApplication() => new()
    {
        ApplicationId = "app", CandidateId = "candidate", JobId = "job", AppliedAtUtc = Now,
        CoverLetter = "PRIVATE_COVER_LETTER"
    };

    private static NotificationScheduleSnapshot Schedule(long version) =>
        new("interview", version, Now.AddDays(2), "ONLINE", "https://example.test/meeting", null);

    [Fact]
    public void EventKeys_AreDeterministicAndBounded()
    {
        var id = new string('a', 450);
        var submitted = NotificationEventKeys.ApplicationSubmitted(id);
        Assert.Equal(64, submitted.Length);
        Assert.Equal(submitted, NotificationEventKeys.ApplicationSubmitted(id));
        Assert.NotEqual(submitted, NotificationEventKeys.ApplicationStatusChanged(id, 1));
        Assert.NotEqual(NotificationEventKeys.ApplicationStatusChanged(id, 1), NotificationEventKeys.ApplicationStatusChanged(id, 2));
        Assert.NotEqual(NotificationEventKeys.InterviewSchedule(id, 1), NotificationEventKeys.InterviewSchedule(id, 2));
        Assert.Throws<ArgumentException>(() => NotificationEventKeys.ApplicationSubmitted(id + "b"));
    }

    [Fact]
    public async Task Writer_DoesNotSaveAndUsesApplicationRecipient()
    {
        var app = NewApplication();
        db.Applications.Add(app);
        new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
        Assert.Equal(EntityState.Added, db.ChangeTracker.Entries<NotificationEvent>().Single().State);
        await using (var reader = MakeDb())
        {
            Assert.Empty(await reader.Applications.ToListAsync());
            Assert.Empty(await reader.NotificationEvents.ToListAsync());
        }
        await db.SaveChangesAsync();
        var row = await db.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Equal("candidate", row.RecipientUserId);
        Assert.Equal("app", row.ApplicationId);
        Assert.Equal(NotificationType.APPLICATION_SUBMITTED, row.Type);
        Assert.Equal(Now, row.OccurredAtUtc);
        Assert.DoesNotContain("PRIVATE_COVER_LETTER", row.PayloadJson);
        Assert.Null(row.DeliveredAtUtc);
        Assert.Empty(await db.Notifications.ToListAsync());
    }

    [Fact]
    public async Task BusinessAndOutbox_RollBackTogether()
    {
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var app = NewApplication();
            db.Applications.Add(app);
            new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Applications.ToListAsync());
        Assert.Empty(await db.NotificationEvents.ToListAsync());
        Assert.Empty(await db.Notifications.ToListAsync());
    }

    [Fact]
    public async Task AllEventTypes_UseStableIdsAndMinimalSnapshot()
    {
        var app = NewApplication();
        db.Applications.Add(app);
        var writer = new NotificationEventWriter(db);
        writer.EnqueueApplicationSubmitted(app, "Developer");
        writer.EnqueueApplicationStatusChanged(app, "Developer", ApplicationStatus.INTERVIEW, 3, Now);
        db.Interviews.Add(new Interview
        {
            InterviewId = "interview",
            ApplicationId = app.ApplicationId,
            ScheduledAtUtc = Now.AddDays(2),
            Mode = InterviewMode.ONLINE,
            MeetingLink = "https://example.test/meeting",
            ConfirmationStatus = InterviewConfirmationStatus.PENDING,
            ScheduleVersion = 2,
            Version = 2,
            CreatedAtUtc = Now,
            UpdatedAtUtc = Now
        });
        writer.EnqueueInterviewScheduled(app, "Developer", Schedule(1), Now);
        writer.EnqueueInterviewRescheduled(app, "Developer", Schedule(2), Now);
        await db.SaveChangesAsync();
        var events = await db.NotificationEvents.AsNoTracking().ToListAsync();
        Assert.Equal(4, events.Count);
        Assert.Equal(4, events.Select(x => x.EventId).Distinct().Count());
        Assert.All(events, e => Assert.Equal("candidate", e.RecipientUserId));
        var status = events.Single(e => e.Type == NotificationType.APPLICATION_STATUS_CHANGED);
        using var json = JsonDocument.Parse(status.PayloadJson);
        Assert.Equal("INTERVIEW", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(3L, json.RootElement.GetProperty("statusVersion").GetInt64());
        var schedule = events.Single(e => e.Type == NotificationType.INTERVIEW_RESCHEDULED);
        Assert.Equal("interview", schedule.InterviewId);
        using var scheduleJson = JsonDocument.Parse(schedule.PayloadJson);
        Assert.Equal(2L, scheduleJson.RootElement.GetProperty("schedule").GetProperty("scheduleVersion").GetInt64());
    }

    [Fact]
    public async Task DuplicateEvent_IsRejectedByDatabase()
    {
        var app = NewApplication();
        db.Applications.Add(app);
        new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
        await db.SaveChangesAsync();
        await using var other = MakeDb();
        new NotificationEventWriter(other).EnqueueApplicationSubmitted(app, "Developer");
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(1, await db.NotificationEvents.CountAsync());
    }

    [Fact]
    public async Task DuplicateNotification_IsRejectedByDatabase()
    {
        var app = NewApplication();
        db.Applications.Add(app);
        new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
        await db.SaveChangesAsync();
        Notification NewNotification() => new()
        {
            EventId = NotificationEventKeys.ApplicationSubmitted("app"), RecipientUserId = "candidate",
            ApplicationId = "app", Type = NotificationType.APPLICATION_SUBMITTED,
            Title = "Submitted", Message = "Application submitted", CreatedAtUtc = Now
        };
        db.Notifications.Add(NewNotification());
        await db.SaveChangesAsync();
        await using var other = MakeDb();
        other.Notifications.Add(NewNotification());
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(1, await db.Notifications.CountAsync());
    }

    [Fact]
    public void InvalidScheduleAndNonUtcTimestamp_AreRejectedBeforeTracking()
    {
        var app = NewApplication();
        var writer = new NotificationEventWriter(db);
        Assert.Throws<ArgumentException>(() => writer.EnqueueInterviewScheduled(app, "Developer", Schedule(1) with { MeetingLink = "file:///tmp/secret" }, Now));
        Assert.Throws<ArgumentException>(() => writer.EnqueueInterviewScheduled(app, "Developer", Schedule(1) with { Mode = "OFFLINE", Location = null }, Now));
        Assert.Throws<ArgumentException>(() => writer.EnqueueInterviewRescheduled(app, "Developer", Schedule(1), Now));
        Assert.Throws<ArgumentException>(() => writer.EnqueueApplicationStatusChanged(app, "Developer", ApplicationStatus.INTERVIEW, 1, DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)));
        Assert.Empty(db.ChangeTracker.Entries<NotificationEvent>());
    }

    public async Task DisposeAsync()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }
}
