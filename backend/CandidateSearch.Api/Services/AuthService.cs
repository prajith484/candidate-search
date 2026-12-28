using System.Text;
using System.Text.RegularExpressions;
using CandidateSearch.Api.Auth;
using CandidateSearch.Api.Data;
using CandidateSearch.Api.Dtos;
using CandidateSearch.Api.Models;
using CandidateSearch.Api.Validation;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CandidateSearch.Api.Services;

public sealed record AuthOutcome(int StatusCode, object Body)
{
    public static AuthOutcome Ok(object body) => new(StatusCodes.Status200OK, body);
    public static AuthOutcome Created(object body) => new(StatusCodes.Status201Created, body);
    public static AuthOutcome BadRequest(ValidationErrors errors) =>
        new(StatusCodes.Status400BadRequest, new ValidationErrorResponse(errors.ToDictionary()));
    public static AuthOutcome Conflict(string field, string message)
    {
        var errors = new ValidationErrors();
        errors.Add(field, message);
        return new AuthOutcome(StatusCodes.Status409Conflict, new ValidationErrorResponse(errors.ToDictionary()));
    }
}

public sealed class AuthService
{
    private const int PasswordWorkFactor = 12;

    private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    // A real bcrypt hash used only so that an unknown email takes as long as a wrong password.
    private static readonly string DummyHash =
        BCrypt.Net.BCrypt.HashPassword("timing-equalisation-only", PasswordWorkFactor);

    private readonly AppDbContext _db;
    private readonly TenantScope _scope;
    private readonly JwtTokenService _tokens;

    public AuthService(AppDbContext db, TenantScope scope, JwtTokenService tokens)
    {
        _db = db;
        _scope = scope;
        _tokens = tokens;
    }

    public async Task<AuthOutcome> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var email = NormalizeEmail(request.Email);
        if (email.Length == 0) errors.Add("email", "Email is required.");
        else if (email.Length > 254 || !EmailPattern.IsMatch(email)) errors.Add("email", "Enter a valid email address.");

        ValidatePassword(request.Password, errors);

        var inviteCode = request.InviteCode?.Trim().ToUpperInvariant() ?? "";
        if (inviteCode.Length == 0) errors.Add("inviteCode", "Invite code is required.");

        if (errors.HasErrors) return AuthOutcome.BadRequest(errors);

