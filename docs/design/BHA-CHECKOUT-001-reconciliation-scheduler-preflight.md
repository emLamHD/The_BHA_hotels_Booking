# BHA-CHECKOUT-001 · Reconciliation scheduler preflight

- **Trạng thái:** Proposed. Đây là bằng chứng đo và đề xuất cho OC. Tài liệu không đổi mã, schema, migration hay index trong repo, và **không cho phép nối scheduler**: quyền đó cần MEP riêng sau khi OC chốt các quyết định ở §7.
- **Baseline:** `develop` `63dbb8725e7235b5f4aa672924b66dc3914461bf` (#232, `RECON_OVERDUE_CLOSED`). Pilot **OFF**. Worker inbox triển khai **OFF**. Chưa có gì gọi reader, lookup hay page runner ngoài test.
- **Phạm vi:** đo chi phí quét của predicate năm trạng thái (A1), đối chứng index trong DB thử (A2), đề xuất ngân sách mỗi chu kỳ (A3) và bảng cursor/retry (A4). D5, `FirstObservedAtUtc` và ngữ nghĩa Tx D giữ nguyên (S2 §4.6, ADR 0012 D5 và Amendment 1).
- **Nguồn mã đã đọc:** `PaymentReconciliationCandidateReader` (SQL và keyset), `PaymentReconciliationLookup` (#230), `PaymentReconciliationPageRunner` (#231 và C1), `PaymentChargeProcessing`, `PaymentGatewayReferenceLookup`, `PaymentInboxRecoveryWorker` (tiền lệ ngân sách), cấu hình `PaymentAttempts` trong `PaymentConfigurations.cs`.

## 0. Tóm tắt

| | Kết luận | Mức bằng chứng |
|---|---|---|
| **A1** | Reader không có index hỗ trợ nên **mỗi trang quét cả bảng** (≈52.000 buffer ≈ 410 MB ở 1 triệu hàng): 80–107 ms/trang với 2 worker song song, 214–237 ms/trang một tiến trình. Một lượt quét cả candidate (đọc, không gồm gateway) trên PostgreSQL cô lập: 2.608 candidate / 53 trang ≈ 10,9 s; 21.000 candidate / 421 trang ≈ 90 s; 105.000 candidate / 2.101 trang ≈ 474,7 s. Thời gian tăng theo **số trang × kích thước bảng**. | Đo thật, một máy, PG 17.10, không tải đồng thời. |
| **A2** | Index thử trong DB cô lập (partial 10–11 MB, full 39 MB) đưa mỗi trang xuống 0,02–0,16 ms (partial) và lượt quét 21.000 candidate từ ≈90 s xuống 84–94 ms (partial) hoặc 414–428 ms (full). Với ngân sách đề xuất (≤2 trang/chu kỳ) quét lặp **chưa là nút thắt về thời gian ở 1 triệu hàng**, nhưng chi phí tăng tuyến tính theo bảng (không thấy cơ chế lưu giữ trong repo) và theo số trang của một lượt. **Tác động khi chạy đồng thời và chi phí ghi chưa đo** nên quyết định dùng index để lại cho lát sau. | Đo thật, một lượt/dataset; tải đồng thời, chi phí ghi, PG 18.3: `NOT RUN`. |
| **A3** | Đề xuất: page size 50 (100 nếu chưa có index), tối đa 100 candidate và ngân sách mềm 120 s mỗi chu kỳ, nghỉ 60 s sau mỗi chu kỳ, timeout mỗi lookup 5 s, và pha retry-trước có deadline riêng 24 s (20% của 120 s, tối đa 20 mục; 24 s là ngân sách đề xuất, không phải số đo hay bảo đảm). Chi phí reader đã đo; thời gian gateway và số liệu quy mô **là giả định** (§5). Thời gian gateway, không phải reader, quyết định độ dài một lượt quét. **Cấu hình này chưa đáp ứng** kịch bản 105.000 candidate (≈ 26,5 giờ để đi hết tập) và chưa đạt mục tiêu 30 phút ở 21.000 candidate (≈ 5,3 giờ); khả năng đi hết tập là điều kiện của gate scheduler (§5). | Reader: đo. Gateway/commit: giả định ghi rõ. |
| **A4** | Bảng cursor/retry ở §6: giữ tiến độ bằng cursor trong RAM và cùng `asOfUtc`; lỗi hoặc hủy không có kết quả trang thì chạy lại từ cursor đầu vào bằng scope mới; candidate cần retry quay lại qua danh sách retry-trước trong RAM (pha có deadline 24 s, hủy hợp tác), sau đó qua lượt quét kế tiếp. Lỗi lặp tại một trang **không có cách bỏ qua candidate lỗi** trong đề xuất này: việc đó cần hợp đồng riêng (§6, §7). | Đề xuất thiết kế, dựa trên mã đã đọc. |

**Quyết định cần OC (§7):** có dùng index và khi nào; mục tiêu độ trễ phát hiện; điều kiện đi hết tập candidate và cách tránh hỏi lại mãi các candidate chưa trả tiền; hợp đồng bỏ qua candidate lỗi; yêu cầu một instance (hoặc khóa) cho scheduler.

## 1. Baseline: những gì đã có

- **Reader** (`ReadAsync(asOfUtc, after, limit)`): một lần đọc không theo dõi; `asOf` cắt xuống microsecond; cửa sổ `ExpiresAtUtc <= asOf AND ExpiresAtUtc > asOf − 168h`; trạng thái đã lưu thuộc `Initiated, AwaitingPayment, Expired, Cancelled, Failed`; keyset `("ExpiresAtUtc","Id")`; `ORDER BY ExpiresAtUtc, Id`; `limit` 1–100. Thứ tự là **hạn cũ nhất trước**, tức candidate gần cuối cửa sổ được xét trước.
- **Lookup một candidate:** đọc lại theo Id, kiểm danh tính/trạng thái/cửa sổ theo đồng hồ hiện tại, hỏi cổng **đúng một lần** (`PaymentGatewayReferenceLookup`, có timeout tùy chọn), rồi chuyển đáp án qua Capture → Triage → Tx D như webhook. Kết quả: `AttemptMissing, IdentityChanged, StatusNotCandidate, NotYetExpired, WindowEnded, NoGateway, Unavailable, Failed, Processed`. Một `Processed` có thể chứa mục `RetryLater` (bước Capture, Triage hoặc Settle) khi một bước không quyết được và không ghi gì.
- **Page runner:** một lần đọc một trang, xử lý tuần tự, mỗi store tự commit; `ThrowIfCancellationRequested` trước mỗi candidate và trước khi trả trang. `Next` = khóa của candidate cuối **đã đọc** khi trang đầy, null khi trang ngắn hoặc rỗng. Lỗi hoặc hủy: ném, **không có trang và không có cursor**; những gì đã commit giữ nguyên; chạy lại từ cùng cursor an toàn nhờ recheck và idempotency (khoản đã thấy không ghi lại, `FirstObservedAtUtc` không dịch).
- **Tiền lệ cấu hình:** `PaymentInboxRecoveryWorkerOptions` mặc định `BatchSize 10`, `Pause 30 s` (chờ trước **mọi** lượt), `LookupTimeout 10 s`, `MaxConsecutiveRowFaults 3`; cursor chỉ nằm trong RAM; mỗi dòng có scope riêng.
- **Index hiện có của `PaymentAttempts`:** `PK(Id)`, `HoldId` (unique), `Provider+ProviderReference` (unique), `ScopeHash+KeyHash` (unique), `ReservationId` (unique), `CustomerAccountId`, `PropertyId+HoldId`, `PropertyId+ReservationId`. **Không có index trên `ExpiresAtUtc` hay `Status`.** `ExpiresAtUtc` luôn bằng `CreatedAtUtc + 15 phút` (`CK_PaymentAttempts_Times`). Trong repo không thấy cơ chế xóa hay lưu giữ hàng `PaymentAttempts`.
- **Hệ quả của #232:** attempt `Initiated`/`AwaitingPayment` quá hạn không bị đánh dấu `Expired` (việc đó ngoài scope), nên mọi attempt chưa trả tiền nằm trong cửa sổ đều là candidate **ở mọi lượt quét** cho đến hết 168h. Không có trạng thái "đã hỏi lúc nào" nên scheduler không có bộ nhớ nào ngoài RAM.

## 2. Cách tái lập phép đo

Môi trường: PostgreSQL **17.10** cô lập (binary `initdb/pg_ctl/postgres`, auth `trust`, cổng 54329, `-c fsync=off -c max_connections=300 -c timezone=UTC`), **thư mục dữ liệu nằm trên tmpfs** (RAM). Máy 8 vCPU, 10 GB RAM. Cấu hình hiệu lực: `shared_buffers 128MB`, `work_mem 4MB`, `max_parallel_workers_per_gather 2`, `effective_cache_size 4GB`, `random_page_cost 4`. Schema do `dotnet ef database update` tạo trên DB `thebha_plan` (CI dùng PostgreSQL 18.3, xem §7). Dữ liệu tổng hợp, không có dữ liệu thật.

```bash
initdb -D "$S/pgdata" -U thebha --auth=trust --encoding=UTF8 --locale=C.UTF-8
pg_ctl -D "$S/pgdata" -l "$S/pg.log" -o "-p 54329 -c listen_addresses=127.0.0.1 -c unix_socket_directories= -c timezone=UTC -c max_connections=300 -c fsync=off" start
psql "host=127.0.0.1 port=54329 dbname=postgres user=thebha" -c 'CREATE DATABASE thebha_plan'
ConnectionStrings__TheBhaDatabase="Host=127.0.0.1;Port=54329;Database=thebha_plan;Username=thebha;Password=<local-password>" \
  dotnet ef database update --project Back_End/src/TheBha.Infrastructure/TheBha.Infrastructure.csproj \
  --startup-project Back_End/src/TheBha.Api/TheBha.Api.csproj --no-build --configuration Release
```

**SQL thực tế của reader** (lấy từ log PostgreSQL khi chạy `PaymentReconciliationCandidateReaderTests`; `$1 = asOf`, `$2 = asOf − 168h`, `$3`/`$5 = limit`, `$3,$4 = (ExpiresAtUtc, Id)` của cursor):

```sql
-- trang đầu
SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc"
FROM (SELECT * FROM "PaymentAttempts"
      WHERE "Status" IN ('Initiated','AwaitingPayment','Expired','Cancelled','Failed')
        AND "ExpiresAtUtc" <= $1 AND "ExpiresAtUtc" > $2) AS t
ORDER BY t."ExpiresAtUtc", t."Id" LIMIT $3
-- trang có cursor: thêm vào điều kiện trong: AND ("ExpiresAtUtc","Id") > ($3,$4), LIMIT $5
```

**Bộ dữ liệu** (xác định, không dùng `random()`; mọi giá trị là hàm của `i`; `asOf` cố định `2026-12-16T09:00:00Z`; bỏ FK bằng `session_replication_role = replica`, các CHECK vẫn chạy; `VACUUM ANALYZE` và `CHECKPOINT` sau khi nạp):

```sql gen.sql
-- Dữ liệu xác định (không random()): mọi giá trị là hàm của i. asOf cố định 2026-12-16T09:00:00Z.
-- :scenario = 'A' (gần #232: hạn trải trên 730 ngày, cắt theo giờ, 70 Confirmed/10 Expired/5 Cancelled/5 Failed/5 AwaitingPayment/3 NeedsReview/2 Initiated)
--           hoặc 'B' (:w hàng đầu có hạn trong cửa sổ 168h với 25 Confirmed/5 NeedsReview/25 Initiated/25 AwaitingPayment/10 Expired/5 Cancelled/5 Failed; còn lại như A nhưng cũ hơn cửa sổ)
-- :n = tổng số hàng; :w = số hàng tập trung trong cửa sổ (0 cho kịch bản A).
\set ON_ERROR_STOP on
TRUNCATE "PaymentAttempts" CASCADE;
SET session_replication_role = replica;      -- skip the FKs (no Properties/Holds/Reservations in the scratch DB); the CHECKs still run
INSERT INTO "PaymentAttempts"
 ("Id","PropertyId","HoldId","ReservationId","CustomerAccountId","GuestAccessTokenHash","ScopeHash","KeyHash","RequestFingerprint","Option","CurrencyCode","TotalAmount","PayableAmount","RulesVersion","Provider","ProviderReference","ProviderSessionRef","Status","ObservedPaidTotal","ObservedAtUtc","ExpiresAtUtc","CreatedAtUtc","UpdatedAtUtc","Version")
SELECT md5('att'||i)::uuid, '10000000-0000-0000-0000-000000000001'::uuid, md5('hold'||i)::uuid,
       CASE WHEN st = 'Confirmed' THEN md5('res'||i)::uuid END,
       md5('cust'||(i % 5000))::uuid, NULL,
       md5('s1'||i)||md5('s2'||i), md5('k1'||i)||md5('k2'||i), md5('f1'||i)||md5('f2'||i),
       'Full','VND', 2000000 + (i % 100) * 10000, 2000000 + (i % 100) * 10000, 1,
       'synthetic', 'ref_'||i, CASE WHEN st <> 'Initiated' THEN 'sess_'||i END,
       st, NULL, NULL, ex, ex - interval '15 minutes', ex - interval '14 minutes', 0
FROM (
  SELECT i,
         CASE WHEN :'scenario' = 'B' AND i <= :w
              THEN (timestamptz '2026-12-16 09:00:00+00' - floor(u * 604799) * interval '1 second')
              WHEN :'scenario' = 'B' THEN date_trunc('hour', timestamptz '2026-12-16 09:00:00+00' - interval '169 hours' - u * interval '730 days')
              ELSE date_trunc('hour', timestamptz '2026-12-16 09:00:00+00' - u * interval '730 days') END AS ex,
         CASE WHEN :'scenario' = 'B' AND i <= :w THEN
                CASE WHEN i % 100 < 25 THEN 'Confirmed' WHEN i % 100 < 30 THEN 'NeedsReview' WHEN i % 100 < 55 THEN 'Initiated'
                     WHEN i % 100 < 80 THEN 'AwaitingPayment' WHEN i % 100 < 90 THEN 'Expired' WHEN i % 100 < 95 THEN 'Cancelled' ELSE 'Failed' END
              ELSE
                CASE WHEN i % 100 < 70 THEN 'Confirmed' WHEN i % 100 < 80 THEN 'Expired' WHEN i % 100 < 85 THEN 'Cancelled' WHEN i % 100 < 90 THEN 'Failed'
                     WHEN i % 100 < 95 THEN 'AwaitingPayment' WHEN i % 100 < 98 THEN 'NeedsReview' ELSE 'Initiated' END END AS st
  FROM (SELECT i, (('x'||substr(md5('u'||i),1,8))::bit(32)::bigint)/4294967296.0 AS u FROM generate_series(1, :n) i) g
) q;
RESET session_replication_role;
VACUUM (ANALYZE) "PaymentAttempts";
CHECKPOINT;
```

Câu lệnh thống kê bộ dữ liệu (số liệu ở bảng dưới):

```sql dataset.sql
SELECT count(*) AS total_rows,
  count(*) FILTER (WHERE "Status"='Confirmed') confirmed, count(*) FILTER (WHERE "Status"='Initiated') initiated,
  count(*) FILTER (WHERE "Status"='AwaitingPayment') awaiting, count(*) FILTER (WHERE "Status"='Expired') expired,
  count(*) FILTER (WHERE "Status"='Cancelled') cancelled, count(*) FILTER (WHERE "Status"='Failed') failed, count(*) FILTER (WHERE "Status"='NeedsReview') needsreview,
  count(*) FILTER (WHERE "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours') AS expiry_in_window,
  count(*) FILTER (WHERE "Status" IN ('Initiated','AwaitingPayment','Expired','Cancelled','Failed') AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours') AS candidates,
  count(DISTINCT "ExpiresAtUtc") FILTER (WHERE "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours' AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00') AS distinct_expiries_in_window
FROM "PaymentAttempts";
SELECT pg_size_pretty(pg_relation_size('"PaymentAttempts"')) heap, pg_relation_size('"PaymentAttempts"')/8192 heap_pages, pg_size_pretty(pg_indexes_size('"PaymentAttempts"')) indexes_total, pg_size_pretty(pg_total_relation_size('"PaymentAttempts"')) total;
```

| Bộ | Hàng | Hàng có hạn trong cửa sổ | Candidate | Hạn khác nhau trong cửa sổ | Heap / index hiện có |
|---|---|---|---|---|---|
| A100k | 100.000 | 946 | **259** | 167 | 41 MB / 51 MB |
| A1M | 1.000.000 | 9.543 | **2.608** | 167 | 407 MB / 501 MB |
| B1M3k | 1.000.000 | 3.000 | **2.100** | 2.995 | 407 MB / 501 MB |
| B1M30k | 1.000.000 | 30.000 | **21.000** | 29.278 | 407 MB / 500 MB |
| B1M150k | 1.000.000 | 150.000 | **105.000** | 132.713 | 406 MB / 495 MB |

A1M gần #232 (cùng phân bố, nhưng uuid xác định và thêm cỡ 1 triệu). Kịch bản B mô phỏng sự cố mất webhook hoặc cổng ngừng: phần lớn attempt gần đây chưa trả tiền. Bảng cố ý có các hạn trùng nhau (kịch bản A cắt theo giờ) để thử thứ tự phụ theo `Id`. Các con số quy mô **không có trong repo**; đây là kịch bản tổng hợp, giả định ghi ở §5.

**Lượt quét cả candidate** (một lượt = chuỗi trang cùng `asOf`, mỗi trang là một câu lệnh có tham số như trên; trang kết thúc khi ngắn). Vòng lặp là khối PL/pgSQL `DO` (đo bằng `clock_timestamp()` quanh từng câu `EXECUTE … USING`, `cursor_tuple_fraction = 1`), nên **chạy một tiến trình**: các lượt này trùng với lượt đặt `max_parallel_workers_per_gather = 0` (vòng `FOR … EXECUTE` chạy qua con trỏ):

```sql pass.sql
\set ON_ERROR_STOP on
-- Một lượt quét: các trang liên tiếp cùng asOf, mỗi trang là một câu lệnh có tham số; kết thúc khi trang ngắn. Dùng: psql -v lim=50 -f pass.sql
SET cursor_tuple_fraction = 1;
SET bha.lim = :'lim';
DROP TABLE IF EXISTS pagetimes;
CREATE TEMP TABLE pagetimes(page int, ms numeric, n int);
DO $do$
DECLARE
  as_of timestamptz := timestamptz '2026-12-16 09:00:00+00';
  lim int := current_setting('bha.lim')::int;
  cur_at timestamptz; cur_id uuid; r record; cnt int; pages int := 0;
  t0 timestamptz; last_at timestamptz; last_id uuid;
BEGIN
  LOOP
    t0 := clock_timestamp(); cnt := 0;
    IF cur_at IS NULL THEN
      FOR r IN EXECUTE $q$SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc" FROM (SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= $1 AND "ExpiresAtUtc" > $2) AS t ORDER BY t."ExpiresAtUtc", t."Id" LIMIT $3$q$ USING as_of, as_of - interval '168 hours', lim
      LOOP cnt := cnt + 1; last_at := r."ExpiresAtUtc"; last_id := r."Id"; END LOOP;
    ELSE
      FOR r IN EXECUTE $q$SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc" FROM (SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= $1 AND "ExpiresAtUtc" > $2 AND ("ExpiresAtUtc", "Id") > ($3, $4)) AS t ORDER BY t."ExpiresAtUtc", t."Id" LIMIT $5$q$ USING as_of, as_of - interval '168 hours', cur_at, cur_id, lim
      LOOP cnt := cnt + 1; last_at := r."ExpiresAtUtc"; last_id := r."Id"; END LOOP;
    END IF;
    pages := pages + 1;
    INSERT INTO pagetimes VALUES (pages, extract(epoch FROM clock_timestamp() - t0) * 1000, cnt);
    EXIT WHEN cnt < lim;
    cur_at := last_at; cur_id := last_id;
  END LOOP;
END $do$;
SELECT json_build_object('pages', count(*), 'rows', sum(n), 'total_ms', round(sum(ms)),
  'first_ms', round((SELECT ms FROM pagetimes WHERE page = 1), 1), 'mean_ms', round(avg(ms), 1),
  'p95_ms', round((percentile_cont(0.95) WITHIN GROUP (ORDER BY ms))::numeric, 1), 'max_ms', round(max(ms), 1)) FROM pagetimes;
```

**Kế hoạch từng trang:** `EXPLAIN (ANALYZE, BUFFERS)` trên câu lệnh thật (hằng số thay tham số) cho trang 1, trang 2 (cursor = hàng cuối trang 1), trang giữa và trang cuối; cursor lấy bằng `SELECT … OFFSET k LIMIT 1 \gset`. Câu lệnh đo bằng psql có kế hoạch song song (2 worker); lần chạy thêm với `SET max_parallel_workers_per_gather = 0` cho đối chiếu một tiến trình. **Lượt đầu** là lượt đầu sau khi khởi động lại PostgreSQL (shared_buffers nguội; không xóa được cache hệ điều hành vì không có quyền root), **lượt lặp** là các lượt sau trên cùng dữ liệu.

```sql plan.sql
\set ON_ERROR_STOP on
-- Kế hoạch trang 1 và một trang có cursor. Dùng: psql -v k=49 -f plan.sql  (cursor = hàng thứ k+1 theo thứ tự đọc; k=49 là trang 2 của limit 50)
SET cursor_tuple_fraction = 1;
\echo === trang 1
EXPLAIN (ANALYZE, BUFFERS)
SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc"
FROM (SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours') AS t ORDER BY t."ExpiresAtUtc", t."Id" LIMIT 50;
SELECT "ExpiresAtUtc" AS cur_at, "Id" AS cur_id
FROM (SELECT "ExpiresAtUtc", "Id" FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours' ORDER BY "ExpiresAtUtc", "Id" OFFSET :k LIMIT 1) z \gset
\echo === trang sau cursor
EXPLAIN (ANALYZE, BUFFERS)
SELECT t."Id", t."Provider", t."ProviderReference", t."Status", t."ExpiresAtUtc"
FROM (SELECT * FROM "PaymentAttempts" WHERE "Status" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed') AND "ExpiresAtUtc" <= timestamptz '2026-12-16 09:00:00+00' AND "ExpiresAtUtc" > timestamptz '2026-12-16 09:00:00+00' - interval '168 hours' AND ("ExpiresAtUtc", "Id") > (:'cur_at', :'cur_id')) AS t
ORDER BY t."ExpiresAtUtc", t."Id" LIMIT 50;
```

**Index thử** (chỉ trong `thebha_plan`, không có trong repo). Phép so sánh gồm **ba lượt độc lập**: `baseline` (không index thử), `full` (chỉ index full) và `partial` (chỉ index partial). Mỗi lượt bắt đầu và kết thúc bằng tập index thử rỗng. Chạy cả hai index cùng lúc là **sai**: planner có thể chọn index partial trong lượt gắn nhãn `full` và hai kết quả không còn tách được. Các index sẵn có của bảng giữ nguyên ở cả ba lượt.

```sql drop_trial.sql
DROP INDEX IF EXISTS "IX_PaymentAttempts_ExpiresAtUtc_Id";
DROP INDEX IF EXISTS "IX_PaymentAttempts_Candidates";
```

```sql index_full.sql
CREATE INDEX "IX_PaymentAttempts_ExpiresAtUtc_Id" ON "PaymentAttempts" ("ExpiresAtUtc","Id");
```

```sql index_partial.sql
CREATE INDEX "IX_PaymentAttempts_Candidates" ON "PaymentAttempts" ("ExpiresAtUtc","Id")
  WHERE "Status" IN ('Initiated','AwaitingPayment','Expired','Cancelled','Failed');
```

Kiểm tra catalog trước và sau mỗi lượt: lỗi (dừng) nếu tập index thử khác `expect`; in toàn bộ index của bảng kèm kích thước.

```sql catalog.sql
\set ON_ERROR_STOP on
-- Dùng: psql -v expect='' | -v expect='IX_PaymentAttempts_ExpiresAtUtc_Id' | -v expect='IX_PaymentAttempts_Candidates'
SET bha.expect = :'expect';
DO $do$
DECLARE got text;
BEGIN
  SELECT coalesce(string_agg(indexname, ',' ORDER BY indexname), '') INTO got FROM pg_indexes
   WHERE schemaname = 'public' AND tablename = 'PaymentAttempts'
     AND indexname IN ('IX_PaymentAttempts_Candidates', 'IX_PaymentAttempts_ExpiresAtUtc_Id');
  IF got <> current_setting('bha.expect') THEN
    RAISE EXCEPTION 'tập index thử là [%], cần [%]', got, current_setting('bha.expect');
  END IF;
END $do$;
SELECT indexname, pg_size_pretty(pg_relation_size(format('%I.%I', schemaname, indexname)::regclass)) AS size
FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PaymentAttempts' ORDER BY indexname;
```

**Chạy ba lượt trên fixture nhỏ** (kiểm tra khả năng tái lập; đây không phải số đo). Cùng dữ liệu, cùng `asOf` (hằng số trong `pass.sql`/`plan.sql`), cùng page size 50 và cùng quy trình warm-up cho cả ba lượt: `ANALYZE`, khởi động lại PostgreSQL (shared_buffers nguội; cache của hệ điều hành không bị xóa), rồi ba lượt `pass.sql` (đầu, lặp, lặp):

```bash variants.sh
S=<thư mục scratch>                                              # chứa pgdata và các file .sql ở trên
P="host=127.0.0.1 port=54329 dbname=thebha_plan user=thebha"      # DB tổng hợp cô lập đã migrate; không dùng DB thật
PGOPTS="-p 54329 -c listen_addresses=127.0.0.1 -c unix_socket_directories= -c timezone=UTC -c max_connections=300 -c fsync=off"
psql "$P" -v scenario=B -v n=20000 -v w=3000 -f gen.sql          # fixture nhỏ; đo thật dùng n=1000000 và w=3000|30000|150000 (B) hoặc w=0 (A)
psql "$P" -f dataset.sql                                         # số hàng, trạng thái, hàng trong cửa sổ, candidate, kích thước
run_variant() {  # $1 = baseline | full | partial ; $2 = tập index thử mong đợi (rỗng cho baseline)
  psql "$P" -q -f drop_trial.sql                                 # luôn bắt đầu từ tập index thử rỗng
  case "$1" in full) psql "$P" -f index_full.sql;; partial) psql "$P" -f index_partial.sql;; esac
  psql "$P" -c 'ANALYZE "PaymentAttempts"'
  echo "=== $1"; psql "$P" -v expect="$2" -f catalog.sql         # trước lượt đo: dừng nếu sai tập index
  pg_ctl -D "$S/pgdata" -o "$PGOPTS" restart -m fast >/dev/null  # shared_buffers nguội cho lượt đầu
  for i in 1 2 3; do psql "$P" -At -v lim=50 -f pass.sql | tail -1; done
  psql "$P" -v k=49 -f plan.sql                                  # EXPLAIN (ANALYZE, BUFFERS): ghi plan thực tế, kể cả khi là Seq Scan
  psql "$P" -v expect="$2" -f catalog.sql                        # sau lượt đo: tập index không đổi
  psql "$P" -q -f drop_trial.sql                                 # dọn index thử trước lượt kế
}
run_variant baseline ''
run_variant full 'IX_PaymentAttempts_ExpiresAtUtc_Id'
run_variant partial 'IX_PaymentAttempts_Candidates'
```

Cách đọc kết quả: tên index trong dòng `Index Scan using …`/`Bitmap Index Scan on …` của `plan.sql` phải trùng index đang có trong lượt đó; nếu planner chọn `Seq Scan` thì ghi đúng kết quả đó, không ép bằng `SET enable_seqscan`. Trước lượt đo, `catalog.sql` là điều kiện dừng: `expect` khác thực tế thì không có số nào được ghi.

**Kết quả chạy thử `variants.sh` trên fixture 20.000 hàng** (scenario B, 3.000 hàng trong cửa sổ, 2.100 candidate; PostgreSQL 17.10 cô lập; đây là kiểm tra quy trình, **không phải số đo** và không thay bảng §3–§4):

| Lượt | Catalog (trước và sau lượt đo) | Plan trang 1 / trang sau cursor | Execution Time (ms) | 43 trang (ms, 3 lượt) |
|---|---|---|---|---|
| baseline | 8 index sẵn có, không index thử | `Seq Scan on "PaymentAttempts"` + top-N heapsort | 4,59 / 5,26 | 174 / 170 / 168 |
| full | thêm đúng `IX_PaymentAttempts_ExpiresAtUtc_Id` (808 kB) | `Index Scan using "IX_PaymentAttempts_ExpiresAtUtc_Id"` | 0,103 / 0,100 | 19 / 16 / 15 |
| partial | thêm đúng `IX_PaymentAttempts_Candidates` | `Index Scan using "IX_PaymentAttempts_Candidates"` | 0,110 / 0,201 | 16 / 14 / 14 |

Kiểm tra phản chứng trên cùng fixture: khi **cả hai** index cùng tồn tại (đúng như `index.sql` cũ), `plan.sql` chọn `Index Scan using "IX_PaymentAttempts_Candidates"` cho cả hai trang, tức lượt gắn nhãn `full` sẽ đo index partial; `catalog.sql -v expect=IX_PaymentAttempts_Candidates` khi đó dừng với `ERROR: tập index thử là [IX_PaymentAttempts_Candidates,IX_PaymentAttempts_ExpiresAtUtc_Id], cần [IX_PaymentAttempts_Candidates]`.

**Chi phí xử lý một candidate** (không phải reader): chạy `PaymentReconciliationOverdueTests` với `log_min_duration_statement = 0` và cộng thời gian câu lệnh theo giao dịch (DB test rỗng, loopback).

Raw output và log nằm trong scratchpad của phiên (không đưa vào repo): `raw/*.out`, `raw/suite.log`. Các khối SQL trên là phần thực thi tối thiểu của script đã đo (script điều phối `measure.py`/`suite.sh` chỉ lặp: nạp bộ dữ liệu, khởi động lại PostgreSQL, chạy `pass.sql` nhiều lượt, chạy `plan.sql`, tạo/xóa index thử). Số trong tài liệu được đối chiếu với `raw/suite.log` và các file `*.plan50.out`.

## 3. A1: chi phí truy vấn hiện tại (không index thêm)

### 3.1 Kế hoạch từng trang (limit 50, trang 1 / 2 / giữa / cuối; ms, `Execution Time`)

| Bộ | Song song (2 worker) | Một tiến trình | Nút quét | Buffer mỗi trang |
|---|---|---|---|---|
| A100k | 10,8 / 10,6 / 12,8 / 10,4 | 23,5 / 23,7 / 23,5 / 23,6 | Parallel Seq Scan / Seq Scan, top-N heapsort | ≈5.300 (5.018 read) |
| A1M | 79,9 / 80,6 / 85,3 / 82,8 | 223,7 / 230,8 / 222,0 / 231,9 | như trên | ≈52.200 (50.442 read) |
| B1M3k | 86,0 / 85,9 / 84,7 / 80,0 | 215,2 / 214,7 / 214,8 / 214,0 | như trên | ≈52.200 |
| B1M30k | 87,2 / 87,4 / 84,7 / 84,9 | 232,2 / 237,3 / 230,6 / 227,6 | như trên | ≈52.200 |
| B1M150k | 107,0 / 104,5 / 96,4 / 95,7 | `NOT RUN` | Parallel Seq Scan, top-N heapsort | ≈52.100 |

Mọi trang, kể cả trang có cursor, **quét toàn bảng** và loại 90–99,7% hàng bằng bộ lọc (`Rows Removed by Filter` ≈ 298.000–333.000 mỗi worker ở 1 triệu hàng). Điều kiện keyset không giúp giảm công việc khi không có index. "read" là đọc từ bộ nhớ hệ điều hành (tmpfs), không phải đĩa: các thời gian dưới đây là cận dưới CPU/bộ nhớ; số buffer mới là thước đo khối lượng I/O.

### 3.2 Cả một lượt quét (đọc, một tiến trình; ms)

| Bộ | Candidate | limit 50: trang | lượt đầu / lặp / lặp | limit 100: trang | lượt 1 / lượt 2 |
|---|---|---|---|---|---|
| A100k | 259 | 6 | 132 / 127 / 122 | 3 | 64 / 66 |
| A1M | 2.608 | 53 | 10.853 / 10.886 / 10.927 | 27 | 5.477 / 5.470 |
| B1M3k | 2.100 | 43 | 8.860 / 8.821 / 8.941 | 22 | 4.555 / 4.665 |
| B1M30k | 21.000 | 421 | 89.934 / 89.541 | 211 | 44.218 / 44.990 |
| B1M150k | 105.000 | 2.101 | **474.694 / 474.992** | — | `NOT RUN` |

Ở 1 triệu hàng trung bình mỗi trang 205–226 ms (A100k ≈ 21 ms); trang đầu 208–249 ms; lượt đầu sau khởi động lại không khác lượt lặp đáng kể vì dữ liệu nằm trong RAM. `limit 100` giảm một nửa số trang và thời gian lượt quét (reader). Các lượt "noparallel" cùng cách đo cho kết quả như nhau (A1M 11.203 / 11.262; B1M3k 8.822 / 8.884; B1M30k 90.406) vì vòng lặp PL/pgSQL chạy một tiến trình (quan sát: kết quả trùng với lượt đặt `max_parallel_workers_per_gather = 0`). **Chưa đo cả lượt quét với kế hoạch song song** (`NOT RUN`): chỉ có thời gian từng trang ở bảng §3.1; tài liệu không nhân chúng thành tổng.

### 3.3 Tách thời gian reader khỏi cổng và giao dịch tiền

| Phần | Đo được | Nguồn |
|---|---|---|
| Reader (một trang) | bảng §3.1 | `EXPLAIN` |
| `FindAsync` theo Id và tra `(Provider, ProviderReference)` | 0,046 ms và 0,025 ms trên bảng 1 triệu hàng (Index Scan trên PK và unique index) | `raw/lookup-by-key.out` |
| Candidate **không có tiền** (đã hỏi cổng giả, không có khoản Paid) | tổng thời gian câu lệnh ≈ 0,3–0,7 ms cho 3–4 câu lệnh (gồm 1–2 câu lệnh phụ của cổng giả trong test) | log PostgreSQL của `A_lookup_with_no_Paid_answer…` |
| Candidate **Paid được chốt** (Capture + Triage + Tx D) | 70 câu lệnh, 3 giao dịch, 11 lần `pg_advisory_xact_lock`; tổng thời gian câu lệnh 8,1–8,5 ms (Capture 1,2–1,3 ms, Triage 0,2 ms, Tx D 6,2–6,4 ms) | log PostgreSQL của `A_Paid_charge_seen_inside_the_window…` |
| Thời gian cổng thật | **không đo** (cổng giả không có độ trễ) | giả định §5 |
| Thời gian commit dưới tải, chờ khóa | **không đo** | `NOT RUN` |

Các câu lệnh của đường xử lý đều tra theo khóa (PK, unique) nên không phụ thuộc kích thước bảng `PaymentAttempts`; số liệu trên đo ở DB test rỗng, loopback, không tải. Độ trễ mạng DB–ứng dụng chưa đo.

## 4. A2: quyết định query/index

### 4.1 Đối chứng index trong DB cô lập

**Cô lập giữa các biến thể (đối chiếu log gốc).** Script đo gốc (`suite.sh`) chạy mỗi bộ dữ liệu theo thứ tự: nạp dữ liệu, đo `baseline`, tạo **chỉ** index partial, `ANALYZE`, đo, `DROP` cả hai index thử, tạo **chỉ** index full, `ANALYZE`, đo, `DROP` cả hai. Bằng chứng trong log gốc: (1) mỗi dòng `INDEX <bộ> <partial|full>` của `raw/suite.log` được ghi ngay sau khi tạo index bằng truy vấn `pg_stat_user_indexes` trên cả hai tên index thử, và mỗi dòng chỉ trả **một** hàng (đúng một index tồn tại, kích thước khớp bảng bên dưới): không lượt nào có cả hai index; (2) trong 8 file kế hoạch `*.idx_full.plan50.out` và `*.idx_partial.plan50.out`, chỉ có tên index của đúng biến thể (full: `IX_PaymentAttempts_ExpiresAtUtc_Id`; partial: `IX_PaymentAttempts_Candidates`), không có tên index còn lại; (3) mọi file `*.base*.plan50.out` (9 file) chỉ có `Seq Scan`, không index nào. Kết luận: **các số đo ở bảng dưới được đo riêng cho từng biến thể và được giữ nguyên**; chỉ hướng dẫn tái lập (`index.sql` cũ tạo cả hai index cùng lúc) sai và đã thay bằng ba lượt ở §2. Giới hạn: log gốc không ghi một dòng catalog riêng cho lượt `baseline` và cho mỗi lượt `pass` sau khi đo; việc không có index ở `baseline` được suy ra từ thứ tự script (đo trước khi tạo index; lần `DROP` cuối của bộ trước) và từ kế hoạch chỉ gồm `Seq Scan`. Quy trình mới thêm kiểm tra catalog tường minh cho cả ba lượt.

| Bộ | Index | Tạo (s) | Kích thước | Lượt quét limit 50 (ms): đầu / lặp / lặp | Kế hoạch từng trang (ms) |
|---|---|---|---|---|---|
| A100k | partial | 0,04 | 1.080 kB | 7 / 3 / 3 | 0,03–0,09, Index Scan |
| | full | 0,05 | 3.984 kB | 14 / 5 / 5 | 0,05–1,26 (cursor: Bitmap Heap Scan) |
| A1M | partial | 0,28 | 10 MB | 32 / 14 / 13 | 0,02–0,09, Index Scan, 53 buffer |
| | full | 0,55 | 39 MB | 342 / 298 / 305 | 0,05–13,2; trang cursor chọn **Bitmap Heap Scan** (4.574–8.680 buffer) |
| B1M3k | partial | 0,28 | 11 MB | 15 / 10 / 10 | 0,05–0,09 |
| | full | 0,55 | 39 MB | 38 / 25 / 25 | 0,06–1,48 |
| B1M30k | partial | 0,31 | 11 MB | 94 / 84 / 84 | 0,08–0,16, 53–54 buffer |
| | full | 0,53 | 39 MB | 426 / 428 / 414 | 0,07–0,11, 68–80 buffer |

(limit 100: A1M partial 10 / 11 ms, full 154 / 151; B1M30k partial 159 / 163, full 669 / 698.) Với 21.000 candidate, lượt quét đọc đi từ **≈ 90 s (không index) xuống 84–94 ms (partial) hoặc 414–428 ms (full)**, trên PostgreSQL cô lập, đo phần đọc. Index partial chỉ chứa hàng ở năm trạng thái nên nhỏ hơn index full ≈ 3,7 lần và kế hoạch ổn định; index full cho kế hoạch thay đổi giữa Index Scan và Bitmap Heap Scan ở trang cursor (A1M: cả lượt ≈ 300 ms). `CREATE INDEX` ở đây **không CONCURRENTLY**, chạy trên bảng không có tải; cách tạo trên bảng đang chạy chưa thử. B1M150k với index và A2M (2 triệu hàng): `NOT RUN`.

### 4.2 Kết luận về mức bằng chứng

1. **Quét lặp theo trang không là nút thắt thời gian ở ngân sách đề xuất (§5):** một chu kỳ đọc nhiều nhất 2 trang, tức 0,16–0,47 **giây** (2 × 80–237 ms, đo ở 1 triệu hàng), so với thời gian gateway của cùng chu kỳ (giả định, §5). Mỗi trang vẫn chạm ≈410 MB buffer; ảnh hưởng lên bộ nhớ đệm của tải OLTP khi chạy đồng thời **chưa đo**.
2. **Chi phí tăng tuyến tính theo kích thước bảng và theo số trang của lượt quét.** Bảng không có cơ chế lưu giữ trong repo nên lượt quét chậm dần theo tuổi hệ thống; ở 21.000–105.000 candidate một lượt quét chỉ phần đọc đã tốn 90–475 s.
3. **Index cho cải thiện lớn ở đường đọc** (số liệu §4.1). Chưa đo: chạy đồng thời với tải ghi/đọc, chi phí ghi (mỗi `INSERT` và mỗi lần đổi `Status` chạm thêm một cây B; với partial index, cột `Status` trong điều kiện làm cập nhật `Status` không còn đủ điều kiện HOT), phình index và vacuum, `CREATE INDEX CONCURRENTLY`, PostgreSQL 18.3. Index partial gắn chặt với danh sách trạng thái trong SQL của reader: đổi danh sách trạng thái phải đi cùng migration index.
4. **Điều kiện đặt vào gate scheduler:** không dùng scheduler quét nhiều hơn 2 trang/chu kỳ hoặc ở quy mô lớn hơn kịch bản đã đo (≈1 triệu hàng, ≤2,6k candidate trong cửa sổ cho cấu hình quét đầy) khi chưa có một trong hai: (a) migration index đã được OC chốt, đo thêm tải đồng thời và chi phí ghi trên PostgreSQL 18.3; (b) số liệu quy mô thật (số attempt mỗi ngày, tỷ lệ chưa trả tiền) chứng minh bảng không vượt quy mô đã đo.

## 5. A3: ngân sách mỗi chu kỳ (đề xuất)

**Giả định (không đo, ghi rõ để OC thay):** G1 độ trễ lookup cổng thật L ≈ 0,3 s điển hình, p95 ≈ 1 s `[UNVERIFIED]`; G2 độ trễ mạng DB–ứng dụng 1–2 ms mỗi câu lệnh (đường Paid 70 câu lệnh cộng thêm ≈ 0,07–0,14 s); G3 hầu hết candidate chưa trả tiền (checkout bị bỏ); G4 mục tiêu phát hiện khoản mất webhook trong vòng 30 phút ở p95, và **bắt buộc** trước `ExpiresAtUtc + 168h`; G5 một instance chạy scheduler; G6 trong repo không có số quy mô attempt.

| Tham số | Đề xuất | Căn cứ |
|---|---|---|
| Page size | **50** khi có index; **100** nếu chưa có index | Đo: ở không index, 100 giảm nửa số trang và thời gian lượt quét (A1M 10,9 → 5,5 s; B1M30k 90 → 44,6 s); với index khác biệt không đáng kể. Page size chỉ giới hạn số candidate và lookup của một lần gọi, **không** giới hạn thời gian. |
| Tối đa mỗi chu kỳ | **100 candidate** (2 trang 50) | Khối lượng gateway/commit của chu kỳ: 100 × (L + vài ms) ≈ 31 s với G1. Reader ≤ 2 trang ≈ 0,16–0,47 s (đo). |
| Ngân sách thời gian chu kỳ | **mềm 120 s** cho cả hai pha (retry-trước và quét chính); dừng cứng (hủy) ở 180 s | Giả định G1, G4. Bắt đầu trang mới chỉ khi `đã qua + limit × (thời gian trung bình mỗi candidate gần nhất) <` ngân sách; dùng `limit` = số candidate còn được phép để trang cuối không vượt ngân sách. |
| Pha retry-trước | **Deadline riêng 24 s** (20% của 120 s) tính theo thời gian trôi qua trên đồng hồ đơn điệu, gồm đọc lại attempt, lookup và xử lý kết quả; **tối đa 20 mục** là giới hạn bổ sung về số lượng, không phải bảo đảm về thời gian | Giới hạn 20 mục một mình **không** giữ pha này trong 20% chu kỳ: 20 lookup × timeout 5 s = 100 s chỉ chờ gateway, trước khi tính đọc DB và xử lý tiền. 24 s là ngân sách đề xuất, chưa phải số đo hay bảo đảm độ trễ. Xem "Pha retry-trước" bên dưới. |
| Timeout mỗi lookup | **5 s** (≤ `PaymentInboxRecovery.MaxLookupTimeout`) | Tiền lệ inbox worker 10 s; 5 s là giả định G1 (≈5 × p95). Trường hợp xấu nhất của 100 candidate đều timeout: 500 s → cần ngắt chu kỳ sớm khi `Unavailable` liên tiếp (§6). |
| Nghỉ giữa các chu kỳ | **60 s sau khi chu kỳ kết thúc**, tính cả chu kỳ rỗng | Tiền lệ inbox: nghỉ trước mọi lượt (30 s). Không chạy chồng lượt. |
| Kết thúc một lượt quét | **Chỉ khi một trang ngắn hoặc rỗng.** Không bỏ cursor theo tuổi | Bản đầu của tài liệu đề xuất bỏ cursor sau 6 giờ; đề xuất đó **sai**: nếu một lượt dài hơn ngưỡng, mỗi lượt lại bắt đầu từ candidate cũ nhất và phần cuối tập có thể liên tục không được đọc. Xem "Điều kiện đi hết tập" bên dưới. |

**Ước lượng độ dài một lượt quét đầy (số học từ giả định G1, nghỉ 60 s, 100 candidate/chu kỳ ≈ 91 s/chu kỳ — không phải số đo):**

| Candidate trong cửa sổ | Chu kỳ | Một lượt quét đầy |
|---|---|---|
| 259 | 3 | ≈ 4,6 phút |
| 2.608 | 27 | ≈ 41 phút |
| 21.000 | 210 | ≈ 5,3 giờ |
| 105.000 | 1.050 | ≈ 26,5 giờ (vượt 24 giờ) |

Thời gian gateway, không phải reader, quyết định độ dài lượt quét; vì candidate chưa trả tiền không biến mất khỏi tập (G3), mỗi lượt quét hỏi lại **tất cả**. Với ≳ 20.000 candidate ngân sách trên không đạt mục tiêu G4 nếu không giảm số lần hỏi lại (§7 mục 3).

**Điều kiện đi hết tập candidate (gate scheduler).**
- *Cấu hình đề xuất chưa đáp ứng mọi kịch bản đã xét.* Theo bảng trên (số học từ G1): 259 và 2.608 candidate đi hết trong ≈ 4,6 và ≈ 41 phút; 21.000 candidate mất ≈ 5,3 giờ, **không đạt** mục tiêu G4 (30 phút p95) cho candidate mới hết hạn; 105.000 candidate mất ≈ 26,5 giờ, vượt cả 24 giờ. Với cursor chỉ trong RAM, một lượt chỉ đi hết nếu worker chạy liên tục suốt thời gian đó; mỗi lần khởi động lại (hoặc nếu cursor bị bỏ) lại bắt đầu từ candidate cũ nhất, nên khi lượt dài hơn khoảng giữa hai lần khởi động, **phần cuối tập có thể liên tục không được đọc**.
- *Nhóm mới bị chậm theo độ dài lượt.* `asOf` cố định cho cả lượt nên candidate hết hạn sau `asOf` chỉ được đọc ở lượt kế: độ trễ phát hiện của nhóm mới ≥ độ dài một lượt. Candidate hết cửa sổ giữa lượt vẫn nằm trong tập của lượt và bị lookup chặn bằng `WindowEnded` (an toàn, tốn một lần đọc lại, không gọi cổng).
- *Quy tắc tiếp tục hoặc bắt đầu lại đề xuất:* một lượt kết thúc **chỉ** khi một trang ngắn hoặc rỗng; không có đồng hồ tuổi làm bỏ cursor; khởi động lại luôn bắt đầu lượt mới từ cursor null (hệ quả đã nêu ở §6). Làm mới `asOf` mà giữ cursor là lựa chọn khả dĩ vì cursor là vị trí trong thứ tự `(ExpiresAtUtc, Id)` và candidate mới nằm ở đuôi, nhưng hợp đồng reader yêu cầu giữ cùng `asOf` cho một lượt và chưa có test cho cách dùng này, nên **không được áp dụng khi chưa có quyết định của OC**.
- *Điều kiện đặt vào gate trước khi nối scheduler:* (1) tính độ dài lượt quét `ceil(candidate / 100) × (thời gian chu kỳ + nghỉ)` bằng số liệu quy mô thật và yêu cầu nó **không vượt** mục tiêu độ trễ phát hiện đã chốt và khoảng thời gian tối thiểu giữa hai lần triển khai; (2) nếu không đạt thì **không bật cấu hình này**; cần một trong: ngân sách lớn hơn, hỏi theo dải tuổi hoặc hai làn (mới và tồn đọng; reader cần tham số mới), hoặc cursor bền vững; mỗi cách là một lát riêng; (3) sau khi bật, đo và cảnh báo khi một lượt dài hơn ngưỡng đã chốt, thay vì tự bỏ cursor.

**Phối hợp ngân sách với cancellation.** (1) Page runner kiểm `ThrowIfCancellationRequested` trước mỗi candidate và trước khi trả trang, nên hạt hủy là **một candidate**: tối đa ≈ timeout lookup + commit của candidate đang chạy. (2) Hủy giữa trang làm mất cursor của trang (không có kết quả trang), nên ngân sách nên được kiểm **giữa các trang** (quy tắc `limit` ở bảng trên); hủy cứng chỉ là lưới an toàn. (3) Tín hiệu của ngân sách phải tách khỏi tín hiệu dừng host: hết ngân sách là kết thúc bình thường của chu kỳ, dừng host là hủy thật. (4) Thời gian DB (đọc trang, commit) nằm trong `CancellationToken` của EF/Npgsql; thời gian cổng nằm trong timeout lookup. (5) **Giới hạn:** timeout và hủy của lookup chỉ có hiệu lực nếu adapter **tôn trọng** token (`PaymentGatewayReferenceLookup` chờ adapter trả về; một câu trả lời đến sau giới hạn không được tin). Adapter bỏ qua token làm chu kỳ vượt ngân sách và không thể ngắt từ phía scheduler mà không bỏ rơi tác vụ đang chạy. Đây phải là điều kiện nghiệm thu của adapter ở PR17.

**Pha retry-trước (deadline riêng, hủy hợp tác).** (1) Chu kỳ 120 s mềm gồm hai pha: retry-trước rồi quét chính. Pha retry-trước có deadline **24 s** (20% của 120 s) đo bằng đồng hồ đơn điệu từ lúc pha bắt đầu; deadline tính cả đọc lại attempt (`FindAsync`), lookup và xử lý kết quả. Có thể giữ tối đa 20 mục như giới hạn số lượng bổ sung. (2) Trước khi bắt đầu **mỗi** mục retry, kiểm thời gian còn lại của pha retry **và** của chu kỳ; không đủ thì không bắt đầu mục mới. Khi chạm deadline của pha, ngừng bắt đầu mục mới và yêu cầu hủy mục đang chạy bằng token riêng của pha retry (token này liên kết với token của chu kỳ và của host, nên dừng host và deadline toàn chu kỳ vẫn chi phối cả hai pha). Sau khi mục đang chạy thoát, quét chính tiếp tục từ cursor đang giữ nếu chu kỳ còn ngân sách. (3) Đây là **deadline hủy hợp tác**: timeout lookup 5 s không bao gồm DB và commit, và hủy chỉ có hiệu lực khi adapter và các tầng dưới phản hồi token. Nếu phản hồi chậm, pha retry có thể vượt 24 s và làm giảm ngân sách còn lại cho quét chính; không có cơ chế ép dừng từ phía scheduler. Commit đã hoàn tất được giữ. Mục chưa bắt đầu vẫn đến hạn và **không tăng số lần thử**. Mục đang chạy bị hủy đi theo hợp đồng replay và recheck hiện có (lần sau `ReconcileAsync` kiểm lại trạng thái và cửa sổ, ghi lại không trùng); đề xuất không tính lần hủy do deadline là một lần thất bại của cổng, và quy tắc đếm lần thử cho mục này cần được chốt khi triển khai. (4) 24 s là ngân sách đề xuất theo tỷ lệ 20%, **không phải số đo**, không phải bảo đảm độ trễ; ví dụ 20 × 5 s = 100 s cho thấy vì sao số mục không thay được deadline.

## 6. A4: bảng quyết định cursor và retry

Quy ước: `asOf` của một lượt quét giữ nguyên đến hết lượt (lượt chỉ kết thúc khi một trang ngắn hoặc rỗng, không có ngưỡng tuổi bỏ cursor, xem §5); cursor chỉ nằm trong RAM. "Scope mới" nghĩa là tạo lại scope DI (DbContext) cho lần gọi kế tiếp; không dùng lại context sau lỗi. Cursor `Next` nói **đã đọc đến đâu**, không nói tiền đã xử lý xong: một candidate `Unavailable` hay `RetryLater` vẫn nằm sau cursor.

| Tình huống | Điều gì đã xảy ra | Cursor giữ | Lần sau đọc từ | Khi nào thử lại | Scope |
|---|---|---|---|---|---|
| Trang đầy, còn ngân sách | Trả trang, `Next` ≠ null | `Next` | `Next`, cùng `asOf` | ngay trang kế | dùng lại hoặc mới (mỗi trang một scope là đủ) |
| Trang ngắn hoặc rỗng | `Next` = null | bỏ | lượt mới: cursor null, `asOf` mới | sau nghỉ 60 s | mới |
| Hết ngân sách giữa hai trang | Trả trang bình thường, scheduler không gọi trang kế | `Next` của trang vừa xong | `Next`, cùng `asOf`, chu kỳ sau, cho đến khi lượt kết thúc | chu kỳ kế (sau nghỉ) | mới |
| Hủy cứng của ngân sách giữa trang | Ném `OperationCanceledException`, không trang, không cursor; candidate đã xử lý trước đó giữ nguyên | cursor **đầu vào** của trang | cursor đầu vào, cùng `asOf` | chu kỳ kế | mới |
| Host dừng (shutdown) | như hủy nhưng kết thúc worker, không bắt đầu gì mới | mất (RAM) | khởi động lại: lượt mới, cursor null, `asOf` mới | khi worker chạy lại | mới |
| Lỗi DB hoặc store ném ra khỏi page runner (khóa, timeout, ngắt kết nối) | Không trang, không cursor; commit trước lỗi giữ nguyên | cursor đầu vào | cursor đầu vào, cùng `asOf` | sau nghỉ ngắn (30 s); sau **3 lần liên tiếp** cùng cursor: dừng chu kỳ, nghỉ dài, ghi log loại lỗi | mới sau mỗi lỗi |
| Lỗi lặp lại ở cùng cursor (nghi một candidate gây lỗi) | Runner không cho biết candidate nào ném | cursor đầu vào | **Không tự bỏ qua.** Sau 3 lần liên tiếp ở cùng cursor: dừng chu kỳ, nghỉ dài, ghi log loại lỗi và số lần (không ghi mã định danh) và báo. `limit = 1` từ cursor đầu vào chỉ đọc **candidate đầu tiên sau cursor**: xác nhận được lỗi nằm ở đó, nhưng không tìm được candidate lỗi ở vị trí sau. Dò từng bước (mỗi bước một lần đọc, tức một lần quét cả bảng khi chưa có index) rồi dời cursor qua khóa của candidate lỗi **chưa có hợp đồng**: cần quy định ai được bỏ, trong bao lâu, và khoản tiền chưa đối soát được theo dõi thế nào. Hợp đồng riêng này là điều kiện trước khi triển khai | sau nghỉ dài; cho đến khi có hợp đồng, người vận hành xử lý | mới |
| `Unavailable` (timeout, lỗi tạm của cổng) | Không ghi gì; attempt vẫn là candidate | cursor đã tiến | candidate vào danh sách retry-trước | retry-trước (trong deadline 24 s của pha): sau 30 s, 2 phút, 10 phút (tối đa 3 lần trong lượt), rồi lượt quét kế | không đổi |
| Pha retry-trước chạm deadline 24 s (hoặc hết ngân sách chu kỳ) | Không bắt đầu mục mới; mục đang chạy bị hủy bằng token của pha; commit đã xong giữ nguyên | cursor chính **không đổi** (pha retry không đụng cursor chính) | các mục chưa bắt đầu vẫn trong danh sách, đến hạn, **không tăng số lần thử**; mục bị hủy giữa chừng đi theo replay/recheck, quy tắc đếm lần thử chốt khi triển khai | chu kỳ kế; quét chính tiếp tục từ cursor nếu chu kỳ còn ngân sách | scope mới cho quét chính; pha retry dùng scope riêng mỗi mục |
| Hủy pha retry phản hồi chậm | Pha retry vượt 24 s (hủy hợp tác) | cursor chính không đổi | quét chính chạy với phần ngân sách còn lại, có thể ít hoặc không còn trong chu kỳ này | chu kỳ kế | mới |
| `Unavailable` liên tiếp ≥ 5 | cổng đang hỏng | cursor đã tiến | ngắt chu kỳ sớm; không tiêu ngân sách vào cổng đang lỗi | chu kỳ kế sau nghỉ dài (5 phút) | không đổi |
| `Failed` (cổng lỗi khác hoặc không có đáp án) | Không ghi gì | cursor đã tiến | như `Unavailable` nhưng tối đa 2 lần retry-trước | như trên | không đổi |
| `NoGateway` (không có đúng một cổng cho provider) | Không gọi, không ghi | cursor đã tiến | **không retry trong lượt** (retry không giúp); log một lần cho mỗi provider; lượt kế hỏi lại (rẻ, không gọi mạng) | lượt kế | không đổi |
| `Processed` có mục `RetryLater` (bước Capture, Triage hoặc Settle) | Bước đó không ghi; các bước trước giữ nguyên; tiền có thể đã vào bằng chứng | cursor đã tiến | candidate vào retry-trước (ưu tiên cao hơn `Unavailable`) | sau 10 s, 1 phút, 5 phút; lượt lặp lại **hỏi cổng một lần nữa** rồi đi lại qua các bước idempotent | không đổi |
| `AttemptMissing`, `IdentityChanged`, `StatusNotCandidate`, `NotYetExpired`, `WindowEnded` | Lookup chặn, không gọi cổng | cursor đã tiến | **không retry**: attempt đã đổi hoặc ra khỏi cửa sổ | không | không đổi |
| `Processed` với khoản đã chốt, đang chờ, hoặc `OutsideWindow`/`AttemptTerminal` | Kết quả bền vững của Tx D | cursor đã tiến | không retry riêng; attempt còn ở trạng thái candidate thì lượt kế hỏi lại và replay không ghi trùng | lượt kế | không đổi |

**Quay lại candidate cần retry khi cursor đã tiến, không quét mãi các trang đầu, không bỏ đói phần còn lại.**
1. Mỗi chu kỳ bắt đầu bằng **danh sách retry-trước** (RAM, gồm `attemptId`, `ExpiresAtUtc`, số lần, giờ thử kế) và một **pha retry có deadline riêng 24 s** (20% của ngân sách mềm 120 s, đồng hồ đơn điệu, gồm đọc lại, lookup và xử lý kết quả), tối đa 20 mục đến hạn như giới hạn số lượng bổ sung. Mỗi mục đi qua `FindAsync` rồi `ReconcileAsync` (lookup tự kiểm lại trạng thái và cửa sổ nên mục đã xong hoặc hết cửa sổ tự rơi). Trước mỗi mục kiểm thời gian còn lại của pha và của chu kỳ; chạm deadline thì ngừng bắt đầu mục mới và hủy mục đang chạy bằng token của pha (hủy hợp tác, xem §5); dừng host và deadline toàn chu kỳ chi phối cả hai pha. Mục hết cửa sổ (`ExpiresAtUtc + 168h`) hoặc hết số lần thì bỏ khỏi danh sách; mục chưa bắt đầu khi hết deadline giữ nguyên và không tăng số lần thử. Giới hạn 20 mục không thay được deadline: 20 lookup × 5 s = 100 s chỉ chờ gateway.
2. Sau pha retry (xong hoặc chạm deadline), phần ngân sách còn lại **tiếp tục lượt quét từ cursor đang giữ**, không quay về trang đầu mỗi chu kỳ. Nhờ đó nhóm cũ ở đầu không chiếm hết ngân sách và nhóm mới ở sau không bị bỏ đói; thứ tự cũ nhất trước còn có lợi vì candidate gần cuối cửa sổ được xét trước trong mỗi lượt.
3. Retry-trước chỉ là tối ưu độ trễ; **độ đúng không dựa vào nó**: nếu danh sách mất (khởi động lại), lượt quét kế vẫn gặp lại candidate vì attempt chưa chốt vẫn thuộc tập candidate, và Tx D replay idempotent tiếp nối phần dở.

**Ảnh hưởng của việc chỉ giữ cursor trong RAM.** Khởi động lại làm lượt quét đang dở bắt đầu lại từ candidate cũ nhất với `asOf` mới: các candidate đã hỏi được hỏi lại (an toàn: không ghi trùng, `FirstObservedAtUtc` không dịch, nhưng tốn cuộc gọi cổng), và danh sách retry-trước mất. Nếu thời gian giữa hai lần khởi động ngắn hơn thời gian một lượt quét (§5) thì phần cuối tập có thể liên tục không được đọc; điều kiện này thuộc gate ở §5. Giữ cursor bền vững cần lưu trữ mới (schema hoặc kho khác) nên **ngoài quyền của lát này**; cần OC quyết định nếu lượt quét đầy dài hơn khoảng thời gian giữa hai lần triển khai. Mỗi lần dừng/chạy lại không làm sai tiền: mọi bước ghi tiền đi qua các khóa và idempotency hiện có.

## 7. Giới hạn, `NOT RUN` và quyết định còn mở cho OC

**Đã đo / chưa đo.**

| Hạng mục | Trạng thái |
|---|---|
| A100k, A1M, B1M3k, B1M30k: lượt quét hoàn chỉnh (limit 50 và 100), kế hoạch 4 trang, đối chứng 2 index | Đã chạy |
| B1M150k: hai lượt baseline limit 50 (474.694 và 474.992 ms), kế hoạch 4 trang song song | Đã chạy |
| B1M150k: limit 100, đối chứng một tiến trình, index partial và full | `NOT RUN` (dừng theo chỉ thị của OC) |
| A2M (2 triệu hàng) | `NOT RUN` |
| Cả lượt quét với kế hoạch song song; lượt quét dưới tải đồng thời; chi phí ghi và phình index; `CREATE INDEX CONCURRENTLY` | `NOT RUN` |
| PostgreSQL 18.3 (CI; RDS theo ghi chú nội bộ ngày 2026-10-14 là 18.3, chưa xác minh trong phiên này) | `NOT RUN`: chỉ có binary 17.10 cô lập |
| I/O đĩa thật (dữ liệu trên tmpfs) và độ trễ mạng | `NOT RUN` |
| Độ trễ cổng thật | `NOT RUN`, giả định G1 |

**Giới hạn của số đo.** Một máy, một cấu hình, một lượt đo cho mỗi ô (hai hoặc ba lượt cho các bộ nhỏ), dữ liệu tổng hợp (hàng xác định, một Property, phân bố trạng thái tự chọn); không có tải đồng thời nên không có tranh chấp bộ nhớ đệm hay khóa. Không dùng suy diễn từ các ô chưa chạy. Đây là bằng chứng cho lát đọc, không phải SLA.

**Quyết định cho OC.**
1. **Index:** có thêm index (đề xuất partial `("ExpiresAtUtc","Id") WHERE Status IN (năm trạng thái)`) bằng migration ở lát sau không, kèm đo đồng thời, chi phí ghi, PG 18.3 và quy trình tạo `CONCURRENTLY`. Lát này chỉ chứng minh lợi ích ở đường đọc.
2. **Mục tiêu độ trễ phát hiện** (G4: 30 phút p95?) và số liệu quy mô thật; hai thứ này quyết định ngân sách §5.
3. **Giảm số lần hỏi lại candidate chưa trả tiền:** (a) chấp nhận quét đầy, đủ khi candidate ≲ 2–3 nghìn; (b) hỏi theo dải tuổi (ví dụ mỗi lượt chỉ các candidate mới hết hạn, ít lượt hơn cho candidate cũ), cần tham số mới của reader, không cần schema; (c) lưu thời điểm hỏi hoặc lần kế (cần schema). Trong mọi phương án, candidate gần cuối cửa sổ vẫn phải được hỏi ít nhất một lần trước `ExpiresAtUtc + 168h`.
4. **Một instance:** scheduler không có lease; hai instance cùng chạy sẽ hỏi trùng cổng (tiền vẫn an toàn nhờ khóa và idempotency). Đề xuất yêu cầu một instance hoặc khóa advisory ở cấp scheduler trước khi bật.
5. **Điều kiện đi hết tập** (§5): chốt mục tiêu độ trễ và ngưỡng độ dài lượt quét; chọn giữa ngân sách lớn hơn, dải tuổi/hai làn và **cursor bền vững** (§6) khi lượt dài hơn khoảng giữa hai lần triển khai; chọn có cho làm mới `asOf` mà giữ cursor hay không.
6. **Hợp đồng bỏ qua candidate gây lỗi** (§6): ai được bỏ, trong bao lâu, theo dõi khoản tiền chưa đối soát thế nào; cho tới khi có, scheduler dừng chu kỳ và báo thay vì bỏ qua.
7. **Candidate đã `OutsideWindow`/`AttemptTerminal`** vẫn được hỏi lại mỗi lượt đến hết cửa sổ (hệ quả #232); có thể loại khỏi tập khi đã biết kết quả, cần OC quyết định vì đụng tới hành vi đối với khoản thu thứ hai.

Gate #229 còn nguyên: **chưa nối scheduler** cho đến khi OC chốt các quyết định trên và ra MEP riêng. Hậu kiểm `Confirmed`, xử lý giao dịch dở, adapter thật và UI (PR17), hoàn tiền và đối soát Staff (PR18) vẫn là các lát riêng.
