namespace Recruitment.Api.Entities;

public sealed class Notification
{
    public string NotificationId { get; set; } = Guid.NewGuid().ToString("N");
    public string EventId { get; set; } = string.Empty;
    public string RecipientUserId { get; set; } = string.Empty;
    public NotificationType Type { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string ApplicationId { get; set; } = string.Empty;
    public string? InterviewId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
