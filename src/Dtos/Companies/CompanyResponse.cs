namespace Recruitment.Api.Dtos.Companies;

public sealed record CompanyResponse(
    string CompanyId, string Name, string? Website, string? Address, string? Description);

public sealed record CompanyListResponse(
    IReadOnlyList<CompanyResponse> Items, int Page, int PageSize, int TotalCount);
