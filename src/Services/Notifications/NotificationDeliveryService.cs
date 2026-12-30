using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Notifications;

// One private DI scope per batch. Never use the caller's business DbContext.
public sealed class NotificationDeliveryService(
    AppDbContext db, TimeProvider clock, ILogger<NotificationDeliveryService> logger)
{
    private const int BatchSize = 20;

    public async Task<int> DeliverPendingAsync(CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Delivery requires a clean independent DbContext.");
        ct.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow().UtcDateTime;
        var candidates = await db.NotificationEvents.AsNoTracking()
            .Where(e => e.DeliveredAtUtc == null &&
                (e.NextAttemptAtUtc == null || e.NextAttemptAtUtc <= now))
            .OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.EventId)
            .Select(e => new { e.EventId, e.AttemptCount })
            .Take(BatchSize).ToListAsync(ct);
        var delivered = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var attemptAt = clock.GetUtcNow().UtcDateTime;
            var nextCount = candidate.AttemptCount == int.MaxValue ? int.MaxValue : candidate.AttemptCount + 1;
            try
            {
                // Claim, insert and completion are one transaction. A competing
                // worker must re-evaluate the conditional UPDATE after our commit.
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var claimed = await Eligible(candidate.EventId, candidate.AttemptCount, attemptAt)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.AttemptCount, nextCount), ct);
                if (claimed == 0) continue;

                var row = await db.NotificationEvents.AsNoTracking()
                    .SingleAsync(e => e.EventId == candidate.EventId, ct);
                var createdAt = clock.GetUtcNow().UtcDateTime;
                db.Notifications.Add(Render(row, createdAt));
                await db.SaveChangesAsync(ct);
                var completed = await db.NotificationEvents.Where(e =>
                        e.EventId == row.EventId && e.DeliveredAtUtc == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(e => e.DeliveredAtUtc, (DateTime?)createdAt)
                        .SetProperty(e => e.NextAttemptAtUtc, (DateTime?)null)
                        .SetProperty(e => e.LastErrorCode, (string?)null), ct);
                if (completed != 1) throw new InvalidOperationException("Outbox completion failed.");
                await transaction.CommitAsync(ct);
                delivered++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // The failed delivery transaction was disposed/rolled back.
                // Only update retry metadata if another worker has not advanced it.
                // Do not log exceptions, payloads, links or recipient information.
                db.ChangeTracker.Clear();
                ct.ThrowIfCancellationRequested();
                var retryAt = clock.GetUtcNow().UtcDateTime.AddSeconds(
                    Math.Min(900, 5 * Math.Pow(2, Math.Clamp(candidate.AttemptCount, 0, 8))));
                await Eligible(candidate.EventId, candidate.AttemptCount, attemptAt)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(e => e.AttemptCount, nextCount)
                        .SetProperty(e => e.NextAttemptAtUtc, (DateTime?)retryAt)
                        .SetProperty(e => e.LastErrorCode, "DELIVERY_FAILED"), ct);
                logger.LogWarning("Notification delivery failed; retry scheduled if still pending.");
            }
            finally { db.ChangeTracker.Clear(); }
        }
        return delivered;
    }

    private IQueryable<NotificationEvent> Eligible(string id, int attemptCount, DateTime now) =>
        db.NotificationEvents.Where(e => e.EventId == id && e.DeliveredAtUtc == null &&
            e.AttemptCount == attemptCount && (e.NextAttemptAtUtc == null || e.NextAttemptAtUtc <= now));

    private static Notification Render(NotificationEvent row, DateTime createdAt)
    {
        using var document = JsonDocument.Parse(row.PayloadJson);
        var payload = document.RootElement;
        var jobTitle = payload.GetProperty("jobTitle").GetString();
        if (string.IsNullOrWhiteSpace(jobTitle)) jobTitle = "Vị trí tuyển dụng";
        jobTitle = Limit(jobTitle, 500);
        string title;
        string message;
        switch (row.Type)
        {
            case NotificationType.APPLICATION_SUBMITTED:
                title = "Ứng tuyển thành công";
                message = $"Bạn đã nộp hồ sơ ứng tuyển vị trí {jobTitle}.";
                break;
            case NotificationType.APPLICATION_STATUS_CHANGED:
                var status = payload.GetProperty("status").GetString();
                if (!Enum.TryParse<ApplicationStatus>(status, out var parsed) ||
                    !Enum.IsDefined(parsed) || parsed.ToString() != status)
                    throw new InvalidOperationException("Invalid notification status.");
                title = "Cập nhật trạng thái hồ sơ";
                message = $"Hồ sơ ứng tuyển vị trí {jobTitle} đã chuyển sang {status}.";
                break;
            case NotificationType.INTERVIEW_SCHEDULED:
            case NotificationType.INTERVIEW_RESCHEDULED:
                var schedule = payload.GetProperty("schedule");
                var scheduledAt = schedule.GetProperty("scheduledAtUtc").GetDateTimeOffset();
                var mode = schedule.GetProperty("mode").GetString();
                if (mode is not ("ONLINE" or "OFFLINE"))
                    throw new InvalidOperationException("Invalid notification mode.");
                title = row.Type == NotificationType.INTERVIEW_SCHEDULED ? "Lịch phỏng vấn mới" : "Cập nhật lịch phỏng vấn";
                var when = scheduledAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
                message = $"Phỏng vấn vị trí {jobTitle}: {when}, {(mode == "ONLINE" ? "trực tuyến" : "trực tiếp")}.";
                if (mode == "OFFLINE") message += $" Địa điểm: {schedule.GetProperty("location").GetString()}.";
                else message += " Mở chi tiết lịch phỏng vấn để xem đường dẫn.";
                // Link stays in recipient-only event snapshot, not the bounded message.
                break;
            default: throw new InvalidOperationException("Unknown notification type.");
        }
        return new Notification
        {
            EventId = row.EventId, RecipientUserId = row.RecipientUserId,
            ApplicationId = row.ApplicationId, InterviewId = row.InterviewId,
            Type = row.Type, Title = Limit(title, 200), Message = Limit(message, 2000),
            CreatedAtUtc = createdAt
        };
    }

    private static string Limit(string value, int max)
    {
        if (value.Length <= max) return value;
        var length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..length];
    }
}
