# Runbook — No-show review reminder producer (BHA-CHECKOUT-001-PR11D)

**Not ready to switch on.** This work item only *queues* an internal outbox event when a booking's no-show deadline has been reached. No handler, template, recipient resolution or pre-send guard exists yet (PR11E): an event with no handler stays `Pending` and nothing is sent. **Do not enable it in any environment before PR11E.** Nothing is enabled by this PR and no `appsettings`, deploy or CI file changed.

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

The real Property list is the Owner's. No GUID is in any config file.

## The event (contract for PR11E)

- Type `ReservationNoShowReviewDue`, schema version **1**, `PropertyId` in the event envelope.
- Payload (JSON, exactly two fields): `{"reservationId":"<guid>","deadlineUtc":"yyyy-MM-ddTHH:mm:ss.ffffffZ"}` — the deadline **in force**, UTC, whole microseconds. No scan time, name, confirmation number, address, token or text.
- `EventId` = first 16 bytes of SHA-256(`thebha:email-outbox:event:v1:ReservationNoShowReviewDue:{propertyId:D}:{reservationId:D}:{deadlineUtc as above}`) with the UUID version-5 and variant bits set (same scheme as `ReservationConfirmed`, whose id is unchanged and pinned by a test). The same tuple is the same id and payload across restarts, retries, locales and instances; a different deadline is a new event; the same id with other content is reported as a conflict (warning, stored event left as it is, no other id tried).
- Enqueue goes through the existing `IEmailOutbox` on the caller's transaction; a rollback drops the event.

**What PR11E must re-check before it sends anything** (the producer's check is only a snapshot): the Property (active and still in the reminder, Arrivals and no-show lists); the booking (Confirmed, not checked in, not ended, same Property); the deadline recomputed from the booking now (an extension approved after the event moves it) and still reached; the two-day window; and the recipients (booking-notification recipients, with their own coverage and opt-outs).

## Locking and the race it closes

Per event: (1) the booking's **transition lock** — `ForHoldTransition(holdId)` for a Hold-sourced booking, `ForReservationTransition(reservationId)` for a Direct one — the same lock every cancel, check-in and no-show takes first (`pg_advisory_xact_lock`, released at commit/rollback); (2) under it the booking and Property are read again and the window and deadline decided with a clock read after the lock; (3) the outbox insert; (4) commit. No unit, inventory or folio lock is taken, so no lock cycle with the booking flows is possible. Two producers (two instances, a restart) serialize on the same lock: one queues, the other finds the event (`Duplicate`). A transition that commits first makes the booking ineligible (skipped); one that commits after only finds an event that PR11E will re-check.

Verified by PostgreSQL tests that hold the transition lock, start scans, wait until PostgreSQL reports them waiting on that very key, change the booking or release, and assert the outcome (two producers → one event; check-in or extension between the read and the write → no event, and the next booking is still queued).

## Turning it off / rollback

Set `WorkerEnabled=false` (or empty the Property list) and restart. Events already queued stay `Pending` (no handler) and are harmless; there is no migration to undo.
