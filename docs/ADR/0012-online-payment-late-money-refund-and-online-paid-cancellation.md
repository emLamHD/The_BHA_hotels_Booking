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
