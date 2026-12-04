namespace Recruitment.Api.Dtos.Application;

public class RecruiterApplicationDetailResponse
    : RecruiterApplicationResponse
{
    public string JobTitle { get; set; } = string.Empty;

    public string? CandidatePhoneNumber { get; set; }

    public string? CoverLetter { get; set; }
}
