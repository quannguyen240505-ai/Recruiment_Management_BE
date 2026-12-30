using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Auth;

public sealed class MutationSessionInvalidException : UnauthorizedAccessException
{
    public MutationSessionInvalidException() : base("Session is invalid. Please sign in again.") { }
}

// Reads only the authenticated server-side principal, never body or query parameters.
// The caller must acquire the User lock before invoking this check.
public sealed class RequestMutationSession(IHttpContextAccessor accessor, IConfiguration configuration)
{
    public void Validate(User? user, string actorId, string requiredRole)
    {
        var principal = accessor.HttpContext?.User;
        var id = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal?.FindFirst("sub")?.Value;
        var role = principal?.FindFirst(ClaimTypes.Role)?.Value;
        var version = principal?.FindFirst(JwtTokenService.AuthVersionClaim)?.Value;
        var stamp = principal?.FindFirst(JwtTokenService.PasswordSessionClaim)?.Value;
        var key = configuration["Jwt:Key"];
        if (principal?.Identity?.IsAuthenticated != true || user is null ||
            !string.Equals(id, actorId, StringComparison.Ordinal) ||
            !string.Equals(user.UserId, actorId, StringComparison.Ordinal) ||
            !string.Equals(role, requiredRole, StringComparison.Ordinal) ||
            !string.Equals(user.RoleId, requiredRole, StringComparison.Ordinal) ||
            user.AccountStatus != AccountStatus.ACTIVE || user.DeletedAtUtc != null ||
            !long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var expected) ||
            expected != user.AuthVersion || string.IsNullOrWhiteSpace(stamp) || string.IsNullOrWhiteSpace(key) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stamp),
                Encoding.UTF8.GetBytes(JwtTokenService.CreatePasswordSession(user, key))))
            throw new MutationSessionInvalidException();
    }
}