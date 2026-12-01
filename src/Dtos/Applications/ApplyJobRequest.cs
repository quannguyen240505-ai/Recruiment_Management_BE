using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Applications;

public sealed class ApplyJobRequest
{
    [Required]
    public string JobId { get; set; } = string.Empty;

    [Required]
    public string CvId { get; set; } = string.Empty;
}
