# BHA-CHECKOUT-001-PILOT-RIVERSIDE-REHEARSAL — completion report

`BHA-CHECKOUT-001-PILOT-RIVERSIDE-REHEARSAL` · implementer CLAUDE · reviewer CODEX_READ_ONLY (Owner invokes) · 2026-12-04

> **This is an isolated rehearsal on synthetic data. It is not a pilot, not a production deployment, and not a certification that the pilot is ready.** Whether to switch the pilot on, for which Property and when, is the Owner's decision. Nothing in this report turns any setting on anywhere.

## 1. Identity

| | |
|---|---|
| Branch | `docs/bha-checkout-001-riverside-pilot-rehearsal` (created in the single checkout) |
| Baseline | `35a3c8e9f91624d92128cf07f54ee7490e6854aa` = `origin/develop` (PR #198 merged; CI run 47319721854), 0 ahead / 0 behind at start and at the end |
| Change | Documentation only: this report and one worklog entry. No production code, test code, schema, appsettings, CI, deploy script or existing runbook was touched. |
| Out of scope (not rehearsed) | EarlyCheckIn and fees, refunds and ledger corrections, QR/card/online payment, a real pilot, a real deploy, real e-mail, real money |

## 2. Verdict of the rehearsal

**35 cases: 35 PASS, 0 FAIL.** No product defect was found and no runtime change was needed, so `diagnosing-bugs` was not triggered. Section 7 lists what this rehearsal did **not** run and what the Owner still has to settle before anyone could enable a real pilot. The rehearsal verdict (the flows behave as the runbooks say on this baseline) is separate from the rollout decision (not made here).

## 3. Mode and setup

| | |
|---|---|
| Mode | Isolated local stack, loopback only. No production system, no real mail provider, no real data, no real credentials. |
| Source | `TheBha.Api` Release build of the baseline commit; `Customer_Web` and `Admin_Web` production builds (`next start`) of the same commit. |
| Database | PostgreSQL 18.3 in a throw-away Docker container on a private port, with the repository's Riverside demo seed (BHA Riverside, synthetic RoomTypes, rooms and rate plan). Not a copy of any real database. |
| Tooling | .NET SDK 8.0.423, Node v22.23.2, Google Chrome 158 driven by Playwright (system Chrome), mkcert CA for local HTTPS. |
| Transport | Customer_Web and Admin_Web talked to the API **directly** over HTTPS (the "direct" mode). The Admin_Web same-origin proxy mode was not re-run here (PR13D covered both). |
| Mail | A local Resend-shaped HTTP sink on loopback (Development-only `Email:Outbox:Resend` base-URL override). Every "e-mail" is a request to the sink; the sink records recipients, subject and whether the body carried a management link — never the link itself. |
| Staff | Synthetic accounts created by the API's own Staff CLI: a Manager and a FrontDesk of Riverside, and a Manager of another Property. Passwords stayed in scratch files that were deleted. |
| Gates (all default off, switched on only in the stack) | `Booking:DirectCheckout:PropertyIds`, `Booking:ConfirmationEmail`, `Email:Outbox` dispatch and worker, `Booking:ReservationManagement:SelfCancel` and `ArrivalRequests`, `Booking:Arrivals`, `Booking:NoShow`, `Booking:Cancellation`, `Booking:Folio:PropertyIds` (read) and `Booking:Folio:CashPaymentPropertyIds` (write), and for the reminder cases `Booking:NoShowReminders` (worker, delivery, Admin origin). Riverside only; a second Property stayed outside the pilot lists. |
| Property clock | Asia/Ho_Chi_Minh. Check-in time 14:00, no-show deadline 22:00 on the check-in date (Riverside seed). |
| Controlled clock | The cases that depend on 22:00, 14:00 and the cancellation cutoff ran with a `LD_PRELOAD` shim that shifts the **API process's** realtime clock only. It was checked through the HTTP `Date` header before use (e.g. real 11:42 GMT answered as 15:10 GMT). The database `now()`, the sink, the browsers and the test scripts keep the real clock. Staff sessions were re-created after each shift. |

Time points actually used (Asia/Ho_Chi_Minh, real clock unless marked): C1–C5, F1–F3, M1–M3, D1–D6 ran at 18:3x–18:5x on 2026-12-04; **shifted clock:** N1/N3 2026-12-04 22:10, N4 22:35, T1/T2 2026-12-05 13:50, T3/T4 14:05, R1 2026-12-05 22:03–22:12, R2 22:15–22:22, S1–S4 22:30–22:44.

## 4. Cases

How to read the evidence: everything below was **directly observed in this run** against the real API and a real PostgreSQL, unless a line says otherwise. "UI (browser)" means Playwright drove the production Customer_Web or Admin_Web page; "API" means the same HTTP endpoint the UI calls was driven by a script with the same headers (fixtures and negative matrices). Nothing here is inference except where the sections after the table say so.

| Case | What | Result | Driven through |
|---|---|---|---|
| D1 | Direct PayAtProperty booking through Customer_Web UI | **PASS** | UI (browser) |
| D2 | Same request replayed (same key, token, body) | **PASS** | API |
| D3 | Same key with another body; wrong expected price | **PASS** | API |
| D4 | Property outside the pilot cannot be booked directly | **PASS** | API |
| D5 | Confirmation mail fan-out (sink only) | **PASS** | UI booking + mail sink |
| D6 | Direct rate limit (10 per 60 s per address) | **PASS** | API |
| M1a | Guest opens the management link from the sink | **PASS** | UI (browser) |
| M1b | Guest updates the estimated arrival (UI) | **PASS** | UI (browser) |
| M1c | Management link is single use | **PASS** | API |
| M2a | Guest sends AfterHoursArrival (UI) | **PASS** | UI (browser) |
| M3a | FrontDesk reads the queue but cannot decide; Manager of another Property can do neither | **PASS** | API |
| M3b | Manager of the Property approves the after-hours request (Admin UI); FrontDesk sees it read-only | **PASS** | UI (browser) |
| M3c | Decision replay and the opposite decision | **PASS** | API |
| C1 | Check-in by FrontDesk after the check-in time (14:00 Asia/Ho_Chi_Minh; clock 18:4x real) | **PASS** | API |
| C2 | After check-in: no-show and self-cancel are refused | **PASS** | API |
| C3 | No-show before the 22:00 deadline, and by FrontDesk / other-Property Manager | **PASS** | API |
| C4 | Self-cancel of a same-day booking after the stored cutoff (14:00 Property time on the check-in date) | **PASS** | API |
| C5 | Self-cancel of tomorrow's booking before the cutoff | **PASS** | API |
| N1 | No-show at 22:10 Asia/Ho_Chi_Minh (controlled clock): deadline 22:00 passed, no extension | **PASS** | API · shifted API clock |
| N2 | No-show replay and effects on stock | **PASS** | API |
| N3 | No-show before the APPROVED extension (22:30) although the base deadline (22:00) passed | **PASS** | API · shifted API clock |
| N4 | No-show after the approved extension (clock 22:35) on an ASSIGNED booking | **PASS** | API · shifted API clock |
| T1 | Check-in before the check-in time (clock 2026-12-05 13:50, check-in time 14:00) | **PASS** | API · shifted API clock |
| T2 | Self-cancel just before the cutoff (clock 2026-12-05 13:50; stored cutoff 2026-12-05 07:00:00+00) | **PASS** | API · shifted API clock |
| T3 | Check-in after the check-in time (clock 2026-12-05 14:05) | **PASS** | API · shifted API clock |
| T4 | Self-cancel after the cutoff (clock 2026-12-05 14:05; cutoff 2026-12-05 07:00:00+00) | **PASS** | API · shifted API clock |
| F1 | Manager reads the balance, records part, then the remainder (Admin UI) | **PASS** | UI (browser) |
| F2 | Answer lost after commit, same-tab reload, reconcile with the same key (Admin UI) | **PASS** | UI (browser) |
| F3 | Cash and balance: role, Property and input matrix (nothing written by any refusal) | **PASS** | API |
| R1 | No-show reminder digest (PR11F) through the mail sink, 8 due bookings (7 from yesterday + 1 today) at Asia/Ho_Chi_Minh 22:03-22:12 (controlled clock) | **PASS** | API · shifted API clock |
| R2 | Reminder gates off: producer and delivery stop | **PASS** | API · shifted API clock |
| S1 | Direct and cash-write gates off (restart), read gates on | **PASS** | API |
| S2 | Existing bookings after the switch-off | **PASS** | API |
| S3 | A guest retry of an already-committed booking after Direct was switched off | **PASS** | API |
| S4 | Booking:AcceptingNewReservations=false (global stop for NEW Holds and NEW Direct) | **PASS** | API |


### 4.1 Evidence per case

**D1 — Direct PayAtProperty booking through Customer_Web UI** — PASS
- Expected: 1 POST 201; 1 Confirmed Direct reservation, 1 RoomCharge = total, 0 Payment, balance = total, 1 ReservationConfirmed event
- Actual (direct observation, this run): status=Confirmed source=Direct total=1000000.00 charges=1 payments=0 events=1 units=1/1 committed nights=1

**D2 — Same request replayed (same key, token, body)** — PASS
- Expected: 201 then 200 with the same reservation; no new reservation, charge, unit, event, delivery, calendar row or mail
- Actual (direct observation, this run): first=201 replay=200 same=true deltaAfterReplay={} createdDelta={"reservations":1,"charges":1,"units":1,"nights":1,"confirmedEvents":1,"deliveries":3,"calendar":1,"calendarRows":1,"sinkAccepted":3}

**D3 — Same key with another body; wrong expected price** — PASS
- Expected: 409 reservation.idempotency-conflict; 409 reservation.price-changed with the new quote; nothing written
- Actual (direct observation, this run): conflict=409/"reservation.idempotency-conflict" priceChanged=409/reservation.price-changed quoteTotal=1000000

**D4 — Property outside the pilot cannot be booked directly** — PASS
- Expected: 409 checkout.direct-unavailable; nothing written
- Actual (direct observation, this run): status=409 code=checkout.direct-unavailable deltaAllRefusals={}

**D5 — Confirmation mail fan-out (sink only)** — PASS
- Expected: guest mail with manage link + one mail per configured Property recipient without link; 3 deliveries Accepted; links never recorded
- Actual (direct observation, this run): deliveries=booking-confirmation.guest:Accepted,booking-confirmation.staff:Accepted,booking-confirmation.staff:Accepted sink=mgr-r-notify:link=false,desk-r-notify:link=false,ui-guest:link=true

**D6 — Direct rate limit (10 per 60 s per address)** — PASS
- Expected: POSTs beyond the window are 429 booking.rate-limited and write nothing
- Actual (direct observation, this run): 9 fixture POSTs answered 429 straight after 10 POSTs in the window; the Reservations table held exactly the 5 rows of the 201 answers (probe, D1, D2, EXT, STD) when counted, so the 429s wrote no row; repeated on the second batch (3 more 429 at ~8 s spacing, again no row)
- Note: default PermitLimit 10 / WindowSeconds 60 per connection address; refusals count toward the window. Operational: bulk fixture or desk-side batch creation needs pacing; Customer_Web guests share the address only behind a proxy (forwarded headers trusted only from the configured proxy).

**M1a — Guest opens the management link from the sink** — PASS
- Expected: link exchanged once (200), fragment removed from the address, page shows this booking Confirmed, total and balance due equal
- Actual (direct observation, this run): status="Đã xác nhận" total=1.000.000 ₫ balance=1.000.000 ₫ fragmentGone=true calls=GET /api/v1/reservations/{id}/manage 401 ; POST /api/v1/reservations/{id}/manage/exchange 200 ; GET /api/v1/reservations/{id}/manage 200 ; GET /api/v1/reservations/{id}/manage/arrival-requests/after-hours 200
- Note: link secret never recorded

**M1b — Guest updates the estimated arrival (UI)** — PASS
- Expected: ETA stored for this booking only: 20:30 on the check-in date in Asia/Ho_Chi_Minh; page shows it
- Actual (direct observation, this run): page="Giờ đến đã lưu: 4 thg 12, 2026 lúc 20:30 (giờ Asia/Ho_Chi_Minh)" db=["2026-12-04","20:30:00","Asia/Ho_Chi_Minh"] timeInputs=2

**M1c — Management link is single use** — PASS
- Expected: a second exchange of the same secret is 401 reservation.manage-link-invalid
- Actual (direct observation, this run): status=401 code=reservation.manage-link-invalid

**M2a — Guest sends AfterHoursArrival (UI)** — PASS
- Expected: one Pending AfterHoursArrival request at 22:30 Property time; page shows it Pending; nothing else changes
- Actual (direct observation, this run): uiStatus=Pending rows=[["AfterHoursArrival","2026-12-04","22:30:00","Pending"]] calls=GET /api/v1/reservations/{id}/manage/arrival-requests/after-hours 200 ; POST /api/v1/reservations/{id}/manage/arrival-requests 201

**M3a — FrontDesk reads the queue but cannot decide; Manager of another Property can do neither** — PASS
- Expected: FrontDesk GET 200 (request visible) and decision 403; other-Property Manager GET 403 and decision 403; request still Pending, booking unchanged
- Actual (direct observation, this run): desk GET=200 sees=true desk POST=403; mgr-o GET=403 POST=403; status=Pending extendedUntil=null

**M3b — Manager of the Property approves the after-hours request (Admin UI); FrontDesk sees it read-only** — PASS
- Expected: UI: FrontDesk has readonly note and no approve button; Manager approve -> POST decision 200; request Approved; booking deadline extended to the requested instant (22:30 local = 15:30Z); nothing else in the booking changes
- Actual (direct observation, this run): deskUi={"readonly":1,"approveBtn":0} decisionCalls=POST 200 request=["Approved","2026-12-04 15:30:00+00","t","<id>"] extendedUntil=2026-12-04 15:30:00+00 status=Confirmed unitsCommitted=1 charges=1 payments=0 deltaGlobal={}

**M3c — Decision replay and the opposite decision** — PASS
- Expected: same decision -> 200 replayed:true and nothing written; opposite decision -> 409
- Actual (direct observation, this run): replay=200 replayed=true opposite=409 extendedUnchanged=true

**C1 — Check-in by FrontDesk after the check-in time (14:00 Asia/Ho_Chi_Minh; clock 18:4x real)** — PASS
- Expected: 200 recorded; replay 200 replayed:true with the original time even with a stale version; other-Property Manager refused; no folio, unit or stock change
- Actual (direct observation, this run): state=200/Confirmed v=921; otherProperty=403; first=200 replayed=false; replay=200 replayed=true sameTime=true; db checkedIn=true charges=1 payments=0 committed=1

**C2 — After check-in: no-show and self-cancel are refused** — PASS
- Expected: 409 for the no-show; 409 reservation.not-cancellable for the guest; booking stays Confirmed/checked in
- Actual (direct observation, this run): noShow=409 selfCancel=409/reservation.not-cancellable status=Confirmed

**C3 — No-show before the 22:00 deadline, and by FrontDesk / other-Property Manager** — PASS
- Expected: Manager 409 (deadline not reached); FrontDesk 403; other-Property Manager 403 or 404; booking unchanged
- Actual (direct observation, this run): manager=409 desk=403 otherProperty=403 status=Confirmed noShow=false committed=1

**C4 — Self-cancel of a same-day booking after the stored cutoff (14:00 Property time on the check-in date)** — PASS
- Expected: 409 reservation.not-cancellable; booking stays Confirmed with its unit
- Actual (direct observation, this run): status=409/reservation.not-cancellable db=Confirmed/1

**C5 — Self-cancel of tomorrow's booking before the cutoff** — PASS
- Expected: canSelfCancel=true; 204; Cancelled; unit released (committed -1); no fee or folio entry; no extra mail; replay 204 writes nothing; one Calendar event
- Actual (direct observation, this run): canSelfCancel=true first=204 replay=204 status=Cancelled committedUnits 1->0; RT stock tomorrow 3->2; charges 1->1 payments 0; calendar +1; sink +0

**N1 — No-show at 22:10 Asia/Ho_Chi_Minh (controlled clock): deadline 22:00 passed, no extension** — PASS
- Expected: Manager: stale version 409, blank reason 400, then 200 NoShow; a second call with the same version answers 200 (whether it wrote again was not measured); charge kept (no refund or fee entry), unit and stock handled by the rule
- Actual (direct observation, this run): clock=22:10; stale=409; blank=400; ok=200/{"reservationId":"<id>","outcome":"NoShow","noShowAtUtc":"2026-12-04T15:10:23.89828+00:0; again=200; status Confirmed->Cancelled noShow=true; units committed 1->0; 2BR stock 6->5; charges 1 payments 0; sink +0

**N2 — No-show replay and effects on stock** — PASS
- Expected: second call with the same expectedVersion: 200 or 409; the booking cannot be checked in afterwards (self-cancel afterwards was not tried)
- Actual (direct observation, this run): again=200; checkInAttempt=409

**N3 — No-show before the APPROVED extension (22:30) although the base deadline (22:00) passed** — PASS
- Expected: 409 until 22:30; FrontDesk 403; booking unchanged
- Actual (direct observation, this run): manager at 22:10=409; frontdesk=403; status=Confirmed noShow=false; committed=1

**N4 — No-show after the approved extension (clock 22:35) on an ASSIGNED booking** — PASS
- Expected: 200 NoShow once 22:30 has passed; Cancelled+noShow; unit released; the room segment is no longer Effective; charge kept, no Payment
- Actual (direct observation, this run): clock=22:35; status=200; booking Confirmed->Cancelled noShow=true; committed units 1->0; effective segments 1->0; charges 1 payments 0

**T1 — Check-in before the check-in time (clock 2026-12-05 13:50, check-in time 14:00)** — PASS
- Expected: 409; booking not checked in
- Actual (direct observation, this run): status=409; checkedIn=false

**T2 — Self-cancel just before the cutoff (clock 2026-12-05 13:50; stored cutoff 2026-12-05 07:00:00+00)** — PASS
- Expected: offered, 204, Cancelled, unit released, no fee
- Actual (direct observation, this run): canSelfCancel=true; status=204; Confirmed->Cancelled; committed 1->0; stock 2->1; payments 0

**T3 — Check-in after the check-in time (clock 2026-12-05 14:05)** — PASS
- Expected: 200 recorded, checkedIn, booking still Confirmed with its unit, no folio change
- Actual (direct observation, this run): status=200 replayed=false; checkedIn=true; Confirmed; committed 1; charges 1 payments 0

**T4 — Self-cancel after the cutoff (clock 2026-12-05 14:05; cutoff 2026-12-05 07:00:00+00)** — PASS
- Expected: not offered, 409 not-cancellable, booking Confirmed with its unit
- Actual (direct observation, this run): canSelfCancel=false; status=409/reservation.not-cancellable; Confirmed; committed 1

**F1 — Manager reads the balance, records part, then the remainder (Admin UI)** — PASS
- Expected: one Payment per recording; balance 1.600.000 -> 1.000.000 -> 0 ("Đã thu đủ"); receipt payment ids = ledger ids; amount above the balance not allowed; no record action at zero; one POST per confirm (double click)
- Actual (direct observation, this run): due 1.600.000 ₫ -> 1.000.000 ₫ -> 0 ₫; payments 1 then 2 amounts=600000+1000000; receiptIds match=true; overBalanceDisabled=true; recordActionAtZero=0; POSTs=2 statuses=201,201; ledger actor=Staff postingKeyUnique=true

**F2 — Answer lost after commit, same-tab reload, reconcile with the same key (Admin UI)** — PASS
- Expected: 'Chưa xác nhận' with the tuple stored and new attempts locked; reload sends no POST; reconcile uses the same key/body and answers 200; ledger has exactly one Payment for it; storage cleared
- Actual (direct observation, this run): lostText=true committedAfterLoss=1 newAttemptOffered=0 stored=1; POSTs after reload=0; reconcile POSTs=1 sameKey=true sameBody=true status=200; payments=1 amount=800000; storageAfter=0
- Note: same mechanism as the PR13D smoke, rerun on this baseline

**F3 — Cash and balance: role, Property and input matrix (nothing written by any refusal)** — PASS
- Expected: FrontDesk 403/403; other-Property Manager 403 on this Property and 404 under their own Property for this booking; Manager under a Property not theirs 403; no session 401; missing key 400; invalid or extra amount 400; above balance 409; cancelled booking 409; unknown booking 404; zero Payment rows added
- Actual (direct observation, this run): desk GET/POST=403/403; mgr-o on RIV=403/403; mgr-o on OUT with RIV booking=404/404; mgr-r on OUT=403/403; anon=401; noKey=400; badAmounts=400,400,400,400,400,400; extraMember=400; aboveBalance=409; cancelledBooking=409; unknown=404; payments delta=0

**R1 — No-show reminder digest (PR11F) through the mail sink, 8 due bookings (7 from yesterday + 1 today) at Asia/Ho_Chi_Minh 22:03-22:12 (controlled clock)** — PASS
- Expected: 8 source events -> exactly 1 digest event with 8 members; 1 mail per configured Property recipient (2), no guest mail, no manage link/token; no duplicate after the next 5-minute scan; no booking is changed to no-show automatically
- Actual (direct observation, this run): digests=1 members=8 distinctBookings=8; deliveries=no-show-reminder.digest.staff:Accepted:2; sink mails=2 to=desk-r-notify+mgr-r-notify guestMail=false link=false; bookings after: Confirmedx8; mails after one more scan interval (~5.5 min of real time): still 2
- Limit: one slot only; a multi-slot split was not provoked

**R2 — Reminder gates off: producer and delivery stop** — PASS
- Expected: with WorkerEnabled/DeliveryEnabled off and the API restarted, a booking that is already past its deadline gets no ReviewDue event, no digest row and no mail over one full 5-minute scan interval
- Actual (direct observation, this run): a fresh Riverside booking (check-in today, 22:15 on the shifted clock, deadline 22:00 passed) created after the restart; 7 real minutes (22:15->22:22 shifted) later: ReviewDue 8 Completed (unchanged), Digest 1 Completed (unchanged), DigestMembers 8 (unchanged), sink mails unchanged

**S1 — Direct and cash-write gates off (restart), read gates on** — PASS
- Expected: new Direct booking 409 checkout.direct-unavailable; cash POST refused (404) with no Payment; balance read still 200; Arrivals queue and check-in state still readable; counts of bookings, charges, payments, units, events unchanged
- Actual (direct observation, this run): newDirect=409/checkout.direct-unavailable (wrong-price probe 409/checkout.direct-unavailable); cash=404; balance F2=200 due=800000; F1=200 due=0; queue=200; checkInState=200; delta={}

**S2 — Existing bookings after the switch-off** — PASS
- Expected: guest management of an existing booking still works (exchange 200, read 200); folio entries (3 Payments, 17 RoomCharges) intact
- Actual (direct observation, this run): exchange=200 read=200/Confirmed; payments=3 charges=17 F1 paid=1600000 F2 paid=800000

**S3 — A guest retry of an already-committed booking after Direct was switched off** — PASS
- Expected: replay answered 200 with the same reservation (replay is answered before the switches); nothing written
- Actual (direct observation, this run): status=200 same=true delta={}

**S4 — Booking:AcceptingNewReservations=false (global stop for NEW Holds and NEW Direct)** — PASS
- Expected: new Direct 503 booking.closed; a replay of a committed booking still 200; nothing written
- Actual (direct observation, this run): newDirect=503/booking.closed; replay=200; newHold=503/booking.closed; delta={}
- Note: new-Hold request shape was a best-effort probe; see report


## 5. Observations worth knowing (all seen in this run)

1. **Direct rate limit.** The default is 10 `POST /api/v1/reservations` per 60 seconds per connection address, and refusals count toward the window (D6). Batch creation by a script or a desk needs pacing; I had to pace my own fixtures. Whether guests behind the real front proxy share one counter depends on how forwarded addresses are trusted there — **not tested**, an inference only.
2. **Self-cancel cutoff.** On the Riverside demo seed, a Direct booking stores `CancellationCutoffUtc` = 14:00 Property time on the check-in date (07:00 UTC); whether that is a general rule or this seed's rate-plan setting was not checked. Cancel was offered and accepted at 13:50 on the check-in date and refused (`409 reservation.not-cancellable`, not offered on the page) at 14:05 (T2, T4). A same-day booking made in the afternoon was already past it (C4).
3. **No-show ends the booking as `Cancelled` with `NoShowAtUtc` set.** The unit is released (N1, N4); the room segment was released in N4 (the assigned booking — N1's booking had no assignment, so its segment was not exercised), the committed 2BR units for that night dropped (6 → 5 after the first no-show), and the room charge entry stays. No fee, refund or Payment entry is created (fees and refunds are out of scope and have no path in the product yet).
4. **An approved AfterHoursArrival extends the no-show deadline** to the requested instant (22:30). At 22:10 the Manager's no-show was refused (`409`) although 22:00 had passed; at 22:35 it succeeded (N3, N4, M3b).
5. **Manager-only decisions.** FrontDesk can read the arrival-request queue and sees it read-only; only a Manager of the right Property can approve. A Manager of another Property gets 403 on the queue and on the decision (M3a, M3b). The same split holds for cash (F3), no-show (C3, N3) and check-in (FrontDesk may check in; a Manager of another Property may not — C1).
6. **Cash.** Part payment then remainder produced one Payment per confirmation even on a double click (one POST); the balance went 1.600.000 → 1.000.000 → 0 and the record action disappeared at zero; an amount above the balance cannot be confirmed (F1). A response lost after the server committed showed "Chưa xác nhận được kết quả", a same-tab reload sent nothing, and the reconcile with the same key answered `200` with exactly one Payment in the ledger (F2). Every refusal in the matrix wrote nothing (F3).
7. **Switch-off behaves as the runbooks say** (section 6.2): new Direct bookings and new cash are refused, reads keep working, nothing already written changes, and a guest's retry of something already committed is still answered.
8. Incidental: the Riverside 2BR RoomType has six rooms; the seventh same-night request answered `409 reservation.rooms-unavailable` (no row written).

## 6. Rollout, rollback and who does what

These are **checklists for the Owner's decision**, derived from the runbooks and checked against the behaviour above. They do not authorise anything.

### 6.1 Before anyone enables Direct + PayAtProperty for a real Property (conditions still open — see section 7)

1. Owner decides the Property, the date and who is on call. Nothing is enabled by this report.
2. Real Property id(s) are known; the demo ids used here are not production ids. The lists (`Booking:DirectCheckout:PropertyIds`, `Booking:Arrivals`, `Booking:NoShow`, `Booking:Folio`, `Booking:Folio:CashPaymentPropertyIds`, `Booking:ReservationManagement:*`, `Booking:Cancellation`) name exactly that Property and are validated at start-up.
3. Mail: a real provider account, a verified sender/domain, and the Property's notification recipients exist. None of this was exercised here (sink only).
4. Public origins: `Booking:ConfirmationEmail:CustomerWebOrigin`, the Admin HTTPS origin, and `Cors:AdminOrigins` (including the cash `Idempotency-Key` preflight from PR13D0) match the real hosts.
5. Real Staff accounts (Manager, FrontDesk) with memberships for that Property, created through the Staff CLI; the Manager group is small and trained (6.3).
6. The Property's check-in time, no-show deadline and timezone are the real ones (this rehearsal used the Riverside seed: 14:00 / 22:00 / Asia/Ho_Chi_Minh).
7. Every API instance runs the same build; the settings are read at start-up, so each instance is restarted after any change.
8. Reminder digest stays **off** until the provider and recipients are confirmed (a digest to the wrong people cannot be recalled).

### 6.2 Rollback — what each switch stops and does not stop

All switches are configuration read at start-up: change, then restart every instance. Verified in this rehearsal unless marked.

| Switch | Stops | Does not stop | Evidence |
|---|---|---|---|
| `Booking:DirectCheckout:PropertyIds` emptied | **New** Direct bookings for the Property: `409 checkout.direct-unavailable`, nothing written | Replay of a booking already committed (`200`, same reservation); reads; the guest's management of existing bookings; Staff operations; Holds | S1, S3, S2 (Holds: runbook text only) |
| `Booking:Folio:CashPaymentPropertyIds` emptied | New cash records: `404`, no Payment | Balance reads (own read gate); existing Payment entries are untouched | S1, S2 |
| `Booking:Folio:PropertyIds` emptied | Balance reads and, with them, the Admin dialog's cash action | — | **NOT RUN** (PR13D smoke covered write-off with read-on only) |
| `Booking:AcceptingNewReservations=false` | **Every new** Hold and **new** Direct booking, all Properties: `503 booking.closed` | Replay of a committed booking (`200`), guest management, Staff operations, cash; per the runbook also confirming a Hold that is already Active | S4 (new Hold and new Direct observed; Active-Hold confirmation NOT RUN) |
| `Booking:NoShowReminders:WorkerEnabled` and `DeliveryEnabled` off | The producer (no new due event, no digest row) and the delivery (guard refuses) | Events already queued stay `Pending`/`Completed`; nothing is recalled from a mailbox | R2 (producer observed over one scan interval) |
| `SelfCancel`, `ArrivalRequests`, `Arrivals`, `NoShow`, `Cancellation` lists emptied | Each feature for the Property | — | **NOT RUN** individually |

Suggested order for a Riverside-only rollback: empty `Booking:DirectCheckout:PropertyIds` (stops new bookings for that Property) → empty `Booking:Folio:CashPaymentPropertyIds` → turn the reminders off → restart every instance. `Booking:AcceptingNewReservations=false` is a **site-wide** stop (every Property, every new Hold and Direct booking), so treat it as an escalation, not the first step. Nothing already booked is cancelled by any switch; bookings and folio entries stay as they are (S2). Each switch only stops **new** operations; existing Holds and bookings continue.

### 6.3 Who does what

- **Owner:** decides pilot on/off, the Property list and the date; owns the provider account and sender domain; decides what happens to any reconciliation that engineering cannot settle.
- **Manager (Property):** decides after-hours requests; records a no-show only after the deadline, with a reason; records cash **only after the cash is physically in hand**, from the balance dialog, and never retries from memory.
- **FrontDesk:** reads Arrivals and the request queue (read-only), performs check-in; has no cash, no decision, no no-show.
- **On-call engineer:** switch changes and restarts; reconciles unconfirmed money (below); checks the outbox when a mail is missing.

### 6.4 Tab loss and unconfirmed money

- The recovery record for an unconfirmed cash attempt lives in **one tab's `sessionStorage`** (runbook, PR13D). Same tab: reload restores "Chưa xác nhận được kết quả" and sends nothing by itself; "Đối chiếu bằng lần gửi cũ" resends the same booking, amount and key and answers `200` with the first receipt if it was recorded or records it now (F2).
- If the tab is closed, another browser is used or storage is cleared, the record is gone. **Do not press record again.** Read the balance; if it still shows the amount due, compare it with the cash in hand and ask the on-call engineer to look at the booking's Payment entries before taking any further action. This path was **not rehearsed in a browser** — it is the documented limit, not an observed behaviour.
- There is no refund or correction of a cash entry in the product yet. A wrongly recorded amount cannot be undone from the UI; it is an engineering/Owner matter.

## 7. Not run, limits, and open blockers before any real pilot

**Not run in this rehearsal**

- A real mail provider and a real inbox; the digest e-mail body (R1 checks counts and addressing only, not the text); provider-failure and `NeedsReconciliation` paths.
- Confirming an already-Active Hold after a switch; staff cancel (`Booking:Cancellation`); individual switch-off of SelfCancel, ArrivalRequests, Arrivals, NoShow, Cancellation, Folio read.
- Check-in and no-show through a **browser** UI, and self-cancel through the `/manage` page (C1–C5, N1–N4, T1–T4 used the Admin API or a guest session over the API); the browser covered the booking, the `/manage` load, ETA and after-hours request, the request approval and the cash dialog.
- Tab loss (closed tab / other browser) for cash; a digest split over several slots; a Property with more than two recipients; concurrency or load.
- Admin_Web in same-origin proxy mode (direct mode only here).
- Anything on a production-shaped database, backups, migrations, or the real front proxy.

**Limits of the evidence**

- Synthetic seed and synthetic people; the clock for time-dependent cases was shifted for the API process only (database `now()` was real).
- Fixtures other than D1, M1–M3 (UI) and F1–F2 (UI) were created through the same public endpoint by script, not by typing in the UI.

**Open blockers / conditions for the Owner (not defects found here)**

1. Real provider, sender domain, recipients and origins (6.1 items 3–4).
2. Real Staff accounts and training for the cash rules; no refund/correction path exists.
3. The tab-loss recovery limit above is acceptable only with a trained Manager and an on-call engineer.
4. The per-address rate limit and the real proxy's forwarded-address trust need a look before real guests share an address.
5. The reminder digest should stay off until recipients are verified.
6. A real-world dry run with Owner-approved test mailboxes would be needed to cover the "Not run" mail items; this rehearsal cannot stand in for it.

## 8. Cleanliness

Before the commit the stack was stopped (API, Customer_Web, Admin_Web, forwarders, mail sink), the database container removed, and the scratch directory with passwords, the management links (kept only in the sink's side file), cookies, screenshots and logs deleted. No secret, link, token, cookie or raw log is in Git. The diff is two documentation files.
