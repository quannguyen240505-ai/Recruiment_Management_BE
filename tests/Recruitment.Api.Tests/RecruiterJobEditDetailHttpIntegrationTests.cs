using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

// SCRUM-190: HTTP Integration Tests for Recruiter Job Edit Detail.
public sealed class RecruiterJobEditDetailHttpIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private readonly DateTime _deadline =
        DateTime.UtcNow.Date.AddDays(30);

    public RecruiterJobEditDetailHttpIntegrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");

                builder.UseSetting(
                    "Jwt:Key",
                    "SCRUM-190-Edit-Detail-HTTP-Test-Key-2026");

                builder.UseSetting(
                    "Jwt:Issuer",
                    "RecruitmentApi");

                builder.UseSetting(
                    "Jwt:Audience",
                    "RecruitmentClient");

                builder.ConfigureServices(services =>
                {
                    // Replace SQL Server with isolated SQLite.
                    services.RemoveAll<
                        DbContextOptions<AppDbContext>>();

                    services.AddDbContext<AppDbContext>(
                        options => options.UseSqlite(_connection));

                    // Disable the unrelated email background worker.
                    var worker = services.FirstOrDefault(d =>
                        d.ImplementationType ==
                        typeof(PasswordResetDeliveryWorker));

                    if (worker != null)
                    {
                        services.Remove(worker);
                    }
                });
            });

        _client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

        SeedDatabase();
    }

    // Create test users.
    private static User CreateUser(
        string id,
        string role,
        string? companyId = null)
    {
        return new User
        {
            UserId = id,
            Username = id.ToLowerInvariant(),
            Email = $"{id.ToLowerInvariant()}@test.local",
            FullName = id,
            RoleId = role,
            CompanyId = companyId,
            AccountStatus = AccountStatus.ACTIVE,
            CreatedAtUtc = DateTime.UtcNow
        };
    }

    // Create test jobs.
    private Job CreateJob(
        string id,
        JobStatus status)
    {
        return new Job
        {
            JobId = id,
            Title = "Backend Developer",
            Description = "Develop recruitment applications",
            Requirements = "C# and SQL Server",
            Location = "Da Nang",
            JobType = JobType.FULL_TIME,
            Experience = "2 years",
            NumberOfPositions = 3,
            SalaryMin = 12000000m,
            SalaryMax = 25000000m,
            Deadline = _deadline,
            Status = status,
            CreatedAt = DateTime.UtcNow,
            CategoryId = "CAT-01",
            CompanyId = "COMP-01",
            RecruiterId = "REC-01"
        };
    }

    // Seed isolated test database.
    private void SeedDatabase()
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        db.Database.EnsureCreated();

        db.Companies.Add(new Company
        {
            CompanyId = "COMP-01",
            Name = "QA Company"
        });

        db.Categories.Add(new Category
        {
            CategoryId = "CAT-01",
            Name = "Information Technology"
        });

        db.Skills.AddRange(
            new Skill
            {
                SkillId = "SK-01",
                Name = "C#"
            },
            new Skill
            {
                SkillId = "SK-02",
                Name = "SQL Server"
            });

        db.SaveChanges();

        // Recruiter owner, another recruiter and candidate.
        db.Users.AddRange(
            CreateUser(
                "REC-01",
                "RECRUITER",
                "COMP-01"),

            CreateUser(
                "REC-02",
                "RECRUITER",
                "COMP-01"),

            CreateUser(
                "CAN-01",
                "CANDIDATE"));

        db.SaveChanges();

        var deletedJob = CreateJob(
            "JOB-DELETED",
            JobStatus.OPEN);

        deletedJob.DeletedAtUtc = DateTime.UtcNow;

        db.Jobs.AddRange(
            CreateJob("JOB-OPEN", JobStatus.OPEN),
            CreateJob("JOB-CLOSED", JobStatus.CLOSED),
            deletedJob);

        db.SaveChanges();

        foreach (var jobId in new[]
        {
            "JOB-OPEN",
            "JOB-CLOSED",
            "JOB-DELETED"
        })
        {
            db.JobSkills.AddRange(
                new JobSkill
                {
                    JobId = jobId,
                    SkillId = "SK-01"
                },
                new JobSkill
                {
                    JobId = jobId,
                    SkillId = "SK-02"
                });
        }

        db.SaveChanges();
    }

    // Generate a real JWT using the application's service.
    private string TokenFor(string userId)
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var user = db.Users
            .AsNoTracking()
            .Single(u => u.UserId == userId);

        var tokenService = scope.ServiceProvider
            .GetRequiredService<JwtTokenService>();

        return tokenService.CreateToken(user).AccessToken;
    }

    // Send an HTTP GET through the real API pipeline.
    private async Task<HttpResponseMessage> GetAsync(
        string jobId,
        string? userId = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/recruiter/jobs/{jobId}");

        if (userId != null)
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    TokenFor(userId));
        }

        return await _client.SendAsync(request);
    }

    // TEST 1:
    // Owner can load all editable fields.
    [Fact]
    public async Task Owner_Get_Returns200_WithFullPrefill()
    {
        using var response = await GetAsync(
            "JOB-OPEN",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var detail = await response.Content
            .ReadFromJsonAsync<JobDetailResponse>();

        Assert.NotNull(detail);

        Assert.Equal("JOB-OPEN", detail.JobId);
        Assert.Equal("Backend Developer", detail.Title);

        Assert.Equal(
            "Develop recruitment applications",
            detail.Description);

        Assert.Equal(
            "C# and SQL Server",
            detail.Requirements);

        Assert.Equal("Da Nang", detail.Location);
        Assert.Equal("FULL_TIME", detail.JobType);
        Assert.Equal("2 years", detail.Experience);
        Assert.Equal(3, detail.NumberOfPositions);
        Assert.Equal(12000000m, detail.SalaryMin);
        Assert.Equal(25000000m, detail.SalaryMax);
        Assert.Equal(_deadline, detail.Deadline);
        Assert.Equal("OPEN", detail.Status);
        Assert.Equal("CAT-01", detail.CategoryId);

        // Company information.
        Assert.Equal(
            "COMP-01",
            detail.Company.CompanyId);

        Assert.Equal(
            "QA Company",
            detail.Company.Name);

        // Skill information for Edit Job UI.
        Assert.Equal(2, detail.Skills.Count);

        Assert.Contains(detail.Skills, skill =>
            skill.SkillId == "SK-01" &&
            skill.Name == "C#");

        Assert.Contains(detail.Skills, skill =>
            skill.SkillId == "SK-02" &&
            skill.Name == "SQL Server");
    }

    // TEST 2:
    // Guest cannot access recruiter endpoint.
    [Fact]
    public async Task Guest_Get_Returns401()
    {
        using var response = await GetAsync(
            "JOB-OPEN");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TEST 3:
    // Candidate cannot access recruiter endpoint.
    [Fact]
    public async Task Candidate_Get_Returns403()
    {
        using var response = await GetAsync(
            "JOB-OPEN",
            "CAN-01");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    // TEST 4:
    // A different recruiter cannot access the Job,
    // even if both recruiters belong to the same company.
    [Fact]
    public async Task OtherRecruiter_Get_Returns404()
    {
        using var response = await GetAsync(
            "JOB-OPEN",
            "REC-02");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 5:
    // A missing Job returns 404.
    [Fact]
    public async Task MissingJob_Get_Returns404()
    {
        using var response = await GetAsync(
            "JOB-MISSING",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 6:
    // A soft-deleted Job returns 404.
    [Fact]
    public async Task SoftDeletedJob_Get_Returns404()
    {
        using var response = await GetAsync(
            "JOB-DELETED",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 7:
    // Owner can still view a CLOSED Job.
    [Fact]
    public async Task Owner_ClosedJob_Get_Returns200()
    {
        using var response = await GetAsync(
            "JOB-CLOSED",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var detail = await response.Content
            .ReadFromJsonAsync<JobDetailResponse>();

        Assert.NotNull(detail);

        Assert.Equal("JOB-CLOSED", detail.JobId);
        Assert.Equal("CLOSED", detail.Status);
        Assert.Equal("Backend Developer", detail.Title);
        Assert.Equal("CAT-01", detail.CategoryId);
        Assert.Equal(2, detail.Skills.Count);
    }

    // TEST 8:
    // Owner can read a CLOSED Job,
    // but cannot update it.
    [Fact]
    public async Task Owner_ClosedJob_Put_Returns409_WithoutChanges()
    {
        // Verify that the CLOSED Job is readable.
        using var getResponse = await GetAsync(
            "JOB-CLOSED",
            "REC-01");

        Assert.Equal(
            HttpStatusCode.OK,
            getResponse.StatusCode);

        // Send a valid update payload.
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            "/api/recruiter/jobs/JOB-CLOSED");

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                TokenFor("REC-01"));

        request.Content = JsonContent.Create(new
        {
            title = "Closed Job Update Attempt",
            description = "Updated description",
            requirements = "Updated requirements",
            location = "Ha Noi",
            jobType = "PART_TIME",
            experience = "3 years",
            numberOfPositions = 10,
            salaryMin = 15000000m,
            salaryMax = 30000000m,
            deadline = _deadline,
            categoryId = "CAT-01",
            skillIds = new[] { "SK-02" }
        });

        using var putResponse =
            await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.Conflict,
            putResponse.StatusCode);

        // Verify that no Job data was modified.
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var job = await db.Jobs
            .AsNoTracking()
            .Include(j => j.JobSkills)
            .SingleAsync(j =>
                j.JobId == "JOB-CLOSED");

        Assert.Equal(
            JobStatus.CLOSED,
            job.Status);

        Assert.Equal(
            "Backend Developer",
            job.Title);

        Assert.Equal(
            "Develop recruitment applications",
            job.Description);

        Assert.Equal(
            "C# and SQL Server",
            job.Requirements);

        Assert.Equal("Da Nang", job.Location);
        Assert.Equal(JobType.FULL_TIME, job.JobType);
        Assert.Equal("2 years", job.Experience);
        Assert.Equal(3, job.NumberOfPositions);
        Assert.Equal(12000000m, job.SalaryMin);
        Assert.Equal(25000000m, job.SalaryMax);
        Assert.Equal(_deadline, job.Deadline);
        Assert.Equal("CAT-01", job.CategoryId);
        Assert.Equal("REC-01", job.RecruiterId);
        Assert.Equal("COMP-01", job.CompanyId);

        // Verify that JobSkills remain unchanged.
        var skillIds = job.JobSkills
            .Select(s => s.SkillId)
            .OrderBy(id => id)
            .ToArray();

        Assert.Equal(
            new[] { "SK-01", "SK-02" },
            skillIds);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}