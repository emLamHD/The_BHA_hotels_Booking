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
| **A3** | Đề xuất: page size 50 (100 nếu chưa có index), tối đa 100 candidate và ngân sách mềm 120 s mỗi chu kỳ, nghỉ 60 s sau mỗi chu kỳ, timeout mỗi lookup 5 s. Chi phí reader đã đo; thời gian gateway và số liệu quy mô **là giả định** (§5). Thời gian gateway, không phải reader, quyết định độ dài một lượt quét. | Reader: đo. Gateway/commit: giả định ghi rõ. |
| **A4** | Bảng cursor/retry ở §6: giữ tiến độ bằng cursor trong RAM và cùng `asOfUtc`; lỗi hoặc hủy không có kết quả trang thì chạy lại từ cursor đầu vào bằng scope mới; candidate cần retry quay lại qua danh sách retry-trước trong RAM, sau đó qua lượt quét kế tiếp. | Đề xuất thiết kế, dựa trên mã đã đọc. |

**Quyết định cần OC (§7):** có dùng index và khi nào; mục tiêu độ trễ phát hiện; cách tránh hỏi lại mãi các candidate chưa trả tiền; yêu cầu một instance (hoặc khóa) cho scheduler.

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

```sql
TRUNCATE "PaymentAttempts" CASCADE; SET session_replication_role = replica;
INSERT INTO "PaymentAttempts" (<24 cột>)
SELECT md5('att'||i)::uuid, '10000000-0000-0000-0000-000000000001', md5('hold'||i)::uuid,
       CASE WHEN st='Confirmed' THEN md5('res'||i)::uuid END, md5('cust'||(i%5000))::uuid, NULL,
       md5('s1'||i)||md5('s2'||i), md5('k1'||i)||md5('k2'||i), md5('f1'||i)||md5('f2'||i),
       'Full','VND', 2000000+(i%100)*10000, 2000000+(i%100)*10000, 1,
       'synthetic','ref_'||i, CASE WHEN st<>'Initiated' THEN 'sess_'||i END, st, NULL, NULL,
       ex, ex - interval '15 minutes', ex - interval '14 minutes', 0
FROM (SELECT i, <ex>, <st> FROM (SELECT i, (('x'||substr(md5('u'||i),1,8))::bit(32)::bigint)/4294967296.0 AS u
                                  FROM generate_series(1, :n) i) g) q;
-- Kịch bản A (gần #232): ex = date_trunc('hour', asOf - u*730 days); st theo i%100:
--   70 Confirmed, 10 Expired, 5 Cancelled, 5 Failed, 5 AwaitingPayment, 3 NeedsReview, 2 Initiated
-- Kịch bản B (tập trung): với i <= :w, ex = asOf - floor(u*604799)*1s (trong cửa sổ 168h), st theo i%100:
--   25 Confirmed, 5 NeedsReview, 25 Initiated, 25 AwaitingPayment, 10 Expired, 5 Cancelled, 5 Failed
--   (70% candidate); với i > :w, ex = date_trunc('hour', asOf - 169h - u*730 days) và st như kịch bản A.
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

```sql
DO $do$ DECLARE as_of timestamptz := timestamptz '2026-12-16 09:00:00+00'; lim int := 50;
  cur_at timestamptz; cur_id uuid; r record; cnt int; pages int := 0; t0 timestamptz; last_at timestamptz; last_id uuid;
BEGIN LOOP
  t0 := clock_timestamp(); cnt := 0;
  IF cur_at IS NULL THEN FOR r IN EXECUTE $q$<SQL trang đầu>$q$ USING as_of, as_of - interval '168 hours', lim LOOP
      cnt := cnt+1; last_at := r."ExpiresAtUtc"; last_id := r."Id"; END LOOP;
  ELSE FOR r IN EXECUTE $q$<SQL trang cursor>$q$ USING as_of, as_of - interval '168 hours', cur_at, cur_id, lim LOOP
      cnt := cnt+1; last_at := r."ExpiresAtUtc"; last_id := r."Id"; END LOOP; END IF;
  pages := pages+1; INSERT INTO pagetimes VALUES (pages, extract(epoch FROM clock_timestamp()-t0)*1000, cnt);
  EXIT WHEN cnt < lim; cur_at := last_at; cur_id := last_id;
