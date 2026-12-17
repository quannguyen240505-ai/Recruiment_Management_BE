using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Controllers;
using Recruitment.Api.Dtos.Favorites;
using Recruitment.Api.Services.Favorites;

namespace Recruitment.Api.Tests;

public sealed class FavoriteJobsControllerTests
{
    private sealed class FakeService : IFavoriteJobService
    {
        public bool Created { get; set; } = true;
        public Task<IReadOnlyList<FavoriteJobResponse>> ListAsync(string candidateId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<FavoriteJobResponse>>(Array.Empty<FavoriteJobResponse>());
        public Task<FavoriteSaveResult> AddAsync(string candidateId, string jobId, CancellationToken ct = default)
            => Task.FromResult(new FavoriteSaveResult(Created,
                new FavoriteJobResponse(jobId, "Dev", "Co", "City", "FULL_TIME", "OPEN", DateTime.UtcNow.AddDays(5), DateTime.UtcNow, false, false, true)));
        public Task RemoveAsync(string candidateId, string jobId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private static FavoriteJobsController Controller(FakeService service, string? id = "candidate-a")
    {
        var claims = id is null ? Array.Empty<Claim>() : new[] { new Claim(ClaimTypes.NameIdentifier, id) };
        return new FavoriteJobsController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    [Fact]
    public async Task Add_Returns201WhenCreated_200WhenAlreadyExists()
    {
        var service = new FakeService();
        var controller = Controller(service);
        var first = Assert.IsType<ObjectResult>(await controller.Add("job-1", default));
        Assert.Equal(201, first.StatusCode);
        service.Created = false;
        Assert.IsType<OkObjectResult>(await controller.Add("job-1", default));
    }

    [Fact]
    public async Task ListAndRemove_Return200And204()
    {
        var controller = Controller(new FakeService());
        Assert.IsType<OkObjectResult>(await controller.List(default));
        Assert.IsType<NoContentResult>(await controller.Remove("job-1", default));
    }

    [Fact]
    public async Task MissingClaims_Returns401()
    {
        var controller = Controller(new FakeService(), null);
        Assert.IsType<UnauthorizedResult>(await controller.List(default));
        Assert.IsType<UnauthorizedResult>(await controller.Add("job-1", default));
        Assert.IsType<UnauthorizedResult>(await controller.Remove("job-1", default));
    }

    [Fact]
    public void Controller_RequiresCandidatePolicy()
    {
        var attribute = (AuthorizeAttribute)Assert.Single(
            typeof(FavoriteJobsController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true));
        Assert.Equal("RequireCandidateRole", attribute.Policy);
    }
}
