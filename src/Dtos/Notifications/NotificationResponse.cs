namespace Recruitment.Api.Dtos.Notifications;

public sealed record NotificationResponse(
    string NotificationId, string Type, string Title, string Message,
    string ApplicationId, string? InterviewId, DateTime CreatedAtUtc);

public sealed record NotificationListResponse(
    IReadOnlyList<NotificationResponse> Items, int Page, int PageSize, int TotalCount);
