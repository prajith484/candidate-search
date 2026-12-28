namespace CandidateSearch.Api.Models;

/// <summary>
/// Single table for both login credentials and the candidate profile.
/// Profile columns are nullable because registration only collects email, password and invite code:
/// accounts created through /register have no profile details until data is imported or updated.
/// </summary>
public class Candidate
{
    public long Id { get; set; }
    public Guid TenantId { get; set; }

    // Credentials
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";

    // Profile
    public string? Name { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? Gender { get; set; }
    public string? Location { get; set; }
    public string? Education { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    public Tenant? Tenant { get; set; }
    public List<RefreshToken> RefreshTokens { get; set; } = [];
}
