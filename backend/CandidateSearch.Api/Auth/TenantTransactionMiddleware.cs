using System.Security.Claims;
using CandidateSearch.Api.Data;

namespace CandidateSearch.Api.Auth;

/// <summary>
/// For authenticated requests: reads the tenant and candidate id from the JWT, opens a
/// tenant-scoped transaction (EF Core query filter + PostgreSQL RLS setting), commits when
/// the request finishes without an exception, and rolls back otherwise.
/// Public endpoints (register, login, refresh, logout) call TenantScope themselves.
/// </summary>
public sealed class TenantTransactionMiddleware
{
    private readonly RequestDelegate _next;

    public TenantTransactionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, TenantContext tenant, TenantScope scope)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await _next(context);
            return;
        }

        if (!long.TryParse(context.User.FindFirstValue(JwtClaims.Subject), out var candidateId) ||
            !Guid.TryParse(context.User.FindFirstValue(JwtClaims.TenantId), out var tenantId))
        {
            // Every token we issue carries both claims. A signed token without them is still rejected.
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { message = "Unauthorized." });
            return;
        }

        await using var transaction = await scope.BeginAsync(tenantId, context.RequestAborted);
        tenant.CandidateId = candidateId;
        try
        {
            await _next(context);
            if (context.Response.StatusCode < 500)
            {
                await transaction.CommitAsync(context.RequestAborted);
            }
        }
        finally
        {
            tenant.TenantId = null;
            tenant.CandidateId = null;
        }
    }
}
