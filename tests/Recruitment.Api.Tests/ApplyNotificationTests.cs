using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

public sealed class ApplyNotificationTests : IAsyncLifetime
{
    private SqliteConnection connection = null!;
    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    public async Task InitializeAsync()
    {
        connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = MakeDb();
        await db.Database.EnsureCreatedAsync();
        var seeded = await NotificationDeliveryFixture.SeedAsync(db, DateTime.UtcNow);
        // Reuse the shared fixture's user/job setup, but start with no application.
        db.Applications.Remove(seeded);
        db.Users.Add(new User { UserId = "other", Username = "other", Email = "other@example.test", FullName = "Other", RoleId = "CANDIDATE" });
        db.CandidateCvs.AddRange(Cv("cv", "candidate"), Cv("other-cv", "other"));
        await db.SaveChangesAsync();
    }
    private static CandidateCv Cv(string id, string userId) => new()
    {
        CvId = id, UserId = userId, OriginalFileName = "qa.pdf",
        StorageKey = Guid.NewGuid().ToString("N") + ".pdf", ContentType = "application/pdf", FileSizeBytes = 100
    };
    public async Task DisposeAsync() => await connection.DisposeAsync();

    [Fact]
    public async Task Apply_EnqueuesExactlyOneEvent_AndDeliversAfterCommit()
    {
        string id;
        await using (var db = MakeDb())
        {
            var result = await new JobApplicationService(db).ApplyAsync("candidate", "job", "cv");
            id = result.ApplicationId;
            Assert.Equal("APPLIED", result.Status);
        }
        await using var verify = MakeDb();
        var application = Assert.Single(await verify.Applications.AsNoTracking().ToListAsync());
        var evt = Assert.Single(await verify.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Equal(id, application.ApplicationId);
        Assert.Equal(NotificationEventKeys.ApplicationSubmitted(id), evt.EventId);
        Assert.Equal(id, evt.ApplicationId);
        Assert.Equal(application.CandidateId, evt.RecipientUserId);
        Assert.Equal(application.AppliedAtUtc, evt.OccurredAtUtc);
        Assert.Equal(NotificationType.APPLICATION_SUBMITTED, evt.Type);
        Assert.Null(evt.DeliveredAtUtc);
        using var payload = JsonDocument.Parse(evt.PayloadJson);
        Assert.Equal("Developer", payload.RootElement.GetProperty("jobTitle").GetString());
        Assert.Empty(await verify.Notifications.ToListAsync());
        var service = new NotificationDeliveryService(verify, TimeProvider.System, NullLogger<NotificationDeliveryService>.Instance);
        Assert.Equal(1, await service.DeliverPendingAsync());
        Assert.Equal(0, await service.DeliverPendingAsync());
        var notification = Assert.Single(await verify.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal(evt.EventId, notification.EventId);
        Assert.Equal("candidate", notification.RecipientUserId);
        Assert.Equal(id, notification.ApplicationId);
    }

    [Fact]
    public async Task DuplicateApply_PreservesOriginalEvent()
    {
        await using var db = MakeDb();
        var service = new JobApplicationService(db);
        var first = await service.ApplyAsync("candidate", "job", "cv");
        await Assert.ThrowsAsync<ApplicationAlreadyExistsException>(() => service.ApplyAsync("candidate", "job", "cv"));
        var evt = Assert.Single(await db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Equal(first.ApplicationId, evt.ApplicationId);
        Assert.Equal(NotificationEventKeys.ApplicationSubmitted(first.ApplicationId), evt.EventId);
        Assert.Single(await db.Applications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task InvalidCv_AndClosedJob_DoNotEnqueue()
    {
        await using var db = MakeDb();
        var service = new JobApplicationService(db);
        await Assert.ThrowsAsync<ApplicationCvNotFoundException>(() => service.ApplyAsync("candidate", "job", "other-cv"));
        (await db.Jobs.SingleAsync()).Status = JobStatus.CLOSED;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ApplicationJobUnavailableException>(() => service.ApplyAsync("candidate", "job", "cv"));
        Assert.Empty(await db.Applications.AsNoTracking().ToListAsync());
        Assert.Empty(await db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.Empty(await db.Notifications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task OutboxInsertFailure_RollsBackApplication_AndAllowsRetry()
    {
        await using var db = MakeDb();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_outbox BEFORE INSERT ON NotificationEvents BEGIN SELECT RAISE(ABORT, 'QA_OUTBOX_FAILURE'); END;");
        var service = new JobApplicationService(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => service.ApplyAsync("candidate", "job", "cv"));
        Assert.Empty(await db.Applications.AsNoTracking().ToListAsync());
        Assert.Empty(await db.NotificationEvents.AsNoTracking().ToListAsync());
        Assert.False(db.ChangeTracker.HasChanges());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_outbox;");
        var result = await service.ApplyAsync("candidate", "job", "cv");
        Assert.Equal(result.ApplicationId, Assert.Single(await db.Applications.AsNoTracking().ToListAsync()).ApplicationId);
        Assert.Equal(result.ApplicationId, Assert.Single(await db.NotificationEvents.AsNoTracking().ToListAsync()).ApplicationId);
    }
}
