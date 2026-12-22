namespace Recruitment.Api.Entities;

public class Application
{
    public string ApplicationId { get; set; } =
        Guid.NewGuid().ToString("N");

    public string CandidateId { get; set; } =
        string.Empty;

    public User Candidate { get; set; } = null!;

    public string JobId { get; set; } =
        string.Empty;

    public Job Job { get; set; } = null!;

    // New applications must have a verified, owned CV. Legacy imports may lack one.
    public string? CvId { get; set; }

    public CandidateCv? Cv { get; set; }

    // Historical reference only. Never use it as a file download key.
    public string? LegacyCvId { get; set; }

    public string? CoverLetter { get; set; }

    public ApplicationStatus Status { get; set; } =
        ApplicationStatus.APPLIED;

    public long StatusVersion { get; set; } = 0;

    public DateTime AppliedAtUtc { get; set; } =
        DateTime.UtcNow;
}
