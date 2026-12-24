using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Admin;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class AdminUserRoleSqlServerTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_AdminRoleQA_";
    private string? connectionString;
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
            throw new InvalidOperationException("Local SQLEXPRESS or RecruitlySCRUM219 LocalDB only.");
        builder.InitialCatalog = Prefix + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        connectionString = builder.ConnectionString;
        try
        {
            await using var db = MakeDb();
            await db.Database.EnsureCreatedAsync();
            db.Companies.Add(new Company { CompanyId = "co", Name = "QA" });
            db.Users.AddRange(AdminUserStatusHttpTests.NewUser("admin", "ADMIN"),
                AdminUserStatusHttpTests.NewUser("admin2", "ADMIN"), AdminUserStatusHttpTests.NewUser("alice", "CANDIDATE"));
            await db.SaveChangesAsync();
        }
        catch { await DisposeAsync(); throw; }
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentLockAndRoleChange_ExactlyOneSucceeds()
    {
        var gate = new SaveGate();
        await using var a = MakeDb(gate);
        await using var b = MakeDb(gate);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        async Task<bool> Mutate(AppDbContext db, string actor, bool role)
        {
            try
            {
                var service = new AdminUserService(db, TimeProvider.System);
                if (role) await service.ChangeRoleAsync(actor, "alice", new("RECRUITER", "co", 0), cts.Token);
                else await service.ChangeStatusAsync(actor, "alice", new("LOCKED", 0), cts.Token);
                return true;
            }
            catch (AdminUserConflictException) { return false; }
        }
        var both = Task.WhenAll(Mutate(a, "admin", false), Mutate(b, "admin2", true));
        try
        {
            await gate.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            gate.Release.TrySetResult(true);
            var outcomes = await both.WaitAsync(cts.Token);
            Assert.Single(outcomes.Where(x => x));
            Assert.Single(outcomes.Where(x => !x));
        }
        finally { gate.Release.TrySetResult(true); await both; }
        await using var verify = MakeDb();
        var row = await verify.Users.AsNoTracking().SingleAsync(u => u.UserId == "alice");
        if (row.AccountStatus == AccountStatus.LOCKED)
        {
            Assert.Equal("CANDIDATE", row.RoleId);
            Assert.Null(row.CompanyId);
        }
        else
        {
            Assert.Equal(AccountStatus.ACTIVE, row.AccountStatus);
            Assert.Equal("RECRUITER", row.RoleId);
            Assert.Equal("co", row.CompanyId);
        }
        Assert.Equal(1L, row.AuthVersion);
    }

    private sealed class SaveGate : SaveChangesInterceptor
    {

        public TaskCompletionSource<bool> FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FirstEntered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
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
