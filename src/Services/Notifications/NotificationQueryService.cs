using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Notifications;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Notifications;

public sealed class NotificationQueryService(AppDbContext db)
{
    public Task<bool> IsActiveRecipientAsync(string userId, CancellationToken ct = default) =>
        db.Users.AsNoTracking().AnyAsync(u => u.UserId == userId &&
            u.AccountStatus == AccountStatus.ACTIVE && u.DeletedAtUtc == null, ct);

    private IQueryable<Notification> Owned(string userId) => db.Notifications.AsNoTracking()
        .Where(n => n.RecipientUserId == userId && db.Users.Any(u =>
            u.UserId == n.RecipientUserId && u.AccountStatus == AccountStatus.ACTIVE && u.DeletedAtUtc == null));

    public async Task<NotificationListResponse> ListAsync(string userId, int page, int pageSize,
        CancellationToken ct = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
            throw new ArgumentException("page must be >= 1; pageSize must be between 1 and 100.");
        var query = Owned(userId);
        var count = await query.CountAsync(ct);
        // Calculate in long to avoid overflowing on valid, very large page numbers.
        var offset = ((long)page - 1) * pageSize;
        if (offset >= count) return new(Array.Empty<NotificationResponse>(), page, pageSize, count);
        var rows = await query.OrderByDescending(n => n.CreatedAtUtc)
            .ThenByDescending(n => n.NotificationId).Skip((int)offset).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(ToResponse).ToArray(), page, pageSize, count);
    }

    public async Task<NotificationResponse?> DetailAsync(string userId, string notificationId,
        CancellationToken ct = default)
    {
        var row = await Owned(userId).SingleOrDefaultAsync(n => n.NotificationId == notificationId, ct);
        return row is null ? null : ToResponse(row);
    }

    private static NotificationResponse ToResponse(Notification n) => new(
        n.NotificationId, n.Type.ToString(), n.Title, n.Message, n.ApplicationId, n.InterviewId,
        // SQL Server datetime2 materializes with unspecified DateTimeKind. Stored values are UTC.
        DateTime.SpecifyKind(n.CreatedAtUtc, DateTimeKind.Utc));
}
