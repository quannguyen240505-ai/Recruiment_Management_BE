using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

internal sealed class NotificationTestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 1, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class NotificationDeliveryFixture
{
    internal static async Task<Application> SeedAsync(AppDbContext db, DateTime now)
    {
        db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "cat", Name = "QA Category" });
        db.Users.AddRange(
            new User { UserId = "candidate", Username = "candidate", Email = "candidate@example.test", FullName = "Candidate", RoleId = "CANDIDATE" },
            new User { UserId = "recruiter", Username = "recruiter", Email = "recruiter@example.test", FullName = "Recruiter", RoleId = "RECRUITER", CompanyId = "co" });
        db.Jobs.Add(new Job
        {
            JobId = "job", Title = "Developer", Description = "Description", Requirements = "Requirements",
            Location = "QA", Experience = "1 year", NumberOfPositions = 1, JobType = JobType.FULL_TIME,
            Deadline = now.AddDays(7), Status = JobStatus.OPEN, CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
        });
        var app = new Application { ApplicationId = "app", CandidateId = "candidate", JobId = "job", AppliedAtUtc = now };
        db.Applications.Add(app);
        await db.SaveChangesAsync();
        return app;
    }
    internal static NotificationDeliveryService Service(AppDbContext db, TimeProvider clock) =>
        new(db, clock, NullLogger<NotificationDeliveryService>.Instance);
}

