using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using Xunit;

namespace Recruitment.Api.Tests;

public class RecruiterApplicationsControllerTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _context = null!;
    private RecruiterApplicationsController _controller = null!;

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

        _controller = new RecruiterApplicationsController(
            new RecruiterApplicationService(_context));

        SetCurrentUser("R1", "RECRUITER");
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
            Name = "IT"
        });

        _context.Users.AddRange(
            CreateUser("R1", "RECRUITER"),
            CreateUser("R2", "RECRUITER"),
            CreateUser("C1", "CANDIDATE"),
            CreateUser("C2", "CANDIDATE")
        );

        await _context.SaveChangesAsync();

        _context.Jobs.AddRange(
            CreateJob("J1", "R1"),
            CreateJob("J2", "R2"),
            CreateJob("J3", "R1")
        );

        await _context.SaveChangesAsync();

        _context.CandidateCvs.AddRange(
            new CandidateCv { CvId = "CV-01", UserId = "C1", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-01", FileSizeBytes = 1024 },
            new CandidateCv { CvId = "CV-02", UserId = "C2", OriginalFileName = "test.pdf", ContentType = "application/pdf", StorageKey = "seed-CV-02", FileSizeBytes = 1024 });
        await _context.SaveChangesAsync();

        _context.Applications.AddRange(
            new Application
            {
                ApplicationId = "A1",
                CandidateId = "C1",
                JobId = "J1",
                CvId = "CV-01",
                Status = ApplicationStatus.APPLIED,
                CoverLetter = "Test cover letter",
                AppliedAtUtc = new DateTime(
                    2026, 1, 1, 8, 0, 0,
                    DateTimeKind.Utc)
            },
            new Application
            {
                ApplicationId = "A2",
                CandidateId = "C2",
                JobId = "J2",
                CvId = "CV-02",
                Status = ApplicationStatus.UNDER_REVIEW,
                AppliedAtUtc = new DateTime(
                    2026, 1, 2, 8, 0, 0,
                    DateTimeKind.Utc)
            }
        );

        await _context.SaveChangesAsync();
    }

    private static User CreateUser(string id, string role)
    {
        return new User
        {
            UserId = id,
            Username = id.ToLowerInvariant(),
            Email = $"{id.ToLowerInvariant()}@example.com",
            FullName = $"Test User {id}",
            PhoneNumber = "0912345678",
            RoleId = role,
            AccountStatus = AccountStatus.ACTIVE,
            CompanyId = role == "RECRUITER"
                ? "COMP-01"
                : null
        };
    }

    private static Job CreateJob(string id, string recruiterId)
    {
        return new Job
        {
            JobId = id,
            RecruiterId = recruiterId,
            CompanyId = "COMP-01",
            CategoryId = "CAT-01",
            Title = $"Test Job {id}",
            Description = "Test Description",
            Requirements = "Test Requirements",
            Location = "Vietnam",
            Experience = "1 year",
            JobType = JobType.FULL_TIME,
            Status = JobStatus.OPEN,
            NumberOfPositions = 1,
            Deadline = DateTime.UtcNow.AddDays(30)
        };
    }

    private void SetCurrentUser(
        string? userId,
        string role = "RECRUITER")
    {
        var claims = new List<Claim>();

        if (!string.IsNullOrWhiteSpace(userId))
        {
            claims.Add(new Claim(
                ClaimTypes.NameIdentifier,
                userId));
        }

        claims.Add(new Claim(ClaimTypes.Role, role));

        var identity = new ClaimsIdentity(
            claims,
            "TestAuthentication");

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };
    }

    // TC01: GET list returns HTTP 200
    [Fact]
    public async Task GetApplications_ReturnsOk()
    {
        var result = await _controller.GetApplications("J1");

        var ok = Assert.IsType<OkObjectResult>(result);

        var response =
            Assert.IsType<RecruiterApplicationsResponse>(
                ok.Value);

        Assert.Equal("J1", response.JobId);
        Assert.Equal(1, response.TotalCount);

        Assert.Equal(
            "A1",
            Assert.Single(response.Items).ApplicationId);
    }

    // TC02: Empty job still returns HTTP 200
    [Fact]
    public async Task GetApplications_EmptyJob_ReturnsOk()
    {
        var result = await _controller.GetApplications("J3");

        var ok = Assert.IsType<OkObjectResult>(result);

        var response =
            Assert.IsType<RecruiterApplicationsResponse>(
                ok.Value);

        Assert.Empty(response.Items);
        Assert.Equal(0, response.TotalCount);
    }

    // TC03: Search returns matching results
    [Fact]
    public async Task GetApplications_Search_ReturnsOk()
    {
        var result = await _controller.GetApplications(
            "J1",
            search: "c1@example.com");

        var ok = Assert.IsType<OkObjectResult>(result);

        var response =
            Assert.IsType<RecruiterApplicationsResponse>(
                ok.Value);

        Assert.Equal(
            "A1",
            Assert.Single(response.Items).ApplicationId);
    }

    // TC04: Status filter
    [Fact]
    public async Task GetApplications_StatusFilter_ReturnsOk()
    {
        var result = await _controller.GetApplications(
            "J1",
            status: "APPLIED");

        var ok = Assert.IsType<OkObjectResult>(result);

        var response =
            Assert.IsType<RecruiterApplicationsResponse>(
                ok.Value);

        Assert.Equal(
            "APPLIED",
            Assert.Single(response.Items).Status);
    }

    // TC05: Invalid pagination returns HTTP 400
    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task GetApplications_InvalidPagination_ReturnsBadRequest(
        int page,
        int pageSize)
    {
        var result = await _controller.GetApplications(
            "J1",
            page: page,
            pageSize: pageSize);

        var badRequest =
            Assert.IsType<BadRequestObjectResult>(result);

        var problem = Assert.IsType<ProblemDetails>(
            badRequest.Value);

        Assert.Equal(400, problem.Status);
    }

    // TC06: Invalid application status returns HTTP 400
    [Fact]
    public async Task GetApplications_InvalidStatus_ReturnsBadRequest()
    {
        var result = await _controller.GetApplications(
            "J1",
            status: "INVALID");

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // TC07: Search is too long
    [Fact]
    public async Task GetApplications_LongSearch_ReturnsBadRequest()
    {
        var result = await _controller.GetApplications(
            "J1",
            search: new string('a', 201));

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // TC08: Another recruiter's job returns HTTP 404
    [Fact]
    public async Task GetApplications_ForeignJob_ReturnsNotFound()
    {
        var result = await _controller.GetApplications("J2");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // TC09: Unknown job returns HTTP 404
    [Fact]
    public async Task GetApplications_UnknownJob_ReturnsNotFound()
    {
        var result = await _controller.GetApplications(
            "UNKNOWN");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // TC10: Missing user identifier returns HTTP 401
    [Fact]
    public async Task GetApplications_MissingUserId_ReturnsUnauthorized()
    {
        SetCurrentUser(null);

        var result = await _controller.GetApplications("J1");

        Assert.IsType<UnauthorizedResult>(result);
    }

    // TC11: Candidate is forbidden by service authorization
    [Fact]
    public async Task GetApplications_Candidate_ReturnsForbid()
    {
        SetCurrentUser("C1", "CANDIDATE");

        var result = await _controller.GetApplications("J1");

        Assert.IsType<ForbidResult>(result);
    }

    // TC12: Inactive recruiter
    [Theory]
    [InlineData(AccountStatus.LOCKED)]
    [InlineData(AccountStatus.DISABLED)]
    public async Task GetApplications_InactiveRecruiter_ReturnsForbid(
        AccountStatus status)
    {
        var recruiter = await _context.Users.FindAsync("R1");

        Assert.NotNull(recruiter);

        recruiter.AccountStatus = status;

        await _context.SaveChangesAsync();

        var result = await _controller.GetApplications("J1");

        Assert.IsType<ForbidResult>(result);
    }

    // TC13: Get application detail returns HTTP 200
    [Fact]
    public async Task GetApplicationDetail_ReturnsOk()
    {
        var result =
            await _controller.GetApplicationDetail("J1", "A1");

        var ok = Assert.IsType<OkObjectResult>(result);

        var response =
            Assert.IsType<RecruiterApplicationDetailResponse>(
                ok.Value);

        Assert.Equal("A1", response.ApplicationId);
        Assert.Equal("J1", response.JobId);
        Assert.Equal("C1", response.CandidateId);
        Assert.Equal("c1@example.com", response.CandidateEmail);
        Assert.Equal("0912345678", response.CandidatePhoneNumber);
        Assert.Equal("CV-01", response.CvId);
        Assert.Equal("APPLIED", response.Status);
        Assert.Equal("Test cover letter", response.CoverLetter);
    }

    // TC14: Unknown application returns HTTP 404
    [Fact]
    public async Task GetApplicationDetail_UnknownApplication_ReturnsNotFound()
    {
        var result = await _controller.GetApplicationDetail(
            "J1",
            "UNKNOWN");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // TC15: Foreign application returns HTTP 404
    [Fact]
    public async Task GetApplicationDetail_ForeignJob_ReturnsNotFound()
    {
        var result = await _controller.GetApplicationDetail(
            "J2",
            "A2");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // TC16: Application belongs to a different job
    [Fact]
    public async Task GetApplicationDetail_WrongJob_ReturnsNotFound()
    {
        var result = await _controller.GetApplicationDetail(
            "J1",
            "A2");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // TC17: Missing user identifier returns HTTP 401
    [Fact]
    public async Task GetApplicationDetail_MissingUserId_ReturnsUnauthorized()
    {
        SetCurrentUser(null);

        var result = await _controller.GetApplicationDetail(
            "J1",
            "A1");

        Assert.IsType<UnauthorizedResult>(result);
    }

    // TC18: Candidate cannot view application detail
    [Fact]
    public async Task GetApplicationDetail_Candidate_ReturnsForbid()
    {
        SetCurrentUser("C1", "CANDIDATE");

        var result = await _controller.GetApplicationDetail(
            "J1",
            "A1");

        Assert.IsType<ForbidResult>(result);
    }
}
