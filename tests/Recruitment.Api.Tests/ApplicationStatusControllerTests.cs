using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;
using System.Security.Claims;

namespace Recruitment.Api.Tests;

public sealed class ApplicationStatusControllerTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private AppDbContext _db = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
        _db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
        _db.Users.AddRange(NewUser("recruiter", "RECRUITER"), NewUser("other", "RECRUITER"), NewUser("candidate", "CANDIDATE"));
        _db.Jobs.Add(new Job
        {
            JobId = "job", Title = "QA Job", Description = "Description",
            Requirements = "Requirements", Location = "Quy Nhon", Experience = "1 year",
            NumberOfPositions = 1, JobType = JobType.FULL_TIME,
            Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
            CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
        });
        _db.Applications.Add(new Application
        {
            ApplicationId = "app", JobId = "job", CandidateId = "candidate",
            Status = ApplicationStatus.APPLIED
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test",
        FullName = id, RoleId = role, AccountStatus = AccountStatus.ACTIVE,
        CompanyId = role == "RECRUITER" ? "co" : null
    };

    private ApplicationStatusController CreateController(string? userId)
    {
        var claims = new List<Claim>();
        if (userId != null)
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));

        return new ApplicationStatusController(new ApplicationStatusService(_db))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
                }
            }
        };
    }

    private Task<IActionResult> Update(string? userId, string expected = "APPLIED", string target = "UNDER_REVIEW", string app = "app")
        => CreateController(userId).UpdateStatus("job", app,
            new UpdateApplicationStatusRequest
            { ExpectedStatus = expected, TargetStatus = target, ExpectedVersion = 0 });

    [Fact]
    public async Task ValidRequest_ReturnsOk()
    {
        var response = Assert.IsType<OkObjectResult>(await Update("recruiter"));
        var result = Assert.IsType<UpdateApplicationStatusResponse>(response.Value);
        Assert.Equal("UNDER_REVIEW", result.Status);
        Assert.Equal("APPLIED", result.PreviousStatus);
        Assert.Equal(1L, result.StatusVersion);
        Assert.Single(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task MissingIdentity_ReturnsUnauthorized()
    {
        Assert.IsType<UnauthorizedResult>(await Update(null));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task Candidate_ReturnsForbidden()
    {
        Assert.IsType<ForbidResult>(await Update("candidate"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task OtherRecruiter_ReturnsNotFound()
    {
        Assert.IsType<NotFoundObjectResult>(await Update("other"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task MissingApplication_ReturnsNotFound()
    {
        Assert.IsType<NotFoundObjectResult>(await Update("recruiter", app: "missing"));
    }

    [Theory]
    [InlineData("999")]
    [InlineData("INVALID")]
    [InlineData("")]
    public async Task InvalidTarget_ReturnsBadRequest(string target)
    {
        Assert.IsType<BadRequestObjectResult>(await Update("recruiter", target: target));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task InvalidTransition_ReturnsConflict()
    {
        Assert.IsType<ConflictObjectResult>(await Update("recruiter", target: "ACCEPTED"));
        Assert.Empty(await _db.ApplicationStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task DuplicateRequest_ReturnsConflictAndKeepsOneHistory()
    {
        Assert.IsType<OkObjectResult>(await Update("recruiter"));
        Assert.IsType<ConflictObjectResult>(await Update("recruiter"));
        Assert.Single(await _db.ApplicationStatusHistories.ToListAsync());
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
