using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Notifications;

namespace Recruitment.Api.Tests;

[CollectionDefinition("Notification SQL Server QA", DisableParallelization = true)]
public sealed class NotificationSqlServerCollection { }

[Collection("Notification SQL Server QA")]
public sealed class NotificationDeliverySqlServerTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_NotificationQA_";
    private string? connectionString;
    private readonly NotificationTestClock clock = new();
    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString!, o => o.CommandTimeout(30))
            .AddInterceptors(interceptors).Options);
    public async Task InitializeAsync()
    {
        var input = Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA");
        if (string.IsNullOrWhiteSpace(input)) return;
        var builder = new SqlConnectionStringBuilder(input);
        var server = builder.DataSource;
        if (server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase) || server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) server = server[4..];
        if (!server.Equals(@"(localdb)\RecruitlySCRUM219", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@"localhost\SQLEXPRESS", StringComparison.OrdinalIgnoreCase) &&
            !server.Equals(@".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Notification SQL QA requires local SQLEXPRESS or RecruitlySCRUM219 LocalDB.");
        builder.InitialCatalog = Prefix + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        connectionString = builder.ConnectionString;
        try
        {
            await using var db = MakeDb();
            await db.Database.EnsureCreatedAsync();
            var app = await NotificationDeliveryFixture.SeedAsync(db, clock.Now.UtcDateTime);
            new NotificationEventWriter(db).EnqueueApplicationSubmitted(app, "Developer");
            await db.SaveChangesAsync();
        }
        catch { await DisposeAsync(); throw; }
    }
    [ApplyLockSqlServerFact]
    public async Task ConcurrentWorkers_ClaimSameEvent_OnlyOneCommits()
    {
        var gate = new ClaimGate();
        await using var first = MakeDb(gate);
        await using var second = MakeDb(gate);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var a = NotificationDeliveryFixture.Service(first, clock).DeliverPendingAsync(cts.Token);
        var b = NotificationDeliveryFixture.Service(second, clock).DeliverPendingAsync(cts.Token);
        var both = Task.WhenAll(a, b);
        try
        {
            await gate.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            gate.Release.TrySetResult(true);
            var counts = await both.WaitAsync(cts.Token);
            Assert.Equal(1, counts.Sum());
        }
        finally { gate.Release.TrySetResult(true); await both; }
        await using var verify = MakeDb();
        Assert.Single(await verify.Notifications.AsNoTracking().ToListAsync());
        var row = await verify.NotificationEvents.AsNoTracking().SingleAsync();
        Assert.Equal(1, row.AttemptCount);
        Assert.NotNull(row.DeliveredAtUtc);
        Assert.Null(row.LastErrorCode);
        Assert.Single(await verify.Applications.AsNoTracking().ToListAsync());
    }
    private sealed class ClaimGate : DbCommandInterceptor
    {
        private int arrivals;
        public TaskCompletionSource<bool> BothEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("NotificationEvents", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("AttemptCount", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref arrivals) == 2) BothEntered.TrySetResult(true);
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
    public async Task DisposeAsync()
    {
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
