# Candidate Search

Multi-tenant candidate search application built for the engineering assessment: **ASP.NET Core Web API
(.NET 10) + EF Core + PostgreSQL 18** for the backend and **React 19 + TypeScript + Vite** for the frontend.

> **Status:** All seven phases are implemented and verified locally (phases 1–7). Raw verification logs
> are committed under [`docs/evidence/`](docs/evidence/) and the full benchmark report is in
> [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md). Docker is not installed on the build machine, so the
> Docker image / `docker compose up` path is supplied but **not executed** (see
> [Incomplete work and limitations](#incomplete-work-and-limitations)).

---

## 1. What it does

- **Multi-tenant accounts** – register with an invite code (`ACME-2026`, `GLOBEX-2026`), then log in.
  Access tokens are short-lived JWTs; refresh tokens are opaque, hashed, single-use and rotated.
- **Candidate search** – filter by age range, gender, location (case-insensitive substring), education
  (multi-select), created date range and last-login date range; sort by created / last login / age,
  ascending or descending; paginate 10 / 20 / 50 rows per page. All filtering, counting, sorting and
  paging happens in PostgreSQL. Your own candidate row is always excluded in SQL.
- **Tenant isolation in depth** – JWT carries `tid`; EF Core global query filters plus PostgreSQL
  row-level security (RLS) on a non-owner runtime role (`app_user`) restrict every query and write.
- **React UI** – `/register`, `/login` and `/search` pages with client and server validation messages,
  debounced search-as-you-type, URL query-string state (refresh/bookmark/share), automatic access-token
  refresh, loading / empty / error states with Retry, and accessible pagination.
- **Bonus features** – both included: **refresh tokens** and **debounced search-as-you-type with URL
  query sync**.
- **Tests and evidence** – xUnit integration tests for cross-tenant access, RLS, tampered JWTs and
  concurrent bulk imports; a k6 load-test script; a zero-dependency bulk data loader for 100k / 1M /
  10M rows; real logs in `docs/evidence/`.

---

## 2. Repository layout

```
backend/
  CandidateSearch.Api/                 ASP.NET Core Web API (net10.0)
    Auth/                              JWT options + service, CurrentUser, TenantTransactionMiddleware
    Controllers/                       AuthController, CandidatesController
    Data/                              AppDbContext, TenantContext, TenantScope, Migrations/
    Dtos/                              Auth and search request/response records
    Models/                            Tenant, Candidate, RefreshToken
    Services/                          AuthService, CandidateSearchService
    Validation/                        ValidationErrors helper
    EnvFile.cs                         Loads repo-root .env without overriding real env vars
    Program.cs                         Host setup, JWT, Swagger, CORS, startup migration option
  CandidateSearch.Tests/               xUnit integration tests (WebApplicationFactory<Program>)
    ApiTestFixture.cs                  Starts the real API in-process; seeds/cleans random tenants
    CrossTenantAccessTests.cs          Tenant isolation, RLS direct checks, tampered token tests
    ConcurrentImportTests.cs           Parallel COPY+INSERT imports, idempotency, RLS during import
  Dockerfile                           Multi-stage API image (not built on the authoring machine)
  CandidateSearch.slnx                 API + test projects
frontend/                              React + TypeScript (Vite) SPA
  src/
    api/                               client.ts (fetch + single-flight refresh), auth.ts, candidates.ts
    auth/session.ts                    sessionStorage token storage
    lib/searchParams.ts                URL <-> search form conversion + client validation
    pages/                             LoginPage, RegisterPage, SearchPage
    styles.css                         Responsive styling
  vite.config.ts                       Dev server on 5173, proxies /api -> http://localhost:5080
  package.json / package-lock.json
scripts/
  db/init/01-roles.sh                  PostgreSQL bootstrap (roles, database owner, pg_trgm) for Docker
  db/seed-demo.sql                     Demo tenants Acme (ACME-2026) and Globex (GLOBEX-2026)
  db/seed-sample-candidates.sql        40 varied sample candidates per demo tenant (login-able demo rows)
  data/load-candidates.mjs             Zero-dependency bulk loader (psql \copy -> staging -> INSERT)
  data/load-parallel.mjs               Runs several loader workers over disjoint index ranges
benchmarks/
  search.js                            k6 constant-arrival-rate search test (setup registers 2 users)
docs/
  BENCHMARKS.md                        Environment, method, results, analysis, raw log index
  evidence/                            Real logs: API smoke, UI E2E, xUnit tests, loads, k6 runs
docker-compose.yml                     PostgreSQL 18.1 + API (applies migrations on startup)
dotnet-tools.json                      Local dotnet-ef tool manifest
.env.example                           Every setting needed; copy to .env (gitignored)
```

---

## 3. Prerequisites

- **.NET SDK 10** (built with 10.0.405) with the `dotnet-ef` local tool restored (`dotnet tool restore`).
- **Node.js 22+** (built with 22.16.0; Vite 8 requires a modern Node) and npm.
- **PostgreSQL 18** – via Docker Compose, or a local server. Local runs here used PostgreSQL 18.1 on port
  `5433` with database `candidate_search`.
- `psql` on `PATH` (or set the `PSQL` environment variable to the full `psql.exe` path) for the seed SQL
  and the bulk data loader.
- **k6** (optional, for benchmarks; built with k6 v2.4.0).
- **Docker Desktop / Compose v2** (optional; if you use Docker for PostgreSQL/API).

---

## 4. Setup and run

### 4.1 Configure `.env`

```powershell
Copy-Item .env.example .env
# generate a strong JWT key (PowerShell; 48 random bytes as hex):
[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
```

Edit `.env` and replace **every** `replace-me` value. Keep the passwords in
`ConnectionStrings__Default` / `ConnectionStrings__Migrations` in sync with `APP_USER_PASSWORD` /
`APP_OWNER_PASSWORD`. Notes:

- `.env` is gitignored; `.env.example` contains placeholders only.
- The API refuses to start if `Jwt__SigningKey` is missing, shorter than 32 characters, or starts with
  `replace-me`.
- `EnvFile.Load()` walks up from the working directory / application directory, finds the repo-root
  `.env`, and uses `DotNetEnv` without overriding variables that are already set in the environment
  (so Docker, CI, or a shell can override any value).
- `ConnectionStrings__Default` includes `Maximum Pool Size=80` deliberately: it leaves headroom under
  PostgreSQL's default `max_connections=100` (3 reserved for superusers) for bulk loaders and admin
  sessions. See [Benchmark finding #1](docs/BENCHMARKS.md#findings-and-trade-offs).

### 4.2 Option A — Docker Compose (provided, not executed on this machine)

```bash
docker compose up -d --build
docker compose logs -f db          # wait for "database system is ready to accept connections"
docker compose exec -T db psql -U postgres -d candidate_search < scripts/db/seed-demo.sql
```

- On first start of an empty volume, `scripts/db/init/01-roles.sh` creates `app_owner` and `app_user` in
  the `candidate_search` database and enables `pg_trgm`.
- The `api` service waits for a healthy `db`, applies EF migrations as `app_owner`
  (`Database__MigrateOnStartup=true`), then serves requests as `app_user` at <http://localhost:5080>.
- `docker compose down -v` resets everything (needed if you change database passwords after the volume
  exists).
- The frontend is not in Compose; run it with Vite as shown in [4.4](#44-frontend).

### 4.3 Option B — Local PostgreSQL (verified on the authoring machine)

Assuming PostgreSQL 18 is running on `localhost:5433` with database `candidate_search`, roles created
using the SQL in `scripts/db/init/01-roles.sh`, and `.env` filled in:

```powershell
dotnet tool restore
dotnet ef database update --project backend\CandidateSearch.Api     # connects as app_owner
```

Seed the two demo tenants (safe to re-run):

```powershell
$env:PGPASSWORD = "<postgres password>"
psql -h localhost -p 5433 -U postgres -d candidate_search -f scripts\db\seed-demo.sql
```

Optional sample candidates for manual testing/UI (40 per tenant, safe to re-run; run as `postgres` or
`app_owner` because the script inserts into both tenants and RLS is enforced for `app_user`):

```powershell
psql -h localhost -p 5433 -U postgres -d candidate_search -f scripts\db\seed-sample-candidates.sql
```

Every sample account (for example `sample.acme.001@example.test`) can log in with the demo password
`Str0ng!Passw0rd`. The demo tenants themselves contain no users until you register or run this script.

Start the API (listens on <http://localhost:5080>):

```powershell
dotnet run --project backend\CandidateSearch.Api --urls http://localhost:5080
```

Check it:

```powershell
curl.exe http://localhost:5080/health          # {"status":"ok"}
# Swagger UI: http://localhost:5080/swagger
```

Migrations are applied with `dotnet ef database update` in local mode. `Database__MigrateOnStartup=true`
is only set in `docker-compose.yml` (and by the test fixture); you can also set it in the environment to
let the API apply migrations on startup.

### 4.4 Frontend

In a second terminal:

```powershell
Set-Location frontend
npm install          # package-lock.json is committed
npm run dev          # http://localhost:5173
```

`vite.config.ts` proxies `/api` to `http://localhost:5080`, so the browser talks to one origin and CORS is
only needed for direct cross-origin calls (the API allows `Cors__AllowedOrigin`, default
`http://localhost:5173`).

Production build:

```powershell
npm run build        # runs tsc --noEmit and vite build -> frontend/dist
npm run preview      # serves the built assets locally
```

The frontend calls the API with relative `/api/...` URLs. For a production deployment serve
`frontend/dist` behind the same origin as the API or configure a reverse proxy for `/api`. No frontend
secrets are embedded.

### 4.5 Useful commands

```bash
dotnet ef migrations list --project backend/CandidateSearch.Api
dotnet ef migrations add <Name> --project backend/CandidateSearch.Api --output-dir Data/Migrations
dotnet build backend/CandidateSearch.slnx
dotnet test backend/CandidateSearch.Tests/CandidateSearch.Tests.csproj
```

```bash
# quick API smoke test with curl
curl -s -X POST http://localhost:5080/api/auth/register \
  -H "Content-Type: application/json" \
  -d '{"email":"demo@example.com","password":"Str0ng!Passw0rd","inviteCode":"ACME-2026"}'
curl -s -X POST http://localhost:5080/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"demo@example.com","password":"Str0ng!Passw0rd"}'
```

---

## 5. Configuration reference (`.env`)

| Variable | Purpose |
| --- | --- |
| `POSTGRES_PASSWORD` | `postgres` superuser password used by the Compose `db` service / init script. |
| `APP_OWNER_PASSWORD` | Password for `app_owner` (owns schema, runs migrations, bypasses RLS). |
| `APP_USER_PASSWORD` | Password for `app_user` (API runtime role: no superuser, no bypass RLS, no ownership). |
| `ConnectionStrings__Default` | API runtime connection (`app_user`), e.g. `Host=localhost;Port=5433;Database=candidate_search;Username=app_user;Password=...;Maximum Pool Size=80`. |
| `ConnectionStrings__Migrations` | Migration/design-time connection (`app_owner`). Used by `dotnet ef` and startup migrations. |
| `Jwt__SigningKey` | HMAC-SHA256 signing key (32+ characters; startup rejects missing/short/`replace-me`). |
| `Jwt__Issuer` / `Jwt__Audience` | JWT issuer/audience, validated on every request. Defaults `CandidateSearchApi` / `CandidateSearchClient`. |
| `Jwt__AccessTokenMinutes` | Access-token lifetime, default 15. |
| `Jwt__RefreshTokenDays` | Refresh-token lifetime, default 7. |
| `Cors__AllowedOrigin` | Browser origin allowed by CORS, default `http://localhost:5173`. |
| `Database__MigrateOnStartup` | When `true`, apply migrations as `app_owner` at API startup (set in Compose and tests, not in `.env.example`). |
| `ASPNETCORE_ENVIRONMENT` | `Production` in Compose; development/local defaults are fine. |

Real secrets are never committed. `jwt` signing and refresh tokens are generated at runtime; passwords
are stored only as bcrypt hashes.

---

## 6. Database design

### 6.1 Tables

| Table | Columns / purpose |
| --- | --- |
| `tenants` | `id` (uuid PK), `name`, `invite_code` (unique), `created_at`. Invite code chooses the tenant during registration. |
| `candidates` | One table for login credentials **and** candidate profile: `id` (bigint identity PK), `tenant_id` (FK), `email` (globally unique, stored lowercase), `password_hash`, `name`, `date_of_birth`, `gender`, `education`, `location`, `created_at` (timestamptz), `last_login_at` (timestamptz, nullable). |
| `refresh_tokens` | `id` (bigint PK), `tenant_id`, `candidate_id`, `token_hash` (SHA-256 hex, unique), `created_at`, `expires_at`, `revoked_at` (nullable). |
| `__EFMigrationsHistory` | EF Core migrations bookkeeping (owned by `app_owner`). |

Migrations (in `backend/CandidateSearch.Api/Data/Migrations/`):

1. `20261223145426_InitialCreate` – tables, constraints, indexes, unique email.
2. `20261223145503_AddTenantIsolation` – grants for `app_user`, RLS policies and `auth_find_tenant(email)`.
3. `20261228144948_AddSearchIndexes` – `pg_trgm` + `btree_gin` extensions and search indexes.

Design notes:

- **Single candidates table** – registration and "exclude me" share one row id; profile columns are
  nullable because registration only asks for email, password and invite code. Registered accounts with
  no profile still appear in search (except the caller); the UI/API show missing fields as `null` /
  `"—"` and missing last login as `"Never"`.
- **Age is derived from `date_of_birth`** in the API after the page of rows is returned (UTC today), so
  it stays correct over time. Age filters are translated to `date_of_birth` bounds in SQL:
  `age >= minAge` ⇔ `date_of_birth <= today - minAge years`;
  `age <= maxAge` ⇔ `date_of_birth > today - (maxAge + 1) years` (NULL dates excluded when an age
  filter is used).
- **Check constraints** restrict `gender` to `Female | Male | Other` and `education` to
  `B.Tech | M.Tech | MBA | MCA | PhD` (or `NULL`).
- **Two database roles** – `app_owner` owns the schema and runs migrations; `app_user` is the API's
  runtime role: not a superuser, cannot bypass RLS, and does not own the tables.
- **Row-level security** – `candidates` and `refresh_tokens` have a `tenant_isolation` policy using
  `tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid`. If `app.tenant_id` is not set,
  no rows are visible ("fail closed"). The same predicate is used as `WITH CHECK`, so a tenant cannot
  insert or move rows into another tenant. The policy is not `FORCE`d, so `app_owner` (migrations/seeds)
  and the `SECURITY DEFINER` helper bypass it; `app_user` does not.
- **Login lookup** – login receives only an email; `auth_find_tenant(email)` (`SECURITY DEFINER`) returns
  just the tenant id, then the real lookup runs under RLS for that tenant. Email uniqueness is global.
- **Application-level isolation** – EF Core global query filters on `candidates` and `refresh_tokens`
  add `tenant_id = <current tenant>` to every query. Every authenticated request runs inside one
  transaction opened by `TenantTransactionMiddleware` after JWT validation.

### 6.2 Search indexes

Added by `AddSearchIndexes` on `candidates` (all usable by the tenant-filtered search queries):

- `ix_candidates_tenant_created` (`tenant_id, created_at`) – default sort and created filters.
- `ix_candidates_tenant_dob` and expression index `ix_candidates_tenant_dob_asc`
  (`tenant_id, (date_of_birth IS NULL), date_of_birth, id`) – age filters and sorts (NULLs last).
- `ix_candidates_tenant_last_login_desc` / `ix_candidates_tenant_last_login_asc` – last-login sorts
  with NULLs last and tie-breaker `id`.
- `ix_candidates_tenant_gender` (`tenant_id, gender`) and `ix_candidates_tenant_education`
  (`tenant_id, education`) – equality / `IN` filters.
- `ix_candidates_tenant_location_trgm` – GIN trigram index on `(tenant_id, location gin_trgm_ops)` for
  case-insensitive substring search (`ILIKE '%term%'`). Migration enables `pg_trgm` and `btree_gin`.
- The original primary key and `ux_candidates_email` (login/registration/ON CONFLICT) remain.

`EXPLAIN` checks during Phase 3 (with `enable_seqscan=off`) confirmed index matches for created,
last-login, date-of-birth and education predicates; the GIN index is available for trigram location
filters. EF Core translates `education.Contains(...)` to PostgreSQL `= ANY($1)` (semantically `IN`).
Location input escapes `%`, `_` and `\` so wildcard characters are matched literally.

---

## 7. Authentication and authorization

Base URL locally: `http://localhost:5080`; Swagger: `/swagger`.

| Method | Path | Auth | Body | Success | Errors |
| --- | --- | --- | --- | --- | --- |
| POST | `/api/auth/register` | none | `{ "email", "password", "inviteCode" }` | `201 { id, email }` | `400` validation, `409` email already taken |
| POST | `/api/auth/login` | none | `{ "email", "password" }` | `200 { token, expiresIn, refreshToken }` | `400` missing fields, `401` invalid credentials |
| POST | `/api/auth/refresh` | refresh token in body | `{ "refreshToken" }` | `200 { token, expiresIn, refreshToken }` | `400` missing, `401` invalid/expired/revoked |
| POST | `/api/auth/logout` | refresh token in body | `{ "refreshToken" }` | `204` (idempotent) | — |
| GET | `/api/auth/me` | Bearer JWT | — | `200 { id, email, tenantId }` | `401` |
| GET | `/api/candidates/search` | Bearer JWT | query params (see below) | `200` page of candidates | `400` validation, `401` unauthorized |

Request/error shapes:

- Validation and conflict errors (`400` / `409`) share one shape:
  `{ "errors": { "field": ["message"] } }`, e.g. `"email": ["Email is already taken."]`.
- Login failures (wrong password or unknown email) return the same
  `401 { "message": "Invalid email or password." }`. Unknown emails still run a dummy bcrypt
  verification so timing does not reveal whether the account exists.
- Missing, malformed, expired, wrongly signed, wrong-issuer/audience or claim-less tokens return
  `401 { "message": "Unauthorized." }` (via JWT bearer challenge). Unparseable JSON bodies get ASP.NET
  Core's standard `400` ProblemDetails response.
- Password verification treats malformed/unknown hashes as a failed match (never a 500); this is used by
  bulk-imported synthetic rows, which deliberately carry a non-bcrypt marker so they cannot log in.

Registration rules:

- **Email:** required, trimmed and lowercased, max 254 chars, simple `local@domain.tld` check. Globally
  unique across tenants (`409` with `errors.email` = `"Email is already taken."`). Email is also globally
  unique inside a tenant.
- **Password:** at least 8 characters, at most 72 UTF-8 bytes (bcrypt limit), containing uppercase,
  lowercase, digit and special character. Stored only as a bcrypt hash (work factor 12).
- **Invite code:** required, trimmed and uppercased; must match an existing tenant (`errors.inviteCode` =
  `"Invite code is not valid."`). The client-side "confirm password" field is not sent to the API.

JWT access tokens:

- HS256 signed with `Jwt__SigningKey`; issuer/audience validated; expiry required; clock skew zero.
- Claims: `sub` (candidate id), `tid` (tenant id), `email`, `jti`, `iat`, `nbf`, `exp`.
  `MapInboundClaims = false` keeps the short claim names.
- Lifetime default 15 minutes (`expiresIn = exp - iat` in seconds). Successful login updates
  `candidates.last_login_at`.

Refresh tokens:

- Opaque 32-byte random secret returned as `<tenantId without dashes>.<secret>`; the database stores only
  the SHA-256 hash. The tenant prefix lets the server scope the RLS-protected lookup before reading.
- Single use with rotation: `POST /api/auth/refresh` revokes the presented token and returns a new access
  token plus a new refresh token (7 days by default). Revoked, expired and unknown tokens → `401`.
  Revocation is a conditional `UPDATE ... WHERE revoked_at IS NULL`, so concurrent refreshes have at most
  one winner.
- `POST /api/auth/logout` revokes the presented refresh token and always answers `204`. Access tokens are
  stateless and stay valid until they expire (at most 15 minutes); the frontend also clears its tokens.

Tenant scoping on every database request:

- `TenantScope.BeginAsync(tenantId)` starts a transaction, runs
  `set_config('app.tenant_id', <tenantId>, true)` (transaction-local, so pooled connections are left
  clean for PostgreSQL RLS) and sets `TenantContext.TenantId` (for the EF Core query filters).
- For authenticated requests, `TenantTransactionMiddleware` reads `sub` and `tid` from the validated JWT,
  opens that tenant-scoped transaction, commits when the request finishes below HTTP 500 without an
  exception, and rolls back otherwise.
- Public auth endpoints scope themselves: register scopes to the tenant found by invite code, login to
  the tenant returned by `auth_find_tenant(email)`, refresh/logout to the tenant id embedded in the
  refresh token.

CORS allows only `Cors:AllowedOrigin` (default `http://localhost:5173`). Swagger UI has a **Bearer**
authorize button for protected endpoints.

---

## 8. Search API

`GET /api/candidates/search` (requires `Authorization: Bearer <access token>`).

Every parameter is optional and bound as a string, then validated by `CandidateSearchService`; empty or
whitespace values are ignored. All validation failures return `400 { "errors": { field: [...] } }`.

| Parameter | Allowed values / default | Meaning |
| --- | --- | --- |
| `minAge` | integer `0..120` | Minimum age in whole years (UTC today). |
| `maxAge` | integer `0..120`, `>= minAge` | Maximum age. `minAge > maxAge` → error on `maxAge`. |
| `gender` | `Female`, `Male`, `Other` (case-insensitive) | Exact gender match. |
| `location` | up to 200 characters | Case-insensitive substring (`ILIKE '%' || escaped input || '%'`) on non-null location. |
| `education` | repeatable; `B.Tech`, `M.Tech`, `MBA`, `MCA`, `PhD` (case-insensitive) | Any-of match (`IN` / `= ANY`). Duplicates collapsed; empty values ignored. |
| `createdFrom` / `createdTo` | `yyyy-MM-dd`, 1900-01-01..2100-12-31 | Inclusive UTC day range on `created_at`. `from > to` → error on `createdTo`. |
| `lastLoginFrom` / `lastLoginTo` | same date format/range | Inclusive UTC day range on `last_login_at`; nullable values excluded when a bound is given. |
| `sortBy` | `createdAt` (default), `lastLoginAt`, `age` (case-insensitive) | Sort column. |
| `sortDir` | `desc` (default), `asc` | Sort direction. |
| `page` | integer `1..1,000,000`, default `1` | Page number (1-based). Server does not silently clamp an out-of-range page. |
| `pageSize` | `10` (default), `20`, `50` | Rows per page. |

Response `200`:

```json
{
  "items": [
    {
      "id": 42,
      "name": "Meera Bose",
      "age": 30,
      "gender": "Female",
      "education": "B.Tech",
      "location": "Pune, India",
      "createdAt": "2026-12-01T10:15:00+00:00",
      "lastLoginAt": null
    }
  ],
  "totalCount": 1,
  "page": 1,
  "pageSize": 10,
  "totalPages": 1
}
```

Semantics:

- Results never include the caller's own row (`WHERE id <> @callerId` in SQL) nor any row from another
  tenant (EF query filter + RLS).
- Missing profile fields are returned as `null` (UI displays `"—"`). Missing last login is `null` (UI
  displays `"Never"`).
- NULLs always sort **last** in both directions (last login and age). `id` is always the final
  tie-breaker so paging is deterministic.
- Dates are interpreted as UTC days: `from` is `>= yyyy-MM-ddT00:00:00Z`, `to` is `< (to + 1 day)T00:00:00Z`.
- `totalPages` is `0` when `totalCount` is `0` (the UI renders the empty state). When data shrinks or a
  URL asks for a page beyond `totalPages`, the API returns an empty `items` array with the computed
  `totalPages`; the React page then moves to the last valid page.
- Counting and the page query execute as two SQL statements in the request's transaction; filtering,
  sorting (`ORDER BY`), offset/limit (`Skip`/`Take`) and counting all happen in PostgreSQL. Only the
  requested page's rows are transferred to the API.
- Location wildcard characters `%`, `_`, `\` are escaped and matched literally.

---

## 9. Frontend

Routes (React Router):

- `/register` – email, password, confirm password, invite code. Shows a live password-rule checklist,
  field-level validation errors (including `"Email is already taken."` and invalid invite code), disables
  the submit button while submitting, and links to Login. On success redirects to `/login` with the banner
  `"Account created. Please log in."`. Redirects to `/search` if a session already exists.
- `/login` – email + password; submit disabled while pending; wrong credentials show the generic server
  message; on success stores tokens in `sessionStorage` and navigates to `/search`. Redirects to
  `/search` if already logged in.
- `/search` – protected route (without a session redirects to `/login`). Header shows the app name and a
  Logout button. Logout calls `POST /api/auth/logout`, clears the session and returns to `/login`.

Search page behaviour:

- Filters: Min age, Max age, Gender dropdown (`Any`, `Female`, `Male`, `Other`), Location text, Education
  checkboxes (B.Tech, M.Tech, MBA, MCA, PhD), Created From/To, Last login From/To; **Search** and
  **Reset** buttons. Sort dropdowns (Created / Last login / Age, Asc / Desc; default Created Desc).
- The URL query string is the single source of truth for the *applied* search. Changing form fields
  updates the URL after a **400 ms debounce** (search-as-you-type) and starts a new search; the Search
  button applies immediately. Reloading or opening a copied URL restores the same filters, sort, page
  and page size.
- Sorting or page-size changes apply immediately and reset `page` to 1. A new search (filters changed or
  Search clicked) resets `page` to 1. Reset clears every filter/sort/page-size to defaults and refetches.
- Client-side validation blocks `minAge > maxAge`, `createdFrom > createdTo` and `lastLoginFrom >
  lastLoginTo` with field errors (mirrors API validation).
- Results table columns: Name, Age, Gender, Education, Location, Created date, Last login (`Never` when
  absent). Missing values render as `—`.
- Below the table: total count, page-size selector (10 / 20 / 50), Prev/Next buttons disabled at bounds,
  and `Page X of Y`.
- States: initial load shows `Loading candidates…`; subsequent loads show `Loading…` with the table
  dimmed (`aria-busy`); network/API failures show a readable message and a **Retry** button; an empty
  result shows `No candidates match your filters`; a `401` clears the session and redirects to `/login`
  with an info banner.
- Token handling (`src/api/client.ts`): authenticated requests add the access token. On a `401` from a
  non-auth request, a single in-flight `POST /api/auth/refresh` is shared by all failed requests; the
  original request is retried once with the new access token. If refresh fails, the session is cleared
  and the user is redirected to `/login`. Tokens live in `sessionStorage` under
  `candidateSearch.accessToken` and `candidateSearch.refreshToken`; logout clears them.

---

## 10. Tests and evidence

All results below were actually produced on the authoring machine (local PostgreSQL 18.1 on port 5433,
API on port 5080, Node 22.16, Windows 11). Raw logs are in [`docs/evidence/`](docs/evidence/).

### 10.1 Backend integration tests (`backend/CandidateSearch.Tests`)

```powershell
dotnet test backend\CandidateSearch.Tests\CandidateSearch.Tests.csproj --logger "console;verbosity=detailed"
```

`dotnet build`: 0 warnings, 0 errors. Test run: **8 passed, 0 failed** – log:
[`docs/evidence/phase5-tests.log`](docs/evidence/phase5-tests.log).

The test fixture starts the real API in-process (`WebApplicationFactory<Program>`), connects to the
database configured in `.env`, creates randomly named tenants per test, and deletes those tenants (and
their candidates/refresh tokens) when disposed.

| Test | What it proves |
| --- | --- |
| `CrossTenantAccessTests.Search_returns_only_the_callers_tenant_and_excludes_the_caller` | Tenant A and B each have candidates; each caller sees only their own tenant's results, never themselves, and every returned id belongs to the caller's tenant. |
| `CrossTenantAccessTests.Filters_matching_another_tenants_rows_return_nothing_for_this_tenant` | Probes using location, education, gender, age range, created-today and last-login-today match tenant B's rows for tenant B, but return 0 for tenant A (and vice versa). |
| `CrossTenantAccessTests.Row_level_security_enforces_isolation_for_the_non_owner_app_user` | Direct `app_user` SQL checks: `current_user = app_user`, not superuser, no bypassrls, table owned by `app_owner`; no tenant setting → 0 rows; tenant A sees only its rows; foreign UPDATE/DELETE affect 0 rows; cross-tenant INSERT and moving a row to another tenant fail with SQLSTATE `42501` (`WITH CHECK`); transaction-local setting does not leak. |
| `CrossTenantAccessTests.Search_rejects_missing_tokens_and_tokens_with_a_tampered_tenant_claim` | Missing/garbage tokens → 401; a valid tenant-A token with its `tid` rewritten to tenant B (without re-signing) → 401. |
| `ConcurrentImportTests.Concurrent_imports_for_different_tenants_stay_in_their_own_tenant` | Four parallel import workers (2 per tenant, 500 rows each) all insert 500/500; each tenant ends with its own 1,001 rows; cross-tenant pattern counts are 0; both API searches return exactly 1,000 rows (caller excluded) and every returned id belongs to that tenant. |
| `ConcurrentImportTests.Concurrent_overlapping_imports_are_idempotent` | Two workers concurrently import the same 400 rows: total inserted across both is exactly 400, no duplicates remain, and re-importing the same batch inserts 0. |
| `ConcurrentImportTests.Row_level_security_blocks_an_import_from_writing_into_another_tenant` | A worker scoped to tenant B importing rows tagged for tenant A fails with PostgreSQL `42501`; a valid tenant-B worker running concurrently inserts all 200 rows; none of the malicious rows exist. |
| `ConcurrentImportTests.Searches_remain_consistent_while_imports_are_running` | Four workers import 4,800 rows in 75-row batches while API searches loop: no search errors, page sizes stay consistent, every returned id belongs to the tenant, caller/B rows never appear, totalCount never decreases, and partial counts are observed. |

### 10.2 API smoke checks (`docs/evidence/phase3-search-api.log`)

A 59-check PowerShell smoke script against a running API verified defaults, sorting, nulls-last, all
filters, combined filters, validation errors, pagination boundaries, page beyond `totalPages`, empty
results, caller exclusion, tenant isolation (Alice/Acme vs Bob/Globex), 401s and SQL translation:
**59 pass, 0 fail**.

### 10.3 UI end-to-end checks (`docs/evidence/phase4-frontend-e2e.log`)

A headless Microsoft Edge harness (Playwright Core, kept outside the repo) drove the real React app and
API through 93 checks covering route guards, register validation/password rules/invite normalization/
duplicate email across tenants, login error and success, `sessionStorage` tokens, default search,
sorting, pagination bounds, page-size changes, Reset, empty state, every filter type, debounced typing
(one request), URL reload sync, invalid date/age ranges, "Never" on the last page, loading indicators,
aborted request → network error + Retry, transparent token refresh, failed refresh → login banner,
re-login and logout: **93 pass, 0 fail**, zero uncaught page errors. The temporary test users were
deleted from the local database afterwards.

### 10.4 Tenant-isolation checks you can run yourself

```powershell
# Connect as the runtime role (password from .env)
psql -h localhost -p 5433 -U app_user -d candidate_search
```

```sql
-- 1) fail closed: no tenant set -> 0 rows even if the table has data
SELECT count(*) FROM candidates;

-- 2) scope to one tenant for this transaction; substitute a real tenant id
BEGIN;
SELECT set_config('app.tenant_id', '<tenant-uuid>', true);
SELECT count(*) FROM candidates;                       -- only this tenant's rows
SELECT count(*) FROM candidates WHERE tenant_id = '<other-tenant-uuid>';  -- 0
ROLLBACK;

-- 3) app_user is not privileged and is subject to RLS
SELECT current_user, rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user;
```

The automated equivalents (including cross-tenant INSERT/UPDATE attempts returning `42501`) are in
`CrossTenantAccessTests.Row_level_security_enforces_isolation_for_the_non_owner_app_user` and the
concurrent-import tests; raw output is in `docs/evidence/phase5-tests.log`.

---

## 11. Bulk data loader and benchmarks

Full benchmark report (environment, method, tables, analysis, raw log index):
**[`docs/BENCHMARKS.md`](docs/BENCHMARKS.md)**.

### 11.1 Bulk loader

`scripts/data/load-candidates.mjs` (Node built-ins only) streams synthetic candidates into PostgreSQL
as the non-owner `app_user` role with RLS enabled:

- Resolves tenants from invite codes (default `ACME-2026,GLOBEX-2026`) and alternates batches between
  them; each batch runs in its own transaction with `SET LOCAL app.tenant_id = ...`.
- Streams CSV via `psql \copy ... FROM STDIN (FORMAT csv)` into a temporary staging table, then
  `INSERT INTO candidates (...) SELECT ... FROM import_batch ON CONFLICT (email) DO NOTHING RETURNING 1`.
  Batch boundaries are round-tripped through a `BATCH_DONE <n>` marker so only one batch is in flight per
  worker.
- Rows are deterministic for each index (`--seed`), distributed over ages 21–60, all genders/
  educations, 36 locations, created-at over the last 365 days, last-login NULL for ~15% of rows.
  Emails are `<prefix>-<index>@bulk.example.test`. Bulk rows carry a non-bcrypt password marker
  (`!bulk-import-no-login`) so they can never be used to log in (login returns the generic 401).
- Safe to re-run: `ON CONFLICT (email) DO NOTHING` skips already imported rows.

Requirements: `psql` on `PATH` or `PSQL` set to the full path; `.env` with `ConnectionStrings__Default`.
Settings come from `.env` (the script also honors environment variables already set).

```powershell
$env:PSQL = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'   # if psql is not on PATH
# 100,000 rows (indexes 0..99999)
node scripts/data/load-candidates.mjs --rows 100000 --start 0 --prefix bench
# +900,000 rows to reach 1,000,000
node scripts/data/load-candidates.mjs --rows 900000 --start 100000 --prefix bench
# +9,000,000 rows to reach 10,000,000 (single process shown; or use load-parallel below)
node scripts/data/load-candidates.mjs --rows 9000000 --start 1000000 --prefix bench
```

`scripts/data/load-parallel.mjs` runs several loader workers over disjoint index ranges and writes a
summary log:

```powershell
node scripts/data/load-parallel.mjs --rows 8050000 --start 1950000 --workers 4 `
  --prefix bench --log-prefix docs/evidence/bench-load-10m-worker
```

Note from the benchmarks: loading millions of rows while all 10 indexes are live is slow (random
index-leaf I/O saturates a consumer SSD; see §11.3). For a large load, the faster method used for the
last 6.79M rows of the benchmark was to drop the 8 secondary search indexes, load the gaps in parallel,
then recreate the indexes exactly as in `20261228144948_AddSearchIndexes.cs` (`CREATE INDEX ...`) and run
`ANALYZE candidates;`. Do not leave the dataset without those indexes before running search benchmarks.

To delete a bulk dataset later (connect as a role that can bypass RLS, e.g. `postgres`/`app_owner`):

```sql
DELETE FROM candidates WHERE email LIKE 'bench-%@bulk.example.test';
VACUUM (ANALYZE) candidates;   -- or TRUNCATE candidates if you want to remove all candidates
```

### 11.2 k6 search test

`benchmarks/search.js` is a k6 constant-arrival-rate test. Its `setup()` registers and logs in one fresh
user in each demo tenant via the public API (no stored passwords needed), then VUs send a rotating mix
of 8 queries (default sort, page 2, age range + age sort, education + gender, location trigram search,
last-login range, combined filters, deep page/age-sort) alternating tenants.

```powershell
k6 run -e BASE_URL=http://localhost:5080 -e RATE=30 -e DURATION=30s -e PRE_VUS=60 -e MAX_VUS=150 benchmarks/search.js
```

Thresholds: `http_req_failed < 1%`, `checks > 99%`, `http_req_duration p(95) < 1500 ms`. The script
records custom per-query latency Trends and failure counters in addition to k6's built-in HTTP metrics.
Each run adds two searchable `k6.*@bench.example.test` user rows to the demo tenants.

For the **during-inserts** runs, start a bulk loader in the background and run `benchmarks/search.js`
while it is inserting (the evidence logs record row counts at the start and end of the k6 run).

### 11.3 Results summary

Hardware: AMD Ryzen 5 5600H (6 cores / 12 logical processors), 15.3 GB RAM, single 476.9 GB NVMe SSD
(Samsung MZVL8512HELU-00BH1), Windows 11; PostgreSQL 18.1 on the same machine (`localhost:5433`,
`shared_buffers=128MB`, `work_mem=4MB`, `max_connections=100`); API (Kestrel) on `localhost:5080`;
dotnet SDK 10.0.405; Node 22.16.0; k6 v2.4.0. k6, the API, the loader and PostgreSQL all share this
machine's CPU/disk. Full tables and per-query detail: [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md).

| Dataset (bench rows) | Load step | Rows inserted | Elapsed | Insert rate |
| --- | --- | ---: | ---: | ---: |
| 100,000 | 0 → 100k (1 process, all indexes live) | 100,000 | 5.76 s | 17,352 rows/s |
| 1,000,000 | +900k (1 process, all indexes live) | 900,000 | 82.74 s | 10,877 rows/s |
| 10,000,000 | sequential phase (1 process, all indexes live; stopped at 1.95M) | 950,000 | ~260 s | ~3,615 rows/s |
| 10,000,000 | parallel full-index attempt (4 workers; stopped at 3.21M after random-index disk saturation) | 1,260,000 | 451.8 s | ~2,788 rows/s aggregate (~697/worker) |
| 10,000,000 | four gaps loaded by 4 workers after dropping the 8 secondary indexes (3.21M → 10M) | 6,790,000 | 91.88 s | 73,903 rows/s aggregate |
| 10,000,000 | rebuild the 8 secondary indexes + `ANALYZE` (not a load; required before search benchmarks) | — | 171.13 s + 1.65 s | — |

The final dataset was verified contiguous: 10,000,000 rows, indexes 0..9,999,999. Loading + index work
itself took ~18 minutes of wall-clock time in total. All phases and the dropped-index trade-off are
explained in [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md#load-results).

Steady-state search (k6 constant arrival rate, 30 s):

| Dataset | Run | Requests | Requests/s | Avg latency | p95 latency | Errors |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 100,000 | 30 rps offered, 60 VUs pre-allocated | 905 (901 searches + 4 setup) | 29.14 | 11.28 ms | 21.21 ms | 0 (0.00%) |
| 1,000,000 | 30 rps offered, 60 VUs pre-allocated | 904 (900 searches + 4 setup) | 29.03 | 129.24 ms | 221.55 ms | 0 (0.00%) |
| 10,000,000 | 30 rps offered, pre-VACUUM (overloaded) | 267 (263 searches + 4 setup) | 4.51 | 24.31 s | 36.77 s | 36.32% (97/267) |
| 10,000,000 | 2 rps offered, post-VACUUM | 64 (60 searches + 4 setup) | 2.06 | 914.52 ms | 2.71 s | 0 (0.00%) |

**10M result is a real failure of the 30-rps target, not a hidden one.** The 30-rps run crossed all
three thresholds: checks 63.11% (`rate>0.99`), p95 36.77 s (`p95<1500ms`), failures 36.32%
(`rate<0.01`), with 638 dropped iterations and 97 HTTP 500s: 89 requests waited 15 s for a free pooled
connection and hit Npgsql's `The connection pool has been exhausted ... Timeout (currently 15 seconds)`;
8 hit the default 30 s command timeout (`Timeout during reading attempt`). See
`docs/evidence/bench-search-10m-api-errors.log`. At 2 rps after VACUUM it was error-free (checks 100%)
but still missed the p95 < 1.5 s target (2.71 s).
`EXPLAIN (ANALYZE, BUFFERS)` showed why: the page query with `ORDER BY created_at ... LIMIT 10` takes
0.15–0.18 ms, but every request also runs an exact `COUNT(*)` over the tenant's ~5M rows, which takes
~0.5–0.7 s per request (parallel sequential scan, or PG 18.1's parallel index-only scan after VACUUM)
and saturates 6 cores/12 threads under 30 rps. Caching/precomputed counts or approximate counts would
fix this at the cost of the "exact count from PostgreSQL per request" semantics; that trade-off and the
full evidence are in [`docs/BENCHMARKS.md#findings-and-trade-offs`](docs/BENCHMARKS.md#findings-and-trade-offs).

Search **during inserts** (k6, 30 iterations/s target, 120 s, max 150 VUs, while the loader was inserting):

| Run | API DB pool | Dataset during run | Requests/s achieved | Avg | p95 | Errors (`http_req_failed`) | Notes |
| --- | --- | --- | ---: | ---: | ---: | ---: | --- |
| A | default (up to 100) | 1.17M → 1.47M (1 sequential loader) | 28.69 | 1.98 s | 5.62 s | 4.91% (174/3,541) | All 174 failures were PostgreSQL `53300` "remaining connection slots are reserved for roles with the SUPERUSER attribute". 64 dropped iterations. |
| B | `Maximum Pool Size=80` | 2.15M → 2.49M (4 parallel loaders) | 15.46 | 8.59 s | 15.71 s | 0.00% (0/2,043) | Connection errors eliminated, but at 30 rps the workload was saturated: 1,561 dropped iterations, API log has 0 exceptions. Heavier DB contention than run A (4 loaders vs 1), so latency is not directly comparable. |

Root cause of run A and mitigation: the Npgsql default pool (100) equalled PostgreSQL's
`max_connections=100` (3 reserved for superusers), so under 113 active (115 allocated) slow requests plus
the loader, new physical connections failed with `53300` (the exception type and count were observed in
the API process log at the time; that transient shell log is not in the repo). `.env.example`,
`docker-compose.yml` and the local `.env` now set `Maximum Pool Size=80`, leaving room for the
loader/admin sessions; run B confirms the API no longer returns connection-slot errors. Pool sizing is
not a capacity fix: in the overloaded 10M 30-rps run, 89 of 97 errors were connection-pool wait timeouts
(15 s) and 8 were command timeouts (30 s). The remaining latency under heavy load is a capacity/tuning
trade-off documented in `docs/BENCHMARKS.md`.

---

## 12. Assumptions

- **Registered accounts without a profile** still appear in candidate search (except the caller) because
  the single `candidates` table holds credentials and profile together; missing fields are rendered as
  `"—"` and missing last login as `"Never"`. Bulk-imported rows carry a non-login marker and can never
  log in.
- **UTC** is used for "today" (age calculation and age bounds) and for date-range filters (inclusive UTC
  days).
- **Email is globally unique** across tenants (`409` also across tenants), and stored normalized
  (`trim` + lowercase). Invite codes are normalized (`trim` + uppercase).
- **Refresh tokens survive access-token logout** only until expiry (stateless JWT); logout revokes the
  presented refresh token. No refresh-token-family reuse detection beyond single-use rotation.
- **Bulk demo rows**: the synthetic generator uses a small built-in list of names/locations/educations
  and deterministic hashing; it is meant for volume/performance testing, not realistic distribution.
- **Scoped parameter limits**: page `1..1,000,000`, page size `10/20/50`, age `0..120`, dates
  `1900-01-01..2100-12-31`, location ≤ 200 chars. These are deliberate safeguards, not in the brief.
- **Demo tenants** `ACME-2026` / `GLOBEX-2026` and the demo password `Str0ng!Passw0rd` (for
  `seed-sample-candidates.sql` rows only) exist for local demonstration/testing; do not reuse them
  publicly.
- **k6 setup accounts** (`k6.acme.*`, `k6.globex.*`) accumulate as candidates when benchmarks are run.
- **Docker**: Compose service names/ports were written to match `.env` (`Host=db;Port=5432` inside
  Compose, `localhost:5433` from the host) but were not executed here because Docker is unavailable.

---

## 13. Trade-offs and design decisions

- **Single `candidates` table** simplifies "exclude me" and registration, at the cost of nullable profile
  columns and a wide row; splitting credentials from profiles is the natural next normalization step.
- **EF query filters + PostgreSQL RLS** (defence in depth). EF filters keep generated SQL tenant-aware
  and RLS protects even direct `app_user` SQL. `app_owner` intentionally bypasses RLS for migrations and
  seed scripts; never use `app_owner` as the runtime connection. RLS is not `FORCE`d for that reason.
- **`= ANY` instead of literal `IN`**: EF Core 10 translates `education.Contains(...)` to PostgreSQL
  `= ANY($1)`; it is semantically `IN` and still index-usable on `(tenant_id, education)`.
- **Offset pagination** (`Skip`/`Take`) is simple and matches the page-number UI, but deep pages get
  slower as the offset grows; keyset pagination would be the next step for very large offsets. The
  `page` cap (1,000,000) bounds work.
- **Sorting with `(column IS NULL)` prefix** guarantees NULLs last in both directions at the cost of an
  expression index per sort (already added for last login and DOB).
- **Location search** uses trigram GIN for substring matching; it matches anywhere in the string, not
  just city start, and the select list of 36 synthetic cities gives realistic-ish cardinality. Exact
  city matching would be cheaper but less flexible.
- **Age computed in the API** from DOB after the page query keeps SQL simple and correct over time.
- **No application-level result cache**: PostgreSQL buffers and the OS page cache do the caching, so
  each search reflects committed imports immediately.
- **JWT access tokens are stateless** → logout cannot revoke them before expiry (≤15 min); short lifetime
  limits exposure. Refresh tokens are opaque + hashed + rotating.
- **Npgsql connection pool size** is explicitly capped at 80 below PostgreSQL's default 100; raising
  PostgreSQL `max_connections` and the pool together is the tuning path for much higher API concurrency
  (see benchmark analysis).
- **Bulk loader** uses `psql` + `\copy` to a staging table per batch, trading some insert overhead
  (staging table, commit per 5,000 rows, all indexes maintained live) for idempotent batches, bounded
  transactions and a zero-npm-dependency implementation. For one-off maximum-speed initial loads,
  dropping/rebuilding secondary indexes or loading with `COPY` directly would be faster but would make
  the measured insert rate less representative of normal operation.
- **Frontend** keeps the applied search in the URL (shareable/refresh-safe) with a 400 ms debounce on
  form changes; a shared single-flight refresh avoids stampedes when several requests see 401 at once.
- **UI E2E** used an ad-hoc Playwright-core script against installed Edge (not added to the repo to avoid
  a heavy browser dependency); backend integration tests are committed and runnable with `dotnet test`.

---

## 14. Troubleshooting

| Symptom | Cause / fix |
| --- | --- |
| API exits at startup: signing key error | `.env` still has `Jwt__SigningKey=replace-me`, or the key is shorter than 32 chars. Generate a 48-byte random key. |
| `Could not start psql (psql): spawnSync psql ENOENT` from the loader | `psql` is not on `PATH`. Install PostgreSQL client tools or set `$env:PSQL = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'`. |
| `Invite code "..." was not found in tenants` | Run `scripts/db/seed-demo.sql` (or pass your own `--tenants CODES`). |
| Registration returns `Invite code is not valid.` | The invite code does not exist; codes are trimmed and uppercased before lookup. Use `ACME-2026` after seeding. |
| `Email is already taken.` (`409`) | Emails are unique globally across tenants. Use another email. |
| Migration/connection failure `28P01: password authentication failed` | Passwords in `.env` connection strings are out of sync with `APP_OWNER_PASSWORD`/`APP_USER_PASSWORD` (with Docker, also recreate the volume after changing passwords: `docker compose down -v`). |
| `relation "candidates" does not exist` / pending model changes | Apply migrations: `dotnet ef database update --project backend/CandidateSearch.Api` (local) or let Compose start with `Database__MigrateOnStartup=true`. |
| PostgreSQL error `42501: new row violates row-level security policy` | You connected as `app_user` without `app.tenant_id` set for the transaction, or tried to write another tenant's id. Use `SET LOCAL app.tenant_id = '<tenant-uuid>'` in the transaction, or run migrations/seeds as `app_owner`/`postgres`. |
| `53300: remaining connection slots are reserved for roles with the SUPERUSER attribute` | The API pool + other `app_user` sessions exceeded PostgreSQL's connection slots. Keep `Maximum Pool Size` at least ~15–20 below `max_connections` (default in `.env.example` is 80 vs 100), or raise `max_connections` on the server and in the connection string. |
| k6 returns many HTTP 500s at 10M rows; API log shows `The connection pool has been exhausted ... Timeout (currently 15 seconds)` or `Timeout during reading attempt` | Each search runs an exact `COUNT(*)` over the tenant's rows (~0.5–0.7 s at 10M on this machine); at 30 rps those scans saturate the DB, requests queue behind the pool cap and hit the 15 s pool timeout / 30 s command timeout. Lower the offered rate, tune PostgreSQL/cache, or precompute/cache counts (see [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md#findings-and-trade-offs)). |
| `dotnet test` fails connecting to the DB | Tests read `.env` from the repo root and need PostgreSQL running with migrations applied (the fixture sets `Database__MigrateOnStartup=true` and applies pending migrations, but the database and roles must exist). |
| API returns `401` after 15 minutes | Access token expired; the frontend refreshes automatically once. Use refresh token or log in again. Access tokens are not revoked by logout. |
| Vite dev server: `/api` requests fail | Ensure the API is on `http://localhost:5080`; `vite.config.ts` proxies `/api` there. For other hosts/ports update the proxy target and `Cors__AllowedOrigin`. |
| k6 exits with code 99 / thresholds crossed | Expected when a threshold fails (e.g. p95 above 1500 ms or errors ≥ 1%). Inspect the summary; thresholds are guardrails, not hidden. During heavy imports try a lower `RATE` or inspect pool/DB contention. |
| k6 `setup register failed` | API/database not reachable, or invite codes don't exist. Check `/health` and `seed-demo.sql`; override with `-e ACME_INVITE=... -e GLOBEX_INVITE=...`. |
| Bulk load is slow / disk full | With all 10 indexes live, random index maintenance saturates a consumer SSD: measured throughput fell from 17k rows/s (100k) to ~3.6k rows/s (1.95M), and four parallel indexed workers gave only ~2.8k rows/s aggregate. For large loads, drop the 8 secondary search indexes, load in parallel (`load-parallel.mjs` or per-range `load-candidates.mjs`), then rebuild the indexes (see `docs/BENCHMARKS.md`; 6.79M rows loaded at 73.9k rows/s, rebuild 171 s). 10M rows need roughly 6–8 GB plus WAL; delete a dataset afterwards with the SQL in §11.1. |
| Windows PowerShell: env var with dots not visible to `dotnet` | Use `${env:Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command}='Information'` syntax. |
| Vite dev server or API processes keep files locked on rebuild | Stop the running API / Vite before `dotnet build` / `npm run build`. |

---

## 15. Task status

| Phase | Status | Evidence |
| --- | --- | --- |
| 1. Database (schema, migrations, roles, RLS foundation, Compose `db`) | Done | migrations, `scripts/db/init/01-roles.sh`, §6 |
| 2. Auth (register, login, JWT, refresh tokens, logout, Swagger, API image + Compose service) | Done | §7, Phase 2 checks described in project history; Swagger `/swagger` |
| 3. Search API (all filters, sorting, pagination, validation, caller exclusion, tenant isolation, indexes) | Done | `docs/evidence/phase3-search-api.log` (59/59 pass), §8 |
| 4. Frontend (auth pages, search page, all states, debounce + URL sync, refresh handling) | Done | `docs/evidence/phase4-frontend-e2e.log` (93/93 pass), `npm run build` clean |
| 5. Tenancy + concurrent-import tests | Done | 8/8 xUnit tests pass, `docs/evidence/phase5-tests.log` |
| 6. Data scripts (100k / 1M / 10M) + k6 search benchmarks during inserts | Done (results in `docs/BENCHMARKS.md`) | `docs/evidence/bench-*.log`, `benchmarks/search.js`, `scripts/data/*.mjs` |
| 7. Documentation, runbook, AI usage note | Done | this README + `docs/BENCHMARKS.md` + `docs/evidence/` |

### Incomplete work and limitations

- **Docker image build and `docker compose up` were not run** – Docker/WSL is not installed on the
  authoring machine. `backend/Dockerfile` and `docker-compose.yml` were reviewed and the Compose file was
  syntax-checked, but no container was built or started. The Compose path should be treated as untested.
- **UI E2E harness is not committed** – the 93-check Playwright-core script ran from a temporary folder
  against installed Edge and the Vite dev server; its real output log is committed, but you cannot rerun
  that exact script from the repo (the React app and API themselves are fully in the repo, and the
  backend integration tests are committed).
- **No frontend unit test framework** (Vitest/Jest) is configured; frontend verification was the E2E
  run plus `tsc --noEmit`/Vite build.
- **Benchmarks are single-machine / loopback**: k6, the API, PostgreSQL and the bulk loader share one
  6-core laptop and its SSD, so latencies include resource contention that separate machines would not
  have. The during-inserts runs are stress scenarios, not a production capacity plan; the later run with
  the capped pool shows that 30 rps is too much offered load while four bulk loaders saturate the
  database (dropped iterations and multi-second latencies). Results are reported as measured, including
  errors and thresholds crossed.
- **10M-row search scaling limit (measured, not solved)**: at 10M rows the 30 rps k6 run failed all
  thresholds (avg 24.31 s, p95 36.77 s, 36.32% HTTP failures: 89 connection-pool wait timeouts at 15 s
  and 8 command timeouts at 30 s, 638 dropped iterations), and even at 2 rps after VACUUM the p95 was
  2.71 s (>1.5 s target, 0 errors). Page
  retrieval is sub-millisecond; the exact `COUNT(*)` over ~5M tenant rows per request (~0.5–0.7 s) is
  the bottleneck. Mitigations such as precomputed/cached or approximate counts, covering indexes,
  bigger `shared_buffers`/DB host, and backpressure are documented in
  [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md#findings-and-trade-offs) but were not implemented because
  they change the exact-count-per-request behaviour required by the brief.
- **Bulk load methodology changed mid-way for the 10M dataset**: the first 3.21M rows were loaded with
  all indexes live; the remaining 6.79M rows were loaded with only PK + unique email live and the 8
  secondary indexes were rebuilt afterwards (171 s). Both rates are reported; see
  `docs/evidence/bench-load-10m-phases.notes.txt`.
- **Not implemented (out of scope for the brief)**: password reset/email verification, account lockout
  or rate limiting, refresh-token-family reuse detection beyond single-use rotation, tenant admin UI,
  candidate profile editing/creation UI (candidates are created by registration or import), CSV file
  upload UI, server-sent pagination cursors/keyset paging (deep OFFSET pages remain costly), count
  caches/approximate counts, scheduled VACUUM, audit logs, and HTTPS/termination config.

---

## 16. Time spent (estimate)

Not tracked with a stopwatch; approximations based on logs/session timestamps:

| Phase | Approx. effort |
| --- | --- |
| 1–2. Database + authentication (incl. local PostgreSQL setup, migrations, manual checks) | ~3–4 hours (earlier sessions) |
| 3. Search API, indexes, smoke verification | ~45–60 min |
| 4. Frontend implementation, build, headless Edge E2E | ~1–1.5 hours |
| 5. xUnit test project, concurrent import tests, evidence log | ~30 min |
| 6. Bulk loader (+ parallel helper), k6 script, 100k → 1M → 10M load, benchmarks, EXPLAIN analysis | ~1.5–2 hours wall-clock (loading + index rebuild ~18 min; the rest is k6 runs, diagnosis, index rebuild/ANALYZE/VACUUM and log capture) |
| 7. README, runbook, benchmark report, evidence cleanup | ~30–45 min |
| **Total (rough)** | **~8–10 hours** |

The benchmark numbers in `docs/BENCHMARKS.md` come directly from machine-generated logs, not estimates;
the ~18 min figure for loading/index work is a sum of measured phase durations (see
`docs/evidence/bench-load-10m-phases.notes.txt`).

---

## 17. AI usage disclosure

This project was built with an AI coding assistant: **DeepSeek V4.1 Flash via the OpenCode coding
agent**, working from the assessment brief and the author's phased prompts. The assistant wrote the
application code, migrations, tests, scripts and documentation, ran them locally, captured the logs in
`docs/evidence/`, and recorded the benchmark outputs shown in `docs/BENCHMARKS.md` / this README. No
test or benchmark results were invented; where something could not be executed (Docker build/compose,
the committed UI E2E script), it is disclosed above. As the candidate submitting this work, review and
understand the code so you can explain every part of it, and disclose AI assistance as required by the
assessment.

Quick pointers for the walkthrough:

- **Tenant isolation**: `TenantTransactionMiddleware` → `TenantScope.BeginAsync` sets both
  `TenantContext.TenantId` (EF query filters in `AppDbContext`) and PostgreSQL `set_config('app.tenant_id',
  ..., true)` (RLS policies in the `AddTenantIsolation` migration).
- **Search query**: `Services/CandidateSearchService.cs` (validation, age→DOB bounds, sorting with NULLs
  last, SQL `Skip`/`Take`, caller exclusion, counts).
- **Search UI**: `frontend/src/pages/SearchPage.tsx`, `frontend/src/lib/searchParams.ts`,
  `frontend/src/api/client.ts`.
- **Tests**: `backend/CandidateSearch.Tests/*.cs`; **bulk loader**: `scripts/data/load-candidates.mjs`;
  **k6**: `benchmarks/search.js`.
