namespace Recruitment.Api.Entities;

public class Education
{
    public long EducationId { get; set; }
    public long CandidateProfileId { get; set; }
    public string SchoolName { get; set; } = string.Empty;
    public string? Degree { get; set; }
    public string? Major { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? Description { get; set; }
}
