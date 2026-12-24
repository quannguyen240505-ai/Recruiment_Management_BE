namespace Recruitment.Api.Dtos.Admin;

public sealed class AdminDashboardStatisticsResponse
{
    public long TotalUsers { get; init; }
    public long TotalCandidates { get; init; }
    public long TotalRecruiters { get; init; }
    public long TotalCompanies { get; init; }
    public long TotalJobs { get; init; }
    public long TotalApplications { get; init; }
}
