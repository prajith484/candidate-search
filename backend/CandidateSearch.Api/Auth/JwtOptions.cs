namespace CandidateSearch.Api.Auth;

public class JwtOptions
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = "";
    public string Audience { get; set; } = "";
    public string SigningKey { get; set; } = "";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 7;
}

/// <summary>Claim names used in our access tokens (kept short and explicit; inbound claim mapping is disabled).</summary>
public static class JwtClaims
{
    public const string Subject = "sub";   // candidate id
    public const string TenantId = "tid";  // tenant id
    public const string Email = "email";
}
