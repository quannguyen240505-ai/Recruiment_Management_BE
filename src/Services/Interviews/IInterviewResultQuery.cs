namespace Recruitment.Api.Services.Interviews;

public interface IInterviewResultQuery
{
    // Call from the Application transition's scope and transaction so that reads share its lock/transaction.
    Task<bool> HasRecordedResultAsync(string applicationId, CancellationToken cancellationToken = default);
}
