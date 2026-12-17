namespace Recruitment.Api.Dtos.Application;

public class RecruiterApplicationDetailResponse
    : RecruiterApplicationResponse
{
    public bool CanScheduleInterview { get; set; }
    public string? InterviewId { get; set; }
    public bool HasInterviewResult { get; set; }
    public string JobTitle { get; set; } = string.Empty;

    public string? CandidatePhoneNumber { get; set; }

    public string? CoverLetter { get; set; }
}
