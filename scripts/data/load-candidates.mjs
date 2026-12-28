#!/usr/bin/env node
// Bulk-loads synthetic candidate profiles into PostgreSQL for performance testing.
//
// Zero npm dependencies. It streams batches through the psql client using COPY into a temporary
// staging table and then INSERT ... ON CONFLICT DO NOTHING, as the non-owner app_user role with
// PostgreSQL row-level security switched on (app.tenant_id is set per transaction).
//
// Usage examples:
//   node scripts/data/load-candidates.mjs --rows 100000 --start 0
//   node scripts/data/load-candidates.mjs --rows 900000 --start 100000
//   node scripts/data/load-candidates.mjs --rows 9000000 --start 1000000
//   node scripts/data/load-candidates.mjs --rows 1000 --prefix smoke --tenants ACME-2026
//
// Options:
//   --rows N          number of rows to load in this run (default 100000)
//   --start N         first row index, used to resume/split a dataset (default 0)
//   --prefix NAME     email prefix; emails are NAME-<index>@bulk.example.test (default "bench")
//   --tenants CODES   comma-separated invite codes; batches alternate between them
//                     (default "ACME-2026,GLOBEX-2026" from scripts/db/seed-demo.sql)
//   --batch-size N    rows per transaction (default 5000)
//   --seed N          integer seed for the deterministic attribute generator (default 42)
//
// Connection settings are read from ConnectionStrings__Default in the repo-root .env (or the
// environment). Set PSQL to the full path of psql.exe if psql is not on PATH.

import { spawn, spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');

const FIRST_NAMES = [
  'Aarav', 'Vivaan', 'Aditya', 'Ananya', 'Diya', 'Ishaan', 'Kavya', 'Meera', 'Arjun', 'Neha',
  'Rohan', 'Sneha', 'Priya', 'Rahul', 'Pooja', 'Karan', 'Anjali', 'Siddharth', 'Tanvi', 'Nikhil',
  'James', 'Olivia', 'Liam', 'Emma', 'Noah', 'Sophia', 'Lucas', 'Mia', 'Ethan', 'Aisha',
  'Chen', 'Yuki', 'Mateo', 'Sofia', 'Amara', 'Kwame', 'Elena', 'Lukas', 'Hana', 'Omar',
];

const LAST_NAMES = [
  'Sharma', 'Verma', 'Patel', 'Reddy', 'Nair', 'Iyer', 'Gupta', 'Singh', 'Kulkarni', 'Rao',
  'Mehta', 'Joshi', 'Desai', 'Kapoor', 'Chopra', 'Bose', 'Menon', 'Pillai', 'Agarwal', 'Mishra',
  'Smith', 'Johnson', 'Williams', 'Brown', 'Jones', 'Garcia', 'Miller', 'Davis', 'Wilson', 'Anderson',
  'Martin', 'Taylor', 'Thomas', 'Moore', 'Jackson', 'White', 'Harris', 'Clark', 'Lewis', 'Walker',
];

const LOCATIONS = [
  'Bengaluru, India', 'Pune, India', 'Mumbai, India', 'Delhi, India', 'Hyderabad, India', 'Chennai, India',
  'Kolkata, India', 'Noida, India', 'Gurugram, India', 'Ahmedabad, India', 'Jaipur, India', 'Kochi, India',
  'Austin, USA', 'Seattle, USA', 'New York, USA', 'San Francisco, USA', 'Boston, USA', 'Chicago, USA',
  'Toronto, Canada', 'Vancouver, Canada', 'London, UK', 'Manchester, UK', 'Berlin, Germany', 'Munich, Germany',
  'Paris, France', 'Amsterdam, Netherlands', 'Dublin, Ireland', 'Singapore, Singapore', 'Sydney, Australia',
  'Melbourne, Australia', 'Tokyo, Japan', 'Dubai, UAE', 'Warsaw, Poland', 'Sao Paulo, Brazil',
  'Mexico City, Mexico', 'Cape Town, South Africa',
];

const EDUCATIONS = ['B.Tech', 'M.Tech', 'MBA', 'MCA', 'PhD'];

// Not a bcrypt hash on purpose: bulk rows are search-only demo records and must never be usable to log in.
// The API's password verification treats malformed hashes as a failed match (generic 401), never a 500.
const NON_LOGIN_PASSWORD_HASH = '!bulk-import-no-login';

const CSV_HEADER_COLUMNS =
  '(tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at)';

function loadEnvFile() {
  let text;
  try {
    text = readFileSync(path.join(repoRoot, '.env'), 'utf8');
  } catch {
    return;
  }
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq < 1) continue;
    const key = line.slice(0, eq).trim();
    let value = line.slice(eq + 1).trim();
    if ((value.startsWith('"') && value.endsWith('"')) || (value.startsWith("'") && value.endsWith("'"))) {
      value = value.slice(1, -1);
    }
    if (process.env[key] === undefined) process.env[key] = value;
  }
}

