#!/bin/sh
# Creates the restricted database roles and applies each db/*.sql file once.
set -eu
export PGHOST=db PGUSER=hotspot_owner PGDATABASE=hotspot PGPASSWORD="$(cat /run/secrets/db_owner_password)"
q() { psql -qAtX -v ON_ERROR_STOP=1 "$@"; }
for role in app radius; do
  [ "$(q -c "SELECT 1 FROM pg_roles WHERE rolname='hotspot_$role'")" = 1 ] || q -c "CREATE ROLE hotspot_$role LOGIN"
  printf "ALTER ROLE hotspot_%s PASSWORD '%s';\n" "$role" "$(cat /run/secrets/db_${role}_password)" | q
done
q -c "SET client_min_messages=warning; CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())"
for file in /db/*.sql; do
  name=$(basename "$file")
  [ "$(q -c "SELECT 1 FROM schema_migrations WHERE name='$name'")" = 1 ] && continue
  q -1 -f "$file" -c "INSERT INTO schema_migrations(name) VALUES ('$name')"
  echo "applied $name"
done
