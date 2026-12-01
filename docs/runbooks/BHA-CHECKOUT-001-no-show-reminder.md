# Runbook — No-show review reminder: producer (PR11D), delivery (PR11E) and digest (PR11F)

PR11D queues an internal outbox event per booking when its no-show deadline has been reached. PR11E turned that into one e-mail per booking per recipient; **PR11F replaces that path with a digest: at most one e-mail per Property, per recipient and per 5-minute slot**, built from PR11D's events. The mail only asks Staff to look at the Arrivals list; it never confirms a no-show (that stays the Manager's command, PR10B) and never reaches a guest. **Nothing is switched on by any of these PRs**: no `appsettings`, deploy or CI file changed, and no real address or origin is in the repository. Enabling Riverside is a separate operational step after verification (see "Before enabling" at the end).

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

## Delivery: the digest (PR11F; it replaces PR11E's per-booking mail)

### What exists, and when

| Condition | Digest handler + template | Guard `no-show-reminder.digest.staff` | Guard `no-show-reminder.staff` (retired per-booking purpose) | Collector / worker |
|---|---|---|---|---|
| `DeliveryEnabled=false` (default) | no | **yes, always** | **yes, always** (stops every delivery) | does nothing |
| `DeliveryEnabled=true`, provider not configured | no | yes | yes | does nothing |
| `DeliveryEnabled=true`, provider configured, dispatch off | yes | yes | yes | does nothing (needs `Email:Outbox:DispatchEnabled`) |
| delivery, provider and dispatch all on | yes | yes | yes | gathers digests |

There is **no handler for the per-booking event any more**, so the outbox never claims a `ReservationNoShowReviewDue` event; the collector owns its life-cycle. `Booking:NoShowReminders:WorkerEnabled` still drives only the PR11D producer: with it off and delivery on, events already queued and still true are still gathered and mailed. Guards are registered whether or not the handler is, because the outbox sends a delivery of a purpose that has no guard with no check at all.

### The slot and the digest event

`ReservationNoShowReviewDigest` v1: PropertyId on the envelope, payload only `slotStartUtc` (UTC, canonical microsecond form, on a 5-minute boundary). Its id is derived from (digest namespace, Property, slot start), so **one Property and slot is one primary key**: a second collector, a restart or a retry can never make a second digest. With `T` the start of the current 5-minute UTC slot, a pass seals the digest for the slot just closed, `[T − 5 min, T)`. It gathers the Property's **Pending** `ReservationNoShowReviewDue` events with `CreatedAtUtc < T`, in no digest yet, and still valid when read. No history is back-filled (one digest per pass, however old the sources are). A source that commits after its slot was sealed simply waits for the next slot. A sealed digest never takes another member.

### Durable grouping and what a pass writes

The table `NoShowReminderDigestMembers` (migration `AddNoShowReminderDigest`, additive) records which source belongs to which digest. The **source event id is the primary key**, so a source belongs to at most one digest (the database refuses a second); composite foreign keys to the outbox event's `(PropertyId, Id)` keep source, digest and member in one Property, and `Restrict` means an event with a member cannot be deleted. Per Property, one transaction writes the digest event (through `IEmailOutbox`, must be new), the member rows and the source marks, each with its count checked against what was expected; **any mismatch or failure rolls the whole group back** and the next pass tries again. Source outcomes (all safe words): valid → `Completed` / `digested`; stale → `Completed` / `stale-<reason>`; malformed → `Failed` / `payload-invalid`, `event-id-mismatch` or `reservation-not-found` (observable, and never blocking the sources after it: candidates are read in keyset pages of 100 ordered by creation time then id until none is left). A slot with nothing valid makes no digest and no mail. Sources of a Property that has just left a gate are left untouched.

### Fan-out and the mail