END LOOP; END $do$;   -- pagetimes: bảng TEMP (page int, ms numeric, n int)
```

**Kế hoạch từng trang:** `EXPLAIN (ANALYZE, BUFFERS)` trên câu lệnh thật (hằng số thay tham số) cho trang 1, trang 2 (cursor = hàng cuối trang 1), trang giữa và trang cuối; cursor lấy bằng `SELECT … OFFSET k LIMIT 1 \gset`. Câu lệnh đo bằng psql có kế hoạch song song (2 worker); lần chạy thêm với `SET max_parallel_workers_per_gather = 0` cho đối chiếu một tiến trình. **Lượt đầu** là lượt đầu sau khi khởi động lại PostgreSQL (shared_buffers nguội; không xóa được cache hệ điều hành vì không có quyền root), **lượt lặp** là các lượt sau trên cùng dữ liệu.

**Index thử** (chỉ trong `thebha_plan`, xóa sau mỗi bộ; không có trong repo):

```sql
CREATE INDEX "IX_PaymentAttempts_ExpiresAtUtc_Id" ON "PaymentAttempts" ("ExpiresAtUtc","Id");           -- full
CREATE INDEX "IX_PaymentAttempts_Candidates" ON "PaymentAttempts" ("ExpiresAtUtc","Id")                  -- partial
  WHERE "Status" IN ('Initiated','AwaitingPayment','Expired','Cancelled','Failed');
