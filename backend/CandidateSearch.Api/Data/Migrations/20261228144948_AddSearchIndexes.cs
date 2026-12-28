using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CandidateSearch.Api.Data.Migrations
{
    /// <summary>
    /// Indexes for candidate search.
    ///  - expression indexes for "NULLS LAST" ordering by last login and date of birth
    ///    (the API orders by (column IS NULL) first, so missing values sort last)
    ///  - a trigram GIN index on location, combined with tenant_id via btree_gin, for the
    ///    case-insensitive "contains" location filter
    /// </summary>
    public partial class AddSearchIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE EXTENSION IF NOT EXISTS pg_trgm;
                CREATE EXTENSION IF NOT EXISTS btree_gin;

                -- Replaced by the two NULLS LAST expression indexes below.
                DROP INDEX IF EXISTS ix_candidates_tenant_last_login;

                CREATE INDEX ix_candidates_tenant_last_login_desc
                    ON candidates (tenant_id, (last_login_at IS NULL), last_login_at DESC, id DESC);
                CREATE INDEX ix_candidates_tenant_last_login_asc
                    ON candidates (tenant_id, (last_login_at IS NULL), last_login_at ASC, id ASC);

                -- Supports "sort by age ascending" (youngest first = date of birth DESC, NULLs last).
                CREATE INDEX ix_candidates_tenant_dob_asc
                    ON candidates (tenant_id, (date_of_birth IS NULL), date_of_birth DESC, id ASC);

                -- tenant_id first so a search only scans trigrams of the current tenant's rows.
                CREATE INDEX ix_candidates_tenant_location_trgm
                    ON candidates USING gin (tenant_id, location gin_trgm_ops);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS ix_candidates_tenant_location_trgm;
                DROP INDEX IF EXISTS ix_candidates_tenant_dob_asc;
                DROP INDEX IF EXISTS ix_candidates_tenant_last_login_asc;
                DROP INDEX IF EXISTS ix_candidates_tenant_last_login_desc;

                CREATE INDEX ix_candidates_tenant_last_login
                    ON candidates (tenant_id, last_login_at DESC, id DESC);
                """);
        }
    }
}
