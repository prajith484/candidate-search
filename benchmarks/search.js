// k6 search load test for the multi-tenant candidate search API.
//
// setup() registers and logs in one fresh user in each demo tenant (invite codes from
// scripts/db/seed-demo.sql), so no pre-seeded passwords are needed. VUs then send a rotating mix
// of index-friendly search requests for both tenants using a constant arrival rate.
//
// Run:
//   k6 run benchmarks/search.js
//   k6 run -e BASE_URL=http://localhost:5080 -e RATE=30 -e DURATION=60s benchmarks/search.js
//
// Environment variables:
//   BASE_URL        API origin (default http://localhost:5080)
//   ACME_INVITE     invite code for tenant A (default ACME-2026)
//   GLOBEX_INVITE   invite code for tenant B (default GLOBEX-2026)
//   RATE            iterations (search requests) per second (default 20)
//   DURATION        scenario duration (default 30s)
//   PRE_VUS         pre-allocated VUs (default max(20, RATE * 2))
//   MAX_VUS         maximum VUs (default max(100, RATE * 5))

import http from 'k6/http';
import { check } from 'k6';
import { Counter, Trend } from 'k6/metrics';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5080';
const ACME_INVITE = __ENV.ACME_INVITE || 'ACME-2026';
const GLOBEX_INVITE = __ENV.GLOBEX_INVITE || 'GLOBEX-2026';
const RATE = parseInt(__ENV.RATE || '20', 10);
const DURATION = __ENV.DURATION || '30s';
const PRE_VUS = parseInt(__ENV.PRE_VUS || String(Math.max(20, RATE * 2)), 10);
const MAX_VUS = parseInt(__ENV.MAX_VUS || String(Math.max(100, RATE * 5)), 10);

export const options = {
  scenarios: {
    search: {
      executor: 'constant-arrival-rate',
      rate: RATE,
      timeUnit: '1s',
      duration: DURATION,
      preAllocatedVUs: PRE_VUS,
      maxVUs: MAX_VUS,
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(95)<1500'],
    checks: ['rate>0.99'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
};

function isoDate(daysFromToday) {
  const date = new Date(Date.now() + daysFromToday * 24 * 60 * 60 * 1000);
  return date.toISOString().slice(0, 10);
}

const RANGE_FROM = isoDate(-30);
const RANGE_TO = isoDate(0);

// A rotating mix of queries that hit the common access paths: default sort, paging, age range,
// education + gender, trigram location search, last-login range, combined filters and deep offset.
const QUERIES = [
  { name: 'default_created_desc', path: '/api/candidates/search' },
  { name: 'page2_size20_created_desc', path: '/api/candidates/search?page=2&pageSize=20' },
  { name: 'age_25_35_asc', path: '/api/candidates/search?minAge=25&maxAge=35&sortBy=age&sortDir=asc&pageSize=20' },
  { name: 'education_gender', path: '/api/candidates/search?education=B.Tech&education=MBA&gender=Female&pageSize=20' },
  { name: 'location_pune', path: '/api/candidates/search?location=Pune&pageSize=20' },
  {
    name: 'last_login_last_30d',
    path: `/api/candidates/search?lastLoginFrom=${RANGE_FROM}&lastLoginTo=${RANGE_TO}&sortBy=lastLoginAt&sortDir=desc&pageSize=20`,
  },
  {
    name: 'combined_filters',
    path: '/api/candidates/search?minAge=24&maxAge=45&gender=Female&education=B.Tech&education=M.Tech&location=India&sortBy=lastLoginAt&sortDir=desc&pageSize=10',
  },
  { name: 'age_desc_page3', path: '/api/candidates/search?minAge=21&maxAge=60&sortBy=age&sortDir=desc&page=3&pageSize=50' },
];

const queryDurations = {};
const queryFailures = {};
for (const query of QUERIES) {
  queryDurations[query.name] = new Trend(`query_${query.name}`, true);
  queryFailures[query.name] = new Counter(`query_${query.name}_failed`);
}
const unexpectedStatuses = new Counter('unexpected_statuses');

export function setup() {
  const runId = `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
  const password = 'Bench!Passw0rd123';
  const headers = { 'Content-Type': 'application/json' };

  function registerAndLogin(label, inviteCode) {
    const email = `k6.${label}.${runId}@bench.example.test`;
    const register = http.post(
      `${BASE_URL}/api/auth/register`,
      JSON.stringify({ email, password, inviteCode }),
      { headers, tags: { name: 'setup_register' } },
    );
    if (register.status !== 201) {
      throw new Error(`setup register failed for ${label}: HTTP ${register.status} ${register.body}`);
    }
    const login = http.post(
      `${BASE_URL}/api/auth/login`,
      JSON.stringify({ email, password }),
      { headers, tags: { name: 'setup_login' } },
    );
    if (login.status !== 200) {
      throw new Error(`setup login failed for ${label}: HTTP ${login.status} ${login.body}`);
    }
    return login.json('token');
  }

  return {
    tokens: [
      registerAndLogin('acme', ACME_INVITE),
      registerAndLogin('globex', GLOBEX_INVITE),
    ],
  };
}

export default function (data) {
  const tenant = __ITER % 2;
  const query = QUERIES[(__ITER + __VU) % QUERIES.length];
  const token = data.tokens[tenant];

  const response = http.get(`${BASE_URL}${query.path}`, {
    headers: { Authorization: `Bearer ${token}` },
    tags: { name: query.name },
  });

  queryDurations[query.name].add(response.timings.duration);

  const ok = check(response, {
    'status is 200': (r) => r.status === 200,
    'body has search shape': (r) => {
      try {
        const body = r.json();
        return (
          Array.isArray(body.items) &&
          typeof body.totalCount === 'number' &&
          typeof body.page === 'number' &&
          typeof body.totalPages === 'number' &&
          body.items.length <= body.pageSize
        );
      } catch {
        return false;
      }
    },
  });

  if (!ok) {
    queryFailures[query.name].add(1);
    if (response.status !== 200) unexpectedStatuses.add(1);
  }
}