ANALYZE "PaymentAttempts";
```

**Chi phí xử lý một candidate** (không phải reader): chạy `PaymentReconciliationOverdueTests` với `log_min_duration_statement = 0` và cộng thời gian câu lệnh theo giao dịch (DB test rỗng, loopback).

Raw output, script đo và log nằm trong scratchpad của phiên (không đưa vào repo): các file `raw/*.out`, `raw/suite.log`, `gen.sql`, `measure.py`, `suite.sh`. Số trong tài liệu được đối chiếu với `raw/suite.log` và các file `*.plan50.out`.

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
| Ngân sách thời gian chu kỳ | **mềm 120 s**; dừng cứng (hủy) ở 180 s | Giả định G1, G4. Bắt đầu trang mới chỉ khi `đã qua + limit × (thời gian trung bình mỗi candidate gần nhất) <` ngân sách; dùng `limit` = số candidate còn được phép để trang cuối không vượt ngân sách. |
| Timeout mỗi lookup | **5 s** (≤ `PaymentInboxRecovery.MaxLookupTimeout`) | Tiền lệ inbox worker 10 s; 5 s là giả định G1 (≈5 × p95). Trường hợp xấu nhất của 100 candidate đều timeout: 500 s → cần ngắt chu kỳ sớm khi `Unavailable` liên tiếp (§6). |
| Nghỉ giữa các chu kỳ | **60 s sau khi chu kỳ kết thúc**, tính cả chu kỳ rỗng | Tiền lệ inbox: nghỉ trước mọi lượt (30 s). Không chạy chồng lượt. |
| Tuổi tối đa của một lượt quét | **6 giờ**, quá thì bỏ cursor, lấy `asOf` mới | Giữ `asOf` không lệch xa; ≪168h. |

**Ước lượng độ dài một lượt quét đầy (số học từ giả định G1, nghỉ 60 s, 100 candidate/chu kỳ ≈ 91 s/chu kỳ — không phải số đo):**

| Candidate trong cửa sổ | Chu kỳ | Một lượt quét đầy |
|---|---|---|
| 259 | 3 | ≈ 4,6 phút |
| 2.608 | 27 | ≈ 41 phút |
| 21.000 | 210 | ≈ 5,3 giờ |
| 105.000 | 1.050 | ≈ 26,5 giờ (vượt 24 giờ) |

Thời gian gateway, không phải reader, quyết định độ dài lượt quét; vì candidate chưa trả tiền không biến mất khỏi tập (G3), mỗi lượt quét hỏi lại **tất cả**. Với ≳ 20.000 candidate ngân sách trên không đạt mục tiêu G4 nếu không giảm số lần hỏi lại (§7 mục 3).

**Phối hợp ngân sách với cancellation.** (1) Page runner kiểm `ThrowIfCancellationRequested` trước mỗi candidate và trước khi trả trang, nên hạt hủy là **một candidate**: tối đa ≈ timeout lookup + commit của candidate đang chạy. (2) Hủy giữa trang làm mất cursor của trang (không có kết quả trang), nên ngân sách nên được kiểm **giữa các trang** (quy tắc `limit` ở bảng trên); hủy cứng chỉ là lưới an toàn. (3) Tín hiệu của ngân sách phải tách khỏi tín hiệu dừng host: hết ngân sách là kết thúc bình thường của chu kỳ, dừng host là hủy thật. (4) Thời gian DB (đọc trang, commit) nằm trong `CancellationToken` của EF/Npgsql; thời gian cổng nằm trong timeout lookup. (5) **Giới hạn:** timeout và hủy của lookup chỉ có hiệu lực nếu adapter **tôn trọng** token (`PaymentGatewayReferenceLookup` chờ adapter trả về; một câu trả lời đến sau giới hạn không được tin). Adapter bỏ qua token làm chu kỳ vượt ngân sách và không thể ngắt từ phía scheduler mà không bỏ rơi tác vụ đang chạy. Đây phải là điều kiện nghiệm thu của adapter ở PR17.

## 6. A4: bảng quyết định cursor và retry

Quy ước: `asOf` của một lượt quét giữ nguyên đến hết lượt (hoặc tuổi tối đa); cursor chỉ nằm trong RAM. "Scope mới" nghĩa là tạo lại scope DI (DbContext) cho lần gọi kế tiếp; không dùng lại context sau lỗi. Cursor `Next` nói **đã đọc đến đâu**, không nói tiền đã xử lý xong: một candidate `Unavailable` hay `RetryLater` vẫn nằm sau cursor.

| Tình huống | Điều gì đã xảy ra | Cursor giữ | Lần sau đọc từ | Khi nào thử lại | Scope |
|---|---|---|---|---|---|
| Trang đầy, còn ngân sách | Trả trang, `Next` ≠ null | `Next` | `Next`, cùng `asOf` | ngay trang kế | dùng lại hoặc mới (mỗi trang một scope là đủ) |
| Trang ngắn hoặc rỗng | `Next` = null | bỏ | lượt mới: cursor null, `asOf` mới | sau nghỉ 60 s | mới |
| Hết ngân sách giữa hai trang | Trả trang bình thường, scheduler không gọi trang kế | `Next` của trang vừa xong | `Next`, cùng `asOf`, chu kỳ sau (nếu lượt chưa quá tuổi tối đa) | chu kỳ kế (sau nghỉ) | mới |
| Hủy cứng của ngân sách giữa trang | Ném `OperationCanceledException`, không trang, không cursor; candidate đã xử lý trước đó giữ nguyên | cursor **đầu vào** của trang | cursor đầu vào, cùng `asOf` | chu kỳ kế | mới |
| Host dừng (shutdown) | như hủy nhưng kết thúc worker, không bắt đầu gì mới | mất (RAM) | khởi động lại: lượt mới, cursor null, `asOf` mới | khi worker chạy lại | mới |
| Lỗi DB hoặc store ném ra khỏi page runner (khóa, timeout, ngắt kết nối) | Không trang, không cursor; commit trước lỗi giữ nguyên | cursor đầu vào | cursor đầu vào, cùng `asOf` | sau nghỉ ngắn (30 s); sau **3 lần liên tiếp** cùng cursor: dừng chu kỳ, nghỉ dài, ghi log loại lỗi | mới sau mỗi lỗi |
| Lỗi lặp lại ở cùng cursor (nghi một candidate "độc") | Runner không cho biết candidate nào ném | cursor đầu vào | chạy lại cùng cursor với `limit = 1` để cô lập; candidate gây lỗi được ghi vào danh sách loại tạm và cursor dời qua khóa của nó | danh sách loại tạm hết hạn khi hết cửa sổ hoặc khi lượt mới bắt đầu | mới |
| `Unavailable` (timeout, lỗi tạm của cổng) | Không ghi gì; attempt vẫn là candidate | cursor đã tiến | candidate vào danh sách retry-trước | retry-trước: sau 30 s, 2 phút, 10 phút (tối đa 3 lần trong lượt), rồi lượt quét kế | không đổi |
| `Unavailable` liên tiếp ≥ 5 | cổng đang hỏng | cursor đã tiến | ngắt chu kỳ sớm; không tiêu ngân sách vào cổng đang lỗi | chu kỳ kế sau nghỉ dài (5 phút) | không đổi |
| `Failed` (cổng lỗi khác hoặc không có đáp án) | Không ghi gì | cursor đã tiến | như `Unavailable` nhưng tối đa 2 lần retry-trước | như trên | không đổi |
| `NoGateway` (không có đúng một cổng cho provider) | Không gọi, không ghi | cursor đã tiến | **không retry trong lượt** (retry không giúp); log một lần cho mỗi provider; lượt kế hỏi lại (rẻ, không gọi mạng) | lượt kế | không đổi |
| `Processed` có mục `RetryLater` (bước Capture, Triage hoặc Settle) | Bước đó không ghi; các bước trước giữ nguyên; tiền có thể đã vào bằng chứng | cursor đã tiến | candidate vào retry-trước (ưu tiên cao hơn `Unavailable`) | sau 10 s, 1 phút, 5 phút; lượt lặp lại **hỏi cổng một lần nữa** rồi đi lại qua các bước idempotent | không đổi |
| `AttemptMissing`, `IdentityChanged`, `StatusNotCandidate`, `NotYetExpired`, `WindowEnded` | Lookup chặn, không gọi cổng | cursor đã tiến | **không retry**: attempt đã đổi hoặc ra khỏi cửa sổ | không | không đổi |
| `Processed` với khoản đã chốt, đang chờ, hoặc `OutsideWindow`/`AttemptTerminal` | Kết quả bền vững của Tx D | cursor đã tiến | không retry riêng; attempt còn ở trạng thái candidate thì lượt kế hỏi lại và replay không ghi trùng | lượt kế | không đổi |

**Quay lại candidate cần retry khi cursor đã tiến, không quét mãi các trang đầu, không bỏ đói phần còn lại.**
1. Mỗi chu kỳ bắt đầu bằng **danh sách retry-trước** (RAM, gồm `attemptId`, `ExpiresAtUtc`, số lần, giờ thử kế): xử lý tối đa 20 mục đến hạn (≤20% ngân sách chu kỳ), mỗi mục qua `FindAsync` rồi `ReconcileAsync` (lookup tự kiểm lại trạng thái và cửa sổ nên mục đã xong hoặc hết cửa sổ tự rơi). Mục hết cửa sổ (`ExpiresAtUtc + 168h`) hoặc hết số lần thì bỏ khỏi danh sách.
2. Phần ngân sách còn lại **tiếp tục lượt quét từ cursor đang giữ**, không quay về trang đầu mỗi chu kỳ. Nhờ đó nhóm cũ ở đầu không chiếm hết ngân sách và nhóm mới ở sau không bị bỏ đói; thứ tự cũ nhất trước còn có lợi vì candidate gần cuối cửa sổ được xét trước trong mỗi lượt.
3. Retry-trước chỉ là tối ưu độ trễ; **độ đúng không dựa vào nó**: nếu danh sách mất (khởi động lại), lượt quét kế vẫn gặp lại candidate vì attempt chưa chốt vẫn thuộc tập candidate, và Tx D replay idempotent tiếp nối phần dở.

**Ảnh hưởng của việc chỉ giữ cursor trong RAM.** Khởi động lại làm lượt quét đang dở bắt đầu lại từ candidate cũ nhất với `asOf` mới: các candidate đã hỏi được hỏi lại (an toàn: không ghi trùng, `FirstObservedAtUtc` không dịch, nhưng tốn cuộc gọi cổng), và danh sách retry-trước mất. Nếu thời gian giữa hai lần khởi động ngắn hơn thời gian một lượt quét (§5) thì phần cuối tập không bao giờ được tới. Giữ cursor bền vững cần lưu trữ mới (schema hoặc kho khác) nên **ngoài quyền của lát này**; cần OC quyết định nếu lượt quét đầy dài hơn khoảng thời gian giữa hai lần triển khai. Mỗi lần dừng/chạy lại không làm sai tiền: mọi bước ghi tiền đi qua các khóa và idempotency hiện có.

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
5. **Cursor bền vững** (§6) nếu lượt quét đầy dài hơn khoảng giữa hai lần triển khai.
6. **Candidate đã `OutsideWindow`/`AttemptTerminal`** vẫn được hỏi lại mỗi lượt đến hết cửa sổ (hệ quả #232); có thể loại khỏi tập khi đã biết kết quả, cần OC quyết định vì đụng tới hành vi đối với khoản thu thứ hai.

Gate #229 còn nguyên: **chưa nối scheduler** cho đến khi OC chốt các quyết định trên và ra MEP riêng. Hậu kiểm `Confirmed`, xử lý giao dịch dở, adapter thật và UI (PR17), hoàn tiền và đối soát Staff (PR18) vẫn là các lát riêng.
