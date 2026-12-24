using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Tests;

[Collection("Apply lock SQL Server QA")]
public sealed class InterviewSqlServerTests : IAsyncLifetime
{
    private const string Sprint2Migration = "20261202160022_AllowLegacyApplicationCv";
    private readonly InterviewTestClock _clock = new(InterviewTestData.Scheduled.AddMinutes(1));
    private string _connectionString = null!;

    public Task InitializeAsync()
    {
        var builder = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("RECRUITMENT_SQLSERVER_QA"));
        var host = builder.DataSource.Split('\\', ',')[0];
        if (!new[] { ".", "(local)", "(localdb)", "localhost", "127.0.0.1", Environment.MachineName }
                .Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only local SQL Server QA is allowed.");
        }

        builder.InitialCatalog = "Recruitment_InterviewQA_" + Guid.NewGuid().ToString("N");
        builder.AttachDBFilename = string.Empty;
        builder.Pooling = false;
        builder.Enlist = false;
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 60);
        _connectionString = builder.ConnectionString;
        return Task.CompletedTask;
    }

    [ApplyLockSqlServerFact]
    public async Task UpgradePreservesSprint2ApplicationAndUniqueConstraintRejectsConcurrentInsert()
    {
        await using (var before = MakeDb())
        {
            await before.GetService<IMigrator>().MigrateAsync(Sprint2Migration);
            // Seed using the historical Sprint 2 schema.
            // The current EF model contains columns that do not exist yet.
            var scheduled = InterviewTestData.Scheduled.UtcDateTime;
            var applied = scheduled.AddDays(-2);

            await before.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [Companies] ([CompanyId], [Name])
                VALUES (N'company-qa', N'QA Company');

                INSERT INTO [Categories] ([CategoryId], [Name])
                VALUES (N'category-qa', N'QA Category');

                INSERT INTO [Users]
                    ([UserId], [Username], [FullName], [Email],
                     [RoleId], [CompanyId], [AccountStatus], [CreatedAtUtc])
                VALUES
                    (N'candidate', N'candidate', N'candidate',
                     N'candidate@example.test', N'CANDIDATE', NULL, N'ACTIVE', {applied}),
                    (N'admin', N'admin', N'admin',
                     N'admin@example.test', N'ADMIN', NULL, N'ACTIVE', {applied}),
                    (N'owner', N'owner', N'owner',
                     N'owner@example.test', N'RECRUITER', N'company-qa', N'ACTIVE', {applied}),
                    (N'other', N'other', N'other',
                     N'other@example.test', N'RECRUITER', N'company-qa', N'ACTIVE', {applied});

                INSERT INTO [Jobs]
                    ([JobId], [RecruiterId], [CompanyId], [CategoryId],
                     [Title], [Description], [Requirements], [Location],
                     [Experience], [NumberOfPositions], [JobType],
                     [Status], [CreatedAt], [Deadline])
                VALUES
                    (N'job-qa', N'owner', N'company-qa', N'category-qa',
                     N'QA Job', N'QA', N'QA', N'QA',
                     N'QA', 1, N'FULL_TIME',
                     N'CLOSED', {applied}, {scheduled});

                INSERT INTO [Applications]
                    ([ApplicationId], [CandidateId], [JobId], [CvId],
                     [LegacyCvId], [CoverLetter], [Status], [AppliedAtUtc])
                VALUES
                    ({InterviewTestData.ApplicationId}, N'candidate', N'job-qa',
                     NULL, N'legacy-cv', N'Preserve this data',
                     N'INTERVIEW', {applied});
                """);
        }

        await using (var after = MakeDb())
        {
            await after.Database.MigrateAsync();
            var existing = await after.Applications.AsNoTracking().SingleAsync();
            Assert.Equal(InterviewTestData.ApplicationId, existing.ApplicationId);
            Assert.Equal("legacy-cv", existing.LegacyCvId);
            Assert.Equal("Preserve this data", existing.CoverLetter);
            Assert.Equal(("job-qa", "candidate"), (existing.JobId, existing.CandidateId));
            Assert.Equal(ApplicationStatus.INTERVIEW, existing.Status);
            Assert.Equal(0L, existing.StatusVersion);
            Assert.All(await after.Users.AsNoTracking().ToListAsync(),
                user => Assert.Equal(0L, user.AuthVersion));
            Assert.Empty(await after.Interviews.ToListAsync());
        }

        // Exercise the SQL constraint independently from the blocked create endpoint.
        var inserts = await Task.WhenAll(InsertScheduleAsync("race-a"), InsertScheduleAsync("race-b"));
        Assert.Single(inserts.Where(written => written));
        await using var verify = MakeDb();
        var interview = await verify.Interviews.SingleAsync();
        Assert.Equal(InterviewTestData.ApplicationId, interview.ApplicationId);
        Assert.Equal((1L, 1L), (interview.ScheduleVersion, interview.Version));
        Assert.True(await verify.Applications.AnyAsync(value => value.ApplicationId == interview.ApplicationId));
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentResultsAtSameVersionHaveExactlyOneWinner()
    {
        await SeedInterviewAsync();
        var pause = new PauseAfterWrite();
        var lookup = new ObserveLookup();
        await using var first = MakeDb(pause);
        await using var second = MakeDb(lookup);
        var firstWrite = RecordAsync(first, "first note");

        Task<(Recruitment.Api.Dtos.Interviews.InterviewDetailResponse? Detail, InterviewConflict? Conflict, bool Forbidden)>? secondWrite = null;
        try
        {
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(45));
            secondWrite = RecordAsync(second, "second note");
            await lookup.Reached.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            pause.Release.TrySetResult();
        }

        Assert.NotNull((await firstWrite).Detail);
        Assert.NotNull(secondWrite);
        Assert.Equal(InterviewConflict.StaleVersion, (await secondWrite).Conflict);
        await using var verify = MakeDb();
        var interview = await verify.Interviews.SingleAsync();
        Assert.Equal("first note", interview.ResultNote);
        Assert.Equal((1L, 2L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(ApplicationStatus.INTERVIEW, (await verify.Applications.SingleAsync()).Status);
    }

    [ApplyLockSqlServerFact]
    public async Task FailureAfterResultWriteRollsBackTheTransaction()
    {
        await SeedInterviewAsync();
        await using (var db = MakeDb(new FailAfterWrite()))
        {
            await Assert.ThrowsAsync<InjectedWriteFailure>(() => RecordAsync(db, "uncommitted"));
        }

        await using var verify = MakeDb();
        var interview = await verify.Interviews.SingleAsync();
        Assert.Null(interview.ResultNote);
        Assert.Null(interview.ResultRecordedAtUtc);
        Assert.Equal((1L, 1L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(ApplicationStatus.INTERVIEW, (await verify.Applications.SingleAsync()).Status);
        Assert.False(await new InterviewResultService(verify, _clock).HasRecordedResultAsync(InterviewTestData.ApplicationId));
    }

    [ApplyLockSqlServerFact]
    public async Task ConcurrentConfirmationsAreIdempotent()
    {
        await SeedInterviewAsync();

        var firstClock = new InterviewTestClock(
            InterviewTestData.Scheduled.AddMinutes(-2));

        var secondClock = new InterviewTestClock(
            InterviewTestData.Scheduled.AddMinutes(-1));

        var pause = new PauseAfterWrite();
        var lookup = new ObserveLookup();

        await using var first = MakeDb(pause);
        await using var second = MakeDb(lookup);

        var firstWrite = new CandidateInterviewService(first, firstClock)
            .ConfirmAsync("candidate", InterviewTestData.InterviewId,
                1, CancellationToken.None);

        Task<(Recruitment.Api.Dtos.Interviews.CandidateInterviewResponse? Detail,
            InterviewConflict? Conflict, bool Forbidden)>? secondWrite = null;

        try
        {
            await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(45));

            secondWrite = new CandidateInterviewService(second, secondClock)
                .ConfirmAsync("candidate", InterviewTestData.InterviewId,
                    1, CancellationToken.None);

            await lookup.Reached.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            pause.Release.TrySetResult();
        }

        var firstResult = await firstWrite;

        Assert.NotNull(secondWrite);

        var secondResult = await secondWrite!;

        Assert.NotNull(firstResult.Detail);
        Assert.NotNull(secondResult.Detail);

        Assert.Null(firstResult.Conflict);
        Assert.Null(secondResult.Conflict);

        Assert.False(firstResult.Forbidden);
        Assert.False(secondResult.Forbidden);

        Assert.Equal("CONFIRMED", firstResult.Detail!.ConfirmationStatus);
        Assert.Equal("CONFIRMED", secondResult.Detail!.ConfirmationStatus);

        Assert.Equal<DateTimeOffset?>(
            firstClock.Now, secondResult.Detail.ConfirmedAtUtc);

        await using var verify = MakeDb();

        var interview = await verify.Interviews.SingleAsync();

        Assert.Equal(InterviewConfirmationStatus.CONFIRMED,
            interview.ConfirmationStatus);

        Assert.Equal((1L, 2L),
            (interview.ScheduleVersion, interview.Version));

        Assert.Equal<DateTime?>(
            firstClock.Now.UtcDateTime, interview.ConfirmedAtUtc);

        Assert.Equal(firstClock.Now.UtcDateTime,
            interview.UpdatedAtUtc);

        Assert.Equal(ApplicationStatus.INTERVIEW,
            (await verify.Applications.SingleAsync()).Status);

        Assert.Null(interview.ResultNote);
    }

    [ApplyLockSqlServerFact]
    public async Task FailureAfterConfirmationWriteRollsBackTransaction()
    {
        await SeedInterviewAsync();

        var clock = new InterviewTestClock(
            InterviewTestData.Scheduled.AddMinutes(-1));

        await using (var db = MakeDb(new FailAfterWrite()))
        {
            var service = new CandidateInterviewService(db, clock);

            await Assert.ThrowsAsync<InjectedWriteFailure>(
                () => service.ConfirmAsync(
                    "candidate",
                    InterviewTestData.InterviewId,
                    1,
                    CancellationToken.None));
        }

        await using var verify = MakeDb();

        var interview = await verify.Interviews.SingleAsync();

        Assert.Equal(InterviewConfirmationStatus.PENDING,
            interview.ConfirmationStatus);

        Assert.Null(interview.ConfirmedAtUtc);

        Assert.Equal((1L, 1L),
            (interview.ScheduleVersion, interview.Version));

        Assert.Equal(
            InterviewTestData.Scheduled.AddDays(-1).UtcDateTime,
            interview.UpdatedAtUtc);

        Assert.Equal(ApplicationStatus.INTERVIEW,
            (await verify.Applications.SingleAsync()).Status);
    }

    private async Task<bool> InsertScheduleAsync(string id)
    {
        await using var db = MakeDb();
        var interview = InterviewTestData.NewInterview();
        interview.InterviewId = id;
        db.Interviews.Add(interview);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return false;
        }
    }

    private async Task SeedInterviewAsync()
    {
        await using var db = MakeDb();
        await db.Database.MigrateAsync();
        await InterviewTestData.SeedApplicationAsync(db);
        db.Interviews.Add(InterviewTestData.NewInterview());
        await db.SaveChangesAsync();
    }

    private Task<(Recruitment.Api.Dtos.Interviews.InterviewDetailResponse? Detail, InterviewConflict? Conflict, bool Forbidden)> RecordAsync(
        AppDbContext db, string note) => new InterviewResultService(db, _clock)
            .RecordAsync("owner", InterviewTestData.InterviewId, note, 1, CancellationToken.None);

    private AppDbContext MakeDb(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer(_connectionString, options => options.CommandTimeout(120))
        .AddInterceptors(interceptors).Options);

    public async Task DisposeAsync()
    {
        if (_connectionString is null) return;
        await using var db = MakeDb();
        await db.Database.EnsureDeletedAsync();
    }

    private sealed class PauseAfterWrite : SaveChangesInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
            return result;
        }
    }

    private sealed class ObserveLookup : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Users]", StringComparison.Ordinal) &&
                command.CommandText.Contains("UPDLOCK", StringComparison.OrdinalIgnoreCase))
                Reached.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class InjectedWriteFailure : Exception;

    private sealed class FailAfterWrite : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            throw new InjectedWriteFailure();
    }
}
