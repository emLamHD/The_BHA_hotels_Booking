# ADR 0012: Late online money, refunds, and cancellation of online-paid reservations (S2 D5, D8, D12)

- Status: **Accepted by delegation.** OC decided D5, D8 and D12 on 2026-12-07 under the Owner's delegation (OC directive to the Owner, recorded by work item `BHA-CHECKOUT-001-PR15C2-DOCS-CLOSEOUT`). The Owner keeps the right to reopen any of them. **Nothing below is implemented**: the runtime has no webhook, no Tx D, no refund path and no change to self-cancel. The Owner keeps the pilot OFF. In the source of #207, `Booking:OnlinePayment:PropertyIds` defaults to empty and the application registers no checkout provider. The effective configuration of any deployed environment has not been verified.
- Date: 2026-12-07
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
- O4 (the advisory-lock timeout seen once in CI of #199) is understood: PR16 is **not started while O4 is open** (S2 §4.5).
- Pilot rollout, merchant onboarding and the real adapter remain separate decisions of the Owner.

## Rationale and sources

OC's rationale is that the processors' public documentation separates the settlement of a payment (a payment is settled once, even with concurrent or out-of-order events), the return to the original method (a refund can fail) and the cancellation terms of a booking (a deadline and fees come from the booking policy and can follow local time). OC cited Stripe and Expedia documentation for this; **this work item (docs-only) did not re-read those sources**, and they are not the authority for the decision, which is OC's under the Owner's delegation.

## Consequences

- S2 §2.2 no longer lists D5, D8 and D12; §2.1, §4.6, §4.7, §4.9 and §5 refer here.
- The PR16 MEP must take the 7-day window, the boundary rule and the D12 contract change from this ADR, and must still wait for O4.
- A different rule needs a new ADR (or an amendment) and Owner approval; none of these rules is encoded in code yet.
