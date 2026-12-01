using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Recruitment.Api.Controllers;
using Recruitment.Api.Dtos.Applications;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

public sealed class ApplicationsControllerTests
{
    private sealed class StubService : IJobApplicationService
    {
        public Exception? Failure { get; set; }
        public string? LastCandidateId { get; private set; }
        public Task<JobApplicationResponse> ApplyAsync(string candidateId, string jobId,
            string cvId, CancellationToken ct = default)
        {
            LastCandidateId = candidateId;
            if (Failure is not null) throw Failure;
            return Task.FromResult(new JobApplicationResponse(
                "app1", jobId, cvId, "APPLIED", DateTime.UtcNow));
        }
        public Task<IReadOnlyList<JobApplicationResponse>> ListMineAsync(string candidateId,
            CancellationToken ct = default)
        {
            LastCandidateId = candidateId;
            if (Failure is not null) throw Failure;
            return Task.FromResult<IReadOnlyList<JobApplicationResponse>>(
                Array.Empty<JobApplicationResponse>());
        }
    }

    private static ApplicationsController Make(StubService service, string? userId = "candidate-a")
    {
        var claims = userId is null ? Array.Empty<Claim>() :
            new[] { new Claim(ClaimTypes.NameIdentifier, userId) };
        return new ApplicationsController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
                }
            }
        };
    }

    [Fact]
    public async Task ApplySuccess_Returns201AndUsesJwtCandidateId()
    {
        var service = new StubService();
        var r = Assert.IsAssignableFrom<ObjectResult>(await Make(service).Apply(
            new ApplyJobRequest { JobId = "job1", CvId = "cv1" }, default));
        Assert.Equal(201, r.StatusCode);
        Assert.Equal("candidate-a", service.LastCandidateId);
        Assert.Equal("APPLIED", Assert.IsType<JobApplicationResponse>(r.Value).Status);
    }

    [Fact]
    public async Task ListMine_UsesJwtCandidateId()
    {
        var service = new StubService();
        Assert.IsType<OkObjectResult>(await Make(service).ListMine(default));
        Assert.Equal("candidate-a", service.LastCandidateId);
    }

    [Fact]
    public async Task MissingJwtClaim_Returns401()
    {
        var c = Make(new StubService(), null);
        Assert.IsType<UnauthorizedResult>(await c.Apply(new ApplyJobRequest {JobId="a",CvId="b"},default));
        Assert.IsType<UnauthorizedResult>(await c.ListMine(default));
    }

    [Theory]
    [InlineData(typeof(ApplicationInputException), 400)]
    [InlineData(typeof(ApplicationJobNotFoundException), 404)]
    [InlineData(typeof(ApplicationCvNotFoundException), 404)]
    [InlineData(typeof(ApplicationJobUnavailableException), 409)]
    [InlineData(typeof(ApplicationAlreadyExistsException), 409)]
    public async Task ExpectedBusinessError_ReturnsCorrectStatus(Type exceptionType, int status)
    {
        var service = new StubService
        {
            Failure = (Exception)Activator.CreateInstance(exceptionType)!
        };
        var actual = Assert.IsAssignableFrom<ObjectResult>(await Make(service).Apply(
            new ApplyJobRequest { JobId = "job", CvId = "cv" }, default));
        Assert.Equal(status, actual.StatusCode);
    }

    [Fact]
    public async Task ApplicationAccessException_Returns403()
    {
        var c = Make(new StubService { Failure = new ApplicationAccessException() });
        Assert.IsType<ForbidResult>(await c.Apply(new ApplyJobRequest {JobId="a",CvId="b"}, default));
        Assert.IsType<ForbidResult>(await c.ListMine(default));
    }

    [Fact]
    public void Controller_RequiresCandidatePolicy()
    {
        var a = Assert.IsType<AuthorizeAttribute>(Assert.Single(
            typeof(ApplicationsController).GetCustomAttributes(typeof(AuthorizeAttribute), true)));
        Assert.Equal("RequireCandidateRole", a.Policy);
    }
}
