namespace Recruitment.Api.Dtos.Interviews;

public sealed record RecruiterInterviewListItem(
    string InterviewId, string ApplicationId, string JobId, string JobTitle, string CompanyName,
    string CandidateName, DateTimeOffset ScheduledAtUtc, string Mode, string ConfirmationStatus,
    DateTimeOffset? ConfirmedAtUtc, long ScheduleVersion, long Version, bool HasResult);

public sealed record RecruiterInterviewPage(
    IReadOnlyList<RecruiterInterviewListItem> Items, int Page, int PageSize, int TotalCount);
