using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Jobs;

namespace Recruitment.Api.Tests;

public class AdminJobServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly AdminJobService _service;

    public AdminJobServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options;
        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();
        SeedData();
        _service = new AdminJobService(_db);
    }

    private static User CreateUser(string id, string role, string? company = null, AccountStatus status = AccountStatus.ACTIVE, bool deleted = false)
    {
        return new User
        {
            UserId = id, Username = id, Email = id + "@example.test",
            FullName = id, RoleId = role, CompanyId = company,
            AccountStatus = status,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };
    }

    private static Job CreateJob(string id, string title, string recruiter, string company, JobStatus status, bool deleted = false, bool expired = false)
    {
        return new Job
        {
            JobId = id, Title = title, Description = "Job description",
            Requirements = "CSharp", Location = "Quy Nhon",
            Experience = "2 years", NumberOfPositions = 2,
            JobType = JobType.FULL_TIME, CategoryId = "CAT-01",
            RecruiterId = recruiter, CompanyId = company, Status = status,
            Deadline = DateTime.UtcNow.AddDays(expired ? -5 : 30),
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };
    }

    private void SeedData()
    {
        _db.Companies.AddRange(
            new Company { CompanyId = "CO-01", Name = "Alpha Technology" },
            new Company { CompanyId = "CO-02", Name = "Beta Software" });
        _db.Categories.Add(new Category { CategoryId = "CAT-01", Name = "IT" });
        _db.Users.AddRange(
            CreateUser("ADMIN-01", "ADMIN"),
            CreateUser("ADMIN-02", "ADMIN"),
            CreateUser("ADMIN-LOCKED", "ADMIN", status: AccountStatus.LOCKED),
            CreateUser("ADMIN-DISABLED", "ADMIN", status: AccountStatus.DISABLED),
            CreateUser("ADMIN-DELETED", "ADMIN", deleted: true),
            CreateUser("REC-01", "RECRUITER", "CO-01"),
            CreateUser("REC-02", "RECRUITER", "CO-02"),
            CreateUser("CAN-01", "CANDIDATE"));

        _db.Jobs.AddRange(
            CreateJob("JOB-01", "Backend Developer", "REC-01", "CO-01", JobStatus.OPEN),
            CreateJob("JOB-02", "Frontend Developer", "REC-02", "CO-02", JobStatus.PAUSED),
            CreateJob("JOB-03", "QA Engineer", "REC-02", "CO-02", JobStatus.CLOSED),
            CreateJob("JOB-04", "Expired Backend Job", "REC-01", "CO-01", JobStatus.OPEN, expired: true),
            CreateJob("JOB-05", "Deleted Job", "REC-01", "CO-01", JobStatus.OPEN, deleted: true));
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private Task<CloseJobResponse?> CloseAsync(string jobId, string expectedStatus, string adminId = "ADMIN-01")
        => _service.CloseJobAsync(adminId, jobId, new AdminCloseJobRequest { ExpectedStatus = expectedStatus });

    private Task<JobStatus> ReadStatusAsync(string jobId)
        => _db.Jobs.AsNoTracking().Where(j => j.JobId == jobId).Select(j => j.Status).SingleAsync();

    [Theory]
    [InlineData("REC-01")]
    [InlineData("CAN-01")]
    [InlineData("ADMIN-LOCKED")]
    [InlineData("ADMIN-DISABLED")]
    [InlineData("ADMIN-DELETED")]
    [InlineData("UNKNOWN")]
    [InlineData("")]
    public async Task UnauthorizedUser_CannotListJobs(string userId)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.GetJobsAsync(userId));
    }

    [Theory]
    [InlineData("REC-01")]
    [InlineData("CAN-01")]
    [InlineData("ADMIN-LOCKED")]
    [InlineData("ADMIN-DISABLED")]
    [InlineData("ADMIN-DELETED")]
    [InlineData("UNKNOWN")]
    [InlineData("")]
    public async Task UnauthorizedUser_CannotReadJobDetail(string userId)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.GetJobDetailAsync(userId, "JOB-01"));
    }

    [Theory]
    [InlineData("REC-01")]
    [InlineData("CAN-01")]
    [InlineData("ADMIN-LOCKED")]
    [InlineData("ADMIN-DISABLED")]
    [InlineData("ADMIN-DELETED")]
    [InlineData("UNKNOWN")]
    [InlineData("")]
    public async Task UnauthorizedUser_CannotCloseJob(string userId)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => CloseAsync("JOB-01", "OPEN", userId));
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task ListJobs_IncludesAllCompanies()
    {
        var result = await _service.GetJobsAsync("ADMIN-01");
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(4, result.Items.Count());
        Assert.Contains(result.Items, j => j.CompanyName == "Alpha Technology");
        Assert.Contains(result.Items, j => j.CompanyName == "Beta Software");
        Assert.DoesNotContain(result.Items, j => j.JobId == "JOB-05");
        Assert.Contains(result.Items, j => j.JobId == "JOB-04");
    }

    [Theory]
    [InlineData("backend", 2)]
    [InlineData("BACKEND", 2)]
    [InlineData("  backend  ", 2)]
    [InlineData("Beta Software", 2)]
    [InlineData("QA Engineer", 1)]
    [InlineData("not-found", 0)]
    [InlineData("   ", 4)]
    public async Task SearchJobs_ReturnsMatchingRows(string search, int count)
    {
        var result = await _service.GetJobsAsync("ADMIN-01", search: search);
        Assert.Equal(count, result.TotalCount);
        Assert.Equal(count, result.Items.Count());
    }

    [Theory]
    [InlineData("OPEN", 2)]
    [InlineData("PAUSED", 1)]
    [InlineData("CLOSED", 1)]
    [InlineData("open", 2)]
    public async Task FilterJobs_ReturnsExpectedStatus(string status, int count)
    {
        var result = await _service.GetJobsAsync("ADMIN-01", status: status);
        Assert.Equal(count, result.TotalCount);
        Assert.All(result.Items, j => Assert.Equal(status.ToUpperInvariant(), j.Status));
    }

    [Fact]
    public async Task SearchAndStatus_CanBeCombined()
    {
        var result = await _service.GetJobsAsync("ADMIN-01", search: "Beta", status: "PAUSED");
        Assert.Equal("JOB-02", Assert.Single(result.Items).JobId);
        Assert.Equal(1, result.TotalCount);
    }

    [Theory]
    [InlineData("UNKNOWN")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("999")]
    public async Task InvalidStatus_ThrowsArgumentException(string status)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.GetJobsAsync("ADMIN-01", status: status));
    }

    [Fact]
    public async Task Pagination_ReturnsStableNonOverlappingPages()
    {
        var first = await _service.GetJobsAsync("ADMIN-01", page: 1, pageSize: 2);
        var second = await _service.GetJobsAsync("ADMIN-01", page: 2, pageSize: 2);
        Assert.Equal(4, first.TotalCount);
        Assert.Equal(4, second.TotalCount);
        Assert.Equal(1, first.Page);
        Assert.Equal(2, second.Page);
        Assert.Equal(2, first.PageSize);
        Assert.Equal(new[] { "JOB-01", "JOB-02" }, first.Items.Select(j => j.JobId));
        Assert.Equal(new[] { "JOB-03", "JOB-04" }, second.Items.Select(j => j.JobId));
    }

    [Fact]
    public async Task PageBeyondEnd_ReturnsEmptyItems()
    {
        var result = await _service.GetJobsAsync("ADMIN-01", page: 10, pageSize: 2);
        Assert.Empty(result.Items);
        Assert.Equal(4, result.TotalCount);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    [InlineData(2147483647, 100)]
    public async Task InvalidPagination_ThrowsArgumentException(int page, int pageSize)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.GetJobsAsync("ADMIN-01", page: page, pageSize: pageSize));
    }

    [Theory]
    [InlineData("JOB-01", "OPEN", "Alpha Technology")]
    [InlineData("JOB-02", "PAUSED", "Beta Software")]
    [InlineData("JOB-03", "CLOSED", "Beta Software")]
    [InlineData("JOB-04", "OPEN", "Alpha Technology")]
    public async Task GetDetail_ReturnsJobsAcrossCompanies(string jobId, string status, string company)
    {
        var result = await _service.GetJobDetailAsync("ADMIN-01", jobId);
        Assert.NotNull(result);
        Assert.Equal(jobId, result.JobId);
        Assert.Equal(status, result.Status);
        Assert.Equal(company, result.Company.Name);
        Assert.Equal("Job description", result.Description);
    }

    [Theory]
    [InlineData("JOB-05")]
    [InlineData("UNKNOWN")]
    public async Task GetDetail_MissingOrDeleted_ReturnsNull(string jobId)
    {
        Assert.Null(await _service.GetJobDetailAsync("ADMIN-01", jobId));
    }

    [Theory]
    [InlineData("JOB-01", "OPEN")]
    [InlineData("JOB-02", "PAUSED")]
    [InlineData("JOB-04", "OPEN")]
    public async Task CloseJob_ValidStatus_PersistsClosed(string jobId, string expected)
    {
        var result = await CloseAsync(jobId, expected);
        Assert.NotNull(result);
        Assert.Equal(jobId, result.JobId);
        Assert.Equal("CLOSED", result.Status);
        Assert.False(result.AlreadyClosed);
        Assert.Equal(JobStatus.CLOSED, await ReadStatusAsync(jobId));
    }

    [Fact]
    public async Task CloseJob_RepeatedRequest_IsIdempotent()
    {
        var first = await CloseAsync("JOB-01", "OPEN", "ADMIN-01");
        var second = await CloseAsync("JOB-01", "OPEN", "ADMIN-02");
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.False(first.AlreadyClosed);
        Assert.True(second.AlreadyClosed);
        Assert.Equal(JobStatus.CLOSED, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("OPEN")]
    [InlineData("PAUSED")]
    [InlineData("CLOSED")]
    public async Task CloseJob_AlreadyClosed_ReturnsSuccess(string expected)
    {
        var result = await CloseAsync("JOB-03", expected);
        Assert.NotNull(result);
        Assert.True(result.AlreadyClosed);
        Assert.Equal("CLOSED", result.Status);
    }

    [Theory]
    [InlineData("JOB-01", "PAUSED", JobStatus.OPEN)]
    [InlineData("JOB-02", "OPEN", JobStatus.PAUSED)]
    [InlineData("JOB-01", "CLOSED", JobStatus.OPEN)]
    public async Task CloseJob_StaleStatus_ThrowsConflictWithoutMutation(string jobId, string expected, JobStatus actual)
    {
        await Assert.ThrowsAsync<AdminJobConflictException>(() => CloseAsync(jobId, expected));
        Assert.Equal(actual, await ReadStatusAsync(jobId));
    }

    [Theory]
    [InlineData("INVALID")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("")]
    public async Task CloseJob_InvalidExpectedStatus_DoesNotMutate(string status)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CloseAsync("JOB-01", status));
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("JOB-05")]
    [InlineData("UNKNOWN")]
    public async Task CloseJob_MissingOrDeleted_ReturnsNull(string jobId)
    {
        Assert.Null(await CloseAsync(jobId, "OPEN"));
    }

    [Fact]
    public async Task CloseJob_OnlyChangesStatus()
    {
        var before = await _db.Jobs.AsNoTracking().SingleAsync(j => j.JobId == "JOB-01");
        var original = _db.Entry(before).CurrentValues;
        var snapshot = original.Properties.Where(p => p.Name != nameof(Job.Status))
            .ToDictionary(p => p.Name, p => original[p.Name]);
        await CloseAsync("JOB-01", "OPEN");
        var after = await _db.Jobs.AsNoTracking().SingleAsync(j => j.JobId == "JOB-01");
        var values = _db.Entry(after).CurrentValues;
        Assert.Equal(JobStatus.CLOSED, after.Status);
        foreach (var property in snapshot)
            Assert.Equal(property.Value, values[property.Key]);
    }

    private AdminJobsController CreateController(string? userId)
    {
        var claims = userId == null
            ? Array.Empty<Claim>()
            : new[] { new Claim(ClaimTypes.NameIdentifier, userId) };
        return new AdminJobsController(_service)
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

    [Fact]
    public void Controller_RequiresAdminPolicy()
    {
        var attribute = Assert.Single(typeof(AdminJobsController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>());
        Assert.Equal("RequireAdminRole", attribute.Policy);
    }

    [Fact]
    public async Task Controller_GuestCannotAccessAnyEndpoint()
    {
        var controller = CreateController(null);
        Assert.IsType<UnauthorizedResult>(await controller.GetJobs());
        Assert.IsType<UnauthorizedResult>(await controller.GetJobDetail("JOB-01", default));
        Assert.IsType<UnauthorizedResult>(await controller.CloseJob("JOB-01", new AdminCloseJobRequest { ExpectedStatus = "OPEN" }, default));
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("REC-01")]
    [InlineData("CAN-01")]
    [InlineData("ADMIN-LOCKED")]
    [InlineData("ADMIN-DISABLED")]
    [InlineData("ADMIN-DELETED")]
    [InlineData("UNKNOWN")]
    public async Task Controller_InvalidAccount_Returns403(string userId)
    {
        var controller = CreateController(userId);
        var list = Assert.IsType<ObjectResult>(await controller.GetJobs());
        var detail = Assert.IsType<ObjectResult>(await controller.GetJobDetail("JOB-01", default));
        var close = Assert.IsType<ObjectResult>(await controller.CloseJob("JOB-01", new AdminCloseJobRequest { ExpectedStatus = "OPEN" }, default));
        Assert.Equal(403, list.StatusCode);
        Assert.Equal(403, detail.StatusCode);
        Assert.Equal(403, close.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Fact]
    public async Task Controller_AdminCanListJobs()
    {
        var result = await CreateController("ADMIN-01").GetJobs();
        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Controller_AdminCanReadJobDetail()
    {
        var result = await CreateController("ADMIN-01").GetJobDetail("JOB-02", default);
        Assert.IsType<OkObjectResult>(result);
    }

    [Theory]
    [InlineData("JOB-01", "OPEN")]
    [InlineData("JOB-02", "PAUSED")]
    public async Task Controller_AdminCanCloseJob(string jobId, string expected)
    {
        var result = await CreateController("ADMIN-01").CloseJob(jobId, new AdminCloseJobRequest { ExpectedStatus = expected }, default);
        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<CloseJobResponse>(ok.Value);
        Assert.Equal("CLOSED", body.Status);
        Assert.False(body.AlreadyClosed);
        Assert.Equal(JobStatus.CLOSED, await ReadStatusAsync(jobId));
    }

    [Fact]
    public async Task Controller_AlreadyClosed_Returns200()
    {
        var result = await CreateController("ADMIN-01").CloseJob("JOB-03", new AdminCloseJobRequest { ExpectedStatus = "OPEN" }, default);
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.True(Assert.IsType<CloseJobResponse>(ok.Value).AlreadyClosed);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 101)]
    public async Task Controller_InvalidPagination_Returns400(int page, int pageSize)
    {
        var result = Assert.IsType<ObjectResult>(await CreateController("ADMIN-01").GetJobs(page: page, pageSize: pageSize));
        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task Controller_InvalidFilter_Returns400()
    {
        var result = Assert.IsType<ObjectResult>(await CreateController("ADMIN-01").GetJobs(status: "INVALID"));
        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task Controller_InvalidExpectedStatus_Returns400()
    {
        var result = Assert.IsType<ObjectResult>(await CreateController("ADMIN-01").CloseJob("JOB-01", new AdminCloseJobRequest { ExpectedStatus = "INVALID" }, default));
        Assert.Equal(400, result.StatusCode);
        Assert.Equal(JobStatus.OPEN, await ReadStatusAsync("JOB-01"));
    }

    [Theory]
    [InlineData("UNKNOWN")]
    [InlineData("JOB-05")]
    public async Task Controller_MissingOrDeletedJob_Returns404(string jobId)
    {
        var controller = CreateController("ADMIN-01");
        var detail = Assert.IsType<ObjectResult>(await controller.GetJobDetail(jobId, default));
        var close = Assert.IsType<ObjectResult>(await controller.CloseJob(jobId, new AdminCloseJobRequest { ExpectedStatus = "OPEN" }, default));
        Assert.Equal(404, detail.StatusCode);
        Assert.Equal(404, close.StatusCode);
    }

    [Theory]
    [InlineData("JOB-01", "PAUSED", JobStatus.OPEN)]
    [InlineData("JOB-02", "OPEN", JobStatus.PAUSED)]
    public async Task Controller_StaleStatus_Returns409(string jobId, string expected, JobStatus actual)
    {
        var result = Assert.IsType<ObjectResult>(await CreateController("ADMIN-01").CloseJob(jobId, new AdminCloseJobRequest { ExpectedStatus = expected }, default));
        Assert.Equal(409, result.StatusCode);
        Assert.Equal(actual, await ReadStatusAsync(jobId));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
