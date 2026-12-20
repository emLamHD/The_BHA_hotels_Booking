# ADR 0012: Late online money, refunds, and cancellation of online-paid reservations (S2 D5, D8, D12)

- Status: **Accepted by delegation.** OC decided D5, D8 and D12 on 2026-12-07 under the Owner's delegation (OC directive to the Owner, recorded by work item `BHA-CHECKOUT-001-PR15C2-DOCS-CLOSEOUT`). The Owner keeps the right to reopen any of them. **Nothing below is implemented**: the runtime has no webhook, no Tx D, no refund path and no change to self-cancel. The Owner keeps the pilot OFF. In the source of #207, `Booking:OnlinePayment:PropertyIds` defaults to empty and the application registers no checkout provider. The effective configuration of any deployed environment has not been verified. **Amendment 1 (2026-12-08)** replaces only the condition under which PR16 may start; see the section below. D5, D8 and D12 are unchanged.
- Date: 2026-12-07 (Amendment 1: 2026-12-08)
- Related: `docs/design/BHA-CHECKOUT-001-S2-online-payment-design.md` (§2, §4.4–§4.9, §5), ADR 0005 (commercial commitment vs physical allocation), ADR 0007 (Staff identity and Property memberships), `docs/governance/RULES.md` §2.1. This ADR adds **no permission, role, column or table**; a Manager permission for refunds is PR18 work and will amend ADR 0007 then.

## Context

