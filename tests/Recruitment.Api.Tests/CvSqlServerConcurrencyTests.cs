using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Cvs;

namespace Recruitment.Api.Tests;

public sealed class CvSqlServerFactAttribute : FactAttribute
{
    public CvSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")))
            Skip = "Set RECRUITMENT_SQLSERVER_QA to run isolated SQL Server tests.";
    }
}

[CollectionDefinition("CV SQL Server isolated QA", DisableParallelization = true)]
public sealed class CvSqlServerIsolatedQaCollection { }

[Collection("CV SQL Server isolated QA")]
public sealed class CvSqlServerConcurrencyTests : IAsyncLifetime
{
    private string? _connectionString;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recruitment-cv-qa", Guid.NewGuid().ToString("N"));
    private string _cvId = null!;
    private string _originalPath = null!;
    private const string Candidate = "candidate-a";

    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString!, o => o.CommandTimeout(30))
            .AddInterceptors(interceptors).Options);

    private CvService MakeService(AppDbContext db) => new(db, new QaEnvironment(_root));

    public async Task InitializeAsync()
    {
        var builder = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA")!);
        builder.InitialCatalog = "Recruitment_CvQA_" + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        // Allow local SQL Server more time to establish a fresh QA connection.
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        Directory.CreateDirectory(_root);
        try
        {
            await using var db = MakeDb();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new User { UserId = Candidate, Username = Candidate, Email = "qa@example.test",
                FullName = "QA Candidate", RoleId = "CANDIDATE", AccountStatus = AccountStatus.ACTIVE });
            await db.SaveChangesAsync();
            var service = MakeService(db);
            var original = await service.UploadAsync(Candidate, Pdf("original.pdf"));
            _cvId = original.CvId;
            _originalPath = (await service.GetDownloadAsync(Candidate, _cvId))!.Path;
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
                if (_connectionString is null) return;
                var builder = new SqlConnectionStringBuilder(_connectionString);
                var name = builder.InitialCatalog;
                const string prefix = "Recruitment_CvQA_";
                if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name[prefix.Length..], "N", out _))
                    throw new InvalidOperationException("Refusing to delete a non-QA database.");

                // Only this test's unique database is eligible for cleanup.
                // All test DbContexts have been disposed before xUnit calls this method.
                builder.InitialCatalog = "master";
                builder.AttachDBFilename = string.Empty;
                builder.Pooling = false;
                builder.Enlist = false;
                builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
                await using var connection = new SqlConnection(builder.ConnectionString);
                try
                {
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
                catch (SqlException ex)
                {
                    // Never silently ignore failed cleanup or sweep other databases.
                    throw new InvalidOperationException($"QA cleanup failed for {name}; SQL error {ex.Number}.", ex);
                }
        }
        finally
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    // Pause the stale operation AFTER it has read and modified the original CV,
    // but BEFORE EF sends its SaveChanges commands. The other context commits first.
    private sealed class PauseSave : SaveChangesInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private async Task AssertVersionState(string? winnerId)
    {
        await using var db = MakeDb();
        var rows = await db.CandidateCvs.AsNoTracking().ToListAsync();
        var original = Assert.Single(rows.Where(c => c.CvId == _cvId));
        Assert.NotNull(original.DeletedAtUtc);
        Assert.Equal(winnerId, original.ReplacedByCvId);
        Assert.True(File.Exists(_originalPath));
        if (winnerId is null)
        {
            Assert.Single(rows);
            Assert.Empty(rows.Where(c => c.DeletedAtUtc == null));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_originalPath)!));
        }
        else
        {
            Assert.Equal(2, rows.Count);
            var active = Assert.Single(rows.Where(c => c.DeletedAtUtc == null));
            Assert.Equal(winnerId, active.CvId);
            var download = await MakeService(db).GetDownloadAsync(Candidate, winnerId);
            Assert.NotNull(download);
            Assert.True(File.Exists(download!.Path));
            Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(_originalPath)!).Length);
        }
    }

    [CvSqlServerFact]
    public async Task ConcurrentReplace_OneVersionWins_OrphanFileIsRemoved()
    {
        var pause = new PauseSave();
        await using var staleDb = MakeDb(pause);
        await using var winnerDb = MakeDb();
        var staleService = MakeService(staleDb);
        var stale = staleService.ReplaceAsync(Candidate, _cvId, Pdf("loser.pdf"));
        string? winnerId = null;
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var winner = await MakeService(winnerDb).ReplaceAsync(Candidate, _cvId, Pdf("winner.pdf"));
            Assert.NotNull(winner);
            winnerId = winner!.CvId;
        }
        finally { pause.Release.TrySetResult(true); }
        await Assert.ThrowsAsync<CvConflictException>(async () => { await stale; });
        await AssertVersionState(winnerId);
        Assert.Null(await staleService.ReplaceAsync(Candidate, _cvId, Pdf("late.pdf")));
    }

    [CvSqlServerFact]
    public async Task DeleteWins_ConcurrentReplaceConflicts_OriginalFileIsKept()
    {
        var pause = new PauseSave();
        await using var staleDb = MakeDb(pause);
        await using var winnerDb = MakeDb();
        var stale = MakeService(staleDb).ReplaceAsync(Candidate, _cvId, Pdf("loser.pdf"));
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(await MakeService(winnerDb).DeleteAsync(Candidate, _cvId));
        }
        finally { pause.Release.TrySetResult(true); }
        await Assert.ThrowsAsync<CvConflictException>(async () => { await stale; });
        await AssertVersionState(null);
    }

    [CvSqlServerFact]
    public async Task ReplaceWins_ConcurrentDeleteConflicts_NewVersionIsKept()
    {
        var pause = new PauseSave();
        await using var staleDb = MakeDb(pause);
        await using var winnerDb = MakeDb();
        var stale = MakeService(staleDb).DeleteAsync(Candidate, _cvId);
        string? winnerId = null;
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var winner = await MakeService(winnerDb).ReplaceAsync(Candidate, _cvId, Pdf("winner.pdf"));
            Assert.NotNull(winner);
            winnerId = winner!.CvId;
        }
        finally { pause.Release.TrySetResult(true); }
        await Assert.ThrowsAsync<CvConflictException>(async () => { await stale; });
        await AssertVersionState(winnerId);
    }

    private static IFormFile Pdf(string name)
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name)
        { Headers = new HeaderDictionary(), ContentType = "application/pdf" };
    }

    private sealed class QaEnvironment : IWebHostEnvironment
    {
        public QaEnvironment(string root) { ContentRootPath = root; WebRootPath = Path.Combine(root, "wwwroot"); }
        public string ApplicationName { get; set; } = "Recruitment.Api";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}