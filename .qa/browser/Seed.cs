using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;
using System.Text.Json;

var connection = Environment.GetEnvironmentVariable("QA_DB") ?? throw new Exception("QA_DB required");
if (!connection.Contains("Database=RecruitlyBrowserQA_", StringComparison.Ordinal)) throw new Exception("Refusing non-QA database");
var password = Environment.GetEnvironmentVariable("QA_PASSWORD") ?? throw new Exception("QA_PASSWORD required");
await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options);
if (args.Contains("audit")) {
    var rows = await db.Interviews.OrderBy(i => i.ApplicationId).Select(i => new { i.InterviewId, i.ApplicationId, i.ConfirmationStatus, i.ScheduleVersion, i.Version, i.ResultNote }).ToListAsync();
    var applications = await db.Applications.OrderBy(a => a.ApplicationId).Select(a => new { a.ApplicationId, a.Status, a.StatusVersion }).ToListAsync();
    var ev = await db.NotificationEvents.ToListAsync();
    var notes = await db.Notifications.ToListAsync();
    var company = await db.Companies.FindAsync("qa-co-1");
    var closed = await db.Jobs.FindAsync("qa-job-close");
    var updatedUser = await db.Users.FindAsync("qa-role");
    var report = new {
        migrations = (await db.Database.GetAppliedMigrationsAsync()).Count(), rows, applications,
        events = ev.Select(e => new { e.Type, e.ApplicationId, e.RecipientUserId, e.DeliveredAtUtc }),
        totalNotifications = notes.Count, duplicateEvents = notes.GroupBy(n => n.EventId).Count(g => g.Count() > 1),
        companyName = company?.Name, closedJobStatus = closed?.Status.ToString(), changedRole = updatedUser?.RoleId
    };
    Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions{ WriteIndented=true }));
    if (rows.Single(i => i.ApplicationId == "qa-app-create").ScheduleVersion != 2
        || rows.Single(i => i.ApplicationId == "qa-app-create").ConfirmationStatus != InterviewConfirmationStatus.CONFIRMED
        || applications.Single(a => a.ApplicationId == "qa-app-create").Status != ApplicationStatus.INTERVIEW
        || applications.Single(a => a.ApplicationId == "qa-app-result").Status != ApplicationStatus.ACCEPTED
        || company?.Name != "QA Technology Updated" || closed?.Status != JobStatus.CLOSED
        || updatedUser?.RoleId != "RECRUITER" || ev.Count != 4 || notes.Count != 4
        || ev.Any(e => e.DeliveredAtUtc == null) || notes.Select(n => n.EventId).Distinct().Count() != 4)
        throw new Exception("Database postconditions failed");
    Console.WriteLine("DATABASE AUDIT PASS");
    return;
}
if (await db.Database.CanConnectAsync()) throw new Exception("QA database already exists");
await db.Database.MigrateAsync();
var now = DateTime.UtcNow;
db.Companies.AddRange(new Company { CompanyId="qa-co-1", Name="QA Technology", Website="https://example.test", Address="QA Address", Description="QA Company description" }, new Company { CompanyId="qa-co-2", Name="QA Solutions" });
db.Categories.Add(new Category { CategoryId="qa-cat", Name="QA Technology Category" });
User U(string id, string role, string? company = null) {
    var user = new User { UserId=id, Username=id, Email=id+"@example.test", FullName=id, RoleId=role, CompanyId=company };
    user.PasswordHash = new PasswordHasher<User>().HashPassword(user, password); return user;
}
db.Users.AddRange(U("qa-admin","ADMIN"), U("qa-admin-b","ADMIN"), U("qa-owner","RECRUITER","qa-co-1"), U("qa-other","RECRUITER","qa-co-2"), U("qa-candidate","CANDIDATE"), U("qa-candidate-other","CANDIDATE"), U("qa-role","CANDIDATE"));
Job J(string id, string title, string owner="qa-owner", string company="qa-co-1") => new() {
    JobId=id, Title=title, Description="Isolated browser QA job", Requirements="QA requirements", Location="QA Office",
    JobType=JobType.FULL_TIME, Experience="Entry", NumberOfPositions=1, Deadline=now.AddDays(30),
    Status=JobStatus.OPEN, CategoryId="qa-cat", RecruiterId=owner, CompanyId=company };
db.Jobs.AddRange(J("qa-job-create","QA Schedule Interview"), J("qa-job-result","QA Record Interview Result"), J("qa-job-expired","QA Expired Confirmation"), J("qa-job-other","QA Other Recruiter Job","qa-other","qa-co-2"), J("qa-job-close","QA Admin Close Job"));
Application A(string id, string job, string candidate, ApplicationStatus status) => new() {
    ApplicationId=id, CandidateId=candidate, JobId=job, Status=status, AppliedAtUtc=now.AddDays(-5),
    CoverLetter="Retain this QA application" };
db.Applications.AddRange(A("qa-app-create","qa-job-create","qa-candidate",ApplicationStatus.SHORTLISTED),
    A("qa-app-result","qa-job-result","qa-candidate",ApplicationStatus.INTERVIEW),
    A("qa-app-expired","qa-job-expired","qa-candidate",ApplicationStatus.INTERVIEW),
    A("qa-app-other","qa-job-other","qa-candidate-other",ApplicationStatus.SHORTLISTED),
    A("qa-app-close","qa-job-close","qa-candidate",ApplicationStatus.APPLIED));
Interview I(string id, string app, DateTime scheduled) => new() {
    InterviewId=id, ApplicationId=app, ScheduledAtUtc=scheduled, Mode=InterviewMode.OFFLINE,
    Location="QA Seed Room", ConfirmationStatus=InterviewConfirmationStatus.CONFIRMED,
    ConfirmedAtUtc=now.AddDays(-3), ScheduleVersion=1, Version=2, CreatedAtUtc=now.AddDays(-4), UpdatedAtUtc=now.AddDays(-3) };
db.Interviews.AddRange(I("qa-interview-result","qa-app-result",now.AddHours(-2)), I("qa-interview-expired","qa-app-expired",now.AddHours(-1)));
await db.SaveChangesAsync();
Console.WriteLine($"SEED PASS: {await db.Users.CountAsync()} users, {await db.Companies.CountAsync()} companies, {await db.Jobs.CountAsync()} jobs, {await db.Applications.CountAsync()} applications, {await db.Interviews.CountAsync()} interviews, {(await db.Database.GetAppliedMigrationsAsync()).Count()} migrations");
