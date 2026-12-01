namespace Recruitment.Api.Entities;

// One application per Candidate and Job. Its CvId points to an immutable CV version.
public sealed class JobApplication
{
    public string ApplicationId { get; set; } = Guid.NewGuid().ToString("N");
    public string CandidateId { get; set; } = string.Empty;
    public User Candidate { get; set; } = null!;
    public string JobId { get; set; } = string.Empty;
    public Job Job { get; set; } = null!;
    public string CvId { get; set; } = string.Empty;
    public CandidateCv Cv { get; set; } = null!;
    public string Status { get; set; } = "APPLIED";
    public DateTime AppliedAtUtc { get; set; } = DateTime.UtcNow;
}
