using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CandidateSearch.Api.Data.Migrations
{
    /// <summary>
    /// Adds tenant isolation at the database level:
    ///  - row-level security on candidates and refresh_tokens, keyed on app.tenant_id
    ///  - a SECURITY DEFINER helper that resolves the tenant for an email at login
    ///  - least-privilege grants for the runtime role app_user (non-owner, non-superuser, NOBYPASSRLS)
    /// </summary>
    public partial class AddTenantIsolation : Migration
    {
        // The row's tenant must equal the transaction-local setting app.tenant_id.
        // If the setting is missing or empty, nullif() yields NULL, the comparison is
        // unknown and no rows are visible (fail closed).
        private const string TenantPredicate =
            "tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                -- Runtime privileges. The tables stay owned by app_owner; app_user can only use them.
                GRANT SELECT, INSERT, UPDATE, DELETE ON candidates TO app_user;
                GRANT SELECT, INSERT, UPDATE, DELETE ON refresh_tokens TO app_user;
                GRANT SELECT ON tenants TO app_user;
                GRANT USAGE, SELECT ON SEQUENCE candidates_id_seq TO app_user;
                GRANT USAGE, SELECT ON SEQUENCE refresh_tokens_id_seq TO app_user;

                -- Row-level security. Deliberately not FORCEd: the table owner (app_owner) and the
                -- SECURITY DEFINER helper below bypass it; app_user (the API) does not.
                ALTER TABLE candidates ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON candidates
                    USING ({TenantPredicate})
                    WITH CHECK ({TenantPredicate});

                ALTER TABLE refresh_tokens ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON refresh_tokens
                    USING ({TenantPredicate})
                    WITH CHECK ({TenantPredicate});

                -- Login only receives an email, so it needs the tenant id first. This function
                -- deliberately returns nothing else; the real lookup then runs under RLS.
                CREATE FUNCTION auth_find_tenant(p_email text)
                RETURNS uuid
                LANGUAGE sql
                STABLE
                SECURITY DEFINER
                SET search_path = public, pg_catalog
                AS $fn$
                    SELECT tenant_id FROM public.candidates WHERE email = lower(p_email) LIMIT 1;
                $fn$;

                REVOKE ALL ON FUNCTION auth_find_tenant(text) FROM PUBLIC;
                GRANT EXECUTE ON FUNCTION auth_find_tenant(text) TO app_user;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION IF EXISTS auth_find_tenant(text);

                DROP POLICY IF EXISTS tenant_isolation ON refresh_tokens;
                DROP POLICY IF EXISTS tenant_isolation ON candidates;
                ALTER TABLE refresh_tokens DISABLE ROW LEVEL SECURITY;
                ALTER TABLE candidates DISABLE ROW LEVEL SECURITY;

                REVOKE ALL ON refresh_tokens FROM app_user;
                REVOKE ALL ON candidates FROM app_user;
                REVOKE ALL ON tenants FROM app_user;
                """);
        }
    }
}
