using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Companies;

public sealed class UpdateCompanyRequest : IValidatableObject
{
    private string? _name;

    [Required]
    [StringLength(200)]
    public string? Name
    {
        get => _name;
        set => _name = value?.Trim();
    }

    [StringLength(2048)]
    public string? Website { get; set; }

    [StringLength(500)]
    public string? Address { get; set; }

    [StringLength(2000)]
    public string? Description { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Website is not null &&
            (!Uri.IsWellFormedUriString(Website, UriKind.Absolute) ||
             !Uri.TryCreate(Website, UriKind.Absolute, out var uri) ||
             string.IsNullOrEmpty(uri.Host) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            yield return new ValidationResult("Website must be an absolute HTTP(S) URL.", [nameof(Website)]);
        }
    }
}
