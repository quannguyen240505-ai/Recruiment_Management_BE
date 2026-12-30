namespace Recruitment.Api.Dtos.Application;

public sealed class UpdateApplicationStatusResponse
{
    public string ApplicationId { get; set; } = string.Empty;
    public string JobId { get; set; } = string.Empty;
    public string PreviousStatus { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public long StatusVersion { get; set; }
    public string ChangedByUserId { get; set; } = string.Empty;
    public DateTime ChangedAtUtc { get; set; }
}
