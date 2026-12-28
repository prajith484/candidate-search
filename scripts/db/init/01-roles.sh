#!/bin/sh
# Creates the two non-superuser PostgreSQL roles used by the app.
# Runs once, on first start of an empty data directory (docker-entrypoint-initdb.d).
#
#   app_owner -> runs EF migrations, owns tables (table owner bypasses RLS)
#   app_user  -> the API runtime role; NOT an owner, so RLS always applies to it
#
# Wrapped in a subshell so `set -eu` does not leak into the postgres entrypoint
# (which sources non-executable *.sh init files).
(
set -eu

psql -v ON_ERROR_STOP=1 \
  --username "$POSTGRES_USER" \
  --dbname "$POSTGRES_DB" \
  -v owner_password="$APP_OWNER_PASSWORD" \
  -v app_password="$APP_USER_PASSWORD" \
  -v dbname="$POSTGRES_DB" <<'EOSQL'
CREATE ROLE app_owner LOGIN PASSWORD :'owner_password'
  NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE app_user LOGIN PASSWORD :'app_password'
  NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;

-- app_owner owns the database and the public schema, so migrations run as app_owner.
ALTER DATABASE :"dbname" OWNER TO app_owner;
ALTER SCHEMA public OWNER TO app_owner;

GRANT CONNECT ON DATABASE :"dbname" TO app_user;
GRANT USAGE ON SCHEMA public TO app_user;

-- Trigram index support for case-insensitive "contains" filtering on location, and
-- btree_gin so one GIN index can combine tenant_id equality with location trigrams.
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS btree_gin;
EOSQL
)
