using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Job;

public class AdminCloseJobRequest
{
    [Required]
    [StringLength(20)]
    public string ExpectedStatus { get; set; } = string.Empty;
}