public sealed class NotificationDeliveryTests : IAsyncLifetime
{
    private SqliteConnection connection = null!;
    private readonly NotificationTestClock clock = new();
    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).AddInterceptors(interceptors).Options);
    public async Task InitializeAsync()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = MakeDb();
        await db.Database.EnsureCreatedAsync();
        await NotificationDeliveryFixture.SeedAsync(db, clock.Now.UtcDateTime);
    }
    private async Task EnqueueAsync(bool all = false)
    {
        await using var db = MakeDb();
        var app = await db.Applications.SingleAsync();
        // SQLite materializes DateTime without Kind. Convert a known UTC DB column explicitly.
        app.AppliedAtUtc = DateTime.SpecifyKind(app.AppliedAtUtc, DateTimeKind.Utc);
        var writer = new NotificationEventWriter(db);
        writer.EnqueueApplicationSubmitted(app, "Developer");
        if (all)
        {
            writer.EnqueueApplicationStatusChanged(app, "Developer", ApplicationStatus.INTERVIEW, 1, clock.Now.UtcDateTime);
            var schedule = new NotificationScheduleSnapshot("int", 1, clock.Now.UtcDateTime.AddDays(1), "ONLINE", "https://example.test/meeting", null);
            db.Interviews.Add(new Interview
            {
                InterviewId = "int",
                ApplicationId = app.ApplicationId,
                ScheduledAtUtc = schedule.ScheduledAtUtc,
                Mode = InterviewMode.OFFLINE,
                Location = "QA room",
                ConfirmationStatus = InterviewConfirmationStatus.PENDING,
                ScheduleVersion = 2,
                Version = 2,
                CreatedAtUtc = clock.Now.UtcDateTime,
                UpdatedAtUtc = clock.Now.UtcDateTime
            });
            writer.EnqueueInterviewScheduled(app, "Developer", schedule, clock.Now.UtcDateTime);
            writer.EnqueueInterviewRescheduled(app, "Developer", schedule with { ScheduleVersion = 2, Mode = "OFFLINE", MeetingLink = null, Location = "QA room" }, clock.Now.UtcDateTime);
        }
        await db.SaveChangesAsync();
    }
    [Fact]
    public async Task AllTypes_DeliverOnce_WithCorrectRecipientAndSnapshot()
    {
        await EnqueueAsync(true);
        await using var db = MakeDb();
        var service = NotificationDeliveryFixture.Service(db, clock);
        Assert.Equal(4, await service.DeliverPendingAsync());
        Assert.Equal(0, await service.DeliverPendingAsync());
        var notifications = await db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(4, notifications.Count);
        Assert.Equal(4, notifications.Select(x => x.EventId).Distinct().Count());
        Assert.All(notifications, n => { Assert.Equal("candidate", n.RecipientUserId); Assert.Equal("app", n.ApplicationId); Assert.NotEmpty(n.Title); });
        Assert.Contains("INTERVIEW", notifications.Single(n => n.Type == NotificationType.APPLICATION_STATUS_CHANGED).Message);
        Assert.Contains("QA room", notifications.Single(n => n.Type == NotificationType.INTERVIEW_RESCHEDULED).Message);
        Assert.DoesNotContain("https://example.test/meeting", notifications.Single(n => n.Type == NotificationType.INTERVIEW_SCHEDULED).Message);
        Assert.All(await db.NotificationEvents.AsNoTracking().ToListAsync(), e =>
        { Assert.Equal(clock.Now.UtcDateTime, e.DeliveredAtUtc); Assert.Equal(1, e.AttemptCount); Assert.Null(e.LastErrorCode); Assert.Null(e.NextAttemptAtUtc); });
    }
    [Fact]
    public async Task FailureAfterInsert_RollsBackAndRetriesOnlyWhenDue()
    {
        await EnqueueAsync();
        await using (var failing = MakeDb(new FailAfterSave()))
            Assert.Equal(0, await NotificationDeliveryFixture.Service(failing, clock).DeliverPendingAsync());
        await using var db = MakeDb();
        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Single(await db.Applications.ToListAsync());
        var row = await db.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Null(row.DeliveredAtUtc);
        Assert.Equal(1, row.AttemptCount);
        Assert.Equal("DELIVERY_FAILED", row.LastErrorCode);
        Assert.Equal(clock.Now.UtcDateTime.AddSeconds(5), row.NextAttemptAtUtc);
        var service = NotificationDeliveryFixture.Service(db, clock);
        Assert.Equal(0, await service.DeliverPendingAsync());
        clock.Now = clock.Now.AddSeconds(5);
        Assert.Equal(1, await service.DeliverPendingAsync());
        Assert.Single(await db.Notifications.ToListAsync());
        row = await db.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Equal(2, row.AttemptCount);
        Assert.NotNull(row.DeliveredAtUtc);
        Assert.Null(row.NextAttemptAtUtc);
        Assert.Null(row.LastErrorCode);
    }
    [Fact]
    public async Task RolledBackEvent_IsNeverDelivered()
    {
        await using (var db = MakeDb())
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var app = await db.Applications.SingleAsync();
            app.AppliedAtUtc = DateTime.SpecifyKind(app.AppliedAtUtc, DateTimeKind.Utc);
            new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        await using var verify = MakeDb();
        Assert.Equal(0, await NotificationDeliveryFixture.Service(verify, clock).DeliverPendingAsync());
        Assert.Empty(await verify.NotificationEvents.ToListAsync());
        Assert.Empty(await verify.Notifications.ToListAsync());
    }
    [Fact]
    public async Task InvalidPayload_DoesNotBlockOtherEvents_AndBackoffIsBounded()
    {
        await EnqueueAsync(true);
        await using var db = MakeDb();
        await db.NotificationEvents.Where(e => e.Type == NotificationType.APPLICATION_SUBMITTED)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.PayloadJson, "invalid JSON").SetProperty(e => e.AttemptCount, 20));
        Assert.Equal(3, await NotificationDeliveryFixture.Service(db, clock).DeliverPendingAsync());
        var row = await db.NotificationEvents.AsNoTracking().SingleAsync(e => e.Type == NotificationType.APPLICATION_SUBMITTED);
        Assert.Null(row.DeliveredAtUtc);
        Assert.Equal(21, row.AttemptCount);
        Assert.Equal(clock.Now.UtcDateTime.AddSeconds(900), row.NextAttemptAtUtc);
        Assert.Equal(3, await db.Notifications.CountAsync());
    }
    [Fact]
    public async Task CancelledBatch_DoesNotMutateEvent()
    {
        await EnqueueAsync();
        await using var db = MakeDb();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NotificationDeliveryFixture.Service(db, clock).DeliverPendingAsync(cts.Token));
        Assert.Equal(0, (await db.NotificationEvents.AsNoTracking().SingleAsync()).AttemptCount);
        Assert.Empty(await db.Notifications.ToListAsync());
    }
    private sealed class FailAfterSave : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Injected QA failure after INSERT.");
    }
    public async Task DisposeAsync() => await connection.DisposeAsync();
}
