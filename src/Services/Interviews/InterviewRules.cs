using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Interviews;

internal enum InterviewConflict
{
    ApplicationNotShortlisted,
    ApplicationNotInInterview,
    DuplicateSchedule,
    ScheduleNotFuture,
    ScheduleStarted,
    StaleVersion,
    ResultAlreadyRecorded,
    ResultTooEarly
}

internal static class InterviewRules
{
    public static (Interview? Interview, InterviewConflict? Conflict) Create(
        Application application, bool alreadyScheduled, InterviewSchedule schedule, DateTime nowUtc)
    {
        if (alreadyScheduled) return (null, InterviewConflict.DuplicateSchedule);
        if (application.Status != ApplicationStatus.SHORTLISTED) return (null, InterviewConflict.ApplicationNotShortlisted);
        if (schedule.ScheduledAtUtc <= nowUtc) return (null, InterviewConflict.ScheduleNotFuture);

        var interview = new Interview { ApplicationId = application.ApplicationId, CreatedAtUtc = nowUtc };
        ApplySchedule(interview, schedule, nowUtc);
        return (interview, null);
    }

    public static (bool Changed, InterviewConflict? Conflict) Reschedule(
        Interview interview, ApplicationStatus status, long expectedVersion, InterviewSchedule schedule, DateTime nowUtc)
    {
        if (interview.Version != expectedVersion) return (false, InterviewConflict.StaleVersion);
        if (status != ApplicationStatus.INTERVIEW) return (false, InterviewConflict.ApplicationNotInInterview);
        if (interview.ResultRecordedAtUtc.HasValue) return (false, InterviewConflict.ResultAlreadyRecorded);
        if (interview.ScheduledAtUtc <= nowUtc) return (false, InterviewConflict.ScheduleStarted);
        if (schedule.ScheduledAtUtc <= nowUtc) return (false, InterviewConflict.ScheduleNotFuture);

        if (interview.ScheduledAtUtc == schedule.ScheduledAtUtc && interview.Mode == schedule.Mode &&
            interview.MeetingLink == schedule.MeetingLink && interview.Location == schedule.Location)
        {
            return (false, null);
        }

        ApplySchedule(interview, schedule, nowUtc);
        interview.ScheduleVersion++;
        interview.Version++;
        return (true, null);
    }

    public static (bool Changed, InterviewConflict? Conflict) Confirm(
        Interview interview, ApplicationStatus status, long expectedScheduleVersion, DateTime nowUtc)
    {
        if (interview.ScheduleVersion != expectedScheduleVersion) return (false, InterviewConflict.StaleVersion);
        if (status != ApplicationStatus.INTERVIEW) return (false, InterviewConflict.ApplicationNotInInterview);
        if (interview.ResultRecordedAtUtc.HasValue) return (false, InterviewConflict.ResultAlreadyRecorded);
        if (interview.ScheduledAtUtc <= nowUtc) return (false, InterviewConflict.ScheduleStarted);
        // A retry of the same confirmed schedule is read-only while the schedule is still eligible.
        if (interview.ConfirmationStatus == InterviewConfirmationStatus.CONFIRMED) return (false, null);

        interview.ConfirmationStatus = InterviewConfirmationStatus.CONFIRMED;
        interview.ConfirmedAtUtc = nowUtc;
        interview.UpdatedAtUtc = nowUtc;
        interview.Version++;
        return (true, null);
    }

    public static InterviewConflict? CheckResult(
        Interview interview, ApplicationStatus status, long expectedVersion, DateTime nowUtc)
    {
        if (interview.Version != expectedVersion) return InterviewConflict.StaleVersion;
        if (status != ApplicationStatus.INTERVIEW) return InterviewConflict.ApplicationNotInInterview;
        if (nowUtc <= interview.ScheduledAtUtc) return InterviewConflict.ResultTooEarly;
        return null;
    }

    private static void ApplySchedule(Interview interview, InterviewSchedule schedule, DateTime nowUtc)
    {
        interview.ScheduledAtUtc = schedule.ScheduledAtUtc;
        interview.Mode = schedule.Mode;
        interview.MeetingLink = schedule.MeetingLink;
        interview.Location = schedule.Location;
        interview.ConfirmationStatus = InterviewConfirmationStatus.PENDING;
        interview.ConfirmedAtUtc = null;
        interview.UpdatedAtUtc = nowUtc;
    }
}
