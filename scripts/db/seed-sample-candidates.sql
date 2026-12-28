-- Sample candidate profiles for manual testing and the UI (40 per demo tenant, deterministic).
-- Requires seed-demo.sql to have been run. Safe to run more than once.
--
-- Every sample account shares the demo password "Str0ng!Passw0rd" (bcrypt hash below), so
-- e.g. sample.acme.001@example.test can also log in to the app.
--
-- The multipliers below (37, 13, 7, 5, 11, 3) are coprime with 40, 5, 10, 12, 90 and 24, so each
-- attribute cycles through its whole range within a tenant's 40 rows.
WITH tenants_seed(invite_code, prefix, tenant_offset) AS (
    VALUES ('ACME-2026', 'acme', 0), ('GLOBEX-2026', 'globex', 3)
),
generated AS (
    SELECT
        t.id AS tenant_id,
        ts.prefix,
        n,
        ts.tenant_offset AS o
    FROM tenants_seed ts
    JOIN tenants t ON t.invite_code = ts.invite_code
    CROSS JOIN generate_series(1, 40) AS n
)
INSERT INTO candidates (tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at)
SELECT
    g.tenant_id,
    'sample.' || g.prefix || '.' || lpad(g.n::text, 3, '0') || '@example.test',
    '$2a$12$BPX5IW4eT7QVmeek0Iw6BulhnQLdC3XqV6MupYNdt3XonMB2ro1gK',
    (ARRAY['Aarav','Aditi','Arjun','Diya','Ishaan','Kavya','Rohan','Meera','Vikram','Ananya','Siddharth','Priya','Neha','Karan','Sneha','Rahul'])[1 + ((g.n * 5 + g.o * 3) % 16)]
        || ' ' ||
    (ARRAY['Sharma','Patel','Reddy','Nair','Iyer','Gupta','Singh','Mehta','Kulkarni','Das','Rao','Joshi'])[1 + ((g.n * 7 + g.o * 5) % 12)],
    (current_date - make_interval(years => 21 + ((g.n * 37 + g.o * 17) % 40)))::date
        - ((g.n * 13 + g.o * 17) % 300),
    CASE
        WHEN (g.n * 7 + g.o * 3) % 10 = 0 THEN 'Other'
        WHEN (g.n * 7 + g.o * 3) % 10 < 5 THEN 'Female'
        ELSE 'Male'
    END,
    (ARRAY['B.Tech','M.Tech','MBA','MCA','PhD'])[1 + ((g.n * 13 + g.o * 7) % 5)],
    (ARRAY['Bengaluru, India','Pune, India','Mumbai, India','Hyderabad, India','Chennai, India','Delhi, India','Noida, India','Gurugram, India','Kolkata, India','Austin, USA','Berlin, Germany','London, UK'])[1 + ((g.n * 5 + g.o * 4) % 12)],
    created.ts,
    CASE WHEN g.n % 4 = 0 THEN NULL
         ELSE GREATEST(created.ts, now() - make_interval(days => ((g.n * 3 + g.o * 5) % 45)::int, hours => ((g.n * 7 + g.o) % 24)::int))
    END
FROM generated g
CROSS JOIN LATERAL (
    SELECT now() - make_interval(days => ((g.n * 11 + g.o * 3) % 90)::int, hours => ((g.n * 7 + g.o) % 24)::int) AS ts
) created
ON CONFLICT (email) DO NOTHING;

SELECT tenant_id, count(*) AS sample_candidates,
       count(*) FILTER (WHERE gender = 'Female') AS female,
       count(*) FILTER (WHERE gender = 'Male') AS male,
       count(*) FILTER (WHERE gender = 'Other') AS other,
       count(*) FILTER (WHERE last_login_at IS NULL) AS never_logged_in,
       min(date_of_birth) AS oldest_dob, max(date_of_birth) AS youngest_dob
FROM candidates
WHERE email LIKE 'sample.%@example.test'
GROUP BY tenant_id
ORDER BY tenant_id;
