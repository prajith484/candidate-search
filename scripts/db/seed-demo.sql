-- Demo tenants. Safe to run more than once.
-- The invite code selects the tenant when a user registers (POST /api/auth/register).
INSERT INTO tenants (name, invite_code)
VALUES
    ('Acme Demo', 'ACME-2026'),
    ('Globex Demo', 'GLOBEX-2026')
ON CONFLICT (invite_code) DO NOTHING;

SELECT id, name, invite_code FROM tenants ORDER BY invite_code;
