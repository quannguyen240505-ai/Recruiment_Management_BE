namespace Recruitment.Api.Entities;

public class Experience
{
    public long ExperienceId { get; set; }
    public long CandidateProfileId { get; set; }
    public string CompanyName { get; set; } = string.Empty;
    public string JobTitle { get; set; } = string.Empty;
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? Description { get; set; }
}
