#!/usr/bin/env bash
# LOCAL compose stack only (service "postgres"); never point it at a remote database.
# Loads ../migrations/idempotent.sql (the full 52-migration chain, ONE TRANSACTION PER MIGRATION) into an EMPTY database only.
# BHA-CHECKOUT-001-PR17A9-5-C6: the full chain is no longer loaded onto a database that already has anything in it.
#   * no tables at all in "public"                                   -> bootstrap: load the chain
#   * history is exactly the artifact's 52 IDs and migration 52's column + validated CHECK exist -> nothing is written, exit 0
#   * anything else (history of 1-9 or any other prefix, a different or unreadable list, tables without a history table, a history/catalog
#     contradiction)                                                  -> exit 1 BEFORE any SQL is loaded; nothing is repaired
# A half-applied chain (a failure partway leaves a committed prefix) therefore stops here until someone decides; read history and catalog first.
# Reads the database name and role from .env; the password never appears on a command line.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
cd "$here"
set -a; . ./.env; set +a
psql_db() { docker compose --env-file .env exec -T postgres psql -X -v ON_ERROR_STOP=1 -U "$SHOWCASE_DB_USER" -d "$SHOWCASE_DB" "$@"; }

mapfile -t sql_ids < <(grep -o "^    VALUES ('[0-9]\{14\}_[A-Za-z0-9_]*'" migrations/idempotent.sql | sed "s/.*('//; s/'$//")
expected="$(IFS=,; echo "${sql_ids[*]}")"
[ "${#sql_ids[@]}" -ge 1 ] || { echo "refused: migrations/idempotent.sql lists no migrations" >&2; exit 1; }

# every relation of every user schema, whatever the connecting role may see (information_schema hides tables the role has no privilege on)
tables="$(psql_db -At -c "select count(*) from pg_class c join pg_namespace n on n.oid=c.relnamespace where n.nspname not in ('pg_catalog','information_schema') and n.nspname not like 'pg\\_toast%' and n.nspname not like 'pg\\_temp%' and c.relkind in ('r','p','v','m','f','S')")"
has_history="$(psql_db -At -c "select to_regclass('public.\"__EFMigrationsHistory\"') is not null")"

if [ "$tables" = "0" ]; then
  psql_db -q < migrations/idempotent.sql
  echo "empty database $SHOWCASE_DB: ${#sql_ids[@]} migrations bootstrapped"
  exit 0
fi
if [ "$has_history" != "t" ]; then
  echo "refused: $SHOWCASE_DB has $tables relations and no migration history in public; nothing was loaded" >&2; exit 1
fi
history="$(psql_db -At -c "select coalesce(string_agg(\"MigrationId\", ',' order by \"MigrationId\" collate \"C\"), '') from \"__EFMigrationsHistory\"")"
if [ "$history" != "$expected" ]; then
  echo "refused: the migration history of $SHOWCASE_DB is not exactly the artifact's ${#sql_ids[@]} migrations (a prefix, a different list, or unreadable); nothing was loaded. Read history and catalog; a populated database needs its own approved procedure." >&2; exit 1
fi
catalog_ok="$(psql_db -At -c "select exists (select 1 from information_schema.columns where table_schema='public' and table_name='PaymentProviderEvents' and column_name='Source') and coalesce((select convalidated from pg_constraint where conrelid=to_regclass('public.\"PaymentProviderEvents\"') and conname='CK_PaymentProviderEvents_Source'), false)")"
if [ "$catalog_ok" != "t" ]; then
  echo "refused: history says migration 52 is applied but its column/validated CHECK are not both present; nothing was loaded" >&2; exit 1
fi
echo "$SHOWCASE_DB is already at all ${#sql_ids[@]} migrations; nothing loaded"
