using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos;
using Recruitment.Api.Dtos.Job;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Services.Jobs;

public class JobService : IJobService
{
    private readonly AppDbContext _context;
    private readonly RequestMutationSession? _requestSession;

    public JobService(AppDbContext context, RequestMutationSession? requestSession = null)
    {
        _context = context;
        _requestSession = requestSession;
    }

    public async Task<JobResponse> CreateJobAsync(CreateJobRequest request, string recruiterId)
    {
        // Authorize the current actor under the User lock before any mutation.
        await using var transaction = _context.Database.IsSqlServer()
            ? await _context.Database.BeginTransactionAsync() : null;
        var recruiter = await UserMutationLock.ForUpdate(_context, recruiterId).AsNoTracking().SingleOrDefaultAsync();
        _requestSession?.Validate(recruiter, recruiterId, "RECRUITER");

        if (recruiter == null ||
            recruiter.RoleId != "RECRUITER" ||
            recruiter.AccountStatus != AccountStatus.ACTIVE ||
            recruiter.DeletedAtUtc != null)
        {
            throw new UnauthorizedAccessException("Tài khoản Recruiter không tồn tại, đã bị khóa hoặc không có quyền.");
        }

        if (string.IsNullOrEmpty(recruiter.CompanyId))
            throw new InvalidOperationException("Tài khoản Recruiter chưa liên kết với Công ty hợp lệ.");

        // 2. Kiểm tra Company có thực sự tồn tại trong DB không (Đã sửa)
        var companyExists = await _context.Companies.AnyAsync(c => c.CompanyId == recruiter.CompanyId);
        if (!companyExists)
            throw new InvalidOperationException("Công ty liên kết với tài khoản không tồn tại trong hệ thống.");

        // 3. Validate Deadline
        if (request.Deadline.Date <= DateTime.UtcNow.Date)
            throw new ArgumentException("Deadline phải ở tương lai (lớn hơn ngày hiện tại).");

        // 4. Validate Lương
        if (request.SalaryMin.HasValue && request.SalaryMax.HasValue)
        {
            if (request.SalaryMax < request.SalaryMin)
                throw new ArgumentException("Lương tối đa (SalaryMax) phải lớn hơn hoặc bằng Lương tối thiểu (SalaryMin).");
        }

        // 5. Validate SkillIds bị null (Đã sửa)
        if (request.SkillIds == null || request.SkillIds.Count == 0)
            throw new ArgumentException("Phải chọn ít nhất 1 kỹ năng (Skill).");

        // 6. Validate Category & Skills có tồn tại không
        var categoryExists = await _context.Categories.AnyAsync(c => c.CategoryId == request.CategoryId);
        if (!categoryExists) throw new ArgumentException("Category không hợp lệ.");

        var validSkillCount = await _context.Skills.CountAsync(s => request.SkillIds.Contains(s.SkillId));
        if (validSkillCount != request.SkillIds.Count)
            throw new ArgumentException("Có Skill không hợp lệ hoặc không tồn tại trong hệ thống.");

        // 7. Tạo Job mới
        var job = new Job
        {
            JobId = Guid.NewGuid().ToString(),
            Title = request.Title,
            Description = request.Description,
            Requirements = request.Requirements,
            Location = request.Location,
            JobType = request.JobType!.Value, // Đã sửa vì JobType trong DTO giờ là nullable
            Experience = request.Experience,
            NumberOfPositions = request.NumberOfPositions,
            SalaryMin = request.SalaryMin,
            SalaryMax = request.SalaryMax,
            Deadline = request.Deadline,
            Status = JobStatus.OPEN,
            CreatedAt = DateTime.UtcNow,
            CategoryId = request.CategoryId,
            RecruiterId = recruiterId,
            CompanyId = recruiter.CompanyId
        };

        _context.Jobs.Add(job);

        // 8. Lưu JobSkills
        foreach (var skillId in request.SkillIds)
        {
            _context.JobSkills.Add(new JobSkill { JobId = job.JobId, SkillId = skillId });
        }

        await _context.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();

        return new JobResponse
        {
            JobId = job.JobId,
            Title = job.Title,
            Status = job.Status.ToString(),
            CreatedAt = job.CreatedAt
        };
    }

