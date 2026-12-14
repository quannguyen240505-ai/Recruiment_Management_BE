namespace Recruitment.Api.Services.Notifications;

public sealed record NotificationScheduleSnapshot(
    string InterviewId,
    long ScheduleVersion,
    DateTime ScheduledAtUtc,
    string Mode,
    string? MeetingLink,
    string? Location);
