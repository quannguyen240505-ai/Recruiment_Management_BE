using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Cvs;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Tests;

public sealed class CvMutationSqlServerTheoryAttribute : TheoryAttribute
{
    public CvMutationSqlServerTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[Collection("Apply lock SQL Server QA")]
public sealed class AdminCvLockHttpQaTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminCvLockQA_";
    private const string Item = "/api/cvs";
    private string? connectionString;
    private WebApplicationFactory<FavoriteJobsController>? factory;
    private HttpClient? client;
    private readonly BeforeUserLockGate gate = new();
    private readonly FailCvSave failSave = new();
    private readonly string root = Path.Combine(Path.GetTempPath(), "recruitment-cv-lock-qa", Guid.NewGuid().ToString("N"));
    private string Folder => Path.Combine(root, "PrivateFiles", "Cvs");
    private static readonly byte[] Original = Encoding.ASCII.GetBytes("%PDF-1.4\noriginal QA\n%%EOF");
    private static readonly byte[] Replacement = Encoding.ASCII.GetBytes("%PDF-1.4\nreplacement QA\n%%EOF");
    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(connectionString!, o => o.CommandTimeout(30)).Options);

    public async Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("SQL Server QA required.");
        var builder = new SqlConnectionStringBuilder(input);
        var server = builder.DataSource;
        if (server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        if (!server.Equals(@"(localdb)\RecruitlySCRUM219", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@"localhost\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQLEXPRESS or RecruitlySCRUM219 LocalDB is allowed.");
        builder.InitialCatalog = Prefix + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        connectionString = builder.ConnectionString;
        try
        {
            await using (var db = MakeDb())
            {
                await db.Database.EnsureCreatedAsync();
                db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
                db.Categories.Add(new Category { CategoryId = "cat", Name = "IT" });
                db.Users.AddRange(AdminUserStatusHttpTests.NewUser("admin", "ADMIN"),
                    AdminUserStatusHttpTests.NewUser("alice", "CANDIDATE"),
                    AdminUserStatusHttpTests.NewUser("recruiter", "RECRUITER"));
                db.Jobs.Add(new Job
                {
                    JobId = "job", RecruiterId = "recruiter", CompanyId = "co", CategoryId = "cat",
                    Title = "QA", Description = "QA", Requirements = "QA", Location = "QA", Experience = "1 year",
                    NumberOfPositions = 1, JobType = JobType.FULL_TIME, Status = JobStatus.OPEN,
                    Deadline = DateTime.UtcNow.AddDays(7)
                });
                db.Skills.Add(new Skill { SkillId = "angular", Name = "Angular" });
                await db.SaveChangesAsync();
            }
            factory = FavoriteHttpQaHost.Create(o => o.UseSqlServer(connectionString!, sql => sql.CommandTimeout(30)).AddInterceptors(gate, failSave))
                .WithWebHostBuilder(host => host.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ICvService>();
                    services.AddScoped<ICvService>(sp => new CvService(sp.GetRequiredService<AppDbContext>(),
                        new TestEnvironment(root), sp.GetRequiredService<RequestMutationSession>()));
                }));
            client = FavoriteHttpQaHost.Start(factory);
            client.Timeout = TimeSpan.FromSeconds(90);
        }
        catch { await DisposeAsync(); throw; }
    }

    private string Token(string id) => FavoriteHttpQaHost.Token(factory!, id);

    private async Task Change(string adminToken, string endpoint, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/admin/users/alice/" + endpoint)
        { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var response = await client!.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> Send(string token, HttpMethod method, string path, byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bytes is not null)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "qa-cv.pdf");
            request.Content = form;
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client!.SendAsync(request);
    }

    private async Task<string> Upload(string token)
    {
        using var response = await Send(token, HttpMethod.Post, Item, Original);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("cvId").GetString()!;
    }

    [CvMutationSqlServerTheory]
    [InlineData("upload", "unlock")]
    [InlineData("replace", "unlock")]
    [InlineData("delete", "unlock")]
    [InlineData("upload", "role")]
    [InlineData("upload", "password")]
    [InlineData("delete", "lock")]
    public async Task StaleMutation_DeniedWithoutFileOrRowChanges(string operation, string scenario)
    {
        var old = Token("alice");
        var admin = Token("admin");
        var id = operation == "upload" ? null : await Upload(old);
        (HttpMethod method, string path, byte[]? bytes, HttpStatusCode success) = operation switch
        {
            "upload" => (HttpMethod.Post, Item, Replacement, HttpStatusCode.Created),
            "replace" => (HttpMethod.Put, Item + "/" + id, Replacement, HttpStatusCode.OK),
            "delete" => (HttpMethod.Delete, Item + "/" + id, null, HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException("Unknown operation.")
        };
        gate.Arm();
        var pending = Send(old, method, path, bytes);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(pending.IsCompleted);
            if (scenario == "role") await Change(admin, "role", new { role = "RECRUITER", companyId = "co", expectedAuthVersion = 0 });
            else if (scenario == "password")
            {
                await using var db = MakeDb();
                var user = await db.Users.SingleAsync(u => u.UserId == "alice");
                user.PasswordHash = "qa-only-changed-hash";
                await db.SaveChangesAsync();
            }
            else
            {
                await Change(admin, "status", new { accountStatus = "LOCKED", expectedAuthVersion = 0 });
                if (scenario == "unlock") await Change(admin, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
            }
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (!pending.IsCompleted) await pending.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using (var response = await pending) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertUnchanged(id);
        if (scenario == "role") return;
        if (scenario == "lock") await Change(admin, "status", new { accountStatus = "ACTIVE", expectedAuthVersion = 1 });
        using var accepted = await Send(Token("alice"), method, path, bytes);
        Assert.Equal(success, accepted.StatusCode);
    }

    private async Task AssertUnchanged(string? id)
    {
        await using var verify = MakeDb();
        var rows = await verify.CandidateCvs.AsNoTracking().ToListAsync();
        var files = Directory.Exists(Folder) ? Directory.GetFiles(Folder) : Array.Empty<string>();
        if (id is null) { Assert.Empty(rows); Assert.Empty(files); return; }
        var cv = Assert.Single(rows);
        Assert.Equal(id, cv.CvId);
        Assert.Null(cv.DeletedAtUtc);
        Assert.Null(cv.ReplacedByCvId);
        Assert.Equal(Path.Combine(Folder, cv.StorageKey), Assert.Single(files));
        Assert.Equal(Original, await File.ReadAllBytesAsync(files[0]));
    }

    [ApplyLockSqlServerFact]
    public async Task ReplaceSaveFailure_RollsBackAndRemovesNewFile()
    {
        var token = Token("alice");
        var id = await Upload(token);
        failSave.Arm();
        using (var failed = await Send(token, HttpMethod.Put, Item + "/" + id, Replacement))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.True(failSave.Fired);
        await AssertUnchanged(id);
        using var retry = await Send(token, HttpMethod.Put, Item + "/" + id, Replacement);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    private sealed class FailCvSave : SaveChangesInterceptor
    {
        private int armed;
        public bool Fired { get; private set; }
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<CandidateCv>().Any(e => e.State == EntityState.Added)
                && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Fired = true;
                Assert.NotNull(eventData.Context.Database.CurrentTransaction);
                throw new DbUpdateException("QA injected CV save failure.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public TestEnvironment(string path) { ContentRootPath = path; WebRootPath = Path.Combine(path, "wwwroot"); }
        public string ApplicationName { get; set; } = "Recruitment.Api";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class BeforeUserLockGate : DbCommandInterceptor
    {
        private int armed;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Users] WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Assert.NotNull(command.Transaction);
                Entered.TrySetResult(true);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
            return result;
        }
    }

    public async Task DisposeAsync()
    {
        gate.Release.TrySetResult(true);
        client?.Dispose();
        if (factory is not null) await factory.DisposeAsync();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        if (connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(connectionString);
        var name = builder.InitialCatalog;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing non-QA cleanup.");
        builder.InitialCatalog = "master";
        builder.Pooling = false;
        builder.Enlist = false;
        await using var conn = new SqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandTimeout = 90;
        command.CommandText = $"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
        connectionString = null;
    }
}