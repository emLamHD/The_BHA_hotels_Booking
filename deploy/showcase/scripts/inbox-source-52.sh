#!/usr/bin/env bash
# BHA-CHECKOUT-001-PR17A9-5-C6: apply migration 52 (AddPaymentProviderEventSource) to an EXISTING database that is at migrations 1-51.
# It never bootstraps a database and never loads the full 52-migration chain. Not a deploy: running it against a real database is a
# separate, approved gate (docs/runbooks/BHA-CHECKOUT-001-PR17A9-5-inbox-source-migration.md).
#
#   export PGOPTIONS='-c lock_timeout=<LOCK_MS>ms -c statement_timeout=<STMT_MS>ms'   # the operator sets the approved budgets on this connection
#   (connection through the usual libpq variables / service file; nothing secret is taken on the command line)
#   inbox-source-52.sh --manifest FILE --source-sha FULLSHA --lock-ms <LOCK_MS> --stmt-ms <STMT_MS>
#
# This script only (1) validates the release manifest and checks that deploy/showcase/migrations/idempotent.sql is exactly that manifest,
# (2) cuts migration 52 out of it, and (3) starts ONE psql session running inbox-source-52.sql, which verifies the history list, the
# catalog and the two timeouts in that same session before loading anything. It does not set or repair PGOPTIONS.
# Exit: 0 applied or already applied (nothing loaded); 2 usage/artifact refusal before any connection; 3 refused or failed in the session.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
sql_artifact="$here/../migrations/idempotent.sql"
last_id="20261220065354_AddPaymentProviderEventSource"
die() { echo "inbox-source-52: $*" >&2; exit 2; }

manifest="" sha="" lock_ms="" stmt_ms=""
while [ $# -gt 0 ]; do
  case "$1" in
    --manifest) manifest="${2:-}"; shift 2 ;;
    --source-sha) sha="${2:-}"; shift 2 ;;
    --lock-ms) lock_ms="${2:-}"; shift 2 ;;
    --stmt-ms) stmt_ms="${2:-}"; shift 2 ;;
    *) die "unknown argument" ;;
  esac
done
[ -n "$manifest" ] && [ -n "$sha" ] || die "--manifest and --source-sha are required"
[[ $lock_ms =~ ^[1-9][0-9]*$ && $stmt_ms =~ ^[1-9][0-9]*$ ]] || die "--lock-ms and --stmt-ms must be positive integers (milliseconds)"
command -v "${PSQL:-psql}" >/dev/null || die "psql not found"

# (1) the manifest of exactly this release, ordered, 52 IDs, the last one this migration
ids_out="$(python3 "$here/backend-migration-manifest.py" ids --manifest "$manifest" --source-sha "$sha")" || die "manifest refused"
mapfile -t ids <<<"$ids_out"
[ "${#ids[@]}" -eq 52 ] && [ "${ids[51]}" = "$last_id" ] || die "the manifest is not the 52-migration candidate ending in $last_id"
expected_52="$(IFS=,; echo "${ids[*]}")"
expected_51="$(IFS=,; echo "${ids[*]:0:51}")"

# the SQL artifact must be exactly that manifest (ordered), so what is cut out below is the manifest's migration 52
mapfile -t sql_ids < <(grep -o "^    VALUES ('[0-9]\{14\}_[A-Za-z0-9_]*'" "$sql_artifact" | sed "s/.*('//; s/'$//")
[ "$(IFS=,; echo "${sql_ids[*]}")" = "$expected_52" ] || die "deploy/showcase/migrations/idempotent.sql does not list the manifest's migrations in order; regenerate-migration-sql.sh --check"

# (2) migration 52 = the last transaction of the artifact; it must be exactly one transaction ending in this ID
tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT; chmod 600 "$tmp"
start="$(grep -n '^START TRANSACTION;' "$sql_artifact" | tail -1 | cut -d: -f1)"
tail -n +"$start" "$sql_artifact" > "$tmp"
[ "$(grep -c '^START TRANSACTION;' "$tmp")" -eq 1 ] && [ "$(grep -c '^COMMIT;' "$tmp")" -eq 1 ] || die "the cut-out migration is not exactly one transaction"
[ "$(grep -c 'INSERT INTO "__EFMigrationsHistory"' "$tmp")" -eq 1 ] && grep -q "VALUES ('$last_id'," "$tmp" || die "the cut-out migration is not $last_id alone"

# (3) one psql session
rc=0
"${PSQL:-psql}" -X -v ON_ERROR_STOP=1 -v "expected_51=$expected_51" -v "expected_52=$expected_52" \
  -v "lock_ms=$lock_ms" -v "stmt_ms=$stmt_ms" -v "range_file=$tmp" -f "$here/inbox-source-52.sql" || rc=$?
exit "$rc"
