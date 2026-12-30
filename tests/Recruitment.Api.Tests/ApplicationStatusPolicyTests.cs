using Recruitment.Api.Entities;
using Recruitment.Api.Services.Applications;

namespace Recruitment.Api.Tests;

public sealed class ApplicationStatusPolicyTests
{
    [Theory]
    [InlineData(ApplicationStatus.APPLIED, ApplicationStatus.UNDER_REVIEW)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.SHORTLISTED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.SHORTLISTED, ApplicationStatus.REJECTED)]
    public void CanTransition_ValidWorkflow_ReturnsTrue(ApplicationStatus current, ApplicationStatus target)
    {
        Assert.True(ApplicationStatusPolicy.CanTransition(current, target));
    }

    [Theory]
    [InlineData(ApplicationStatus.APPLIED, ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.APPLIED, ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.APPLIED, ApplicationStatus.SHORTLISTED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.SHORTLISTED, ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.APPLIED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW, ApplicationStatus.CANCELLED)]
    public void CanTransition_InvalidWorkflow_ReturnsFalse(ApplicationStatus current, ApplicationStatus target)
    {
        Assert.False(ApplicationStatusPolicy.CanTransition(current, target));
    }

    [Theory]
    [InlineData(ApplicationStatus.APPLIED)]
    [InlineData(ApplicationStatus.UNDER_REVIEW)]
    [InlineData(ApplicationStatus.SHORTLISTED)]
    [InlineData(ApplicationStatus.INTERVIEW)]
    [InlineData(ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.CANCELLED)]
    public void CanTransition_SameStatus_ReturnsFalse(ApplicationStatus status)
    {
        Assert.False(ApplicationStatusPolicy.CanTransition(status, status, true, true));
    }

    [Theory]
    [InlineData(ApplicationStatus.ACCEPTED)]
    [InlineData(ApplicationStatus.REJECTED)]
    [InlineData(ApplicationStatus.CANCELLED)]
    public void TerminalStatus_CannotTransition(ApplicationStatus status)
    {
        Assert.True(ApplicationStatusPolicy.IsTerminal(status));
        foreach (var target in Enum.GetValues<ApplicationStatus>())
        {
            Assert.False(ApplicationStatusPolicy.CanTransition(status, target, true, true));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortlistedToInterview_RequiresSchedule(bool hasSchedule)
    {
        var result = ApplicationStatusPolicy.CanTransition(ApplicationStatus.SHORTLISTED, ApplicationStatus.INTERVIEW, hasScheduledInterview: hasSchedule);
        Assert.Equal(hasSchedule, result);
    }

    [Theory]
    [InlineData(ApplicationStatus.ACCEPTED, false)]
    [InlineData(ApplicationStatus.ACCEPTED, true)]
    [InlineData(ApplicationStatus.REJECTED, false)]
    [InlineData(ApplicationStatus.REJECTED, true)]
    public void InterviewDecision_RequiresResult(ApplicationStatus target, bool hasResult)
    {
        var result = ApplicationStatusPolicy.CanTransition(ApplicationStatus.INTERVIEW, target, hasInterviewResult: hasResult);
        Assert.Equal(hasResult, result);
    }

    [Fact]
    public void CanTransition_UndefinedStatus_ReturnsFalse()
    {
        Assert.False(ApplicationStatusPolicy.CanTransition(ApplicationStatus.APPLIED, (ApplicationStatus)999));
    }
}
