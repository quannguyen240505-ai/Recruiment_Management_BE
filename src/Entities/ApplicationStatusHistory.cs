namespace Recruitment.Api.Entities;

public class ApplicationStatusHistory
{
    public string HistoryId { get; set; } = Guid.NewGuid().ToString("N");

    public string ApplicationId { get; set; } = string.Empty;
    public Application Application { get; set; } = null!;

    public ApplicationStatus FromStatus { get; set; }
    public ApplicationStatus ToStatus { get; set; }

    public string ChangedByUserId { get; set; } = string.Empty;
    public User ChangedByUser { get; set; } = null!;

    public DateTime ChangedAtUtc { get; set; } = DateTime.UtcNow;
}
