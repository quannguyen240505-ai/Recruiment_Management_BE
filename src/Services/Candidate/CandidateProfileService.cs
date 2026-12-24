using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Dtos.Candidate;
using Recruitment.Api.Entities;
using Recruitment.Api.Services.Auth;
using Microsoft.EntityFrameworkCore.Storage;

namespace Recruitment.Api.Services.Candidate;

public sealed class CandidateProfileException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed class CandidateProfileService(AppDbContext db, RequestMutationSession? requestSession = null)
{
    // The service owns the transaction; do not nest a transaction inside ReplaceSkills.
    private async Task<IDbContextTransaction?> BeginSqlMutationAsync(CancellationToken ct) =>
        db.Database.IsSqlServer() ? await db.Database.BeginTransactionAsync(ct) : null;

    private async Task ValidateMutationOwnerAsync(string userId, CancellationToken ct)
    {
        var actor = await UserMutationLock.ForUpdate(db, userId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (requestSession is not null)
            requestSession.Validate(actor, userId, "CANDIDATE");
        else if (actor is null || actor.RoleId != "CANDIDATE" ||
                 actor.AccountStatus != AccountStatus.ACTIVE || actor.DeletedAtUtc != null)
            throw new CandidateProfileException(403, "FORBIDDEN", "Account cannot access candidate profiles.");
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static CandidateProfileException Missing() => new(404, "RESOURCE_NOT_FOUND", "Profile or resource was not found.");
    private static CandidateProfileException Duplicate() => new(409, "PROFILE_ALREADY_EXISTS", "Profile already exists.");
    private static void Validate(object request) => Validator.ValidateObject(request, new ValidationContext(request), true);

    private async Task<User> GetOwner(string userId, CancellationToken ct) =>
        await db.Users.SingleOrDefaultAsync(u => u.UserId == userId && u.RoleId == "CANDIDATE"
            && u.AccountStatus == AccountStatus.ACTIVE && u.DeletedAtUtc == null, ct)
        ?? throw new CandidateProfileException(403, "FORBIDDEN", "Account cannot access candidate profiles.");

    private async Task<CandidateProfile> Load(string userId, CancellationToken ct)
    {
        await GetOwner(userId, ct);
        return await db.CandidateProfiles.Include(p => p.User).Include(p => p.Educations)
            .Include(p => p.Experiences).Include(p => p.Skills).ThenInclude(s => s.Skill)
            .AsSplitQuery().SingleOrDefaultAsync(p => p.UserId == userId, ct) ?? throw Missing();
    }

    private static EducationResponse Map(Education e) => new(e.EducationId, e.SchoolName, e.Degree,
        e.Major, e.StartDate, e.EndDate, e.Description);
    private static ExperienceResponse Map(Experience e) => new(e.ExperienceId, e.CompanyName,
        e.JobTitle, e.StartDate, e.EndDate, e.Description);
    private static CandidateSkillResponse Map(CandidateSkill s) => new(s.SkillId, s.Skill.Name, s.Proficiency);
    private static ProfileResponse Map(CandidateProfile p) => new(p.CandidateProfileId, p.User.FullName,
        p.User.Email, p.User.PhoneNumber, p.DateOfBirth, p.Location, p.Headline, p.Summary,
        p.AvatarUrl, p.CreatedAtUtc, p.UpdatedAtUtc,
        p.Educations.OrderBy(e => e.EducationId).Select(Map).ToArray(),
        p.Experiences.OrderBy(e => e.ExperienceId).Select(Map).ToArray(),
        p.Skills.OrderBy(s => s.SkillId).Select(Map).ToArray());

    private static void Apply(CandidateProfile p, ProfileRequest r)
    {
        p.User.FullName = r.FullName.Trim();
        p.User.PhoneNumber = Clean(r.Phone);
        p.User.UpdatedAtUtc = DateTime.UtcNow;
        p.DateOfBirth = r.DateOfBirth;
        p.Location = Clean(r.Location);
        p.Headline = Clean(r.Headline);
        p.Summary = Clean(r.Summary);
    }
    private static void Touch(CandidateProfile p) => p.UpdatedAtUtc = DateTime.UtcNow;

    public async Task<ProfileResponse> GetAsync(string userId, CancellationToken ct) => Map(await Load(userId, ct));

    public async Task<ProfileResponse> CreateAsync(string userId, ProfileRequest request, CancellationToken ct)
    {
        Validate(request);
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var owner = await GetOwner(userId, ct);
        if (await db.CandidateProfiles.AnyAsync(p => p.UserId == userId, ct)) throw Duplicate();
        var p = new CandidateProfile { UserId = userId, User = owner };
        Apply(p, request);
        db.CandidateProfiles.Add(p);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // The unique index also protects simultaneous create requests.
            db.ChangeTracker.Clear();
            if (await db.CandidateProfiles.AnyAsync(x => x.UserId == userId, ct)) throw Duplicate();
            throw;
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Map(p);
    }

    public async Task<ProfileResponse> UpdateAsync(string userId, ProfileRequest request, CancellationToken ct)
    {
        Validate(request);
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var p = await Load(userId, ct);
        Apply(p, request);
        Touch(p);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Map(p);
    }

    private static void Apply(Education e, EducationRequest r)
    {
        e.SchoolName = r.SchoolName.Trim(); e.Degree = Clean(r.Degree); e.Major = Clean(r.Major);
        e.StartDate = r.StartDate!.Value; e.EndDate = r.EndDate; e.Description = Clean(r.Description);
    }
    private static void Apply(Experience e, ExperienceRequest r)
    {
        e.CompanyName = r.CompanyName.Trim(); e.JobTitle = r.JobTitle.Trim();
        e.StartDate = r.StartDate!.Value; e.EndDate = r.EndDate; e.Description = Clean(r.Description);
    }

    public async Task<EducationResponse> SaveEducationAsync(string userId, long? id, EducationRequest r, CancellationToken ct)
    {
        Validate(r);
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var p = await Load(userId, ct);
        var e = id.HasValue ? p.Educations.SingleOrDefault(x => x.EducationId == id.Value) ?? throw Missing()
            : new Education { CandidateProfileId = p.CandidateProfileId };
        Apply(e, r);
        if (!id.HasValue) db.Educations.Add(e);
        Touch(p);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Map(e);
    }

    public async Task DeleteEducationAsync(string userId, long id, CancellationToken ct)
    {
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var p = await Load(userId, ct);
        var e = p.Educations.SingleOrDefault(x => x.EducationId == id) ?? throw Missing();
        db.Educations.Remove(e); Touch(p); await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    public async Task<ExperienceResponse> SaveExperienceAsync(string userId, long? id, ExperienceRequest r, CancellationToken ct)
    {
        Validate(r);
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var p = await Load(userId, ct);
        var e = id.HasValue ? p.Experiences.SingleOrDefault(x => x.ExperienceId == id.Value) ?? throw Missing()
            : new Experience { CandidateProfileId = p.CandidateProfileId };
        Apply(e, r);
        if (!id.HasValue) db.Experiences.Add(e);
        Touch(p);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return Map(e);
    }

    public async Task DeleteExperienceAsync(string userId, long id, CancellationToken ct)
    {
        await using var transaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        var p = await Load(userId, ct);
        var e = p.Experiences.SingleOrDefault(x => x.ExperienceId == id) ?? throw Missing();
        db.Experiences.Remove(e); Touch(p); await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<CandidateSkillResponse>> ReplaceSkillsAsync(string userId, ReplaceSkillsRequest r, CancellationToken ct)
    {
        Validate(r);
        await using var sqlTransaction = await BeginSqlMutationAsync(ct);
        await ValidateMutationOwnerAsync(userId, ct);
        await GetOwner(userId, ct);
        var requested = r.Skills!;
        var desired = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in requested)
        {
            if (item is null) throw new ValidationException("Skill entries cannot be null.");
            Validate(item);
            if (!desired.TryAdd(item.SkillId.Trim(), Clean(item.Proficiency)))
                throw new ValidationException("Duplicate skillId.");
        }
        var ids = desired.Keys.ToArray();
        var available = ids.Length == 0 ? new List<Skill>() : await db.Skills.Where(s => ids.Contains(s.SkillId)).ToListAsync(ct);
        var catalog = available.ToDictionary(s => s.SkillId, StringComparer.OrdinalIgnoreCase);
        if (ids.Any(id => !catalog.ContainsKey(id))) throw new ValidationException("Unknown skillId.");
        // Acquire the profile row's write lock before reading/changing its skills.
        // Every replacement uses the same lock order; the last committed request wins.
        await using var transaction = sqlTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var updated = await db.CandidateProfiles.Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.UpdatedAtUtc, (DateTime?)DateTime.UtcNow), ct);
        if (updated != 1) throw Missing();

        var profileId = await db.CandidateProfiles.AsNoTracking().Where(p => p.UserId == userId)
            .Select(p => p.CandidateProfileId).SingleAsync(ct);
        // Replace the entire set atomically, without using a stale tracked collection.
        await db.CandidateSkills.Where(s => s.CandidateProfileId == profileId).ExecuteDeleteAsync(ct);
        db.CandidateSkills.AddRange(available.Select(skill => new CandidateSkill
        {
            CandidateProfileId = profileId,
            SkillId = skill.SkillId,
            Proficiency = desired[skill.SkillId]
        }));
        await db.SaveChangesAsync(ct);
        var result = await db.CandidateSkills.AsNoTracking().Where(s => s.CandidateProfileId == profileId)
            .OrderBy(s => s.SkillId).Select(s => new CandidateSkillResponse(s.SkillId, s.Skill.Name, s.Proficiency)).ToListAsync(ct);
        await (sqlTransaction ?? transaction!).CommitAsync(ct);
        return result;
    }

    public async Task<IReadOnlyList<SkillResponse>> SearchSkillsAsync(string? query, CancellationToken ct, int limit = 50)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var q = db.Skills.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query)) { var term = query.Trim(); q = q.Where(s => s.Name.Contains(term)); }
        return await q.OrderBy(s => s.Name).ThenBy(s => s.SkillId).Take(limit)
            .Select(s => new SkillResponse(s.SkillId, s.Name)).ToListAsync(ct);
    }
}
