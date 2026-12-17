using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Xunit;

namespace Recruitment.Api.Tests;

public class RecruiterApplicationServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _context = null!;
    private RecruiterApplicationService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection(
            "Data Source=:memory:");

        await _connection.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new AppDbContext(options);

        await _context.Database.EnsureCreatedAsync();

        await SeedDataAsync();

        _service = new RecruiterApplicationService(_context);
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task SeedDataAsync()
    {
        _context.Companies.Add(new Company
        {
            CompanyId = "COMP-01",
            Name = "Test Company"
        });

        _context.Categories.Add(new Category
        {
            CategoryId = "CAT-01",
            Name = "Information Technology"
        });

        _context.Users.AddRange(
            CreateUser("R1", "RECRUITER", "Recruiter One"),
            CreateUser("R2", "RECRUITER", "Recruiter Two"),
            CreateUser("C1", "CANDIDATE", "Alice Nguyen"),
            CreateUser("C2", "CANDIDATE", "Bob Tran"),
            CreateUser("C3", "CANDIDATE", "Charlie Le")
        );

        await _context.SaveChangesAsync();

        _context.Jobs.AddRange(
            CreateJob("J1", "R1", "Backend Developer"),
            CreateJob("J2", "R2", "Frontend Developer"),
            CreateJob("J3", "R1", "Empty Job"),
            CreateJob("J4", "R1", "Another Job")
        );

        await _context.SaveChangesAsync();

        _context.CandidateCvs.AddRange(
            new CandidateCv { CvId = "CV-01", UserId = "C1", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-01", FileSizeBytes = 1024 },
            new CandidateCv { CvId = "CV-02", UserId = "C2", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-02", FileSizeBytes = 1024 },
            new CandidateCv { CvId = "CV-03", UserId = "C3", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-03", FileSizeBytes = 1024 },
            new CandidateCv { CvId = "CV-04", UserId = "C3", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-04", FileSizeBytes = 1024 });
        await _context.SaveChangesAsync();

        _context.Applications.AddRange(
            new Application
            {
                ApplicationId = "A1",
                JobId = "J1",
                CandidateId = "C1",
                CvId = "CV-01",
                CoverLetter = "Backend developer application.",
                Status = ApplicationStatus.APPLIED,
                AppliedAtUtc = new DateTime(
                    2026, 1, 1, 8, 0, 0,
                    DateTimeKind.Utc)
            },

            new Application
            {
                ApplicationId = "A2",
                JobId = "J1",
                CandidateId = "C2",
                CvId = "CV-02",
                Status = ApplicationStatus.UNDER_REVIEW,
                AppliedAtUtc = new DateTime(
                    2026, 1, 2, 8, 0, 0,
                    DateTimeKind.Utc)
            },

            new Application
            {
                ApplicationId = "A3",
                JobId = "J2",
                CandidateId = "C3",
                CvId = "CV-03",
                Status = ApplicationStatus.APPLIED,
                AppliedAtUtc = new DateTime(
                    2026, 1, 3, 8, 0, 0,
                    DateTimeKind.Utc)
            },

            new Application
            {
                ApplicationId = "A4",
                JobId = "J4",
                CandidateId = "C3",
                CvId = "CV-04",
                Status = ApplicationStatus.APPLIED
            }
        );

        await _context.SaveChangesAsync();
    }

    private static User CreateUser(
        string id,
        string role,
        string fullName)
    {
        return new User
        {
            UserId = id,
            Username = id.ToLowerInvariant(),
            Email = $"{id.ToLowerInvariant()}@example.com",
            FullName = fullName,
            PhoneNumber = "0912345678",
            RoleId = role,
            CompanyId = role == "RECRUITER"
                ? "COMP-01"
                : null,
            AccountStatus = AccountStatus.ACTIVE
        };
    }

    private static Job CreateJob(
        string id,
        string recruiterId,
        string title)
    {
        return new Job
        {
            JobId = id,
            RecruiterId = recruiterId,
            CompanyId = "COMP-01",
            CategoryId = "CAT-01",
            Title = title,
            Description = "Test job description",
            Requirements = "Test requirements",
            Location = "Vietnam",
            Experience = "1 year",
            JobType = JobType.FULL_TIME,
            Status = JobStatus.OPEN,
            NumberOfPositions = 1,
            Deadline = DateTime.UtcNow.AddDays(30)
        };
    }

    // TC01: Get applications successfully
    [Fact]
    public async Task GetApplications_ReturnsOwnedJobApplications()
    {
        var result = await _service
            .GetApplicationsAsync("R1", "J1");

        Assert.NotNull(result);
        Assert.Equal("J1", result.JobId);
        Assert.Equal("Backend Developer", result.JobTitle);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Items.Count);

        Assert.All(
            result.Items,
            item => Assert.Equal("J1", item.JobId));
    }

    // TC02: Sort newest applications first
    [Fact]
    public async Task GetApplications_SortsNewestFirst()
    {
        var result = await _service
            .GetApplicationsAsync("R1", "J1");

        Assert.NotNull(result);
        Assert.Equal("A2", result.Items[0].ApplicationId);
        Assert.Equal("A1", result.Items[1].ApplicationId);
    }

    // TC03: Search by candidate name
    [Fact]
    public async Task GetApplications_SearchByName()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            search: "Alice");

        Assert.NotNull(result);

        var item = Assert.Single(result.Items);

        Assert.Equal("A1", item.ApplicationId);
        Assert.Equal("Alice Nguyen", item.CandidateName);
        Assert.Equal(1, result.TotalCount);
    }

    // TC04: Search by candidate email
    [Fact]
    public async Task GetApplications_SearchByEmail()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            search: "c2@example.com");

        Assert.NotNull(result);

        var item = Assert.Single(result.Items);

        Assert.Equal("A2", item.ApplicationId);
        Assert.Equal("c2@example.com", item.CandidateEmail);
    }

    // TC05: Search ignores case and surrounding spaces
    [Fact]
    public async Task GetApplications_SearchIgnoresCaseAndSpaces()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            search: "  ALICE  ");

        Assert.NotNull(result);
        Assert.Equal("A1",
            Assert.Single(result.Items).ApplicationId);
    }

    // TC06: Filter APPLIED status
    [Fact]
    public async Task GetApplications_FilterApplied()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            status: "APPLIED");

        Assert.NotNull(result);

        var item = Assert.Single(result.Items);

        Assert.Equal("A1", item.ApplicationId);
        Assert.Equal("APPLIED", item.Status);
    }

    // TC07: Filter UNDER_REVIEW status
    [Fact]
    public async Task GetApplications_FilterUnderReview()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            status: "under_review");

        Assert.NotNull(result);

        var item = Assert.Single(result.Items);

        Assert.Equal("A2", item.ApplicationId);
        Assert.Equal("UNDER_REVIEW", item.Status);
    }

    // TC08: Combined search and status filter
    [Fact]
    public async Task GetApplications_SearchAndStatusFilter()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            search: "Alice",
            status: "APPLIED");

        Assert.NotNull(result);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal("A1",
            Assert.Single(result.Items).ApplicationId);
    }

    // TC09: No matching results
    [Fact]
    public async Task GetApplications_NoMatchingResults()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            search: "XYZ_NOT_FOUND");

        Assert.NotNull(result);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(0, result.TotalPages);
    }

    // TC10: Empty job
    [Fact]
    public async Task GetApplications_EmptyJob()
    {
        var result = await _service
            .GetApplicationsAsync("R1", "J3");

        Assert.NotNull(result);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalCount);
    }

    // TC11: Pagination
    [Theory]
    [InlineData(1, "A2")]
    [InlineData(2, "A1")]
    public async Task GetApplications_Pagination(
        int page,
        string expectedId)
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            page: page,
            pageSize: 1);

        Assert.NotNull(result);

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(page, result.Page);
        Assert.Equal(1, result.PageSize);

        Assert.Equal(
            expectedId,
            Assert.Single(result.Items).ApplicationId);
    }

    // TC12: Page beyond the available results
    [Fact]
    public async Task GetApplications_PageBeyondTotalPages()
    {
        var result = await _service.GetApplicationsAsync(
            "R1",
            "J1",
            page: 3,
            pageSize: 1);

        Assert.NotNull(result);
        Assert.Empty(result.Items);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.TotalPages);
    }

    // TC13: Invalid pagination parameters
    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 101)]
    [InlineData(int.MaxValue, 100)]
    public async Task GetApplications_InvalidPagination_Throws(
        int page,
        int pageSize)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.GetApplicationsAsync(
                "R1",
                "J1",
                page: page,
                pageSize: pageSize));
    }

    // TC14: Invalid status
    [Theory]
    [InlineData("INVALID")]
    [InlineData("0")]
    [InlineData("999")]
    public async Task GetApplications_InvalidStatus_Throws(
        string status)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.GetApplicationsAsync(
                "R1",
                "J1",
                status: status));
    }

    // TC15: Search exceeds maximum length
    [Fact]
    public async Task GetApplications_SearchTooLong_Throws()
    {
        var search = new string('a', 201);

        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.GetApplicationsAsync(
                "R1",
                "J1",
                search: search));
    }

    // TC16: Job belongs to another recruiter
    [Fact]
    public async Task GetApplications_ForeignJob_ReturnsNull()
    {
        var result = await _service
            .GetApplicationsAsync("R1", "J2");

        Assert.Null(result);
    }

    // TC17: Job does not exist
    [Fact]
    public async Task GetApplications_UnknownJob_ReturnsNull()
    {
        var result = await _service
            .GetApplicationsAsync("R1", "UNKNOWN");

        Assert.Null(result);
    }

    // TC18: Soft-deleted job
    [Fact]
    public async Task GetApplications_DeletedJob_ReturnsNull()
    {
        var job = await _context.Jobs.FindAsync("J1");

        Assert.NotNull(job);

        job.DeletedAtUtc = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        var result = await _service
            .GetApplicationsAsync("R1", "J1");

        Assert.Null(result);
    }

    // TC19: Recruiter can view applications of closed/paused jobs
    [Theory]
    [InlineData(JobStatus.CLOSED)]
    [InlineData(JobStatus.PAUSED)]
    public async Task GetApplications_InactiveJobStatus_ReturnsHistory(
        JobStatus status)
    {
        var job = await _context.Jobs.FindAsync("J1");

        Assert.NotNull(job);

        job.Status = status;

        await _context.SaveChangesAsync();

        var result = await _service
            .GetApplicationsAsync("R1", "J1");

        Assert.NotNull(result);
        Assert.Equal(2, result.TotalCount);
    }

    // TC20: Candidate is not authorized
    [Fact]
    public async Task GetApplications_Candidate_Throws()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => _service.GetApplicationsAsync("C1", "J1"));
    }

    // TC21: Locked or disabled recruiter
    [Theory]
    [InlineData(AccountStatus.LOCKED)]
    [InlineData(AccountStatus.DISABLED)]
    public async Task GetApplications_InactiveRecruiter_Throws(
        AccountStatus status)
    {
        var recruiter = await _context.Users.FindAsync("R1");

        Assert.NotNull(recruiter);

        recruiter.AccountStatus = status;

        await _context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => _service.GetApplicationsAsync("R1", "J1"));
    }

    // TC22: Deleted recruiter
    [Fact]
    public async Task GetApplications_DeletedRecruiter_Throws()
    {
        var recruiter = await _context.Users.FindAsync("R1");

        Assert.NotNull(recruiter);

        recruiter.DeletedAtUtc = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => _service.GetApplicationsAsync("R1", "J1"));
    }

    // TC23: Unknown recruiter
    [Fact]
    public async Task GetApplications_UnknownRecruiter_Throws()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => _service.GetApplicationsAsync(
                "UNKNOWN",
                "J1"));
    }

    // TC24: Get application detail successfully
    [Fact]
    public async Task GetApplicationDetail_ReturnsExpectedData()
    {
        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J1",
            "A1");

        Assert.NotNull(result);

        Assert.Equal("A1", result.ApplicationId);
        Assert.Equal("J1", result.JobId);
        Assert.Equal("Backend Developer", result.JobTitle);
        Assert.Equal("C1", result.CandidateId);
        Assert.Equal("Alice Nguyen", result.CandidateName);
        Assert.Equal("c1@example.com", result.CandidateEmail);
        Assert.Equal("0912345678", result.CandidatePhoneNumber);
        Assert.Equal("CV-01", result.CvId);
        Assert.Equal("APPLIED", result.Status);

        Assert.Equal(
            "Backend developer application.",
            result.CoverLetter);
    }

    // TC25: Application does not exist
    [Fact]
    public async Task GetApplicationDetail_UnknownApplication()
    {
        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J1",
            "UNKNOWN");

        Assert.Null(result);
    }

    // TC26: Application belongs to another recruiter
    [Fact]
    public async Task GetApplicationDetail_ForeignJob()
    {
        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J2",
            "A3");

        Assert.Null(result);
    }

    // TC27: Application does not match requested job
    [Fact]
    public async Task GetApplicationDetail_WrongJob()
    {
        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J1",
            "A4");

        Assert.Null(result);
    }

    // TC28: Candidate cannot access recruiter detail API
    [Fact]
    public async Task GetApplicationDetail_Candidate_Throws()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => _service.GetApplicationDetailAsync(
                "C1",
                "J1",
                "A1"));
    }

    // TC29: Application belongs to a deleted job
    [Fact]
    public async Task GetApplicationDetail_DeletedJob()
    {
        var job = await _context.Jobs.FindAsync("J1");

        Assert.NotNull(job);

        job.DeletedAtUtc = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J1",
            "A1");

        Assert.Null(result);
    }

    // TC30: Candidate has not provided a cover letter
    [Fact]
    public async Task GetApplicationDetail_NullCoverLetter()
    {
        var result = await _service.GetApplicationDetailAsync(
            "R1",
            "J1",
            "A2");

        Assert.NotNull(result);
        Assert.Null(result.CoverLetter);
    }
}
