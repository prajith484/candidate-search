namespace CandidateSearch.Api.Data;

/// <summary>
/// The tenant + candidate for the current request, taken from the JWT.
/// TenantId stays null until something sets it (for example right after login
/// resolves which tenant an email belongs to). While it is null, the EF global
/// query filters and RLS settings match no rows.
/// </summary>
public class TenantContext
{
    public Guid? TenantId { get; set; }
    public long? CandidateId { get; set; }
}
