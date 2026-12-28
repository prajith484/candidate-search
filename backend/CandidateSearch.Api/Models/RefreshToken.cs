namespace CandidateSearch.Api.Models;

/// <summary>
/// Opaque refresh token issued alongside the JWT. Only the SHA-256 hash is stored.
/// </summary>
public class RefreshToken
{
    public long Id { get; set; }
    public Guid TenantId { get; set; }
    public long CandidateId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    public Candidate? Candidate { get; set; }
}