The digest handler reads the members, **re-checks each** with the PR11E/C1 rules (Property active and listed in the reminder, Arrivals and no-show lists; booking Confirmed, not checked in, not ended; check-in today or yesterday; current deadline equals the event's and has been reached; inside the window, whose end is the first UTC instant the local date reaches check-in + 2, found from the zone's own conversion for ordinary, skipped and repeated midnights), counts the **distinct reservations still due**, and makes one delivery per current recipient of the Property (opt-outs, address de-duplication, the Property's own fallback only when nobody else remains). Nothing still due, or nobody to tell, completes with no delivery (the reason is logged as a fixed code). The mail is Vietnamese: the Property's name, how many bookings were due **when the digest was made** (a snapshot), and one link `{AdminWebOrigin}/arrivals` (no query or fragment). No guest, contact, booking, payment or token data. It says no no-show has been confirmed. A digest-level defect (payload, id, no members) is refused with a safe code.

### The guard (before every provider call, retries included)

Reads only; no transaction or lock is held across the call. It requires `DeliveryEnabled`; re-reads the digest event and its members; re-checks every member on the dispatcher's clock; requires **at least one source still due**; requires the **same recipient key AND the frozen address** in the current roster; and returns `SendUntil(the latest window end among the sources still due)` (and refuses outright if even that would end before the 20 s call could). When only some sources went stale the same frozen message is sent (its count is the fan-out snapshot and is never re-rendered); when all did, the delivery stops (`Failed`, or `NeedsReconciliation` if an earlier attempt may have reached the provider). A retry keeps the same delivery id, idempotency key and message. A stop is final. **Limit:** the revalidation narrows the race with booking changes, it cannot close it.

### Cutover from PR11E

A per-booking delivery (`no-show-reminder.staff`) queued before the cutover is stopped by its always-registered guard (`legacy-retired`), with delivery on or off; nothing is deleted or re-sent as a digest. A source event PR11E already fanned out is `Completed` and is never gathered; a source still `Pending` is gathered. **A booking whose per-booking mail was fanned out under PR11E before the cutover therefore gets no digest reminder (by design).** Enable `DeliveryEnabled` only after **every** instance runs PR11F: an instance still running PR11E would claim source events and fan them out per booking.

### Lock order (no cycle)

Collector: the Property's collector lock (`BookingAdvisoryLockKeys.ForNoShowReminderDigest`, a class of its own) → rows of that Property's source events and the new digest rows. It **never takes a booking lock** and never waits on one. Producer (PR11D): booking transition lock → `INSERT … ON CONFLICT`. The fan-out handler and the guard only read; the dispatcher touches only the digest event row. Proved on the real interleaving: with the collector held right after its source update, a producer rescan of that booking waits for the collector's transaction (`transactionid`), a second collector waits for the collector lock, and nothing waits on a booking lock; on release all finish with no deadlock.

### Enable / disable

**Enable (after the checks below and once every instance runs PR11F):** the outbox provider and dispatch as the outbox runbook says; `Booking:NoShowReminders:AdminWebOrigin`; list the Property in `Booking:NoShowReminders:PropertyIds`, `Booking:Arrivals:PropertyIds` and `Booking:NoShow:PropertyIds`; `DeliveryEnabled=true` (this also starts the collector); then `WorkerEnabled=true` last (it starts the PR11D producer). **Disable:** `WorkerEnabled=false` stops new events; `DeliveryEnabled=false` stops the collector and the mail (sources wait `Pending`, a digest already fanned out is stopped by the guard); restart. Removing a Property from any of the three lists makes the next pass, fan-out or send stop for it.

### Down (migration)

`Down` locks `NoShowReminderDigestMembers` and then `EmailOutboxEvents` (`NOWAIT`: an open writer on either makes it fail at once with `55P03`) and **refuses while any member row or any digest outbox event exists**; it never deletes anything to pass.

### Before enabling (for Owner and OC)

- Confirm recipients (Staff addresses or the fallback) exist for the Property and that the Admin_Web origin is the real one.
- The producer scans only today and yesterday on the Property's clock. The send window closes at the first UTC instant at which the Property-local date reaches check-in + 2 days.
- A digest is made at most once per 5-minute slot, so a reminder can be up to about 5 minutes after the deadline (plus the dispatcher's own poll).
