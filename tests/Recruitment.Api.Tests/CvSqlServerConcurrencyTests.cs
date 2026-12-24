using System.Text;
using System.Data.Common;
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

    // Pause the first mutation while it owns the User lock, before SaveChanges SQL.
    // The second mutation must wait for commit before reading the active CV.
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

    private sealed class UserLockProbe : DbCommandInterceptor
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result,
            CancellationToken ct = default)
        {
            if (command.CommandText.Contains("[Users] WITH (UPDLOCK, HOLDLOCK)", StringComparison.OrdinalIgnoreCase))
                Entered.TrySetResult(true);
            return ValueTask.FromResult(result);
        }
    }

    private async Task<(TFirst First, TSecond Second)> RunSerialized<TFirst, TSecond>(
        Func<CvService, Task<TFirst>> firstOperation, Func<CvService, Task<TSecond>> secondOperation)
    {
        var gate = new PauseSave();
        var probe = new UserLockProbe();
        await using var firstDb = MakeDb(gate);
        await using var secondDb = MakeDb(probe);
        var first = firstOperation(MakeService(firstDb));
        Task<TSecond>? second = null;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(first.IsCompleted);
            second = secondOperation(MakeService(secondDb));
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            // Observe an actual User-lock command attempt, not merely a started task.
            Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(500)));
        }
        finally
        {
            gate.Release.TrySetResult(true);
            if (second is not null) await Task.WhenAll(first, second);
            else await first;
        }
        return (await first, await second!);
    }

    [CvSqlServerFact]
    public async Task ConcurrentReplace_FirstCommits_SecondReturnsNull_OnlyTwoFiles()
    {
        var originalBytes = await File.ReadAllBytesAsync(_originalPath);
        var (first, second) = await RunSerialized(
            service => service.ReplaceAsync(Candidate, _cvId, Pdf("winner.pdf")),
            service => service.ReplaceAsync(Candidate, _cvId, Pdf("loser.pdf")));
        Assert.NotNull(first);
        Assert.Null(second);
        await AssertVersionState(first!.CvId);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(_originalPath));
        await using var verify = MakeDb();
        var winner = await verify.CandidateCvs.AsNoTracking().SingleAsync(c => c.CvId == first.CvId);
        Assert.Equal("winner.pdf", winner.OriginalFileName);
        Assert.Null(await MakeService(verify).ReplaceAsync(Candidate, _cvId, Pdf("late.pdf")));
        await AssertVersionState(first.CvId);
    }

    [CvSqlServerFact]
    public async Task DeleteFirst_ConcurrentReplaceWaits_ThenReturnsNull_OriginalFileIsKept()
    {
        var originalBytes = await File.ReadAllBytesAsync(_originalPath);
        var (first, second) = await RunSerialized(
            service => service.DeleteAsync(Candidate, _cvId),
            service => service.ReplaceAsync(Candidate, _cvId, Pdf("loser.pdf")));
        Assert.True(first);
        Assert.Null(second);
        await AssertVersionState(null);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(_originalPath));
    }

    [CvSqlServerFact]
    public async Task ReplaceFirst_ConcurrentDeleteWaits_ThenReturnsFalse_NewVersionIsKept()
    {
        var originalBytes = await File.ReadAllBytesAsync(_originalPath);
        var (first, second) = await RunSerialized(
            service => service.ReplaceAsync(Candidate, _cvId, Pdf("winner.pdf")),
            service => service.DeleteAsync(Candidate, _cvId));
        Assert.NotNull(first);
        Assert.False(second);
        await AssertVersionState(first!.CvId);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(_originalPath));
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