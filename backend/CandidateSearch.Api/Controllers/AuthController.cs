using CandidateSearch.Api.Auth;
using CandidateSearch.Api.Data;
using CandidateSearch.Api.Dtos;
using CandidateSearch.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CandidateSearch.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly AuthService _auth;
    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;

    public AuthController(AuthService auth, AppDbContext db, CurrentUser currentUser)
    {
        _auth = auth;
        _db = db;
        _currentUser = currentUser;
    }

    /// <summary>Creates an account in the tenant identified by the invite code.</summary>
    [HttpPost("register")]
    [ProducesResponseType(typeof(RegisterResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ValidationErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken ct)
    {
        var outcome = await _auth.RegisterAsync(request, ct);
        return StatusCode(outcome.StatusCode, outcome.Body);
    }

    /// <summary>Returns a JWT access token, its lifetime in seconds, and a rotating refresh token.</summary>
    [HttpPost("login")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken ct)
    {
        var outcome = await _auth.LoginAsync(request, ct);
        return StatusCode(outcome.StatusCode, outcome.Body);
    }

    /// <summary>Exchanges a refresh token for a new access token and a new refresh token. The old refresh token is revoked.</summary>
    [HttpPost("refresh")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Refresh(RefreshRequest request, CancellationToken ct)
    {
        var outcome = await _auth.RefreshAsync(request, ct);
        return StatusCode(outcome.StatusCode, outcome.Body);
    }

    /// <summary>Revokes a refresh token. Always answers 204 so it does not reveal whether the token existed.</summary>
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(LogoutRequest request, CancellationToken ct)
    {
        await _auth.LogoutAsync(request, ct);
        return NoContent();
    }

    /// <summary>Returns the caller's own account. Protected by JWT; useful for checking that a token works.</summary>
    [Authorize]
    [HttpGet("me")]
    [ProducesResponseType(typeof(MeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var candidateId = _currentUser.CandidateId;
        if (candidateId is null) return Unauthorized(new ErrorResponse("Unauthorized."));

        // The query filter (tenant from the JWT) and PostgreSQL RLS both apply to this query.
        var me = await _db.Candidates
            .Where(c => c.Id == candidateId.Value)
            .Select(c => new MeResponse(c.Id, c.Email, c.TenantId))
            .SingleOrDefaultAsync(ct);

        return me is null ? Unauthorized(new ErrorResponse("Unauthorized.")) : Ok(me);
    }
}