        var tenant = await _db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.InviteCode == inviteCode, ct);
        if (tenant is null)
        {
            errors.Add("inviteCode", "Invite code is not valid.");
            return AuthOutcome.BadRequest(errors);
        }

        if (await FindTenantByEmailAsync(email, ct) is not null)
        {
            return AuthOutcome.Conflict("email", "Email is already taken.");
        }

        var passwordHash = BCrypt.Net.BCrypt.HashPassword(request.Password!, PasswordWorkFactor);

        await using var transaction = await _scope.BeginAsync(tenant.Id, ct);
        var candidate = new Candidate
        {
            TenantId = tenant.Id,
            Email = email,
            PasswordHash = passwordHash,
            CreatedAt = DateTime.UtcNow,
        };
        _db.Candidates.Add(candidate);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two registrations with the same email raced; the unique index decided the winner.
            await transaction.RollbackAsync(ct);
            return AuthOutcome.Conflict("email", "Email is already taken.");
        }

        await transaction.CommitAsync(ct);
        return AuthOutcome.Created(new RegisterResponse(candidate.Id, candidate.Email));
    }

    public async Task<AuthOutcome> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var email = NormalizeEmail(request.Email);
        if (email.Length == 0) errors.Add("email", "Email is required.");
        if (string.IsNullOrEmpty(request.Password)) errors.Add("password", "Password is required.");
        if (errors.HasErrors) return AuthOutcome.BadRequest(errors);

        var tenantId = await FindTenantByEmailAsync(email, ct);
        if (tenantId is null)
        {
            // Spend the same bcrypt time as a real check so the response does not reveal whether the email exists.
            BCrypt.Net.BCrypt.Verify(request.Password, DummyHash);
            return InvalidCredentials();
        }

        await using var transaction = await _scope.BeginAsync(tenantId.Value, ct);
        var candidate = await _db.Candidates.SingleOrDefaultAsync(c => c.Email == email, ct);
        if (candidate is null || !PasswordMatches(request.Password, candidate.PasswordHash))
        {
            return InvalidCredentials();
        }

        var now = DateTime.UtcNow;
        candidate.LastLoginAt = now;
        var response = IssueTokens(candidate, now);

        // One SaveChanges writes both the login timestamp and the new refresh token row.
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return AuthOutcome.Ok(response);
    }

    public async Task<AuthOutcome> RefreshAsync(RefreshRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            var errors = new ValidationErrors();
            errors.Add("refreshToken", "Refresh token is required.");
            return AuthOutcome.BadRequest(errors);
        }

        if (!JwtTokenService.TryGetTenantId(request.RefreshToken, out var tenantId))
        {
            return InvalidRefreshToken();
        }

        var tokenHash = JwtTokenService.HashToken(request.RefreshToken);
        var now = DateTime.UtcNow;

        await using var transaction = await _scope.BeginAsync(tenantId, ct);
        var stored = await _db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == tokenHash, ct);
        if (stored is null || stored.ExpiresAt <= now)
        {
            return InvalidRefreshToken();
        }

        // Single use: revoke only if still active. Concurrent refreshes with the same token race
        // on this UPDATE and at most one of them can change the row.
        var revoked = await _db.RefreshTokens
            .Where(t => t.Id == stored.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAt, now), ct);
        if (revoked != 1)
        {
            return InvalidRefreshToken();
        }

        var candidate = await _db.Candidates.SingleOrDefaultAsync(c => c.Id == stored.CandidateId, ct);
        if (candidate is null)
        {
            return InvalidRefreshToken();
        }

        var response = IssueTokens(candidate, now);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return AuthOutcome.Ok(response);
    }

    public async Task LogoutAsync(LogoutRequest request, CancellationToken ct)
    {
        if (!JwtTokenService.TryGetTenantId(request.RefreshToken, out var tenantId)) return;

        var tokenHash = JwtTokenService.HashToken(request.RefreshToken!);
        var now = DateTime.UtcNow;

        await using var transaction = await _scope.BeginAsync(tenantId, ct);
        await _db.RefreshTokens
            .Where(t => t.TokenHash == tokenHash && t.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAt, now), ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Adds a new refresh-token row to the context and returns the response body.</summary>
    private AuthResponse IssueTokens(Candidate candidate, DateTime now)
    {
        var access = _tokens.CreateAccessToken(candidate, now);
        var refresh = _tokens.CreateRefreshToken(candidate.TenantId, now);

        _db.RefreshTokens.Add(new RefreshToken
        {
            TenantId = candidate.TenantId,
            CandidateId = candidate.Id,
            TokenHash = refresh.Hash,
            CreatedAt = now,
            ExpiresAt = refresh.ExpiresAt,
        });

        return new AuthResponse(access.Value, access.ExpiresInSeconds, refresh.Token);
    }

    private async Task<Guid?> FindTenantByEmailAsync(string email, CancellationToken ct)
    {
        // auth_find_tenant is a SECURITY DEFINER function that returns only the tenant id.
        var tenantIds = await _db.Database
            .SqlQueryRaw<Guid?>("SELECT auth_find_tenant({0}) AS \"Value\"", email)
            .ToListAsync(ct);
        return tenantIds.Count == 0 ? null : tenantIds[0];
    }

    private static string NormalizeEmail(string? email) => email?.Trim().ToLowerInvariant() ?? "";

    private static bool PasswordMatches(string? password, string hash)
    {
        if (password is null) return false;
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
        {
            // A row without a valid bcrypt hash (for example an incomplete import) can never log in.
            return false;
        }
    }

    private static void ValidatePassword(string? password, ValidationErrors errors)
    {
        if (string.IsNullOrEmpty(password))
        {
            errors.Add("password", "Password is required.");
            return;
        }

        if (password.Length < 8) errors.Add("password", "Password must be at least 8 characters long.");
        if (Encoding.UTF8.GetByteCount(password) > 72) errors.Add("password", "Password must be at most 72 characters long.");
        if (!password.Any(char.IsUpper)) errors.Add("password", "Password must contain an uppercase letter.");
        if (!password.Any(char.IsLower)) errors.Add("password", "Password must contain a lowercase letter.");
        if (!password.Any(char.IsDigit)) errors.Add("password", "Password must contain a number.");
        if (!password.Any(ch => !char.IsLetterOrDigit(ch))) errors.Add("password", "Password must contain a special character.");
    }

    private static AuthOutcome InvalidCredentials() =>
        new(StatusCodes.Status401Unauthorized, new ErrorResponse("Invalid email or password."));

    private static AuthOutcome InvalidRefreshToken() =>
        new(StatusCodes.Status401Unauthorized, new ErrorResponse("Invalid or expired refresh token."));
}
