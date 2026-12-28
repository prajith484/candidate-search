using CandidateSearch.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CandidateSearch.Api.Data;

public class AppDbContext : DbContext
{
    private readonly TenantContext _tenant;

    public AppDbContext(DbContextOptions<AppDbContext> options, TenantContext tenant) : base(options)
    {
        _tenant = tenant;
    }

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Candidate> Candidates => Set<Candidate>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Tenant>(e =>
        {
            e.ToTable("tenants");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.InviteCode).HasColumnName("invite_code");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasIndex(x => x.InviteCode).IsUnique().HasDatabaseName("ux_tenants_invite_code");
        });

        modelBuilder.Entity<Candidate>(e =>
        {
            e.ToTable("candidates", t =>
            {
                t.HasCheckConstraint("ck_candidates_gender", "gender IN ('Female', 'Male', 'Other')");
                t.HasCheckConstraint("ck_candidates_education", "education IN ('B.Tech', 'M.Tech', 'MBA', 'MCA', 'PhD')");
            });

            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.Email).HasColumnName("email");
            e.Property(x => x.PasswordHash).HasColumnName("password_hash");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.DateOfBirth).HasColumnName("date_of_birth");
            e.Property(x => x.Gender).HasColumnName("gender");
            e.Property(x => x.Location).HasColumnName("location");
            e.Property(x => x.Education).HasColumnName("education");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.LastLoginAt).HasColumnName("last_login_at");

            e.HasOne(x => x.Tenant).WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => x.Email).IsUnique().HasDatabaseName("ux_candidates_email");

            // Indexes lead with tenant_id so they also serve the tenant predicate added by EF filters and RLS.
            e.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_candidates_tenant_created");
            e.HasIndex(x => new { x.TenantId, x.DateOfBirth, x.Id })
                .HasDatabaseName("ix_candidates_tenant_dob");
            e.HasIndex(x => new { x.TenantId, x.Gender })
                .HasDatabaseName("ix_candidates_tenant_gender");
            e.HasIndex(x => new { x.TenantId, x.Education })
                .HasDatabaseName("ix_candidates_tenant_education");

            // Application-level tenant isolation. PostgreSQL row-level security enforces the same rule again.
            e.HasQueryFilter(x => x.TenantId == _tenant.TenantId);
        });

        modelBuilder.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.CandidateId).HasColumnName("candidate_id");
            e.Property(x => x.TokenHash).HasColumnName("token_hash");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at");

            e.HasOne(x => x.Candidate).WithMany(c => c.RefreshTokens)
                .HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.TenantId, x.TokenHash }).IsUnique().HasDatabaseName("ux_refresh_tokens_hash");
            e.HasIndex(x => x.CandidateId).HasDatabaseName("ix_refresh_tokens_candidate");

            e.HasQueryFilter(x => x.TenantId == _tenant.TenantId);
        });
    }
}
