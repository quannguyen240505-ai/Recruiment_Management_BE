namespace Recruitment.Api.Dtos.Applications;

public sealed record JobApplicationResponse(
    string ApplicationId,
    string JobId,
    string? CvId,
    string Status,
    DateTime AppliedAtUtc);
