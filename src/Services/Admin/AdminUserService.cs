using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Admin;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;

namespace Recruitment.Api.Services.Admin;

public sealed class AdminUserConflictException(string message) : Exception(message) { }

public sealed class AdminUserService(AppDbContext db, TimeProvider clock)
{
    public Task<bool> IsActiveAdminAsync(string actorId, CancellationToken ct = default) =>
        db.Users.AsNoTracking().AnyAsync(u => u.UserId == actorId && u.RoleId == "ADMIN" &&
            u.AccountStatus == AccountStatus.ACTIVE && u.DeletedAtUtc == null, ct);

    private IQueryable<User> Visible => db.Users.AsNoTracking().Where(u => u.DeletedAtUtc == null);

    private static IQueryable<AdminUserResponse> Project(IQueryable<User> query) => query.Select(u =>
        new AdminUserResponse(u.UserId, u.Username, u.Email, u.FullName, u.RoleId,
            u.AccountStatus.ToString(), u.CompanyId, u.Company == null ? null : u.Company.Name,
            u.AuthVersion, u.CreatedAtUtc, u.UpdatedAtUtc));

    private static AdminUserResponse Utc(AdminUserResponse row) => row with
    {
        CreatedAtUtc = DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc),
        UpdatedAtUtc = row.UpdatedAtUtc is DateTime updated ? DateTime.SpecifyKind(updated, DateTimeKind.Utc) : null
    };

    public async Task<AdminUserListResponse> ListAsync(string? search, string? role, string? accountStatus,
        int page, int pageSize, CancellationToken ct = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100) throw new ArgumentException("Invalid pagination.");
        var query = Visible;
        search = search?.Trim();
        if (search?.Length > 200) throw new ArgumentException("Search is too long.");
        if (!string.IsNullOrEmpty(search))
        {
            var term = search.ToLowerInvariant();
            query = query.Where(u => u.Username.ToLower().Contains(term) ||
                u.Email.ToLower().Contains(term) || u.FullName.ToLower().Contains(term));
        }
        role = role?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(role))
        {
            if (role is not ("ADMIN" or "CANDIDATE" or "RECRUITER")) throw new ArgumentException("Invalid role.");
            query = query.Where(u => u.RoleId == role);
        }
        accountStatus = accountStatus?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(accountStatus))
        {
            var status = ParseStatus(accountStatus, allowDisabled: true);
            query = query.Where(u => u.AccountStatus == status);
        }
        var count = await query.CountAsync(ct);
        var offset = ((long)page - 1) * pageSize;
        if (offset >= count) return new(Array.Empty<AdminUserResponse>(), page, pageSize, count);
        var rows = await Project(query.OrderByDescending(u => u.CreatedAtUtc).ThenBy(u => u.UserId)
            .Skip((int)offset).Take(pageSize)).ToListAsync(ct);
        return new(rows.Select(Utc).ToArray(), page, pageSize, count);
    }

    public async Task<AdminUserResponse?> DetailAsync(string userId, CancellationToken ct = default)
    {
        var row = await Project(Visible.Where(u => u.UserId == userId)).SingleOrDefaultAsync(ct);
        return row is null ? null : Utc(row);
    }

    public async Task<AdminUserResponse?> ChangeStatusAsync(string actorId, string userId,
        ChangeAccountStatusRequest request, CancellationToken ct = default)
    {
        if (!await IsActiveAdminAsync(actorId, ct)) throw new UnauthorizedAccessException();
        var desired = ParseStatus(request.AccountStatus, allowDisabled: false);
        if (request.ExpectedAuthVersion is not long expected || expected < 0)
            throw new ArgumentException("expectedAuthVersion is required and must be nonnegative.");
        await using var transaction = db.Database.IsSqlServer()
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var user = await UserMutationLock.ForUpdate(db, userId).Include(u => u.Company)
            .SingleOrDefaultAsync(u => u.DeletedAtUtc == null, ct);
        if (user is null) return null;
        if (user.UserId == actorId || user.RoleId is not ("CANDIDATE" or "RECRUITER") ||
            user.AccountStatus is not (AccountStatus.ACTIVE or AccountStatus.LOCKED))
            throw new AdminUserConflictException("This account cannot be managed.");
        if (user.AuthVersion != expected) throw new AdminUserConflictException("Account changed. Refresh and retry.");
        if (user.AccountStatus != desired)
        {
            if (user.AuthVersion == long.MaxValue) throw new AdminUserConflictException("Account version exhausted.");
            user.AccountStatus = desired;
            user.AuthVersion++;
            user.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(user).State = EntityState.Detached;
                throw new AdminUserConflictException("Account changed. Refresh and retry.");
            }
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Utc(new(user.UserId, user.Username, user.Email, user.FullName, user.RoleId,
            user.AccountStatus.ToString(), user.CompanyId, user.Company?.Name, user.AuthVersion,
            user.CreatedAtUtc, user.UpdatedAtUtc));
    }

    public async Task<AdminUserResponse?> ChangeRoleAsync(string actorId, string userId,
        ChangeUserRoleRequest request, CancellationToken ct = default)
    {
        if (!await IsActiveAdminAsync(actorId, ct)) throw new UnauthorizedAccessException();
        var desired = request.Role?.Trim().ToUpperInvariant();
        if (desired is not ("CANDIDATE" or "RECRUITER")) throw new ArgumentException("Invalid assignable role.");
        if (request.ExpectedAuthVersion is not long expected || expected < 0)
            throw new ArgumentException("expectedAuthVersion is required and must be nonnegative.");
        var companyId = request.CompanyId?.Trim();
        if (desired == "RECRUITER" && (string.IsNullOrWhiteSpace(companyId) || companyId.Length > 450))
            throw new ArgumentException("A valid companyId is required for RECRUITER.");
        if (desired == "CANDIDATE" && !string.IsNullOrEmpty(companyId))
            throw new ArgumentException("CANDIDATE must not have a companyId.");

        await using var transaction = db.Database.IsSqlServer()
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var user = await UserMutationLock.ForUpdate(db, userId).Include(u => u.Company)
            .SingleOrDefaultAsync(u => u.DeletedAtUtc == null, ct);
        if (user is null) return null;
        if (user.UserId == actorId || user.RoleId is not ("CANDIDATE" or "RECRUITER") ||
            user.AccountStatus != AccountStatus.ACTIVE)
            throw new AdminUserConflictException("This account cannot change role.");
        if (user.AuthVersion != expected) throw new AdminUserConflictException("Account changed. Refresh and retry.");

        Company? company = null;
        if (desired == "RECRUITER")
        {
            company = await db.Companies.SingleOrDefaultAsync(c => c.CompanyId == companyId, ct);
            if (company is null) throw new ArgumentException("Invalid companyId.");
        }
        if (user.RoleId == desired)
        {
            // Company reassignment is not a role change; preserve existing ownership.
            if (user.CompanyId != company?.CompanyId)
                throw new AdminUserConflictException("Company reassignment is not supported.");
        }
        else
        {
            // Conservative policy, pending team sign-off. Include soft-deleted historical rows.
            if (user.RoleId == "CANDIDATE" && (
                await db.Applications.AnyAsync(a => a.CandidateId == user.UserId, ct) ||
                await db.CandidateCvs.AnyAsync(c => c.UserId == user.UserId, ct) ||
                await db.CandidateProfiles.AnyAsync(p => p.UserId == user.UserId, ct) ||
                await db.FavoriteJobs.AnyAsync(f => f.CandidateId == user.UserId, ct)))
                throw new AdminUserConflictException("Candidate has existing or historical data.");
            if (user.RoleId == "RECRUITER" && await db.Jobs.AnyAsync(j => j.RecruiterId == user.UserId, ct))
                throw new AdminUserConflictException("Recruiter has existing or historical jobs.");
            if (user.AuthVersion == long.MaxValue) throw new AdminUserConflictException("Account version exhausted.");
            user.RoleId = desired;
            user.Company = company;
            user.CompanyId = company?.CompanyId;
            user.AuthVersion++;
            user.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(user).State = EntityState.Detached;
                throw new AdminUserConflictException("Account changed. Refresh and retry.");
            }
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Utc(new(user.UserId, user.Username, user.Email, user.FullName, user.RoleId,
            user.AccountStatus.ToString(), user.CompanyId, user.Company?.Name, user.AuthVersion,
            user.CreatedAtUtc, user.UpdatedAtUtc));
    }

    private static AccountStatus ParseStatus(string? value, bool allowDisabled) => value?.Trim().ToUpperInvariant() switch
    {
        "ACTIVE" => AccountStatus.ACTIVE,
        "LOCKED" => AccountStatus.LOCKED,
        "DISABLED" when allowDisabled => AccountStatus.DISABLED,
        _ => throw new ArgumentException("Invalid accountStatus.")
    };
}
