namespace Recruitment.Api.Entities;

public class CandidateProfile
{
    public long CandidateProfileId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public User User { get; set; } = null!;
    public DateOnly? DateOfBirth { get; set; }
    public string? Location { get; set; }
    public string? Headline { get; set; }
    public string? Summary { get; set; }
    public string? AvatarUrl { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
    public ICollection<Education> Educations { get; set; } = new List<Education>();
    public ICollection<Experience> Experiences { get; set; } = new List<Experience>();
    public ICollection<CandidateSkill> Skills { get; set; } = new List<CandidateSkill>();
}
