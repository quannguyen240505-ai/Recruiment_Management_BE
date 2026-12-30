
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

// SCRUM-191: Kiem thu HTTP API Update Job
public sealed class UpdateJobHttpIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            Converters =
            {
                new JsonStringEnumConverter(
                    JsonNamingPolicy.SnakeCaseUpper)
            }
        };

    private readonly SqliteConnection _connection;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public UpdateJobHttpIntegrationTests()
    {
        // Database rieng cho moi test
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");

                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["Jwt:Key"] =
                                "SCRUM-191-Update-Job-Http-Integration-Key-2026",
                            ["Jwt:Issuer"] = "RecruitmentApi",
                            ["Jwt:Audience"] = "RecruitmentClient"
                        });
                });

                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<
                        DbContextOptions<AppDbContext>>();
                    services.RemoveAll<AppDbContext>();

                    services.AddDbContext<AppDbContext>(
                        options => options.UseSqlite(_connection));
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

    // Du lieu Update Job hop le
    private static UpdateJobRequest ValidUpdate() => new()
    {
        Title = "Updated Job",
        Description = "Updated description",
        Requirements = "C# and SQL",
        Location = "Da Nang",
        JobType = JobType.PART_TIME,
        Experience = "3 years",
        NumberOfPositions = 3,
        SalaryMin = 1500m,
        SalaryMax = 3000m,
        Deadline = DateTime.UtcNow.Date.AddDays(45),
        CategoryId = "CAT-02",
        SkillIds = new List<string> { "SKILL-02" }
    };

    private static User CreateUser(
        string id,
        string role,
        string? companyId = null) => new()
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

    private static Job CreateJob(
        string id,
        JobStatus status,
        int deadlineDays) => new()
        {
            JobId = id,
            Title = "Original Job",
            Description = "Original description",
            Requirements = "Original requirements",
            Location = "Ha Noi",
            JobType = JobType.FULL_TIME,
            Experience = "2 years",
            NumberOfPositions = 2,
            SalaryMin = 1000m,
            SalaryMax = 2000m,
            Deadline = DateTime.UtcNow.Date.AddDays(deadlineDays),
            Status = status,
            CreatedAt = DateTime.UtcNow,
            RecruiterId = "REC-01",
            CompanyId = "COMP-01",
            CategoryId = "CAT-01"
        };

    // Tao du lieu gia lap
    private void SeedDatabase()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        db.Database.EnsureCreated();

        db.Companies.Add(new Company
        {
            CompanyId = "COMP-01",
            Name = "Test Company"
        });

        db.Categories.AddRange(
            new Category { CategoryId = "CAT-01", Name = "IT" },
            new Category { CategoryId = "CAT-02", Name = "Design" }
        );

        db.Skills.AddRange(
            new Skill { SkillId = "SKILL-01", Name = "C#" },
            new Skill { SkillId = "SKILL-02", Name = "SQL" }
        );

        db.Users.AddRange(
            CreateUser("REC-01", "RECRUITER", "COMP-01"),
            CreateUser("REC-02", "RECRUITER", "COMP-01"),
            CreateUser("CAN-01", "CANDIDATE"),
            CreateUser("REC-LOCKED", "RECRUITER", "COMP-01")
        );

        db.SaveChanges();

        db.Users.Single(u => u.UserId == "REC-LOCKED")
            .AccountStatus = AccountStatus.LOCKED;

        db.Jobs.AddRange(
            CreateJob("JOB-OPEN", JobStatus.OPEN, 30),
            CreateJob("JOB-CLOSED", JobStatus.CLOSED, 30),
            CreateJob("JOB-EXPIRED", JobStatus.OPEN, -1),
            CreateJob("JOB-PAUSED", JobStatus.PAUSED, 30),
            CreateJob("JOB-DELETED", JobStatus.OPEN, 30)
        );

        db.SaveChanges();

        foreach (var id in new[]
        {
            "JOB-OPEN",
            "JOB-CLOSED",
            "JOB-EXPIRED",
            "JOB-PAUSED",
            "JOB-DELETED"
        })
        {
            db.JobSkills.Add(new JobSkill
            {
                JobId = id,
                SkillId = "SKILL-01"
            });
        }

        db.Jobs.Single(j => j.JobId == "JOB-DELETED")
            .DeletedAtUtc = DateTime.UtcNow;

        db.SaveChanges();
    }

    // Tao JWT cua user
    private string TokenFor(string userId)
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        var user = db.Users.AsNoTracking()
            .Single(u => u.UserId == userId);

        return scope.ServiceProvider
            .GetRequiredService<JwtTokenService>()
            .CreateToken(user).AccessToken;
    }

    // Gui HTTP PUT den Update Job API
    private async Task<HttpResponseMessage> PutAsync(
        string jobId,
        UpdateJobRequest payload,
        string? userId = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/recruiter/jobs/{jobId}");

        request.Content = JsonContent.Create(
            payload,
            options: JsonOptions);

        if (userId != null)
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    TokenFor(userId));
        }

        return await _client.SendAsync(request);
    }

    // Doc lai du lieu da luu
    private async Task<Job> ReadJobAsync(string id)
    {
        using var scope = _factory.Services.CreateScope();

        var db = scope.ServiceProvider
            .GetRequiredService<AppDbContext>();

        return await db.Jobs
            .AsNoTracking()
            .Include(j => j.JobSkills)
            .SingleAsync(j => j.JobId == id);
    }

    // TEST 1: Guest -> 401
    [Fact]
    public async Task Guest_Put_Returns401()
    {
        using var response = await PutAsync(
            "JOB-OPEN", ValidUpdate());

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // TEST 2: Candidate -> 403
    [Fact]
    public async Task Candidate_Put_Returns403()
    {
        using var response = await PutAsync(
            "JOB-OPEN", ValidUpdate(), "CAN-01");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
    }

    // TEST 3: Recruiter khong so huu Job -> 403
    [Fact]
    public async Task OtherRecruiter_Returns403()
    {
        using var response = await PutAsync(
            "JOB-OPEN", ValidUpdate(), "REC-02");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);

        var job = await ReadJobAsync("JOB-OPEN");

        Assert.Equal("Original Job", job.Title);
    }

    // TEST 4: Owner update thanh cong -> 200
    [Fact]
    public async Task Owner_Update_PersistsChanges()
    {
        using var response = await PutAsync(
            "JOB-OPEN", ValidUpdate(), "REC-01");

        Assert.Equal(
            HttpStatusCode.OK,
            response.StatusCode);

        var result = await response.Content
            .ReadFromJsonAsync<JobResponse>();

        Assert.NotNull(result);
        Assert.Equal("JOB-OPEN", result.JobId);
        Assert.Equal("Updated Job", result.Title);
        Assert.Equal("OPEN", result.Status);

        var job = await ReadJobAsync("JOB-OPEN");

        Assert.Equal("Updated Job", job.Title);
        Assert.Equal("Updated description", job.Description);
        Assert.Equal("Da Nang", job.Location);
        Assert.Equal(JobType.PART_TIME, job.JobType);
        Assert.Equal(3, job.NumberOfPositions);
        Assert.Equal(1500m, job.SalaryMin);
        Assert.Equal(3000m, job.SalaryMax);
        Assert.Equal("CAT-02", job.CategoryId);

        // Khong duoc thay doi owner va company
        Assert.Equal("REC-01", job.RecruiterId);
        Assert.Equal("COMP-01", job.CompanyId);
        Assert.Equal(JobStatus.OPEN, job.Status);

        // Skills phai duoc cap nhat
        var skill = Assert.Single(job.JobSkills);
        Assert.Equal("SKILL-02", skill.SkillId);
    }

    // TEST 5-6: Closed/Expired -> 409
    [Theory]
    [InlineData("JOB-CLOSED")]
    [InlineData("JOB-EXPIRED")]
    public async Task ClosedOrExpired_Returns409(string jobId)
    {
        using var response = await PutAsync(
            jobId, ValidUpdate(), "REC-01");

        Assert.Equal(
            HttpStatusCode.Conflict,
            response.StatusCode);

        var job = await ReadJobAsync(jobId);

        Assert.Equal("Original Job", job.Title);
    }

    // TEST 7: PAUSED van duoc edit
    [Fact]
    public async Task PausedJob_Update_Succeeds()
    {
        using var response = await PutAsync(
            "JOB-PAUSED", ValidUpdate(), "REC-01");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var job = await ReadJobAsync("JOB-PAUSED");

        Assert.Equal("Updated Job", job.Title);
        Assert.Equal(JobStatus.PAUSED, job.Status);
    }

    // TEST 8: Job khong ton tai -> 404
    [Fact]
    public async Task MissingJob_Returns404()
    {
        using var response = await PutAsync(
            "MISSING", ValidUpdate(), "REC-01");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 9: Soft deleted Job -> 404
    [Fact]
    public async Task DeletedJob_Returns404()
    {
        using var response = await PutAsync(
            "JOB-DELETED", ValidUpdate(), "REC-01");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);
    }

    // TEST 10: Title trong -> 400
    [Fact]
    public async Task EmptyTitle_Returns400()
    {
        var request = ValidUpdate();
        request.Title = "";

        using var response = await PutAsync(
            "JOB-OPEN", request, "REC-01");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);
    }

    // TEST 11: Salary sai -> 400
    [Fact]
    public async Task InvalidSalary_Returns400()
    {
        var request = ValidUpdate();
        request.SalaryMin = 5000m;
        request.SalaryMax = 1000m;

        using var response = await PutAsync(
            "JOB-OPEN", request, "REC-01");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);

        var job = await ReadJobAsync("JOB-OPEN");

        Assert.Equal("Original Job", job.Title);
    }

    // TEST 12: Category khong ton tai -> 400
    [Fact]
    public async Task UnknownCategory_Returns400()
    {
        var request = ValidUpdate();
        request.CategoryId = "CAT-UNKNOWN";

        using var response = await PutAsync(
            "JOB-OPEN", request, "REC-01");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);
    }

    // TEST 13: Skill trung lap -> 400
    [Fact]
    public async Task DuplicateSkills_Returns400()
    {
        var request = ValidUpdate();

        request.SkillIds = new List<string>
        {
            "SKILL-01",
            "SKILL-01"
        };

        using var response = await PutAsync(
            "JOB-OPEN", request, "REC-01");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);
    }

    // TEST 14: Recruiter bi khoa -> 401
    [Fact]
    public async Task LockedRecruiter_Returns401()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();

            var job = await db.Jobs
                .SingleAsync(j => j.JobId == "JOB-OPEN");

            job.RecruiterId = "REC-LOCKED";

            await db.SaveChangesAsync();
        }

        using var response = await PutAsync(
            "JOB-OPEN", ValidUpdate(), "REC-LOCKED");

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);

        var unchangedJob = await ReadJobAsync("JOB-OPEN");

        Assert.Equal("Original Job", unchangedJob.Title);
        Assert.Equal("REC-LOCKED", unchangedJob.RecruiterId);

        var skill = Assert.Single(unchangedJob.JobSkills);
        Assert.Equal("SKILL-01", skill.SkillId);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _connection.Dispose();
    }
}
