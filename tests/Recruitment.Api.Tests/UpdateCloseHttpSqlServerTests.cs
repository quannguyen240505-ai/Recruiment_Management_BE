using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Data.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Recruitment.Api.Controllers;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Jobs;
using Xunit;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class UpdateCloseHttpSqlServerTests : IAsyncLifetime
{
    private string? _connectionString;
    private WebApplicationFactory<FavoriteJobsController>? _factory;
    private HttpClient? _client;
    private string _recruiterToken = null!;
    private Application _original = null!;
    private readonly SaveGate _gate = new();
    private readonly CommandProbe _probe = new();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, o => o.CommandTimeout(30)).Options);

    public async Task InitializeAsync()
    {
        var b = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")!);
        b.InitialCatalog = "Recruitment_UpdateCloseQA_" + Guid.NewGuid().ToString("N");
        b.AttachDBFilename = string.Empty;
        b.Pooling = false;
        b.ConnectTimeout = Math.Max(b.ConnectTimeout, 60);
        _connectionString = b.ConnectionString;
        try
        {
            await using (var db = MakeDb())
            {
                await db.Database.EnsureCreatedAsync();
                db.Companies.Add(new Company { CompanyId = "co", Name = "QA Company" });
                db.Categories.AddRange(new Category { CategoryId = "cat", Name = "Software" },
                    new Category { CategoryId = "cat2", Name = "Design" });
                db.Skills.AddRange(new Skill { SkillId = "s1", Name = "C#" }, new Skill { SkillId = "s2", Name = "SQL" });
                db.Users.AddRange(NewUser("candidate-a", "CANDIDATE"), NewUser("recruiter", "RECRUITER"));
                db.Jobs.Add(new Job
                {
                    JobId = "job-open", Title = "Original Job", Description = "description",
                    Requirements = "requirements", Location = "Quy Nhon", Experience = "1 year",
                    NumberOfPositions = 2, JobType = JobType.FULL_TIME,
                    Deadline = DateTime.UtcNow.Date.AddDays(5), Status = JobStatus.OPEN,
                    CategoryId = "cat", RecruiterId = "recruiter", CompanyId = "co"
                });
                db.CandidateCvs.Add(new CandidateCv { CvId = "cv-a", UserId = "candidate-a",
                    OriginalFileName = "cv-a.pdf", StorageKey = Guid.NewGuid().ToString("N") + ".pdf",
                    ContentType = "application/pdf", FileSizeBytes = 100 });
                await db.SaveChangesAsync();
                db.JobSkills.Add(new JobSkill { JobId = "job-open", SkillId = "s1" });
                await db.SaveChangesAsync();
            }
            _factory = FavoriteHttpQaHost.Create(o => o.UseSqlServer(_connectionString!, x => x.CommandTimeout(30))
                .AddInterceptors(_gate, _probe));
            _client = FavoriteHttpQaHost.Start(_factory);
            _client.Timeout = TimeSpan.FromSeconds(60);
            using (var scope = _factory.Services.CreateScope())
            {
                var actual = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.True(actual.Database.IsSqlServer());
                Assert.Equal(b.InitialCatalog, actual.Database.GetDbConnection().Database);
            }
            _recruiterToken = FavoriteHttpQaHost.Token(_factory, "recruiter");
            var candidateToken = FavoriteHttpQaHost.Token(_factory, "candidate-a");
            using var apply = await Send(HttpMethod.Post, "/api/applications", candidateToken,
                new { jobId = "job-open", cvId = "cv-a" });
            Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
            await using var verify = MakeDb();
            _original = await verify.Applications.AsNoTracking().SingleAsync();
            Assert.Equal("cv-a", _original.CvId);
        }
        catch { await DisposeAsync(); throw; }
    }

    private static User NewUser(string id, string role) => new()
    {
        UserId = id, Username = id, RoleId = role, Email = id + "@example.test", FullName = id,
        CompanyId = role == "RECRUITER" ? "co" : null, AccountStatus = AccountStatus.ACTIVE
    };

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client!.SendAsync(request);
    }

    private Task<HttpResponseMessage> Update() => Send(HttpMethod.Put, "/api/recruiter/jobs/job-open", _recruiterToken,
        new { title = "Updated Job", description = "Updated description", requirements = "C# and SQL",
            location = "Da Nang", jobType = "PART_TIME", experience = "3 years", numberOfPositions = 3,
            salaryMin = 1500m, salaryMax = 3000m, deadline = DateTime.UtcNow.Date.AddDays(45),
            categoryId = "cat2", skillIds = new[] { "s2" } });

    private Task<HttpResponseMessage> Close() => Send(HttpMethod.Patch, "/api/recruiter/jobs/job-open/close", _recruiterToken);

    private async Task AssertPersisted(bool updated)
    {
        await using var db = MakeDb();
        var job = await db.Jobs.AsNoTracking().Include(j => j.JobSkills).SingleAsync();
        Assert.Equal(JobStatus.CLOSED, job.Status);
        Assert.Equal(updated ? "Updated Job" : "Original Job", job.Title);
        Assert.Equal(updated ? "Updated description" : "description", job.Description);
        Assert.Equal(updated ? "cat2" : "cat", job.CategoryId);
        Assert.Equal(updated ? JobType.PART_TIME : JobType.FULL_TIME, job.JobType);
        Assert.Equal(updated ? 3 : 2, job.NumberOfPositions);
        Assert.Equal("recruiter", job.RecruiterId);
        Assert.Equal("co", job.CompanyId);
        Assert.Equal(updated ? "s2" : "s1", Assert.Single(job.JobSkills).SkillId);
        var a = await db.Applications.AsNoTracking().SingleAsync();
        Assert.Equal((_original.ApplicationId, _original.CandidateId, _original.JobId, _original.CvId,
            _original.LegacyCvId, _original.CoverLetter, _original.Status, _original.AppliedAtUtc),
            (a.ApplicationId, a.CandidateId, a.JobId, a.CvId, a.LegacyCvId, a.CoverLetter, a.Status, a.AppliedAtUtc));
        Assert.Equal("candidate-a", await db.CandidateCvs.Where(c => c.CvId == "cv-a").Select(c => c.UserId).SingleAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task UpdateFirst_CloseWaits_BothSucceed_PreservesApplicationAndSkills()
    {
        _gate.Armed = true;
        var update = Update();
        Task<HttpResponseMessage>? close = null;
        HttpStatusCode updateStatus = default, closeStatus = default;
        try
        {
            await _gate.Entered.Task.WaitAsync(Wait);
            _probe.Marker = "[Users] WITH (UPDLOCK, HOLDLOCK)";
            close = Close();
            await _probe.Entered.Task.WaitAsync(Wait);
            Assert.NotSame(close, await Task.WhenAny(close, Task.Delay(750)));
        }
        finally
        {
            _gate.Release.TrySetResult(true);
            // Drain the requests even when an assertion fails.
            if (close is not null)
            {
                var responses = await Task.WhenAll(update, close);
                using var u = responses[0]; using var c = responses[1];
                updateStatus = u.StatusCode;
                closeStatus = c.StatusCode;
            }
            else { using var u = await update; }
        }
        Assert.Equal(HttpStatusCode.OK, updateStatus);
        Assert.Equal(HttpStatusCode.OK, closeStatus);
        await AssertPersisted(true);
    }

    [ApplyLockSqlServerFact]
    public async Task CloseFirst_UpdateWaits_ThenReturns409_NoPartialChange()
    {
        await using var closeDb = MakeDb();
        await using var tx = await closeDb.Database.BeginTransactionAsync();
        var closed = await new CloseJobService(closeDb).CloseJobAsync("recruiter", "job-open");
        Assert.NotNull(closed);
        Assert.Equal("CLOSED", closed.Status);
        Assert.False(closed.AlreadyClosed);
        _probe.Marker = "[Users] WITH (UPDLOCK, HOLDLOCK)";
        var update = Update();
        HttpStatusCode updateStatus = default;
        try
        {
            await _probe.Entered.Task.WaitAsync(Wait);
            Assert.NotSame(update, await Task.WhenAny(update, Task.Delay(750)));
        }
        finally
        {
            await tx.CommitAsync();
            using var u = await update;
            updateStatus = u.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Conflict, updateStatus);
        await AssertPersisted(false);
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentUpdateAndCloseHttp_OnlyConsistentOutcomePersists()
    {
        var responses = await Task.WhenAll(Update(), Close());
        using var update = responses[0]; using var close = responses[1];
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        Assert.Contains(update.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        await AssertPersisted(update.StatusCode == HttpStatusCode.OK);
        using var late = await Update();
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        await AssertPersisted(update.StatusCode == HttpStatusCode.OK);
    }

    private sealed class SaveGate : SaveChangesInterceptor
    {
        public volatile bool Armed;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Armed && data.Context!.ChangeTracker.Entries<Job>().Any(e => e.State == EntityState.Modified))
            {
                Entered.TrySetResult(true);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
            }
            return result;
        }
    }

    private sealed class CommandProbe : DbCommandInterceptor
    {
        public volatile string? Marker;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private void Observe(DbCommand command)
        {
            var marker = Marker;
            if (marker is not null && command.CommandText.Contains(marker, StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("[Users]", StringComparison.OrdinalIgnoreCase))
                Entered.TrySetResult(true);
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        { Observe(command); return ValueTask.FromResult(result); }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        { Observe(command); return ValueTask.FromResult(result); }
    }

    public async Task DisposeAsync()
    {
        _gate.Release.TrySetResult(true);
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        _client = null; _factory = null;
        if (_connectionString is null) return;
        var b = new SqlConnectionStringBuilder(_connectionString);
        var name = b.InitialCatalog;
        const string prefix = "Recruitment_UpdateCloseQA_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");
        b.InitialCatalog = "master"; b.AttachDBFilename = string.Empty; b.Pooling = false; b.Enlist = false;
        await using var connection = new SqlConnection(b.ConnectionString);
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
}
