using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Application;

public sealed class UpdateApplicationStatusRequest
{
    [Required]
    [StringLength(30)]
    public string ExpectedStatus { get; set; } = string.Empty;

    [Required]
    [StringLength(30)]
    public string TargetStatus { get; set; } = string.Empty;
}
