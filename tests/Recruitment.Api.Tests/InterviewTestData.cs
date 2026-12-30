using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Tests;

internal static class InterviewTestData
{
    internal const string InterviewId = "interview-qa";
    internal const string ApplicationId = "application-qa";
    internal static readonly DateTimeOffset Scheduled = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);

    internal static async Task SeedApplicationAsync(AppDbContext db)
    {
        db.Companies.Add(new Company { CompanyId = "company-qa", Name = "QA Company" });
        db.Categories.Add(new Category { CategoryId = "category-qa", Name = "QA Category" });
        db.Users.AddRange(User("candidate", "CANDIDATE"), User("admin", "ADMIN"),
            User("owner", "RECRUITER"), User("other", "RECRUITER"));
        db.Jobs.Add(new Job
        {
            JobId = "job-qa", RecruiterId = "owner", CompanyId = "company-qa", CategoryId = "category-qa",
            Title = "QA Job", Status = JobStatus.CLOSED, Deadline = Scheduled.UtcDateTime
        });
        db.Applications.Add(new Application
        {
            ApplicationId = ApplicationId, JobId = "job-qa", CandidateId = "candidate",
            Status = ApplicationStatus.INTERVIEW, LegacyCvId = "legacy-cv", CoverLetter = "Preserve this data",
            AppliedAtUtc = Scheduled.AddDays(-2).UtcDateTime
        });
        await db.SaveChangesAsync();
    }

    internal static Interview NewInterview() => new()
    {
        InterviewId = InterviewId, ApplicationId = ApplicationId, ScheduledAtUtc = Scheduled.UtcDateTime,
        Mode = InterviewMode.ONLINE, MeetingLink = "https://meet.example.test/qa",
        CreatedAtUtc = Scheduled.AddDays(-1).UtcDateTime, UpdatedAtUtc = Scheduled.AddDays(-1).UtcDateTime
    };

    private static User User(string id, string role) => new()
    {
        UserId = id, Username = id, FullName = id, Email = $"{id}@example.test", RoleId = role,
        CompanyId = role == "RECRUITER" ? "company-qa" : null
    };
}

internal sealed class InterviewTestClock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