The S2 design listed D5, D8 and D12 as `[OPEN]` with a proposal each, and blocked PR16 on D5, D8 and D12, and PR18 on D7, D8 and D12. PR15C2 (#207, merge `197155ab1c1329f6758b61570f949f0630dfc4ad`) delivered the session over HTTP with a test-only fake gateway; the next slice (PR16: webhook, Tx D, late money, `NeedsReview`) needs these three business rules before it can be written. They separate four things that must not be mixed: verifying the money, taking the stock, cancelling the reservation, and returning the money.

## Decisions

### D5. Money that arrives after the Hold expired

1. **Settle if a room is still available.** Apply only a charge that has been **verified server-to-server**, with its reference, amount and currency checked against the attempt, and with the merchant verified as the right one for that transaction (where the merchant data is kept is PR16 design). If the Hold has expired, check sellability again **under the Tx D lock**, use the old snapshot, and settle only if the stay still qualifies. If **no room is left**, write the charge as `UnderReview(NoStockLate)` and move the attempt to `NeedsReview`. If the stay no longer qualifies for **another reason**, it is **not settled automatically**; how that case is classified is left to the PR16 MEP.
2. **Manager re-approval.** The **Manager of the right Property** may approve settling a `NoStockLate` charge later only if the stay still qualifies, the stock is re-checked under the same lock, and `RefundReservedTotal = 0`.
3. **Reconciliation window: 7 × 24 hours from `ExpiresAtUtc`, in UTC.** It bounds the **active lookup** after expiry. The end of the window is `ExpiresAtUtc + 168 hours` (a fixed number of hours, not calendar days). For an attempt that is `Expired`, a verified charge **first discovered at or after that instant** goes to `UnderReview(OutsideWindow)` for refund handling, and **no reservation and no ledger `Payment` is built**. This holds **whatever the channel** (webhook, gateway lookup, reconciliation report or manual reconciliation) and **even if a room is still available**. Before that instant, settle only if D5.1 allows it. The moment that classifies is the moment the charge is **first discovered**, not the moment a webhook is redelivered; sending the same transaction again neither reclassifies it nor creates a second record. How that moment is recorded is left to the PR16 MEP. (This is the same "at or after is late" boundary as the attempt's own expiry, `now >= ExpiresAtUtc`.)
4. A charge on an attempt that is `Cancelled` or `Failed` goes to `UnderReview(AttemptTerminal)`, also outside the window.
5. Webhooks are still received, and a verified charge is still verified and recorded, outside the window. The window decides how that charge is **classified** (D5.3), not whether it is recorded.
6. **Seven days is a business parameter of The BHA.** The lookup and reconciliation capabilities of a real gateway must be confirmed when the provider is chosen (D9); S2 §4.6 already makes PR17 BLOCKED for a provider with neither a lookup by reference outside the window nor a reconciliation report.

### D8. Refunds

1. **The Manager of the right Property** starts a refund request.
2. A cancellation that is valid **before the cutoff snapshotted on the reservation** and falls under the free-cancellation terms refunds the **whole online amount actually collected and still refundable**, whether it was a deposit or a full payment.
3. At or after the cutoff, or for a no-show, apply the **published base terms of that reservation**. If the basis is missing, send it to manual handling and record the reason; **never infer a penalty or keep the money on a guess.**
4. **PR16 only records the need** for handling. **PR18 carries out the refund workflow** as its own process: linked to the original charge, preferring the original payment method when the gateway supports it, and recording the refund as complete only on confirmation.

### D12. Cancellation and no-show of a reservation paid online

1. **The guest contacts the property; the Manager of the right Property handles it.**
2. For a reservation paid online, the API returns `canSelfCancel = false` and the **self-cancel endpoint refuses it** as well (a contract change delivered in PR16).
3. Cancel and no-show keep the transition conditions that exist today and store the reason.
4. The cancel or no-show transaction **only records the state and that a refund needs handling.** It does not call the gateway, create a refund transaction or write a refund ledger entry. This keeps the lock order of S2 §4.5 (cancel, no-show and check-in take the reservation transition lock and never the attempt or transaction lock; the refund is its own path E/F, started later by a Manager).

## Scope by slice

| Slice | Takes from this ADR |
|---|---|
| PR16 | D5 (late money, the 7-day window, `NoStockLate`, `AttemptTerminal`, `OutsideWindow`), the `canSelfCancel` change and endpoint refusal (D12), recording the refund need on cancel/no-show (D8, D12). No refund execution. |
| PR18 | D8 refund workflow, Manager permission (ADR 0007 amendment), refund report and reconciliation views. |
| Not here | Provider choice (D9), payment channel (D6), gateway fee and surcharge (D7), invoices/VAT, consumer terms for deposits. All still open. |

## Conditions still open before any real rollout

- A provider is chosen (D9) and confirms lookup/reconciliation beyond the window and how refunds work (the gateway may refuse or fail a refund, and an original-method refund may be unsupported).
- Each Property's published cancellation and no-show terms exist and are stored as the snapshot D8 refers to.
- The consumer-protection obligations that apply to deposits and refunds are reviewed (`[UNVERIFIED]`, as in S2 §2.2).
- ~~O4 (the advisory-lock timeout seen once in CI of #199) is understood: PR16 is **not started while O4 is open** (S2 §4.5).~~ **Superseded on 2026-12-08 by Amendment 1** for development and testing only: O4 stays `OPEN` and is **not** understood, but PR16 may be developed and tested under the conditions of Amendment 1. Anything beyond that (real provider, deployed environment, rollout) is still gated as the other bullets say.
- Pilot rollout, merchant onboarding and the real adapter remain separate decisions of the Owner.

## Rationale and sources

OC's rationale is that the processors' public documentation separates the settlement of a payment (a payment is settled once, even with concurrent or out-of-order events), the return to the original method (a refund can fail) and the cancellation terms of a booking (a deadline and fees come from the booking policy and can follow local time). OC cited Stripe and Expedia documentation for this; **this work item (docs-only) did not re-read those sources**, and they are not the authority for the decision, which is OC's under the Owner's delegation.

## Consequences

- S2 §2.2 no longer lists D5, D8 and D12; §2.1, §4.6, §4.7, §4.9 and §5 refer here.
- The PR16 MEP must take the 7-day window, the boundary rule and the D12 contract change from this ADR. ~~It must still wait for O4.~~ Superseded on 2026-12-08: it must instead meet the activation conditions and stop conditions of Amendment 1.
- A different rule needs a new ADR (or an amendment) and Owner approval; none of these rules is encoded in code yet.

## Amendment 1 (2026-12-08): conditional development of PR16 while O4 and the payment 500/500 stay open

**Authority.** Decision of OC under the Owner's delegation (work item `BHA-CHECKOUT-001-PR16-CONDITIONAL-DEVELOPMENT-DOCS`). The Owner keeps the right to reopen it, and keeps Ready, merge and branch cleanup (`docs/governance/RULES.md`). This amendment changes **no** rule of D5, D8 or D12 and adds no permission, role, column or table.

**State of the two risks (neither is fixed or closed).**

| Risk | Status | What exists |
|---|---|---|
| O4: advisory-lock timeout in `BookingHoldConfirmationApiTests.Cancelling_the_request_releases_its_own_hold_transition_lock`, seen in CI runs `47335796554` (#199) and `47955528714` (push of the #208 merge) | **`OPEN` - `ROOT_CAUSE_UNPROVEN`** | #209 (merge `74d95a60799d4ed82249fb744b044c89dab1eab6`) synchronises the **test**: it cancels only once the request's backend is parked behind the blocker's inventory lock. A local timeline diagnostic on that baseline (PostgreSQL 18.3 isolated, 10 timeline runs, 5 runs of the real method) did **not** reproduce a failure. Green CI and a non-reproduction are test evidence, not an explanation of the two historical timeouts. |
| Payment `500/500` in `PaymentAttemptHttpTests`, concurrent create with one key, CI run `47976760896` attempt 1 | **`OPEN` - `CI_CAUSE_UNCONFIRMED`** | A local probe once logged an MVC model-validation exception before the action; its raw log was lost, and the CI run has no server exception to link the two. #210 (merge `4e4d6f7ac3e3ed17ffe7bdd578816d5beae532b7`) adds a collector to that test that records, per response, the trace id and the filtered exception the host logged. It has not run on a real failure. There is no ground to change the DTO, warm up metadata or upgrade the runtime on that hypothesis alone. |

**Exception granted.** PR16 may be **developed and tested** with the **fake gateway**, in an **isolated environment**, with **synthetic data only**. The pilot stays **OFF**. A real provider (D9), merchant onboarding, any deployment to a real environment and any rollout still need **their own decision of the Owner**.

**Stop conditions of the PR16 work.** If O4 or the payment `500/500` happens again, or any required gate fails, the PR16 work item stops and OC is informed before it continues. The first attempt of the failing run is kept; nothing is rerun to get a green result, and no gate is skipped or loosened. For O4, keep the cancellation, rollback and lock-release timeline if one exists. For payment, keep the filtered collector output.

**What stays as it was.** D5, D8 and D12, the PR16/PR18 boundary and the acceptance criteria in S2 §5 and §6 are unchanged.

**Activation.** PR16 starts only after this documentation PR is reviewed and merged by the Owner, the push CI on `develop` is green 7/7 on that exact merge SHA, and OC issues a separate PR16 MEP on the verified baseline. This amendment does not start PR16.

## PR16J decision (2026-12-10): durable outcomes when Tx D cannot yet apply a verified Charge

**Authority.** Decisions D1-D9 and V1-V7 of OC under the Owner's delegation (work item `BHA-CHECKOUT-001-PR16J-TX-D-DURABLE-REVIEW-OUTCOMES`). Amendment 1 still holds: fake gateway, isolated environment, synthetic data, pilot OFF. D5, D8 and D12 are unchanged; no refund is written here (PR18).

- **Wait and its end.** A Pending Charge that Tx D cannot yet apply stores why in `PaymentTransactions.WaitReason` (`GatewayTimeMissing`, `HoldValidStockShort`, `PropertyInactive`, `RoomTypeInactive`). The wait ends at `min(FirstObservedAtUtc + 30 min, Attempt.ExpiresAtUtc + 168 h)`, reached at `now >= deadline`. Retry, replay or a change of wait reason never moves it. A Charge that already waits gets `UnderReview(WaitExpired)` at the deadline before the settle decision, even when the cause has recovered, and keeps its `WaitReason`. A first look at or after the deadline is written at once as `WaitExpired`, unless a fixed defect (below) is found first, which then takes its own reason. A Charge that never waited and is eligible settles as in D5.
- **Written at once, no wait.** `StopSell`, `CheckInPassed` (from the Property's time zone, even when the Property or RoomType is inactive), `InconsistentHold`, `SnapshotMismatch` (both only when the PR16E evidence gate allows) and a fixed out-of-range paid-at (`paid-at < attempt.CreatedAtUtc` or `> FirstObservedAtUtc`, `PaidAtOutOfRange`). Lifting a stop-sell later does not reopen settlement. A case that only deviates from the current clock is not a reason: it returns the existing no-write guard. A missing paid-at is not a fixed defect: it stays a wait (D9).
- **Order of the checks (C1, C2).** (1) Replay of `Applied`, the PR16E gate, the evidence guard, `AttemptTerminal` and `OutsideWindow` keep their paths. (2) A Charge that **already has a `WaitReason`** and has reached its deadline is written `UnderReview(WaitExpired)` with the stored cause, even if its Hold has since become inconsistent or a fixed defect shows up later; it is never reclassified (C1 for the Hold, V1 for the rest). (3) For a Charge that has not waited, or is still inside its wait, every branch that would write a wait or keep waiting first checks the price snapshot (`SnapshotMismatch`) and then a paid-at outside the attempt's life (`PaidAtOutOfRange`) with the settle path's own rules, under the same locks and one UTC clock read. A defect is written at once with its own reason, clears any stored `WaitReason` (V6) and moves the attempt to `NeedsReview` in the same transaction when the edge allows it; the clock guard stands before every write. Branches that never wait (`StopSell`, `CheckInPassed`, `NoStockLate`) are unchanged.
- **Hold.** `HoldValidStockShort` waits while the Hold is valid and before the deadline, even if stock recovers. After the Hold ends, stay and stock are read again under the Tx D locks: eligible settles; truly out of stock is the existing `NoStockLate`. Stay comes before stock; inactive waits and a stop-sell is applied after reactivation.
- **Attempt.** A waiting Charge leaves the attempt as it is. A new review reason moves a linked attempt to `NeedsReview` in the same transaction when the existing edge allows it; a terminal attempt is never downgraded. `OutsideWindow`, `AttemptTerminal` and `NoStockLate` are unchanged. `ReplayInconsistent` stays an error result with no write.
- **Schema.** One additive migration: nullable `WaitReason`, the `ReviewReason` set widened by `StopSell`, `CheckInPassed`, `InconsistentHold`, `SnapshotMismatch`, `PaidAtOutOfRange`, `WaitExpired`, and CHECKs that allow `WaitReason` only on a Charge that is Pending or `UnderReview(WaitExpired)` (a Refund never has one). `Down` refuses while a `WaitReason` or a new reason is stored.
- **No side effects.** These branches write only the Charge and the attempt: no refund row, no reserved refund amount, no reservation, folio entry, outbox email or Calendar event. Lock order and the server clock read after the locks are unchanged.

## Amendment 2 (2026-12-21): the refund approval step (request, approve, execute)

**Authority.** The Owner decisions marked `[OWNER]` below, relayed in work item `BHA-CHECKOUT-001-PR17-REFUND-APPROVAL-CONTRACT-P1` (docs-only, baseline `399e895af378314e478b5f53afe1702a9d96385b`). Everything else is evidence from the source at that baseline, a proposal, or an open question; the tags say which. The Owner keeps the right to reopen any of it, and keeps Ready, merge and branch cleanup (`docs/governance/RULES.md`).

**Tags.** `[OWNER]` decided. `[CODE]` exists at the baseline (file and line given). `[PROPOSED]` a contract this slice suggests, not decided. `[OPEN]` nobody has decided it; this amendment does not. `[UNVERIFIED]` depends on a provider or merchant fact nobody has confirmed.

**What this amendment does.** It adds only the contract of the approval step that D8 left implicit ("the Manager of the right Property starts a refund request" and nothing about who allows it). It adds **no** permission name, role, grant, status, column, table, migration, route or UI, changes no code and calls no provider. D5, D8 and D12, the cutoff and snapshot rules, the cancellation and no-show handling (a review marker is not a refund order) and manual handling when the basis is missing are **unchanged**.

**Numbering.** The header of this ADR and D8 put the refund workflow and its Manager permission in PR18; roadmap v2 (22/11) puts "exceptions and refunds (Admin)" in PR17. This amendment does not decide which number carries the work and does not edit the roadmap.

### A2.1 Words used here

- **Charge refund reserve**: `PaymentTransaction.RefundReservedTotal` on a Charge row. It is **not** a limit on the hotel Reservation.
- **Ledger refund quota**: the sum of `Refund` folio entries that reference one `Payment` folio entry, checked by `FolioPostingStore`.
- **Approval**: a decision by a Staff member that a requested refund may go to execution. It is neither a gateway call nor a refund.

### A2.2 Owner decisions

1. `[OWNER]` **Request.** The requester and the approver are never the same Staff identity. The request keeps the authority basis D8 already gives it (the Manager of the right Property). A request is bound to the **original Charge**, and its Property is the one established **through the attempt from trusted data** (`Charge → AttemptId → PaymentAttempt.PropertyId`). A Property is never inferred from what the merchant or the customer sent. If the Property cannot be established, the refund is outside the ordinary Staff approval flow.
2. `[OWNER]` **Approve.** When a Property has a single Manager, approval goes through a **central approval path**. The central approver must hold, **at the moment of approval**, a currently valid refund-approval grant for **exactly the Property of that refund**. Self-approval, a missing grant, a grant for another Property and a revoked grant are each **rejected before any approval decision is written**. The central right gives no global right to view or approve refunds.
3. `[OWNER]` **Execute.** Request, approve and execute are **three separate steps**. Internal approval does not call the provider, does not mean the money was refunded and does not create a refund ledger entry. The outcome of execution is kept apart from the confirmation that money was actually returned.
4. `[OWNER]` **Audit.** At contract level, each step is traceable by its actor, its reason or basis, its time and its outcome, and all steps are tied to the same refund request, the same original Charge and the same Property. The columns and tables that hold this are **not** chosen here.

### A2.3 Invariants that exist today, and which stage each protects

| Stage | Rule | Where | Status at baseline |
|---|---|---|---|
| Request | Only a Charge `UnderReview` or `Applied` can be refunded; `amount ≤ Amount − RefundReservedTotal`; one row per `RefundRequestKey`; the reserve grows in the same call that returns the row. The Charge refund reserve is therefore held **from `Requested`**, before any approval. Between two concurrent writers the only code protection is the `Version` concurrency token of the Charge row (a stale save fails); the lock that would let the second writer re-read and be refused cleanly is not written. | `PaymentTransaction.RequestRefund` (`PaymentTransaction.cs:321`); unique index `RefundRequestKey` (`PaymentConfigurations.cs:202`); `Version` token (`PaymentConfigurations.cs:196`, `PaymentTransaction.cs:483`) | `[CODE]` |
| Any write | `0 ≤ RefundedTotal ≤ RefundReservedTotal ≤ Amount` | `CK_PaymentTransactions_RefundTotals` (`PaymentConfigurations.cs:162-163`) | `[CODE]` |
| Hand-over | `Submitted` is reachable only from `Requested` | `MarkSubmitted` (`PaymentTransaction.cs:349`) | `[CODE]` |
| Success | `Succeeded` only from `Submitted`, and only if `RefundedTotal + Amount ≤ RefundReservedTotal`; then `RefundedTotal` grows | `MarkSucceeded` (`PaymentTransaction.cs:352`) | `[CODE]` |
| Release | `Failed` (from `Requested` or `Submitted`) and `Cancelled` (from `Requested` only) give the reserve back | `PaymentTransaction.cs:369,372` | `[CODE]` |
| Gateway sum differs | The row stays `Submitted` with `RefundMismatch`; no total moves | `MarkRefundMismatch` (`PaymentTransaction.cs:375`) | `[CODE]` |
| Ledger | Refund entries that reference one `Payment` entry cannot exceed it, counted per referenced entry under `ForReservationFolio`; a refund entry must carry a reason and a Staff actor id when the actor is Staff | `FolioPostingStore.cs:41,82-95`; `FolioEntry.cs:86-100`; tests `FolioPostingTests.cs:284-345` | `[CODE]`; applies only to a Charge that is `Applied` (S2 §4.8) |
| Lock and remaining amount | Request and confirmation of a refund run under the lock `ForPaymentTransaction(Provider, ProviderTransactionId of the Charge)`; the requested amount is checked as `≤ Amount − RefundReservedTotal`, **recomputed under that lock**, with the database CHECK as a safety net | S2 §4.4 point 2 and §4.5 | `[PROPOSED]`: no transaction that takes this lock exists at the baseline |
| Succeeded refund and the reserve | `MarkSucceeded` raises `RefundedTotal` and does **not** lower `RefundReservedTotal`, so a refund that succeeded stays counted in the amount already used, and `Amount − RefundReservedTotal` (the room left for a new request) does not grow back | `PaymentTransaction.cs:352-366` | `[CODE]` |

- The two caps are **independent and not additive**: different keys, different stages, different locks. This amendment does not change when the Charge refund reserve is held or released, does not add the two caps, and does not treat approval as a refund.
- **No runtime refund path exists.** `RequestRefund`, `MarkSubmitted`, `MarkSucceeded` and `MarkRefundMismatch` have no caller outside `PaymentTransaction.cs` in `Back_End/src`; only domain and fixture tests call them. Every runtime sentence about locks, replay and concurrency for refunds is design until a slice writes it.
- A Refund row has **no `AttemptId`** (`RequestRefund` sets only `OriginalTransactionId` and `OriginalKind`), so its Property is reached through the original Charge. A Charge's `AttemptId` may be null (`PaymentTransaction.cs:110`), and `RequestRefund` does not check it. The rule "a refund whose Property cannot be established is outside the ordinary flow" (A2.2 point 1) is therefore a **requirement on the future handler**, not a guard that exists. The exception queue already leaves such Charges out (`PaymentExceptionQueueReader.cs:26-29`).

### A2.4 What does not exist today (the gap)

- `[CODE]` `PaymentTransaction` stores no requester, approver, reason or approval time. What it stores is `RequestFingerprint`, a 64-character lowercase hex hash (`PaymentTransaction.cs:184,340`; `CK_PaymentTransactions_Fingerprint`, `PaymentConfigurations.cs:13,160`). `[PROPOSED]` The design (S2 §4.2a point 3) intends the reason to be one of the inputs of that hash, but the P0 note found no production builder that proves it, and the baseline has none: no production code calls `RequestRefund` (only domain and fixture tests do, with a fingerprint they supply), so no production code builds a refund fingerprint. Even if the reason were an input, the hash gives no reason that can be **read back** for an audit; it can only tell whether a repeated request has the same content. The place designed to hold a readable reason is the folio `Refund` entry, which requires one (`FolioEntry.cs:100`) and exists only once the Charge is `Applied` and the refund succeeded (S2 §4.2a point 3); no production code posts a `Refund` folio entry at the baseline either. A fingerprint is not an audit record.
- `[CODE]` There is no approval state: `PaymentRefundStatus` is `Requested`, `Submitted`, `Succeeded`, `Failed`, `Cancelled`.
- `[CODE]` There is no refund permission. `StaffPermissions.RoleGrants` (`StaffAccessEvaluator.cs:71-93`) is the only source of permissions; a Staff member has one role per Property (`FrontDesk` or `Manager`) and no stored per-Property grant. `--staff-grant` creates the membership or **changes its role**; no verb removes a membership, and `--staff-disable` disables the whole account (`StaffBootstrapCommand.cs:170-197`).
- **Consequences for a later code slice** (not decided here): an approval decision cannot be written, attributed or replayed until some durable place for it exists; the Owner's "currently valid refund-approval grant for exactly this Property" cannot be checked by the model that exists, and to read the grant at approval time (not at request time) it must come from the database on that request, as ADR 0007 already requires for every Staff permission.

### A2.5 The contract

1. `[OWNER]` **Order.** Request, then approve, then execute, as three separate steps; approving never calls the provider and never writes a refund ledger entry. `[PROPOSED]` Executing is the first step that may call a gateway or hand the refund to Staff, and a refund is "refunded" only when the confirmation of D8 point 4 has been recorded.
2. `[OWNER]` + `[PROPOSED]` **Order of checks at approval.** Reject first, write second: no approval decision exists for a self-approval, a missing grant, a grant for another Property, or a grant revoked before the decision. The outcome of a rejected attempt is recorded only as far as the audit decision (OPEN below) allows.
3. `[PROPOSED]` **Execution outcome is not confirmation.** A timeout or lost response is "unknown", not "refused". The state stays reconciled by evidence and a second refund is never created to find out (P0 note, risk 4). The row `Submitted` + `RefundMismatch` already works this way `[CODE]`.
4. `[PROPOSED]` **One refund request, one chain.** The request, its approval, its execution and its confirmation carry the same refund request identity (today the `RefundRequestKey`), the same original Charge and the same Property.

### A2.6 Still OPEN (no decision; do not infer one)

1. How "the Property has a single Manager" is determined (who counts, when it is read, what happens when a second Manager appears or leaves between request and approval).
2. Who or what holds and grants the refund-approval right, and by which mechanism it is revoked. Giving the central approver a `Manager` membership would grant every Manager permission at that Property and would make the Property no longer "single-Manager"; the Owner decision forbids a global right. No permission name, role or fallback right is chosen here.
3. Whether **execute** needs a third actor distinct from requester and approver, and which right it needs.
4. What happens when the request changes after approval (amount, reason, Charge, Property): is the approval void, and is the reserve kept.
5. How the audit is stored (columns, tables, or an event record), including whether a rejected attempt leaves a record.
6. The conditions under which a request escalates to the central path.
7. What happens to the Charge refund reserve when an approval is **refused** or lapses. The closest existing edge is `Requested → Cancelled` (`PaymentTransaction.cs:372`), which releases the reserve; this amendment names it and does not choose it.
8. Repeated approve of the same request: no approval state exists, so the behaviour is undefined.
9. Provider idempotency for a refund `[UNVERIFIED]`: S2 §4.4 point 5 itself marks the gateway's support as unverified.
10. Merchant refund right, partial refund rules and the evidence that confirms a result are separate dependencies. This amendment gives no provider contract, and changes nothing in IPN, ACK, QueryDR or money recording.

### A2.7 Acceptance matrix

| # | Actor | Property and grant | Condition | Result | Expected audit | Basis |
|---|---|---|---|---|---|---|
| 1 | Requester asks to approve their own request | any | requester id = approver id | **Rejected**; no approval decision written | The attempt is traceable to the requester and the request (storage `[OPEN]` 5) | `[OWNER]` A2.2 point 2 |
| 2 | A different Staff member, central path | Single-Manager Property; holds a valid grant for exactly this Property now | Charge `UnderReview` or `Applied`, Property established through the attempt | **Eligible on identity and permission**; the request still needs the other rules (open amount, state) | Approver, basis, time, outcome, same request, Charge and Property | `[OWNER]` A2.2 points 1-2 |
| 3 | Central approver without the grant | none for this Property | single-Manager Property | **Rejected before writing** | As row 1 | `[OWNER]` A2.2 point 2; today's model has no such grant (A2.4) |
| 4 | Central approver with a grant for another Property | grant for Property B, refund of Property A | any | **Rejected before writing**; a grant at B is not a right at A and is not global | As row 1 | `[OWNER]` A2.2 point 2; ADR 0007 (membership and permission are per Property) |
| 5 | Central approver whose grant was revoked before the decision | revoked at decision time | any | **Rejected before writing**; the grant is read at approval time, not at request time | As row 1 | `[OWNER]` A2.2 point 2; ADR 0007 (every request re-reads the database) |
| 6 | Any Staff member | Property cannot be established (Charge without attempt) | any | **Outside the ordinary Staff approval flow**; no Property list, count or approval includes it | The refund is not attributed to a Property by inference | `[OWNER]` A2.2 point 1; the handler guard is `[PROPOSED]` (A2.3, no guard today) |
| 7 | Approval granted, execution not yet done | n/a | state after approval | **Not "refunded"**: `RefundedTotal` unchanged, no refund folio entry, no provider call from the approval | Approve step recorded; execution outcome absent | `[OWNER]` A2.2 point 3; `[CODE]` `MarkSucceeded` is the only edge that grows `RefundedTotal` (`PaymentTransaction.cs:352`) |
| 8 | Execution with an unknown result | n/a | timeout or lost response | **Not "refunded"** and not "refused"; no second refund; stays `Submitted` for reconciliation | Execution outcome "unknown", separate from confirmation | `[OWNER]` A2.2 point 3; P0 risk 4; `[UNVERIFIED]` what a provider can answer |
| 9 | Two requests that together exceed the refundable amount | any | the second asks for more than `Amount − RefundReservedTotal` | **When the two are serialized**, the second is refused at request time, whatever the state of the first (the reserve is held from `Requested`). **When they run concurrently**, the guard alone does not decide: the stale save is stopped only by the `Version` concurrency token and surfaces as a concurrency failure, not as a clean refusal; a clean refusal under concurrency depends on the proposed `ForPaymentTransaction` lock, which does not exist yet | Refused request attributable to its requester | `[CODE]` `PaymentTransaction.cs:321` (guard); `PaymentConfigurations.cs:196` (`Version` is a concurrency token) and `PaymentTransaction.cs:483` (`Version++`); `CK_PaymentTransactions_RefundTotals`; the lock is `[PROPOSED]` (A2.3) |
| 10 | Repeated request with the same key | any | same `RefundRequestKey` | `[PROPOSED]` Same fingerprint returns the same row; different content is a conflict (`409`). `[CODE]` only the unique key: a second row with the same key cannot be stored | n/a | `[CODE]` unique index (`PaymentConfigurations.cs:202`); the replay and `409` behaviour are `[PROPOSED]` in S2 §4.4 point 3 |
| 11 | Repeated approve | n/a | already approved | **Undefined**: no approval state exists | n/a | `[OPEN]` 8 |
| 12 | Repeated execute | n/a | row already `Submitted` or later | `MarkSubmitted` is refused from any state other than `Requested`; `Succeeded` only from `Submitted` | Second attempt recorded as a replay or refusal, not a second refund | `[CODE]` `PaymentTransaction.cs:349,352`; whether the provider is called twice is `[UNVERIFIED]` |
| 13 | Refund refused or approval lapses | n/a | request never executed | The reserve stays until released; the release rule for this case is undecided | n/a | `[OPEN]` 7; `[CODE]` `Cancel` frees it only from `Requested` |

### A2.8 Contradictions found and dependencies

- **ADR 0007 against `[OWNER]` A2.2 point 2.** ADR 0007 has no stored grant and gives permissions only through the role map, so the "currently valid refund-approval grant for exactly this Property" has no home today. This is the cause of `[OPEN]` 2 and is not resolved here.
- **This ADR's header** says it adds no permission, role, column or table and puts the refund permission in PR18; the roadmap puts refunds in PR17. Both stay as written; see "Numbering" above.
- **Roadmap acceptance "run one real refund on the sandbox"** is a **downstream acceptance criterion that has not been run**. It is not a contradiction of this amendment, which calls no provider and does not satisfy it. The public API documents read in S2 §3.2 are a technical reference only; they are not evidence of the merchant's refund right or of a sandbox result. Both need their own evidence (D9 and the merchant) before any provider execution, and that evidence is a gate separate from this documentation.
- **P0 note against the source.** Every claim of the P0 note that was checked (`PaymentTransaction.cs:66-89,317-419`, `FolioPostingStore.cs:39-107`, `FolioPostingTests.cs:284-345`, the attempt-based Property scope) matches the baseline. The P0 note does not say that no runtime caller exists; this amendment adds it.

### A2.9 What stays as it was

D5, D8 and D12; the cutoff and snapshot rules; cancellation and no-show recording only (D12 point 4); manual handling when the basis is missing; S2 §4.4 and §4.5 (not edited); the roadmap; ADR 0007 (not amended: the grant is `[OPEN]`). Backend deploy, pilot and any deployed worker stay OFF.
