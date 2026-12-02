namespace Recruitment.Api.Dtos.Candidate;

public sealed record EducationResponse(long EducationId, string SchoolName, string? Degree,
    string? Major, DateOnly StartDate, DateOnly? EndDate, string? Description);
public sealed record ExperienceResponse(long ExperienceId, string CompanyName, string JobTitle,
    DateOnly StartDate, DateOnly? EndDate, string? Description);
public sealed record CandidateSkillResponse(string SkillId, string SkillName, string? Proficiency);
public sealed record SkillResponse(string SkillId, string SkillName);
public sealed record ProfileResponse(long CandidateProfileId, string FullName, string Email,
    string? Phone, DateOnly? DateOfBirth, string? Location, string? Headline, string? Summary,
    string? AvatarUrl, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    IReadOnlyList<EducationResponse> Educations, IReadOnlyList<ExperienceResponse> Experiences,
    IReadOnlyList<CandidateSkillResponse> Skills);
