using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Candidate;

public sealed class ProfileRequest : IValidatableObject
{
    [Required, StringLength(150)]
    public string FullName { get; set; } = string.Empty;
    [StringLength(20), RegularExpression(@"^\+?[0-9]{9,15}$")]
    public string? Phone { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    [StringLength(255)] public string? Location { get; set; }
    [StringLength(255)] public string? Headline { get; set; }
    [StringLength(2000)] public string? Summary { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (DateOfBirth is { } dob && dob > DateOnly.FromDateTime(DateTime.UtcNow))
            yield return new ValidationResult("Date of birth cannot be in the future.", new[] { nameof(DateOfBirth) });
    }
}

public abstract class DatedRequest : IValidatableObject
{
    [Required] public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    [StringLength(2000)] public string? Description { get; set; }
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (StartDate is { } start && EndDate is { } end && end < start)
            yield return new ValidationResult("End date cannot precede start date.", new[] { nameof(EndDate) });
    }
}

public sealed class EducationRequest : DatedRequest
{
    [Required, StringLength(255)] public string SchoolName { get; set; } = string.Empty;
    [StringLength(100)] public string? Degree { get; set; }
    [StringLength(150)] public string? Major { get; set; }
}

public sealed class ExperienceRequest : DatedRequest
{
    [Required, StringLength(255)] public string CompanyName { get; set; } = string.Empty;
    [Required, StringLength(150)] public string JobTitle { get; set; } = string.Empty;
}

public sealed class SkillSelectionRequest
{
    [Required] public string SkillId { get; set; } = string.Empty;
    [StringLength(50)] public string? Proficiency { get; set; }
}

public sealed class ReplaceSkillsRequest
{
    [Required] public List<SkillSelectionRequest>? Skills { get; set; }
}
