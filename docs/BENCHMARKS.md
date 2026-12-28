# Benchmarks and load-test report

Everything in this report is copied from real runs on the authoring machine; the raw logs are committed
in [`docs/evidence/`](evidence/). No numbers are estimated or fabricated. The only estimates are clearly
marked as such (for example "~18 min" sums of measured phase durations).

- [Environment](#environment)
- [Dataset and loading method](#dataset-and-loading-method)
- [Load results](#load-results)
- [Search benchmark method](#search-benchmark-method)
- [Steady-state search results](#steady-state-search-results)
- [Search during inserts](#search-during-inserts)
- [Findings and trade-offs](#findings-and-trade-offs)
- [Raw evidence index](#raw-evidence-index)
- [Caveats](#caveats)

## Environment

From [`docs/evidence/benchmark-environment.log`](evidence/benchmark-environment.log) (captured
2026-12-28, before loading), plus database stats at the end:

| Item | Value |
| --- | --- |
| CPU | AMD Ryzen 5 5600H with Radeon Graphics — 6 cores / 12 logical processors, max 3301 MHz |
| RAM | 15.3 GB total visible |
| Disk | 1 physical SSD: Samsung MZVL8512HELU-00BH1, NVMe, 476.9 GB. At capture: C: 3.7 GB free of 279.7 GB, E: 34.8 GB free of 195.3 GB. At the end of the 10M load: E: 28.4 GB free. |
| OS | Windows 11 Home Single Language 10.0.26300 |
| PostgreSQL | 18.1, x86_64-windows, local `localhost:5433`, data directory `E:/pgdata` |
| PostgreSQL settings (defaults) | `shared_buffers=128MB`, `work_mem=4MB`, `maintenance_work_mem=64MB`, `effective_cache_size=4GB`, `max_connections=100`, `max_parallel_workers_per_gather=2`, `synchronous_commit=on`, `random_page_cost=4` |
| API | Kestrel on `http://localhost:5080`, `ASPNETCORE_ENVIRONMENT=Production`, EF Core command logging at `Warning` (no per-query SQL logging) |
| API DB pool | Npgsql default (up to 100) for 100k/1M steady runs and during-inserts run A; `Maximum Pool Size=80` in `.env` from during-inserts run B onward |
| Runtime | .NET SDK 10.0.405; Node v22.16.0; k6 v2.4.0 |
| Shared machine | k6, the ASP.NET Core API, PostgreSQL and the bulk loaders all ran on this one laptop, over loopback |

Test environment files (`benchmark-environment.log`, `bench-db-stats.log`) were later normalized from
UTF-16/UTF-8-with-BOM to UTF-8; their text content is unchanged.

## Dataset and loading method

`scripts/data/load-candidates.mjs` creates deterministic synthetic rows for the two demo tenants
(`ACME-2026`, `GLOBEX-2026`) and inserts them through `psql` as `app_user` with PostgreSQL RLS active:

- Emails `bench-<index>@bulk.example.test` (prefix `bench`), independently generated for each index, so
  row ranges can be loaded by parallel workers and `ON CONFLICT (email) DO NOTHING` makes re-runs safe.
- Per batch (5,000 rows, one transaction): `SET LOCAL app.tenant_id`, stream CSV with `\copy` into a
  temporary staging table (`ON COMMIT DELETE ROWS`), then
  `INSERT INTO candidates (...) SELECT ... FROM staging ON CONFLICT (email) DO NOTHING RETURNING 1`, and
  read the inserted count back through a `BATCH_DONE <n>` marker. There is one batch in flight per
  worker.
- Attributes are deterministic functions of index/seed: ages 21–60 via date of birth, genders
  Female/Male/Other (48/48/4), the five educations, 36 locations (many with commas), `created_at` within
  the last 365 days, ~15% `last_login_at` NULL. `password_hash` is the sentinel
  `!bulk-import-no-login`, so these rows can never log in (verified:
  [`bulk-row-login-401.log`](evidence/bulk-row-login-401.log), 401 in 40.6 ms).
- Batches alternate tenants, starting with the first tenant (`ACME-2026`).

Final database state ([`bench-db-stats.log`](evidence/bench-db-stats.log)):

| Metric | Value |
| --- | ---: |
| Bench rows (`bench-%@bulk.example.test`) | 10,000,000 |
| Bench index range / contiguous | 0..9,999,999, contiguous = true |
| Non-bench rows (demo/sample users, k6 setup users) | 107 |
| Total `candidates` | 10,000,107 |
| Tenants | 2 (`ACME-2026` 5,015,000 bench; `GLOBEX-2026` 4,985,000 bench) |
| Tenancy | `rls_enabled=true`, `rls_forced=false` (owner/migrations exempt; runtime role is not) |
| Database size | 5,605 MB |
| `candidates` heap / indexes / total | 1,652 MB / 3,943 MB / 5,596 MB |

The 30,000-row difference between tenants comes from alternating batches on odd batch counts/partial
last batches in phases 3–5 (batch parity), not from dropped rows.

### Load phases

The dataset was grown incrementally so k6 could be run at 100k and 1M with the same prefix. Measured
phase results (raw logs linked below):

| Phase | What happened | Rows in dataset after | Rows inserted in phase | Elapsed (measured) | Rate | Logs |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| 1 | 1 process, all 10 indexes live, rows 0..99,999 | 100,000 | 100,000 | 5.76 s | 17,352 rows/s | [`bench-load-100k.log`](evidence/bench-load-100k.log) |
| 2 | 1 process, all indexes live, rows 100,000..999,999 | 1,000,000 | 900,000 | 82.74 s | 10,877 rows/s | [`bench-load-1m.log`](evidence/bench-load-1m.log) |
| 3 | 1 process, all indexes live, rows 1,000,000..1,949,999; stopped once throughput fell to ~3.6k/s | 1,950,000 | 950,000 | ~260 s (last logged progress 935,000 at 258.6 s) | ~3,615 rows/s (last logged cumulative) | [`bench-load-10m-sequential-phase.log`](evidence/bench-load-10m-sequential-phase.log) |
| 4 | 4 parallel workers, all indexes live, 63 batches each in disjoint slices (stopped; disk IO saturated) | 3,210,000 | 1,260,000 (315,000 per worker) | 451.8 s per worker | ~697 rows/s per worker (~2,788 rows/s aggregate) | [`bench-load-10m-fullindex-w1..4.log`](evidence/bench-load-10m-fullindex-w1.log) |
| 5a | Dropped the 8 secondary search indexes (kept PK + unique email) | 3,210,000 | — | 2.9–22.6 ms per DROP | — | [`bench-index-drop.log`](evidence/bench-index-drop.log) |
| 5b | 4 parallel workers loaded the four remaining contiguous gaps (1,697,500 rows each = 6,790,000) | 10,000,000 | 6,790,000 | 91.88 s wall (90.97–91.49 s per worker) | 73,903 rows/s aggregate (18,554–18,660 rows/s per worker) | [`bench-load-10m-fast-w1..4.log`](evidence/bench-load-10m-fast-w1.log), [`bench-load-10m-fast-summary.log`](evidence/bench-load-10m-fast-summary.log) |
| 6 | Rebuilt the 8 secondary indexes from the migration definitions, then `ANALYZE candidates` | 10,000,000 | — | 171.13 s total CREATE INDEX + 1.65 s ANALYZE (session `maintenance_work_mem=512MB`, `max_parallel_maintenance_workers=2`) | — | [`bench-index-rebuild.log`](evidence/bench-index-rebuild.log) |
| 7 | `VACUUM (ANALYZE) candidates` before the low-rate 10M run | 10,000,000 | — | 2.81 s | — | [`bench-vacuum-10m.log`](evidence/bench-vacuum-10m.log) |

Approximate wall time for loading and index work itself: ~1,065 s (~17.8 min), excluding the k6 runs and
analysis pauses. Index rebuild breakdown:

| Index | Build time |
| --- | ---: |
| `ix_candidates_tenant_created` | 36.447 s |
| `ix_candidates_tenant_last_login_desc` | 26.491 s |
| `ix_candidates_tenant_last_login_asc` | 25.095 s |
| `ix_candidates_tenant_dob` | 24.219 s |
| `ix_candidates_tenant_dob_asc` | 24.043 s |
| `ix_candidates_tenant_location_trgm` (GIN, pg_trgm) | 18.234 s |
| `ix_candidates_tenant_gender` | 8.829 s |
| `ix_candidates_tenant_education` | 7.774 s |
| **Total** | **171.132 s** |

Phase notes are in [`bench-load-10m-phases.notes.txt`](evidence/bench-load-10m-phases.notes.txt).

Why phase 5 dropped indexes: with all indexes live, single-process load throughput fell from 17.4k
rows/s (100k) and 10.9k rows/s (1M) to ~3.6k rows/s at 1.95M, and four parallel indexed workers made it
worse (2.8k rows/s aggregate). While phase 4 ran, Windows disk counters showed ~7,000–8,900 transfers/s
and under 12% idle time: random leaf-page maintenance on the large btree indexes and the GIN pending
list dominated. Loading the four gaps with only PK + unique email live took 91.88 s (73.9k rows/s
aggregate); recreating the 8 secondary indexes took 171.13 s, far cheaper than maintaining them
randomly for 6.79M rows. Total to finish the dataset with all indexes restored: ~265 s (91.9 + 171.1 +
1.6) versus extrapolating ~40+ minutes at the measured 2.8k rows/s rate with all indexes live.

## Search benchmark method

Script: [`benchmarks/search.js`](../benchmarks/search.js). k6 constant-arrival-rate executor:

- `setup()` registers and logs in one fresh user in each demo tenant via the real HTTP API, returning
  two access tokens (so no credentials are stored in the repo). Each k6 run therefore adds two
  `k6.*@bench.example.test` rows to `candidates`; they are searchable candidates like any other
  registered user without a profile.
- VUs pick a query by `(__ITER + __VU) % 8` and alternate tenants by `__ITER % 2`. Query mix:
  `default_created_desc`, `page2_size20_created_desc`, `age_25_35_asc`, `education_gender`,
  `location_pune`, `last_login_last_30d`, `combined_filters`, `age_desc_page3`.
- Metrics: k6 built-ins plus custom per-query trends (`query_<name>`) and failure counters
  (`query_<name>_failed`), and `unexpected_statuses`.
- Thresholds: `http_req_failed rate<0.01`, `checks rate>0.99`, `http_req_duration p(95)<1500 ms`.
  k6 exits with code 99 when a threshold is crossed; results below include runs that crossed them.
- Steady runs: `RATE=30 DURATION=30s PRE_VUS=60 MAX_VUS=150` unless stated otherwise. k6's
  `http_reqs` includes the 4 setup calls (2 register + 2 login); `iterations` counts search requests
  (plus setup is not an iteration; e.g. 905 http_reqs = 901 searches + 4 setup calls at 100k).

## Steady-state search results

Dataset was fully indexed for all steady runs. All 100k/1M runs were before the `.env` pool cap existed,
but at low concurrency only a few connections are used, so that change does not affect them.

| Dataset | Run | Searches (iterations) | HTTP requests (incl. 4 setup) | Requests/s | Avg latency | p95 latency | p99 latency | Errors (`http_req_failed`) | Checks | Dropped iterations |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100,000 | 30 rps offered, 30 s | 901 | 905 | 29.14 | 11.28 ms | 21.21 ms | 22.02 ms | 0 / 905 (0.00%) | 100.00% | 0 |
| 1,000,000 | 30 rps offered, 30 s | 900 | 904 | 29.03 | 129.24 ms | 221.55 ms | 315.30 ms | 0 / 904 (0.00%) | 100.00% | 0 |
| 10,000,000 | 30 rps offered, 30 s (before VACUUM) | 263 | 267 | 4.51 | 24.31 s | 36.77 s | 37.71 s | 97 / 267 (36.32%) | 63.11% | 638 |
| 10,000,000 | 2 rps offered, 30 s (after VACUUM) | 60 | 64 | 2.06 | 914.52 ms | 2.71 s | 3.12 s | 0 / 64 (0.00%) | 100.00% | 0 |

Raw summaries: [`bench-search-100k.log`](evidence/bench-search-100k.log),
[`bench-search-1m.log`](evidence/bench-search-1m.log),
[`bench-search-10m.log`](evidence/bench-search-10m.log) (+ `.meta.log`),
[`bench-search-10m-rate2.log`](evidence/bench-search-10m-rate2.log) (+ `.meta.log`).

Thresholds: 100k and 1M passed all three. The 10M 30-rps run crossed all three (checks 63.11% < 99%,
p95 36.77 s > 1.5 s, failures 36.32% > 1%). The 10M 2-rps run passed checks and failures but crossed the
p95 threshold (2.71 s > 1.5 s). Those failures are real results, analysed below.

Per-query latency detail:

| Query | 100k avg / p95 | 1M avg / p95 | 10M @ 30 rps avg / p95 / failed | 10M @ 2 rps avg / p95 |
| --- | --- | --- | --- | --- |
| `default_created_desc` | 7.78 / 8.66 ms | 138.25 / 228.35 ms | 23.86 s / 34.21 s / 12 | 1.66 s / 3.13 s |
| `page2_size20_created_desc` | 7.80 / 8.57 ms | 137.58 / 203.61 ms | 25.03 s / 35.99 s / 9 | 607.68 ms / 719.24 ms |
| `age_25_35_asc` | 4.10 / 4.64 ms | 72.49 / 152.08 ms | 24.91 s / 36.13 s / 12 | 332.27 ms / 877.79 ms |
| `education_gender` | 8.33 / 9.41 ms | 93.30 / 151.93 ms | 24.22 s / 36.97 s / 15 | 829.43 ms / 1.23 s |
| `location_pune` | 20.74 / 21.98 ms | 197.70 / 330.05 ms | 24.12 s / 37.43 s / 12 | 1.20 s / 1.61 s |
| `last_login_last_30d` | 7.15 / 8.02 ms | 134.37 / 187.31 ms | 24.77 s / 36.92 s / 11 | 1.12 s / 2.98 s |
| `combined_filters` | 16.99 / 18.32 ms | 103.64 / 157.07 ms | 24.67 s / 36.56 s / 16 | 837.14 ms / 1.10 s |
| `age_desc_page3` | 8.41 / 9.27 ms | 150.36 / 229.36 ms | 25.71 s / 35.30 s / 10 | 1.16 s / 2.43 s |

(For 10M @ 30 rps the table shows the k6 custom trend `http_req`-based query durations; the failed
column is the per-query `*_failed` counter. The 97 failed requests were all HTTP 500 responses:
**89** were `NpgsqlException: The connection pool has been exhausted, either raise 'Max Pool Size'
(currently 80) or 'Timeout' (currently 15 seconds)` — requests waited 15 s for a free pooled connection
and failed — and **8** were Npgsql command timeouts (`Timeout during reading attempt`, the default 30 s
command timeout). See [`bench-search-10m-api-errors.log`](evidence/bench-search-10m-api-errors.log),
extracted from the API process log. The 30-rps run added all 2 setup users successfully; 263 search
requests entered, 166 completed with checks, 97 failed.)

### Why the 10M steady runs behave this way

`EXPLAIN (ANALYZE, BUFFERS)` on the real 10M dataset as `app_user` with tenant A's
`app.tenant_id` ([`bench-explain-10m.log`](evidence/bench-explain-10m.log),
[`bench-explain-10m-postvacuum.log`](evidence/bench-explain-10m-postvacuum.log)):

| Query (tenant A, caller id 5 excluded) | Plan observed | Execution time | Buffers / notes |
| --- | --- | ---: | --- |
| Default page: `ORDER BY created_at DESC, id DESC LIMIT 10` | Index Scan using `ix_candidates_tenant_created` (top-N stops after 10 rows) | 0.146 ms (pre-VACUUM), 0.182 ms (post-VACUUM) | 10 hit + 4 read; page retrieval itself is cheap |
| Default count: `SELECT count(*) ...` (pre-VACUUM) | Parallel Seq Scan on `candidates` (2 workers), filter tenant & caller | 514.69 ms (567.94 ms incl. timing overhead) | 195,637 buffer reads + 15,821 hits (~1.56 GB of 8 kB pages) |
| Location count `location ILIKE '%Pune%'` (pre-VACUUM) | Parallel Seq Scan on `candidates` (2 workers), filter tenant/caller/location | 689.54 ms | 195,643 reads; 139,007 tenant rows match (~2.8%) — planner prefers seq scan over bitmap heap access at this selectivity |
| Default count post-VACUUM | Parallel Index Only Scan using `ix_candidates_tenant_created` (2 workers) | 648.22 ms (2,475 ms on the first cold run immediately after VACUUM) | 4,270,974 shared hits + 30,210 reads; PG 18.1 planner picks the covering index after the visibility map is set, but the measured time is still ~0.65 s per count |
| Location count post-VACUUM | Parallel Seq Scan (2 workers) | 673.97 ms | 211,427 buffer reads |

So the API's page query is sub-millisecond, but every search request also runs an exact `COUNT(*)` over
the tenant's ~5M rows (and with filters must evaluate them on millions of rows). At 30 rps, the offered
load demands ~30 × 0.5–0.7 s of parallel scan work per second — roughly 15–20+ concurrent count scans,
each with two parallel workers — on a 6-core/12-thread laptop with only 128 MB `shared_buffers`. Queries
queue up behind the 80-connection pool (89 requests failed after the 15 s connection-pool timeout and 8
more hit the 30 s command timeout), and the arrival rate collapses (4.5 completed req/s, 638
dropped iterations, 36.3% HTTP failures). Seeding 10k/1M datasets fits in cache and this cost stays
small (avg 129 ms at 1M); at 10M it dominates. At 2 rps (after VACUUM), queries do not queue: 0 errors
and 100% checks, but the 2.71 s p95 still exceeds the 1.5 s threshold because the exact-count scans take
0.65 s or more server-side and the k6 mix includes queries whose counts/filters are heavier (e.g.
default sort with 3.13 s p95, age-desc page 3 with 2.43 s p95).

The API+DB did not have an application cache or precomputed counts in this implementation; the brief
required counting in PostgreSQL per request, and that is what was measured.

## Search during inserts

Both runs used `RATE=30 DURATION=120s PRE_VUS=60 MAX_VUS=150` while a bulk loader was inserting.
Timestamps and row counts come from the `.meta.log` files; datasets change while the run is in flight.

| | Run A | Run B |
| --- | --- | --- |
| API DB pool | Npgsql default (up to 100) | `Maximum Pool Size=80` |
| Loader | 1 sequential loader, all indexes live | 4 parallel workers, all 10 indexes live |
| Row counts at k6 start → end | 1,170,000 → 1,465,000 | 2,150,000 → 2,490,000 |
| Loader insert rate during the k6 window | ~2,347 rows/s net (295,000 rows / 125.7 s including setup ramp) | ~2,509 rows/s net (340,000 rows / 135.5 s) |
| k6 searches (iterations) | 3,537 | 2,039 |
| HTTP requests (incl. 4 setup) | 3,541 | 2,043 |
| Requests/s (http_reqs) | 28.69 | 15.46 |
| Avg latency | 1.98 s | 8.59 s |
| Median / p90 / p95 / p99 | 1.32 s / 4.52 s / 5.62 s / 8.11 s | 7.87 s / 13.89 s / 15.71 s / 19.31 s |
| Errors (`http_req_failed`) | 174 / 3,541 = **4.91%** | 0 / 2,043 = **0.00%** |
| Checks succeeded | 95.08% (6,726 / 7,074) | 100.00% (4,078 / 4,078) |
| Dropped iterations | 64 | 1,561 |
| Active VUs (peak) | 113 active / 115 allocated (60 pre-allocated, limit 150) | 150 active / 150 allocated (60 pre-allocated, limit 150) |
| Raw summary | [`bench-search-during-inserts.log`](evidence/bench-search-during-inserts.log) | [`bench-search-during-inserts-pool80.log`](evidence/bench-search-during-inserts-pool80.log) |

Run A failures: the API process log observed at the time (a transient developer shell log outside the
repo, no longer present) contained exactly 174 unhandled `Npgsql.PostgresException 53300: remaining
connection slots are reserved for roles with the SUPERUSER attribute` exceptions, one per failed k6
request, and no other exception type. The committed k6 summary records the 174 failed checks and HTTP
500s; the API process log itself was not copied into the repo. Cause: the
Npgsql pool default (100) equalled PostgreSQL `max_connections=100`, of which 3 are reserved for
superusers; the API tried to open more than 97 `app_user` connections while 113 VUs held long-running
transactions and the loader used a connection too.

Run B after adding `Maximum Pool Size=80` to the local `.env` and restarting the API: 0 HTTP errors and
the new API process's log had 0 exceptions/`53300`s. However, with 4 indexed loader workers competing
and 150 VUs max, offered 30 rps exceeded capacity: only 2,039 of ~3,600 intended iterations completed
(1,561 dropped), average latency 8.59 s, p95 15.71 s. This is not a like-for-like comparison with run A
(1 sequential loader at 1.2–1.5M rows vs 4 parallel indexed loaders at 2.1–2.5M rows); it shows that the
pool cap removes connection-slot errors but cannot fix contention/throughput under an overloaded offered
rate.

Per-query detail is in the raw logs. Selected Run A numbers (avg / p95 / failed): default_created_desc
3.20 s / 7.39 s / 13; page2_size20 2.83 s / 6.24 s / 25; age_25_35_asc 0.32 s / 0.97 s / 23;
education_gender 1.43 s / 3.64 s / 23; location_pune 3.05 s / 6.58 s / 20; last_login_last_30d 1.42 s /
5.12 s / 27; combined_filters 1.47 s / 3.38 s / 26; age_desc_page3 2.11 s / 5.58 s / 17. Run B per-query
p95 ranged from 8.32 s (`age_25_35_asc`) to 18.50 s (`page2_size20_created_desc`).

## Findings and trade-offs

1. **Connection pool sizing must leave headroom.** Npgsql's default pool of 100 equals PostgreSQL's
   default `max_connections=100`; with superuser-reserved slots and other sessions, high concurrency
   causes `53300` failures (174 in run A). `.env.example`, `docker-compose.yml` and the benchmarker's
   local `.env` now set `Maximum Pool Size=80`; run B then had 0 connection-slot errors. The trade-off is
   queuing inside Npgsql instead of fast failures: under sustained overload latency grows and k6 drops
   iterations (run B), which is preferable to random 500s but still requires capacity/backpressure.
   For higher concurrency, raise both `max_connections` and the pool proportionally and monitor
   `pg_stat_activity`. Pool sizing alone is not a capacity fix: in the overloaded 10M 30-rps run
   (pool 80) 89 of the 97 failures were requests that waited 15 s for a pooled connection
   (`The connection pool has been exhausted … Timeout (currently 15 seconds)`) and 8 were 30 s command
   timeouts, all returned as HTTP 500; backpressure/rate limiting and count-query optimization are still
   required.
2. **Exact `COUNT(*)` is the 10M scaling bottleneck, not page retrieval.** Page fetches use the
   tenant-leading indexes and execute in 0.15–0.18 ms, while counting 5M rows per tenant takes
   ~0.5–0.7 s per request (parallel seq scan, or PG 18.1 parallel index-only scan after VACUUM, which
   still touched ~4.27M buffers). At 100k and 1M the table/cache masks this; at 10M and 30 rps the
   combined scan work overwhelms 6 cores/12 threads, requests queue for the 80 pooled connections
   and time out (36.32% HTTP 500s: 89 pool-wait timeouts at 15 s + 8 command timeouts at 30 s).
   At 2 rps after VACUUM the API stayed error-free (914.52 ms avg, 2.71 s p95) but still missed
   the 1.5 s p95 target. Mitigations (not implemented here, listed as next steps): maintain per-tenant
   counter caches or summary tables/triggers, use approximate or capped counts with a "load more"
   pattern, add covering/count-optimized indexes for common filters, increase `shared_buffers` /
   `work_mem` and host capacity, cache repeated identical filter counts, and put backpressure/rate
   limits in front of the API. These change the "exact count from PostgreSQL per request" semantics, so
   they were not added silently.
3. **Bulk loading with all secondary indexes live degrades quickly.** Single-process throughput fell
   17.4k → 10.9k → ~3.6k rows/s as the indexed dataset grew to 1.95M; four parallel indexed workers
   were slower in aggregate (~2.8k rows/s) because random btree/GIN page maintenance saturated the
   single consumer NVMe. Dropping the 8 secondary indexes for the remaining 6.79M rows raised parallel
   load throughput to 73.9k rows/s; rebuilding them plus ANALYZE cost 172.8 s. For production bulk
   imports, staging + `COPY` and dropping/rebuilding secondary indexes (or loading into an empty indexed
   table before cutover) is the recommended pattern; the trade-off is that the dataset is not fully
   searchable with those indexes until the rebuild finishes and the rebuild needs maintenance memory
   and disk headroom.
4. **Heavy concurrent imports hurt search latency.** With one indexed loader running, search at 30 rps
   slowed from 129 ms avg at rest (1M rows) to 1.98 s avg / 5.62 s p95, with 4.91% connection errors
   until the pool cap was added; with four indexed loaders the DB is even more contended and 30 rps is
   too much offered load for this laptop. Run A and run B are stress observations on one shared
   machine, not a sizing guarantee. Operational takeaways: run bulk imports off-peak, load without
   secondary indexes, rate-limit k6/API traffic during imports, monitor connection slots and IO, and
   size API/DB roles on separate hardware for predictable latency.
5. **VACUUM/visibility-map changes plans.** After `VACUUM (ANALYZE)`, the default count switched from a
   parallel seq scan (~515 ms) to a parallel index-only scan (~648 ms warm, 2.48 s on the first cold
   run) on PG 18.1 for this dataset. Autovacuum would produce the same visibility-map state over time.
   This is a good reminder to re-check `EXPLAIN (ANALYZE, BUFFERS)` after maintenance and major version
   upgrades; the covering-index plan is not automatically faster for a count with no selective filter.
6. **GIN trigram index vs. selectivity.** The location filter matches 36 synthetic locations; `Pune`
   matches ~2.8% of a tenant's rows, so the planner chooses a parallel seq scan for that count and does
   not use the GIN index. The GIN index remains in place for rarer substring searches; with more
   selective real-world locations it would be chosen. Synthetic data has uniform location frequency,
   which limits how far these numbers generalize.

## Raw evidence index

All paths are relative to `docs/evidence/`; logs were normalized to UTF-8 for readability.

| File | Contents |
| --- | --- |
| `benchmark-environment.log` | Hardware, OS, disk, runtime, PostgreSQL version/settings, DB size/rows before the benchmark loads |
| `bench-load-100k.log` | Phase 1 load (100k rows, 17,352 rows/s) |
| `bench-load-1m.log` | Phase 2 load (+900k rows, 10,877 rows/s) |
| `bench-load-10m-sequential-phase.log`, `.notes.txt` | Phase 3 sequential indexed load (950k rows), stopped, explanation |
| `bench-load-10m-fullindex-w1..4.log` | Phase 4 four indexed workers (315k rows each), stopped |
| `bench-load-10m-phases.notes.txt` | Full phase notes and calculations |
| `bench-index-drop.log` | Dropping the 8 secondary indexes with timing |
| `bench-load-10m-fast-w1..4.log`, `bench-load-10m-fast-summary.log` | Phase 5b four workers loading the 6.79M-row gaps (91.88 s wall, 73,903 rows/s aggregate) |
| `bench-index-rebuild.log` | Rebuilding all 8 secondary indexes with per-index timing, sizes, ANALYZE |
| `bench-vacuum-10m.log` | `VACUUM (ANALYZE)` details and timing |
| `bench-db-stats.log` | Final row counts, per-tenant counts, DB/heap/index sizes, RLS flags |
| `bench-explain-10m.log`, `bench-explain-10m-postvacuum.log` | `EXPLAIN (ANALYZE, BUFFERS)` for default count, default page, location count on 10M rows as `app_user` (pre/post VACUUM) |
| `bench-search-100k.log` | k6 steady-state at 100k rows (30 rps, 30 s) |
| `bench-search-1m.log` | k6 steady-state at 1M rows (30 rps, 30 s) |
| `bench-search-10m.log`, `.meta.log` | k6 steady-state at 10M rows (30 rps, 30 s, pre-VACUUM; overloaded, 36.32% errors, thresholds crossed) |
| `bench-search-10m-api-errors.log` | Extract from the API process log for that run: 97 HTTP 500s = 89 connection-pool exhausted (15 s) + 8 command timeouts (30 s), 0 × 53300 |
| `bench-search-10m-rate2.log`, `.meta.log` | k6 after VACUUM at 10M rows (2 rps, 30 s; 0 errors, p95 2.71 s) |
| `bench-search-during-inserts.log`, `.meta.log` | k6 30 rps × 120 s during sequential indexed load (Run A, 4.91% 53300 errors) |
| `bench-search-during-inserts-pool80.log`, `.meta.log` | k6 30 rps × 120 s during four indexed loaders after pool cap 80 (Run B, 0 errors, overloaded latency) |
| `bulk-row-login-401.log` | Login attempt with a bulk-imported row's sentinel hash returns generic 401 |
| `phase3-search-api.log` | 59-check search API smoke test (59 pass, 0 fail) |
| `phase4-frontend-e2e.log` | 93-check headless Edge E2E (93 pass, 0 fail) |
| `phase5-tests.log` | Final xUnit run (8 passed, 0 failed) — after the pool-cap change and with the 10M dataset in the local DB |

## Caveats

- **Single machine, single run per configuration.** k6, API, PostgreSQL and loaders share one laptop's
  6 cores/12 threads and one NVMe; all results include that contention. No confidence intervals or
  repeated runs are reported. The Windows Volumes were also very full (C: ~3.7 GB free at capture;
  ~28.4 GB free on E: at the end), which can reduce SSD write/GC performance.
- **PostgreSQL defaults.** The local server used 128 MB `shared_buffers`, 4 MB `work_mem`, 64 MB
  `maintenance_work_mem`; a tuned production server would change absolute numbers. Only the index
  rebuild session raised `maintenance_work_mem` to 512 MB and kept `max_parallel_maintenance_workers=2`
  (logged in `bench-index-rebuild.log`).
- **Indexing method changed in the 10M load.** Phases 1–4 loaded with all 10 indexes live; phase 5
  loaded the last 6.79M rows with only PK + unique email live and then rebuilt the 8 secondary indexes.
  Rates from different phases are not directly comparable; both are reported.
- **10M k6 runs.** The 30-rps 10M run was on a freshly rebuilt/analyzed dataset (before VACUUM) and hit
  pool-wait and command timeouts under overload (89 + 8 HTTP 500s); the 2-rps run was after VACUUM.
  They are different offered loads and maintenance states, both real. k6's max 150 VUs was insufficient
  to sustain 30 rps at 10M, causing 638 dropped iterations in that run (and 1,561 in during-inserts
  run B). The Run A API process log (174 × 53300 observed at the time) lived in transient tool-shell
  output and was not preserved; the 10M API error extract was saved as
  `evidence/bench-search-10m-api-errors.log`.
- **Synthetic data.** Uniform hashed attributes and 36 locations mean filter selectivities differ from
  real candidate data; `location_pune` in particular matches ~2.8% of rows. Bulk-imported rows have a
  sentinel password hash and cannot log in.
- **Docker not executed.** Database/API containers were not built/run on this machine; these numbers
  are from local PostgreSQL 18.1 and `dotnet run` on Windows 11.
- **k6 rows accumulate.** Each run's setup creates two `k6.*@bench.example.test` candidates
  (`k6_users=14` at the final stats capture), included in the 107 non-bench rows.
