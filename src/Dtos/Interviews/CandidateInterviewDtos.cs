using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Interviews;

public sealed class ConfirmInterviewRequest
{
    [Required]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? ExpectedScheduleVersion { get; init; }
}

public sealed record CandidateInterviewResponse(
    string InterviewId, string ApplicationId, string JobId, string JobTitle, string CompanyName,
    DateTimeOffset ScheduledAtUtc, string Mode, string? MeetingLink, string? Location,
    string ConfirmationStatus, DateTimeOffset? ConfirmedAtUtc, long ScheduleVersion, bool HasResult);

public sealed record CandidateInterviewPage(
    IReadOnlyList<CandidateInterviewResponse> Items, int Page, int PageSize, int TotalCount);
