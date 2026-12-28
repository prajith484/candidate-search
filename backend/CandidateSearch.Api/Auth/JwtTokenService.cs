using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CandidateSearch.Api.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CandidateSearch.Api.Auth;

public sealed record AccessToken(string Value, int ExpiresInSeconds);

public sealed record NewRefreshToken(string Token, string Hash, DateTime ExpiresAt);

/// <summary>Creates JWT access tokens and opaque, single-use refresh tokens.</summary>
public sealed class JwtTokenService
{
    private readonly JwtOptions _options;
    private readonly SigningCredentials _signingCredentials;
    private readonly JsonWebTokenHandler _handler = new();

    public JwtTokenService(IOptions<JwtOptions> options)
    {
        _options = options.Value;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey));
        _signingCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
    }

    public AccessToken CreateAccessToken(Candidate candidate, DateTime now)
    {
        var expires = now.AddMinutes(_options.AccessTokenMinutes);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(JwtClaims.Subject, candidate.Id.ToString(CultureInfo.InvariantCulture)),
                new Claim(JwtClaims.TenantId, candidate.TenantId.ToString()),
                new Claim(JwtClaims.Email, candidate.Email),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            }),
            NotBefore = now,
            IssuedAt = now,
            Expires = expires,
            SigningCredentials = _signingCredentials,
        };

        // The token's exp is (now + AccessTokenMinutes), so exp - iat equals the seconds reported here.
        var value = _handler.CreateToken(descriptor);
        return new AccessToken(value, _options.AccessTokenMinutes * 60);
    }

    public NewRefreshToken CreateRefreshToken(Guid tenantId, DateTime now)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        // Format: "<tenantId without dashes>.<random secret>". The tenant prefix only tells the
        // server which tenant to scope the database transaction to before looking up the hash.
        var token = $"{tenantId:N}.{secret}";
        return new NewRefreshToken(token, HashToken(token), now.AddDays(_options.RefreshTokenDays));
    }

    /// <summary>Only the SHA-256 hash of a refresh token is stored in the database.</summary>
    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static bool TryGetTenantId(string? token, out Guid tenantId)
    {
        tenantId = Guid.Empty;
        if (string.IsNullOrEmpty(token)) return false;

        var separator = token.IndexOf('.');
        if (separator <= 0 || separator == token.Length - 1) return false;

        return Guid.TryParseExact(token[..separator], "N", out tenantId);
    }
}
