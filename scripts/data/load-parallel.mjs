#!/usr/bin/env node
// Runs several instances of load-candidates.mjs in parallel over disjoint row ranges.
// Every worker connects as app_user, imports in its own transactions, and writes its own log.
//
// Usage:
//   node scripts/data/load-parallel.mjs --rows 8050000 --start 1950000 --workers 4 \
//        --prefix bench --log-prefix docs/evidence/bench-load-10m-worker
//
// Options:
//   --rows N          total rows to load across all workers (required)
//   --start N         first row index (default 0)
//   --workers N       number of parallel loader processes (default 4)
//   --prefix NAME     dataset email prefix passed to load-candidates.mjs (default "bench")
//   --batch-size N    rows per transaction per worker (default 5000)
//   --seed N          seed passed to load-candidates.mjs (default 42)
//   --log-prefix P    worker logs are P-w1.log .. P-wN.log and the summary is P-summary.log
//                     (default "docs/evidence/load-parallel")
//
// The worker logs and summary are written relative to the current working directory.

import { spawn } from 'node:child_process';
import { closeSync, mkdirSync, openSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const loaderScript = path.join(here, 'load-candidates.mjs');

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

function intOption(args, name, fallback, { min = 0, max = Number.MAX_SAFE_INTEGER, required = false } = {}) {
  const raw = args[name];
  if (raw === undefined) {
    if (required) throw new Error(`--${name} is required.`);
    return fallback;
  }
  const value = Number(raw);
  if (!Number.isInteger(value) || value < min || value > max) {
    throw new Error(`--${name} must be an integer between ${min} and ${max} (got "${raw}").`);
  }
  return value;
}

function runWorker(index, chunkStart, chunkRows, sharedArgs, logPrefix) {
  const logPath = `${logPrefix}-w${index + 1}.log`;
  const errPath = `${logPrefix}-w${index + 1}.err`;
  const outFd = openSync(logPath, 'w');
  const errFd = openSync(errPath, 'w');
  const args = [
    loaderScript,
    '--rows', String(chunkRows),
    '--start', String(chunkStart),
    '--prefix', sharedArgs.prefix,
    '--batch-size', String(sharedArgs.batchSize),
    '--seed', String(sharedArgs.seed),
  ];
  if (sharedArgs.tenants) args.push('--tenants', sharedArgs.tenants);

  const child = spawn(process.execPath, args, {
    stdio: ['ignore', outFd, errFd],
    windowsHide: true,
  });

  const done = new Promise((resolve) => {
    child.on('error', (error) => resolve({ index, chunkStart, chunkRows, code: -1, error: error.message, logPath, errPath }));
    child.on('close', (code) => resolve({ index, chunkStart, chunkRows, code, logPath, errPath }));
  });
  closeSync(outFd);
  closeSync(errFd);
  return done;
}

function parseFinishedLine(logPath) {
  let text = '';
  try {
    text = readFileSync(logPath, 'utf8');
  } catch {
    return null;
  }
  const lines = text.trim().split(/\r?\n/);
  const finished = lines.find((line) => line.includes('bulk import finished:'));
  if (!finished) return null;
  const inserted = /inserted=(\d+)/.exec(finished);
  const elapsed = /elapsed=([\d.]+)s/.exec(finished);
  return {
    inserted: inserted ? Number(inserted[1]) : null,
    elapsedSeconds: elapsed ? Number(elapsed[1]) : null,
    line: finished,
  };
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  if (args.help) {
    console.log(readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\n').slice(1, 20).join('\n').replace(/^\/\/ ?/gm, ''));
    return;
  }

  const rows = intOption(args, 'rows', 0, { min: 1, required: true });
  const start = intOption(args, 'start', 0, { min: 0 });
  const workers = intOption(args, 'workers', 4, { min: 1, max: 32 });
  const batchSize = intOption(args, 'batch-size', 5000, { min: 1, max: 100000 });
  const seed = intOption(args, 'seed', 42, { min: 0, max: 2147483647 });
  const prefix = typeof args.prefix === 'string' ? args.prefix : 'bench';
  const tenants = typeof args.tenants === 'string' ? args.tenants : undefined;
  const logPrefix = typeof args['log-prefix'] === 'string' ? args['log-prefix'] : 'docs/evidence/load-parallel';
  if (workers > rows) throw new Error(`--workers (${workers}) cannot exceed --rows (${rows}).`);

  mkdirSync(path.dirname(logPrefix), { recursive: true });

  // Split the range evenly; the first (rows % workers) workers get one extra row.
  const base = Math.floor(rows / workers);
  const extra = rows % workers;
  const plan = [];
  let offset = 0;
  for (let i = 0; i < workers; i++) {
    const chunkRows = base + (i < extra ? 1 : 0);
    plan.push({ index: i, chunkStart: start + offset, chunkRows });
    offset += chunkRows;
  }

  const shared = { prefix, batchSize, seed, tenants };
  const startedAt = Date.now();
  console.log(`[${new Date(startedAt).toISOString()}] parallel load starting: rows=${rows} start=${start} workers=${workers} prefix=${prefix} batchSize=${batchSize}`);
  for (const item of plan) {
    console.log(`  worker ${item.index + 1}: rows=${item.chunkRows} start=${item.chunkStart}`);
  }

  const results = await Promise.all(
    plan.map((item) => runWorker(item.index, item.chunkStart, item.chunkRows, shared, logPrefix)),
  );

  const finishedAt = Date.now();
  const wallSeconds = (finishedAt - startedAt) / 1000;
  let totalInserted = 0;
  let failed = 0;
  const lines = [];
  lines.push(`Parallel bulk load summary`);
  lines.push(`started_utc=${new Date(startedAt).toISOString()}`);
  lines.push(`finished_utc=${new Date(finishedAt).toISOString()}`);
  lines.push(`prefix=${prefix} requested_rows=${rows} start_index=${start} workers=${workers} batch_size=${batchSize}`);
  lines.push(`wall_seconds=${wallSeconds.toFixed(2)}`);
  for (const result of results) {
    const parsed = parseFinishedLine(result.logPath);
    const failedWorker = result.code !== 0 || parsed === null;
    if (failedWorker) failed++;
    if (parsed && typeof parsed.inserted === 'number') totalInserted += parsed.inserted;
    lines.push(
      `worker ${result.index + 1}: start=${result.chunkStart} rows=${result.chunkRows} exit=${result.code} ` +
      `inserted=${parsed ? parsed.inserted : 'unknown'} elapsed=${parsed ? parsed.elapsedSeconds : 'unknown'}s log=${result.logPath}`,
    );
    if (failedWorker) {
      let errorText = '';
      try {
        errorText = readFileSync(result.errPath, 'utf8').trim();
      } catch {
        // ignore
      }
      lines.push(`  error: ${result.error || errorText || 'see log'}`);
    }
    try {
      if (readFileSync(result.errPath, 'utf8').length === 0) rmSync(result.errPath);
    } catch {
      // ignore
    }
  }
  lines.push(`total_inserted=${totalInserted} skipped=${rows - totalInserted} failed_workers=${failed}`);
  lines.push(`aggregate_insert_rate_rows_per_sec=${wallSeconds > 0 ? Math.round(totalInserted / wallSeconds) : 0}`);

  const summary = lines.join('\n') + '\n';
  writeFileSync(`${logPrefix}-summary.log`, summary, 'utf8');
  console.log(summary);

  if (failed > 0 || totalInserted !== rows) {
    process.exitCode = 1;
  }
}

main().catch((error) => {
  console.error(`ERROR: ${error.message}`);
  process.exitCode = 1;
});
