namespace Recruitment.Api.Entities;

// Composite key is configured in AppDbContext: (CandidateId, JobId).
public sealed class FavoriteJob
{
    public string CandidateId { get; set; } = string.Empty;
    public User Candidate { get; set; } = null!;
    public string JobId { get; set; } = string.Empty;
    public Job Job { get; set; } = null!;
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
}