function parseConnectionString(value) {
  const parts = {};
  for (const segment of value.split(';')) {
    const eq = segment.indexOf('=');
    if (eq > 0) parts[segment.slice(0, eq).trim().toLowerCase()] = segment.slice(eq + 1).trim();
  }
  const required = ['host', 'port', 'database', 'username', 'password'];
  for (const key of required) {
    if (!parts[key]) throw new Error(`ConnectionStrings__Default is missing "${key}".`);
  }
  return parts;
}

function parseArgs(argv) {
  const args = {};
  for (let i = 0; i < argv.length; i++) {
    const token = argv[i];
    if (!token.startsWith('--')) continue;
    const key = token.slice(2);
    const next = argv[i + 1];
    if (next === undefined || next.startsWith('--')) {
      args[key] = true;
    } else {
      args[key] = next;
      i++;
    }
  }
  return args;
}

function intOption(args, name, fallback, { min = 0, max = Number.MAX_SAFE_INTEGER } = {}) {
  const raw = args[name];
  if (raw === undefined) return fallback;
  const value = Number(raw);
  if (!Number.isInteger(value) || value < min || value > max) {
    throw new Error(`--${name} must be an integer between ${min} and ${max} (got "${raw}").`);
  }
  return value;
}

// Stateless deterministic hash so every row index always produces the same attributes, no matter
// how a dataset is split into --start/--rows partitions or between runs.
function hash32(x) {
  let h = (x + 0x9e3779b9) | 0;
  h = Math.imul(h ^ (h >>> 16), 0x7feb352d);
  h = Math.imul(h ^ (h >>> 15), 0x846ca68b);
  return (h ^ (h >>> 16)) >>> 0;
}

