using Recruitment.Api.Dtos.Favorites;

namespace Recruitment.Api.Services.Favorites;

public interface IFavoriteJobService
{
    Task<IReadOnlyList<FavoriteJobResponse>> ListAsync(string candidateId, CancellationToken ct = default);
    Task<FavoriteSaveResult> AddAsync(string candidateId, string jobId, CancellationToken ct = default);
    Task RemoveAsync(string candidateId, string jobId, CancellationToken ct = default);
}

public sealed class FavoriteAccessException : Exception
{
    public FavoriteAccessException() : base("Candidate account is not active or authorized.") { }
}

public sealed class FavoriteJobNotFoundException : Exception
{
    public FavoriteJobNotFoundException() : base("Không tìm thấy công việc.") { }
}

public sealed class FavoriteJobUnavailableException : Exception
{
    public FavoriteJobUnavailableException() : base("Chỉ có thể lưu công việc đang mở và còn hạn nộp.") { }
}
