using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Notifications;

public interface INotificationEventWriter
{
    void EnqueueApplicationSubmitted(Application application, string jobTitle);
    void EnqueueApplicationStatusChanged(Application application, string jobTitle,
        ApplicationStatus newStatus, long statusVersion, DateTime occurredAtUtc);
    void EnqueueInterviewScheduled(Application application, string jobTitle,
        NotificationScheduleSnapshot schedule, DateTime occurredAtUtc);
    void EnqueueInterviewRescheduled(Application application, string jobTitle,
        NotificationScheduleSnapshot schedule, DateTime occurredAtUtc);
}