    public async Task<JobDetailResponse?> GetJobDetailAsync(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return null;

        var tomorrowUtc = DateTime.UtcNow.Date.AddDays(1);

        var job = await _context.Jobs
            .AsNoTracking()
            .Include(j => j.Company)
            .Include(j => j.JobSkills)
                .ThenInclude(js => js.Skill)
            .FirstOrDefaultAsync(j =>
                j.JobId == jobId &&
                j.Status == JobStatus.OPEN &&
                j.DeletedAtUtc == null &&
                j.Deadline >= tomorrowUtc);

        if (job == null)
            return null;

        return new JobDetailResponse
        {
            JobId = job.JobId,
            CategoryId = job.CategoryId,
            Title = job.Title,
            Description = job.Description,
            Requirements = job.Requirements,
            Location = job.Location,
            JobType = job.JobType.ToString(),
            Experience = job.Experience,
            NumberOfPositions = job.NumberOfPositions,
            SalaryMin = job.SalaryMin,
            SalaryMax = job.SalaryMax,
            Deadline = job.Deadline,
            Status = job.Status.ToString(),
            CreatedAt = job.CreatedAt,

            Company = new JobCompanyResponse
            {
                CompanyId = job.Company.CompanyId,
                Name = job.Company.Name,
                Website = job.Company.Website,
                Address = job.Company.Address,
                Description = job.Company.Description
            },

            Skills = job.JobSkills
                .Select(js => new JobSkillResponse
                {
                    SkillId = js.SkillId,
                    Name = js.Skill.Name
                })
                .OrderBy(s => s.Name)
                .ToList()
        };
    }
    // SCRUM-190: Read owner-only job for editing. Unlike public GET, includes PAUSED/CLOSED/expired.
    public async Task<JobDetailResponse?> GetRecruiterJobDetailAsync(string jobId, string recruiterId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return null;

        var recruiter = await _context.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == recruiterId);

        if (recruiter == null ||
            recruiter.RoleId != "RECRUITER" ||
            recruiter.AccountStatus != AccountStatus.ACTIVE ||
            recruiter.DeletedAtUtc != null)
        {
            throw new UnauthorizedAccessException(
                "Tài khoản không có quyền xem tin tuyển dụng.");
        }

        // A different Recruiter's Job is intentionally indistinguishable from a missing Job.
        var job = await _context.Jobs.AsNoTracking()
            .Include(j => j.Company)
            .Include(j => j.JobSkills).ThenInclude(js => js.Skill)
            .FirstOrDefaultAsync(j => j.JobId == jobId &&
                j.RecruiterId == recruiterId && j.DeletedAtUtc == null);
        if (job == null) return null;

