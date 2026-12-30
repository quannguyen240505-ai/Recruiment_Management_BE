namespace Recruitment.Api.Dtos.Interviews;

public sealed record InterviewDetailResponse(
    string InterviewId, string ApplicationId, string JobId, string JobTitle, string CompanyName,
    string CandidateName, DateTimeOffset ScheduledAtUtc, string Mode, string? MeetingLink, string? Location,
    string ConfirmationStatus, DateTimeOffset? ConfirmedAtUtc, long ScheduleVersion, long Version,
    bool HasResult, string? ResultNote, DateTimeOffset? ResultRecordedAtUtc);
