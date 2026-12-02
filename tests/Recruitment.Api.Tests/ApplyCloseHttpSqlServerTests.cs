using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;
using Xunit;
using Recruitment.Api.Dtos.Job;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class ApplyCloseHttpSqlServerTests : IAsyncLifetime
{
    private string? _connectionString;
    private WebApplicationFactory<Recruitment.Api.Controllers.FavoriteJobsController>? _factory;
    private HttpClient? _client;

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, o => o.CommandTimeout(30)).Options);

    public async Task InitializeAsync()
    {
        var builder = new SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")!);
        builder.InitialCatalog = "Recruitment_FinalHttpQA_" + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        try
        {
            await using (var db = MakeDb())
            {
                await db.Database.EnsureCreatedAsync();
                db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
                db.Categories.Add(new Category { CategoryId = "cat", Name = "Software" });
                db.Users.AddRange(NewUser("candidate-a", "CANDIDATE"),
                    NewUser("candidate-b", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
                db.Jobs.Add(new Job
                {
                    JobId = "job-open", Title = "QA Job", Description = "description",
                    Requirements = "requirements", Location = "Quy Nhon", Experience = "1 year",
                    NumberOfPositions = 2, JobType = JobType.FULL_TIME,
                    Deadline = DateTime.UtcNow.AddDays(5), Status = JobStatus.OPEN,
                    CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
                });
                db.CandidateCvs.AddRange(NewCv("cv-a", "candidate-a"), NewCv("cv-b", "candidate-b"));
                await db.SaveChangesAsync();
            }
            _factory = FavoriteHttpQaHost.Create(options =>
                options.UseSqlServer(_connectionString!, o => o.CommandTimeout(30)));
            _client = FavoriteHttpQaHost.Start(_factory);
            _client.Timeout = TimeSpan.FromSeconds(60);
            using var scope = _factory.Services.CreateScope();
            var actual = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(actual.Database.IsSqlServer());
            Assert.Equal(builder.InitialCatalog, actual.Database.GetDbConnection().Database);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, RoleId = role, Email = id + "@example.test",
        FullName = id, CompanyId = role == "RECRUITER" ? "co" : null,
        AccountStatus = AccountStatus.ACTIVE
    };

    private static CandidateCv NewCv(string id, string userId) => new()
    {
        CvId = id, UserId = userId, OriginalFileName = id + ".pdf",
        StorageKey = Guid.NewGuid().ToString("N") + ".pdf",
        ContentType = "application/pdf", FileSizeBytes = 100
    };

    private string Token(string id)
    {
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.AsNoTracking().Single(x => x.UserId == id);
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path,
        string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client!.SendAsync(request);
    }

    private Task<HttpResponseMessage> ApplyAsync(string token, string cv) =>
        SendAsync(HttpMethod.Post, "/api/applications", token, new { jobId = "job-open", cvId = cv });

    private Task<HttpResponseMessage> CloseAsync(string token) =>
        SendAsync(HttpMethod.Patch, "/api/recruiter/jobs/job-open/close", token);

    private async Task AssertContainsApplicationAsync(string path, string token, string applicationId)
    {
        using var response = await SendAsync(HttpMethod.Get, path, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(ContainsApplicationId(json.RootElement, applicationId),
            $"Application ID missing from {path}");
    }

    private static bool ContainsApplicationId(JsonElement value, string id)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return value.EnumerateObject().Any(p =>
                (p.Name.Equals("applicationId", StringComparison.OrdinalIgnoreCase) &&
                 p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == id) ||
                ContainsApplicationId(p.Value, id));
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(x => ContainsApplicationId(x, id));
        return false;
    }

    [ApplyLockSqlServerFact]
    public async Task Apply_Track_Recruiter_Close_TracksSameApplicationAndRejectsNewCandidate()
    {
        var a = Token("candidate-a");
        var b = Token("candidate-b");
        var recruiter = Token("recruiter");
        using var applied = await ApplyAsync(a, "cv-a");
        Assert.Equal(HttpStatusCode.Created, applied.StatusCode);
        await using var db = MakeDb();
        var row = await db.Applications.AsNoTracking().SingleAsync();
        using (var body = JsonDocument.Parse(await applied.Content.ReadAsStringAsync()))
            Assert.True(ContainsApplicationId(body.RootElement, row.ApplicationId));
        Assert.Equal("candidate-a", row.CandidateId);
        Assert.Equal("cv-a", row.CvId);
        await AssertContainsApplicationAsync("/api/applications", a, row.ApplicationId);
        await AssertContainsApplicationAsync("/api/candidate/applications", a, row.ApplicationId);
        await AssertContainsApplicationAsync("/api/candidate/applications/" + row.ApplicationId, a, row.ApplicationId);
        await AssertContainsApplicationAsync("/api/recruiter/jobs/job-open/applications", recruiter, row.ApplicationId);
        await AssertContainsApplicationAsync("/api/recruiter/jobs/job-open/applications/" + row.ApplicationId, recruiter, row.ApplicationId);
        using var close = await CloseAsync(recruiter);
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        using var rejected = await ApplyAsync(b, "cv-b");
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var other = await SendAsync(HttpMethod.Get, "/api/candidate/applications/" + row.ApplicationId, b);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        await AssertContainsApplicationAsync("/api/candidate/applications/" + row.ApplicationId, a, row.ApplicationId);
        await AssertContainsApplicationAsync("/api/recruiter/jobs/job-open/applications/" + row.ApplicationId, recruiter, row.ApplicationId);
        Assert.Equal(JobStatus.CLOSED, await db.Jobs.Select(j => j.Status).SingleAsync());
        Assert.Equal(row.ApplicationId, await db.Applications.Select(x => x.ApplicationId).SingleAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentApplyHttp_Returns201And409_ExactlyOneRow()
    {
        var token = Token("candidate-a");
        var responses = await Task.WhenAll(ApplyAsync(token, "cv-a"), ApplyAsync(token, "cv-a"));
        try
        {
            Assert.Equal(new[] { 201, 409 }, responses.Select(r => (int)r.StatusCode).OrderBy(x => x).ToArray());
            await using var db = MakeDb();
            var row = await db.Applications.AsNoTracking().SingleAsync();
            Assert.Equal("candidate-a", row.CandidateId);
            Assert.Equal("cv-a", row.CvId);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentApplyAndCloseHttp_OnlyConsistentOutcomePersists()
    {
        var candidate = Token("candidate-a");
        var recruiter = Token("recruiter");
        var responses = await Task.WhenAll(ApplyAsync(candidate, "cv-a"), CloseAsync(recruiter));
        try
        {
            var apply = responses[0];
            Assert.Equal(HttpStatusCode.OK, responses[1].StatusCode);
            Assert.Contains(apply.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict });
            await using var db = MakeDb();
            Assert.Equal(JobStatus.CLOSED, await db.Jobs.Select(j => j.Status).SingleAsync());
            var rows = await db.Applications.AsNoTracking().ToListAsync();
            if (apply.StatusCode == HttpStatusCode.Created)
                Assert.Equal("candidate-a", Assert.Single(rows).CandidateId);
            else
                Assert.Empty(rows);
            using var late = await ApplyAsync(Token("candidate-b"), "cv-b");
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Equal(rows.Count, await db.Applications.CountAsync());
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        _client = null;
        _factory = null;
        if (_connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        var name = builder.InitialCatalog;
        const string prefix = "Recruitment_FinalHttpQA_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");
        builder.InitialCatalog = "master";
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 90;
        command.CommandText = $@"IF DB_ID(@name) IS NOT NULL
BEGIN
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        _connectionString = null;
    }

    [ApplyLockSqlServerFact]
    public async Task UpdateClosedJobHttp_Returns409_AndPreservesJobSkillsAndApplication()
    {
        var candidateToken = Token("candidate-a");
        var recruiterToken = Token("recruiter");

        // Seed original and replacement skills.
        await using (var seedDb = MakeDb())
        {
            seedDb.Skills.AddRange(
                new Skill
                {
                    SkillId = "skill-old",
                    Name = "Java"
                },
                new Skill
                {
                    SkillId = "skill-new",
                    Name = "CSharp"
                }
            );

            seedDb.JobSkills.Add(new JobSkill
            {
                JobId = "job-open",
                SkillId = "skill-old"
            });

            await seedDb.SaveChangesAsync();
        }

        // Candidate submits an application before closing.
        using var applied = await ApplyAsync(
            candidateToken,
            "cv-a"
        );

        Assert.Equal(
            HttpStatusCode.Created,
            applied.StatusCode
        );

        Application originalApplication;

        await using (var snapshotDb = MakeDb())
        {
            originalApplication = await snapshotDb
                .Applications
                .AsNoTracking()
                .SingleAsync();
        }

        // Close the job through the real HTTP endpoint.
        using var closed = await CloseAsync(
            recruiterToken
        );

        Assert.Equal(
            HttpStatusCode.OK,
            closed.StatusCode
        );

        Dictionary<string, object?> originalJobValues;

        await using (var snapshotDb = MakeDb())
        {
            var originalJob = await snapshotDb.Jobs
                .SingleAsync(j => j.JobId == "job-open");

            Assert.Equal(
                JobStatus.CLOSED,
                originalJob.Status
            );

            var values = snapshotDb
                .Entry(originalJob)
                .CurrentValues;

            originalJobValues = values.Properties
                .ToDictionary(
                    p => p.Name,
                    p => values[p.Name]
                );
        }

        // Attempt to update the CLOSED job.
        var request = new UpdateJobRequest
        {
            Title = "Unauthorized closed job update",
            Description = "Updated description",
            Requirements = "Updated requirements",
            Location = "Da Nang",
            Experience = "3 years",
            NumberOfPositions = 10,
            JobType = JobType.FULL_TIME,
            SalaryMin = 1000,
            SalaryMax = 3000,
            Deadline = DateTime.UtcNow.AddDays(30),
            CategoryId = "cat",
            SkillIds = new List<string>
            {
                "skill-new"
            }
        };

        using var rejected = await SendAsync(
            HttpMethod.Put,
            "/api/recruiter/jobs/job-open",
            recruiterToken,
            request
        );

        Assert.Equal(
            HttpStatusCode.Conflict,
            rejected.StatusCode
        );

        using (var body = JsonDocument.Parse(
            await rejected.Content.ReadAsStringAsync()))
        {
            Assert.Equal(
                409,
                body.RootElement
                    .GetProperty("status")
                    .GetInt32()
            );

            Assert.Contains(
                "Job đã đóng",
                body.RootElement
                    .GetProperty("detail")
                    .GetString()!
            );
        }

        // Verify that no Job properties were modified.
        await using var verify = MakeDb();

        var job = await verify.Jobs
            .SingleAsync(j => j.JobId == "job-open");

        Assert.Equal(
            JobStatus.CLOSED,
            job.Status
        );

        var currentValues = verify
            .Entry(job)
            .CurrentValues;

        foreach (var original in originalJobValues)
        {
            Assert.Equal(
                original.Value,
                currentValues[original.Key]
            );
        }

        // Verify that JobSkills remain unchanged.
        var skillIds = await verify.JobSkills
            .AsNoTracking()
            .Where(js => js.JobId == "job-open")
            .Select(js => js.SkillId)
            .ToListAsync();

        Assert.Equal(
            "skill-old",
            Assert.Single(skillIds)
        );

        // Verify that the submitted Application
        // remains unchanged.
        var application = Assert.Single(
            await verify.Applications
                .AsNoTracking()
                .ToListAsync()
        );

        Assert.Equal(
            originalApplication.ApplicationId,
            application.ApplicationId
        );

        Assert.Equal(
            originalApplication.JobId,
            application.JobId
        );

        Assert.Equal(
            originalApplication.CandidateId,
            application.CandidateId
        );

        Assert.Equal(
            originalApplication.CvId,
            application.CvId
        );

        Assert.Equal(
            originalApplication.Status,
            application.Status
        );

        Assert.Equal(
            originalApplication.AppliedAtUtc,
            application.AppliedAtUtc
        );

        // Existing Application remains accessible
        // after the Job has been closed.
        await AssertContainsApplicationAsync(
            "/api/candidate/applications/" +
                application.ApplicationId,
            candidateToken,
            application.ApplicationId
        );

        await AssertContainsApplicationAsync(
            "/api/recruiter/jobs/job-open/applications/" +
                application.ApplicationId,
            recruiterToken,
            application.ApplicationId
        );

        // Closing again must remain idempotent.
        using var closedAgain = await CloseAsync(
            recruiterToken
        );

        Assert.Equal(
            HttpStatusCode.OK,
            closedAgain.StatusCode
        );

        using var closeBody = JsonDocument.Parse(
            await closedAgain.Content.ReadAsStringAsync()
        );

        Assert.True(
            closeBody.RootElement
                .GetProperty("alreadyClosed")
                .GetBoolean()
        );
    }

}