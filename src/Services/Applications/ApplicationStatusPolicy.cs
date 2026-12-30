using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Applications;

public static class ApplicationStatusPolicy
{
    public static bool IsTerminal(ApplicationStatus status)
    {
        return status is ApplicationStatus.ACCEPTED or ApplicationStatus.REJECTED or ApplicationStatus.CANCELLED;
    }

    public static bool CanTransition(
        ApplicationStatus currentStatus,
        ApplicationStatus targetStatus,
        bool hasScheduledInterview = false,
        bool hasInterviewResult = false)
    {
        if (IsTerminal(currentStatus) || currentStatus == targetStatus)
            return false;

        return (currentStatus, targetStatus) switch
        {
            (ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW) => true,
            (ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED) => true,
            (ApplicationStatus.UNDER_REVIEW, ApplicationStatus.REJECTED) => true,
            (ApplicationStatus.SHORTLISTED, ApplicationStatus.REJECTED) => true,
            (ApplicationStatus.SHORTLISTED, ApplicationStatus.INTERVIEW) => hasScheduledInterview,
            (ApplicationStatus.INTERVIEW, ApplicationStatus.ACCEPTED) => hasInterviewResult,
            (ApplicationStatus.INTERVIEW, ApplicationStatus.REJECTED) => hasInterviewResult,
            _ => false
        };
    }
}
