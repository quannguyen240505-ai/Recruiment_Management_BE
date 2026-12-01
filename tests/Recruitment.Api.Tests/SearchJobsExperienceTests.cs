using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Jobs;

namespace Recruitment.Api.Tests;

public sealed class SearchJobsExperienceTests : IDisposable
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");
    private readonly AppDbContext db;
    private readonly JobService service;

    public SearchJobsExperienceTests()
    {
        connection.Open();
        db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        service = new JobService(db);
        db.Companies.Add(new Company { CompanyId = "COMP-FILTER", Name = "Company (LOCAL)", Address = "Văn phòng thử nghiệm Quy Nhơn" });
        db.Categories.Add(new Category { CategoryId = "CAT-FILTER", Name = "IT" });
        db.Users.Add(new User { UserId = "RECRUITER-FILTER", RoleId = "RECRUITER", Username = "filter-recruiter",
            Email = "filter-recruiter@sample.local", FullName = "Test", CompanyId = "COMP-FILTER" });
        var values = new[] { "Không yêu cầu", "Dưới 1 năm", "1 năm", "2 năm", "3-5 năm", "6 năm", "11 năm", "Không xác định" };
        for (var i = 0; i < values.Length; i++)
        {
            db.Jobs.Add(new Job
            {
                JobId = "FILTER-" + i,
                Title = "Filter Job " + i,
                CompanyId = "COMP-FILTER",
                CategoryId = "CAT-FILTER",
                RecruiterId = "RECRUITER-FILTER",
                Status = JobStatus.OPEN,
                JobType = JobType.FULL_TIME,
                Description = "Demo", Requirements = "Demo", Location = "Quy Nhơn",
                Experience = values[i], NumberOfPositions = 1,
                Deadline = DateTime.UtcNow.AddDays(30),
                CreatedAt = DateTime.UtcNow.AddMinutes(-i)
            });
        }
        db.SaveChanges();
    }

    [Theory]
    [InlineData("0", 2)]
    [InlineData("1", 3)]
    [InlineData("3", 5)]
    [InlineData("10", 6)]
    public async Task CandidateExperience_MatchesRequirementsAtOrBelowYears(string years, int expected)
    {
        var response = await service.SearchJobsAsync(new SearchJobsRequest { Experience = years, Size = 20 });
        Assert.Equal(expected, response.TotalItems);
        Assert.Equal(expected, response.Items.Count);
        Assert.DoesNotContain(response.Items, j => j.Experience == "Không xác định");
        Assert.All(response.Items, j => Assert.Equal("Văn phòng thử nghiệm Quy Nhơn", j.CompanyAddress));
    }

    [Fact]
    public async Task CandidateExperience_PaginatesAfterFiltering()
    {
        var page0 = await service.SearchJobsAsync(new SearchJobsRequest { Experience = "10", Size = 2, Page = 0 });
        var page2 = await service.SearchJobsAsync(new SearchJobsRequest { Experience = "10", Size = 2, Page = 2 });
        Assert.Equal(6, page0.TotalItems);
        Assert.Equal(2, page0.Items.Count);
        Assert.Equal(2, page2.Items.Count);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("one")]
    [InlineData("99")]
    [InlineData("1.5")]
    public async Task CandidateExperience_RejectsInvalidInput(string invalid)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SearchJobsAsync(new SearchJobsRequest { Experience = invalid }));
    }

    public void Dispose() { db.Dispose(); connection.Dispose(); }
}
