using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Cvs;

namespace Recruitment.Api.Tests;

[CollectionDefinition("CV HTTP isolated JWT QA", DisableParallelization = true)]
public sealed class CvHttpIsolatedJwtQaCollection { }

[Collection("CV HTTP isolated JWT QA")]
public sealed class CvHttpAuthorizationTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recruitment-cv-http-qa", Guid.NewGuid().ToString("N"));
    private SqliteConnection? _connection;
    private WebApplicationFactory<CvsController>? _factory;
    private HttpClient? _client;
    private static readonly byte[] Original = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF");
    private static readonly byte[] Replacement = Encoding.ASCII.GetBytes("%PDF-1.4\n2 0 obj\n<<>>\nendobj\n%%EOF");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _connection = new SqliteConnection("Data Source=:memory:");
        try
        {
            await _connection.OpenAsync();
            // CvsController is a public type in the actual API entry assembly.
            _factory = new WebApplicationFactory<CvsController>().WithWebHostBuilder(host =>
            {
                host.UseEnvironment("Testing");
                host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Database=NotUsedByCvHttpQa;Integrated Security=True;TrustServerCertificate=True",
                        ["Jwt:Key"] = "SCRUM-169-HTTP-Testing-Key-Not-For-Production-2026",
                        ["Jwt:Issuer"] = "RecruitmentApi",
                        ["Jwt:Audience"] = "RecruitmentClient"
                    }));
                host.ConfigureTestServices(services =>
                {
                    services.RemoveAll<DbContextOptions<AppDbContext>>();
                    services.RemoveAll<AppDbContext>();
                    services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection!));
                    services.RemoveAll<ICvService>();
                    // Keep the real service and replace only the filesystem root.
                    services.AddScoped<ICvService>(sp => new CvService(
                        sp.GetRequiredService<AppDbContext>(), new TestEnvironment(_root), sp.GetRequiredService<RequestMutationSession>()));
                });
            });
            _client = CreateClientWithTestJwt();
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(db.Database.IsSqlite());
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(NewUser("candidate-a", "CANDIDATE"),
                NewUser("candidate-b", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
            await db.SaveChangesAsync();
        }
        catch { await DisposeAsync(); throw; }
    }

    // Program captures Jwt:Key before ConfigureAppConfiguration callbacks run.
    // Provide the same test-only settings before the entry point starts.
    // This nonparallel collection scopes the process environment change to startup.
    private HttpClient CreateClientWithTestJwt()
    {
        var settings = new Dictionary<string, string>
        {
            ["Jwt__Key"] = "SCRUM-169-HTTP-Testing-Key-Not-For-Production-2026",
            ["Jwt__Issuer"] = "RecruitmentApi",
            ["Jwt__Audience"] = "RecruitmentClient"
        };
        var previous = settings.Keys.ToDictionary(k => k, k =>
            Environment.GetEnvironmentVariable(k, EnvironmentVariableTarget.Process));
        try
        {
            foreach (var pair in settings)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value, EnvironmentVariableTarget.Process);

            return _factory!.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
            });
        }
        finally
        {
            foreach (var pair in previous)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value, EnvironmentVariableTarget.Process);
        }
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, Email = id + "@example.test", FullName = id,
        RoleId = role, AccountStatus = AccountStatus.ACTIVE
    };

    private string Token(string id)
    {
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = db.Users.AsNoTracking().Single(u => u.UserId == id);
        return scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token = null, byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (bytes is not null)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "qa-cv.pdf");
            request.Content = form;
        }
        return await _client!.SendAsync(request);
    }

    private static async Task<string> ReadId(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("cvId").GetString()!;
    }

    private async Task<string> Upload(string token)
    {
        using var response = await Send(HttpMethod.Post, "/api/cvs", token, Original);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadId(response);
    }

    private async Task AssertStatus(HttpMethod method, string path, HttpStatusCode expected, string? token = null, byte[]? bytes = null)
    {
        using var response = await Send(method, path, token, bytes);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task AssertAllDenied(string cv, HttpStatusCode expected, string? token)
    {
        await AssertStatus(HttpMethod.Post, "/api/cvs", expected, token, Original);
        await AssertStatus(HttpMethod.Get, "/api/cvs", expected, token);
        await AssertStatus(HttpMethod.Get, $"/api/cvs/{cv}/download", expected, token);
        await AssertStatus(HttpMethod.Put, $"/api/cvs/{cv}", expected, token, Replacement);
        await AssertStatus(HttpMethod.Delete, $"/api/cvs/{cv}", expected, token);
        await AssertOriginalUnchanged(cv);
    }

    private async Task AssertOriginalUnchanged(string id)
    {
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = Assert.Single(await db.CandidateCvs.AsNoTracking().ToListAsync());
        Assert.Equal(id, row.CvId);
        Assert.Null(row.DeletedAtUtc);
        Assert.Null(row.ReplacedByCvId);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_root, "PrivateFiles", "Cvs")));
        Assert.Equal(Original, await System.IO.File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task Guest_AllCvOperations_Return401()
    {
        var id = await Upload(Token("candidate-a"));
        await AssertAllDenied(id, HttpStatusCode.Unauthorized, null);
    }

    [Fact]
    public async Task Recruiter_AllCandidateCvOperations_Return403()
    {
        var id = await Upload(Token("candidate-a"));
        await AssertAllDenied(id, HttpStatusCode.Forbidden, Token("recruiter"));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("role-changed")]
    public async Task PreviouslyIssuedCandidateJwt_IsRejectedAfterAccountChanges(string scenario)
    {
        var token = Token("candidate-a");
        var id = await Upload(token);
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.SingleAsync(u => u.UserId == "candidate-a");
            switch (scenario)
            {
                case "locked": user.AccountStatus = AccountStatus.LOCKED; break;
                case "disabled": user.AccountStatus = AccountStatus.DISABLED; break;
                case "deleted": user.DeletedAtUtc = DateTime.UtcNow; break;
                case "role-changed": user.RoleId = "RECRUITER"; break;
            }
            await db.SaveChangesAsync();
        }
        await AssertAllDenied(id, HttpStatusCode.Unauthorized, token);
    }

    [Fact]
    public async Task OtherCandidate_CannotListDownloadReplaceOrDeletePrivateCv()
    {
        var id = await Upload(Token("candidate-a"));
        var other = Token("candidate-b");
        using var list = await Send(HttpMethod.Get, "/api/cvs", other);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(0, json.RootElement.GetArrayLength());
        await AssertStatus(HttpMethod.Get, $"/api/cvs/{id}/download", HttpStatusCode.NotFound, other);
        await AssertStatus(HttpMethod.Put, $"/api/cvs/{id}", HttpStatusCode.NotFound, other, Replacement);
        await AssertStatus(HttpMethod.Delete, $"/api/cvs/{id}", HttpStatusCode.NotFound, other);
        await AssertOriginalUnchanged(id);
    }

    [Fact]
    public async Task Owner_UploadListDownloadReplaceDelete_PreservesHistoricalBytes()
    {
        var token = Token("candidate-a");
        var id = await Upload(token);
        using (var download = await Send(HttpMethod.Get, $"/api/cvs/{id}/download", token))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/pdf", download.Content.Headers.ContentType!.MediaType);
            Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal(Original, await download.Content.ReadAsByteArrayAsync());
        }
        using var replace = await Send(HttpMethod.Put, $"/api/cvs/{id}", token, Replacement);
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        var newId = await ReadId(replace);
        Assert.NotEqual(id, newId);
        await AssertStatus(HttpMethod.Get, $"/api/cvs/{id}/download", HttpStatusCode.NotFound, token);
        using (var list = await Send(HttpMethod.Get, "/api/cvs", token))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Assert.Equal(newId, Assert.Single(json.RootElement.EnumerateArray()).GetProperty("cvId").GetString());
        }
        using (var download = await Send(HttpMethod.Get, $"/api/cvs/{newId}/download", token))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(Replacement, await download.Content.ReadAsByteArrayAsync());
        }
        await AssertStatus(HttpMethod.Delete, $"/api/cvs/{newId}", HttpStatusCode.NoContent, token);
        await AssertStatus(HttpMethod.Get, $"/api/cvs/{newId}/download", HttpStatusCode.NotFound, token);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.CandidateCvs.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, cv => Assert.NotNull(cv.DeletedAtUtc));
        var old = rows.Single(cv => cv.CvId == id);
        Assert.Equal(newId, old.ReplacedByCvId);
        var folder = Path.Combine(_root, "PrivateFiles", "Cvs");
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Equal(Original, await System.IO.File.ReadAllBytesAsync(Path.Combine(folder, old.StorageKey)));
        Assert.Equal(Replacement, await System.IO.File.ReadAllBytesAsync(Path.Combine(folder, rows.Single(cv => cv.CvId == newId).StorageKey)));
    }

    private const string SubmittedJob = "submitted-job";
    private const string OtherJob = "other-job";

    private async Task<(string Cv, string Application)> SubmitCv()
    {
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Companies.Add(new Company { CompanyId = "cv-company", Name = "CV QA Company" });
            db.Categories.Add(new Category { CategoryId = "cv-category", Name = "IT" });
            var other = NewUser("other-recruiter", "RECRUITER");
            other.CompanyId = "cv-company";
            db.Users.Add(other);
            var owner = await db.Users.SingleAsync(u => u.UserId == "recruiter");
            owner.CompanyId = "cv-company";
            foreach (var id in new[] { SubmittedJob, OtherJob })
                db.Jobs.Add(new Job
                {
                    JobId = id, RecruiterId = "recruiter", CompanyId = "cv-company",
                    CategoryId = "cv-category", Title = "QA Job", Description = "QA",
                    Requirements = "QA", Location = "QA", Experience = "1 year",
                    NumberOfPositions = 1, JobType = JobType.FULL_TIME,
                    Status = JobStatus.OPEN, Deadline = DateTime.UtcNow.AddDays(5)
                });
            await db.SaveChangesAsync();
        }
        var token = Token("candidate-a");
        var cv = await Upload(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/applications");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new { jobId = SubmittedJob, cvId = cv });
        using var response = await _client!.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var verify = _factory!.Services.CreateScope();
        var row = await verify.ServiceProvider.GetRequiredService<AppDbContext>().Applications.AsNoTracking().SingleAsync();
        Assert.Equal(cv, row.CvId);
        return (cv, row.ApplicationId);
    }

    private static string SubmittedPath(string app, string job = SubmittedJob) =>
        $"/api/recruiter/jobs/{job}/applications/{app}/cv/download";

    private async Task AssertSubmittedBytes(string app, string recruiterToken)
    {
        using var response = await Send(HttpMethod.Get, SubmittedPath(app), recruiterToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(Original, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task RecruiterSubmittedCv_ReplacePreservesOriginalBytesAndCloseKeepsAccess()
    {
        var (cv, app) = await SubmitCv();
        var recruiter = Token("recruiter");
        var candidate = Token("candidate-a");
        await AssertSubmittedBytes(app, recruiter);
        using var replace = await Send(HttpMethod.Put, $"/api/cvs/{cv}", candidate, Replacement);
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        var replacementId = await ReadId(replace);
        Assert.NotEqual(cv, replacementId);
        await AssertStatus(HttpMethod.Get, $"/api/cvs/{cv}/download", HttpStatusCode.NotFound, candidate);
        await AssertSubmittedBytes(app, recruiter);
        await AssertStatus(HttpMethod.Delete, $"/api/cvs/{replacementId}", HttpStatusCode.NoContent, candidate);
        await AssertStatus(HttpMethod.Patch, $"/api/recruiter/jobs/{SubmittedJob}/close", HttpStatusCode.OK, recruiter);
        await AssertSubmittedBytes(app, recruiter);
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(cv, (await db.Applications.AsNoTracking().SingleAsync()).CvId);
    }

    [Fact]
    public async Task RecruiterSubmittedCv_LegacyWithoutVerifiedCv_Returns404()
    {
        var (cv, app) = await SubmitCv();
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Applications.SingleAsync();
            // Even an existing file ID must not be used via LegacyCvId.
            row.LegacyCvId = cv;
            row.CvId = null;
            await db.SaveChangesAsync();
        }
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.NotFound, Token("recruiter"));
    }

    [Fact]
    public async Task RecruiterSubmittedCv_DirectSoftDeletePreservesOriginalBytes()
    {
        var (cv, app) = await SubmitCv();
        await AssertStatus(HttpMethod.Delete, $"/api/cvs/{cv}", HttpStatusCode.NoContent, Token("candidate-a"));
        await AssertSubmittedBytes(app, Token("recruiter"));
    }

    [Fact]
    public async Task RecruiterSubmittedCv_GuestAndCandidateAreDenied()
    {
        var (_, app) = await SubmitCv();
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.Unauthorized);
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.Forbidden, Token("candidate-a"));
    }

    [Fact]
    public async Task RecruiterSubmittedCv_OtherRecruiterWrongJobAndMissingApplicationReturn404()
    {
        var (_, app) = await SubmitCv();
        var owner = Token("recruiter");
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.NotFound, Token("other-recruiter"));
        await AssertStatus(HttpMethod.Get, SubmittedPath(app, OtherJob), HttpStatusCode.NotFound, owner);
        await AssertStatus(HttpMethod.Get, SubmittedPath("missing-application"), HttpStatusCode.NotFound, owner);
        await AssertSubmittedBytes(app, owner);
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.Jobs.SingleAsync(j => j.JobId == SubmittedJob);
            job.DeletedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.NotFound, owner);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("role-changed")]
    public async Task RecruiterSubmittedCv_PreviouslyIssuedJwtCannotBypassCurrentAccountState(string scenario)
    {
        var (_, app) = await SubmitCv();
        var oldJwt = Token("recruiter");
        using (var scope = _factory!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.SingleAsync(u => u.UserId == "recruiter");
            switch (scenario)
            {
                case "locked": user.AccountStatus = AccountStatus.LOCKED; break;
                case "disabled": user.AccountStatus = AccountStatus.DISABLED; break;
                case "deleted": user.DeletedAtUtc = DateTime.UtcNow; break;
                case "role-changed": user.RoleId = "CANDIDATE"; break;
            }
            await db.SaveChangesAsync();
        }
        await AssertStatus(HttpMethod.Get, SubmittedPath(app), HttpStatusCode.Unauthorized, oldJwt);
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        _factory?.Dispose();
        if (_connection is not null) await _connection.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public TestEnvironment(string root) { ContentRootPath = root; WebRootPath = Path.Combine(root, "wwwroot"); }
        public string ApplicationName { get; set; } = "Recruitment.Api";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
