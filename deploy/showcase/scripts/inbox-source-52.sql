-- BHA-CHECKOUT-001-PR17A9-5-C6: the ONLY SQL a remote existing database may receive for migration 52
-- (AddPaymentProviderEventSource), and only through inbox-source-52.sh, which supplies every :variable below.
--
--   psql -X -v ON_ERROR_STOP=1 -v expected_51=… -v expected_52=… -v lock_ms=… -v stmt_ms=… -v range_file=… -f inbox-source-52.sql
--
-- ONE psql invocation = ONE PostgreSQL session. Everything below is checked IN that session, and only then is range_file
-- (migration 52 alone: START TRANSACTION … COMMIT) loaded:
--   * (the path of range_file is validated, because psql passes it to \i unquoted)
--   * the ordered migration-ID list in "__EFMigrationsHistory" equals the 51 (or 52) IDs of the candidate manifest, not just a row count;
--   * the catalog agrees with that history (no Source column/CHECK at 51; the exact column and a validated CHECK at 52);
--   * lock_timeout and statement_timeout in THIS session are positive and equal the approved budgets (pg_settings setting + unit = ms).
-- Anything else RAISEs before range_file is read: psql exits 3. The wrapper never sets or repairs a timeout and never reconnects.
-- State 52 loads nothing (exit 0). A connection lost while COMMIT is in flight leaves the outcome unknown: read history/catalog from a NEW connection.

\set ON_ERROR_STOP on

\if :{?expected_51}
\else
  \set expected_51 ''
\endif
\if :{?expected_52}
\else
  \set expected_52 ''
\endif
\if :{?lock_ms}
\else
  \set lock_ms ''
\endif
\if :{?stmt_ms}
\else
  \set stmt_ms ''
\endif
\if :{?range_file}
\else
  \set range_file ''
\endif

-- 1. inputs and the two session timeouts (read from this session, never set here)
SELECT
  (:'lock_ms' ~ '^[1-9][0-9]*$' AND :'stmt_ms' ~ '^[1-9][0-9]*$' AND :'range_file' ~ '^/[A-Za-z0-9._/-]+$'
   AND :'expected_51' ~ '^([0-9]{14}_[A-Za-z0-9_]+,){50}[0-9]{14}_[A-Za-z0-9_]+$'
   AND :'expected_52' = :'expected_51' || ',20261220065354_AddPaymentProviderEventSource') AS inputs_ok,
  COALESCE((SELECT unit = 'ms' AND setting = :'lock_ms' FROM pg_settings WHERE name = 'lock_timeout'), false) AS lock_ok,
  COALESCE((SELECT unit = 'ms' AND setting = :'stmt_ms' FROM pg_settings WHERE name = 'statement_timeout'), false) AS stmt_ok,
  to_regclass('public."__EFMigrationsHistory"') IS NOT NULL AS has_history,
  to_regclass('public."PaymentProviderEvents"') IS NOT NULL AS has_table
\gset

