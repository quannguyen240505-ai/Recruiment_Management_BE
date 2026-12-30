using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class AdminCompaniesSqlServerHttpTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_CompanyHttpQA_";
    private const string CompanyRoute = "/api/admin/companies/company-qa";
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(45);
    private readonly WriteProbe _write = new();
    private readonly UserLockProbe _lookup = new();
    private string? _connectionString;
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        var builder = new SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA"));
        var host = builder.DataSource.Split('\\', ',')[0];
        if (!new[] { ".", "(local)", "(localdb)", "localhost", "127.0.0.1", Environment.MachineName }
                .Contains(host, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only local SQL Server QA is allowed.");

        builder.InitialCatalog = Prefix + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Testing");
            web.UseSetting("Jwt:Key", "SCRUM-228-sql-http-qa-test-key-2026");
            web.UseSetting("Jwt:Issuer", "RecruitmentApi");
            web.UseSetting("Jwt:Audience", "RecruitmentClient");
            web.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options
                    .UseSqlServer(_connectionString, sql => sql.CommandTimeout(120))
                    .AddInterceptors(_write, _lookup));
                services.Remove(services.Single(service => service.ImplementationType == typeof(PasswordResetDeliveryWorker)));
            });
        });

        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        _client.Timeout = TimeSpan.FromSeconds(180);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var actual = new SqlConnectionStringBuilder(db.Database.GetDbConnection().ConnectionString);
        if (!db.Database.IsSqlServer() || actual.InitialCatalog != builder.InitialCatalog ||
            !actual.DataSource.Equals(builder.DataSource, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected QA database configuration.");

        await db.Database.MigrateAsync();
        db.Companies.Add(new Company
        {
            CompanyId = "company-qa", Name = "Original", Website = "https://old.example",
            Address = "Old address", Description = "Old description"
        });
        db.Users.Add(new User
        {
            UserId = "admin", Username = "admin", FullName = "QA Admin",
            Email = "admin@example.test", RoleId = "ADMIN",
            AccountStatus = AccountStatus.ACTIVE, CreatedAtUtc = DateTime.UtcNow
        });
        db.Users.Add(new User
        {
            UserId = "admin-other", Username = "admin-other", FullName = "Other QA Admin",
            Email = "admin-other@example.test", RoleId = "ADMIN",
            AccountStatus = AccountStatus.ACTIVE, CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, sql => sql.CommandTimeout(120)).Options);

    private async Task<HttpResponseMessage> SendAsync(string actor, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == actor);
            var token = scope.ServiceProvider.GetRequiredService<JwtTokenService>().CreateToken(user).AccessToken;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await _client!.SendAsync(request);
    }

    private static object UpdateBody(bool last) => last
        ? new { name = "Save last", website = "https://old.example", address = "Old address", description = "Old description" }
        : new { name = "Save first", website = "https://first.example", address = "First address", description = "First description" };

    private async Task<(string Name, string? Website, string? Address, string? Description)> ReadCompanyAsync()
    {
        await using var db = MakeDb();
        var row = await db.Companies.AsNoTracking().SingleAsync(c => c.CompanyId == "company-qa");
        return (row.Name, row.Website, row.Address, row.Description);
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentCompanyPutsSerializeAndLastCommitReplacesAllFields()
    {
        _write.Arm();
        var first = SendAsync("admin", HttpMethod.Put, CompanyRoute, UpdateBody(false));
        Task<HttpResponseMessage>? last = null;
        try
        {
            await _write.Reached.Task.WaitAsync(GateTimeout);
            _lookup.Arm(pause: false);
            last = SendAsync("admin", HttpMethod.Put, CompanyRoute, UpdateBody(true));
            await _lookup.Reached.Task.WaitAsync(GateTimeout);
        }
        finally
        {
            _write.Release.TrySetResult();
        }

        using var firstResponse = await first;
        Assert.NotNull(last);
        using var lastResponse = await last!;
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, lastResponse.StatusCode);
        Assert.Equal(("Save last", "https://old.example", "Old address", "Old description"),
            await ReadCompanyAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task DifferentAdminsLastSaveReplacesFieldsEvenWhenOriginalValuesMatched()
    {
        _write.Arm(beforeSave: true);
        var last = SendAsync("admin", HttpMethod.Put, CompanyRoute, UpdateBody(true));
        try
        {
            await _write.Reached.Task.WaitAsync(GateTimeout);
            using var first = await SendAsync("admin-other", HttpMethod.Put, CompanyRoute, UpdateBody(false));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }
        finally
        {
            _write.Release.TrySetResult();
        }

        using var response = await last;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("Save last", "https://old.example", "Old address", "Old description"),
            await ReadCompanyAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task CompanyPutRevalidatesJwtAfterAuthenticationBeforeMutation()
    {
        var before = await ReadCompanyAsync();
        _lookup.Arm(pause: true);
        var pending = SendAsync("admin", HttpMethod.Put, CompanyRoute, UpdateBody(false));
        try
        {
            await _lookup.Reached.Task.WaitAsync(GateTimeout);
            await using var db = MakeDb();
            var updated = await db.Users.Where(u => u.UserId == "admin")
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.AuthVersion, u => u.AuthVersion + 1));
            Assert.Equal(1, updated);
        }
        finally
        {
            _lookup.Release.TrySetResult();
        }

        using var response = await pending;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await ReadCompanyAsync());
    }

    public async Task DisposeAsync()
    {
        _write.Release.TrySetResult();
        _lookup.Release.TrySetResult();
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        if (_connectionString is null) return;
        var builder = new SqlConnectionStringBuilder(_connectionString);
        if (!builder.InitialCatalog.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(builder.InitialCatalog[Prefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing to delete a non-QA database.");
        await using var db = MakeDb();
        await db.Database.EnsureDeletedAsync();
    }

    private sealed class WriteProbe : SaveChangesInterceptor
    {
        private int _armed;
        private bool _beforeSave;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(bool beforeSave = false)
        {
            _beforeSave = beforeSave;
            Interlocked.Exchange(ref _armed, 1);
        }

        private async Task PauseAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            Reached.TrySetResult();
            await Release.Task.WaitAsync(GateTimeout, ct);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_beforeSave) await PauseAsync(cancellationToken);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (!_beforeSave) await PauseAsync(cancellationToken);
            return result;
        }
    }

    private sealed class UserLockProbe : DbCommandInterceptor
    {
        private int _armed;
        private bool _pause;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(bool pause)
        {
            _pause = pause;
            Interlocked.Exchange(ref _armed, 1);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Users]", StringComparison.Ordinal) &&
                command.CommandText.Contains("UPDLOCK", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _armed, 0) != 0)
            {
                Reached.TrySetResult();
                if (_pause) await Release.Task.WaitAsync(GateTimeout, cancellationToken);
            }
            return result;
        }
    }
}
