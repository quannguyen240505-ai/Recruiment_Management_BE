namespace Recruitment.Api.Dtos.Favorites;

// The original Job status is preserved even if the job becomes unavailable.
public sealed record FavoriteJobResponse(
    string JobId,
    string Title,
    string CompanyName,
    string Location,
    string JobType,
    string Status,
    DateTime Deadline,
    DateTime SavedAtUtc,
    bool IsExpired,
    bool IsDeleted,
    bool IsAcceptingApplications);

public sealed record FavoriteSaveResult(bool Created, FavoriteJobResponse Favorite);
