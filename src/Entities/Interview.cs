namespace Recruitment.Api.Entities;

public enum InterviewMode
{
    ONLINE,
    OFFLINE
}

public enum InterviewConfirmationStatus
{
    PENDING,
    CONFIRMED
}

public sealed class Interview
{
    public string InterviewId { get; set; } = Guid.NewGuid().ToString("N");
    public string ApplicationId { get; set; } = string.Empty;
    public Application Application { get; set; } = null!;
    public DateTime ScheduledAtUtc { get; set; }
    public InterviewMode Mode { get; set; }
    public string? MeetingLink { get; set; }
    public string? Location { get; set; }
    public InterviewConfirmationStatus ConfirmationStatus { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    public long ScheduleVersion { get; set; } = 1;
    public long Version { get; set; } = 1;
    public string? ResultNote { get; set; }
    public DateTime? ResultRecordedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