-- 2. history, as one ordered list (empty when there is no history table)
\if :has_history
  SELECT COALESCE(string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C"), '') AS history FROM "__EFMigrationsHistory"
  \gset
\else
  \set history ''
\endif

-- 3. catalog facts about the one table migration 52 touches
SELECT
  EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentProviderEvents' AND column_name = 'Source') AS has_col,
  EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = to_regclass('public."PaymentProviderEvents"') AND conname = 'CK_PaymentProviderEvents_Source') AS has_chk,
  COALESCE((SELECT data_type = 'character varying' AND character_maximum_length = 32 AND is_nullable = 'YES' AND column_default IS NULL
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentProviderEvents' AND column_name = 'Source'), false) AS col_ok,
  COALESCE((SELECT convalidated AND pg_get_constraintdef(oid) = 'CHECK ((("Source" IS NULL) OR (("Source")::text = ''VnpayAuthenticatedIpn''::text)))'
            FROM pg_constraint WHERE conrelid = to_regclass('public."PaymentProviderEvents"') AND conname = 'CK_PaymentProviderEvents_Source'), false) AS chk_ok,
  EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PaymentProviderEvents'
            AND indexname = 'IX_PaymentProviderEvents_Provider_ProviderEventId' AND indexdef LIKE 'CREATE UNIQUE INDEX%("Provider", "ProviderEventId")') AS unique_ok,
  COALESCE((SELECT string_agg(column_name, ',' ORDER BY column_name COLLATE "C") FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'PaymentProviderEvents' AND column_name <> 'Source'), '') AS base_cols
\gset

-- 4. one verdict
SELECT CASE
  WHEN NOT (:'inputs_ok')::boolean THEN 'REFUSED_INPUTS_INVALID'
  WHEN NOT (:'lock_ok')::boolean THEN 'REFUSED_LOCK_TIMEOUT_NOT_THE_APPROVED_BUDGET'
  WHEN NOT (:'stmt_ok')::boolean THEN 'REFUSED_STATEMENT_TIMEOUT_NOT_THE_APPROVED_BUDGET'
  WHEN NOT (:'has_history')::boolean THEN 'REFUSED_NO_HISTORY_TABLE'
  WHEN :'history' = :'expected_52' THEN
    CASE WHEN (:'has_col')::boolean AND (:'col_ok')::boolean AND (:'chk_ok')::boolean AND (:'unique_ok')::boolean THEN 'ALREADY_APPLIED'
         ELSE 'REFUSED_HISTORY_52_BUT_CATALOG_DIFFERS' END
  WHEN :'history' = :'expected_51' THEN
    CASE WHEN NOT (:'has_col')::boolean AND NOT (:'has_chk')::boolean AND (:'unique_ok')::boolean
              AND :'base_cols' = 'AttemptId,Id,PayloadHash,ProcessingStatus,Provider,ProviderEventId,ProviderReference,ReceivedAtUtc,SignatureValid' THEN 'APPLY_52'
         ELSE 'REFUSED_HISTORY_51_BUT_CATALOG_DIFFERS' END
  ELSE 'REFUSED_HISTORY_IS_NOT_EXACTLY_THE_MANIFEST_51_OR_52'
END AS verdict
\gset

SELECT :'verdict' = 'APPLY_52' AS go, :'verdict' = 'ALREADY_APPLIED' AS done \gset

\echo inbox-source-52: verdict=:verdict
\if :go
  \echo inbox-source-52: history is exactly the manifest migrations 1-51, catalog is the baseline, and lock_timeout=:lock_ms ms / statement_timeout=:stmt_ms ms are in effect in this session; loading migration 52 only
  \i :range_file
  -- read back in the same session; a result that is not "52 + catalog" is an error (the session ends, nothing is repaired here)
  SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C") = :'expected_52' AS history_52 FROM "__EFMigrationsHistory" \gset
  SELECT COALESCE((SELECT convalidated FROM pg_constraint WHERE conrelid = to_regclass('public."PaymentProviderEvents"') AND conname = 'CK_PaymentProviderEvents_Source'), false) AS chk_valid \gset
  SELECT ((:'history_52')::boolean AND (:'chk_valid')::boolean AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'PaymentProviderEvents' AND column_name = 'Source')) AS applied_ok \gset
  \if :applied_ok
    \echo inbox-source-52: applied; history is the manifest 52 migrations and the CHECK is validated
  \else
    DO $$ BEGIN RAISE EXCEPTION 'inbox-source-52: the read-back after loading is not 52 + catalog; read history and catalog from a NEW connection before any decision'; END $$;
  \endif
\elif :done
  \echo inbox-source-52: history is the manifest 52 migrations and the catalog matches; nothing loaded
\else
  \echo inbox-source-52: REFUSED before loading any SQL. Nothing was changed. See the state table in the runbook.
  DO $$ BEGIN RAISE EXCEPTION 'inbox-source-52 refused: see the verdict above'; END $$;
\endif