        return new JobDetailResponse
        {
            JobId = job.JobId,
            CategoryId = job.CategoryId,
            Title = job.Title,
            Description = job.Description,
            Requirements = job.Requirements,
            Location = job.Location,
            JobType = job.JobType.ToString(),
            Experience = job.Experience,
            NumberOfPositions = job.NumberOfPositions,
            SalaryMin = job.SalaryMin,
            SalaryMax = job.SalaryMax,
            Deadline = job.Deadline,
            Status = job.Status.ToString(),
            CreatedAt = job.CreatedAt,
            Company = new JobCompanyResponse
            {
                CompanyId = job.Company.CompanyId,
                Name = job.Company.Name,
                Website = job.Company.Website,
                Address = job.Company.Address,
                Description = job.Company.Description
            },
            Skills = job.JobSkills.Select(js => new JobSkillResponse
            {
                SkillId = js.SkillId,
                Name = js.Skill.Name
            }).OrderBy(x => x.Name).ToList()
        };
    }

    public async Task<PagedResult<JobSummaryResponse>> GetMyJobsAsync(string recruiterId, JobStatus? status, int page, int pageSize)
    {
        // 1. Kiểm tra tham số phân trang (Quốc Feedback 1)
        if (page <= 0)
            throw new ArgumentException("Page phải lớn hơn 0.");
        if (pageSize <= 0 || pageSize > 100)
            throw new ArgumentException("PageSize phải nằm trong khoảng từ 1 đến 100.");

        // 2. Kiểm tra tài khoản (Quốc Feedback 2)
        var recruiter = await _context.Users.FirstOrDefaultAsync(u => u.UserId == recruiterId);
        if (recruiter == null ||
            recruiter.RoleId != "RECRUITER" ||
            recruiter.AccountStatus != AccountStatus.ACTIVE ||
            recruiter.DeletedAtUtc != null)
        {
            throw new UnauthorizedAccessException("Tài khoản không hợp lệ, đã bị khóa hoặc không có quyền.");
        }
        long skipLong = ((long)page - 1) * pageSize;

        if (skipLong > int.MaxValue)
            throw new ArgumentException("Page vượt quá giới hạn phân trang.");

        int skip = (int)skipLong;

        // 4. Query
        var query = _context.Jobs
            .Include(j => j.Company)
            .Where(j => j.RecruiterId == recruiterId && j.DeletedAtUtc == null)
            .AsQueryable();

        if (status.HasValue)
            query = query.Where(j => j.Status == status.Value);

        var totalCount = await query.CountAsync();

        var jobs = await query
            .OrderByDescending(j => j.CreatedAt)
            .Skip(skip)
            .Take(pageSize)
            .Select(j => new JobSummaryResponse
            {
                JobId = j.JobId,
                Title = j.Title,
                Status = j.Status.ToString(),
                CompanyName = j.Company.Name,
                Deadline = j.Deadline,
                CreatedAt = j.CreatedAt
            })
            .ToListAsync();

        return new PagedResult<JobSummaryResponse>
        {
            Items = jobs,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<SearchJobsResponse> SearchJobsAsync(
        SearchJobsRequest request)
    {
        // 1. Kiểm tra tham số
        if (request.Page < 0)
            throw new ArgumentException("Page phải >= 0.");

        if (request.Size < 1 || request.Size > 100)
            throw new ArgumentException("Size phải từ 1 đến 100.");

        if (request.SalaryMin < 0)
            throw new ArgumentException("SalaryMin không được âm.");

        if (request.JobType.HasValue &&
            !Enum.IsDefined(typeof(JobType), request.JobType.Value))
            throw new ArgumentException("JobType không hợp lệ.");

        long skipLong = (long)request.Page * request.Size;

        if (skipLong > int.MaxValue)
            throw new ArgumentException("Page vượt giới hạn phân trang.");

        // 2. Chỉ lấy Job công khai, còn hạn
        var tomorrowUtc = DateTime.UtcNow.Date.AddDays(1);

        var query = _context.Jobs
            .AsNoTracking()
            .Where(j =>
                j.Status == JobStatus.OPEN &&
                j.DeletedAtUtc == null &&
                j.Deadline >= tomorrowUtc);

        // 3. Tìm theo tiêu đề hoặc tên công ty
        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var keyword = request.Keyword.Trim().ToLower();

            query = query.Where(j =>
                j.Title.ToLower().Contains(keyword) ||
                j.Company.Name.ToLower().Contains(keyword));
        }

        // 4. Bộ lọc địa điểm
        if (!string.IsNullOrWhiteSpace(request.Location))
        {
            var location = request.Location.Trim().ToLower();

            query = query.Where(j =>
                j.Location.ToLower().Contains(location));
        }

        // 5. Loại công việc
        if (request.JobType.HasValue)
        {
            var type = request.JobType.Value;
            query = query.Where(j => j.JobType == type);
        }

        // 6. Kinh nghiệm
        if (!string.IsNullOrWhiteSpace(request.Experience))
        {
            var experience = request.Experience.Trim().ToLower();

            query = query.Where(j =>
                j.Experience.ToLower().Contains(experience));
        }

        // 7. Lương tối thiểu kỳ vọng
        if (request.SalaryMin.HasValue)
        {
            var min = request.SalaryMin.Value;

            query = query.Where(j =>
                j.SalaryMax.HasValue &&
                j.SalaryMax.Value >= min);
        }

        // 8. Kỹ năng
        if (!string.IsNullOrWhiteSpace(request.SkillId))
        {
            var skillId = request.SkillId.Trim();

            query = query.Where(j =>
                j.JobSkills.Any(js => js.SkillId == skillId));
        }

        // 9. Danh mục
        if (!string.IsNullOrWhiteSpace(request.CategoryId))
        {
            var categoryId = request.CategoryId.Trim();

            query = query.Where(j => j.CategoryId == categoryId);
        }

        // 10. Công ty
        if (!string.IsNullOrWhiteSpace(request.CompanyId))
        {
            var companyId = request.CompanyId.Trim();

            query = query.Where(j => j.CompanyId == companyId);
        }

        // 11. Đếm trước khi phân trang
        var totalItems = await query.CountAsync();

        // 12. Phân trang từ page = 0
        var rows = await query
            .OrderByDescending(j => j.CreatedAt)
            .ThenBy(j => j.JobId)
            .Skip((int)skipLong)
            .Take(request.Size)
            .Select(j => new
            {
                j.JobId,
                j.Title,
                j.CompanyId,
                CompanyName = j.Company.Name,
                j.CategoryId,
                j.Location,
                j.JobType,
                j.Experience,
                j.SalaryMin,
                j.SalaryMax,
                j.Deadline,
                j.CreatedAt
            })
            .ToListAsync();

        var items = rows.Select(j => new SearchJobItemResponse
        {
            JobId = j.JobId,
            Title = j.Title,
            CompanyId = j.CompanyId,
            CompanyName = j.CompanyName,
            CategoryId = j.CategoryId,
            Location = j.Location,
            JobType = j.JobType.ToString(),
            Experience = j.Experience,
            SalaryMin = j.SalaryMin,
            SalaryMax = j.SalaryMax,
            Deadline = j.Deadline,
            CreatedAt = j.CreatedAt
        }).ToList();

        return new SearchJobsResponse
        {
            Items = items,
            Page = request.Page,
            Size = request.Size,
            TotalItems = totalItems
        };
    }

    public async Task<JobResponse> UpdateJobAsync(
        string jobId,
        UpdateJobRequest request,
        string recruiterId)
    {
        // 1. Kiểm tra tài khoản Recruiter
        await using var transaction = _context.Database.IsSqlServer()
            ? await _context.Database.BeginTransactionAsync() : null;
        var recruiter = await UserMutationLock.ForUpdate(_context, recruiterId).AsNoTracking().SingleOrDefaultAsync();
        _requestSession?.Validate(recruiter, recruiterId, "RECRUITER");

        if (recruiter == null ||
            recruiter.RoleId != "RECRUITER" ||
            recruiter.AccountStatus != AccountStatus.ACTIVE ||
            recruiter.DeletedAtUtc != null)
        {
            throw new UnauthorizedAccessException(
                "Tài khoản không có quyền cập nhật Job.");
        }

        // 2. Serialize Update, Apply and Close operations
        // on the same SQL Server Job.
        // Transaction was acquired before the User lock.

        // Acquire the same Job lock used by Apply Job.
        // Preserve SQLite compatibility for existing tests.
        var job = _context.Database.IsSqlServer()
            ? await _context.Jobs
                .FromSqlInterpolated(
                    $"SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [JobId] = {jobId}")
                .Include(j => j.JobSkills)
                .FirstOrDefaultAsync(j => j.DeletedAtUtc == null)
            : await _context.Jobs
                .Include(j => j.JobSkills)
                .FirstOrDefaultAsync(j =>
                    j.JobId == jobId &&
                    j.DeletedAtUtc == null);

        if (job == null)
            throw new KeyNotFoundException(
                "Không tìm thấy Job.");

        // 3. Kiểm tra quyền sở hữu
        if (job.RecruiterId != recruiterId)
            throw new UnauthorizedAccessException(
                "Bạn không có quyền sửa Job này.");

        // 4. Kiểm tra trạng thái hiện tại
        if (job.Status == JobStatus.CLOSED)
            throw new InvalidOperationException(
                "Không thể chỉnh sửa Job đã đóng.");

        if (job.Deadline.Date <= DateTime.UtcNow.Date)
            throw new InvalidOperationException(
                "Không thể chỉnh sửa Job đã hết hạn.");

        // 5. Validate các trường bắt buộc
        if (string.IsNullOrWhiteSpace(request.Title) ||
            string.IsNullOrWhiteSpace(request.Description) ||
            string.IsNullOrWhiteSpace(request.Requirements) ||
            string.IsNullOrWhiteSpace(request.Location) ||
            string.IsNullOrWhiteSpace(request.Experience) ||
            string.IsNullOrWhiteSpace(request.CategoryId))
        {
            throw new ArgumentException(
                "Các trường bắt buộc không được để trống.");
        }

        // 6. Validate loại công việc
        if (!request.JobType.HasValue ||
            !Enum.IsDefined(typeof(JobType), request.JobType.Value))
        {
            throw new ArgumentException(
                "JobType không hợp lệ.");
        }

        // 7. Validate số lượng tuyển dụng
        if (request.NumberOfPositions < 1)
            throw new ArgumentException(
                "Số lượng tuyển dụng phải >= 1.");

        // 8. Validate lương
        if (request.SalaryMin < 0 ||
            request.SalaryMax < 0)
        {
            throw new ArgumentException(
                "Lương không được âm.");
        }

        if (request.SalaryMin.HasValue &&
            request.SalaryMax.HasValue &&
            request.SalaryMax < request.SalaryMin)
        {
            throw new ArgumentException(
                "SalaryMax phải >= SalaryMin.");
        }

        // 9. Validate deadline mới
        if (request.Deadline.Date <= DateTime.UtcNow.Date)
            throw new ArgumentException(
                "Deadline phải lớn hơn ngày hiện tại.");

        // 10. Validate Category
        var categoryExists = await _context.Categories
            .AnyAsync(c => c.CategoryId == request.CategoryId);

        if (!categoryExists)
            throw new ArgumentException(
                "Category không tồn tại.");

        // 11. Validate Skills
        if (request.SkillIds == null ||
            request.SkillIds.Count == 0 ||
            request.SkillIds.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                "Phải chọn ít nhất một Skill hợp lệ.");
        }

        var selectedSkills = request.SkillIds.ToHashSet();

        if (selectedSkills.Count != request.SkillIds.Count)
            throw new ArgumentException(
                "SkillIds không được trùng nhau.");

        var validSkillCount = await _context.Skills
            .CountAsync(s => selectedSkills.Contains(s.SkillId));

        if (validSkillCount != selectedSkills.Count)
            throw new ArgumentException(
                "Có Skill không tồn tại.");

        // 12. Cập nhật các trường được phép
        job.Title = request.Title.Trim();
        job.Description = request.Description;
        job.Requirements = request.Requirements;
        job.Location = request.Location.Trim();
        job.JobType = request.JobType.Value;
        job.Experience = request.Experience;
        job.NumberOfPositions = request.NumberOfPositions;
        job.SalaryMin = request.SalaryMin;
        job.SalaryMax = request.SalaryMax;
        job.Deadline = request.Deadline;
        job.CategoryId = request.CategoryId;

        // Không thay đổi RecruiterId, CompanyId, Status

        // 13. Đồng bộ JobSkills
        var existingSkills = job.JobSkills
            .Select(js => js.SkillId)
            .ToHashSet();

        var skillsToRemove = job.JobSkills
            .Where(js => !selectedSkills.Contains(js.SkillId))
            .ToList();

        _context.JobSkills.RemoveRange(skillsToRemove);

        foreach (var skillId in selectedSkills)
        {
            if (!existingSkills.Contains(skillId))
            {
                _context.JobSkills.Add(new JobSkill
                {
                    JobId = job.JobId,
                    SkillId = skillId
                });
            }
        }

        // 14. Save Job and JobSkills atomically.
        await _context.SaveChangesAsync();

        // Release the SQL Server Job lock only after
        // all changes have been committed successfully.
        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }

        return new JobResponse
        {
            JobId = job.JobId,
            Title = job.Title,
            Status = job.Status.ToString(),
            CreatedAt = job.CreatedAt
        };
    }
}
