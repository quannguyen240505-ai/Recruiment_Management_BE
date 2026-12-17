using System.Text.Json;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Notifications;

// Only tracks new outbox rows. Caller owns SaveChanges and transaction.
public sealed class NotificationEventWriter(AppDbContext db) : INotificationEventWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void EnqueueApplicationSubmitted(Application application, string jobTitle) =>
        Enqueue(application, jobTitle, NotificationType.APPLICATION_SUBMITTED,
            NotificationEventKeys.ApplicationSubmitted(application.ApplicationId),
            application.AppliedAtUtc);

    public void EnqueueApplicationStatusChanged(Application application, string jobTitle,
        ApplicationStatus newStatus, long statusVersion, DateTime occurredAtUtc)
    {
        if (!Enum.IsDefined(newStatus)) throw new ArgumentOutOfRangeException(nameof(newStatus));
        Enqueue(application, jobTitle, NotificationType.APPLICATION_STATUS_CHANGED,
            NotificationEventKeys.ApplicationStatusChanged(application.ApplicationId, statusVersion),
            occurredAtUtc, status: newStatus.ToString(), statusVersion: statusVersion);
    }

    public void EnqueueInterviewScheduled(Application application, string jobTitle,
        NotificationScheduleSnapshot schedule, DateTime occurredAtUtc)
    {
        if (schedule.ScheduleVersion != 1) throw new ArgumentException("Initial schedule version must be 1.");
        EnqueueSchedule(application, jobTitle, schedule, occurredAtUtc, NotificationType.INTERVIEW_SCHEDULED);
    }

    public void EnqueueInterviewRescheduled(Application application, string jobTitle,
        NotificationScheduleSnapshot schedule, DateTime occurredAtUtc)
    {
        if (schedule.ScheduleVersion <= 1) throw new ArgumentException("Reschedule version must exceed 1.");
        EnqueueSchedule(application, jobTitle, schedule, occurredAtUtc, NotificationType.INTERVIEW_RESCHEDULED);
    }

    private void EnqueueSchedule(Application application, string jobTitle,
        NotificationScheduleSnapshot schedule, DateTime occurredAtUtc, NotificationType type)
    {
        ValidateUtc(schedule.ScheduledAtUtc);
        if (schedule.Mode is not ("ONLINE" or "OFFLINE")) throw new ArgumentException("Invalid interview mode.");
        if (schedule.MeetingLink?.Length > 2048 || schedule.Location?.Length > 500)
            throw new ArgumentException("Invalid interview details length.");
        if (schedule.Mode == "ONLINE" &&
            (!Uri.TryCreate(schedule.MeetingLink, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            throw new ArgumentException("Online interview requires an HTTP(S) link.");
        if (schedule.Mode == "OFFLINE" && string.IsNullOrWhiteSpace(schedule.Location))
            throw new ArgumentException("Offline interview requires a location.");
        // Do not retain irrelevant meeting details for the selected mode.
        var snapshot = schedule with
        {
            MeetingLink = schedule.Mode == "ONLINE" ? schedule.MeetingLink : null,
            Location = schedule.Mode == "OFFLINE" ? schedule.Location : null
        };
        Enqueue(application, jobTitle, type,
            NotificationEventKeys.InterviewSchedule(schedule.InterviewId, schedule.ScheduleVersion),
            occurredAtUtc, schedule: snapshot);
    }

    private void Enqueue(Application application, string jobTitle, NotificationType type,
        string eventId, DateTime occurredAtUtc, string? status = null,
        long? statusVersion = null, NotificationScheduleSnapshot? schedule = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        NotificationEventKeys.RequiredId(application.ApplicationId);
        NotificationEventKeys.RequiredId(application.CandidateId);
        NotificationEventKeys.RequiredId(application.JobId);
        ValidateUtc(occurredAtUtc);
        // Snapshot only the fields required by the notification, never serialize the entity graph.
        var payload = JsonSerializer.Serialize(new
        {
            jobId = application.JobId,
            jobTitle,
            status,
            statusVersion,
            schedule
        }, JsonOptions);
        db.NotificationEvents.Add(new NotificationEvent
        {
            EventId = eventId,
            RecipientUserId = application.CandidateId,
            ApplicationId = application.ApplicationId,
            InterviewId = schedule?.InterviewId,
            Type = type,
            PayloadJson = payload,
            OccurredAtUtc = occurredAtUtc
        });
    }

    private static void ValidateUtc(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Notification timestamps must be UTC.");
    }
}
