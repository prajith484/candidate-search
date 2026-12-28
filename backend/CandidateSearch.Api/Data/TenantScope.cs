using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CandidateSearch.Api.Data;

/// <summary>
/// Starts a database transaction scoped to one tenant on both layers:
///  - sets TenantContext.TenantId so the EF Core global query filters apply
///  - sets the transaction-local PostgreSQL setting app.tenant_id so RLS applies
/// set_config(..., true) is local to the transaction, so pooled connections are left clean.
/// </summary>
public sealed class TenantScope
{
    private readonly AppDbContext _db;
    private readonly TenantContext _tenant;

    public TenantScope(AppDbContext db, TenantContext tenant)
    {
        _db = db;
        _tenant = tenant;
    }

    public async Task<IDbContextTransaction> BeginAsync(Guid tenantId, CancellationToken ct)
    {
        var transaction = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('app.tenant_id', {tenantId.ToString()}, true)", ct);
        _tenant.TenantId = tenantId;
        return transaction;
    }
}