function csvEscape(value) {
  if (value === null || value === undefined) return '';
  const text = String(value);
  if (text.length === 0) return '""';
  if (/[",\r\n]/.test(text)) return '"' + text.replace(/"/g, '""') + '"';
  return text;
}

function makeRowBuilder({ prefix, seed, nowMs }) {
  const seedInt = seed | 0;
  const dayMs = 24 * 60 * 60 * 1000;
  const windowCreated = 365 * dayMs;
  const today = new Date(nowMs);
  const year = today.getUTCFullYear();
  const month = today.getUTCMonth();
  const day = today.getUTCDate();

  return function buildRow(index) {
    const key = (index + seedInt * 7919) | 0;
    const h1 = hash32(key);
    const h2 = hash32(h1 ^ 0x85ebca6b);
    const h3 = hash32(h2 ^ 0xc2b2ae35);
    const h4 = hash32(h3 ^ 0x27d4eb2f);
    const h5 = hash32(h4 ^ 0x165667b1);
    const h6 = hash32(h5 ^ 0x9e3779b9);

    const first = FIRST_NAMES[h1 % FIRST_NAMES.length];
    const last = LAST_NAMES[h2 % LAST_NAMES.length];
    const name = `${first} ${last}`;

    // Age between roughly 21 and 60: years ago chosen from h3, month/day fixed to day 1..28.
    const yearsAgo = 21 + (h3 % 40);
    const birthMonth = h4 % 12;
    const birthDay = 1 + (h5 % 28);
    const dob = new Date(Date.UTC(year - yearsAgo, birthMonth, birthDay));
    const dateOfBirth = `${dob.getUTCFullYear()}-${String(dob.getUTCMonth() + 1).padStart(2, '0')}-${String(dob.getUTCDate()).padStart(2, '0')}`;

    const genderRoll = h5 % 100;
    const gender = genderRoll < 48 ? 'Female' : genderRoll < 96 ? 'Male' : 'Other';
    const education = EDUCATIONS[h4 % EDUCATIONS.length];
    const location = LOCATIONS[h3 % LOCATIONS.length];

    // created_at spread over the last 365 days; last_login_at is NULL for ~15% and otherwise between
    // created_at and now.
    const createdAtMs = nowMs - (h6 % windowCreated);
    const lastLogin = h1 % 100 < 15
      ? null
      : new Date(createdAtMs + Math.floor(((h2 % 10000) / 10000) * (nowMs - createdAtMs))).toISOString();

    return {
      email: `${prefix}-${index}@bulk.example.test`,
      name,
      dateOfBirth,
      gender,
      education,
      location,
      createdAt: new Date(createdAtMs).toISOString(),
      lastLoginAt: lastLogin,
    };
  };
}

function psqlBaseArgs(cfg) {
  return ['-X', '-q', '-tA', '-v', 'ON_ERROR_STOP=1', '-h', cfg.host, '-p', cfg.port, '-U', cfg.username, '-d', cfg.database];
}

function psqlEnv(cfg) {
  return { ...process.env, PGPASSWORD: cfg.password };
}

function resolveTenantIds(cfg, inviteCodes) {
  const psql = process.env.PSQL || 'psql';
  const ids = [];
  for (const code of inviteCodes) {
    const result = spawnSync(
      psql,
      [...psqlBaseArgs(cfg), '-c', `SELECT id FROM tenants WHERE invite_code = '${code.replace(/'/g, "''")}'`],
      { env: psqlEnv(cfg), encoding: 'utf8' },
    );
    if (result.error) {
      throw new Error(`Could not start psql (${psql}): ${result.error.message}. Install the PostgreSQL client or set PSQL to psql.exe.`);
    }
    if (result.status !== 0) {
      throw new Error(`psql failed while resolving invite code ${code}: ${(result.stderr || '').trim()}`);
    }
    const id = (result.stdout || '').trim().split(/\r?\n/).pop();
    if (!id) {
      throw new Error(`Invite code "${code}" was not found in tenants. Run scripts/db/seed-demo.sql first or pass --tenants.`);
    }
    ids.push(id);
  }
  return ids;
}

function indentError(text) {
  return text.trim().split(/\r?\n/).map((line) => `  ${line}`).join('\n');
}

async function run() {
  const args = parseArgs(process.argv.slice(2));
  if (args.help) {
    console.log(readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\n').slice(1, 26).join('\n').replace(/^\/\/ ?/gm, ''));
    return;
  }

  loadEnvFile();
  const connectionString = process.env.ConnectionStrings__Default;
  if (!connectionString) {
    throw new Error('ConnectionStrings__Default is not set. Copy .env.example to .env and fill it in.');
  }
  const cfg = parseConnectionString(connectionString);

  const prefix = typeof args.prefix === 'string' ? args.prefix : 'bench';
  if (!/^[a-z0-9][a-z0-9-]{0,39}$/i.test(prefix)) {
    throw new Error('--prefix must be 1-40 letters, digits or dashes.');
  }
  const rows = intOption(args, 'rows', 100000, { min: 1 });
  const start = intOption(args, 'start', 0, { min: 0 });
  const batchSize = intOption(args, 'batch-size', 5000, { min: 1, max: 100000 });
  const seed = intOption(args, 'seed', 42, { min: 0, max: 2147483647 });
  const tenantCodes = (typeof args.tenants === 'string' ? args.tenants : 'ACME-2026,GLOBEX-2026')
    .split(',')
    .map((code) => code.trim())
    .filter(Boolean);
  if (tenantCodes.length === 0) throw new Error('--tenants must list at least one invite code.');

  const tenantIds = resolveTenantIds(cfg, tenantCodes);
  const psql = process.env.PSQL || 'psql';
  const buildRow = makeRowBuilder({ prefix, seed, nowMs: Date.now() });

  console.log(
    `[${new Date().toISOString()}] bulk import starting: prefix=${prefix} rows=${rows} start=${start} ` +
    `batchSize=${batchSize} tenants=${tenantIds.join(',')} (${tenantCodes.join(',')})`,
  );

  const child = spawn(psql, psqlBaseArgs(cfg), {
    env: psqlEnv(cfg),
    stdio: ['pipe', 'pipe', 'pipe'],
    windowsHide: true,
  });
  child.stdin.setDefaultEncoding('utf8');
  child.stdout.setEncoding('utf8');
  child.stderr.setEncoding('utf8');

  let stderrText = '';
  child.stderr.on('data', (chunk) => {
    stderrText += chunk;
  });

  let stdoutBuffer = '';
  let markerResolver = null;
  child.stdout.on('data', (chunk) => {
    stdoutBuffer += chunk;
    let newline;
    while ((newline = stdoutBuffer.indexOf('\n')) >= 0) {
      const line = stdoutBuffer.slice(0, newline).trim();
      stdoutBuffer = stdoutBuffer.slice(newline + 1);
      const match = /^BATCH_DONE (\d+)$/.exec(line);
      if (match && markerResolver) {
        const resolve = markerResolver;
        markerResolver = null;
        resolve(Number(match[1]));
      }
    }
  });

  const exitPromise = new Promise((resolve, reject) => {
    child.on('error', (error) => {
      if (error.code === 'ENOENT') {
        reject(new Error(`Could not start psql (${psql}). Install the PostgreSQL client or set PSQL to psql.exe.`));
      } else {
        reject(error);
      }
    });
    child.on('close', (code) => {
      if (code === 0) resolve();
      else reject(new Error(`psql exited with code ${code}.${stderrText.trim() ? '\n' + indentError(stderrText) : ''}`));
    });
  });
  exitPromise.catch(() => {}); // surfaced again when awaited; prevents unhandled-rejection noise

  // Errors on stdin (for example EPIPE when psql exits early) are surfaced by the write callback below.
  child.stdin.on('error', () => {});

  function writeToPsql(text) {
    // Waiting for the write callback paces the loop to psql's reading speed (natural backpressure).
    return new Promise((resolve, reject) => {
      let settled = false;
      const finish = (error) => {
        if (settled) return;
        settled = true;
        child.stdin.off('error', onError);
        if (error) {
          reject(new Error(
            `Failed to send data to psql (${error.message}).${stderrText.trim() ? '\n' + indentError(stderrText) : ''}`,
          ));
        } else {
          resolve();
        }
      };
      const onError = (error) => finish(error);
      child.stdin.once('error', onError);
      child.stdin.write(text, (error) => finish(error));
    });
  }

  function waitForBatchDone() {
    return new Promise((resolve, reject) => {
      markerResolver = resolve;
      exitPromise.then(
        () => {
          if (markerResolver === resolve) {
            markerResolver = null;
            reject(new Error('psql exited before confirming batch completion.'));
          }
        },
        reject,
      );
    });
  }

  try {
    await writeToPsql(
      'SET client_min_messages = warning;\n' +
      'CREATE TEMP TABLE import_batch (\n' +
      '  tenant_id uuid NOT NULL,\n' +
      '  email text NOT NULL,\n' +
      '  password_hash text NOT NULL,\n' +
      '  name text,\n' +
      '  date_of_birth date,\n' +
      '  gender text,\n' +
      '  education text,\n' +
      '  location text,\n' +
      '  created_at timestamptz NOT NULL,\n' +
      '  last_login_at timestamptz\n' +
      ') ON COMMIT DELETE ROWS;\n',
    );

    const startedAt = Date.now();
    let processed = 0;
    let inserted = 0;
    let batches = 0;
    let lastProgressAt = startedAt;
    const totalBatches = Math.ceil(rows / batchSize);
    const progressEveryBatches = Math.max(1, Math.floor(totalBatches / 10));

    while (processed < rows) {
      const count = Math.min(batchSize, rows - processed);
      const tenantId = tenantIds[batches % tenantIds.length];
      const lines = new Array(count);

      for (let i = 0; i < count; i++) {
        const index = start + processed + i;
        const row = buildRow(index);
        lines[i] = [
          tenantId,
          csvEscape(row.email),
          NON_LOGIN_PASSWORD_HASH,
          csvEscape(row.name),
          row.dateOfBirth,
          row.gender,
          row.education,
          csvEscape(row.location),
          row.createdAt,
          row.lastLoginAt === null ? '' : row.lastLoginAt,
        ].join(',');
      }

      const sql =
        'BEGIN;\n' +
        `SET LOCAL app.tenant_id = '${tenantId}';\n` +
        'TRUNCATE import_batch;\n' +
        `\\copy import_batch ${CSV_HEADER_COLUMNS} FROM STDIN WITH (FORMAT csv)\n` +
        lines.join('\n') + '\n' +
        '\\.\n' +
        'WITH ins AS (\n' +
        `  INSERT INTO candidates ${CSV_HEADER_COLUMNS}\n` +
        '  SELECT tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at\n' +
        '  FROM import_batch\n' +
        '  ON CONFLICT (email) DO NOTHING\n' +
        '  RETURNING 1\n' +
        ')\n' +
        "SELECT 'BATCH_DONE ' || count(*) FROM ins;\n" +
        'COMMIT;\n';

      const done = waitForBatchDone();
      await writeToPsql(sql);
      const insertedInBatch = await done;

      processed += count;
      inserted += insertedInBatch;
      batches++;

      const now = Date.now();
      if (batches % progressEveryBatches === 0 || processed === rows || now - lastProgressAt >= 5000) {
        lastProgressAt = now;
        const elapsedSeconds = (now - startedAt) / 1000;
        const rate = elapsedSeconds > 0 ? Math.round(processed / elapsedSeconds) : 0;
        console.log(
          `[${new Date(now).toISOString()}] progress processed=${processed}/${rows} inserted=${inserted} ` +
          `batches=${batches}/${totalBatches} elapsed=${elapsedSeconds.toFixed(1)}s rate=${rate} rows/s (processed)`,
        );
      }
    }

    await writeToPsql('\\q\n');
    child.stdin.end();
    await exitPromise;

    const elapsedMs = Date.now() - startedAt;
    const elapsedSeconds = elapsedMs / 1000;
    console.log(
      `[${new Date().toISOString()}] bulk import finished: prefix=${prefix} requested=${rows} start=${start} ` +
      `inserted=${inserted} skipped=${rows - inserted} batches=${batches} elapsed=${elapsedSeconds.toFixed(2)}s ` +
      `insert_rate=${Math.round(inserted / elapsedSeconds)} rows/s processed_rate=${Math.round(rows / elapsedSeconds)} rows/s`,
    );
  } catch (error) {
    try {
      child.kill();
    } catch {
      // ignore
    }
    await exitPromise.catch(() => {});
    throw error;
  }
}

run().catch((error) => {
  console.error(`ERROR: ${error.message}`);
  process.exitCode = 1;
});
