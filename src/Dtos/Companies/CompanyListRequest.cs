using System.ComponentModel.DataAnnotations;

namespace Recruitment.Api.Dtos.Companies;

public sealed class CompanyListRequest
{
    private string? _search;

    [StringLength(200)]
    public string? Search
    {
        get => _search;
        set => _search = value?.Trim();
    }

    [Range(1, int.MaxValue)]
    public int Page { get; set; } = 1;

    [Range(1, 100)]
    public int PageSize { get; set; } = 10;
}
