# BHA-CHECKOUT-001-PR17A9-5 — applying migration `AddPaymentProviderEventSource`

Scope: **one migration**, `20261220065354_AddPaymentProviderEventSource` (PR #269, Draft). It adds a nullable `"Source"` column and the validated check `"CK_PaymentProviderEvents_Source"` to `"PaymentProviderEvents"`. It does not cover any other migration, the deploy engine, or any runtime change. Status: **rehearsed only on a local, isolated PostgreSQL 18.3; nothing here was run against RDS, EC2 or any shared database.**

## 1. How a migration reaches a database today (traced from the repo, not from a live host)

| Question | Answer | Evidence |
|---|---|---|
| Does the API migrate at startup? | **No.** No `Migrate`/`MigrateAsync`/`EnsureCreated` in `Back_End/src`. | `grep` over `Back_End/src`; `CUST-WEB-SHOWCASE-001-deploy.md` §0 ("migrations are not run at startup") |
| Does the deploy engine migrate? | **No, it only reads.** Its migration-history gate runs `BEGIN READ ONLY` and **refuses** a release whose applied IDs differ from the manifest; "a release that needs a schema change is refused until a separate Owner migration procedure has run". | `BHA-BACKEND-CD-001.md` §9.3 step 4 |
| Who applies schema? | The Owner, by hand, as the database owner role `bha_operator` (the API role `bha_app` is DML-only and cannot run DDL), with `psql -v ON_ERROR_STOP=1 -f <script>` (for migration 52 on a remote existing database, only through `inbox-source-52.sh`, §3). Dev route: `dotnet ef database update`. | `CUST-WEB-SHOWCASE-001-deploy.md` §4, §11 (documented contract, not inspected on a host) |
| Who owns the connection? | The operator's own session from their machine/bastion; the connection string comes from the Owner's secret store. Claude holds no credential for it. | same |
| What stops two migrators? | **Nothing in code.** EF Core 8 takes no migration lock; the script is not guarded by an advisory lock. Only the procedure does: one operator, one connection, API stopped. A second concurrent run would block on the table lock or collide on the history primary key. | EF Core 8 behaviour; script shape in §5 |
| Is the checked-in `deploy/showcase/migrations/idempotent.sql` usable? | **At the start of this PR it was stale**: 9 migrations (last `20261001141847_AddStaffIdentityFoundation`) against 52 in the repo; CI does not check it, and `backend-migration-manifest.py` (which cross-checks it against the `*.Designer.cs` IDs) refused the candidate with `MIGRATION_SOURCES_DISAGREE`. This PR regenerates it with the repo's own `regenerate-migration-sql.sh` (52 migrations, `6f04f070…dc88`); the manifest gate then accepts it on a scratch candidate. **CI still does not run `regenerate-migration-sql.sh --check`** (no workflow change in this slice), so it can go stale again. | `regenerate-migration-sql.sh --check` (exit 1 before, 0 after); `backend-migration-manifest.py generate`; `ci.yml` has no `--check` step |

**Blockers for Ready/squash (not solved here, outside this slice's allowed files):**
1. **Inventory source missing.** The repo does not say which migrations the real database has applied, or by which route the 42 migrations after `20261001141847` were applied. Read the target's `"__EFMigrationsHistory"` read-only before anything else (§3).
2. Nothing keeps `idempotent.sql` current (no CI `--check`), and a release manifest must be generated from the **published** commit: the manifest records the release SHA, so the check has to be repeated on the actual PR HEAD after publish (a scratch-copy pass is local evidence only).
3. **The full artifact is not authorized for a populated database that lacks migrations.** See "Two artifacts" in §3.

## 2. What the migration does to the table (this exact C1 migration)

```
ALTER TABLE "PaymentProviderEvents" ADD "Source" character varying(32);          -- nullable, no default, no rewrite
ALTER TABLE "PaymentProviderEvents" ADD CONSTRAINT "CK_PaymentProviderEvents_Source"
  CHECK ("Source" IS NULL OR "Source" IN ('VnpayAuthenticatedIpn'));              -- validated: scans every row
INSERT INTO "__EFMigrationsHistory" ...
```

Both `ALTER TABLE` statements take **ACCESS EXCLUSIVE** on `"PaymentProviderEvents"`. The second one holds it while it scans the whole table (it is not `NOT VALID`). While the migration waits for its lock, **every new query on the table queues behind it**, including plain `SELECT`s (rehearsal, §6). Existing rows are not changed and no index changes. Down drops the check and the column and **loses every stored source**; Up again does not restore them.

## 3. Runbook — which action a database may receive

**The state decides, from the target's own ordered `"__EFMigrationsHistory"` list and its catalog — not from a row count and not from memory.** Compare the whole ordered list with the candidate manifest (`backend-migration-manifest.py generate … / ids …`, produced from the exact release SHA).

| What the target actually is | Allowed action in this procedure |
|---|---|
| Exactly migrations 1–51 of the manifest, catalog at baseline (no `Source` column, no `CK_PaymentProviderEvents_Source`) | Only `inbox-source-52.sh` (below) — migration 52 alone — after its preflight passes **and** a separate approved deployment gate. |
| Exactly migrations 1–52, `Source` column and validated CHECK present | Verify only (§4). Nothing is loaded. |
| Holds data and the history stops at 9, or at any prefix below 51 | **Stop before loading any SQL.** The 43 missing migrations (10–52) are a separate Owner gate for an upgrade chain. |
| History missing, different (even with the same number of rows), unreadable, or contradicting the catalog; target not established | **Stop before loading any SQL.** |
| New, empty, **verified** database | The full chain (`idempotent.sql`) only in an isolated rehearsal/bootstrap; a remote bootstrap needs its own gate. |

### Artifacts and what each may do

| Artifact | What it is | Allowed on a target database |
|---|---|---|
| `deploy/showcase/scripts/inbox-source-52.sh` + `inbox-source-52.sql` | One psql session that verifies the history list, the catalog and the two timeouts, then loads **migration 52 only** (cut out of `idempotent.sql` after that file is checked against the manifest, in order). | The only command for a remote existing database at 1–51. |
| `deploy/showcase/migrations/idempotent.sql` (full chain, 52 migrations) | **52 separate transactions**; no transaction around the chain. A failure partway leaves a **committed prefix** (rehearsal: failure in migration 8 left 1–7 committed). | Bootstrapping a new, empty, isolated database. `apply-migration-sql.sh` (local compose only) now writes it only into an empty database, finishes without writing at exactly-52, and refuses everything else before loading SQL. **Not** for a database that holds data. |

Rehearsals on an empty database and on 51 → 52 do **not** grant permission to apply migrations 10–52 to a populated database whose history stops earlier. Migrations 7 (legacy-row conversion) and 8 (`btree_gist`) are within the first 9; the 43 missing ones (10–52) include seed-content inserts (10–14, 17–19, 24–26, 28) and trigger/function creation (10, 27, 29, 30), none rehearsed on real data. In the bootstrap rehearsal the script's plpgsql function bodies differed from the `dotnet ef database update` result by leading indentation only (6 of 7 functions, normalized bodies equal; every other catalog item identical).

Preconditions for the 1–51 row (stop if any is false):
1. A maintenance window and budgets approved by the Owner: a **lock budget** (`lock_timeout`) and a **statement budget** (`statement_timeout`), in milliseconds. `6000`/`60000` were used only in rehearsal; they are not a recommendation.
2. A snapshot/backup taken (migrations are forward-only in production; `CUST-WEB-SHOWCASE-001-deploy.md` §10).
3. Drain: stop the API container and every other client of `"PaymentProviderEvents"` (the payment inbox worker stays OFF). Before running, list who still holds the table (read-only):
   `SELECT l.pid, l.mode, a.state, a.xact_start, left(a.query,80) FROM pg_locks l JOIN pg_class c ON c.oid=l.relation JOIN pg_stat_activity a USING (pid) WHERE c.relname='PaymentProviderEvents' AND l.pid<>pg_backend_pid();`
   Any row = do not start. Do not terminate other sessions yourself; ask the Owner.
4. One operator, one connection, as `bha_operator`; the connection comes from the usual libpq variables or a service file (nothing secret on a command line).
5. A manifest generated from the exact release SHA, and `regenerate-migration-sql.sh --check` green on that checkout.

Run (one writer; the operator sets the budgets on this connection only, never server-wide; the wrapper verifies them and never sets or repairs them):
```
export PGOPTIONS='-c lock_timeout=<LOCK_MS>ms -c statement_timeout=<STMT_MS>ms'
deploy/showcase/scripts/inbox-source-52.sh --manifest <manifest.json> --source-sha <FULL_RELEASE_SHA> --lock-ms <LOCK_MS> --stmt-ms <STMT_MS>
```
Before any SQL is loaded, in the same single `psql -X -v ON_ERROR_STOP=1 -f` session, the wrapper refuses (psql exit 3, nothing loaded, nothing repaired, no reconnect) unless **all** hold: the ordered history list equals the manifest's migrations 1–51; the catalog is the baseline; `pg_settings` shows `lock_timeout` and `statement_timeout` in `ms` with a positive value **equal to the two approved budgets** (missing, `0`, or different → refused). The shell part refuses with exit 2, before connecting, if the manifest is not the 52-migration candidate, if `idempotent.sql` does not list the manifest's migrations in order, or if migration 52 cannot be cut out as exactly one transaction. At exactly 52 with a matching catalog it loads nothing and exits 0. After loading, it reads back "52 + validated CHECK" in the same session. If `PGOPTIONS` does not reach the session (a pooler or proxy that drops startup options), the budget check refuses: stop.

`migration 52` is a single transaction (`START TRANSACTION … COMMIT`). An **error before COMMIT** (a lock or statement timeout, a failed statement) rolls it back, and the rehearsal found nothing left behind. If the connection is lost **while COMMIT is in flight** (or the client dies after sending it), the outcome is **unknown**: it may have committed. Treat that exactly like "result unknown" below: read the state back from a new connection before any decision. (None of this holds for the full `idempotent.sql`, which commits per migration; see above.)

### If it fails or times out
* `55P03` (lock timeout) or `57014` (statement timeout): the transaction rolled back. **Do not kill any session and do not retry on your own.** Read back (§below), then report the exact error and the holder list to the Owner, who decides a new window.
* Connection lost, or the result is unknown: open a **new** connection and read the state before any decision.
* If a full-chain run was ever used (bootstrap only) and failed partway, a **prefix of migrations is committed**. Read `SELECT count(*), max("MigrationId") FROM "__EFMigrationsHistory"` and the catalog from a new connection **before** deciding anything; do not assume the database is empty or complete. Do not re-run, resume, or open traffic while the state is unclear.
* Never insert or delete `"__EFMigrationsHistory"` rows, never edit or drop the constraint by hand, never run Down, never retry on your own, never open traffic until the success read-back below holds on the target.

Read-back (read-only): history row present or absent; `Source` column present or absent; the constraint row in `pg_constraint` with `convalidated`. Expected after success: history contains the ID, column nullable `varchar(32)` with no default, constraint present with `convalidated = true`, `count(*)` of the table unchanged, `count(*) WHERE "Source" IS NOT NULL` = 0.

## 4. Runbook — database that **has** applied it

Do not run the script. Verify only: history row present; column nullable, no default; constraint present and `convalidated = true`; no pending model changes against the release (`dotnet ef migrations list` shows it applied). If the column or constraint is missing while the history row is present, **stop and report**; do not repair.

## 5. Reopening traffic

Only after the success read-back above, on the target database itself. Then start the API and run the normal release checks. The new source is written only by the internal IPN intake, which is not registered at runtime in this change, so traffic after migration behaves as before.

## 6. Rehearsal evidence (isolated PostgreSQL 18.3, 300,000 synthetic inbox rows, baseline = migration 51)

Logs: scratchpad `c3/` of the session (not tracked). The migration under test is the C1 migration, unchanged.

| Case | Result |
|---|---|
| A1 conflicting reader holds the table; runner has `lock_timeout=6s` | In-session proof printed `lock_timeout=6s statement_timeout=1min`; the script stopped at **6.03 s** with `55P03`, exit 3. |
| Catalog and history after A1 | Column absent, constraint absent, history count 51, rows md5 identical, no leftover session, 0 ungranted locks. Identical to before. |
| Reader arriving during the wait | Blocked until its own 3 s timeout (`57014`): the queued ACCESS EXCLUSIVE blocks plain reads. |
| Failure **after** the first statement (induced with `statement_timeout` 3/8/15 ms, on a copy) | Failed at the `ADD CONSTRAINT` statement; column was **not** left behind, history unchanged: the transaction is atomic. |
| EF runner with `Options=-c lock_timeout=4s` in the connection string | Stopped in 7.2 s with `55P03`. Same runner without `Options`: no stop until the harness killed it at 25 s (exit 124). |
| A2 apply, no traffic, `6s/60s` | Exit 0 in **0.041 s on the test DB** (not a production estimate). History 52, column `varchar(32)` nullable no default, constraint `convalidated = true`, rows md5 identical, 0 rows with a source, `Source` NULL and `VnpayAuthenticatedIpn` inserts accepted, `'Other'` refused by `CK_PaymentProviderEvents_Source`. Re-running the script: exit 0, still 52. |

Full-chain artifact (`idempotent.sql`, session rehearsals C4; isolated PostgreSQL 18.3, same SQL byte-for-byte, `6f04f070…dc88`):

| Case | Result |
|---|---|
| Empty database, non-superuser owner role | Exit 0; history 52; catalog equals the `dotnet ef database update` result except leading indentation in 6 plpgsql function bodies (normalized bodies equal); re-run is a no-op. |
| Database at migration 51 with inbox rows, **old** 9-migration script | Exit 0 and **no change** (history stays 51, no `Source` column): the stale script silently skips migration 52. |
| Same database, new artifact | History 52; catalog hash equal to the EF-built reference; rows intact; check validated; re-run is a no-op. |
| Induced failure mid-chain (`statement_timeout` 3/15 ms, empty database) | Failed in migration 8 with migrations 1–7 **committed**; re-running finished the chain. |
| Repo `backend-migration-manifest.py generate` | Refused the old file (`MIGRATION_SOURCES_DISAGREE`); on a scratch copy with the new file: 52 IDs, ordinal order, last `…AddPaymentProviderEventSource`. |

## 7. Not proven (do not assume)

* The real database's applied-migration list, its row count in `"PaymentProviderEvents"`, its other clients, and how long ACCESS EXCLUSIVE would be held there.
* That `bha_operator` can run this script (owner of the table) on RDS; that the connection reaches RDS with `PGOPTIONS` honoured through whatever proxy/bastion is used.
* Any run on EC2, RDS, SSM or a shared database; `DEPLOY_LIVE`, `SSM_LIVE`, `CLOUD_WRITES`: `NOT_RUN`.
* That the manifest gate passes on the actual published PR HEAD (the scratch-copy pass used a local commit SHA).
* That the not-yet-applied migrations (whichever they are, from the target's real history) apply on a populated database: the seed-content and trigger migrations 10–52 were never rehearsed on real data, and migrations 7 and 8 never on real data at all.
