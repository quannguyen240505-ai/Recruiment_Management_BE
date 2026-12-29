using System.ComponentModel.DataAnnotations;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Interviews;

namespace Recruitment.Api.Tests;

public sealed class InterviewRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 2, 0, 0, DateTimeKind.Utc);
    private static readonly InterviewSchedule Online = new(Now.AddHours(1), InterviewMode.ONLINE, "https://meet.example.test/a", null);

    [Theory]
    [InlineData("2026-12-10T03:00:00Z")]
    [InlineData("2026-12-10T10:00:00+07:00")]
    [InlineData("2026-12-09T22:00:00-05:00")]
    public void ScheduleNormalizesExplicitOffsetsToUtc(string timestamp)
    {
        var request = new CreateInterviewRequest
        {
            ScheduledAtUtc = timestamp, Mode = "ONLINE", MeetingLink = Online.MeetingLink, ExpectedApplicationVersion = 0
        };

        Assert.Empty(Errors(request));
        Assert.Equal(Online, request.ToSchedule());
        Assert.Equal(DateTimeKind.Utc, request.ToSchedule().ScheduledAtUtc.Kind);
    }

    [Theory]
    [InlineData("2026-12-10T03:00:00")]
    [InlineData("2026-02-30T03:00:00Z")]
    [InlineData("2026-12-10T03:00:00+15:00")]
    [InlineData("12/10/2026 03:00:00 +00:00")]
    public void ScheduleRejectsInvalidOrImplicitLocalTime(string timestamp)
    {
        var request = new CreateInterviewRequest
        {
            ScheduledAtUtc = timestamp, Mode = "ONLINE", MeetingLink = Online.MeetingLink, ExpectedApplicationVersion = 0
        };

        Assert.Contains(Errors(request), error => error.MemberNames.Contains("ScheduledAtUtc"));
    }

    [Theory]
    [InlineData("ONLINE", null, null, "MeetingLink")]
    [InlineData("ONLINE", "ftp://meet.example.test", null, "MeetingLink")]
    [InlineData("ONLINE", "https:///room", null, "MeetingLink")]
    [InlineData("OFFLINE", null, "   ", "Location")]
    [InlineData("remote", null, "Room A", "Mode")]
    public void ScheduleValidatesTheSelectedMode(string mode, string? link, string? location, string field)
    {
        var request = new RescheduleInterviewRequest
        {
            ScheduledAtUtc = "2026-12-10T03:00:00Z", Mode = mode, MeetingLink = link, Location = location, ExpectedVersion = 1
        };

        Assert.Contains(Errors(request), error => error.MemberNames.Contains(field));
    }

    [Fact]
    public void ScheduleValidatesLengthAndRequiresExpectedVersions()
    {
        const string timestamp = "2026-12-10T03:00:00Z";
        var valid = new RescheduleInterviewRequest
        {
            ScheduledAtUtc = timestamp, Mode = "OFFLINE", Location = new string('a', 500),
            MeetingLink = "https://meet.example.test/".PadRight(2048, 'a'), ExpectedVersion = 1
        };
        Assert.Empty(Errors(valid));

        var tooLong = new RescheduleInterviewRequest
        {
            ScheduledAtUtc = timestamp, Mode = "OFFLINE", Location = valid.Location + "a",
            MeetingLink = valid.MeetingLink + "a", ExpectedVersion = 0
        };
        Assert.Equal(new[] { "ExpectedVersion", "Location", "MeetingLink" },
            Errors(tooLong).SelectMany(error => error.MemberNames).Order().ToArray());

        var missingVersion = new CreateInterviewRequest
        {
            ScheduledAtUtc = timestamp, Mode = "OFFLINE", Location = "Room A"
        };
        Assert.Contains(Errors(missingVersion), error => error.MemberNames.Contains("ExpectedApplicationVersion"));
    }

    [Fact]
    public void CreateBuildsOnePendingScheduleWithoutChangingApplicationStatus()
    {
        var application = new Application { ApplicationId = "application", Status = ApplicationStatus.SHORTLISTED };
        var (interview, conflict) = InterviewRules.Create(application, false, Online, Now);

        Assert.Null(conflict);
        Assert.NotNull(interview);
        Assert.Equal(application.ApplicationId, interview.ApplicationId);
        Assert.Equal(ApplicationStatus.SHORTLISTED, application.Status);
        Assert.Equal(Online.ScheduledAtUtc, interview.ScheduledAtUtc);
        Assert.Equal(InterviewConfirmationStatus.PENDING, interview.ConfirmationStatus);
        Assert.Null(interview.ConfirmedAtUtc);
        Assert.Equal((1L, 1L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(Now, interview.CreatedAtUtc);
        Assert.Equal(Now, interview.UpdatedAtUtc);
    }

    [Fact]
    public void CreateRejectsDuplicateNonShortlistedAndNonFutureSchedule()
    {
        var application = new Application { Status = ApplicationStatus.SHORTLISTED };
        Assert.Equal((null, InterviewConflict.DuplicateSchedule), InterviewRules.Create(application, true, Online, Now));
        Assert.Equal((null, InterviewConflict.ScheduleNotFuture), InterviewRules.Create(application, false, Online, Online.ScheduledAtUtc));
        application.Status = ApplicationStatus.REJECTED;
        Assert.Equal((null, InterviewConflict.ApplicationNotShortlisted), InterviewRules.Create(application, false, Online, Now));
    }

    [Fact]
    public void RescheduleNoOpPreservesConfirmationAndChangeResetsItAndIncrementsBothVersions()
    {
        var interview = NewConfirmedInterview();
        Assert.Equal((false, null), InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 3, Online, Now));
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, interview.ConfirmationStatus);
        Assert.Equal(Now.AddMinutes(-5), interview.ConfirmedAtUtc);
        Assert.Equal((2L, 3L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(Now.AddMinutes(-5), interview.UpdatedAtUtc);

        var changed = new InterviewSchedule(Online.ScheduledAtUtc.AddMinutes(20), InterviewMode.OFFLINE, null, "Room A");
        Assert.Equal((true, null), InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 3, changed, Now));
        Assert.Equal(changed.ScheduledAtUtc, interview.ScheduledAtUtc);
        Assert.Equal(InterviewMode.OFFLINE, interview.Mode);
        Assert.Null(interview.MeetingLink);
        Assert.Equal("Room A", interview.Location);
        Assert.Equal((3L, 4L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(InterviewConfirmationStatus.PENDING, interview.ConfirmationStatus);
        Assert.Null(interview.ConfirmedAtUtc);
        Assert.Equal(Now, interview.UpdatedAtUtc);
    }

    [Fact]
    public void RescheduleRejectsStaleTerminalStartedAndRecordedWithoutMutation()
    {
        var interview = NewConfirmedInterview();
        var differentSchedule = Online with { ScheduledAtUtc = Online.ScheduledAtUtc.AddHours(1) };
        Assert.Equal((false, InterviewConflict.StaleVersion),
            InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 2, differentSchedule, Now));
        Assert.Equal((false, InterviewConflict.ApplicationNotInInterview),
            InterviewRules.Reschedule(interview, ApplicationStatus.ACCEPTED, 3, differentSchedule, Now));
        Assert.Equal((false, InterviewConflict.ScheduleStarted),
            InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 3, differentSchedule, Online.ScheduledAtUtc));
        Assert.Equal((false, InterviewConflict.ScheduleNotFuture),
            InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 3, Online with { ScheduledAtUtc = Now }, Now));

        interview.ResultRecordedAtUtc = Online.ScheduledAtUtc.AddMinutes(1);
        Assert.Equal((false, InterviewConflict.ResultAlreadyRecorded),
            InterviewRules.Reschedule(interview, ApplicationStatus.INTERVIEW, 3, differentSchedule, interview.ResultRecordedAtUtc.Value));
        Assert.Equal(Online.ScheduledAtUtc, interview.ScheduledAtUtc);
        Assert.Equal((2L, 3L), (interview.ScheduleVersion, interview.Version));
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, interview.ConfirmationStatus);
    }

    [Fact]
    public void ConfirmSameVersionBeforeCutoffIsReadOnly()
    {
        var interview = NewConfirmedInterview();
        Assert.Equal((false, null), InterviewRules.Confirm(interview, ApplicationStatus.INTERVIEW, 2, Now));
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, interview.ConfirmationStatus);
        Assert.Equal(Now.AddMinutes(-5), interview.ConfirmedAtUtc);
        Assert.Equal(Now.AddMinutes(-5), interview.UpdatedAtUtc);
        Assert.Equal((2L, 3L), (interview.ScheduleVersion, interview.Version));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ConfirmSameVersionAtOrAfterCutoffIsRejectedWithoutMutation(int minutes)
    {
        var interview = NewConfirmedInterview();
        Assert.Equal((false, InterviewConflict.ScheduleStarted),
            InterviewRules.Confirm(interview, ApplicationStatus.INTERVIEW, 2, Online.ScheduledAtUtc.AddMinutes(minutes)));
        Assert.Equal(InterviewConfirmationStatus.CONFIRMED, interview.ConfirmationStatus);
        Assert.Equal(Now.AddMinutes(-5), interview.ConfirmedAtUtc);
        Assert.Equal(Now.AddMinutes(-5), interview.UpdatedAtUtc);
        Assert.Equal((2L, 3L), (interview.ScheduleVersion, interview.Version));
    }

    [Fact]
    public void ResultIsAllowedStrictlyAfterInterviewAndOnlyForCurrentVersion()
    {
        var interview = NewConfirmedInterview();
        Assert.Equal(InterviewConflict.ResultTooEarly, InterviewRules.CheckResult(interview, ApplicationStatus.INTERVIEW, 3, Online.ScheduledAtUtc));
        Assert.Null(InterviewRules.CheckResult(interview, ApplicationStatus.INTERVIEW, 3, Online.ScheduledAtUtc.AddTicks(1)));
        Assert.Equal(InterviewConflict.StaleVersion, InterviewRules.CheckResult(interview, ApplicationStatus.INTERVIEW, 2, Online.ScheduledAtUtc.AddTicks(1)));
    }

    private static Interview NewConfirmedInterview() => new()
    {
        ScheduledAtUtc = Online.ScheduledAtUtc, Mode = Online.Mode, MeetingLink = Online.MeetingLink,
        ConfirmationStatus = InterviewConfirmationStatus.CONFIRMED, ConfirmedAtUtc = Now.AddMinutes(-5),
        ScheduleVersion = 2, Version = 3, UpdatedAtUtc = Now.AddMinutes(-5)
    };

    private static List<ValidationResult> Errors(object request)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), errors, validateAllProperties: true);
        return errors;
    }
}
