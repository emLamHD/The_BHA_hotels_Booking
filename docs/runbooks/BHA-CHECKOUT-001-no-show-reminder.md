# Runbook — No-show review reminder: producer (PR11D) and delivery (PR11E)

PR11D queues an internal outbox event when a booking's no-show deadline has been reached; **PR11E (this runbook, last sections) turns that event into a reminder e-mail to the Property's booking-notification recipients**, with a pre-send guard. The mail only asks Staff to look at the Arrivals list; it never confirms a no-show (that stays the Manager's command, PR10B) and never reaches a guest. **Nothing is switched on by either PR**: no `appsettings`, deploy or CI file changed, and no real address or origin is in the repository. Enabling Riverside is a separate operational step after verification (see "Before enabling" at the end).

## What it does

A hosted worker (`NoShowReminderWorker`) runs one scan at start-up and then one every 5 minutes (a fixed interval; the next wait starts after a scan ends, so two scans never overlap in a process). A scan:

1. Looks only at Properties that are **active**, listed in `Booking:NoShowReminders:PropertyIds` **and** in both `Booking:Arrivals:PropertyIds` and `Booking:NoShow:PropertyIds`.
2. Reads, per Property and Property-local date in the database, the **Confirmed, not-checked-in, not-ended** reservations (Hold-sourced and Direct) whose check-in is today or yesterday on the Property's clock, as a minimal projection ordered by (check-in, id) in pages of 100. The cursor moves past every candidate read, so events that already exist (or bookings that stopped qualifying) never hide a later booking.
3. For each, decides the deadline with `ReservationNoShowRules.DeadlineUtc(checkIn, zone, ArrivalDeadlineExtendedUntilUtc)` and `IsDue(now, deadline)`: exactly at the deadline is due; an earlier approved extension never shortens the 22:00 standard; a later one (also past midnight) is respected; the guest's own estimate never moves it; the historical `NoShowDeadlineUtc` is never read.
4. Queues one `ReservationNoShowReviewDue` event in a short transaction (below).

Nothing else is written: no reservation, demand, assignment, folio or Calendar row, no hint, no delivery, no provider call. Logs carry counts and outcome codes (and internal ids only on a conflict), never a name, e-mail, confirmation number or token.

## Switches (all off by default)

| Setting | Default | Effect |
|---|---|---|
| `Booking:NoShowReminders:WorkerEnabled` | `false` | Starts the host's timer. Off: nothing is scanned. |
| `Booking:NoShowReminders:PropertyIds` | empty | The Properties the scan may look at; validated at start-up like the other pilots (GUIDs only, no duplicates). |
| `Booking:Arrivals:PropertyIds`, `Booking:NoShow:PropertyIds` | empty | Must **also** list the Property, or it is skipped. |
| `Booking:NoShowReminders:DeliveryEnabled` (PR11E) | `false` | The reminder mail exists: handler, template and permission to send. Independent of `WorkerEnabled`. |
| `Booking:NoShowReminders:AdminWebOrigin` (PR11E) | empty | The Admin_Web **https origin** the mail's link points at (`{origin}/arrivals`). Required while `DeliveryEnabled` is true. A bad value (not https, a path other than `/`, a query, a fragment, user info) stops the host at start-up naming the setting, never the value. Static configuration, never read from a request. |

The real Property list and the real origin are the Owner's. No GUID or origin is in any config file.

## The event (contract for PR11E)

- Type `ReservationNoShowReviewDue`, schema version **1**, `PropertyId` in the event envelope.
- Payload (JSON, exactly two fields): `{"reservationId":"<guid>","deadlineUtc":"yyyy-MM-ddTHH:mm:ss.ffffffZ"}` — the deadline **in force**, UTC, whole microseconds. No scan time, name, confirmation number, address, token or text.
- `EventId` = first 16 bytes of SHA-256(`thebha:email-outbox:event:v1:ReservationNoShowReviewDue:{propertyId:D}:{reservationId:D}:{deadlineUtc as above}`) with the UUID version-5 and variant bits set (same scheme as `ReservationConfirmed`, whose id is unchanged and pinned by a test). The same tuple is the same id and payload across restarts, retries, locales and instances; a different deadline is a new event; the same id with other content is reported as a conflict (warning, stored event left as it is, no other id tried).
- Enqueue goes through the existing `IEmailOutbox` on the caller's transaction; a rollback drops the event.

The producer's check is only a snapshot. PR11E re-checks everything before it fans the event out and again before every provider call (below).

## Locking and the race it closes

Per event: (1) the booking's **transition lock** — `ForHoldTransition(holdId)` for a Hold-sourced booking, `ForReservationTransition(reservationId)` for a Direct one — the same lock every cancel, check-in and no-show takes first (`pg_advisory_xact_lock`, released at commit/rollback); (2) under it the booking and Property are read again and the window and deadline decided with a clock read after the lock; (3) the outbox insert; (4) commit. No unit, inventory or folio lock is taken, so no lock cycle with the booking flows is possible. Two producers (two instances, a restart) serialize on the same lock: one queues, the other finds the event (`Duplicate`). A transition that commits first makes the booking ineligible (skipped); one that commits after only finds an event that PR11E will re-check.

Verified by PostgreSQL tests that hold the transition lock, start scans, wait until PostgreSQL reports them waiting on that very key, change the booking or release, and assert the outcome (two producers → one event; check-in or extension between the read and the write → no event, and the next booking is still queued).

## Turning it off / rollback

Set `WorkerEnabled=false` (or empty the Property list) and restart. Events already queued stay `Pending` (no handler) and are harmless; there is no migration to undo.

## Delivery (PR11E)

### What exists, and when

| Condition | Handler + template | Pre-send guard `no-show-reminder.staff` | What happens to a `ReservationNoShowReviewDue` event |
|---|---|---|---|
| `DeliveryEnabled=false` (default) | no | **yes, always** | No handler: the outbox never selects it, it stays `Pending`, spends no attempt, creates no delivery. |
| `DeliveryEnabled=true`, outbox provider not configured | no | yes | Same as above (the PR07 pattern). |
| `DeliveryEnabled=true` and the provider configured | yes | yes | Fanned out, then sent, subject to the outbox's own switches (`Email:Outbox:DispatchEnabled`, `WorkerEnabled`, provider key). `Booking:NoShowReminders:WorkerEnabled` drives only the producer: with it off and delivery on, events already queued and still true are still fanned out and sent. |

**The guard is registered whether or not the handler is.** The outbox sends a delivery of a purpose that has no guard with no check at all, so the guard must never depend on the switches. Two behaviours follow and are both intended: (1) with delivery **off**, an event nobody handles waits `Pending`; (2) with delivery **off** and the dispatcher running, a delivery fanned out **earlier** is stopped for good by the guard (`delivery-disabled`: `Failed` when no attempt can have reached the provider, `NeedsReconciliation` when one may have).

### Fan-out (the handler)

Reads the event strictly (exactly `reservationId` and `deadlineUtc` in the PR11D canonical form, and an event id that is the one derived from Property + reservation + deadline); anything else is refused with a fixed code (`payload-invalid`, `event-id-mismatch`, `reservation-not-found`, `reservation-source-invalid`) and counted by the outbox's normal failure rule. A **valid** event that is no longer true completes with **no delivery** and the reason is logged as a fixed code with the event id: `property-not-enabled` (the Property left the reminder, Arrivals or no-show list), `property-inactive`, `reservation-ended`, `reservation-checked-in`, `reservation-not-confirmed`, `window-closed`, `time-zone-unavailable` (no zone is ever guessed), `deadline-changed`, `not-due`, `no-recipients`. **A completed event is never reopened**: a recipient added later, or a Property that comes back into a pilot, does not resend it. One delivery per current recipient of the Property (`IBookingNotificationRecipients`: opt-outs, address de-duplication, the Property's own fallback only when nobody else remains; never a login address, a guest address or another Property's address); `RecipientKey` is the resolver's stable, address-free key.

### The mail

Vietnamese, plain text and HTML (the existing renderer escapes values in the HTML part). Subject: the Property's name. Body: the Property's name, the deadline on the Property's clock, and one link `{AdminWebOrigin}/arrivals` (no query, fragment, booking id, confirmation number or token). No guest name, contact, booking or payment data. It says the booking reached its review deadline, not that a no-show was confirmed.

### The guard (before every provider call, retries included)

Reads only; no transaction or lock is held across the provider call. It: (1) requires `DeliveryEnabled`; (2) re-reads the event (same id, Property, type, schema version, payload); (3) re-runs the **same** revalidation as the handler on the dispatcher's clock; (4) resolves the Property's roster now and requires a recipient with the **same recipient key AND the frozen address** (a changed address, an opt-out, a disabled Staff member, a lost membership, a fallback that no longer applies, or the same address under another key stops this delivery; it is never moved to somebody else); (5) returns `SendUntil(the window's end)` so the dispatcher re-checks the window on a fresh clock right before the call, and refuses outright when the 20 s call would not finish in time. The window's end is the **first UTC instant at which the Property-local date reaches check-in + 2**, found from the zone's own conversion (never a gap length or offset written in code): an ordinary midnight is that midnight; if the zone skips midnight (a gap) it is the first valid instant of that date; if the whole date is skipped it is the first instant of the next local day that exists; if midnight is repeated it is the **earlier** occurrence in UTC, so a closed window never reopens. If no safe end can be established the event closes with `time-zone-unavailable`. A stop is final. A retry keeps the same delivery id, idempotency key and frozen message; there is no resend path.

**Limit:** the revalidation narrows the race, it cannot close it: a change that commits after the guard's reads can still precede the provider receiving the mail.

### Enable / disable

**Enable (after the checks below):** set the outbox provider and dispatch as the outbox runbook says; set `Booking:NoShowReminders:AdminWebOrigin` and `DeliveryEnabled=true`; list the Property in `Booking:NoShowReminders:PropertyIds`, `Booking:Arrivals:PropertyIds` and `Booking:NoShow:PropertyIds`; then `WorkerEnabled=true` last (it starts the producer). **Disable:** `WorkerEnabled=false` stops new events; `DeliveryEnabled=false` stops mail (queued events wait `Pending`, deliveries already fanned out are stopped by the guard); restart. Removing a Property from any of the three lists makes the next fan-out or send stop for it.

### Before enabling (for Owner and OC)

- **One mail per due booking per recipient.** The contract is one event per booking and one draft per recipient, and the body carries no booking identifier. If many bookings pass 22:00 together, each recipient receives that many near-identical mails. Decide on a digest (one mail per Property per scan) before enabling Riverside; this PR does not change it.
- Confirm recipients (Staff addresses or the fallback) exist for the Property and that the Admin_Web origin is the real one.
- The producer scans only today and yesterday on the Property's clock; the mail is sent only until the start of check-in + 2 days.
