using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Interviews;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Interviews;

public sealed class RecruiterInterviewQueryService(AppDbContext db)
{
    internal Task<bool> IsActiveRecruiterAsync(string recruiterId, CancellationToken ct) =>
        db.Users.AnyAsync(user => user.UserId == recruiterId && user.RoleId == "RECRUITER" &&
            user.AccountStatus == AccountStatus.ACTIVE && user.DeletedAtUtc == null, ct);

    private IQueryable<Interview> Owned(string recruiterId) => db.Interviews.AsNoTracking()
        .Where(value => value.Application.Job.RecruiterId == recruiterId &&
            value.Application.Job.DeletedAtUtc == null);

    private static IQueryable<Interview> WithDetails(IQueryable<Interview> query) => query
        .Include(value => value.Application).ThenInclude(application => application.Candidate)
        .Include(value => value.Application).ThenInclude(application => application.Job).ThenInclude(job => job.Company);

    internal async Task<RecruiterInterviewPage> ListAsync(string recruiterId, int page, int pageSize, CancellationToken ct)
    {
        var query = Owned(recruiterId);
        var total = await query.CountAsync(ct);
        var offset = ((long)page - 1) * pageSize;
        if (offset >= total) return new RecruiterInterviewPage([], page, pageSize, total);
        var rows = await WithDetails(query.OrderBy(value => value.ScheduledAtUtc)
            .ThenBy(value => value.InterviewId).Skip((int)offset).Take(pageSize)).ToListAsync(ct);
        return new RecruiterInterviewPage(rows.Select(ToListItem).ToArray(), page, pageSize, total);
    }

    internal async Task<InterviewDetailResponse?> DetailAsync(string recruiterId, string interviewId, CancellationToken ct)
    {
        var row = await WithDetails(Owned(recruiterId)).SingleOrDefaultAsync(value => value.InterviewId == interviewId, ct);
        if (row is null) return null;
        var application = row.Application;
        return new InterviewDetailResponse(row.InterviewId, row.ApplicationId, application.JobId,
            application.Job.Title, application.Job.Company.Name, application.Candidate.FullName,
            AsUtc(row.ScheduledAtUtc), row.Mode.ToString(), row.MeetingLink, row.Location,
            row.ConfirmationStatus.ToString(), OptionalUtc(row.ConfirmedAtUtc), row.ScheduleVersion,
            row.Version, row.ResultRecordedAtUtc.HasValue, row.ResultNote, OptionalUtc(row.ResultRecordedAtUtc));
    }

    private static RecruiterInterviewListItem ToListItem(Interview row) => new(
        row.InterviewId, row.ApplicationId, row.Application.JobId, row.Application.Job.Title,
        row.Application.Job.Company.Name, row.Application.Candidate.FullName, AsUtc(row.ScheduledAtUtc),
        row.Mode.ToString(), row.ConfirmationStatus.ToString(), OptionalUtc(row.ConfirmedAtUtc),
        row.ScheduleVersion, row.Version, row.ResultRecordedAtUtc.HasValue);

    private static DateTimeOffset AsUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTimeOffset? OptionalUtc(DateTime? value) => value is { } date ? AsUtc(date) : null;
}
