
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Services.Auth;

public class JwtTokenService
{
    private readonly IConfiguration _configuration;
    internal const string PasswordSessionClaim = "password_session";
    internal const string AuthVersionClaim = "auth_version";

    // Domain-separated keyed digest; never put the password hash itself in the JWT.
    internal static string CreatePasswordSession(User user, string key)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(new string?[]
        {
            "Recruitment.PasswordSession.v1", user.UserId, user.PasswordHash
        });
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), input));
    }

    public JwtTokenService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public (string AccessToken, DateTime ExpiresAtUtc) CreateToken(User user)
    {
        var key = _configuration["Jwt:Key"];

        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("JWT Key is not configured.");

        var expiresAt = DateTime.UtcNow.AddHours(1);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.UserId),
            new Claim(JwtRegisteredClaimNames.UniqueName, user.Username),
            new Claim(ClaimTypes.Role, user.RoleId),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(PasswordSessionClaim, CreatePasswordSession(user, key)),
            new Claim(AuthVersionClaim, user.AuthVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)
        };

        var securityKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(key));

        var credentials = new SigningCredentials(
            securityKey, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _configuration["Jwt:Issuer"],
            audience: _configuration["Jwt:Audience"],
            claims: claims,
            expires: expiresAt,
            signingCredentials: credentials);

        return (
            new JwtSecurityTokenHandler().WriteToken(token),
            expiresAt
        );
    }
}
