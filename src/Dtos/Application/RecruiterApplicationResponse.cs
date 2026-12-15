namespace Recruitment.Api.Dtos.Application;

public class RecruiterApplicationResponse
{
    public long StatusVersion { get; set; }
    public string ApplicationId { get; set; } = string.Empty;

    public string JobId { get; set; } = string.Empty;

    public string CandidateId { get; set; } = string.Empty;

    public string CandidateName { get; set; } = string.Empty;

    public string CandidateEmail { get; set; } = string.Empty;

    public string? CvId { get; set; }

    public string Status { get; set; } = string.Empty;

    public DateTime AppliedAtUtc { get; set; }
}
