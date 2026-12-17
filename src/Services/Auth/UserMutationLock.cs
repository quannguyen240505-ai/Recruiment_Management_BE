using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Auth;

// SQL Server proof of the shared User-first protocol; no transaction ownership here.
public static class UserMutationLock
{
    public static IQueryable<User> ForUpdate(AppDbContext db, string userId)
    {
        if (!db.Database.IsSqlServer()) return db.Users.Where(u => u.UserId == userId);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("User mutation lock requires an active transaction.");
        return db.Users.FromSqlInterpolated($"SELECT * FROM [Users] WITH (UPDLOCK, HOLDLOCK) WHERE [UserId] = {userId}");
    }
}