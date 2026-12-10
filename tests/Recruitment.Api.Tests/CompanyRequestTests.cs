using System.ComponentModel.DataAnnotations;
using Recruitment.Api.Dtos.Companies;

namespace Recruitment.Api.Tests;

public sealed class CompanyRequestTests
{
    [Fact]
    public void AcceptsMaximumLengthsAfterTrimming()
    {
        var request = new UpdateCompanyRequest
        {
            Name = $"  {new string('n', 200)}  ",
            Website = "https://example.com/".PadRight(2048, 'w'),
            Address = new string('a', 500),
            Description = new string('d', 2000)
        };
        var list = new CompanyListRequest { Search = $" {request.Name} ", Page = int.MaxValue, PageSize = 100 };

        Assert.Empty(Validate(request));
        Assert.Empty(Validate(list));
        Assert.Equal(200, request.Name!.Length);
        Assert.Equal(request.Name, list.Search);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", true)]
    [InlineData("http://example.com/path", false)]
    [InlineData("https://example.com/path?q=1", false)]
    [InlineData("ftp://example.com", true)]
    [InlineData("https:///missing-host", true)]
    [InlineData("https://example.com/not a URL", true)]
    [InlineData("/relative", true)]
    public void ValidatesOptionalHttpWebsite(string? website, bool hasError)
    {
        var request = new UpdateCompanyRequest { Name = "Company", Website = website };

        Assert.Equal(hasError, Validate(request).Any(result => result.MemberNames.Contains("Website")));
    }

    private static List<ValidationResult> Validate(object request)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), errors, validateAllProperties: true);
        return errors;
    }
}
