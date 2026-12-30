using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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
public sealed class InterviewScheduleSqlServerHttpTests : IAsyncLifetime
{
    private const string Prefix = "Recruitment_InterviewHttpQA_";
    private const string AppRoute = "/api/recruiter/jobs/job-qa/applications/" + InterviewTestData.ApplicationId;
    private const string CreateRoute = AppRoute + "/interview";
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(45);
    private readonly InterviewTestClock _clock = new(InterviewTestData.Scheduled.AddMinutes(-10));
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
            web.UseSetting("Jwt:Key", "SCRUM-219-sql-http-qa-test-key-2026");
            web.UseSetting("Jwt:Issuer", "RecruitmentApi");
            web.UseSetting("Jwt:Audience", "RecruitmentClient");
            web.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options
                    .UseSqlServer(_connectionString, sql => sql.CommandTimeout(120))
                    .AddInterceptors(_write, _lookup));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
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
        await InterviewTestData.SeedApplicationAsync(db);
        var app = await db.Applications.SingleAsync();
        app.Status = ApplicationStatus.SHORTLISTED;
        await db.SaveChangesAsync();
    }

    private AppDbContext MakeDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString!, sql => sql.CommandTimeout(120)).Options);

    private static object CreateBody() => new
    {
        scheduledAtUtc = InterviewTestData.Scheduled.ToString("O"),
        mode = "ONLINE", meetingLink = "https://meet.example.test/qa", expectedApplicationVersion = 0
    };

    private static object ScheduleBody(long version, int hours) => new
    {
        scheduledAtUtc = InterviewTestData.Scheduled.AddHours(hours).ToString("O"),
        mode = "OFFLINE", meetingLink = (string?)null, location = $"QA Room {hours}",
        expectedVersion = version
    };

    private static string ScheduleRoute(string id) => "/api/recruiter/interviews/" + id + "/schedule";
    private static string ConfirmRoute(string id) => "/api/candidate/interviews/" + id + "/confirm";
    private static string ResultRoute(string id) => "/api/recruiter/interviews/" + id + "/result";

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

    private async Task<string> CreateAsync()
    {
        using var response = await SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = json.GetProperty("interviewId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(id));
        return id;
    }

    private async Task ConfirmAsync(string id)
    {
        using var response = await SendAsync("candidate", HttpMethod.Patch, ConfirmRoute(id),
            new { expectedScheduleVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Start the second real HTTP request while the first transaction has
    // saved its changes but has not committed. Observe the second user lock.
    private async Task RaceAsync(Func<Task<HttpResponseMessage>> first,
        Func<Task<HttpResponseMessage>> second, HttpStatusCode expectedFirst, bool checkStaleCode = true)
    {
        _write.Arm(fail: false);
        var a = first();
        Task<HttpResponseMessage>? b = null;
        try
        {
            await _write.Reached.Task.WaitAsync(GateTimeout);
            _lookup.Arm(pause: false);
            b = second();
            await _lookup.Reached.Task.WaitAsync(GateTimeout);
        }
        finally
        {
            _write.Release.TrySetResult();
        }

        using var firstResponse = await a;
        Assert.NotNull(b);
        using var secondResponse = await b!;
        Assert.Equal(expectedFirst, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
        if (checkStaleCode)
        {
            var problem = await secondResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("STALE_VERSION", problem.GetProperty("code").GetString());
        }
    }

    private async Task AssertCreatedAsync()
    {
        await using var db = MakeDb();
        var app = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.INTERVIEW, app.Status);
        Assert.Equal(1L, app.StatusVersion);
        var row = await db.Interviews.SingleAsync();
        Assert.Equal((1L, 1L), (row.ScheduleVersion, row.Version));
        Assert.Equal(InterviewConfirmationStatus.PENDING, row.ConfirmationStatus);
        Assert.Single(await db.ApplicationStatusHistories.ToListAsync());
        var events = await db.NotificationEvents.ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Single(events.Where(e => e.Type == NotificationType.APPLICATION_STATUS_CHANGED));
        Assert.Equal(row.InterviewId,
            Assert.Single(events.Where(e => e.Type == NotificationType.INTERVIEW_SCHEDULED)).InterviewId);
        Assert.All(events, e => Assert.Equal("candidate", e.RecipientUserId));
    }

    private async Task AssertRescheduledAsync(long version)
    {
        await using var db = MakeDb();
        var app = await db.Applications.SingleAsync();
        Assert.Equal(ApplicationStatus.INTERVIEW, app.Status);
        Assert.Equal(1L, app.StatusVersion);
        var row = await db.Interviews.SingleAsync();
        Assert.Equal((2L, version), (row.ScheduleVersion, row.Version));
        Assert.Equal(InterviewConfirmationStatus.PENDING, row.ConfirmationStatus);
        Assert.Null(row.ConfirmedAtUtc);
        Assert.Equal(InterviewMode.OFFLINE, row.Mode);
        Assert.Null(row.MeetingLink);
        Assert.Equal("QA Room 1", row.Location);
        Assert.Equal(InterviewTestData.Scheduled.AddHours(1).UtcDateTime, row.ScheduledAtUtc);
        Assert.Single(await db.ApplicationStatusHistories.ToListAsync());
        var events = await db.NotificationEvents.ToListAsync();
        Assert.Equal(3, events.Count);
        Assert.Single(events.Where(e => e.Type == NotificationType.APPLICATION_STATUS_CHANGED));
        Assert.Single(events.Where(e => e.Type == NotificationType.INTERVIEW_SCHEDULED));
        Assert.Equal(row.InterviewId,
            Assert.Single(events.Where(e => e.Type == NotificationType.INTERVIEW_RESCHEDULED)).InterviewId);
        Assert.All(events, e => Assert.Equal("candidate", e.RecipientUserId));
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentCreatesCommitOneScheduleOneHistoryAndTwoEvents()
    {
        await RaceAsync(
            () => SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody()),
            () => SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody()),
            HttpStatusCode.Created);
        await AssertCreatedAsync();
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentReschedulesAtSameVersionHaveOneWinner()
    {
        var id = await CreateAsync();
        await ConfirmAsync(id);
        await RaceAsync(
            () => SendAsync("owner", HttpMethod.Patch, ScheduleRoute(id), ScheduleBody(2, 1)),
            () => SendAsync("owner", HttpMethod.Patch, ScheduleRoute(id), ScheduleBody(2, 2)),
            HttpStatusCode.OK);
        await AssertRescheduledAsync(3);
    }

    [ApplyLockSqlServerFact]
    public async Task RescheduleRejectsConcurrentConfirmationOfOldSchedule()
    {
        var id = await CreateAsync();
        await RaceAsync(
            () => SendAsync("owner", HttpMethod.Patch, ScheduleRoute(id), ScheduleBody(1, 1)),
            () => SendAsync("candidate", HttpMethod.Patch, ConfirmRoute(id), new { expectedScheduleVersion = 1 }),
            HttpStatusCode.OK, checkStaleCode: false);
        await AssertRescheduledAsync(2);
    }

    // Compare persisted business state; AuthVersion is intentionally excluded
    // because the revocation tests change it as the concurrent operation.
    private async Task<string> CaptureAsync()
    {
        await using var db = MakeDb();
        var app = await db.Applications.AsNoTracking().SingleAsync();
        var row = await db.Interviews.AsNoTracking().SingleOrDefaultAsync();
        var histories = await db.ApplicationStatusHistories.AsNoTracking()
            .OrderBy(h => h.ChangedAtUtc)
            .Select(h => new { h.ApplicationId, h.FromStatus, h.ToStatus, h.ChangedByUserId, h.ChangedAtUtc })
            .ToListAsync();
        var events = await db.NotificationEvents.AsNoTracking()
            .OrderBy(e => e.EventId)
            .Select(e => new { e.EventId, e.Type, e.InterviewId, e.RecipientUserId })
            .ToListAsync();
        return JsonSerializer.Serialize(new
        {
            app = new { app.ApplicationId, app.Status, app.StatusVersion },
            interview = row is null ? null : new
            {
                row.InterviewId, row.ApplicationId, row.ScheduledAtUtc, row.Mode,
                row.MeetingLink, row.Location, row.ConfirmationStatus, row.ConfirmedAtUtc,
                row.ScheduleVersion, row.Version, row.ResultNote, row.ResultRecordedAtUtc,
                row.CreatedAtUtc, row.UpdatedAtUtc
            },
            histories, events
        });
    }

    private static bool IsInjectedFailure(Exception? exception)
    {
        while (exception is not null)
        {
            if (exception is InjectedWriteFailure) return true;
            exception = exception.InnerException;
        }
        return false;
    }

    private async Task AssertRollbackAsync(Func<Task<HttpResponseMessage>> operation)
    {
        var before = await CaptureAsync();
        _write.Arm(fail: true);
        try
        {
            using var response = await operation();
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        catch (Exception ex) when (IsInjectedFailure(ex))
        {
            // TestServer can propagate the injected exception instead of
            // returning HTTP 500, depending on exception middleware.
        }

        Assert.True(_write.Reached.Task.IsCompletedSuccessfully);
        Assert.Equal(before, await CaptureAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task FailureAfterCreateWriteRollsBackScheduleStatusHistoryAndEvents()
    {
        await AssertRollbackAsync(() => SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody()));
    }

    [ApplyLockSqlServerFact]
    public async Task FailureAfterRescheduleWriteRollsBackScheduleConfirmationAndEvents()
    {
        var id = await CreateAsync();
        await ConfirmAsync(id);
        await AssertRollbackAsync(() => SendAsync("owner", HttpMethod.Patch, ScheduleRoute(id), ScheduleBody(2, 1)));
    }

    // The JWT has passed the HTTP authentication stage when the request
    // reaches the mutation's User UPDLOCK. Revoke it before that lock executes.
    // This isolates the in-transaction session revalidation contract.
    private async Task AssertRevokedAsync(string actor, Func<Task<HttpResponseMessage>> operation)
    {
        var before = await CaptureAsync();
        _lookup.Arm(pause: true);
        var pending = operation();
        try
        {
            await _lookup.Reached.Task.WaitAsync(GateTimeout);
            await using var db = MakeDb();
            var updated = await db.Users.Where(u => u.UserId == actor)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.AuthVersion, u => u.AuthVersion + 1));
            Assert.Equal(1, updated);
        }
        finally
        {
            _lookup.Release.TrySetResult();
        }
        using var response = await pending;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await CaptureAsync());
    }

    [ApplyLockSqlServerFact]
    public async Task CreateRevalidatesJwtAfterAuthenticationBeforeMutation()
    {
        await AssertRevokedAsync("owner",
            () => SendAsync("owner", HttpMethod.Post, CreateRoute, CreateBody()));
    }

    [ApplyLockSqlServerFact]
    public async Task RescheduleRevalidatesJwtAfterAuthenticationBeforeMutation()
    {
        var id = await CreateAsync();
        await AssertRevokedAsync("owner",
            () => SendAsync("owner", HttpMethod.Patch, ScheduleRoute(id), ScheduleBody(1, 1)));
    }

    [ApplyLockSqlServerFact]
    public async Task ConfirmRevalidatesJwtAfterAuthenticationBeforeMutation()
    {
        var id = await CreateAsync();
        await AssertRevokedAsync("candidate",
            () => SendAsync("candidate", HttpMethod.Patch, ConfirmRoute(id), new { expectedScheduleVersion = 1 }));
    }

    [ApplyLockSqlServerFact]
    public async Task RecordResultRevalidatesJwtAfterAuthenticationBeforeMutation()
    {
        var id = await CreateAsync();
        _clock.Now = InterviewTestData.Scheduled.AddMinutes(1);
        await AssertRevokedAsync("owner",
            () => SendAsync("owner", HttpMethod.Patch, ResultRoute(id), new { resultNote = "QA result", expectedVersion = 1 }));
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

    private sealed class InjectedWriteFailure : Exception;

    private sealed class WriteProbe : SaveChangesInterceptor
    {
        private int _armed;
        private bool _fail;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(bool fail)
        {
            _fail = fail;
            Interlocked.Exchange(ref _armed, 1);
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return result;
            Reached.TrySetResult();
            if (_fail) throw new InjectedWriteFailure();
            await Release.Task.WaitAsync(GateTimeout, cancellationToken);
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
