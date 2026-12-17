using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Application;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Applications;

public class RecruiterApplicationService
{
    private readonly AppDbContext _context;

    public RecruiterApplicationService(AppDbContext context)
    {
        _context = context;
    }

    // Kiểm tra tài khoản Recruiter còn hoạt động
    private async Task EnsureActiveRecruiterAsync(
        string recruiterId,
        CancellationToken ct)
    {
        var isActive = await _context.Users
            .AsNoTracking()
            .AnyAsync(u =>
                u.UserId == recruiterId &&
                u.RoleId == "RECRUITER" &&
                u.AccountStatus == AccountStatus.ACTIVE &&
                u.DeletedAtUtc == null,
                ct);

        if (!isActive)
        {
            throw new UnauthorizedAccessException(
                "Tài khoản Recruiter không có quyền truy cập.");
        }
    }

    // SCRUM-185: Danh sách Application theo Job
    public async Task<RecruiterApplicationsResponse?>
        GetApplicationsAsync(
            string recruiterId,
            string jobId,
            string? search = null,
            string? status = null,
            int page = 1,
            int pageSize = 10,
            CancellationToken ct = default)
    {
        await EnsureActiveRecruiterAsync(recruiterId, ct);

        // Validate pagination
        if (page < 1 || pageSize < 1 || pageSize > 100)
        {
            throw new ArgumentException(
                "Tham số phân trang không hợp lệ.");
        }

        var skip = ((long)page - 1) * pageSize;

        if (skip > int.MaxValue)
        {
            throw new ArgumentException(
                "Page vượt giới hạn.");
        }

        // Kiểm tra Job thuộc quyền sở hữu
        var job = await _context.Jobs
            .AsNoTracking()
            .Where(j =>
                j.JobId == jobId &&
                j.RecruiterId == recruiterId &&
                j.DeletedAtUtc == null)
            .Select(j => new
            {
                j.JobId,
                j.Title
            })
            .FirstOrDefaultAsync(ct);

        if (job == null)
            return null;

        // Chỉ lấy Application của Job được phép truy cập
        var query = _context.Applications
            .AsNoTracking()
            .Where(a =>
                a.JobId == jobId &&
                a.Job.RecruiterId == recruiterId &&
                a.Job.DeletedAtUtc == null);

        // Search theo tên và email ứng viên
        if (!string.IsNullOrWhiteSpace(search))
        {
            var keyword = search.Trim().ToLowerInvariant();

            if (keyword.Length > 200)
            {
                throw new ArgumentException(
                    "Từ khóa tìm kiếm không được vượt quá 200 ký tự.");
            }

            query = query.Where(a =>
                a.Candidate.FullName.ToLower().Contains(keyword) ||
                a.Candidate.Email.ToLower().Contains(keyword));
        }

        // Filter theo ApplicationStatus
        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusName = status.Trim();

            var validStatus = Enum
                .GetNames<ApplicationStatus>()
                .Any(name => string.Equals(
                    name,
                    statusName,
                    StringComparison.OrdinalIgnoreCase));

            if (!validStatus ||
                !Enum.TryParse<ApplicationStatus>(
                    statusName,
                    true,
                    out var parsedStatus))
            {
                throw new ArgumentException(
                    "Trạng thái Application không hợp lệ.");
            }

            query = query.Where(a =>
                a.Status == parsedStatus);
        }

        // Tổng số Application sau khi filter
        var totalCount = await query.CountAsync(ct);

        // Sorting và Pagination
        var applications = await query
            .OrderByDescending(a => a.AppliedAtUtc)
            .ThenBy(a => a.ApplicationId)
            .Skip((int)skip)
            .Take(pageSize)
            .Select(a => new
            {
                a.ApplicationId,
                a.JobId,
                a.CandidateId,
                CandidateName = a.Candidate.FullName,
                CandidateEmail = a.Candidate.Email,
                a.CvId,
                a.Status,
                a.StatusVersion,
                a.AppliedAtUtc
            })
            .ToListAsync(ct);

        return new RecruiterApplicationsResponse
        {
            JobId = job.JobId,
            JobTitle = job.Title,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,

            Items = applications.Select(a =>
                new RecruiterApplicationResponse
                {
                    ApplicationId = a.ApplicationId,
                    JobId = a.JobId,
                    CandidateId = a.CandidateId,
                    CandidateName = a.CandidateName,
                    CandidateEmail = a.CandidateEmail,
                    CvId = a.CvId,
                    Status = a.Status.ToString(),
                    StatusVersion = a.StatusVersion,
                    AppliedAtUtc = a.AppliedAtUtc
                })
                .ToList()
        };
    }

    // SCRUM-185: Xem chi tiết một Application
    public async Task<RecruiterApplicationDetailResponse?>
        GetApplicationDetailAsync(
            string recruiterId,
            string jobId,
            string applicationId,
            CancellationToken ct = default)
    {
        await EnsureActiveRecruiterAsync(recruiterId, ct);

        var application = await _context.Applications
            .AsNoTracking()
            .Where(a =>
                a.ApplicationId == applicationId &&
                a.JobId == jobId &&
                a.Job.RecruiterId == recruiterId &&
                a.Job.DeletedAtUtc == null)
            .Select(a => new
            {
                a.ApplicationId,
                a.JobId,
                JobTitle = a.Job.Title,
                a.CandidateId,
                CandidateName = a.Candidate.FullName,
                CandidateEmail = a.Candidate.Email,
                CandidatePhoneNumber = a.Candidate.PhoneNumber,
                a.CvId,
                a.CoverLetter,
                a.Status,
                a.StatusVersion,
                InterviewId = _context.Interviews.Where(i => i.ApplicationId == a.ApplicationId)
                    .Select(i => i.InterviewId).FirstOrDefault(),
                HasInterviewResult = _context.Interviews.Any(i => i.ApplicationId == a.ApplicationId && i.ResultRecordedAtUtc != null),
                a.AppliedAtUtc
            })
            .FirstOrDefaultAsync(ct);

        if (application == null)
            return null;

        return new RecruiterApplicationDetailResponse
        {
            ApplicationId = application.ApplicationId,
            JobId = application.JobId,
            JobTitle = application.JobTitle,
            CandidateId = application.CandidateId,
            CandidateName = application.CandidateName,
            CandidateEmail = application.CandidateEmail,
            CandidatePhoneNumber =
                application.CandidatePhoneNumber,
            CvId = application.CvId,
            CoverLetter = application.CoverLetter,
            Status = application.Status.ToString(),
            StatusVersion = application.StatusVersion,
            CanScheduleInterview = application.Status == ApplicationStatus.SHORTLISTED &&
                application.InterviewId == null && application.StatusVersion < long.MaxValue,
            InterviewId = application.InterviewId,
            HasInterviewResult = application.HasInterviewResult,
            AppliedAtUtc = application.AppliedAtUtc
        };
    }
}
