using Recruitment.Api.Dtos.Applications;

namespace Recruitment.Api.Services.Applications;

public interface IJobApplicationService
{
    Task<JobApplicationResponse> ApplyAsync(
        string candidateId, string jobId, string cvId, CancellationToken ct = default);
    Task<IReadOnlyList<JobApplicationResponse>> ListMineAsync(
        string candidateId, CancellationToken ct = default);
}

public sealed class ApplicationAccessException : Exception { }
public sealed class ApplicationJobNotFoundException : Exception { }
public sealed class ApplicationCvNotFoundException : Exception { }
public sealed class ApplicationJobUnavailableException : Exception { }
public sealed class ApplicationAlreadyExistsException : Exception { }
public sealed class ApplicationInputException : Exception { }
