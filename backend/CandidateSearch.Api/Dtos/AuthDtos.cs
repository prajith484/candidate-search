namespace CandidateSearch.Api.Dtos;

public record RegisterRequest(string? Email, string? Password, string? InviteCode);

public record LoginRequest(string? Email, string? Password);

public record RefreshRequest(string? RefreshToken);

public record LogoutRequest(string? RefreshToken);

public record RegisterResponse(long Id, string Email);

public record AuthResponse(string Token, int ExpiresIn, string RefreshToken);

public record MeResponse(long Id, string Email, Guid TenantId);

public record ErrorResponse(string Message);

public record ValidationErrorResponse(Dictionary<string, string[]> Errors);
