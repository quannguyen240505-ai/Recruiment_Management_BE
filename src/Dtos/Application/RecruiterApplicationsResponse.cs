namespace Recruitment.Api.Dtos.Application;

public class RecruiterApplicationsResponse
{
    public string JobId { get; set; } = string.Empty;

    public string JobTitle { get; set; } = string.Empty;

    public List<RecruiterApplicationResponse> Items { get; set; }
        = new();

    public int TotalCount { get; set; }

    public int Page { get; set; }

    public int PageSize { get; set; }

    public int TotalPages =>
        PageSize > 0
            ? (int)Math.Ceiling((double)TotalCount / PageSize)
            : 0;
}
