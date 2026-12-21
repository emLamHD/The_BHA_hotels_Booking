# BHA-CHECKOUT-001-S2 — Thiết kế checkout thanh toán online (toàn phần hoặc cọc 30%)

- **Trạng thái:** Proposed. Owner đã chốt D1, D2, D3, D4 và D11 trong Master Execution Prompt `BHA-CHECKOUT-001-PR14-PAYMENT-DOMAIN-SCHEMA` (§2.1); D10 do OC chốt theo ủy quyền của Owner trong prompt `BHA-CHECKOUT-001-PR15A-INTERNAL-HOLD-GUARDS` (§2.1); D5, D8 và D12 do OC chốt theo ủy quyền của Owner ngày 2026-12-07 và ghi ở ADR 0012 (§2.1); D6 còn mở theo từng kênh; D7 và phần chọn nhà cung cấp của D9 đã được Owner chốt ở **G-01 (2026-12-21, docs-only, §2.3)**: VNPAY cho Riverside (merchant entitlement còn mở), khách sạn chịu phí (D7 = (a)), cùng ưu tiên in-page và khôi phục attempt cùng trình duyệt. Tài liệu thiết kế này chưa phải ADR (các quyết định D5/D8/D12 nằm ở `docs/ADR/0012-online-payment-late-money-refund-and-online-paid-cancellation.md`). PR14 đã được kích hoạt bằng prompt đó và chia hai lát: PR14A (nền miền + port, tài liệu này) và PR14B (persistence + migration, từ merge SHA của PR14A); PR15A (guard Hold) có prompt riêng; PR15A, PR15B và PR15C (C1 = #206, C2 = #207, merge `197155ab1c1329f6758b61570f949f0630dfc4ad`, CI push 47846693024 success 7/7) đã merge; PR16–PR18 chưa và **PR16 chưa bắt đầu**. ~~PR16 chưa bắt đầu khi O4 còn mở (§4.5).~~ Điều kiện bắt đầu đã được thay bằng **ADR 0012 Amendment 1 (2026-12-08, OC theo ủy quyền của Owner)**: PR16 chỉ được phát triển và kiểm thử với cổng giả trong môi trường cô lập, pilot vẫn tắt; O4 và payment `500/500` **vẫn `OPEN`** (§4.5, §5).
- **Ngày:** 2026-12-04.
- **Work item:** `BHA-CHECKOUT-001-S2-ONLINE-PAYMENT-DESIGN` (docs-only). Baseline `f3f4bbb8deeef2faf15adc84e22893d044e93507` (`origin/develop`, #199 đã merge, CI push 47343850679 success 7/7).
- **Phạm vi:** thêm nhánh thanh toán online cho đặt phòng trực tiếp ở thí điểm The BHA Riverside, VND. **PayAtProperty được giữ nguyên.** Không có runtime, schema, SDK, credential, tài khoản merchant hay giao dịch thật nào được tạo trong lát này.
- **Quy ước đường dẫn:** `TheBha.*` là tương đối với `Back_End/src/`; `docs/…` và `Front_End/…` tính từ gốc repo.
- **Không làm ở đây:** rollout Riverside, merchant onboarding, lỗi timeout advisory lock thấy ở CI của #199, mọi thay đổi runtime (các bước riêng). Pilot vẫn tắt.

## 0. Tóm tắt

1. **Hệ thống hiện có đã gần đủ để nhận tiền online, trừ hai thứ:** (a) không có đối tượng "lần thanh toán" nối khách – cổng – đặt phòng, và (b) không có chỗ giữ tồn trong lúc khách trả tiền mà vẫn tạo ra đơn `Direct`. Sổ `FolioEntries` đã có `Payment`, `Refund`, `GatewayFee` và actor `Gateway`, hàm số dư `ReservationBalance.From`, đường thu tiền mặt phần còn lại của Manager (PR13B/D) `[CODE]`.
2. **Phát hiện chi phối thiết kế (đã xác minh từng consumer, §1.2):** các consumer phía Staff/khách gắn với sổ và email — đọc số dư, thu tiền mặt, link quản lý và yêu cầu giờ đến, hàng đợi/quyết định yêu cầu giờ đến, email xác nhận — chỉ chấp nhận `Source=Direct` (`SourceHoldId` NULL). Check-in, no-show, hủy bởi Staff, hủy bởi khách và nhắc no-show thì **có cả nhánh nguồn Hold** nên không phải lý do để chọn `Direct`. Thêm nữa, `BookingHoldConfirmationStore` không đăng sổ (không có `RoomCharge`) nên đơn nguồn Hold luôn `NotRecorded`. Vì vậy `Direct` là **đề xuất** cho đơn online, với đúng các lý do đó; đơn nguồn Hold không được đọc số dư, thu phần còn lại, mở link quản lý hay nhận email xác nhận.
3. **Đề xuất cốt lõi (§4):** một bảng `PaymentAttempts` làm gốc; tồn được giữ bằng **một `InventoryHold` Active tạo phía server** (đã được bộ đếm tồn dùng chung đếm, tự hết hạn theo thời gian, không cần job nhả tồn); khi cổng xác nhận **từ server của cổng** rằng đã thu đủ, **một transaction** hủy hold đó, dựng `Reservation.CreateDirect` từ snapshot giá đã chốt, ghi `RoomCharge` + `Payment` (actor `Gateway`) + sự kiện email + sự kiện lịch, theo đúng thứ tự khóa hiện có. Redirect của trình duyệt chỉ báo cho UI.
4. **Số tiền do server quyết định:** `Full` = tổng đơn; `Deposit30` = 30% tổng đơn sau khuyến mãi, làm tròn lên một đồng và tối đa bằng tổng phải thu (Owner đã chốt D1 và D3, §2.1). Khách không nhập số tiền; client chỉ phản hồi lại số đã thấy để xác nhận (§4.3).
5. **Chia PR14–PR18 (đề xuất, tên/phạm vi gốc chưa xác minh — §5):** nền schema + miền, API tạo lần thanh toán với cổng giả, xử lý xác nhận/hết hạn/đối soát, adapter nhà cung cấp thật + UI, hoàn tiền + tương tác hủy/no-show + báo cáo.
6. **Quyết định còn OPEN:** D6 theo từng kênh (§2.2, §2.3); D7 đã chốt (a) và D9 đã chọn VNPAY cho Riverside nhưng merchant entitlement còn mở (§2.3); D1–D4 và D11 do Owner chốt, D10 và D5/D8/D12 do OC chốt theo ủy quyền của Owner (§2.1, ADR 0012). Mục nào còn mở cũng có đề xuất, đánh đổi và PR bị chặn. Không PR nào được viết dựa trên giả định.

### Quy ước nhãn

| Nhãn | Nghĩa |
|---|---|
| `[CODE]` | Đọc trực tiếp từ mã tại baseline, có `path:line`. Chưa chạy test mới trong lát này. |
| `[DOC]` | Từ tài liệu trong repo (runbook, ADR, báo cáo), có đường dẫn. |
| `[EVIDENCE #199]` | Quan sát trực tiếp trong diễn tập cô lập #199 (`docs/reports/BHA-CHECKOUT-001-riverside-pilot-rehearsal.md`). |
| `[EXT]` | Trang tài liệu chính thức của nhà cung cấp, đã đọc trong phiên này (URL + nội dung). |
| `[OWNER DECIDED]` | Owner đã chốt (nguồn: Master Execution Prompt của lát này). |
| `[PROPOSED]` | Đề xuất của thiết kế, chờ Owner. |
| `[OPEN]` | Chưa quyết, cần Owner. |
| `[UNVERIFIED]` | Chưa kiểm chứng được trong phiên này. |
| `[NOT RUN]` | Chưa chạy; ghi rõ cần gì để chạy. |

## 1. Baseline: hệ thống hiện có (CURRENT CODE)

### 1.1 Những gì đã có và dùng lại được

| Thành phần | Thực trạng | Dẫn chứng |
|---|---|---|
| Đặt phòng trực tiếp trả tại quầy | `POST /api/v1/reservations`: một transaction, khóa idempotency → replay → công tắc → khóa RoomType + khóa tồn từng đêm → bộ định giá chung → so giá kỳ vọng → `Reservation.CreateDirect` → `RoomCharge charge:initial` → outbox `ReservationConfirmed` → sự kiện lịch. Không có `Payment`. | `TheBha.Infrastructure/Persistence/DirectReservationCreationStore.cs:37-170`; `[DOC]` `docs/runbooks/BHA-CHECKOUT-001-direct-booking-api.md` mục "One transaction, one lock order" |
| Sổ tiền append-only | `FolioEntryKind`: `RoomCharge`, `RoomChargeReversal`, `Payment`, `Refund`, `GatewayFee`. `FolioActorKind`: `System`, `Staff`, `Public`, **`Gateway`**. Khóa chống ghi trùng `PostingKey` unique theo reservation. Hoàn tiền ≤ khoản đã thu, bút toán đảo ≤ phí phòng. | `TheBha.Domain/Bookings/FolioEntry.cs:6-31`, `:92-100`; `FolioPostingStore.cs:58-93` |
| Một writer duy nhất cho sổ | `IFolioPosting.PostAsync` chạy trên transaction của người gọi (READ COMMITTED), khóa advisory `ForReservationFolio` là **lá** (lấy sau mọi khóa booking). | `TheBha.Application/Bookings/FolioPosting.cs:51-70`; `FolioPostingStore.cs:23-27`, `:41` |
| Số dư | `R = ΣRoomCharge − ΣReversal`, `C = ΣPayment − ΣRefund`, `B = R − C` (âm = thu dư, Admin hiển thị "Thu vượt"), `F = ΣGatewayFee` **tách riêng, không vào B**; đơn chưa có `RoomCharge` là `NotRecorded`. | `TheBha.Domain/Bookings/ReservationBalance.cs:14-63`; `[DOC]` `docs/runbooks/BHA-CHECKOUT-001-reservation-management.md` (PR13C) |
| Thu phần còn lại tại quầy | Manager ghi `Payment` tiền mặt, `PostingKey = staff:cash:{key}`, khóa `ForReservationTransition` rồi `ForReservationFolio`, chặn khi đơn không `Confirmed`, đã no-show, hoặc số tiền > số dư. | `StaffCashPaymentStore.cs:30-84` |
| Nguồn tồn dùng chung | Tồn trừ: hold `Active` chưa hết hạn + mọi `ReservationUnit` `Committed` (không phụ thuộc hold). Hold hết hạn **thụ động** theo `ExpiresAtUtc`, không cần job. | `TheBha.Infrastructure/Persistence/PhysicalCapacityDataLoader.cs:91-113`, `:126-147` |
| Hold | `InventoryHold.Lifetime = 15 phút` (hằng static); `Confirm` dựng đơn nguồn Hold từ **snapshot giá của hold**; `Cancel` hợp lệ cả khi đã quá hạn. Trạng thái: `Active`, `Confirmed`, `Cancelled` (không có `Expired`). | `TheBha.Domain/Bookings/InventoryHold.cs:15`, `:70`, `:157-213`, `:220-236`; `BookingHoldStatus.cs:3-8` |
| Thứ tự khóa cố định | Lớp 1 khóa idempotency/aggregate → 2 `ReservationUnit` → 3 RoomType scope → 4 tồn từng đêm → 5 khóa folio (lá). Mọi khóa là `pg_advisory_xact_lock`. | `AdvisoryLockCoordinator.cs:117-130`; `BookingAdvisoryLockKeys` trong `BookingHoldCreationStore.cs:300-372` |
| Khuyến mãi | Snapshot theo hold (`BookingPromotionApplication`, `HoldId` và `ReservationId` đều nullable) và theo đơn Direct (`AppliedPromotionSnapshot`). Giá cuối đã làm tròn về đồng. | `BookingPromotionApplication.cs:52-63`; `DirectReservationCreationStore.cs:107-135` |
| Email và lịch | Một `ReservationConfirmed` outbox event/đơn với `EventId` xác định (chống trùng); một sự kiện lịch/unit. Email chỉ nhận `reservationId`, tự đọc số tiền từ DB. | `[DOC]` direct-booking-api (mục Events); `BookingConfirmationEmail.cs:45`, `:81` |
| Customer_Web | Hộp thoại chọn cách thanh toán đã có nút **"Thanh toán hoặc đặt cọc" hiển thị nhưng `aria-disabled`**; biên nhận `/paydone` hiển thị tổng, đã thu, còn phải thu. | `[DOC]` `docs/runbooks/BHA-CHECKOUT-001-customer-pay-at-property.md` ("What the guest sees") |
| Rate limit | `POST /api/v1/reservations`: 10 request/60 giây/địa chỉ kết nối; request bị từ chối cũng tính vào cửa sổ; 429 không ghi gì. | `[EVIDENCE #199]` D6; `[DOC]` direct-booking-api |
| Hold vẫn confirm được khi tắt nhận đơn mới | Với `Booking:AcceptingNewReservations=false`: Hold mới và Direct mới 503; Hold đã `Active` vẫn confirm `201`, replay `200`. | `[EVIDENCE #199]` S4 |

### 1.2 Consumer theo nguồn đơn `[CODE]` (đã đọc từng điểm chọn nguồn tại baseline)

**Nhóm A — có cả nhánh `Hold` và nhánh `Direct`.** Mỗi nơi chọn khóa theo nguồn: `Source=Hold` + `SourceHoldId` → `ForHoldTransition(holdId)`; `Source=Direct` + `SourceHoldId=null` → `ForReservationTransition(reservationId)`; tổ hợp khác ném lỗi dữ liệu hỏng. Các chức năng này **chạy được với đơn nguồn Hold**, nên không là lý do để chọn `Direct`.

| Chức năng | Nhánh Hold / nhánh Direct |
|---|---|
| Check-in | `ReservationCheckInStore.cs:46` / `:47` |
| No-show | `ReservationNoShowStore.cs:47` / `:48` |
| Hủy bởi Staff | `ReservationStaffCancellationStore.cs:48` / `:49` |
| Hủy bởi khách | `ReservationCancellationStore.cs:52` / `:53` |
| Quét nhắc no-show | `Notifications/NoShowReminderScan.cs:136` / `:137` |

**Nhóm B — chỉ chấp nhận `Direct` (bộ lọc, không có nhánh Hold).**

| Chức năng | File:dòng | Điều kiện đọc được |
|---|---|---|
| Thu tiền mặt | `StaffCashPaymentStore.cs:24`, `:40` | `Source=Direct`, `SourceHoldId` NULL, VND |
| Đọc số dư (Staff) | `StaffFolioBalanceQuery.cs:25` | `Source=Direct`, VND |
| Cấp link quản lý | `ReservationManagementStores.cs:37` | `Source=Direct` **và `CustomerAccountId` NULL** (đơn của khách vãng lai) |
| Chủ sở hữu / truy cập trang quản lý của khách | `ReservationManagementStores.cs:493`, `:507` | `Source=Direct` |
| Hàng đợi yêu cầu giờ đến (Staff) | `StaffArrivalRequestQuery.cs:28` | `Source=Direct`, `Confirmed`, chưa check-in |
| Quyết định yêu cầu giờ đến (Staff) | `StaffArrivalRequestDecisionStore.cs:37` | `Source=Direct`, `SourceHoldId` NULL |
| Email xác nhận | `Notifications/BookingConfirmationEmail.cs:49` | từ chối `reservation-not-direct` |

**Mã không đăng `RoomCharge` cho đơn nguồn Hold `[CODE]`:** tìm trong `Back_End/src` (trừ Domain), `FolioEntryKind.RoomCharge` chỉ được ghi ở `DirectReservationCreationStore.cs:152`, và các điểm gọi `IFolioPosting.PostAsync` chỉ là `DirectReservationCreationStore.cs:150` và `StaffCashPaymentStore.cs:76`; `BookingHoldConfirmationStore.cs` không có tham chiếu `Folio`. Vì vậy theo mã, đơn nguồn Hold ở trạng thái `NotRecorded`. Chưa kiểm một migration backfill dữ liệu cũ (`[UNVERIFIED]`).

**Hệ quả thiết kế `[PROPOSED]`:** đơn online nên được tạo là `Direct`, vì cần đúng các khả năng nhóm B (số dư và thu phần còn lại qua sổ, link quản lý, yêu cầu giờ đến, email xác nhận). Không thêm giá trị `Source` mới: phải sửa `CK_Reservations_Source` và rà mọi bộ chọn nguồn của cả hai nhóm. Quan hệ "đơn này đến từ lần thanh toán nào" nằm ở bảng `PaymentAttempts`, không nằm trên `Reservation`.

### 1.3 Các điều hiện KHÔNG có `[CODE]`

- Không có bảng/entity cho lần thanh toán, giao dịch cổng, sự kiện cổng; không có port cổng thanh toán; không có SDK/package cổng trong `Back_End` (`grep -i` các tên `PaymentAttempt|IPaymentGateway|PaymentTransaction|Stripe|PayOS|VnPay` trong `Back_End/src` không có kết quả; `TheBhaDbContext` không có `DbSet` nào về payment/gateway).
- Hủy đơn (khách, Staff) và no-show **không chạm sổ**: không đảo phí phòng, không hoàn tiền. `[EVIDENCE #199]` C5, N1: số `RoomCharge` giữ nguyên sau hủy/no-show. Với đơn đã thu tiền online, đây là khoảng trống chính sách (D8).
- Chưa có chính sách phí cổng, phụ phí, hoàn tiền, hay cọc ở bất kỳ tầng nào.
- Roadmap checkout gốc (nơi đặt tên PR14–PR18 chính thức): **không có trong repo**. Tìm `PR14`…`PR18` trong `docs/` chỉ trả các worklog của PR đã làm và dự án khác (newsletter badge). `[UNVERIFIED]`: tên/phạm vi chính thức của PR14–PR18; các lát ở §5 là **đề xuất**.

### 1.4 Giới hạn của bằng chứng từ diễn tập #199

Diễn tập chỉ chạy PayAtProperty trên stack cô lập, dữ liệu tổng hợp, mail sink thay provider. **Không có cổng thanh toán, không có tiền online, không có thẻ/QR** được thử. Các ca X1–X13 của #199 là NOT RUN (đặc biệt: rate limit sau proxy thật, provider/hộp thư thật, mất tab khi ghi tiền mặt, tắt riêng từng cổng). Thiết kế dưới đây vì vậy dựa trên mã và runbook; mọi hành vi mới là `[PROPOSED]` và phải chứng minh ở PR tương ứng (§7).

## 2. Nhật ký quyết định

### 2.1 Đã quyết `[OWNER DECIDED]` (nguồn: Master Execution Prompt `BHA-CHECKOUT-001-S2-ONLINE-PAYMENT-DESIGN` cho O1–O4; `BHA-CHECKOUT-001-PR14-PAYMENT-DOMAIN-SCHEMA` cho D1–D4 và D11; chỉ thị OC ngày 2026-12-07 theo ủy quyền của Owner cho D5, D8, D12, ghi ở ADR 0012)

| # | Quyết định |
|---|---|
| O1 | Giữ PayAtProperty. Nhánh online là lựa chọn thêm. |
| O2 | Nhánh online hỗ trợ **trả toàn phần** hoặc **cọc cố định 30%**. |
| O3 | **Server quyết định số tiền**; khách không nhập số tiền. |
| O4 | Pilot vẫn tắt; rollout Riverside, merchant onboarding và sửa lỗi advisory lock của #199 thuộc các bước riêng. |
| D1 | Cọc 30% **tổng đơn sau khuyến mãi** (phương án (a)). |
| D2 | Giữ **snapshot giá đã xác nhận** trong thời hạn attempt (phương án (a)). Snapshot nằm ở hold H1, không nhân bản sang attempt; attempt chỉ đóng băng `TotalAmount`, `PayableAmount`, `RulesVersion`. |
| D3 | Làm tròn khoản cọc **lên một đồng, tối đa bằng tổng phải thu** (phương án (i)). Cài ở PR14 trong `PaymentAmountRules`, `RulesVersion = 1`. |
| D4 | Giữ thời hạn Hold hiện có **15 phút** (`InventoryHold.Lifetime`). **Không thêm setting TTL**; `ExpiresAtUtc` của attempt bằng hạn của hold. |
| D10 | **OC DECIDED theo ủy quyền của Owner** (PR15A): khách vãng lai sở hữu attempt bằng **token do client sinh như Direct** (32 byte ngẫu nhiên, base64url không padding, header riêng của route attempt), server chỉ lưu SHA-256; không có token do server cấp. Người dùng đăng nhập sở hữu bằng `CustomerAccountId`. Sau khi chốt, link quản lý gửi qua email (PR06/07). Không có "quên mật khẩu": mất cả key và token trước khi chốt thì không đọc lại được attempt (hold tự hết sau 15 phút). Chi tiết cửa sổ đọc/replay của khách và quota thuộc PR15B. |
| D11 | **H1**: hold Active phía server, **không cho route Hold công khai sử dụng**; khi chốt tiền và phòng, chuyển cam kết tồn sang `Direct` trong một transaction. Cơ chế chặn route (§4.1) và Tx D là việc của PR15/PR16, vẫn `[PROPOSED]` ở mức chi tiết. |
| D5 | **OC DECIDED theo ủy quyền của Owner (2026-12-07), ADR 0012.** Tiền đến sau hạn Hold: **chốt nếu còn phòng**. Chỉ áp khoản thu đã xác minh server-to-server, đối chiếu reference, số tiền và tiền tệ với attempt, và xác minh merchant đúng cho giao dịch (vị trí dữ liệu merchant thuộc thiết kế PR16); Hold hết hạn thì kiểm lại khả năng bán dưới khóa Tx D, dùng snapshot cũ, chốt chỉ khi kỳ lưu trú còn đủ điều kiện; **hết phòng** → `UnderReview(NoStockLate)` và attempt `NeedsReview`; kỳ lưu trú không còn đủ điều kiện vì lý do khác → **không tự động chốt**, cách phân loại để MEP PR16 chốt. **Manager đúng Property** chỉ duyệt chốt lại `NoStockLate` khi còn đủ điều kiện, kiểm lại tồn dưới cùng khóa và `RefundReservedTotal = 0`. **Cửa sổ tra cứu chủ động: 7 × 24 giờ từ `ExpiresAtUtc`, UTC** (mốc cuối = `ExpiresAtUtc` + 168 giờ); attempt `Expired` có khoản thu hợp lệ **phát hiện lần đầu tại hoặc sau mốc cuối** → `UnderReview(OutsideWindow)` để xử lý hoàn, **bất kể kênh (webhook, tra cứu cổng, báo cáo đối soát, đối soát thủ công) và kể cả khi vẫn còn phòng**; không dựng đơn, không `Payment` trên sổ. Mốc phân loại là thời điểm phát hiện lần đầu, không phải lúc webhook được gửi lại (cách ghi nhận mốc do MEP PR16 quy định); gửi lại cùng giao dịch không phân loại lại và không tạo bản ghi thứ hai. Trước mốc, chỉ chốt nếu đủ điều kiện D5 và kiểm lại tồn dưới khóa. Attempt `Cancelled`/`Failed` → `UnderReview(AttemptTerminal)`, kể cả ngoài cửa sổ. Webhook vẫn được tiếp nhận, khoản thu vẫn được xác minh và ghi nhận ngoài cửa sổ. 7 ngày là tham số nghiệp vụ của The BHA; khả năng truy vấn/đối soát của cổng thật phải xác nhận khi chọn provider (D9). |
| D8 | **OC DECIDED theo ủy quyền của Owner (2026-12-07), ADR 0012.** **Manager đúng Property** khởi tạo yêu cầu hoàn. Hủy hợp lệ trước cutoff đã snapshot và thuộc điều khoản hủy miễn phí → hoàn toàn bộ số thực thu online còn có thể hoàn (cọc hoặc toàn phần). Tại/sau cutoff hoặc no-show → áp điều khoản cơ sở đã công bố cho đơn đó; thiếu căn cứ thì xử lý thủ công, ghi lý do, không tự suy ra mức phạt hay giữ tiền. **PR16 chỉ ghi nhận nhu cầu xử lý; PR18 thực hiện quy trình hoàn riêng**, liên kết charge gốc, ưu tiên phương thức ban đầu khi cổng hỗ trợ, chỉ ghi hoàn thành khi có xác nhận. |
| D12 | **OC DECIDED theo ủy quyền của Owner (2026-12-07), ADR 0012.** **Khách liên hệ cơ sở, Manager đúng Property xử lý.** Đơn đã thu online: `canSelfCancel=false` và chặn cả endpoint self-cancel (đổi hợp đồng ở PR16). Hủy/no-show giữ điều kiện chuyển trạng thái hiện có và lưu lý do; transaction chỉ ghi nhận trạng thái và nhu cầu xử lý hoàn, **không** gọi cổng, tạo giao dịch hoàn hay ghi bút toán hoàn. |

Ví dụ trong S1 §2.6 (30%, VietQR, thẻ, thời hạn) chỉ là định hướng `[DOC]`, không được tính là quyết định của Owner; O2 hiện nay mới là quyết định.

### 2.2 Còn mở `[OPEN]` — đề xuất, đánh đổi, người chốt, PR bị chặn

Người chốt: **Owner** (business scope và technical recommendation cấp dự án, `docs/governance/RULES.md` §2.1). "Chặn" nghĩa là PR đó không được bắt đầu/nghiệm thu khi quyết định chưa chốt. D1–D4, D5, D8, D10, D11 và D12 đã chuyển lên §2.1; D6 còn mở theo từng kênh; D7 và phần chọn nhà cung cấp của D9 đã được Owner chốt ở G-01 (§2.3), các hàng D7 và D9 giữ lại để truy vết. Đề xuất ban đầu của D5, D8 và D12 nằm trong lịch sử Git.

| ID | Vấn đề | Phương án | Đề xuất và lý do | Đánh đổi chính | Chặn |
|---|---|---|---|---|---|
| D6 | Kênh thanh toán | QR chuyển khoản, thẻ, cả hai, tùy nhà cung cấp | ~~Để **trang thanh toán hosted** của nhà cung cấp hiển thị kênh; Customer_Web không tự chọn kênh ở bản đầu~~ (đề xuất ban đầu; không còn là mặc định, xem §2.3) | phụ thuộc kênh nhà cung cấp bật cho merchant (`[UNVERIFIED]`); tỷ lệ chuyển đổi chưa đo | PR17 |
| D7 | Phí/phụ phí cổng | (a) cơ sở chịu (không phụ phí); (b) cộng phụ phí cho khách | **(a)** `[OWNER]` chốt ở G-01 (§2.3): không cần loại bút toán phụ phí mới; ghi `GatewayFee` chỉ để đối soát | (b) cần loại bút toán mới trong sổ, văn bản hiển thị và rà soát pháp lý (`[UNVERIFIED]`) | PR18 (ghi phí); (b) bị loại ở G-01, không còn UI phụ phí |
| D9 | Nhà cung cấp và hợp đồng merchant | ~~chưa chọn~~ VNPAY cho track Riverside (`[OWNER]`, G-01, §2.3); hợp đồng và entitlement merchant còn `[OPEN]` | ~~Không mặc định.~~ PR14–PR16 dùng cổng giả sau một port; adapter thật chỉ viết khi có quyết định | cổng giả không chứng minh hành vi thật (§7) | PR17 (adapter, sandbox/contract test); **PR17 BLOCKED nếu nhà cung cấp không có đường đối soát ngoài cửa sổ (truy vấn theo tham chiếu hoặc báo cáo, §4.6 mục 7)** |

### 2.3 G-01 (2026-12-21, docs-only): hợp đồng thanh toán Riverside, khôi phục attempt và kênh

**Nguồn và quyền.** Work item `BHA-CHECKOUT-001-ROADMAP-G-01-PAYMENT-CONTRACT`, baseline `bf698ccd394ef483283cc56e8763132048be0e8a`. Mục này **không** đổi mã, API, schema, quyền hay cấu hình; không gọi nhà cung cấp, không chạy sandbox, không mở callback (Owner chưa có tài khoản sandbox). Backend deploy, Pilot và worker triển khai vẫn OFF. Nhãn: `[OWNER]` = `[OWNER DECIDED]` ở §0; `OPEN` = `[OPEN]`. Bằng chứng ngoài repo được dẫn theo mã: `A-UAT` (báo cáo A-UAT local, **0 `PaymentAttempts`**: không chứng minh gì về attempt) và `G01G02` (ma trận khả năng thanh toán trong trang, 2026-12-21; chỉ là ghi chú đọc tài liệu công khai, không phải kết quả chạy).

**Đánh số `[OWNER]` (2026-12-21, trích Roadmap v2 do Owner gửi; đây là bảng chuẩn, ADR 0012 Amendment 3 tham chiếu về đây).** Repo đang chạy ba hệ đánh số cùng lúc: roadmap v2, thiết kế S2 (§5) và các nhãn đã merge. Mọi lát **mới** dùng số PR của roadmap v2 kèm tiền tố `R`, ví dụ `R15-03`; work item đặt tên `BHA-CHECKOUT-001-ROADMAP-PR15-03-<SLUG>` (như #271 đến #274). Nhãn đã merge giữ nguyên nghĩa của chúng; tên ngắn như 15A, 16A, 17A không dùng cho lát mới vì trùng nhãn cũ mang nghĩa khác (PR16A đã merge là xác thực thông báo từ cổng, PR17A* là adapter VNPAY, PR12C là intake yêu cầu khách ở #187).

| Roadmap v2 | Thiết kế S2 (§5) | Nhãn đã merge | Lát mới |
|---|---|---|---|
| PR12 · Yêu cầu của khách | không có | PR12A đến PR12H (#187, #189, #190 ...) | R12-01 ... R12-05 |
| PR14 · Phiên thanh toán (backend) | PR14 + PR15 | PR14A/B, PR15A, PR15B1/B2, PR15C1/C2 (#206, #207) | đã xong |
| PR15 · Tích hợp cổng (roadmap ghi payOS; nhà cung cấp là VNPAY sau G-01) | PR16 + PR17 | PR16A đến PR16M, đối soát #227 đến #246, PR17A1 đến PR17A9-6 (#247 đến #270) | R15-01 ... R15-08 |
| PR16 · Checkout online (Customer Web) | PR17 (phần UI) | không có | R16-01 ... R16-03 |
| PR17 · Ngoại lệ và hoàn tiền | PR18 | ROADMAP-PR17-* (#271 đến #274) | R17-01 ... R17-10 |
| PR18 · Thẻ quốc tế một lần | không có | không có | R18-01 |
| Quyết định, pipeline, bằng chứng | không có | không có | G-01 ... G-04, P-01, P-02, A-EVID, B-EVID, C-EVID |

Theo kế hoạch của Owner, G-01 mở khóa R15-03, R15-05, R15-06, R16-01 và R16-02; G-02 (bằng chứng sandbox, **chưa được cấp**: Owner chưa có tài khoản sandbox) mở khóa R15-06, R15-08 và R17-05, và các kênh thực sự được bật cho merchant là đầu vào của R18-01. Phạm vi từng lát `R*-nn` nằm ở kế hoạch của Owner, không nằm trong repo; mục này chỉ ghi nhãn. Các đoạn của kế hoạch gốc về hosted redirect làm mặc định, mở quyền chạy sandbox và ví dụ ACK cho dòng `Received` đã bị quyết định Owner/MEP hiện hành thay thế (G3, G5 bên dưới; không cấp quyền sandbox hay callback). Các việc khác trong kế hoạch gốc (như đóng Draft #175) nằm ngoài lát này.

**Đối chiếu độc lập.** Các khẳng định về token khách vãng lai trong mục này được đối chiếu trực tiếp với mã (bảng `[CODE]`), không dựa vào một báo cáo riêng.

#### Quyết định Owner (`[OWNER]`)

| # | Quyết định | Tác động lên §2.2 |
|---|---|---|
| G1 | VNPAY là nhà cung cấp của track Riverside, thay payOS của roadmap cũ. | D9: nhà cung cấp đã chọn cho Riverside. Hợp đồng/entitlement merchant **chưa xác minh** (OPEN-1). |
| G2 | Khách sạn chịu phí giao dịch; không phụ thu khách. `GatewayFee` chỉ để đối soát khi cổng có số liệu. | D7 = (a). Không thêm loại bút toán phụ phí. `[CODE]` `FolioEntryKind.GatewayFee` đã có (`TheBha.Domain/Bookings/FolioEntry.cs:21`); việc đăng phí vẫn là PR18. |
| G3 | Ưu tiên giữ khách trong trang (in-page). Ba kênh mục tiêu: QR, thẻ nội địa, thẻ quốc tế. Hosted redirect **chưa** được chọn làm mặc định. The BHA không trực tiếp thu PAN/CVV. Kênh nào chỉ có bằng chứng hosted thì quay lại Owner quyết định có chấp nhận redirect riêng cho kênh đó không. | D6: đề xuất hosted ban đầu không còn là mặc định; D6 còn mở theo từng kênh. |
| G4 | Khách vãng lai mở lại **cùng trình duyệt** được khôi phục attempt còn hiệu lực. Không suy rộng sang khác trình duyệt hoặc mất phiên. | Ma trận khôi phục bên dưới. |
| G5 | Giữ gate ACK: commit hoặc replay một dòng inbox `Received` **chưa đủ** để trả `00`/`02` cho VNPAY. | Không đổi IPN, ACK, QueryDR hay ghi tiền. `[CODE]` hỗ trợ: không có chỗ nào trong `Back_End/src` tạo `RspCode`; `VnpayIpnInternalIntake.cs:7` ghi kết quả intake "is not a response to the sender", và `:30` ghi dòng `Received` là "a prompt to look the payment up later, not a proof of money". |

#### Đối chiếu `[CODE]` tại baseline (attempt, khách, link)

| Điều khẳng định | Nguồn |
|---|---|
| Khách vãng lai sở hữu attempt bằng token do client sinh; header `X-Payment-Attempt-Token`, 32 byte base64url chuẩn tắc 43 ký tự; server chỉ lưu SHA-256 và **không cấp lại** token. | `PaymentAttemptApiContracts.cs:51`; `PaymentAttemptCore.cs:234-250`; D10 ở §2.1 |
| Không có route công khai nào tìm attempt theo token hay email: `GET /api/v1/payment-attempts/{attemptId}` cần cả `attemptId` và token (`POST` trả `Location` tương đối với id). Muốn khôi phục bằng GET, trình duyệt phải còn **cả hai**; hoặc còn đúng key, body và token để replay POST (trả lại cả `attemptId`). | `PaymentAttemptsController.cs:139-166`, `:82` |
| "24 giờ" là quyền đọc/replay của **khách**, tính từ `CreatedAtUtc` của attempt, **không** phải TTL của token. Hết `CreatedAtUtc + 24h` thì GET và replay là `404 payment.attempt-not-found`, giống id lạ. **Chủ tài khoản đăng nhập không có cửa sổ này** (điều kiện `customerAccountId is null`). | `PaymentAttemptCore.cs:13`; `PaymentAttemptStore.cs:275`, `:286`, `:296` |
| Hold 15 phút; `ExpiresAtUtc` của attempt = hạn của Hold (D4). Token còn hạn không có nghĩa Hold còn hiệu lực. | §2.1 D4; `PaymentAttemptSession.cs:34` (`now >= ExpiresAtUtc` là hết, không mở lại) |
| GET **không gọi cổng**, không ghi. `checkoutUrl` chỉ có khi: trạng thái lưu là `AwaitingPayment`, `now < ExpiresAtUtc`, có `ProviderSessionRef`, provider của cổng đã đăng ký khớp attempt, merchant đã gắn (nếu cổng gắn merchant) và, với cổng lưu link, link lưu qua `TryPublishStored`. Ngoài ra `200` với `checkoutUrl = null`. Trạng thái trả về là trạng thái **đã lưu**: sau 15 phút nó vẫn có thể là `AwaitingPayment`, nên UI phải dựa vào `expiresAtUtc`, không dựa riêng vào trạng thái. | `PaymentAttemptSession.cs:139-156`; runbook `BHA-CHECKOUT-001-payment-attempt-http.md` mục GET |
| POST replay (cùng `Idempotency-Key`, body và token) trong 24 giờ: `200` kèm link khi dùng được; trạng thái tiến xa (`Confirmed`/`NeedsReview`/`Cancelled`/`Failed`) trả `200` snapshot, link `null`; attempt hết hạn `409 payment.attempt-expired`. Replay đòi client còn giữ nguyên key và body, chặt hơn GET. | `PaymentAttemptSession.cs:28`, `:34`; `PaymentAttemptStore.cs:286` |
| Link VNPAY là link **ký sẵn, lưu nguyên** (URL + `TransactionDate`), không dựng lại; `vnp_ExpireDate` trong link = `ExpiresAtUtc` của attempt, không kéo dài. Vậy hạn của "stored checkout session" của adapter này trùng hạn Hold 15 phút. | `IPaymentGateway.cs:41-45`; `PaymentAttemptStore.cs:303`; `VnpayPayOutboundAdapter.cs:28` |
| `vnp_BankCode` **không bao giờ được gửi**; khách chọn kênh trên trang VNPAY. Mã hiện có vì vậy là **hosted redirect**, trái ưu tiên in-page của G3: đây là hiện trạng mã, **không** phải mặc định đã chọn. | `VnpayPayUrlBuilder.cs:33` |
| **Hiện không có cổng nào đăng ký lúc chạy**: `VnpayPayOutboundAdapter` không phải `IPaymentCheckoutGateway` và không được đăng ký. Hệ quả tại baseline: POST attempt mới bị từ chối ở cổng chặn, `checkoutUrl` của GET luôn `null`, route webhook trả `404` trên host thật. Customer_Web chưa gọi route nào của attempt. Mọi mô tả "mở lại link" dưới đây là **hợp đồng khi một cổng đã đăng ký**, không phải hành vi đang chạy. | `VnpayPayOutboundAdapter.cs:24`; `InfrastructureServiceCollectionExtensions.cs:62-72`; `git grep payment-attempts Front_End/Customer_Web/src` rỗng |

Ngoài bảng `[CODE]` (`[DOC]`): tiền đến sau khi khách rời hoặc Hold hết do D5 (cửa sổ 7 × 24 giờ) và gate ACK xử lý, **không** phụ thuộc việc khách còn quyền đọc; trang return của trình duyệt không phải nguồn sự thật (§4.6 mục 3, ADR 0012 D5).

#### Ma trận khôi phục (G4: khách vãng lai, cùng trình duyệt)

| Tình huống | Kết quả theo `[CODE]` | Hành vi khôi phục | Nhãn |
|---|---|---|---|
| **Cùng trình duyệt, còn hiệu lực**: còn giữ `attemptId` và token, `now < ExpiresAtUtc`, trạng thái lưu `AwaitingPayment` | GET `200` + `checkoutUrl` (khi có cổng đăng ký) | Khôi phục: mở lại cùng phiên thanh toán trong 15 phút. Việc VNPAY cho trả lại cùng `vnp_TxnRef` đang dở hay đã trả hay không: chưa xác minh | Quyết định `[OWNER]`; cơ chế `[PROPOSED]`; hành vi VNPAY `OPEN` (OPEN-6) |
| **Cùng trình duyệt, chỉ còn quyền đọc**: `now >= ExpiresAtUtc` hoặc trạng thái đã tiến xa, và còn `< CreatedAtUtc + 24h` | GET `200`, `checkoutUrl = null`; POST replay `409 payment.attempt-expired` (hoặc `200` snapshot nếu đã tiến xa) | Chỉ đọc trạng thái. **Không** hiện link, không giả định còn giữ phòng, không gia hạn. Tiền đến muộn theo D5 | `[CODE]`; cách diễn đạt UI `OPEN` |
| **Hết guest access**: `now >= CreatedAtUtc + 24h` | GET và replay `404 payment.attempt-not-found`, giống id lạ; tuple key không tạo lại | Không khôi phục. Nếu đã chốt, dùng link quản lý qua email (D10) | `[CODE]` |
| **Mất phiên**: cookie/bộ nhớ trình duyệt bị xóa hoặc token mất | Server chỉ có hash, không cấp lại, không có route tìm theo token/email | Không khôi phục. Attempt tự hết khi Hold hết (D10) | `[CODE]`; Owner: không suy rộng |
| **Khác trình duyệt** (khách vãng lai) | Không có token thì GET `404` giống id lạ | Không khôi phục. Chủ tài khoản đăng nhập đọc được bằng phiên và **không** có cửa sổ 24 giờ ở API, nhưng Owner chưa quyết định hành vi sản phẩm này, nên không được suy ra là đã cam kết | `[CODE]`; sản phẩm `OPEN` (OPEN-7) |

#### Cơ chế khôi phục `[PROPOSED]` (chưa duyệt; không phải chính sách)

- **Tiền lệ `[CODE]`:** cookie quản lý đặt phòng do API đặt sau một lần exchange: `HttpOnly`, `Secure`, `SameSite` cấu hình, **không** có `Domain` (host-only), `Path` giới hạn theo tài nguyên, `Expires` cố định, không gia hạn trượt (`ReservationManagementController.cs:46-58`). Đó là link quản lý đã chốt, không phải attempt.
- **Đề xuất:** mẫu first-party exchange/binding và cookie `Secure`, `HttpOnly`, host-only, `Path` hẹp. Nếu cần BFF, token thô nằm ngoài URL, log và bộ nhớ bền đọc được bằng JS (`localStorage`, `sessionStorage`, IndexedDB); BFF gắn header `X-Payment-Attempt-Token` khi gọi API.
- **TTL đề xuất:** không vượt thời gian guest access còn lại (`CreatedAtUtc + 24h`) và **không gia hạn khi mở lại tab**. Phần hữu ích cho việc **thanh toán** chỉ tới `ExpiresAtUtc`; phần sau đó chỉ để đọc kết quả.
- **Ràng buộc hợp đồng:** API chỉ nhận credential qua header; cookie không phải credential. Cho API nhận cookie thay header là đổi hợp đồng API/auth, cần lát được ủy quyền riêng (`AGENTS.md` §7).
- **OPEN:** cách bootstrap (ai sinh token và đặt cookie, thứ tự với POST); cookie qua origin Customer_Web và API (`SameSite`, proxy cùng origin hay không); TTL cuối; cookie phiên hay bền; fallback khi trình duyệt chặn cookie; nơi giữ `attemptId`; khi nào xóa sau `Confirmed` (OPEN-2 đến OPEN-5).

#### Ma trận kênh (G3): bằng chứng còn thiếu

Không kênh nào "đủ bằng chứng". Một kênh chỉ đủ khi có **cả ba**: quyền merchant hiện hành, hướng dẫn tích hợp đúng phiên bản được cấp, và kết quả kiểm thử truy lại được. Tài liệu công khai (theo `G01G02`, không đọc lại trong lát này): trang PAY sandbox mô tả `vnp_BankCode` tùy chọn với `VNPAYQR`, `VNBANK`, `INTCARD` và luồng redirect; spec cũ 2.1.0-VN nhắc popup/iframe; PCI SSC (FAQ 1588) nói iframe tự nó không đủ để kết luận SAQ A. Các nguồn đó không chứng minh merchant Riverside đã được cấp kênh nào.

| Kênh | Tài liệu công khai (chưa xác minh cho merchant này: `OPEN`) | Mã hiện có (`[CODE]`) | Còn thiếu (G-02 là nơi thu) | Lát bị chặn |
|---|---|---|---|---|
| **QR** | mã `VNPAYQR`; trang sản phẩm nói QR động theo đơn | hosted, không gửi `vnp_BankCode` | entitlement QR cho merchant/terminal Riverside và phí khách sạn chịu; API/SDK hiện hành cho hiển thị QR trong trang; test desktop và mobile (khởi tạo, thành công, từ chối, hết hạn, hủy, quay lại); QR hiển thị cùng thiết bị hay cần app khác quét (không khẳng định "ở lại trang" nếu cần app khác); ánh xạ trạng thái IPN/QueryDR cho kênh | adapter và UI in-page của QR |
| **Thẻ nội địa** | mã `VNBANK` | như trên | entitlement và danh sách ngân hàng; xác thực ngân hàng và chuyển hướng sang app/ngân hàng rồi quay lại; cách nhúng (iframe/popup/SDK) hiện hành và có cho merchant này không; test desktop/mobile gồm hủy và đóng popup; ánh xạ trạng thái | adapter và UI in-page của thẻ nội địa |
| **Thẻ quốc tế** | mã `INTCARD` | như trên | entitlement thẻ quốc tế và quốc gia/loại thẻ; 3DS và hủy challenge; nhập thẻ chỉ trong thành phần do VNPAY kiểm soát, không PAN/CVV vào request, log, analytics hay lỗi của The BHA; phạm vi PCI/SAQ xác nhận với acquirer/bên phụ trách PCI; ánh xạ trạng thái | adapter và UI in-page của thẻ quốc tế |

**Quy tắc quay lại Owner (G3):** nếu bằng chứng của một kênh chỉ là hosted, kênh đó **không** tự động chuyển sang redirect; OC trình Owner quyết định riêng. **Lát bị chặn:** mọi lát cần adapter hoặc UI in-page của một kênh bị chặn tới khi kênh đó đủ bằng chứng hoặc Owner chấp nhận redirect cho kênh đó. Theo bảng "Đánh số", các lát đó là R15-06 (có bảng ACK trong đầu vào), R16-01 và R16-02 (Customer Web) cho QR và thẻ nội địa, và R18-01 cho thẻ quốc tế một lần; phạm vi từng lát do kế hoạch của Owner quy định, nên mục này chỉ nối nhãn với kênh theo bảng mở khóa của G-01/G-02, không định nghĩa lát.

#### Danh sách OPEN của G-01

1. Entitlement merchant Riverside theo từng kênh (sản phẩm, merchant/terminal, loại thẻ, phí). Tài liệu công khai không xác nhận; cần văn bản của VNPAY (G-02).
2. Cách bootstrap token/cookie và nơi giữ `attemptId`.
3. Cookie qua origin (Customer_Web, API, proxy cùng origin) và `SameSite`.
4. TTL cuối và cookie phiên hay bền; xóa sau `Confirmed`.
5. Fallback khi cookie bị chặn.
6. Hành vi VNPAY khi mở lại link của giao dịch đang dở hoặc đã trả; API/SDK in-page hiện hành, mobile, xác thực ngân hàng/3DS, phạm vi PCI theo từng kênh.
7. Có mở cho chủ tài khoản đọc từ trình duyệt khác như một hành vi sản phẩm hay không.
8. Chính sách hiển thị cho khách ở trạng thái "chỉ còn quyền đọc" và sau hết guest access.

Chưa liệt kê (ngoài lát này, chờ riêng): hóa đơn/VAT, thuế, lưu giữ dữ liệu theo quy định, điều khoản người tiêu dùng cho cọc `[UNVERIFIED]`.

## 3. Khả năng cần có ở cổng thanh toán và đối chiếu tài liệu chính thức

### 3.1 Danh sách khả năng bắt buộc `[PROPOSED]`

| # | Khả năng | Vì sao cần | Dùng ở |
|---|---|---|---|
| C1 | Trang thanh toán hosted (redirect) | Không để dữ liệu thẻ đi qua máy chủ BHA | PR15, PR17 |
| C2 | QR chuyển khoản và/hoặc thẻ | D6 | PR17 |
| C3 | Mã tham chiếu do merchant cấp (duy nhất) và mã giao dịch do cổng trả | khóa `(Provider, ProviderTransactionId)`, ghép attempt | PR14, PR16 |
| C4 | Thông báo server-to-server có xác thực (chữ ký) | kích hoạt xử lý | PR16 |
| C5 | Truy vấn trạng thái giao dịch từ server | không tin riêng thông báo; hồi phục mất thông báo | PR16 |
| C6 | Hoàn tiền (API hoặc quy trình thủ công), toàn phần/một phần | D8 | PR18 |
| C7 | Sandbox/test | contract test không dùng tiền thật | PR17 |
| C8 | Báo cáo/đối soát và phí; truy vấn theo tham chiếu ngoài cửa sổ | `GatewayFee`, bắt khoản thu muộn và khoản thu thứ hai mất webhook (§4.6 mục 7) | PR17 (điều kiện nghiệm thu), PR18 |
| C9 | Hết hạn link/phiên có thể giới hạn ≤ TTL attempt, hoặc chấp nhận tiền muộn (D5) | giữ tồn khớp thời hạn trả tiền | PR15, PR16 |
| C10 | VND, số nguyên đồng | khớp sổ | PR14 |

### 3.2 Đối chiếu tài liệu chính thức (đã đọc trong phiên này; ví dụ để kiểm tra khả năng, **không** phải chọn nhà cung cấp)

Chỉ ghi điều có trên trang. "NOT FOUND ON PAGE" nghĩa là các trang đã đọc không nói điều đó, không có nghĩa tính năng không tồn tại. Điều kiện merchant (hợp đồng, kênh được bật, phí) chưa xác minh với bất kỳ nhà cung cấp nào.

| Khả năng | Stripe | payOS (Việt Nam, VietQR) | VNPay |
|---|---|---|---|
| C1 hosted | Có: "The Checkout Session provides a URL that redirects customers to a Stripe-hosted payment page." (`docs.stripe.com/payments/checkout/how-checkout-works`) | Có: trang thanh toán payOS, phản hồi tạo link có `checkoutUrl` (`payos.vn/docs/checkout`, `payos.vn/docs/api`) | **Chưa đọc được**: `sandbox.vnpayment.vn/apis/docs/` trả HTTP 403 cho trình đọc tự động |
| C2 kênh | "more than 125 local payment methods" / "more than 100 payment methods" (hai trang nói khác nhau); QR chuyển khoản và thẻ nội địa Việt Nam: NOT FOUND ON PAGE; phụ thuộc quốc gia tài khoản Stripe (`docs.stripe.com/currencies`) | Chuyển khoản Napas 24/7 và quét VietQR (diễn đạt lại, `payos.vn/docs/`); thẻ nội địa/quốc tế: NOT FOUND ON PAGE | Chưa đọc được |
| C3 mã | Phiên Checkout do server tạo; trường mã đơn merchant: NOT FOUND ON PAGE (không đọc) | Merchant cấp `orderCode` (số nguyên); payOS trả `paymentLinkId`, `checkoutUrl`, `qrCode` (`payos.vn/docs/api`) | Chưa đọc được |
| C4 chữ ký | "Stripe signs every webhook event by including a signature in the `Stripe-Signature` header." (`docs.stripe.com/webhooks`) | Trường `signature` trong thân JSON, HMAC_SHA256 trên các cặp `key=value` đã sắp xếp của `data`, khóa là checksum key (`payos.vn/docs/tich-hop-webhook/kiem-tra-du-lieu-voi-signature`); phản hồi 2xx để xác nhận; chính sách retry: NOT FOUND ON PAGE | Chưa đọc được |
| C5 truy vấn | "Retrieves the details of a PaymentIntent that has previously been created." (`docs.stripe.com/api/payment_intents/retrieve`) | `GET /v2/payment-requests/{id}` lấy thông tin link, có thể dùng mã đơn merchant (`payos.vn/docs/api`) | Chưa đọc được |
| C6 hoàn tiền | Có, toàn phần/một phần, nhiều lần đến tổng không vượt khoản gốc; có thể phát sinh phí (`docs.stripe.com/refunds`) | **Chưa tìm thấy API hoàn tiền gắn với giao dịch gốc** trong các trang đã đọc. Có nhóm endpoint "lệnh chi" (payout) chuyển tiền đi, có thể dùng để chuyển trả tiền cho khách; quyền merchant được dùng payout và cách đối soát với giao dịch thu gốc **cần xác minh riêng** (`[UNVERIFIED]`) | Chưa đọc được |
| C7 sandbox | Có (`docs.stripe.com/refunds`, `docs.stripe.com/webhooks`) | **Không có sandbox riêng** (diễn đạt lại từ trang, không phải trích nguyên văn); test trên môi trường thật với tài khoản cá nhân đã xác thực, số tiền nhỏ (`payos.vn/docs/moi-truong-test`) | Chưa đọc được |
| C8 đối soát | NOT FOUND ON PAGE | NOT FOUND ON PAGE | Chưa đọc được |
| C10 VND | Cách biểu diễn tiền: đơn vị nhỏ nhất của tiền tệ; VND có phải tiền tệ không-thập-phân hay không: NOT FOUND ON PAGE | Mẫu có `"currency": "VND"`, `amount` là số nguyên; danh sách tiền tệ chính thức: NOT FOUND ON PAGE | Chưa đọc được |
| Điều kiện merchant | NOT FOUND ON PAGE (chỉ: phương thức phụ thuộc quốc gia tài khoản) | Phải xác thực doanh nghiệp hoặc cá nhân trên `my.payos.vn` rồi tạo kênh thanh toán (`payos.vn/docs/api`); tên tài khoản ngân hàng phải trùng tên đã xác thực (`payos.vn/docs/cau-hoi-thuong-gap`); hợp đồng merchant: NOT FOUND ON PAGE | Chưa đọc được |
| Phí | Các trang đã đọc không nêu mức phí ("See the pricing page") | Không nêu mức phí merchant (mức 100đ/giao dịch trên trang index thuộc chương trình đối tác tích hợp, không phải phí merchant) | Chưa đọc được |

**Kết luận có điều kiện từ bảng:** (1) hành vi hoàn tiền khác nhau giữa các nhà cung cấp, nên thiết kế phải cho phép hoàn thủ công được ghi ở `PaymentTransactions` (và folio `Refund` khi đã có `Payment`), thay vì giả định API hoàn tiền tự động (D8); (2) có nhà cung cấp không có sandbox tách biệt nên chiến lược test phải dựa vào cổng giả ở CI và một bước kiểm chứng thật có kiểm soát ngoài CI (PR17); (3) chữ ký có thể nằm ở header hoặc trong thân, nên port phải nhận **thân thô + header** và để adapter xác thực; (4) VNPay cần đọc tài liệu qua đường khác (Owner/merchant cung cấp) trước khi đưa vào cân nhắc.

## 4. Thiết kế

### 4.1 Giữ tồn trong lúc chờ tiền (D11 `[OWNER DECIDED]`)

| Phương án | Cách làm | Dùng lại | Rủi ro | Đánh giá |
|---|---|---|---|---|
| **H1 (Owner đã chốt, D11)** hold Active phía server | Tạo `InventoryHold` Active (token hash ngẫu nhiên, không lộ) cùng `PaymentAttempt`. Khi tiền về: trong một transaction hủy hold, dựng đơn `Direct` từ snapshot | Bộ đếm tồn, hết hạn thụ động, snapshot giá/khuyến mãi của hold (`InventoryHold.Confirm` cũng dùng snapshot hold), thứ tự khóa, `CreateDirect`, các consumer nhóm B (§1.2) | Hold nhận public confirm nếu lộ → cần chặn; hạn hold gắn với `Lifetime` 15 phút (D4) | Ít thay đổi nhất, không job nhả tồn, không đổi công thức tồn |
| H2 đơn `PendingPayment` | Tạo `Reservation` Direct ngay với unit `Committed`, trạng thái mới | Đếm tồn qua unit Committed (loader không lọc trạng thái đơn) | Thêm giá trị `ReservationStatus`, sửa CHECK và rà các consumer ở §1.2 (cả nhóm A và B); cần job hủy đơn quá hạn; Calendar/Arrivals/Admin phải lọc | Chạm quá nhiều bề mặt |
| H3 trả trước, tạo đơn sau, không giữ tồn | Chỉ tạo đơn khi tiền về | — | Thu tiền rồi hết phòng là chuyện thường; hoàn tiền thành luồng chính | Loại trừ |
| H4 bảng giữ tồn riêng | Thêm nguồn demand mới vào loader | — | Sửa công thức tồn dùng chung (nguồn sự thật duy nhất của Hold, Direct, Admin) | Loại trừ |

**Chặn mọi đường công khai tới hold của attempt `[PROPOSED]`:** `BookingHoldsController` mở ba route theo `holdId` — `POST {holdId}/confirm`, `GET {holdId}`, `POST {holdId}/cancel` (`BookingHoldsController.cs:98`, `:146`, `:180`) — và `BookingHoldCancellationStore.cs:29` cho phép chủ sở hữu đi vào bằng hash token **hoặc** `CustomerAccountId`. Nếu hold của attempt thuộc một tài khoản khách đăng nhập thì khách đó tự hủy được hold khi tiền đang trên đường, nhả tồn, và Tx D gặp hold `Cancelled`. Vì vậy hai lớp: (1) **hold của attempt luôn tạo không gắn `CustomerAccountId`**, `GuestAccessTokenHash` là hash của bytes ngẫu nhiên không bao giờ trả ra, nên không ai chứng minh được quyền sở hữu qua route công khai; quyền của khách với attempt nằm ở `PaymentAttempts` (D10), không ở hold; (2) phòng thủ chiều sâu: confirm, cancel và đọc hold đều **từ chối** hold có `PaymentAttempt` tham chiếu (một điều kiện đọc, không cột mới). Cả hai phải được test (§6, T-H1) trước khi PR15 nghiệm thu.

**PR15A `[EVIDENCE]` — lớp (2) đã có, riêng lẻ trước API attempt:** `BookingHoldReadStore`, `BookingHoldCancellationStore` và `BookingHoldConfirmationStore` loại hold có `PaymentAttempts.HoldId` bằng một điều kiện đọc: đọc và cancel đặt điều kiện trong truy vấn lấy hold (cancel dưới khóa `ForHoldTransition`), confirm kiểm ngay sau khi nạp hold dưới cùng khóa và **trước** nhánh replay Reservation. Hold bị chặn trả đúng `404 hold.not-found` như hold không tồn tại, cho cả chủ sở hữu hợp lệ (token hoặc tài khoản). Nhánh phục hồi của confirm sau `IsSourceHoldUniqueViolation` (mất cuộc đua chèn Reservation) cũng không replay thẳng: sau rollback nó mở transaction mới, lấy lại `ForHoldTransition`, kiểm lại chủ sở hữu và guard rồi mới trả replay (hold nội bộ → cùng `404`), không ghi gì thêm; test `A_confirm_that_loses_the_reservation_insert_race_...` gây vi phạm unique thật bằng một confirm cạnh tranh commit ở lần lưu đầu của confirm đang test. Test `PaymentAttemptHoldGuardTests` chèn attempt bằng SQL lên hold mà chủ vốn thao tác được (không có attempt thật nào làm được điều này: chính là tình huống phòng thủ chiều sâu): bỏ guard thì cả 8 ca RED (200/201), có guard thì GREEN; kèm ca đối chứng hold thường cùng chủ vẫn đọc/confirm/cancel được, ca confirm-lại và cancel-lại không replay, và trạng thái hold, tồn, Reservation, folio, email, calendar không đổi. **PR15B1 `[EVIDENCE]` — đường thứ tư (route tạo Hold công khai) đã chặn:** `BookingHoldCreationStore.FindExistingAsync` tra theo hash Idempotency-Key không kèm scope và replay trả `holdId`, nên cả ba nhánh trả replay của create (lookup đầu dưới khóa idempotency, lookup lại sau khóa tồn, và truy vấn phục hồi sau vi phạm `IX_InventoryHolds_IdempotencyKeyHash`) dùng chung một quyết định: hold có `PaymentAttempts.HoldId` được trả đúng conflict idempotency công khai hiện có (như cùng key với yêu cầu khác), không map, không trả `holdId` hay token, không tạo hold thay thế (hàng không bị lọc khỏi lookup) và không ghi thêm. Nhánh phục hồi rollback, mở transaction mới, lấy lại khóa idempotency, đọc lại rồi mới quyết định; không dùng kết quả nào từ trước rollback. Hold thường vẫn replay `200` và conflict như cũ. Test (trong `PaymentAttemptHoldGuardTests`) dùng fixture xác định: một hold thường được gán hash key và fingerprint của yêu cầu đang test bằng SQL từ kết nối khác đúng lúc cần (trước lookup thứ hai; trước INSERT hold đầu tiên để PostgreSQL báo vi phạm unique thật, test khẳng định `23505 IX_InventoryHolds_IdempotencyKeyHash`), cùng ca đối chứng hold thường. RED: 3/3 ca nội bộ trả `200` (rò replay), GREEN sau sửa. Lõi attempt và Tx A (PR15B2) đã cài ở bằng chứng **PR15B2** của §4.5: hash key, fingerprint và hash bí mật của hold nội bộ là ba giá trị ngẫu nhiên riêng (không từ key của client, token hay `attemptId`) và có test độc lập.

### 4.2 Mô hình dữ liệu `[PROPOSED]` (cộng thêm, không sửa bảng cũ)

| Bảng | Vai trò | Cột chính | Ràng buộc |
|---|---|---|---|
| `PaymentAttempts` | Gốc của một lần thanh toán | `Id`, `PropertyId`, `HoldId` (FK ghép tới `InventoryHolds`), `ReservationId` null (FK ghép tới `Reservations`, unique khi có), chủ sở hữu (`CustomerAccountId` hoặc `GuestAccessTokenHash`, đúng một), `ScopeHash`+`KeyHash`+`RequestFingerprint` (idempotency), `Option` (`Full`/`Deposit30`), `CurrencyCode='VND'`, `TotalAmount` bigint, `PayableAmount` bigint, `RulesVersion`, `Provider`, `ProviderReference` (mã merchant, duy nhất), `ProviderSessionRef`, `Status`, `ObservedPaidTotal` null và `ObservedAtUtc` null (cờ "cổng báo đã thu nhiều hơn các `Charge` đã biết", chỉ tăng, ghi dưới khóa attempt, **không phải hàng tiền**), `ExpiresAtUtc`, `CreatedAtUtc`, `UpdatedAtUtc`, `Version` | unique `(ScopeHash,KeyHash)`; unique `ReservationId`; `PayableAmount` ∈ `(0, TotalAmount]`; `Option='Full' ⇒ Payable=Total`; CHECK `Status` đóng; không xóa hàng |
| `PaymentTransactions` | Sổ sự thật về **tiền** do cổng xác nhận, độc lập với trạng thái attempt. Một hàng là **một khoản thu (`Charge`) hoặc một yêu cầu hoàn (`Refund`)** | Chung: `Id`, `Provider`, `ProviderReference`, `Kind` (`Charge`/`Refund`), `Amount`, `CurrencyCode`, `ProviderTransactionId` (**NOT NULL với `Charge`**: mã giao dịch do cổng trả, giả định C3 `[UNVERIFIED]`; null được với `Refund` lúc mới yêu cầu vì hoàn thủ công qua payout/chuyển khoản chưa có mã của cổng), `OriginalTransactionId` null, `ReviewReason` null, `VerifiedAtUtc`. **`Charge`:** `AttemptId` (null được cho giao dịch chưa ghép được; chỉ đổi NULL→giá trị, dưới khóa của charge), `Disposition` (§4.4), `FolioEntryId` null (chỉ khi `Applied`), `RefundReservedTotal` (tổng các yêu cầu hoàn còn hiệu lực), `RefundedTotal` (tổng hoàn đã thành công). **`Refund`:** `RefundStatus` (`Requested`/`Submitted`/`Succeeded`/`Failed`/`Cancelled`), `RefundRequestKey`, `RequestFingerprint` (hash của charge gốc, số tiền, lý do, người yêu cầu) | unique `(Provider, ProviderTransactionId, Kind)` khi `ProviderTransactionId` NOT NULL; `Charge ⇒ ProviderTransactionId NOT NULL`; `Refund ⇒ RefundRequestKey NOT NULL` (unique) và `OriginalTransactionId` NOT NULL trỏ tới một `Charge`; trên `Charge`: CHECK `0 ≤ RefundedTotal ≤ RefundReservedTotal ≤ Amount`; bất biến `RefundReservedTotal = Σ Amount` của các `Refund` ở `Requested`/`Submitted`/`Succeeded` và `RefundedTotal = Σ` ở `Succeeded`, cập nhật **cùng transaction** với thay đổi hàng `Refund`, dưới khóa của charge gốc (T-F5); `Disposition` chỉ đổi theo hàm đơn điệu. **Một khoản tiền chỉ có đúng một hàng `Charge`**, nhận diện bằng `(Provider, ProviderTransactionId)` |
| `PaymentProviderEvents` | Hộp thư đến thông báo cổng (chống trùng, bằng chứng) | `Id`, `Provider`, `ProviderEventId`, `ReceivedAtUtc`, `SignatureValid`, `PayloadHash`, `ProcessingStatus` (`Received`/`Processed`/`Ignored`/`Rejected`), `AttemptId` null | unique `(Provider, ProviderEventId)`; **không lưu dữ liệu thẻ**, thân thô không lưu mặc định (D chi tiết ở PR16) |

`PaymentAttempts.Status` ∈ {`Initiated`, `AwaitingPayment`, `Confirmed`, `Expired`, `Cancelled`, `Failed`, `NeedsReview`}. Sổ `FolioEntries` **không đổi schema**.

### 4.2a Điều PR14A/PR14B đã cài (nền miền, rồi ba bảng) và những chỗ lệch/làm rõ so với §4.2–§4.4 `[CODE PR14A, PR14B]`

PR14 được chia hai lát theo OC. **PR14A (đã merge)**: miền `TheBha.Domain/Payments/` (`PaymentAmountRules`, `PaymentAttempt`, `PaymentTransaction`, `PaymentProviderEvent`) và port `TheBha.Application/Payments/IPaymentGateway.cs` (chỉ interface: không adapter, không DI, không gọi mạng). **PR14B (lát này)**: ba bảng §4.2 (`PaymentAttempts`, `PaymentTransactions`, `PaymentProviderEvents`), mapping, migration `20261204190533_AddOnlinePaymentFoundation` (cộng thêm; `Down` từ chối khi còn dữ liệu ở bất kỳ bảng nào), phân loại ba bảng là `Transactional` trong Content Pack và test PostgreSQL. Không có route, worker, adapter, backfill hay thay đổi booking/folio hiện có.

Đã cài ở miền (có unit test):

- **Số tiền (D1, D3, `RulesVersion = 1`):** `Full = tổng`; `Deposit30 = min(tổng, (tổng×30+99)/100)` bằng số nguyên `checked`, tổng tối đa `9 999 999 999 999 999` (phần nguyên của `numeric(18,2)`); từ chối tổng không dương, lẻ, vượt miền, hoặc tiền tệ khác VND, không làm tròn thầm. Biên đã test: 1, 3, 7, 10, 100, 101, tối đa, tối đa+1, 0, âm, lẻ, USD, và so với làm tròn thập phân chính xác cho mọi tổng 1–5000.
- **Attempt (D2, D4, D11):** dựng từ một hold Active, chưa hết hạn, **không có `CustomerAccountId`**; `HoldId`, `Option`, `TotalAmount`, `PayableAmount`, `RulesVersion`, chủ sở hữu và `ExpiresAtUtc` chỉ gán trong constructor (không setter công khai, không phương thức tính lại), không sao chép đêm/giá của hold; `ExpiresAtUtc` = hạn của hold (không TTL mới). Đúng một chủ sở hữu.
- **Trạng thái attempt:** đúng các cạnh của sơ đồ §4.4 (kiểm mọi cặp), `Confirmed`/`Cancelled`/`Failed` là cuối, `Confirm` đặt `ReservationId` cùng bước, `RecordSession` không hạ trạng thái, cờ `ObservedPaidTotal` chỉ tăng. Không cài chính sách tiền muộn, kiểm tồn, hoàn tiền (D5, D8, D12).
- **Charge/Refund:** hai hình dạng riêng; `Disposition` và `RefundStatus` chỉ đi theo bảng §4.4; `Applied` chỉ từ `Applicable`, hoặc từ `UnderReview(NoStockLate)` khi `RefundReservedTotal = 0`; hoàn chỉ trên charge `UnderReview`/`Applied`, `0 ≤ RefundedTotal ≤ RefundReservedTotal ≤ Amount`, `Failed`/`Cancelled` giải phóng phần đặt trước, `PartiallyRefunded` không phải cuối. Không có thực thi hoàn, không đăng sổ.
- **Sự kiện cổng:** chỉ lưu hash; chữ ký không hợp lệ chỉ có thể `Rejected`.
- **Phải do transaction có khóa của lát sau giữ (miền không thấy được qua nhiều hàng):** `RefundReservedTotal = Σ` các refund còn hiệu lực; một khóa `RefundRequestKey` một yêu cầu, cùng key khác nội dung = `409`; hoàn không vượt `Payment` trên sổ; hold của attempt tạo cùng transaction với attempt; chốt đơn từ `UnderReview(NoStockLate)` loại trừ với hoàn (PR15/PR16/PR18, khóa theo §4.5).

**Lệch/làm rõ so với S2 (cần OC/Owner biết, không tự mở rộng chính sách):**

1. Sơ đồ §4.4 **không có cạnh `Initiated → Cancelled`** dù dòng C2 của §4.5 ghi "Failed/hủy attempt", và **không có cạnh từ `Initiated` sang `NeedsReview`** khi tiền sai số tiền đến trước khi lưu phiên. PR14A cài đúng sơ đồ; hai chỗ này cần làm rõ trước PR15/PR16 (không thêm cạnh khi chưa có quyết định).
2. `ReviewReason` có thêm `RefundMismatch` (§4.4 mục 6 nói "ReviewReason riêng" cho refund được cổng xác nhận sai số tiền nhưng không đặt tên); chỉ dùng trên hàng `Refund` ở `Submitted`.
3. **Không có trường lý do hoàn** trên hàng `Refund` (§4.2 không liệt kê); lý do chỉ nằm trong `RequestFingerprint` và ở folio `Refund.Reason` khi charge `Applied`. Với charge chưa `Applied` lý do không được lưu. Cần quyết định ở PR18/D8.
4. Thêm so với bảng §4.2, để PR14B ánh xạ: `PaymentTransaction.OriginalKind` (luôn `Charge` khi có `OriginalTransactionId`, để khóa ngoại ghép chỉ trỏ được vào charge), `CreatedAtUtc`/`UpdatedAtUtc`/`Version` trên giao dịch.
5. Attempt bắt đầu cùng lúc với hold của nó: `CreatedAtUtc`/`ExpiresAtUtc` lấy từ hold. PR15 phải tạo hold và attempt trong một transaction với một lần đọc đồng hồ.

**Cơ sở dữ liệu tự bảo vệ (PR14B, có test từng nhóm trên PostgreSQL 18.3):** mọi Id/hash là hex đúng độ dài; đúng một chủ sở hữu attempt (tài khoản XOR hash khách); `Option`/`Status`/tiền tệ VND/`RulesVersion`; `RulesVersion` khóa ở 1 (bộ quy tắc sau cần migration riêng) và, với mọi hàng được chấp nhận, `PayableAmount` đúng công thức V1 (Full = tổng; cọc = 30% làm tròn lên, tối đa tổng), `TotalAmount` trong miền; `Confirmed` khi và chỉ khi có `ReservationId`; hạn attempt cố định 15 phút; khóa ngoại ghép theo Property tới `InventoryHolds` và `Reservations` (hold/đơn của Property khác bị từ chối); một attempt cho một hold, một cho một đơn, một cho một cặp (scope, key), một cho một `(Provider, ProviderReference)`; charge bắt buộc có mã giao dịch của cổng và `Disposition`, refund bắt buộc có `RefundRequestKey` (duy nhất), dấu vết yêu cầu và charge gốc, mã cổng của refund có thể chưa có; refund không thể trỏ vào refund: `OriginalKind` bắt buộc khác NULL và bằng `Charge` (kiểm NULL tường minh, vì khóa ngoại ghép `(OriginalTransactionId, OriginalKind) → (Id, Kind)` bỏ qua khi một cột NULL và CHECK cho qua giá trị NULL); `0 ≤ RefundedTotal ≤ RefundReservedTotal ≤ Amount` trên charge; `Applied` cần dòng sổ duy nhất; sự kiện cổng chỉ có hash, chữ ký không hợp lệ không thể ở trạng thái đã xử lý, `(Provider, ProviderEventId)` duy nhất. `Down` khóa ba bảng `ACCESS EXCLUSIVE ... NOWAIT` (cùng quy ước các `Down` có bảo vệ dữ liệu khác), từ chối khi còn dòng ở bất kỳ bảng nào và không xóa gì để cho qua.

**Chưa chạy (không thuộc lát này):** mọi đường runtime, khóa advisory, route, cổng, webhook, hoàn tiền; tạo attempt và chặn route Hold công khai (PR15); chốt tiền, chuyển tồn sang Direct, tiền về (PR16); adapter thật (PR17); hoàn tiền (PR18). Những invariant nhiều hàng ở mục "Phải do transaction có khóa" ở trên **không** do cơ sở dữ liệu giữ.

### 4.3 Nguồn số tiền và snapshot giá

1. Tạo attempt dùng đúng bộ định giá của Direct (`BookingOfferEvaluator`) dưới cùng kế hoạch khóa; kiểm giá `expectedTotalAmount` như Direct (`DirectReservationCreationStore.cs:90-103`); từ chối giá không ghi được vào sổ (VND, số nguyên) **trước** khi so giá.
2. `PayableAmount` do server tính bằng số nguyên: `Full → Total`; `Deposit30 → min(Total, ⌈Total × 30 / 100⌉)` (D1/D3 đã được Owner chốt; một công thức khác là `RulesVersion` mới, không sửa phiên bản cũ). `Total ≤ numeric(18,2)` nên `Total×30` nằm trong `long`.
3. Client gửi `option` và **phản hồi xác nhận** `expectedTotalAmount`, `expectedPayableAmount` (số đã hiển thị). Server tính lại; lệch → `409 payment.price-changed` kèm `totalAmount`, `payableAmount` (chuỗi chữ số) và `currencyCode` của báo giá mới `[CODE PR15C2]`, không ghi gì. Client không bao giờ đặt số tiền sẽ thu; body có trường lạ là `400` (như Direct).
4. Snapshot: đêm/giá/khuyến mãi lấy từ **hold của attempt**; đơn tạo ở bước chốt dùng snapshot đó, không tính lại (D2). Hold và đơn Direct đã dùng cùng cách (`InventoryHold.cs:157-213`).
5. `TotalAmount`, `PayableAmount`, `RulesVersion` bất biến sau khi attempt rời `Initiated`.

### 4.4 Máy trạng thái

**Attempt**

```mermaid
stateDiagram-v2
    [*] --> Initiated: tạo attempt + hold (1 transaction)
    Initiated --> AwaitingPayment: cổng tạo phiên, lưu ProviderSessionRef
    Initiated --> Confirmed: tiền đến trước khi lưu phiên (Tx C1 không hạ trạng thái)
    Initiated --> Failed: cổng từ chối rõ ràng, hủy hold
    Initiated --> Expired: quá ExpiresAtUtc, chưa có phiên
    AwaitingPayment --> Confirmed: cổng xác nhận đủ tiền, đúng merchant/amount/currency, dựng đơn (1 transaction)
    AwaitingPayment --> Expired: quá ExpiresAtUtc, không có tiền
    AwaitingPayment --> Cancelled: khách hủy / cổng báo hủy
    AwaitingPayment --> Failed: cổng báo thất bại
    AwaitingPayment --> NeedsReview: lệch số tiền/tiền tệ/merchant, hoặc đủ tiền nhưng không dựng được đơn
    Expired --> Confirmed: tiền đến muộn trong cửa sổ, còn đủ điều kiện, dựng được đơn (D5)
    Expired --> NeedsReview: tiền đến muộn trong cửa sổ, hết phòng (NoStockLate)
    NeedsReview --> Confirmed: Manager đúng Property duyệt chốt, chỉ khi NoStockLate, kiểm tồn lại dưới khóa còn phòng và RefundReservedTotal = 0
    NeedsReview --> Cancelled: mọi charge của attempt đã FullyRefunded
    Confirmed --> [*]
    Cancelled --> [*]
    Failed --> [*]
```

Trạng thái attempt chỉ đi **tiến** theo thứ hạng và mô tả **kết quả đặt phòng**, không mô tả tiền. `Confirmed`, `Cancelled`, `Failed` là cuối **cho kết quả đặt phòng**; tiền đến sau đó vẫn được ghi nhận, theo dõi và đối soát ở `PaymentTransactions` (bảng dưới), không bị bỏ rơi chỉ vì attempt đã cuối. Sự kiện đến sai thứ tự được xử lý bằng cách truy vấn trạng thái hiện tại của cổng rồi áp hàm chuyển đơn điệu (§4.6), không dựa vào thứ tự đến.

**Vòng đời giao dịch tiền (`PaymentTransactions.Disposition`)** — tách khỏi attempt:

| Disposition | Nghĩa | Chuyển tiếp |
|---|---|---|
| `Pending` | cổng báo chưa xong hoặc chưa truy vấn được kết quả cuối | → `Applicable` / `UnderReview` / `Failed` |
| `Applicable` | cổng xác nhận đã thu, đúng tham chiếu, số tiền, tiền tệ, merchant; chưa áp vào đơn | → `Applied` (Tx D thành công) / `UnderReview` |
| `Applied` | đã đăng sổ `Payment` cho một reservation (`FolioEntryId` có giá trị) | cuối của `Disposition`; hoàn tiền không đổi `Disposition` mà đổi tổng đã hoàn (bên dưới) |
| `UnderReview` | tiền đã xác minh **không được áp tự động** (lý do ở `ReviewReason`: `AttemptTerminal`, `SecondCharge`, `Mismatch`, `UnknownReference`, `NoStockLate`, `OutsideWindow`) | `NoStockLate` → `Applied` (Manager đúng Property duyệt chốt sau khi kiểm tồn lại dưới cùng khóa, D5, ADR 0012) **chỉ khi `RefundReservedTotal = 0`**; **mọi lý do khác chỉ có thể hoàn** (không bao giờ → `Applied`). Vẫn ở hàng đợi Staff cho tới khi `FullyRefunded` hoặc chính sách D8 cho phép giữ phần còn lại (chưa thiết kế) |
| `Failed` | cổng xác nhận thất bại, không có tiền | cuối |

**Hoàn tiền: trạng thái yêu cầu tách khỏi tổng đã hoàn trên charge.** Không có trạng thái "đã hoàn" nào trên charge để đánh dấu cuối; chỉ có hai tổng và một cái nhìn suy ra:

| Cái nhìn suy ra trên charge | Điều kiện | Cuối? |
|---|---|---|
| `None` | `RefundReservedTotal = 0` | — |
| `RefundOpen` | `RefundReservedTotal > RefundedTotal` (còn yêu cầu đang xử lý) | không |
| `PartiallyRefunded` | `0 < RefundedTotal < Amount` và không còn yêu cầu mở | **không**: còn được yêu cầu hoàn tiếp, tối đa `Amount − RefundReservedTotal` |
| `FullyRefunded` | `RefundedTotal = Amount` | có: mọi yêu cầu mới bị từ chối |

Vòng đời một hàng `Refund` (`RefundStatus`): `Requested → Submitted → Succeeded`; hoặc `→ Failed`; hoặc `Requested → Cancelled` (rút lại trước khi gửi). `Succeeded`, `Failed`, `Cancelled` là cuối của **hàng đó**. `Failed` và `Cancelled` **giải phóng** phần đặt trước (`RefundReservedTotal` giảm), nên có thể tạo yêu cầu mới cho phần còn lại; `Succeeded` làm `RefundedTotal` tăng.

Quy tắc chống trùng và chống hoàn vượt khi có nhiều yêu cầu (chính sách ai được hoàn, bao nhiêu, khi nào vẫn ở D8/D12):

1. **Điều kiện:** chỉ hoàn charge `UnderReview` hoặc `Applied` (không hoàn charge `Pending`/`Applicable`/`Failed`).
2. **Khóa và kiểm dưới khóa:** yêu cầu và xác nhận hoàn đều chạy dưới `ForPaymentTransaction(Provider, ProviderTransactionId của charge)` (thứ tự §4.5); số tiền yêu cầu `≤ Amount − RefundReservedTotal` tính **lại dưới khóa**, cộng CHECK ở cơ sở dữ liệu (§4.2) làm lưới an toàn.
3. **Idempotency:** `RefundRequestKey` (do hành động của Staff sinh, như `Idempotency-Key`) unique; cùng key và cùng `RequestFingerprint` → trả hàng cũ; cùng key khác nội dung → `409`; hai key khác nhau cho cùng số tiền là hai yêu cầu riêng và chỉ lọt qua khi vẫn còn phần chưa đặt trước.
4. **Loại trừ với chốt đơn:** `UnderReview(NoStockLate) → Applied` yêu cầu `RefundReservedTotal = 0`; ngược lại yêu cầu hoàn đầu tiên khiến việc chốt bị từ chối. Hai thao tác đó tuần tự hóa trên cùng charge, một thắng một thua, không cả hai.
5. **Gửi cho cổng:** dùng `RefundRequestKey` làm mã yêu cầu nếu cổng hỗ trợ tính idempotent (`[UNVERIFIED]`); nếu không, truy vấn trạng thái hoàn theo tham chiếu trước khi gửi lại; hoàn thủ công thì `Submitted` nghĩa là đã giao cho Staff thực hiện.
6. **Xác nhận:** `Submitted → Succeeded` chỉ khi cổng (hoặc Staff đối chiếu sao kê) xác nhận đúng số tiền yêu cầu; số khác → hàng ở `Submitted` với `ReviewReason` riêng, tổng không bao giờ vượt `Amount` (CHECK). Xác nhận lặp là no-op.
7. **Sổ:** với charge `Applied`, mỗi hàng `Refund` `Succeeded` đăng một folio `Refund` tham chiếu bút toán `Payment` của đơn, `PostingKey = refund:{RefundRequestKey}`; bộ ghi sổ còn tự chặn tổng hoàn vượt `Payment`. Với charge chưa `Applied`, không có bút toán sổ (§4.8). Số dư chỉ đổi khi hoàn **thành công**, không khi mới yêu cầu.
8. **Hệ quả lên attempt:** attempt `NeedsReview → Cancelled` khi mọi charge của nó `FullyRefunded`.

**Bất biến liên kết:** `Applied` chỉ đạt được từ attempt còn có thể tới `Confirmed` (`Initiated`, `AwaitingPayment`, `Expired`, `NeedsReview`), và đi cùng việc attempt thành `Confirmed` với `ReservationId` được đặt trong **cùng** transaction. Tiền trên attempt `Cancelled`/`Failed` (`AttemptTerminal`) hoặc thu lần hai (`SecondCharge`) **chỉ có thể hoàn**, không bao giờ dựng đơn: cơ học, không dựa vào kỷ luật của Staff. Chốt từ `Cancelled`/`Failed` không được phép (D5 đã chốt, ADR 0012: `AttemptTerminal` chỉ hoàn); muốn đổi phải có chuyển tiếp rõ ràng và quyết định mới.

Một hàm áp tiền duy nhất (`ApplyMoney`) quyết định chuyển tiếp từ **giao dịch**, không từ trạng thái attempt, và là đường chung cho webhook, worker đối soát và Manager đúng Property duyệt chốt lại.

**Reservation:** không thêm trạng thái. `ReservationStatus` hiện chỉ có `Confirmed` và `Cancelled` (`TheBha.Domain/Bookings/ReservationStatus.cs:3-7` `[CODE]`) và vẫn như vậy; đơn online chỉ **tồn tại** sau khi tiền được xác nhận (H1), nên không có đơn "chờ thanh toán" trong Calendar, Arrivals, no-show hay email. Hold của attempt là trạng thái chờ duy nhất.

### 4.5 Transaction và khóa

Nguyên tắc bất biến lấy từ Direct: **không gọi cổng bên trong transaction giữ khóa** (`[DOC]` direct-booking-api: "No provider is called ... inside the transaction"). Mọi bước dưới đây là READ COMMITTED.

| Bước | Transaction? | Khóa (theo thứ tự) | Ghi |
|---|---|---|---|
| A. Tạo attempt | 1 transaction DB | lớp 1 `ForPaymentIdempotency(scope,key)` (namespace riêng, mới) → replay (owner, cửa sổ guest 24 giờ, fingerprint) → công tắc (dừng chung → Property → provider) → `ForPaymentEmailQuota(Property, email chuẩn hóa)` (đếm tối đa 3 attempt còn giữ tồn) → lớp 3 RoomType scope + lớp 4 tồn từng đêm theo `BuildLockPlan` (cùng kế hoạch với Hold/Direct) | hold Active + `PaymentAttempt(Initiated)` |
| B. Tạo phiên ở cổng | **ngoài** transaction | — | gọi cổng với `ProviderReference = attempt` (idempotent phía cổng nếu cổng hỗ trợ) |
| C1. Lưu phiên | 1 transaction ngắn | lớp 1 `ForPaymentAttempt(attemptId)` | luôn lưu `ProviderSessionRef`; chỉ khi attempt còn `Initiated` mới `→ AwaitingPayment`; nếu tiền đã đến trước và attempt đã `Confirmed`/`NeedsReview` thì **không đổi trạng thái** |
| C2. Failed / hủy attempt (hủy hold) | 1 transaction ngắn | `ForPaymentAttempt(attemptId)` **rồi** `ForHoldTransition(holdId)` | attempt `Failed`/`Cancelled` và hủy hold nếu còn `Active`; không có `ForPaymentTransaction` (chưa có hàng tiền); tiền đến đồng thời được tuần tự hóa bởi khóa attempt và thành `AttemptTerminal` |
| D. Chốt khi có tiền (hold có thể đã hết hạn hoặc `Cancelled` do đường nội bộ) | 1 transaction | lớp 1 `ForPaymentAttempt(attemptId)` → `ForPaymentTransaction(Provider, ProviderTransactionId của charge)` (khóa suy ra từ mã giao dịch nên lấy được cả khi hàng chưa tồn tại) → `ForHoldTransition(holdId)` → lớp 3 RoomType + lớp 4 tồn từng đêm → lớp 5 `ForReservationFolio` (lá) | hủy hold nếu còn `Active`; **nếu hold đã hết hạn hoặc `Cancelled`, đi đường tiền-muộn của D5: kiểm tồn lại dưới khóa, còn thì chốt, hết thì `NeedsReview`**; không tính lại giá, `Reservation.CreateDirect` từ snapshot + snapshot hạn hủy, `RoomCharge charge:initial`, `Payment payment:{provider}:{txnId}` (actor `Gateway`), outbox `ReservationConfirmed`, sự kiện lịch/unit, `PaymentTransactions`, `Attempt→Confirmed` |
| E. Yêu cầu / xác nhận hoàn, charge có `AttemptId` | 1 transaction | `ForPaymentAttempt(attemptId)` → `ForPaymentTransaction(Provider, ProviderTransactionId của charge gốc)` → [`ForReservationTransition(reservationId)` nếu chính sách D8/D12 đọc trạng thái đơn] → `ForReservationFolio` (lá, chỉ khi charge `Applied`) | hàng `Refund`, cập nhật `RefundReservedTotal`/`RefundedTotal`, folio `Refund` (charge `Applied`), attempt `NeedsReview → Cancelled` khi `FullyRefunded` |
| F. Yêu cầu / xác nhận hoàn, charge `AttemptId` NULL | 1 transaction | `ForPaymentTransaction(Provider, ProviderTransactionId của charge gốc)` | như E nhưng không đụng attempt; **không lấy khóa attempt** |
| G. Liên kết charge NULL → attempt (Staff) | 1 transaction | `ForPaymentAttempt(attemptId)` → `ForPaymentTransaction(Provider, ProviderTransactionId của charge)` | đặt `AttemptId` một lần |
| H. Worker đối soát | gọi cổng **ngoài** transaction; mỗi kết quả áp qua D/F/G/I (hoặc ghi cờ `ObservedPaidTotal` dưới `ForPaymentAttempt`) | như dòng tương ứng | không giữ khóa nào khi truy vấn cổng |
| I. Chèn charge chưa ghép được attempt (`AttemptId` NULL) | 1 transaction | **chỉ** `ForPaymentTransaction(Provider, ProviderTransactionId)` | hàng `Charge` `UnderReview(UnknownReference)`; không khóa attempt vì chưa có attempt |

- **Định nghĩa khóa:** `ForPaymentAttempt(attemptId)` `[CODE PR15C2]` (xem bullet PR15C2 dưới); và **`ForPaymentTransaction(Provider, ProviderTransactionId)` của `Charge`**, một khóa duy nhất cho mỗi khoản thu, bất biến, suy ra từ danh tính tự nhiên nên lấy được cả khi hàng chưa tồn tại. Mọi đường (Tx D, hoàn, liên kết, chèn charge chưa ghép) dùng đúng công thức này; **hoàn tiền khóa theo charge gốc** (`OriginalTransactionId` → `ProviderTransactionId` của charge), không có khóa riêng cho hàng `Refund` (nó được bảo vệ bởi khóa charge gốc). Không dùng `Id` hàng hay khóa nào khác cho cùng khoản tiền.
- **Khóa quota email `[CODE PR15B2]`:** `ForPaymentEmailQuota(Property, email chuẩn hóa)` do **chỉ** đường tạo attempt (Tx A) lấy, ngay sau khóa idempotency của attempt và công tắc, trước lớp 2–4 (khóa RoomType scope và tồn từng đêm); không đường nào lấy nó sau một khóa booking. Nhóm đếm dùng đúng khóa này (hạ chữ thường bằng C#, không dùng `lower()` của SQL, vì hai bên có thể khác nhau với email không ASCII mà biểu thức email của hệ thống chấp nhận). Đây là chống lạm dụng, không phải đếm đôi tồn.
- **Thứ tự khóa thực sự được đề xuất `[PROPOSED]`:** `ForPaymentAttempt → ForPaymentTransaction → ForHoldTransition / ForReservationTransition → (lớp 2–4) → ForReservationFolio`. Mọi đường ở bảng trên lấy một dãy con theo đúng thứ tự này; không đường nào đảo thứ tự.
- **Khi nào hoàn tiền cần khóa attempt:** mỗi khi charge có `AttemptId` khác NULL, vì hoàn có thể đổi trạng thái liên quan đến attempt (loại trừ với chốt đơn, `NeedsReview → Cancelled`). Quy trình: đọc `AttemptId` **không khóa**; nếu khác NULL thì lấy `ForPaymentAttempt` **trước**, rồi `ForPaymentTransaction`, rồi đọc lại `AttemptId`; nếu khác giá trị đã đọc (đã được liên kết trong lúc chờ) thì rollback và làm lại từ đầu (giới hạn số lần thử). Nếu `AttemptId` NULL thì chỉ lấy `ForPaymentTransaction` và đường đó không bao giờ cần khóa attempt, vì nó không đổi trạng thái attempt; việc liên kết NULL→attempt (dòng G) lấy attempt rồi giao dịch nên không tạo chu trình.
- **Bảo đảm không lấy khóa attempt sau khóa giao dịch:** không có đường nào làm vậy; đường nào phát hiện cần khóa attempt khi đã giữ khóa giao dịch phải rollback và thử lại từ đầu, không được chờ khóa attempt. Khóa giao dịch cũng không bao giờ được lấy sau khóa hold hay khóa đơn.
- **Cancel, no-show, check-in không bao giờ khởi tạo hay xác nhận hoàn tiền trong transaction của chính chúng** (chúng giữ `ForReservationTransition` trước, nên nếu lấy thêm khóa attempt/giao dịch sẽ đảo thứ tự của đường E). Hoàn luôn là đường E hoặc F riêng, do Manager gọi sau; việc cancel/no-show chỉ có thể đặt một dấu hiệu để Manager thấy. T-L1 phủ ca này.
- **Các đường không đổi:** hold-confirm/hủy/đọc công khai chỉ lấy `ForHoldTransition` và đã bị chặn với hold của attempt (§4.1); Direct, thu tiền mặt, hủy, no-show, check-in chỉ lấy các khóa hiện có và không bao giờ lấy khóa attempt/giao dịch, nên khóa attempt/giao dịch luôn đứng trước mọi khóa mà các đường đó giữ. Hoàn trên `Applied` lấy `ForReservationTransition` rồi `ForReservationFolio` cùng thứ tự với đường thu tiền mặt. Không có chu trình nếu mọi đường tôn trọng thứ tự này. Cần test (§6, T-L1). `[NOT RUN]`: chưa chứng minh bằng test.
- **Ghi chú CI (đã đối chiếu log):** timeout advisory lock trên #199 là **run 47335796554, attempt 1**, `Backend tests (shard 4/4)`: `BookingHoldConfirmationApiTests.Cancelling_the_request_releases_its_own_hold_transition_lock`, `System.TimeoutException: The confirmation operation did not release the expected advisory lock.` (attempt 2 thành công sau khi chạy lại job lỗi). **Nguyên nhân chưa rõ.** Run push 47284566158 là lỗi **khác**: `ReservationCheckInTests.Every_400_is_one_fixed_public_message…` thất bại ở `Assert.DoesNotContain` vì chuỗi `007` xuất hiện trong `traceId`, không phải khóa advisory. Thiết kế dựa nhiều vào kỷ luật khóa nên timeout kia (một bước riêng, O4) ~~cần được xem trước PR16~~. *(Cập nhật 2026-12-08: thứ tự "xử lý O4 trước PR16" đã được thay thế bởi ADR 0012 Amendment 1 và không còn là chỉ thị hiện hành; xem ghi chú O4 bên dưới.)*
- **PR15B2 `[EVIDENCE]` — lõi attempt và Tx A đã cài (nội bộ, chưa có HTTP):** `PaymentAttemptCreation`/`PaymentAttemptRead` (Application) kiểm key (một UUID chữ thường, khác rỗng), token guest D10 (base64url **chuẩn tắc** 43 ký tự, đúng 32 byte; trình kiểm tra dùng chung chấp nhận cả ký tự cuối có bit thừa khác 0 nên lõi mã hóa lại và so với đầu vào), owner (phiên hợp lệ **hoặc** token, không trộn) rồi giao `PaymentAttemptStore` (Infrastructure, `public` vì không có `InternalsVisibleTo`; chưa đăng ký DI, PR15C làm). Thứ tự thực tế trong một transaction READ COMMITTED: `ForPaymentIdempotency(scopeHash,keyHash)` → replay (owner đọc lại trên chính hàng, rồi cửa sổ guest `now >= CreatedAtUtc + 24h` trả not-found và không tạo lại tuple, rồi fingerprint) → công tắc (`NotAccepting`, `PropertyNotAllowed`, `ProviderUnavailable`: ba trạng thái riêng, lõi mặc định `OnlinePaymentPolicy.Denied`) → `ForPaymentEmailQuota(Property, email thường)` rồi đếm attempt có hold `Active` chưa hết hạn tại một mốc giờ đọc **sau khi lấy được khóa quota** (mốc đọc sau khóa idempotency chỉ dùng cho cửa sổ replay; một hold hết hạn trong lúc chờ khóa không còn bị đếm, C1) (tối đa 3, guest và account chung xô) → `BuildLockPlan` của Hold/Direct → `BookingOfferEvaluator` → so cả tổng và số phải trả với `PaymentAmountRules` → một hold (không `CustomerAccountId`; hash key, fingerprint, hash bí mật là ba giá trị ngẫu nhiên riêng, không suy từ key, token hay attemptId) và một `PaymentAttempt` cùng một mốc giờ, một `SaveChanges`, commit. Replay đi trước công tắc, quota, giá và tồn. Không gọi provider, không ghi Reservation/Folio/PaymentTransaction/outbox/calendar. **Không có nhánh phục hồi unique violation trên `PaymentAttempts`:** khóa idempotency tuần tự hóa mọi request có thể sinh ra vi phạm đó, nên nếu xảy ra là lỗi cần nổi lên thành exception; thêm nhánh này sau này phải theo mẫu B1 (transaction mới, lấy lại khóa, quyết định lại) và có test ép vi phạm riêng. Khóa quota chỉ do đường tạo attempt lấy và luôn đứng trước khóa tồn nên không tạo chu trình. Hợp đồng nội bộ cho PR15C: `PaymentAttemptCreationStatus` (Created, Replayed, Invalid, Unauthorized, CredentialInvalid, NotFound, AttemptNotFound, Conflict, IdempotencyConflict, PriceChanged, AmountUnsupported, NotAccepting, PropertyNotAllowed, ProviderUnavailable, QuotaExceeded) và `PaymentAttemptView` (không `holdId`, hash hay token). PR15C tự map 503/409/404, bind `Booking:OnlinePayment:PropertyIds` và dựng DTO/chuỗi tiền.
- **PR15C1 `[EVIDENCE]` — biên HTTP đã cài (không có đường tạo; OC tách PR15C thành C1/C2). Lịch sử: phần POST chỉ-cổng dưới đây đã được PR15C2 thay thế, xem bullet kế:** `GET /api/v1/payment-attempts/{attemptId}` đọc qua `PaymentAttemptStore` thật, chỉ cho owner (phiên hợp lệ hoặc `X-Payment-Attempt-Token` trong 24 giờ); thiếu/sai credential, sai owner, id không phải GUID, id không có và guest hết cửa sổ cùng một `404 payment.attempt-not-found`; `checkoutUrl` luôn `null` (chưa có phần dựng link); GET không ghi. `POST /api/v1/payment-attempts` chạy `PaymentAttemptCreation` của B2 (cùng kiểm key, option, số tiền chuỗi nguyên đồng, owner, quy tắc trường của Hold) trên `PaymentAttemptIntakeGate`: store chỉ quyết định cổng, **không** khóa, không transaction, không Hold, không dòng, không gateway, không replay. Thứ tự: validation/credential (400/401) → global stop `503 booking.closed` → ngoài `Booking:OnlinePayment:PropertyIds` `409 payment.online-unavailable` → còn lại `503 payment.provider-unavailable` (kể cả tuple đã có attempt). `OnlinePaymentPolicy.Provider` luôn null ở runtime (provider chỉ có thể đến từ một `IPaymentGateway` đã đăng ký, không bao giờ từ cấu hình); allowlist kiểm tra khi khởi động (GUID khác rỗng, không trùng, không alias). Rate limit riêng `Booking:OnlinePayment:RateLimiting` (mặc định 10/60 s theo địa chỉ kết nối, chỉ POST; `429 payment.rate-limited`), một policy CORS riêng cho **từng** action (Customer origin và credentials; path tạo chỉ quảng bá `POST` với `Content-Type`, `Idempotency-Key`, `X-Payment-Attempt-Token`, `X-CSRF-TOKEN`; path đọc chỉ quảng bá `GET` với `X-Payment-Attempt-Token`, vì trình duyệt có thể cache mọi method mà một path liệt kê) cộng một middleware theo path trả preflight không cấp quyền cho mọi cặp method/path khác, vì policy `customer-web` dùng chung cho phép mọi method và sẽ echo lại (bằng chứng: preflight `GET` trên path tạo từng nhận `Allow-Methods: GET`), `Cache-Control: no-store` cho mọi phản hồi dưới `/api/v1/payment-attempts` kể cả preflight/antiforgery/binding/routing/429. Body không đọc được trả `400 validation.body-invalid` không kèm tên kiểu CLR hay đường dẫn JSON. **Phần còn lại tại thời điểm C1 (PR15C2 đã giao, xem bullet kế):** nối POST với Tx A/B/C1 (`ForPaymentAttempt(attemptId)`, `CheckoutOrigin`/`BuildCheckoutUrl`, cổng giả chỉ trong test), `201`/`200` và `checkoutUrl`, và các mã `payment.price-changed`, `payment.rooms-unavailable`, `payment.pricing-*`, `payment.idempotency-conflict`, `payment.amount-unsupported`, `payment.offer-not-bookable`, `payment.quota-exceeded` cùng `404 booking.selection-not-found` (chưa đạt được ở C1 nên chưa có trong controller).
- **PR15C2 `[EVIDENCE]` — phiên thanh toán qua HTTP đã cài (#207, merge `197155ab1c1329f6758b61570f949f0630dfc4ad`, CI push 47846693024 success 7/7). Owner giữ pilot OFF; trong source của #207, `Booking:OnlinePayment:PropertyIds` mặc định rỗng và ứng dụng không đăng ký checkout provider; cấu hình hiệu lực của môi trường triển khai chưa được xác minh.** "PR15C2" là lát PR, **không phải** bước Tx C2 của bảng trên (hủy attempt/hủy hold): bước đó chưa cài. Đã có: `POST /api/v1/payment-attempts` chạy Tx A (không đổi) → Tx B (gọi cổng **ngoài** transaction và khóa, với `ProviderReference`, số phải trả và hạn đã lưu trên attempt; tối đa một lần gọi cổng mỗi request, không bao giờ tạo reference mới) → Tx C1 (`PaymentAttemptStore.RecordSessionAsync`: một transaction READ COMMITTED ngắn, `ChangeTracker.Clear()`, lấy `ForPaymentAttempt`, **đọc lại hàng và đồng hồ sau khóa**, dùng `RecordSession` của miền: lưu `ProviderSessionRef` một lần, `Initiated → AwaitingPayment` chỉ trước hạn, kết quả muộn làm `Initiated` thành `Expired` mà vẫn giữ ref và không đụng Hold, trạng thái đã tiến xa không bị hạ). `ForPaymentAttempt(Guid)` nằm trong `BookingAdvisoryLockKeys` (`TheBha.Infrastructure/Persistence/BookingHoldCreationStore.cs`), namespace `thebha:payment:attempt:v1:` + `attemptId` dạng "D" chữ thường, băm bằng `HashToInt64`; **mọi đường sau (Tx D, hoàn, liên kết, cancel attempt) phải dùng đúng khóa này cho cùng attempt.** Năng lực cổng là `IPaymentCheckoutGateway : IPaymentGateway` (`CheckoutOrigin`, `BuildCheckoutUrl` thuần, `CreateSessionAsync` idempotent theo `ProviderReference` và cùng tham số); `PaymentCheckoutLinks` chỉ nhận link HTTPS đúng origin của adapter, không userinfo/fragment và bằng link dựng từ ref đã lưu; link không bao giờ được lưu. Provider của `OnlinePaymentPolicy` chỉ lấy từ năng lực đã đăng ký (lazy), nên trong source của #207 ứng dụng không đăng ký checkout provider; cổng giả `FakeCheckoutGateway` chỉ ở assembly test. HTTP: `201` + `Location` tương đối `/api/v1/payment-attempts/{id}` (không dựng từ Host) khi request này tạo cặp và phiên dùng được, `200` cho replay; replay phiên còn hạn vẫn `200` khi cổng đóng; replay `Initiated` chưa có ref tiếp tục Tx B/C1 kể cả khi cổng đóng (không có năng lực → `503 payment.provider-unavailable`); cổng timeout/tạm lỗi/không rõ → `503 payment.session-unavailable`, giữ attempt, Hold và hạn, không `Retry-After`; `now >= ExpiresAtUtc` → `409 payment.attempt-expired`; `Confirmed`/`NeedsReview`/`Cancelled`/`Failed` → `200` snapshot, link `null`, không gọi cổng. GET chỉ trả `checkoutUrl` cho owner khi `AwaitingPayment`, chưa hết hạn, có ref và năng lực cùng provider dựng được link hợp lệ; nếu không thì `null` với `200`, và GET không bao giờ gọi cổng. `PaymentAttemptIntakeGate` đã bị xóa; lý do xung đột (`payment.rooms-unavailable`, `payment.pricing-unavailable`, `payment.pricing-out-of-range`, `payment.offer-not-bookable`) đi từ `BookingOfferEvaluator` dưới dạng giá trị có cấu trúc, không đọc từ thông điệp; chỉ `payment.price-changed` thêm `totalAmount`, `payableAmount` (chuỗi chữ số) và `currencyCode`. Hợp đồng bảo mật C1 (credential, CORS từng path, antiforgery, rate limit, `no-store`, log không lộ) không đổi. **Không có ở đây:** adapter thật, webhook, Tx C2/D, tiền, reservation, folio, outbox, lịch, hoàn tiền, UI, worker.
- **O4 (timeout advisory lock của #199) — trạng thái 2026-12-07: `OPEN`, đã đối chiếu lại với nguồn.** Run `47335796554`, job `Backend tests (shard 4/4)`, hai artifact `backend-test-results-4` (`integration-4.trx`): lượt chạy đầu (artifact `15844136663`) ghi `BookingHoldConfirmationApiTests.Cancelling_the_request_releases_its_own_hold_transition_lock` **Failed sau 00:00:12.4292224** với `System.TimeoutException : The confirmation operation did not release the expected advisory lock.`; lượt chạy lại (artifact `15844872263`) ghi **Passed sau 00:00:00.3004028**, và run kết thúc `success` ở attempt 2 trên cùng head PR (`e5d7982a`). File test có cùng blob `fc283f83e79032ae6e3b374293b5aa970555209f` tại merge #199 (`f3f4bbb8`) và tại merge #207 (`197155ab`). Các Hold store có thay đổi từ #199 (theo tiêu đề commit: `227f1e0` guard PR15A, `d3103f1` kiểm lại owner/guard ở nhánh phục hồi unique violation của confirm, `f6506ad` PR15B1, `369af10` PR15B2, `e32bcfc` PR15C2 thêm khóa attempt), nhưng đó là guard Hold của payment attempt, phục hồi và định nghĩa khóa; **chưa tìm thấy commit hoặc phân tích nguyên nhân nào xác nhận đã sửa O4**, và chưa đọc từng diff để loại trừ ảnh hưởng tới ca này. Một lần chạy lại xanh không phân biệt được lỗi harness, tải CI hay lỗi vòng đời transaction/connection. **[Lịch sử, kế hoạch tại thời điểm 2026-12-07; đã được thay thế ngày 2026-12-08, không còn là chỉ thị hiện hành. PR16 không phụ thuộc vào việc xử lý O4 trước: xem mục "Cập nhật O4 và rủi ro payment — 2026-12-08" ngay dưới và ADR 0012 Amendment 1.]** ~~Bước kế là một work item riêng (MEP O4, từ SHA mới sau khi tài liệu này merge và CI xanh): chạy ca đó và ca cùng nhóm trên PostgreSQL 18.3 cô lập và trong ngữ cảnh shard, đối chiếu thời điểm client hủy với thời điểm backend rollback và nhả khóa; chỉ sửa nguyên nhân đã xác định, kèm bằng chứng đỏ/xanh; nếu không tái hiện được thì ghi số lần chạy và điều kiện.~~ ~~**PR16 chưa được cấp MEP khi O4 còn mở.**~~ **[Đã thay thế ngày 2026-12-08, xem ADR 0012 Amendment 1.]**
- **Cập nhật O4 và rủi ro payment — 2026-12-08 (không có rủi ro nào được sửa hay đóng).** **O4 vẫn `OPEN` — `ROOT_CAUSE_UNPROVEN`.** Hai lần timeout lịch sử: run `47335796554` (#199) và run `47955528714` (push của merge #208), đều ở `BookingHoldConfirmationApiTests.Cancelling_the_request_releases_its_own_hold_transition_lock`. #209 (merge `74d95a60799d4ed82249fb744b044c89dab1eab6`) chỉ **đồng bộ test**: huỷ request khi backend của nó đã chờ khóa inventory của blocker. CI xanh và một lượt đo cục bộ trên baseline đó (PostgreSQL 18.3 cô lập; 10 lượt timeline, 5 lượt của chính method) **không tái hiện được lỗi**; đây là bằng chứng kiểm thử, không giải thích được hai timeout lịch sử. **Payment `500/500` vẫn `OPEN` — `CI_CAUSE_UNCONFIRMED`:** `PaymentAttemptHttpTests`, ca tạo đồng thời cùng key, run `47976760896` attempt 1. Một probe cục bộ từng ghi nhận lỗi MVC trước action nhưng log gốc đã mất và CI không có exception phía server để nối hai sự kiện. #210 (merge `4e4d6f7ac3e3ed17ffe7bdd578816d5beae532b7`) thêm collector vào ca đó; collector chưa chạy trên một lần fail thật. **Ngoại lệ (ADR 0012 Amendment 1):** PR16 chỉ được phát triển và kiểm thử với cổng giả, trong môi trường cô lập, dữ liệu tổng hợp; pilot vẫn tắt; nhà cung cấp thật, merchant onboarding, triển khai ra môi trường thật và rollout cần quyết định riêng của Owner. Nếu O4 hoặc payment `500/500` tái diễn, hoặc bất kỳ gate bắt buộc nào fail, work item PR16 dừng và báo OC trước khi tiếp tục; giữ attempt đầu, giữ timeline huỷ/rollback/nhả khóa (O4) hoặc output collector đã lọc (payment); không tự rerun hay bỏ gate.
- **Cùng nguồn tồn với Direct/Hold:** không đổi công thức; hold của attempt đếm qua `LoadActiveHoldDemandAsync` như hold thường; đơn đếm qua unit `Committed`. Trong bước D hold bị hủy **trước** khi kiểm tồn, nên không đếm đôi.
- **Kiểm tồn ở bước D** dùng chính các loader/giới hạn bán của bộ đánh giá, tách thành hàm "chỉ kiểm tồn" (S1 §3.3 đã đề xuất tách tương tự) — thay đổi mã dùng chung, nằm ở PR16 và phải có test hồi quy cho Direct/Hold.

### 4.6 Xác minh thanh toán, chống xử lý trùng, sự kiện sai

1. **Tiếp nhận:** `POST /api/v1/payments/webhooks/{provider}` đọc **thân thô**, để adapter xác thực chữ ký (header hoặc trường trong thân tùy cổng). Chữ ký sai → `4xx`, không ghi, không lộ lý do chi tiết. Hợp lệ → chèn `PaymentProviderEvents` (unique `(Provider, ProviderEventId)`; trùng = đã nhận, trả `2xx`) và **commit trước khi trả 2xx**. Endpoint không bị rate limit theo địa chỉ (địa chỉ cổng dùng chung) mà theo chữ ký và kích thước thân.
2. **Không tin riêng thông báo:** xử lý luôn **truy vấn server của cổng** (C5) cho giao dịch liên quan và chỉ dùng kết quả truy vấn: trạng thái đã trả; mã tham chiếu, số tiền và tiền tệ được đối chiếu với attempt (`ProviderReference`, `PayableAmount`, `VND`); merchant/kênh được xác minh riêng là đúng cho giao dịch (vị trí dữ liệu merchant thuộc thiết kế PR16). Sai bất kỳ điều nào → `NeedsReview`, không chốt, không hoàn tự động.
3. **Redirect trình duyệt chỉ báo cho UI:** trang return chỉ đọc `GET /api/v1/payment-attempts/{id}` (chủ sở hữu bằng token/phiên). Nó không đổi trạng thái. Worker đối soát quét theo **giao dịch**, không chỉ attempt `AwaitingPayment`: (i) attempt `Initiated`/`AwaitingPayment` gần hoặc quá hạn; (ii) giao dịch `Pending`/`Applicable`/`UnderReview` còn dở; (iii) attempt đã `Expired`/`Cancelled`/`Failed` trong **cửa sổ tra cứu chủ động 7 × 24 giờ UTC từ `ExpiresAtUtc`** (D5, ADR 0012; thời hạn cổng còn cho tra cứu theo tham chiếu là `[UNVERIFIED]`), để bắt tiền đến muộn. Cửa sổ giới hạn việc **tra cứu chủ động** và quyết định cách **phân loại** khoản thu theo thời điểm phát hiện lần đầu (bảng bên dưới, bất kể kênh); webhook vẫn được tiếp nhận và khoản thu đã xác minh vẫn được ghi nhận ngoài cửa sổ. Ngoài cửa sổ hoặc khi mất webhook của khoản thu thứ hai, đối soát ở mục 7 là đường **bổ sung**.
4. **Chống trùng ba lớp:** (i) unique sự kiện cổng; (ii) unique `(Provider, ProviderTransactionId, Kind)` trên `PaymentTransactions` (khi mã có), và `RefundRequestKey` cho hoàn; (iii) `PostingKey = payment:{provider}:{txnId}` unique trên sổ. Xử lý lại cùng giao dịch trả đúng kết quả cũ (no-op).
5. **Thứ tự:** hàm chuyển đơn điệu theo thứ hạng cho cả attempt và `Disposition`; "thất bại" đến sau "thành công" bị bỏ qua và ghi; "thành công" đến sau `Expired`/`Cancelled`/`Failed` không bao giờ bị bỏ: nó đi vào bảng quy tắc dưới.
6. **Quy tắc `ApplyMoney` cho một giao dịch thu đã xác minh** (dưới khóa `ForPaymentAttempt` rồi các khóa của Tx D; **chỉ nhánh đủ điều kiện mới có thể tạo đơn và `Payment` đầu tiên; xử lý lặp không tạo bản ghi thứ hai**). Với hai dòng `Expired`, tiêu chí thời gian là **thời điểm phát hiện khoản thu lần đầu** (không phải lúc webhook được gửi lại; cách ghi nhận mốc này do MEP PR16 quy định), bất kể kênh; khoản đã xử lý theo dòng idempotency bên dưới:

| Tiền đến khi | Hành động | Không được làm |
|---|---|---|
| attempt `Initiated`/`AwaitingPayment`, khớp | Tx D → `Applied`, attempt `Confirmed` | — |
| attempt `Initiated`, **trước khi lưu phiên** | như dòng trên (tham chiếu đã có từ Tx A); Tx C1 sau đó không hạ trạng thái | tạo attempt/đơn thứ hai |
| attempt `Expired`, khoản thu **lần đầu được phát hiện trước** `ExpiresAtUtc` + 168 giờ (trong cửa sổ) | D5: kiểm kỳ lưu trú và tồn dưới khóa Tx D; còn đủ điều kiện → `Applied`; **hết phòng** → `UnderReview(NoStockLate)` và attempt `NeedsReview`; kỳ lưu trú không còn đủ điều kiện vì **lý do khác** → **không tự động chốt**, cách phân loại để MEP PR16 chốt | chốt khi không kiểm tồn |
| attempt `Expired`, khoản thu **lần đầu được phát hiện tại hoặc sau** `ExpiresAtUtc` + 168 giờ, **bất kể kênh** (webhook, tra cứu cổng, báo cáo đối soát mục 7, đối soát thủ công) và **kể cả khi vẫn còn phòng** | `UnderReview(OutsideWindow)`; **chỉ hoàn** (D5 đã chốt, ADR 0012: cửa sổ 7 × 24 giờ UTC từ `ExpiresAtUtc`); không dựng đơn, không `Payment` trên sổ | dựng đơn, đăng sổ |
| attempt `Cancelled` hoặc `Failed`, **kể cả ngoài cửa sổ** | `UnderReview(AttemptTerminal)`; **chỉ hoàn** (D8) | dựng đơn, đăng sổ, đổi trạng thái attempt |
| attempt `Confirmed` và giao dịch **khác** giao dịch đã `Applied` (thu lần hai) | `UnderReview(SecondCharge)`; hoàn theo D8 | đơn thứ hai, `Payment` thứ hai (khóa `payment:{provider}:{txnId}` cũng không được dùng cho giao dịch này) |
| cùng `ProviderTransactionId` đã `Applied` hoặc đã xử lý | no-op trả kết quả cũ | bất kỳ ghi mới |
| sai số tiền/tiền tệ/merchant/mã tham chiếu | `UnderReview(Mismatch)`; sự kiện lưu làm bằng chứng | chốt, hoàn tự động |
| không ghép được attempt nào | giao dịch với `AttemptId` NULL + `UnderReview(UnknownReference)` | bỏ qua |

Mọi giao dịch thu đã xác minh đều được ghi vào `PaymentTransactions` **trước** mọi quyết định, nên tiền không bao giờ chỉ tồn tại trong bộ nhớ hay log; chỉ giao dịch chốt attempt mới có `Payment` trên sổ.
7. **Đối soát khoản thu ngoài cửa sổ tra cứu và khoản thu thứ hai mất webhook** (đều đi qua `ApplyMoney`, không bao giờ dựng đơn hay `Payment` thứ hai):
   - **Hậu kiểm sau khi `Confirmed`:** trong cửa sổ N ngày, worker truy vấn cổng theo `ProviderReference` của attempt `Confirmed` và so với các `Charge` đã biết. (a) Nếu cổng **liệt kê giao dịch** và có mã lạ → chèn hàng `Charge` `UnderReview(SecondCharge)` qua đường I/D (danh tính là mã giao dịch, nên chạy lại là no-op). (b) Nếu cổng **chỉ trả tổng đã thu** và tổng đó lớn hơn Σ `Charge` đã biết → **không tạo hàng tiền**: chỉ đặt cờ `PaymentAttempts.ObservedPaidTotal` (chỉ tăng) và đưa attempt vào hàng đợi Staff "cần định danh khoản thu". Hàng `Charge` duy nhất chỉ được tạo khi biết mã giao dịch thật (từ báo cáo cổng hoặc Staff nhập mã từ bảng điều khiển của cổng), nên một khoản tiền không bao giờ có hai hàng; cờ tắt khi Σ `Charge` đã biết ≥ `ObservedPaidTotal`. Phụ thuộc khả năng của cổng (`[UNVERIFIED]`).
   - **Báo cáo/đối soát của cổng (C8), nhập mỗi ngày:** mỗi dòng ghép theo `(Provider, ProviderTransactionId)`; dòng đã có hàng `Charge` → no-op. Dòng chưa có hàng → áp **bảng `ApplyMoney`** theo attempt ghép được qua `ProviderReference` (attempt còn `Initiated`/`AwaitingPayment` hoặc `Expired` trong cửa sổ có thể đi tới Tx D và `Applied`); **chỉ những dòng bảng đó không áp được** mới thành `UnderReview`, với lý do đúng như bảng `ApplyMoney` (bảng là nguồn duy nhất của danh sách lý do). Đây là đường **bổ sung** để bắt khoản thu muộn ngoài cửa sổ (webhook vẫn được tiếp nhận và khoản thu đã xác minh vẫn được ghi nhận ngoài cửa sổ; một khoản **lần đầu được phát hiện** tại hoặc sau mốc cuối qua bất kỳ kênh nào, kể cả webhook, đi vào `OutsideWindow` theo bảng `ApplyMoney`); nhập lại cùng báo cáo là no-op nhờ unique mã giao dịch.
   - **Điều kiện nghiệm thu:** nhà cung cấp phải có ít nhất một trong hai (truy vấn theo tham chiếu ngoài cửa sổ, hoặc báo cáo đối soát), nếu không không có kiểm soát tự động cho các khoản này: chỉ còn đối soát thủ công hằng ngày của Manager với sao kê/bảng điều khiển của cổng, và PR17 không được nghiệm thu khi chưa chọn rõ (D9). Cửa sổ N = 7 × 24 giờ do OC chốt (D5, ADR 0012) là tham số nghiệp vụ của The BHA; khả năng truy vấn/đối soát của cổng thật vẫn phải xác nhận khi chọn nhà cung cấp (D9). Xử lý hoàn theo D8 (PR18), hủy/no-show đơn đã thu theo D12.

### 4.7 Luồng

**Thành công**

```mermaid
sequenceDiagram
    participant W as Customer_Web
    participant A as API
    participant DB as PostgreSQL
    participant G as Cổng thanh toán
    W->>A: POST /payment-attempts (Idempotency-Key, token, option, expected amounts)
    A->>DB: [Tx A] khóa → định giá → hold Active + Attempt(Initiated)
    A->>G: tạo phiên (ref = attempt) — ngoài transaction
    A->>DB: [Tx C1] Attempt = AwaitingPayment, lưu ProviderSessionRef
    A-->>W: 201 + Location tương đối {attemptId, status, currencyCode, totalAmount, payableAmount, expiresAtUtc, checkoutUrl}
    Note over W,G: Từ đây trở xuống là luồng đề xuất của PR16, chưa cài
    W->>G: redirect, khách trả tiền
    G->>A: webhook (chữ ký)
    A->>DB: lưu sự kiện (idempotent), commit
    A-->>G: 2xx
    A->>G: truy vấn trạng thái (server-to-server)
    A->>DB: [Tx D] hủy hold → kiểm tồn → đơn Direct + RoomCharge + Payment + outbox + lịch → Confirmed
    W->>A: GET /payment-attempts/{id} (poll) → Confirmed, đề xuất PR16: thêm reservationId (DTO do C2 giao chưa có trường này)
```

**Đã giao ở PR15C2 `[CODE]` (#207):** từ `POST /payment-attempts` đến `[Tx C1]` (Tx A, gọi cổng ngoài transaction, Tx C1) và `GET /payment-attempts/{id}` với `checkoutUrl`; cổng chỉ là cổng giả trong test. **Chưa có `[PROPOSED]` (PR16 trở đi):** webhook, truy vấn trạng thái, Tx D, đối soát, hết hạn bằng worker. Mã trả về: `201`/`200`/`409`/`503` theo bullet PR15C2 ở §4.5.

**Luồng cần phục hồi**

| Tình huống | Trạng thái/điều kiện | Người xử lý | Retry và chống trùng |
|---|---|---|---|
| Mất phản hồi tạo attempt | Attempt đã có (`Initiated` hoặc `AwaitingPayment`) | Khách (client gửi lại **nguyên request**) | Cùng `Idempotency-Key`, body và credential → replay: `200` **khi replay thành công**, cùng attempt; `checkoutUrl` chỉ có khi dùng được (`AwaitingPayment`, chưa hết hạn, có ref, năng lực cùng provider); lệch body → 409; không tạo hold thứ hai. **PR15C2 `[CODE]`:** attempt hết hạn → `409 payment.attempt-expired`; lỗi phiên → `503 payment.session-unavailable` |
| Cổng tạo phiên timeout | `Initiated`, kết quả không biết | Hệ thống | Gọi lại với cùng `ProviderReference`; nếu cổng không idempotent thì truy vấn theo tham chiếu trước; quá TTL → `Expired`, hold hết hạn. **PR15C2 `[CODE]`:** `503 payment.session-unavailable`, giữ attempt/Hold/hạn; client gửi lại cùng key, body và credential, và nhận `200` khi replay thành công; `now >= ExpiresAtUtc` → `409 payment.attempt-expired` |
| Mất thông báo cổng | `AwaitingPayment`, tiền đã trả | Worker đối soát | Truy vấn cổng trước và sau `ExpiresAtUtc`; cùng đường xử lý idempotent như webhook |
| Hết TTL, chưa trả | `Expired` | Hệ thống | Hold tự nhả; không đơn, không sổ |
| Tiền đến muộn | attempt `Expired`, trong cửa sổ 7 × 24 giờ UTC, + giao dịch hợp lệ | Hệ thống (D5); Manager đúng Property nếu `NoStockLate` | Bước D dưới khóa: còn đủ điều kiện → `Applied`; hết phòng → `UnderReview(NoStockLate)` và attempt `NeedsReview` để xử lý (Manager duyệt chốt lại nếu còn phòng và `RefundReservedTotal = 0`, hoặc hoàn theo D8); lý do khác không còn đủ điều kiện → không tự động chốt, phân loại ở MEP PR16 |
| Tiền đến trước khi lưu phiên cổng | attempt `Initiated` | Hệ thống | Tham chiếu có từ Tx A nên ghép được; chốt như `AwaitingPayment`; Tx C1 chỉ lưu `ProviderSessionRef`, không hạ trạng thái |
| Tiền đến sau khi attempt `Cancelled`/`Failed` (kể cả ngoài cửa sổ) | giao dịch `UnderReview(AttemptTerminal)` | Manager đúng Property (khởi tạo hoàn, D8) | Không dựng đơn, không `Payment` sổ; worker quét trong cửa sổ tra cứu, webhook và ghi nhận khoản thu đã xác minh vẫn chạy ngoài cửa sổ; chỉ hoàn |
| Khoản thu thứ hai sau khi attempt đã `Confirmed` | giao dịch khác, `UnderReview(SecondCharge)` | Manager đúng Property (khởi tạo hoàn, D8) | Không đơn/`Payment` thứ hai; hoàn ở mức giao dịch; cùng giao dịch lặp lại là no-op |
| Khoản thu thứ hai **mất webhook** | chưa có hàng nào | Worker hậu kiểm (§4.6 mục 7) hoặc báo cáo cổng | Cổng liệt kê giao dịch → hàng `UnderReview(SecondCharge)` đúng một lần (unique mã giao dịch); cổng chỉ có tổng → cờ `ObservedPaidTotal` trên attempt, hàng tạo khi biết mã giao dịch; chạy lại là no-op |
| Tiền muộn **ngoài cửa sổ tra cứu** | chưa có hàng, attempt `Expired`, khoản thu lần đầu được phát hiện tại hoặc sau `ExpiresAtUtc` + 168 giờ | Kênh phát hiện đầu tiên bất kỳ: webhook, tra cứu cổng, báo cáo đối soát của cổng hoặc Manager đối soát thủ công | Hàng `UnderReview(OutsideWindow)`; chỉ hoàn; không dựng đơn, kể cả khi còn phòng; gửi lại cùng giao dịch là no-op (không phân loại lại) (attempt `Cancelled`/`Failed` luôn là `AttemptTerminal`, dòng trên) |
| Yêu cầu hoàn lặp / đồng thời / thất bại / hoàn một phần | charge `UnderReview` hoặc `Applied` | Manager | `RefundRequestKey` chống trùng; tổng đặt trước `≤ Amount` dưới khóa; `Failed`/`Cancelled` giải phóng phần đặt trước; `PartiallyRefunded` còn hoàn tiếp được; `FullyRefunded` mới cuối (§4.4) |
| Không ghép được attempt | giao dịch `AttemptId` NULL | Manager/Owner | `UnderReview(UnknownReference)`; điều tra bằng `ProviderReference`; không bỏ qua |
| Đã nhận tiền nhưng không chốt được phòng | giao dịch `UnderReview` (attempt `NeedsReview`) | Manager đúng Property (khởi tạo hoàn, D8) | Không tự hoàn; hoàn ghi ở mức giao dịch: `PaymentTransactions(Kind=Refund)` tham chiếu **giao dịch thu gốc** (`OriginalTransactionId`) và lý do; chưa có reservation nên **không có** bút toán sổ (xem §4.8) |
| Cổng trả sai số tiền/tiền tệ/merchant | `NeedsReview` | Manager/Owner | Không chốt; sự kiện lưu làm bằng chứng |
| Khách hủy ở trang cổng | `Cancelled` | — | Hold hủy; không sổ |
| Hủy/hoàn sau khi đã `Confirmed` | đơn `Confirmed`, giao dịch `Applied` | Manager | D8/D12; hàng `Refund` tham chiếu giao dịch gốc; khi `Succeeded` mới đăng folio `Refund` tham chiếu bút toán `Payment` của đơn (writer chặn quota) |
| Đối soát cuối ngày | `PaymentTransactions` so với báo cáo cổng | Manager/Owner | `GatewayFee` đăng sau; chỉ đăng folio `GatewayFee` khi giao dịch `Applied` |

### 4.8 Sổ, số dư và Staff

- **Khi nào ghi `Payment`:** chỉ trong Tx D, cùng transaction tạo đơn, actor `Gateway`, `OccurredAtUtc` = thời điểm cổng xác nhận. Không có `Payment` trước đó; khoản tiền chưa chốt chỉ ở `PaymentTransactions`, không xuất hiện trong số dư nào (S1 §2.6 đã đặt nguyên tắc này).
- **Khách đã trả, phí cổng, số dư còn thu:** `C = ΣPayment − ΣRefund` là tiền khách đã trả; `GatewayFee` (đăng sau, có tham chiếu `Payment`) **không** vào `B`; `B = R − C` là phần còn thu, tức **khoản phải thu trừ khoản cọc thực đã ghi**. Với cọc, `B = R − tổng tiền Payment đã ghi`; khi cọc được làm tròn lên (D3) thì `B ≤ 70%·R` và có thể thấp hơn một vài đồng, nên không được hiển thị hay kiểm thử như "đúng 70%". Trả toàn phần ⇒ `B = 0`.
- **Staff thu phần còn lại:** không đổi mã. Manager đọc số dư (PR13A/C) và thu tiền mặt (PR13B/D) vì đơn là `Direct`; cash từ chối khi `B ≤ 0`.
- **Hoàn tiền khi chưa có reservation:** sổ gắn `ReservationId` và `Refund` buộc tham chiếu một bút toán `Payment` đã có (`FolioEntry.cs:96-100`; `FolioPostingStore.cs:68-86`), nên khi chưa có `Payment` trên sổ thì **không đăng folio `Refund`**. Hoàn được theo dõi hoàn toàn ở `PaymentTransactions(Kind=Refund)` với `OriginalTransactionId` là giao dịch thu gốc (§4.2). Chỉ giao dịch `Applied` mới có thêm folio `Refund` tham chiếu bút toán `Payment`, và chỉ khi hàng hoàn `Succeeded` (vòng đời và quy tắc ở §4.4). Bảng phục hồi §4.7 dùng đúng quy ước này.
- **Quyền:** attempt thuộc đúng một chủ sở hữu như Direct; Staff chỉ thấy/xử lý `NeedsReview` và hoàn tiền với quyền mới `Manager`-only theo từng Property (mẫu ADR 0007; cần amendment khi PR18 thêm quyền).

### 4.9 Tác động lên chức năng hiện có

| Chức năng | Tác động |
|---|---|
| PayAtProperty | Không đổi. Đường `POST /api/v1/reservations` và nút hiện có giữ nguyên |
| Thu tiền mặt | Không đổi; chỉ còn phần còn lại sau cọc |
| Self-cancel (khách) | Hiện không chạm sổ. Với đơn đã thu online phải đổi: D12 đã chốt (ADR 0012) — `canSelfCancel=false` và chặn cả endpoint self-cancel, khách liên hệ cơ sở, Manager đúng Property xử lý; thay đổi hợp đồng ở PR16 |
| No-show | Không chạm sổ; D8 đã chốt: tại/sau cutoff hoặc no-show áp điều khoản cơ sở đã công bố cho đơn đó, thiếu căn cứ thì xử lý thủ công có lý do; transaction chỉ ghi nhận trạng thái và nhu cầu xử lý hoàn (D12); chỉ Manager đúng Property ghi `Refund` (PR18) |
| Hủy bởi Staff | Cùng D8/D12. Transaction hủy chỉ ghi nhận trạng thái và nhu cầu xử lý. Nếu đủ điều kiện hoàn theo D8, Manager đúng Property khởi tạo quy trình hoàn riêng. |
| Email xác nhận | Dùng lại `ReservationConfirmed`; template hiện chỉ có `totalAmount` (`BookingConfirmationEmail.cs:81`) và nội dung "trả tại quầy" **chưa kiểm** → `[UNVERIFIED]`, phải rà ở PR16/17 để thể hiện đã thu/còn thu |
| Calendar | Không đổi: đơn chỉ xuất hiện khi `Confirmed` |
| Rollback | Xem §4.10 |

### 4.10 Công tắc và rollback `[PROPOSED]`

Nguyên tắc: **dừng tiền mới, không bao giờ dừng ghi nhận tiền đã nhận.**

| Công tắc (mặc định tắt/rỗng; không đặt trong file cấu hình đã commit) | Dừng | Không dừng |
|---|---|---|
| `Booking:OnlinePayment:PropertyIds` (rỗng = tắt) | Attempt **mới** của Property không có trong cấu hình hiệu lực của gate (`409 payment.online-unavailable`; sau gate dừng chung, trước gate provider) | Replay attempt và đọc trạng thái (đã cài ở PR15C2); webhook, đối soát, xử lý attempt đang mở và hoàn tiền là thiết kế PR16/PR18 `[PROPOSED]` |
| `Booking:AcceptingNewReservations=false` (có sẵn) | Attempt mới (`503 booking.closed`), Hold mới, Direct mới | Attempt đang `AwaitingPayment` được chốt (giống Hold Active vẫn confirm `[EVIDENCE #199]` S4) |
| `Booking:OnlinePayment:Refunds` (mới, PR18) | Khởi tạo hoàn tiền mới | Ghi nhận hoàn tiền đã thực hiện |
| `Booking:OnlinePayment:WebhookProcessing` | **Không có công tắc tắt**: tắt đồng nghĩa với tiền đã nhận không được ghi. Chỉ có `ReconciliationWorker` bật/tắt riêng | — |

Pilot tắt = không attempt nào được tạo; Customer_Web giữ nút "Thanh toán hoặc đặt cọc" ở trạng thái vô hiệu như hiện nay (cần công tắc build riêng khi bật UI, cùng kiểu `NEXT_PUBLIC_DIRECT_BOOKING_PROPERTY_IDS`, PR17). Rollback ứng dụng xuống dưới bản PR14 khi còn hàng `PaymentAttempts` cần cùng quy trình như `Down` của PR05: từ chối khi còn dữ liệu.

## 5. Các lát PR14–PR18 `[PROPOSED]`

Tên và phạm vi gốc của PR14–PR18 **chưa xác minh** (§1.3); đây là đề xuất theo thứ tự phụ thuộc. Mỗi lát nhỏ hơn hoặc gần 400 dòng nếu tách UI/Admin khỏi backend.

| Lát | Scope | Acceptance (rút gọn) | Test | Điểm dừng | Chặn bởi |
|---|---|---|---|---|---|
| **PR14** nền miền + schema (chia **PR14A** miền + port, **PR14B** persistence + migration) | Ba bảng §4.2 (migration cộng thêm, `Down` từ chối khi còn dữ liệu), máy trạng thái attempt, hàm tính `PayableAmount`, port `IPaymentGateway` (chỉ interface), không route, không công tắc bật | Máy trạng thái chỉ tiến; công thức cọc cố định bằng test; CHECK/unique chặn dữ liệu sai; đơn cũ không đổi (checksum như S1 C1) | Unit (trạng thái, làm tròn, biên `Total`), persistence PG thật (ràng buộc, migration up/down) | Dừng sau schema+miền; không tạo attempt nào | không còn quyết định mở chặn (D1–D4, D11 đã chốt) |
| **PR15** (chia theo OC; **A** [đã merge]: guard ba route Hold, chốt D10 và tên công tắc; **B1** [đã merge]: guard ba nhánh replay của route tạo Hold công khai; **B2** [lát này]: lõi attempt nội bộ (owner, idempotency, quota, Tx A ghi hold nội bộ cùng attempt, rollback nguyên tử), không HTTP; **C**: `POST/GET` HTTP, binding, rate limit, CORS, OpenAPI, cổng giả ngoài transaction, lưu phiên, replay `checkoutUrl`, phục hồi mất phản hồi, runbook; mỗi lát sau chỉ bắt đầu khi OC cấp baseline mới) API tạo attempt (cổng giả) | `POST/GET /api/v1/payment-attempts`, hold Active + attempt trong Tx A/C, cổng giả trong test, chặn confirm/cancel/đọc công khai hold của attempt, rate limit riêng, công tắc `Booking:OnlinePayment:PropertyIds` | Replay/conflict/price-changed; một hold + một attempt; không gọi cổng trong transaction; confirm/cancel/đọc hold công khai bị từ chối | Integration PG: song song cùng khóa, hai khách tranh phòng cuối (attempt vs Direct vs Hold vs attempt), expiry biên, pilot tắt | Dừng khi chưa có xử lý tiền về | D10 (đã chốt) |
| **PR16** chốt, hết hạn, đối soát | Webhook inbox, xác minh server, Tx D (đơn + sổ + email + lịch), tiền muộn (D5), `NeedsReview`, worker đối soát, đặt `canSelfCancel=false` **và chặn endpoint self-cancel** cho đơn đã thu online (D12), ghi nhận nhu cầu xử lý hoàn khi hủy/no-show (D8/D12; không thực thi hoàn), tách hàm kiểm tồn dùng chung | Không bao giờ có `Payment` mà thiếu đơn hoặc ngược lại; sai thứ tự/sai số tiền xử lý đúng; một email, một sổ, một sự kiện lịch | Integration: trùng sự kiện, sai chữ ký, sai amount/currency/merchant, mất thông báo + đối soát, hết tồn sau hạn, rollback giữa các câu lệnh, thứ tự khóa, hồi quy Direct/Hold | Dừng trước nhà cung cấp thật | ~~O4~~ → ADR 0012 Amendment 1 (2026-12-08): chỉ phát triển và kiểm thử với cổng giả trong môi trường cô lập, pilot tắt; O4 và payment `500/500` vẫn `OPEN`, dừng nếu tái diễn hoặc gate fail; chỉ bắt đầu sau khi PR tài liệu được merge, CI push xanh 7/7 trên đúng merge SHA và OC cấp MEP PR16 riêng (D5, D8, D12 đã chốt, ADR 0012) |
| **PR17** adapter thật + UI | Adapter của nhà cung cấp được Owner chọn (sandbox/contract test ngoài CI), cấu hình secret ngoài repo, Customer_Web: chọn Full/Cọc, chuyển hướng, trang return (poll), `/paydone` hiển thị đã thu/còn thu; công tắc build UI | Contract test chạy với sandbox/thử có kiểm soát; UI chỉ tin `GET attempt`; không lộ khóa/token; nhà cung cấp có ít nhất một đường đối soát ngoài cửa sổ (truy vấn theo tham chiếu hoặc báo cáo), nếu không thì BLOCKED | Contract test adapter, frontend test (controller như `directBookingFlowController`), duyệt bằng trình duyệt trên stack cô lập | Dừng trước rollout | D6 (từng kênh), D9 (entitlement); D7 đã chốt (a): §2.3 |
| **PR18** hoàn tiền, đối soát, Staff | Thực thi hoàn tiền (Manager đúng Property, D8), `GatewayFee`, báo cáo đối soát, hàng đợi `NeedsReview` trong Admin, quyền Manager mới (amendment ADR 0007), runbook và diễn tập | `Refund` ≤ `Payment`; hoàn không tạo trùng; báo cáo khớp sổ | Integration + diễn tập cô lập kiểu #199 | Dừng; rollout là bước riêng | D7 (D8 và D12 đã chốt, ADR 0012) |

Không lát nào được bật pilot. Rollout Riverside và merchant onboarding là các bước riêng sau PR18.

## 6. Ma trận test `[PROPOSED]` (`[NOT RUN]`, trừ các ca miền của PR14A ghi ở §4.2a; T-M1 và các ràng buộc cơ sở dữ liệu của §4.2a thuộc PR14B, đã có test; các ca ở **lõi nội bộ** của PR15B2 ghi ngay dưới)

**PR15B2 `[EVIDENCE]` (PostgreSQL, gọi thẳng lõi, chưa qua HTTP):** `PaymentAttemptCoreTests` phủ T-R1 và T-R2 (replay, conflict theo từng trường), T-R3 (replay sau khi giá đổi, bán hết, công tắc đóng, quota đầy), T-H1 trên hold do Tx A tạo (kèm ca đối chứng xóa attempt thì cùng token đọc được), phần lõi của T-K2 và T-P1 (trạng thái `NotAccepting`, `PropertyNotAllowed`, `ProviderUnavailable`), cùng owner isolation, token/key chuẩn tắc, cửa sổ guest 24 giờ tại −1 giây và đúng mốc, hold đúng 15 phút, snapshot và làm tròn, quota (3 attempt, không phân biệt hoa thường kể cả email không ASCII, hết hạn tại −1 giây và đúng mốc), rollback trước commit rồi retry, độc lập bí mật của hold. `PaymentAttemptCoreRaceTests` phủ T-C1 và T-C2 (cùng key; hai key tranh slot quota cuối; attempt/attempt, attempt/Direct, attempt/Hold tranh phòng cuối, cả hai thứ tự) bằng tín hiệu `pg_locks` của đúng khóa advisory, không dùng sleep. Các ca HTTP, rate limit và gateway thuộc PR15C.
**PR15C1 `[EVIDENCE]` (PostgreSQL, qua host thật):** `PaymentAttemptHttpTests` (42 ca) phủ GET của owner (khách và tài khoản; chỉ các trường công khai, tiền là chuỗi, GET không ghi), một 404 giống hệt cho mọi ca không phải owner và cửa sổ 24 giờ, phiên hỏng/credential trộn bị từ chối chứ không hạ thành guest, mỗi header đúng một lần (lặp dòng và nối dấu phẩy), `X-Booking-Access-Token`/query/body không phải credential, body không đọc được không lộ chi tiết framework, tiền và option chặt, mã quy tắc trường, thứ tự cổng và POST hợp lệ vẫn bị `503` không ghi gì (kể cả tuple của attempt đã có), allowlist sai làm host không khởi động, antiforgery, CORS (preflight của mỗi path liệt kê chính xác method và header của riêng path đó; ca âm GET/path tạo, POST/path đọc, DELETE/PUT/PATCH/HEAD, header ngoài danh sách và origin lạ assert theo `Allow-Origin`/`Allow-Methods`/`Allow-Headers` chứ không theo status 204), rate limit thật 10/60 (429 không ghi gì, GET vẫn mở), `no-store` mọi dạng phản hồi kể cả 500 đã làm sạch, OpenAPI, và không token/key nào lọt vào log.

**PR15C2 `[EVIDENCE]` (PostgreSQL 18.3, qua host thật, cổng giả chỉ trong test):** `PaymentAttemptSessionHttpTests` (22 method), `PaymentAttemptSessionStoreTests` (7 ca Tx C1) và `PaymentCheckoutLinksTests` (32 ca unit); theo chênh lệch bộ test so với baseline là +63 ca integration và +32 ca unit. Phủ: `201` với `Location` tương đối kể cả Host giả mạo; replay khi cổng đóng; thứ tự cổng và trường hợp ứng dụng không đăng ký năng lực cổng; ma trận lỗi cổng trước/sau khi có phiên × không khả dụng/timeout/hủy; hủy request giữa lúc gọi cổng không bị đổi thành đáp án; hai request cùng key (một lần cổng logic) và ref thứ hai bị từ chối; kết quả muộn làm `Expired` mà không đụng Hold; biên hạn (−1 giây, đúng hạn); `Initiated` đúng hạn không gọi cổng; trạng thái tiến xa trong lúc Tx B (`Failed`, `NeedsReview`, `Confirmed`) không bị hạ; đáp án bị giả mạo; cổng của provider khác, origin sai, không có năng lực; replay `Initiated` khi mọi cổng đóng và giá đã đổi (không định giá lại); owner phiên khác guest/phiên khác/phiên+token đều là cùng 404 như id lạ; các từ chối thật (`price-changed` kèm số, `selection-not-found`, `amount-unsupported`, `pricing-unavailable`, `rooms-unavailable`, `idempotency-conflict`, quota `429`); log không lộ ref/link/key/token; OpenAPI (`Location`, `nullable`). Cổng giả đo từ kết nối thứ hai: 0 advisory lock và 0 transaction mở lúc gọi cổng. Mutation: bỏ `ChangeTracker.Clear()` trong Tx C1 làm test bản sao cũ đỏ. Bộ test đầy đủ tại head PR `b23e2640`: 1.069 unit và 2.537 integration pass; CI PR 47840193880 7/7 và CI push 47846693024 7/7. **`[NOT RUN]`:** cổng thật, webhook, Tx D, hoàn tiền, UI.

| ID | Ca | Kỳ vọng | PR |
|---|---|---|---|
| T-R1 | Replay cùng key, body và credential | `200` khi replay thành công; cùng attempt; cùng `checkoutUrl` chỉ khi dùng được (`AwaitingPayment`, chưa hết hạn, có ref, năng lực cùng provider); không hold/hàng mới | PR15 |
| T-R2 | Cùng key khác body, khác option | `409 payment.idempotency-conflict` | PR15 |
| T-R3 | Replay sau khi giá đổi, hết phòng, công tắc tắt | Vẫn `200` khi replay thành công (replay trả trước công tắc/định giá, như Direct); attempt đã hết hạn → `409 payment.attempt-expired`; lỗi phiên → `503 payment.session-unavailable`; replay `Initiated` chưa có ref cần năng lực cổng | PR15 |
| T-C1 | Hai request song song cùng key | Một tạo, một replay | PR15 |
| T-C2 | Hai khách tranh phòng cuối: attempt/attempt, attempt/Direct, attempt/Hold | Đúng một thắng; không đếm đôi | PR15 |
| T-C3 | Webhook trùng song song | Một `Payment`, một đơn, một email, một sự kiện lịch | PR16 |
| T-L1 | Từng cặp đường chạy đồng thời: Tx D, C2 (Failed/hủy hold), hoàn trên charge `Applied`, hoàn trên charge `AttemptId` NULL, liên kết NULL→attempt, chèn charge chưa ghép (I), hold-confirm/hủy/đọc công khai, Direct, thu tiền mặt, hủy/no-show/check-in (kể cả khẳng định chúng không lấy khóa attempt/giao dịch hay tự khởi tạo hoàn) | Không deadlock trong 100 lần lặp xen kẽ; nhật ký lấy khóa trong test (nếu thêm được mà không đổi hành vi sản xuất) không bao giờ thấy khóa attempt sau khóa giao dịch, hay khóa giao dịch sau khóa hold/đơn; hai đường cùng một khoản tiền luôn tranh **cùng một khóa** | PR16, PR18 |
| T-H1 | Confirm, cancel và đọc hold của attempt qua route công khai (token đoán, tài khoản đăng nhập bất kỳ) | Bị từ chối; hold không đổi trạng thái; tồn giữ nguyên tới hạn | PR15 |
| T-H2 | **Hold** bị hủy hoặc hết hạn khi tiền về (đường nội bộ), attempt còn có thể chốt | Đi đường tiền-muộn D5 trong cửa sổ: còn đủ điều kiện và còn phòng → charge `Applied`, attempt `Confirmed`; hết phòng → charge `UnderReview(NoStockLate)`, attempt `NeedsReview`, không đơn, không folio `Payment`; lý do khác → không tự động chốt (MEP PR16 phân loại); không `Payment` mồ côi. Attempt đã `Cancelled`/`Failed` là `AttemptTerminal` (ca riêng, T-V5), không thuộc ca này | PR16 |
| T-V1 | Sai chữ ký; thân bị sửa | Không ghi gì; không lộ lý do | PR16 |
| T-V2 | Khoản thu đã xác minh, **đã liên kết được với attempt** (fixture attempt `AwaitingPayment`), nhưng có trường không khớp (amount, currency hoặc merchant) | Charge `UnderReview(Mismatch)`, attempt chuyển `NeedsReview`; không đơn, không folio `Payment`, không tự động hoàn. Khoản không ghép được attempt thuộc T-V7 | PR16 |
| T-V3 | "Thất bại" đến sau "thành công"; "thành công" đến trước khi lưu phiên | Trạng thái đơn điệu đúng; Tx C1 không hạ `Confirmed` | PR16 |
| T-V5 | Tiền đến khi attempt `Cancelled`/`Failed`, **trong cửa sổ và ngoài cửa sổ** | Charge `UnderReview(AttemptTerminal)`; attempt giữ nguyên trạng thái; không đơn, không `Payment` sổ | PR16 |
| T-V6 | Khoản thu thứ hai (giao dịch khác) sau `Confirmed`; cùng giao dịch lặp lại | Thứ nhất: `UnderReview(SecondCharge)`, không đơn/`Payment` mới; thứ hai: no-op | PR16 |
| T-V7 | Khoản thu đã xác minh **không ghép được attempt** | `AttemptId` NULL, charge `UnderReview(UnknownReference)`; không đơn, không `Payment` sổ | PR16 |
| T-V8 | Khoản thu thứ hai **không có webhook** trên attempt `Confirmed`: (a) cổng giả liệt kê thêm giao dịch; (b) cổng giả chỉ tăng tổng đã thu, rồi báo cáo sau đó có mã giao dịch thật | (a) một hàng `UnderReview(SecondCharge)`, chạy lại là no-op; (b) chỉ cờ `ObservedPaidTotal`, rồi đúng **một** hàng khi biết mã; không bao giờ hai hàng cho một khoản tiền; không đơn/`Payment` thứ hai | PR16 |
| T-V9 | Khoản thu muộn **đã ghép** với attempt `Expired`, **phát hiện lần đầu tại hoặc sau mốc cuối cửa sổ tra cứu**, chỉ có trong báo cáo đối soát | Charge `UnderReview(OutsideWindow)`; chỉ hoàn; nhập lại báo cáo là no-op. Dòng báo cáo **không ghép được** attempt thuộc T-V7 (`UnknownReference`) | PR16, PR18 |
| T-V10 | **Webhook là kênh phát hiện đầu tiên**, đúng mốc `ExpiresAtUtc` + 168 giờ hoặc sau mốc, attempt `Expired`, **còn phòng** | `UnderReview(OutsideWindow)`; không đơn, không `Payment` trên sổ; khoản thu vẫn được xác minh và ghi nhận. Trước mốc 1 giây: chốt nếu đủ điều kiện D5. Gửi lại cùng giao dịch là no-op, không phân loại lại | PR16 |
| T-F4 | Hoàn khi chưa có reservation; hoàn khi đã `Applied` | Chỉ hàng `Refund` ở mức giao dịch / thêm folio `Refund` tham chiếu `Payment` khi `Succeeded`; Σ hoàn ≤ charge gốc | PR18 |
| T-F5 | Nhiều yêu cầu hoàn trên một charge: song song; cùng key cùng nội dung; cùng key khác nội dung; tổng vượt phần còn lại | Một hàng (replay) / `409` / từ chối khi vượt; `RefundReservedTotal ≤ Amount` (CHECK) và bằng Σ hàng; không hoàn vượt kể cả song song | PR18 |
| T-F6 | Hoàn một phần, rồi thất bại/hủy một yêu cầu, rồi hoàn phần còn lại | `Failed`/`Cancelled` giải phóng phần đặt trước; `PartiallyRefunded` không phải cuối; `FullyRefunded` chỉ khi `RefundedTotal = Amount`, sau đó mọi yêu cầu bị từ chối | PR18 |
| T-F7 | Yêu cầu hoàn mở trên `UnderReview(NoStockLate)` rồi Manager đúng Property duyệt chốt, và ngược lại, đồng thời | Chốt bị từ chối khi `RefundReservedTotal > 0`; một thắng một thua, không cả hai | PR16, PR18 |
| T-V4 | Mất thông báo (mất webhook), khoản thu đã xác minh | Worker đối soát đưa khoản thu qua `ApplyMoney`, cùng đường như webhook; chỉ chốt nếu đủ điều kiện (attempt còn chốt được, trong cửa sổ nếu `Expired`, còn phòng); các nhánh còn lại theo bảng `ApplyMoney` | PR16 |
| T-X1 | Khoản thu hợp lệ được phát hiện lúc `ExpiresAtUtc − 1s`, **đúng `ExpiresAtUtc`** và `+ 1s` | `−1s`: Hold còn hiệu lực, khoản thu hợp lệ chốt theo luồng bình thường. Đúng mốc và sau mốc (`now >= ExpiresAtUtc`): Hold hết hiệu lực, đi qua quy tắc D5 (kiểm lại điều kiện kỳ lưu trú và tồn dưới khóa Tx D). Biên 168 giờ từ `ExpiresAtUtc` kiểm riêng ở T-V9/T-V10 | PR16 |
| T-X2 | Khoản thu hợp lệ phát hiện trong cửa sổ D5 (attempt `Expired`): còn phòng / hết phòng | Kiểm lại điều kiện kỳ lưu trú và tồn dưới khóa Tx D. Đủ điều kiện và còn phòng → charge `Applied`, attempt `Confirmed`. Hết phòng → charge `UnderReview(NoStockLate)`, attempt `NeedsReview`; không đơn, không folio `Payment` | PR16 |
| T-X3 | Khoản thu đã xác minh, phát hiện trong cửa sổ, **còn phòng nhưng không chốt được vì kỳ lưu trú không còn đủ điều kiện do lý do khác** | Vẫn ghi nhận khoản thu; không tự động chốt; không đơn, không folio `Payment`. Phân loại charge và trạng thái attempt để MEP PR16 chốt | PR16 |
| T-B1 | Rollback ở từng câu lệnh của Tx D (đơn, sổ, outbox, lịch) | Không `Payment` mồ côi, không đơn thiếu `RoomCharge` | PR16 |
| T-K1 | Cutoff hủy của khách | Snapshot `CancellationCutoffUtc` đúng giờ Property như Direct | PR16 |
| T-K2 | `AcceptingNewReservations=false` giữa chừng | Attempt mới 503; attempt đang chờ vẫn chốt | PR15/16 |
| T-P1 | Gate chặn attempt mới theo cấu hình hiệu lực (allowlist rỗng, hoặc Property ngoài allowlist) | Attempt mới `409`; replay và GET vẫn chạy (PR15C2); webhook/đối soát vẫn chạy (thiết kế PR16) | PR15/16 |
| T-F1 | Cọc rồi Manager thu phần còn lại, gồm tổng có làm tròn (ví dụ tổng không chia hết cho 10) | `B = R − cọc thực ghi` → 0 (không giả định 70%); cash từ chối khi `B ≤ 0` | PR16 |
| T-F2 | Trả toàn phần | `B = 0`; không có hành động thu | PR16 |
| T-F3 | Hoàn > khoản đã thu; hoàn hai lần cùng key | Quota chặn; no-op | PR18 |
| T-S1 | Self-cancel/no-show/hủy Staff với đơn đã thu | Theo D8/D12; không im lặng giữ tiền | PR16/18 |
| T-M1 | Migration up/down, đơn cũ | Checksum cũ đúng; `Down` từ chối khi còn dữ liệu (ở **từng** trong ba bảng) | PR14B (đã có test: `PaymentFoundationMigrationTests`) |
| T-A1 | Rate limit tạo attempt, giới hạn số attempt đang mở theo địa chỉ/email | Chặn tích tồn; 429 không ghi gì | PR15 |
| T-E1 | Email xác nhận cho đơn online | Một email; nội dung phản ánh đã thu/còn thu | PR16/17 |

## 7. Bằng chứng, giả định, và những gì phải chứng minh sau

**Bằng chứng hiện có:** mã tại baseline (các `path:line` ở §1, đã mở và đọc trong phiên này); runbook Direct, PayAtProperty, quản lý đặt phòng, email outbox; báo cáo diễn tập #199 (D6 rate limit, S4 Hold khi tắt nhận đơn mới, C5/N1 hủy và no-show không chạm sổ); tài liệu chính thức Stripe/payOS (§3.2).

**Giả định có điều kiện (mỗi giả định kèm điều làm nó sai):**

1. Hold của attempt có thể bị hủy rồi dựng đơn Direct trong cùng transaction mà không đếm đôi — sai nếu `Hold.Cancel` hoặc bộ loader hành xử khác trong cùng transaction (test T-C2, T-L1).
2. Hold hết hạn thụ động đủ cho giữ tồn (không cần job) — sai nếu có đường đọc tồn nào bỏ qua `ExpiresAtUtc` (đã đọc loader chính; chưa duyệt mọi đường).
3. Hold của attempt không tới được qua route công khai nào (confirm, cancel, đọc): do không gắn tài khoản và token không lộ, cộng điều kiện từ chối — sai nếu có đường thứ tư vào hold hoặc nếu hold của attempt vô tình gắn `CustomerAccountId` (T-H1).
4. Nhà cung cấp được chọn cung cấp C3–C5, C9 và ít nhất một đường đối soát ngoài cửa sổ (truy vấn theo tham chiếu hoặc báo cáo, C8) — chưa xác minh với bất kỳ merchant nào (D9).
5. Nội dung email "trả tại quầy" cần sửa — chưa mở template (`[UNVERIFIED]`).
6. Không có consumer **nhóm B** (chỉ chấp nhận `Direct`) nào ngoài §1.2, và các consumer nhóm A không có điều kiện nguồn nào khác — dựa trên `grep ReservationSource` và đọc từng điểm trong lát này, chưa có test tổng hợp.

**Phải chứng minh sau (không thể trong lát docs-only):** toàn bộ ma trận §6; adapter thật chống sandbox/hộp cát của nhà cung cấp; hành vi sau proxy thật (rate limit, địa chỉ cổng, IP allow-list nếu có); webhook thật tới endpoint công khai; tải; diễn tập cô lập kiểu #199 cho nhánh online; kiểm pháp lý/thuế/hóa đơn.

**NOT RUN trong lát này:** mọi kiểm chứng runtime (không chạy test, không dựng stack, không gọi cổng, không tạo tài khoản merchant, không giao dịch thật). VNPay: tài liệu chính thức không đọc được (HTTP 403).

## 8. Chỉ mục nguồn

- Mã: `TheBha.Infrastructure/Persistence/{DirectReservationCreationStore,FolioPostingStore,StaffCashPaymentStore,PhysicalCapacityDataLoader,AdvisoryLockCoordinator,BookingHoldCreationStore}.cs`, `TheBha.Domain/Bookings/{InventoryHold,FolioEntry,ReservationBalance,BookingPromotionApplication,BookingHoldStatus}.cs`, `TheBha.Application/Bookings/FolioPosting.cs`, các store trong §1.2.
- Tài liệu: `docs/design/BHA-CHECKOUT-001-S1-booking-foundation.md` (§1–3), `docs/reports/BHA-CHECKOUT-001-riverside-pilot-rehearsal.md`, `docs/runbooks/BHA-CHECKOUT-001-{direct-booking-api,customer-pay-at-property,reservation-management,transactional-email-outbox}.md`, `docs/ADR/0005…0007`, `docs/governance/{RULES,WORKFLOW}.md`.
- Chính thức (đọc ngày 2026-12-04): `docs.stripe.com/payments/checkout`, `…/webhooks`, `…/refunds`, `…/currencies`, `…/api/payment_intents/retrieve`; `payos.vn/docs/`, `…/api`, `…/checkout`, `…/tich-hop-webhook/kiem-tra-du-lieu-voi-signature`, `…/moi-truong-test`, `…/cau-hoi-thuong-gap`; `sandbox.vnpayment.vn/apis/docs/` (403, không đọc được).
