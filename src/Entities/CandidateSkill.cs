namespace Recruitment.Api.Entities;

public class CandidateSkill
{
    public long CandidateProfileId { get; set; }
    public string SkillId { get; set; } = string.Empty;
    public Skill Skill { get; set; } = null!;
    public string? Proficiency { get; set; }
}
