namespace Recruitment.Api.Dtos.Admin;

public sealed record AdminUserResponse(string UserId, string Username, string Email,
    string FullName, string Role, string AccountStatus, string? CompanyId, string? CompanyName,
    long AuthVersion, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc);

public sealed record AdminUserListResponse(IReadOnlyList<AdminUserResponse> Items,
    int Page, int PageSize, int TotalCount);

public sealed record ChangeAccountStatusRequest(string? AccountStatus, long? ExpectedAuthVersion);

public sealed record ChangeUserRoleRequest(string? Role, string? CompanyId, long? ExpectedAuthVersion);
