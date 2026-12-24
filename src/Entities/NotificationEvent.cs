namespace Recruitment.Api.Entities;

public sealed class NotificationEvent
{
    public string EventId { get; set; } = string.Empty;
    public string RecipientUserId { get; set; } = string.Empty;
    public NotificationType Type { get; set; }
    public string ApplicationId { get; set; } = string.Empty;
    public string? InterviewId { get; set; }
    public string PayloadJson { get; set; } = string.Empty;
    public DateTime OccurredAtUtc { get; set; }
    public DateTime? DeliveredAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
}
