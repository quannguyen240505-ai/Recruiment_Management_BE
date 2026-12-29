using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Admin;

namespace Recruitment.Api.Tests.Admin;

public sealed class AdminDashboardControllerTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private AppDbContext _db = null!;
    private AdminDashboardController _controller = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).Options;
        _db = new AppDbContext(options);
        await _db.Database.EnsureCreatedAsync();
        _db.Users.Add(CreateUser("admin", "ADMIN"));
        await _db.SaveChangesAsync();
        _controller = new AdminDashboardController(new AdminDashboardService(_db));
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static User CreateUser(string id, string role,
        AccountStatus status = AccountStatus.ACTIVE, bool deleted = false)
    {
        return new User
        {
            UserId = id, Username = id,
            Email = id + "@example.test", FullName = id,
            RoleId = role, AccountStatus = status,
            DeletedAtUtc = deleted ? DateTime.UtcNow : null
        };
    }

    private void SetIdentity(string? id, string claimType = ClaimTypes.NameIdentifier)
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Role, "ADMIN")
        };
        if (id != null)
            claims.Add(new Claim(claimType, id));

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
            }
        };
    }

    [Fact]
    public async Task GetStatistics_ValidAdmin_ReturnsOkWithAllCounts()
    {
        SetIdentity("admin");
        var response = await _controller.GetStatistics();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        Assert.Equal(200, ok.StatusCode);
        var data = Assert.IsType<AdminDashboardStatisticsResponse>(ok.Value);
        Assert.Equal(1L, data.TotalUsers);
        Assert.Equal(0L, data.TotalCandidates);
        Assert.Equal(0L, data.TotalRecruiters);
        Assert.Equal(0L, data.TotalCompanies);
        Assert.Equal(0L, data.TotalJobs);
        Assert.Equal(0L, data.TotalApplications);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task GetStatistics_MissingIdentity_ReturnsUnauthorized(string? id)
    {
        SetIdentity(id);
        var response = await _controller.GetStatistics();
        Assert.IsType<UnauthorizedResult>(response.Result);
    }

    [Fact]
    public async Task GetStatistics_SubClaim_ReturnsOk()
    {
        SetIdentity("admin", "sub");
        var response = await _controller.GetStatistics();
        Assert.IsType<OkObjectResult>(response.Result);
    }

    [Fact]
    public async Task GetStatistics_UnknownUser_ReturnsForbid()
    {
        SetIdentity("missing-user");
        var response = await _controller.GetStatistics();
        Assert.IsType<ForbidResult>(response.Result);
    }

    [Theory]
    [InlineData("CANDIDATE", AccountStatus.ACTIVE, false)]
    [InlineData("RECRUITER", AccountStatus.ACTIVE, false)]
    [InlineData("ADMIN", AccountStatus.LOCKED, false)]
    [InlineData("ADMIN", AccountStatus.DISABLED, false)]
    [InlineData("ADMIN", AccountStatus.ACTIVE, true)]
    public async Task GetStatistics_InvalidDatabaseAccount_ReturnsForbid(
        string role, AccountStatus status, bool deleted)
    {
        _db.Users.Add(CreateUser("forbidden", role, status, deleted));
        await _db.SaveChangesAsync();
        SetIdentity("forbidden");
        var response = await _controller.GetStatistics();
        Assert.IsType<ForbidResult>(response.Result);
    }

    [Fact]
    public async Task GetStatistics_CancelledRequest_PropagatesCancellation()
    {
        SetIdentity("admin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _controller.GetStatistics(cts.Token));
    }

    [Fact]
    public async Task GetStatistics_DatabaseUnavailable_DoesNotReturnFakeStatistics()
    {
        SetIdentity("admin");
        await _connection.CloseAsync();
        await Assert.ThrowsAsync<SqliteException>(() => _controller.GetStatistics());
    }

    // TEST_METHODS
}
