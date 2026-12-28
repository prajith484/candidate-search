using System.Security.Claims;

namespace CandidateSearch.Api.Auth;

/// <summary>Reads the caller's identity from the validated JWT claims ("sub" = candidate id, "tid" = tenant id).</summary>
public sealed class CurrentUser
{
    private readonly IHttpContextAccessor _http;

    public CurrentUser(IHttpContextAccessor http)
    {
        _http = http;
    }

    public long? CandidateId
    {
        get
        {
            var raw = _http.HttpContext?.User.FindFirstValue(JwtClaims.Subject);
            return long.TryParse(raw, out var id) ? id : null;
        }
    }

    public Guid? TenantId
    {
        get
        {
            var raw = _http.HttpContext?.User.FindFirstValue(JwtClaims.TenantId);
            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }
}
