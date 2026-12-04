# Runbook — Guest reservation management link, session and estimated arrival (BHA-CHECKOUT-001-PR06)

A guest who booked **directly** (`POST /api/v1/reservations`, no account) can be given a link that opens a private management page for that one reservation. PR 06 is the backend of it: an internal way to issue the link (for the e-mail work item, PR 07), one route that turns the link into a 24-hour session, one private read and one estimated-arrival update. This page is the contract for PR 07 (the e-mail that carries the link), PR 09 (the management page) and the operator. The e-mail that carries the link is PR 07 (`BHA-CHECKOUT-001-booking-confirmation-email.md`); the management page is `BHA-CHECKOUT-001-customer-reservation-management-page.md` (PR 09, Customer_Web).

## The flow

1. **Issue (internal, PR 07).** Inside its own transaction, the mail handler calls `IReservationManagementLinkIssuer.IssueAsync(propertyId, reservationId, ttl?)`. The result carries the raw secret **once**; only its hash is stored.
2. **Deliver (PR 07).** The mail contains a URL with the secret in the **fragment**: `https://<customer-web>/…#<secret>`.
3. **Exchange (PR 09).** The page reads the secret from the fragment, removes it from the address bar (`history.replaceState`), and sends it in the **body** of `POST /api/v1/reservations/{id}/manage/exchange`. The link is consumed and a session cookie is set.
4. **Manage (PR 09).** `GET /api/v1/reservations/{id}/manage` and `POST /api/v1/reservations/{id}/manage/estimated-arrival`, with the cookie.

A GET never consumes a link; there is no GET that accepts a secret.

## Issuance (internal only)

`IReservationManagementLinkIssuer` is an Application interface; **no HTTP route issues, searches for or resends a link.**

| Rule | Detail |
|---|---|
| Who gets a link | Only a **guest-owned Direct** reservation of exactly that `propertyId` (`Source = Direct`, `CustomerAccountId` null). An account-owned, Hold-sourced, other-Property or unknown reservation answers `NotEligible` and writes nothing. |
| Secret | 32 bytes from a CSPRNG, base64url without padding (43 characters, the shape of the guest booking token). Hashed as SHA-256 over `thebha:reservation-management:link:v1:` + secret; the secret is never stored, logged or returned by any route. The result type hides it from `ToString()`. |
| Lifetime | `ttl` omitted = **72 hours**; must be positive and at most 30 days (else `ArgumentOutOfRangeException`). Instants come from `TimeProvider` and are cut to whole microseconds (what PostgreSQL keeps). A link is usable **strictly before** its `ExpiresAtUtc`: at exactly that instant it is expired. |
| Transaction | The caller **must** hold an explicit READ COMMITTED transaction on the same `TheBhaDbContext`; without one the call throws. The link row joins it: the issuer never commits, rolls back or disposes it, and a rolled-back caller leaves no link. So the secret can only be committed together with whatever the caller stores to deliver it (the outbox row). It calls `SaveChanges`, which also flushes anything else the caller has pending. |
| More than one | Each call makes a new link. Earlier links stay valid until they expire or are used. Nothing revokes them. |
| Not done | Not at Direct creation (PR 05 is unchanged), nothing is sent, no outbox event is written by issuing. |

## Exchange

`POST /api/v1/reservations/{reservationId}/manage/exchange`, JSON `{ "token": "<secret>" }` (any other property is `400 request.invalid`). Same antiforgery (`GET /api/v1/auth/csrf`, header `X-CSRF-TOKEN`), CORS (`customer-web` policy: credentialed, configured origins only) and HTTPS handling as the other public POSTs. The customer session is not read here.

- **One transaction.** A single `UPDATE … WHERE TokenHash = @h AND ReservationId = @id AND ConsumedAtUtc IS NULL AND ExpiresAtUtc > @now` decides the winner; the session row is inserted in the same transaction. Concurrent requests: exactly one `200`, the rest `401` (the second waits for the first row lock, re-evaluates, and finds the link used). A failure after the `UPDATE` rolls the consumption back: no session, and the link works again.
- **Answer `200`:** `{ "reservationId", "expiresAtUtc" }` only. The session secret is only in the cookie.
- **Answer `401 reservation.manage-link-invalid`**, one body for: missing, malformed, unknown, expired, already used, a link of another reservation, a reservation that does not exist. A wrong-reservation attempt does not consume the link.
- **Answer `429 booking.rate-limited`** before anything is read (the exchange route's own limit, per connection address; see Settings). **`400 auth.csrf-invalid`** before the action; neither spends the link.
- `Cache-Control: no-store` on every answer of the `/manage` resource, refusals included.

### The cookie

| Attribute | Value |
|---|---|
| Name | `.TheBha.ReservationManagement` (value = the session secret, 43 characters; SHA-256 over `thebha:reservation-management:session:v1:` + secret is stored) |
| Scope | **Host-only** (no `Domain`), `Path=/api/v1/reservations/{id}/manage` **exactly as the exchange request spelled it** (the route accepts an upper-case or 32-digit id; browsers match cookie paths case-sensitively, so the server follows the spelling it was sent and the same URL sends the cookie back). It is never sent to another reservation or to any other route. Use the plain 36- or 32-character id: a braced or parenthesised id is percent-encoded by browsers and would not match the decoded path the server sees |
| Flags | `HttpOnly`, `Secure` (always, even in Development: over plain http a browser or `HttpClient` drops it), `SameSite` = `Authentication:Cookie:SameSite` (the topology the customer and antiforgery cookies use) |
| Lifetime | `Expires` and `Max-Age` = 24 hours from the exchange (the session row says the same instant; the server never trusts the cookie's own expiry, only the row) |

If Customer_Web and the API are different **sites**, the existing `Authentication:Cookie:SameSite` must be `None` for the browser to send this cookie on a cross-site `fetch(…, { credentials: "include" })`; that is a deployment setting shared with the customer session, not changed here.

## Private read and arrival update

- `GET /api/v1/reservations/{id}/manage` → `ReservationManagementDto`.
- `POST /api/v1/reservations/{id}/manage/estimated-arrival` (antiforgery required), body `{ "arrivalDate": "yyyy-MM-dd", "arrivalTime": "HH:mm" }` (other properties: `400 request.invalid`) → the updated `ReservationManagementDto`.

**Who may call (OR, never a fallback).** The signed-in customer who is exactly the reservation's `CustomerAccountId`, **or** a guest holding a live session of that exact reservation and Property. A `.TheBha.Customer` cookie that does not validate is `401 auth.session-invalid` and is never treated as a guest (same rule as the other private reservation routes). Nothing attaches a guest reservation to an account, and no route crosses Properties.

| Caller | Result |
|---|---|
| Valid owner session / valid guest session of this reservation | `200` |
| Signed-in account that does not own it (or the reservation is absent) | `404 reservation.not-found` |
| Guest with no, malformed, unknown, expired or other-reservation session | `401 reservation.manage-session-invalid` (one body; it does not say whether the reservation exists) |
| Invalid customer cookie | `401 auth.session-invalid` |

**Interpretation to confirm:** the management resource serves **Direct reservations only**, for the owner account too. A Hold-sourced reservation answers `404` here (its cancellation lock is the Hold's, not the reservation transition lock this resource must take; the existing `GET /api/v1/reservations/{id}` is unchanged and still serves it).

`ReservationManagementDto` (its own shape; `ReservationDto` is unchanged): the reservation as the guest booked it (`reservationId`, `confirmationNumber`, `status`, `propertyId`, `roomTypeId`, `ratePlanId`, `fullName`, dates, occupancy, `rooms`, `currencyCode`, prices, nights, promotion, cancellation fields), `paymentMethod` (`PayAtProperty`), the folio balance from `IFolioReader` (`ledgerState`, `receivableAmount`, `collectedAmount`, `balanceDueAmount`; `NotRecorded` means no amount), `propertyTimeZoneId`, and `estimatedArrival` (`null` or `{ arrivalDate, arrivalTime, timeZoneId, updatedAtUtc }`). **No e-mail address, phone number, token, hash or customer id.** Since PR12B it also carries `canSelfCancel` (below), a display hint and nothing more; the session still cancels only through `POST …/manage/cancel`.

## Self-cancel (PR12A)

`POST /api/v1/reservations/{reservationId}/manage/cancel` — no body, antiforgery required, `Cache-Control: no-store` on every answer (refusals included, same middleware as the rest of the resource). **`204`** when this request cancelled the reservation **and** when it was already cancelled (a replay); read the state back with `GET /manage`. It never charges a fee, refunds, posts a folio entry or sends an e-mail.

**Off by default.** Only for a Direct pay-at-property reservation at a Property listed in `Booking:ReservationManagement:SelfCancel:PropertyIds` (default empty = off everywhere; no real id is committed or deployed by this item). It is its own list, independent of `Booking:Cancellation:PropertyIds` (stored cutoff, Staff cancel). Turning it on is an Owner decision made after the Customer_Web action exists.

**Credentials.** Only the signed-in owner account, or the guest management cookie of this very reservation and Property. An authenticated account acts **as that account only**: a guest cookie in the same request is ignored, so it can not write to another reservation (the read keeps its either-credential rule, unchanged). The booking access token header, the link secret and anything in a body or query are never read. A `.TheBha.Customer` cookie that does not validate is `401 auth.session-invalid`.

| Caller / state | Result |
|---|---|
| Guest with no, malformed, unknown, expired or other-reservation session (or no such reservation) | `401 reservation.manage-session-invalid`; nothing about the booking, the pilot or the cutoff is revealed |
| Signed-in account that does not own it | `404 reservation.not-found` |
| Access proven, but the Property is not in the self-cancel list, is inactive, or the reservation is Hold-sourced | `404 reservation.not-found` (for a guest and an account alike) |
| Confirmed, not checked in, before the cutoff | `204`, cancelled |
| Already cancelled (this route, public cancel or Staff cancel), access and pilot still valid | `204`; the first cancellation's time, reason and audit are kept, even past the cutoff |
| Checked in; ended as a no-show; cutoff reached or passed | `409 reservation.not-cancellable` (a no-show is stored as `Cancelled` but is never answered as a replay) |

**Cutoff.** The booking's stored `CancellationCutoffUtc` when it has one (refused at exactly that instant or later); otherwise the old rule, only strictly before the Property-local check-in date. An approved no-show extension or the guest's estimated arrival never moves it. A new cancellation keeps the fixed server reason `The booking was cancelled by the customer.`

**One transaction, shared with the public cancel.** The route and `POST /api/v1/reservations/{id}/cancel` run the same code (`ReservationCancellationStore.CompleteAsync`) once the transition lock is held: status, commitment/stock release, assignment cleanup with audit, and one `Cancelled` Public Calendar event per Committed unit, all in one transaction; the board hint is sent only after COMMIT. A replay, a refusal and a rollback write and hint nothing.

**Order and clock.** Access is checked before any lock (only a caller who may manage the booking can make anyone wait). Then the pilot and an active Property; then `BookingAdvisoryLockKeys.ForReservationTransition(reservationId)` (the lock check-in, no-show, Staff cancel and the public cancel take for a Direct reservation); then ownership and pilot again on what the lock shows, with the guest session's expiry read as data. The server clock is read once, after every lock and every query that can wait, and the session expiry and the cutoff are both judged at that instant with nothing awaited between the read and the decision. A request that started before 14:00 or before its session ended, but waited past it, is refused. GET /manage is never used as proof of access for the write.

**Races.** Two POSTs, or a POST against the public or Staff cancel, release and record once (the Staff cancel that loses answers its existing `409`). A check-in that wins makes the cancel `409`; a cancel that wins makes the check-in `409`. A failure inside the transaction rolls everything back and a retry applies it exactly once.

**Not done here.** No fee or refund, no e-mail to the guest, no change to Staff RBAC, cookie scope, session lifetime or CORS. The Customer_Web action is PR12B (below).

## Self-cancel hint `canSelfCancel` (PR12B)

`GET /manage` and the answer of `POST /manage/estimated-arrival` carry one more boolean, `canSelfCancel`, computed the same way for both. It is **a snapshot for showing the "Cancel booking" action, never an authorization**: `POST /manage/cancel` keeps its own contract, access check, locks, clock read and transaction, and decides again.

It is `true` only when, at the server clock read made for this answer, all of these hold:

- the principal is the one the POST accepts: the signed-in account that owns the reservation, or (with no account signed in) a guest management session of this very reservation and Property that has not expired. A request that carries **both** credentials uses the account only, exactly like the POST, so an account that does not own the booking and merely reads it through a guest cookie gets `false`;
- the Property is in `Booking:ReservationManagement:SelfCancel:PropertyIds` (default empty = `false` everywhere) and is active;
- the reservation is Direct pay-at-property (the only kind this resource serves), `Confirmed` and not checked in (a cancelled, no-show or checked-in booking is `false`);
- it is inside the cancellation window, by the same pure rule the cancel uses (`Reservation.IsWithinCancellationWindow`): strictly before the stored `CancellationCutoffUtc` when there is one, otherwise strictly before the Property-local check-in date. The estimated arrival and a no-show extension never move it.

Reading it writes nothing, takes no lock (not the reservation transition lock) and sends no Calendar hint. It adds no endpoint, setting or private data. An older client ignores the field; a newer client treats a missing, `null` or non-boolean value as `false` and still shows the details.

## Arrival requests — early check-in and after-hours arrival (PR12C)

`POST /api/v1/reservations/{reservationId}/manage/arrival-requests` **receives** a request and stores it as a `Pending` row in `ReservationArrivalRequests`. **Pending means received, not approved**: nothing here promises a room, a check-in or a later no-show deadline. Staff read the row through the queue (PR12D) and a Manager decides an after-hours request (PR12E); Admin_Web shows both on `/arrivals` (PR12F, below). Off everywhere by default.

**Body** (nothing else is accepted: an unknown member, such as a zone, a Property, a fee, an actor, an extension or a note, is a `400`): `kind` exactly `EarlyCheckIn` or `AfterHoursArrival` (ordinal: no number, other casing or padding), `arrivalDate` `yyyy-MM-dd` and `arrivalTime` `HH:mm`, both the **Property's wall clock** with no offset. The server never uses its own or the browser's zone.

**Window** (Property wall clock; `ReservationArrivalRequestRules`):

| Kind | Date | Time |
|---|---|---|
| `EarlyCheckIn` | the check-in date | strictly before the Property's `CheckInTime` |
| `AfterHoursArrival` | the check-in date or the day after | strictly after 22:00 of the check-in date (`ReservationNoShowRules.DefaultCutoff`; at exactly 22:00 the existing no-show cut-off applies, so it is not after-hours) and strictly before the check-out time on the check-out date |

A time that does not exist in the Property's zone (the hour skipped when clocks go forward) or happens twice (clocks go back) is refused for both kinds, unlike the estimate, which keeps a repeated time: a request stores one resolved instant (`ArrivalAtUtc`) and never guesses. A **new** request must also be strictly in the future at the decision time. A request of 00:30 on the day after check-in keeps the booking's own dates.

**Two interpretations to confirm.** (1) On a stay longer than one night, "the day after check-in" is open all day, up to the check-out time of the last day: the plain reading of the rule, with no cap of ours. (2) A Property whose time zone id the host cannot resolve answers `409 reservation.arrival-request-unavailable` and writes nothing (fail closed; not a `400`, because the client did nothing wrong).

**Access and order** are the cancel's (PR12A): a signed-in account acts alone (a cookie riding along is ignored); a guest needs a live management session of this reservation and Property; no booking token, link secret or body/query credential is read. Access is proven before the lock; then the gate and an active Property decide a `404` (as for an account that does not own the booking); the reservation's transition lock (`ForReservationTransition`, the one check-in, no-show and cancel take) is taken; access and the gate are judged again; and the guest session's expiry, the booking's state, the replay and the time are all judged at **one clock read made after every wait**. Nothing about the booking is said before access is proven.

| Answer | When |
|---|---|
| `201` | a new `Pending` request was stored (`requestId`, `kind`, `arrivalDate`, `arrivalTime`, `propertyTimeZoneId`, `submittedAtUtc`, `status`; no secret and no personal data) |
| `200` | the same kind and the same date and time were already `Pending`: the stored request, unchanged (original id and `submittedAtUtc`), even if its time has passed since; judged after access, gate and booking state |
| `400` | malformed or unknown body, a kind/date/time outside the window, a time that does not exist or happens twice, or a new request not in the future (`validation.arrival-request-*`, `validation.arrival-time-*`); a different time that is itself invalid is a `400`, not a conflict |
| `401` | a guest with a missing, wrong or expired session; an invalid customer cookie (`auth.session-invalid`) |
| `404` | an account that does not own the booking; a booking outside the gate, at an inactive Property, or a Hold-sourced one |
| `409` | `reservation.arrival-request-exists` (a `Pending` request of this kind has a different time: no edit, replace or withdraw here); `reservation.arrival-request-not-allowed` (checked in, cancelled or ended as a no-show); `reservation.arrival-request-unavailable` (above) |

Every response, refusals included, is `Cache-Control: no-store` (the `/manage` middleware), and the antiforgery token is required.

**What it writes.** Only the request row, in the transaction that holds the lock: no estimate, `CancellationCutoffUtc`, `ArrivalDeadlineExtendedUntilUtc`, reservation version, status, price, folio, stock, assignment, Calendar activity or hint, or outbox. A rolled-back transaction leaves no row and a retry succeeds. If a check-in, cancel or no-show takes the lock first, the request is refused (`409`); if the request takes it first, that command is judged by its own unchanged guards (a Pending early request does not open the check-in before the check-in time, and a Pending after-hours request does not stop the no-show at 22:00). At most one `Pending` request of each kind per reservation is also a database rule (partial unique index), so two identical concurrent requests create exactly one row.

**Gate.** `Booking:ReservationManagement:ArrivalRequests:PropertyIds` (default empty = off everywhere; a bad value stops the host at start-up naming the setting), independent of the self-cancel and cancellation lists. The real list is the Owner's and is never committed.

**Migration.** `AddReservationArrivalRequests` (38) adds one **empty** table, nothing read or backfilled; `Down` locks it (`ACCESS EXCLUSIVE … NOWAIT`) and **refuses while any row exists**, so requests guests made are never dropped to pass a rollback. The table is operational data, listed in `ContentPackSpec.Excluded`. The public error codes (`validation.arrival-request-*`, `validation.arrival-time-*`, `reservation.arrival-request-*`) have VI/EN/FR text in the shared catalog since PR12H, which is the page that sends the request.

## Staff queue of arrival requests (PR12D)

`GET /api/admin/v1/properties/{propertyId}/arrival-requests` lists the requests PR12C received, for the front desk. **Read only, off by default.** `Pending` still means *received, not approved*: nothing here approves, declines, extends a deadline, opens a check-in or charges anything.

**Who and where.** The existing `ReservationArrivalsRead` permission (FrontDesk and Manager) at the route's Property: no Staff session → `401`; a Customer principal is not a Staff session (`401`); no membership at that Property (also a Property that does not exist) → `403`; `LocalGate`, or a Property outside `Booking:ReservationManagement:ArrivalRequests:PropertyIds` (the intake's list, default empty), or an inactive Property → `404`. Authorization runs before the query string is read, and the gate and the active-Property check before its validation, so a closed or inactive route never answers `400`: an inactive Property is `404` whatever `limit` or cursor was sent, and only an active one reports `400` for a malformed value. `Booking:Arrivals:PropertyIds` and the no-show list play no part. `Cache-Control: no-store` on every answer. A valid Property with nothing to show is `200` with `items: []`.

**Which requests.** `Status = Pending`, same `PropertyId` and `ReservationId`, the reservation is `Direct`, `Confirmed` and not checked in, and the stored `arrivalAtUtc` is **strictly after** one server instant taken for the request (not today/yesterday: a request days ahead is listed; one at exactly that instant is not). Checked-in, cancelled and no-show bookings drop out; the rows themselves are kept. Two kinds on one booking are two items; a multi-room booking is one item per request.

**Item** (nothing else): `requestId`, `reservationId`, `kind` (`EarlyCheckIn`/`AfterHoursArrival`), `status`, `arrivalDate` (`yyyy-MM-dd`), `arrivalTime` (`HH:mm`), `timeZoneId`, `arrivalAtUtc`, `submittedAtUtc`. The wall time, zone and instant are the ones stored at intake, never recomputed when the Property's zone later changes. No guest name, contact, token, confirmation number or payment data.

**Paging.** Sorted ascending by `(arrivalAtUtc, requestId)`. `limit` 1–100 (default 50). `afterArrivalAtUtc` (a UTC instant with `Z` or `+00:00`; **URL-encode a `+`**) and `afterRequestId` (a GUID, `D` format) are sent together or not at all. A page is `{ propertyId, items, nextCursor }`; `nextCursor` is `{ afterArrivalAtUtc, afterRequestId }` of the last item when more remain, otherwise `null`. A bad `limit`, half a cursor or a malformed value is `400`. Every page re-applies the Property scope and every filter, so a cursor is only a position: it never widens the scope, and a made-up one reads only this Property's rows. Pages reflect the data at the moment of each read (a request that became ineligible between two pages is simply not there).

**What it does.** Two reads (the Property's active flag, made before the paging is validated, then one page cut at PostgreSQL with `limit + 1`, with the booking state checked in the same statement): no per-item query, no total count, no lock, no write, no Calendar hint, no outbox. *Known limit:* there is no index on `(PropertyId, ArrivalAtUtc)`, so PostgreSQL sorts the Property's Pending rows for each page; fine for a pilot, add an index in its own migration if the table grows large. No migration in this slice.

## Manager decision on an after-hours request (PR12E)

`POST /api/admin/v1/properties/{propertyId}/arrival-requests/{requestId}/decision` with body `{"decision":"Approve"}` or `{"decision":"Decline"}` (exactly those two names, ordinal; any other member such as an actor, deadline, time, fee or reason is a `400`). **Off by default** (the same `Booking:ReservationManagement:ArrivalRequests:PropertyIds` gate as the intake and the queue). It decides **only an `AfterHoursArrival` request of a Direct booking at this Property**; an `EarlyCheckIn` request, a Hold-sourced booking, another Property's request and an unknown id are one alike `404`. It does not accept a fee, a replacement time or a free-text reason, and it never checks a guest in or ends a booking.

**Who and where.** The new `ReservationArrivalRequestDecide` permission: **Manager at this Property only**. Order of answers: `401` (no Staff session, or a Customer principal) → `403` (FrontDesk, or no membership at this Property, also for a Property that does not exist) → `404` (`LocalGate`, a Property outside the gate list, an inactive Property; decided before the body is bound, so a closed route never answers `400`) → `400` (body) → `404` (request not found / out of scope) → `409` (a business conflict, only after the scope is proven). Staff boundary: HTTPS, exactly one approved `Origin` (`403`), a JSON content type (`415`). `Cache-Control: no-store` on every answer.

**What it does, in one transaction under the Direct reservation's transition lock** (the one check-in, cancellation and no-show take): the request is scoped before the lock; under it the Reservation row is locked (`FOR NO KEY UPDATE`) and the request, the Property's flag and zone are read again; the one server clock read comes after all of it. A new decision applies only to a `Pending` request whose `ArrivalAtUtc` is strictly after that instant and whose booking is `Confirmed`, not checked in, not cancelled and not a no-show; otherwise `409`. The decision (`Status`, `DecidedByStaffId`, `DecidedAtUtc`) is the audit and lives on the request row.

- **Approve** re-checks that the stored date/time still means the same instant in the Property's *current* zone for the *current* stay and that 22:00 of the check-in date exists once in that zone; if not, `409` and nothing is written. The deadline then is `max(deadline that applies today, ArrivalAtUtc)`: never shorter, no allowance added, no time from the Manager. `Reservations.ArrivalDeadlineExtendedUntilUtc` is written **only when that lengthens the deadline** (so the Arrivals list, the no-show command and the PR11D reminder, which already read that column, see it; a reminder scan before the new deadline skips the booking by the existing revalidation). The request keeps the deadline that applied (`ApprovedNoShowDeadlineUtc`).
- **Decline** writes the request only; an earlier extension stays.
- **Replay.** A request already decided the same way answers `200` with the stored facts (`replayed: true`, the original time and deadline, even after the booking changed or the requested time passed) and writes nothing; the other decision is `409`. Replays still go through auth, gate and scope.

**Answer** (nothing else): `requestId`, `reservationId`, `status` (`Approved`/`Declined`), `decidedAtUtc`, `noShowDeadlineUtc` (the deadline that applied for an approval, `null` for a decline), `replayed`. The guest contracts and the Staff queue are unchanged (their `status` stays the frozen `Pending`); a decided request leaves the queue through its existing `Pending` filter.

**Side effects, and one to know.** No check-in time, cancellation cut-off, ETA, price, folio, inventory, assignment, Calendar activity, hint or outbox row changes. An approval that lengthens the deadline *does* write the booking's row, so its `version` moves: a check-in, no-show or Staff cancellation that carries the version read before the approval gets a `409` and needs a re-read. A decline, or an approval that does not lengthen the deadline, does not touch the row. *Known limit:* the guest intake only reuses a `Pending` request, so a guest who resends the same request after it was decided creates a new `Pending` one; a Manager can decide it again (an approval of the same time lengthens nothing).

## Guest read of an after-hours request (PR12G)

`GET /api/v1/reservations/{reservationId}/manage/arrival-requests/after-hours`. Backend only, read-only: no schema, no write, no lock, no hint or e-mail, no Front_End. The gate is the intake's `Booking:ReservationManagement:ArrivalRequests:PropertyIds` (default empty = off; this change switches no pilot on). `Cache-Control: no-store` on 200, 401 and 404.

**Who and in what order.** Same principal as the PR12C intake: a signed-in account reads only its own booking (a management cookie beside it grants nothing); a guest needs a live management session of this very reservation. Only the cookies are read: no link secret, booking token, query or body. Access is proven first, then the gate and an active Property, then anything about the booking is said. A guest who cannot prove access, or whose session has expired, gets the one generic 401 `reservation.manage-session-invalid` (a customer cookie that does not validate is 401 `auth.session-invalid`). An account that does not own the booking, a Hold-sourced reservation, a booking outside the pilot or at an inactive Property is 404 `reservation.not-found`. Direct pay-at-property only.

**Answer.** `{ reservationId, canStartAfterHoursRequest, request }`. `request` is `null` when there is no AfterHoursArrival request (EarlyCheckIn is never returned). Otherwise it is the Pending one, else the latest decided one (`submittedAtUtc` descending, then `requestId` descending), cut to one row at PostgreSQL and scoped by Property and reservation. It carries only `requestId`, `status` (Pending, Approved, Declined), `arrivalDate`, `arrivalTime` (`HH:mm`), `timeZoneId` (the intake snapshot), `submittedAtUtc`, `decidedAtUtc`, `approvedNoShowDeadlineUtc`; no Staff actor, note or payment data.

**The deadline is a snapshot.** `approvedNoShowDeadlineUtc` is the value stored at the decision (the deadline that applied then); it is `null` unless Approved. It is never the booking's current no-show deadline: if the booking was extended later, the two differ and this read does not follow the extension.

**`canStartAfterHoursRequest`** is only a hint that a form may be offered: true when the booking is Confirmed, not checked in and has nothing Pending. `POST /manage/arrival-requests` still judges the actual time. A Pending request past its proposed time is still returned as Pending and still blocks a new one; there is no Expired state. A checked-in, cancelled or no-show booking still returns its stored request (the history) with the hint false.

**Evidence.** `ReservationAfterHoursReadTests` (PostgreSQL 18.3): auth/status matrix and mixed credentials, gate off/inactive/expired session, none/Pending/Approved/Declined selection with the tie-break, snapshot different from an extended deadline, terminal bookings, SELECT-only with no transaction or lock (command spy) and an unchanged fingerprint of every table, OpenAPI contract and route registry.

## Admin_Web: "Yêu cầu giờ đến" on /arrivals (PR12F)

Admin_Web only; no backend, schema, CI, deploy, proxy/CORS or shared-auth change, no new navigation, and no pilot is switched on (the gate stays `Booking:ReservationManagement:ArrivalRequests:PropertyIds`, default empty).

**Where and who.** A panel under the Arrivals list, inside the same Staff access gate and Property selector (memberships FrontDesk or Manager only). It owns its reads and its failures: the queue and the Arrivals list are two independent answers, so a refused or failing queue never removes a valid list, and the other way round. The server alone decides access: `401`/`403` reuse the session and permission handling of the other Staff screens, `404` (gate off, inactive or unknown Property) shows "chưa khả dụng tại cơ sở này", never an empty list.

**Reads.** `GET .../arrival-requests` on open, on "Làm mới" and after a decision; no polling. Every answer is checked against the PR12D allowlist (exact member sets, GUIDs, offset-carrying instants, `Pending` only); a wrong shape, or a `propertyId` other than the selected one, shows an error and no data. "Tải thêm" sends exactly the `afterArrivalAtUtc`/`afterRequestId` pair of the last answer (URL-encoded); the server's order is kept and a repeated `requestId` is shown once; "Làm mới" starts again from the first page. A Property switch remounts the panel, a Staff switch remounts the whole gate; sign-out, unmount or a switch drops the rows, the cursor and the dialog and aborts a read still pending, so a late answer is never shown. Rows show the kind, the stored local date/time with its zone and "Đã nhận yêu cầu"; no guest name or contact is added.

**Buttons.** "Duyệt" / "Từ chối" appear only for an `AfterHoursArrival` row when the signed-in Staff holds a **Manager** membership at the selected Property (display only; the server re-checks). FrontDesk and every `EarlyCheckIn` row are read-only ("Chỉ xem").

**Decision.** The dialog shows the stored proposed time and says what the server will do to the no-show deadline (never earlier, never changed by a decline); the browser never computes a deadline and promises no check-in time, price or fee. Opening or closing it sends nothing. Confirming re-checks the scope at that instant (same Staff, same Property, still Manager, the row still in the loaded queue), takes the screen's synchronous write slot (a second click sends nothing) and sends **one** `POST .../decision` with only `{"decision":"Approve"|"Decline"}` — never retried by the UI.

| Answer | Screen |
|---|---|
| `200` matching the request (id, reservation, status = decision) | confirmed result, with the deadline the server returned for an approval, labelled **"Hạn no-show tại thời điểm duyệt"** (the deadline that applied at the decision; on a replay the original one, which can differ from today's), and a note when `replayed` (the original result); queue re-read from the first page; after an **Approved** the Arrivals list of the same Property is re-read so its own "Hạn:" shows the booking's current deadline (the two can differ, e.g. after a later extension; neither overwrites the other) |
| `401` / `403` | data and buttons dropped; session / permission re-check |
| `404` / `409` | "không còn khả dụng hoặc đã thay đổi", nothing applied by this click; queue re-read |
| `400` / `429` | refusal shown, "nothing was written" |
| no answer, `5xx`, or a body that breaks the contract | **"Chưa xác nhận được kết quả"**: the decision may or may not be written, no resend, actions locked until "Đọc lại hàng đợi" succeeds. A row that disappears after that read proves nothing about who decided what. |

A Staff or Property switch, sign-out or leaving the page while a POST is on the wire closes the dialog and drops the answer; the POST may still have been written by the server.

**Local smoke (2026-12-03, isolated PostgreSQL 18.3, API at the PR12F head, production build behind a TLS forwarder, Chrome via Playwright, synthetic data).** FrontDesk: 0 decision POST, buttons absent, a synthetic raw POST answered `403` and wrote nothing. Manager: dialog open/close 0 requests; a double click sent 1 POST; Approve moved the Arrivals deadline 22:00 → 23:50 (`ArrivalDeadlineExtendedUntilUtc` written by the server), Decline left it unchanged; replay, `409`, `404`, a lost answer (server committed, UI claimed nothing) and a fake `502` each sent 1 POST and no retry; paging crossed the 50-row page with the server's cursor; gate listing only A, then empty, showed "chưa khả dụng" with the Arrivals lists intact.

## Customer_Web /manage: send and read an after-hours request (PR12H)

Frontend plus catalog text only: no backend runtime, schema, route, gate or OpenAPI change. The page is the first caller of the PR12C POST and the PR12G GET. **The UI sends only `AfterHoursArrival`** (`{kind, arrivalDate, arrivalTime}`, never an offset, token, fee or deadline). **The displayed deadline is the snapshot stored at the decision**, labelled "no-show deadline when it was approved". **The pilot stays off**: with the gate closed the GET answers 404 and the section is not shown.

- **Read.** After `/manage` is confirmed for the current booking and identity, one GET of the PR12G route; no polling. The answer is checked per state and per reservation (`ManagementContractError` otherwise); only allowlisted members are kept. Pending = "received, not approved" and stays Pending after its time; Approved shows the snapshot deadline in the property's zone; Declined says so. `404` hides the section and keeps `/manage`; `401`/`403` use the page's own failure; a network error or a wrong-contract body offers "Check again" (a GET).
- **Send.** The form opens only while a valid GET of the current view says `canStartAfterHoursRequest === true`, the booking is Confirmed and nothing else of `/manage` is writing. One synchronous hold per `reservation|identity` makes a double click one POST; the CSRF token is read inside the same view guard, so a view replaced before the handoff sends 0 POSTs. A valid `201`/`200` is followed by a GET and only the GET decides what is shown.
- **Unknown result** (network loss, timeout, 5xx, a 2xx that is not the contract after handoff): "we cannot tell yet", no form, only "Check again". The hold survives re-reads of the same booking and identity in the session (not stored); no auto-retry. A record shown afterwards is the one the server returns, not attributed to the click. `400`/`429`/"token not sent": an error text and the form stays for the visitor's next click; `404`/`409`: read again and follow the server (a `409` shows its own catalog text); `401`/`403`: drop the data and use the page's session flow.
- **Excluded with the arrival update and the cancellation only for the client's own POST turn**, in both directions: while the after-hours POST is out the other two wait, and while either of them is saving or cancelling the request cannot be sent. The UI rule (`afterHoursBusy`, only `sending`) and the controller (the in-flight marker) share it. The moment the POST ends, in any way, the lock is gone: a follow-up GET that has not answered (verifying, or the read after a 404/409 refusal), an unknown result, or a later GET showing Pending, none or 404 shut only the after-hours form and a second send (the hold); the arrival update and the cancellation follow their own guards, and a late GET opens no form for a cancelled booking or another view (C1, C2). A hung GET therefore holds only the after-hours section.
- **Evidence (PR12H).** Service, controller and mounted-page tests (RED by mutation: dropping the synchronous hold, and dropping the hold check on re-read, each fail three tests). Browser smoke on a production build in the same-origin proxy mode, real API, isolated PostgreSQL 18.3, synthetic data: gate on, a guest through the link (1 exchange POST, one double click = 1 POST then 1 GET, reload = GET only, a Staff approval shows the snapshot label after a GET), a decline, a lost answer after the server stored the row (still 1 POST, "Check again" is a GET), an account owner (1 CSRF GET, 1 POST, 1 GET); gate off: 404, section hidden, 0 POST.
- **Not covered.** A real deployment, a real e-mail link (the smoke inserts the link row), EarlyCheckIn, fees, any pilot switch.

## Staff folio balance read (PR13A)

`GET /api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/balance` — a Manager reads what the ledger says about one Reservation. Read only. Cash is recorded by the separate route below (PR13B).

- **Who and where.** The `ReservationFolioRead` permission: **Manager with a membership at that Property**. FrontDesk, a global website right and a Manager of another Property get `403`; no Staff session `401`. `LocalGate` mode does not serve the route (`404`).
- **Gate.** `Booking:Folio:PropertyIds`, **empty by default = off everywhere** (`404` for every Property). Riverside is only the future rollout target: no Property id is committed here and the pilot is not on. A Property outside the list, an inactive one, a Reservation that does not exist or belongs to another Property, a Hold-sourced one and a non-VND one all return the same `404`.
- **Answer.** Exactly `reservationId`, `currencyCode` (`VND`), `ledgerState`, `receivableAmount`, `collectedAmount`, `balanceDueAmount`. The three amounts are whole-đồng integers as **strings** (a JSON number loses precision above 2^53 in JavaScript); `0` and a negative sign are kept as the ledger gives them (a negative balance due is an overpayment). Every answer, errors included, is `Cache-Control: no-store`. No entries, gateway fee, posting key, actor, guest data or payment method.
- **Reading `NotRecorded`.** `ledgerState: "NotRecorded"` with the three amounts `null` means the Reservation has **no RoomCharge** in its ledger: nothing is known about what is owed or paid. It does **not** mean unpaid, and it does not mean paid. Do not fall back to the booking's price.
- **What does not count.** The booking's status (checked in, cancelled, no-show) is never read as collected, waived or refunded money: a cancelled booking keeps exactly the ledger it has. The numbers come only from the folio ledger (`IFolioReader` and `ReservationBalance.From`), never from `Reservation.TotalAmount`.
- **Evidence (PR13A).** Integration tests on PostgreSQL 18.3 over HTTP (roles, Properties, gate, scope, ledger-derived numbers with a price that differs, a value above 2^53, `NotRecorded`, no write and no hint, OpenAPI), each new guard mutation-checked.

## Staff cash payment (PR13B)

`POST /api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/cash-payments` with header `Idempotency-Key` (one canonical, non-empty UUID) and body `{"amount":"<digits>"}` — a Manager records cash **already received at the desk** as one Payment of the reservation's folio. Press it only after the money is in hand.

- **Who and where.** The new `ReservationFolioPaymentRecord` permission: **Manager with a membership at that Property**, on the Staff write boundary (HTTPS, Staff cookie, one approved `Origin`, JSON). The read permission, FrontDesk and a global website right do not stand in for it (`403`; no session `401`).
- **Both gates default to closed.** The Property must be listed in **both** `Booking:Folio:PropertyIds` and `Booking:Folio:CashPaymentPropertyIds` (each empty by default; a bad value stops the host naming the setting). A Property outside either, an inactive one, a reservation that is missing, of another Property, Hold-sourced or not VND, and `LocalGate` mode all answer the same `404`, before the header or body is read. Riverside is only the future rollout target: no Property id is committed and the pilot is not on.
- **Body and header.** `amount` is a string of ASCII digits for a positive whole number of đồng without sign, fraction, space or leading zero, at most 9223372036854775807; a JSON number, an unknown member, a **repeated** `amount` (same or different value, spelled with an escape or another case) or a missing/duplicate/non-UUID key is `400`, always with the same fixed public message (`errors.request`): it never carries parser, binder or type text or the caller's input. The client sends no actor, time, currency, kind, reason or reference.
- **What is recorded.** One `Payment` with the Staff session as actor and the server time, only for a Direct VND booking that is still Confirmed (a checked-in one is), whose folio is `Recorded`, with a positive balance and an amount that does not exceed it (a part payment or exactly what is due). Otherwise `409` and nothing is written (cancelled or no-show booking, `NotRecorded`, zero or negative balance, amount above the balance, key reused for another amount or Staff member). `201` for a new entry, `200` for a replay.
- **Answer.** Exactly `reservationId`, `paymentEntryId`, `amount` (string), `currencyCode` (`VND`), `recordedAtUtc`. No balance, posting key, actor or guest data. Every answer is `Cache-Control: no-store`. Read the new balance with the PR13A route.
- **When the result is unknown** (timeout, lost connection, a `5xx`): do **not** treat the money as not recorded and do **not** make a new key. Send the **same request with the same `Idempotency-Key`**: if it was recorded you get `200` with the original entry (same id and time, nothing written again), even after the balance reached zero or the booking was cancelled; if it was not, it is recorded now (`201`). A different amount or another Staff member with that key is `409`.
- **Locks.** One READ COMMITTED transaction: the reservation's transition lock (the one cancel, check-in and no-show take), then the folio lock as the leaf; the booking state is re-read under them. A cancellation that is already running wins (the payment is `409`); a payment that is already running keeps its entry through the cancellation.
- **Evidence (PR13B).** Integration tests on PostgreSQL 18.3 over HTTP: roles/Property/session/Origin matrix, both gates, scope, strict header and body, amounts and balances read back through PR13A, replay and conflicts, same-key and different-key races, cancel versus payment in both orders, a posting still in progress, a failed commit and a lost answer; each guard mutation-checked.
- **Not in this release.** Refund or correction of a cash entry, a UI to record cash (the read-only balance view is PR13C, the cash form PR13D, both below), card/QR/gateway payments, fees, receipts to the guest, e-mail or a board hint.

## Admin_Web: "Xem số dư" on /arrivals (PR13C)

Frontend only (`Front_End/Admin_Web`): no backend, API, permission, schema or rollout-setting change. It is the first caller of the PR13A read.

- **Where.** On every row of the Arrivals list ("Khách đến"), a **"Xem số dư"** button in an extra column "Số dư". It exists only when the signed-in Staff holds a **Manager** membership at the **selected** Property. A FrontDesk at that Property, and a Manager of another Property while this one is selected, see neither the button nor the column and the page sends no folio request for them (display only; the server still decides: 401, 403, 404).
- **When it reads.** Never on page load, never per row, no prefetch, no polling. Pressing the button opens one dialog that sends **one** `GET .../reservations/{reservationId}/folio/balance` for that booking (credentialed, `no-store`, the same direct/proxy base as every Staff read). **"Đọc lại"** (a shown balance) and **"Thử lại"** (after a failure, on the Admin's shared error panel) each send one more GET, only when pressed, and empty the dialog first. Loading and errors use the shared `LoadingPanel` / `ErrorPanel`. Closing sends nothing.
- **Scope of the list.** Only the bookings the Arrivals list already shows (confirmed, not checked in, due today or yesterday on the Property's clock). There is no booking search and no balance read for any other booking from this page.
- **What it shows.** Only the server's three figures: "Khoản phải thu", "Đã thu", "Số dư", each exactly as sent (a string; digits are grouped by text, never through a JS number, so a value above 2^53 keeps every digit). A positive balance reads "Còn phải thu …", `0` reads "Đã thu đủ", a **negative** balance reads "Thu vượt …" (an overpayment; the sign stays on the figure). The browser never recomputes a figure and never reads the booking price.
- **`NotRecorded`.** The ledger has no RoomCharge for the booking: the dialog says **"Chưa ghi nhận số dư folio"** with no figure. It is not `0` and not "unpaid" (and not "paid").
- **What is refused before it renders.** The answer must be exactly the PR13A object for the booking that was asked (`reservationId` compared as a GUID), `currencyCode` `VND`, `ledgerState` `Recorded` (three whole-number strings inside Int64: no sign other than `-`, no `-0`, no leading zero) or `NotRecorded` (three `null`s); anything else is "Không đọc được câu trả lời" with "Thử lại", never a figure.
- **Failures.** `401` follows the Staff session flow (sign-in again). `403` says the permission is missing and re-reads the session. `404` says "Số dư chưa khả dụng cho đơn này" and guesses no reason (gate off, inactive Property, unknown, Hold-sourced and non-VND bookings all look the same). A network failure or a bad payload offers "Thử lại". The server's own error text is never shown. A failed balance read never removes the Arrivals list or the request queue.
- **Ownership.** The dialog belongs to one Staff member, Property, booking and opening. Closing it, switching booking or Property, a different Staff member, a sign-out or leaving the page unmounts it: the read is aborted, the figures are gone, and a late answer (even for the same booking opened again) is dropped. The balance read stores nothing in the browser and logs nothing (PR13D adds one recovery record for a cash send, see below).
- **No POST in PR13C.** The balance read itself sends no `POST`; the cash form is PR13D below. The pilot stays **off by default** (`Booking:Folio:PropertyIds` empty): nothing here turns it on.
- **Evidence (PR13C).** Vitest: the client (wire, statuses, strict parser, Int64 matrix) and the mounted page inside the real gate (roles, Properties, 0 GET before a click, one GET per opening, re-read, positive / zero / negative / above 2^53 / `NotRecorded`, 401/403/404/bad payloads, late answers after close / reopen / Property / Staff / sign-out, nothing stored, 0 non-GET); the guards were mutation-checked. Browser smoke: production build of Admin_Web (**direct mode**: the browser at `https://localhost:3001` calls the API at `https://localhost:7145` with credentials; the same-origin proxy mode was not smoked), real API, isolated PostgreSQL 18.3, synthetic data: Manager one GET per opening and a re-read on request; FrontDesk no action and no folio request; positive, zero, negative, above 2^53 and `NotRecorded`; gate off shows "chưa khả dụng" with the list intact; no POST to `folio` or `cash-payments`.

## Admin_Web: record cash from the balance dialog (PR13D)

Frontend only (`Front_End/Admin_Web`): no backend, API, permission, schema or rollout-setting change (PR13D0 had already let the browser send `Idempotency-Key` to this one route). It is the first caller of PR13B. The server still decides permission, both gates and every rule; the browser only offers the action.

- **When it is offered.** In the PR13C dialog, only for a Manager at the selected Property, only when the balance just read is `Recorded` and positive. Opening, closing, cancelling, reloading or re-reading sends no `POST`. The form reminds the Manager to confirm **only after the cash is in hand**.
- **Amount.** Plain digits, a positive whole number of đồng, inside Int64 and not above the balance shown (string/BigInt only, never a JS number). A confirm step shows the amount before anything is sent.
- **One send.** "Xác nhận đã nhận tiền" takes the page's write slot synchronously, so a double click is one `POST`. The request is `POST .../folio/cash-payments` through the same Staff helper (direct or same-origin proxy), exactly one canonical-UUID `Idempotency-Key`, body only `{"amount":"…"}`.
- **"Recorded".** Only on HTTP `201` or `200` (any other `2xx`, such as `202` or `204`, is "not confirmed" whatever its body) with exactly the PR13B receipt for this booking and the amount that was sent (`VND`, valid payment id, valid time). The internal receipt is shown, then the balance is **re-read from the server** (no subtraction in the browser); if that read fails the recorded result stays and "Đọc lại" retries the read.
- **Answers.** `401`/`403` follow the Staff flow, `404` says "Thao tác chưa khả dụng" (gate off, unknown, etc.: no reason is guessed), `400` a fixed message, `409` asks for a balance re-read. The server's text is never shown. Nothing is recorded unless a valid receipt came back.
- **When the result is unknown** (timeout, lost connection, `5xx`, or a `2xx` that is not the right receipt) the dialog says **"Chưa xác nhận được kết quả"**. The tuple (Staff, Property, booking, amount, key) is kept in this tab's `sessionStorage` (written and read back **before** the `POST`; if storage is unusable nothing is sent). New sends for that booking are locked; a balance read does not resolve it. **"Đối chiếu bằng lần gửi cũ"** resends the same booking, amount and key (never a new key, never an edited amount, never automatic): it returns `200` with the first receipt if it was recorded, or records it now (`201`). A `4xx` on a reconcile keeps the record. The record is dropped only on a valid receipt or a definite refusal of the **first** send, and only while the stored tuple is still exactly the one that was sent (Staff, Property, booking, amount and key): a late answer of an earlier attempt never removes a newer attempt's record, and a missing, corrupt or unreadable record is left as it is.
- **Reload.** In the same tab the unconfirmed attempt reappears in a panel on /arrivals once Staff and Property are verified, even if the booking has left the list, and sends nothing by itself. Another Staff member's record for the same booking blocks new sends and points to reconcile without showing amount or key.
- **Limit (operational).** The record lives in **one tab's `sessionStorage`**: a closed tab, another browser or cleared storage loses it. Then do **not** press record again for that booking: read the balance (PR13C) and, if it still looks unpaid, check the Payment entries with the on-call engineer before taking the cash again. Nothing else is stored (no balance, receipt, guest data or credentials) and the key and amount are never logged.
- **Evidence (PR13D).** Vitest: client (wire, receipt parser, outcome table), tuple store, mounted page inside the real gate and a mocked-host file for the late-answer and write-slot guards; 14 guard mutations were run and all caught. Browser smoke on the production build against the real API, isolated PostgreSQL 18.3, synthetic data, in **both direct and same-origin proxy mode**: double click = one `POST`, `201`, one Payment, balance re-read; response lost after the commit (`route.fetch()` then abort) shows "Chưa xác nhận", same-tab reload sends no `POST`, reconcile with the same key answers `200`, SQL shows exactly one Payment; FrontDesk has no action; write gate off with the read gate on answers `404` ("Thao tác chưa khả dụng") and writes nothing. The pilot stays off by default.

## Estimated arrival

Informational only: it never changes a hold, status, inventory, price, fee, cancellation or no-show rule, folio, Calendar row or outbox event.

- `arrivalDate` is exactly `yyyy-MM-dd` and `arrivalTime` exactly `HH:mm` (24 h, whole minutes). Anything else (`9:30`, `21:30:00`, `21:30+07:00`, `…T…Z`, `24:00`) is `400` (`validation.arrival-date-invalid` / `validation.arrival-time-invalid`). They are the **Property's wall clock**: no offset is accepted, nothing is converted through the server's zone, and nothing is stored as an instant, so there is no offset to guess across a daylight-saving change.
- The date must be the **check-in date or the next day** (overnight arrivals): else `400 validation.arrival-out-of-window`. A wall time that does not exist in the Property's zone (the skipped hour when clocks go forward) is `400 validation.arrival-time-nonexistent`; one that occurs twice (clocks go back) is kept as stated. No "in the past" rule is applied.
- Stored in `ReservationArrivalEstimates` (one row per reservation, replaced by each update): date, time, the Property's `TimeZone` id **copied at write time**, `UpdatedAtUtc`.
- A **cancelled** reservation answers `409 reservation.arrival-not-changeable` (it can still be read).
- **Serialization against cancellation.** After authorizing, the update takes `BookingAdvisoryLockKeys.ForReservationTransition(reservationId)` (the lock a Direct cancellation takes), then re-reads authorization and `Status` under it and writes in the same transaction. A caller with no valid access is refused **before** the lock, so only an authorized caller can make a request wait. An update and a cancellation never interleave: whichever takes the lock second sees the other's result.

## Settings

| Setting | Default | Effect |
|---|---|---|
| `Booking:ReservationManagement:SelfCancel:PropertyIds` | empty (off) | Properties where `POST /manage/cancel` works (PR12A); a bad value stops the host at start-up naming the setting. |
| `Booking:ReservationManagement:ArrivalRequests:PropertyIds` | empty (off) | Properties where `POST /manage/arrival-requests` works (PR12C); a bad value stops the host at start-up naming the setting. |
| `Booking:Folio:PropertyIds` | empty (off) | Properties where a Manager may `GET …/folio/balance` (PR13A); a bad value stops the host at start-up naming the setting. |
| `Booking:Folio:CashPaymentPropertyIds` | empty (off) | Properties where a Manager may `POST …/folio/cash-payments` (PR13B); the Property must also be in `Booking:Folio:PropertyIds`; a bad value stops the host at start-up naming the setting. |
| `Booking:ReservationManagement:RateLimiting:PermitLimit` / `WindowSeconds` | 10 / 60 | Per connection address (forwarded headers only from the configured trusted proxy), only on the exchange route; the host does not start unless both are positive. The 429 is `booking.rate-limited` (the `/api/v1/reservations` prefix wording), `no-store`. |
| `Authentication:Cookie:SameSite` | `Lax` | Shared with the customer and antiforgery cookies. |

Link lifetime (72 h, `ttl` argument) and session lifetime (24 h) are constants in `ReservationManagementRules`, not settings.

## Migration and rollback

Migration `AddReservationManagementAccess` only adds three tables, **empty on deploy**, nothing read or backfilled: `ReservationManagementLinks` (hash, expiry, `ConsumedAtUtc`; unique `TokenHash`), `ReservationManagementSessions` (hash, expiry; unique `SessionHash` and unique `LinkId`, so one link makes one session) and `ReservationArrivalEstimates`. All three reference `Reservations(PropertyId, Id)` (Restrict), so a row can only name a reservation of its own Property.

`Down` locks the three tables (`ACCESS EXCLUSIVE … NOWAIT`) and **refuses while any row exists in any of them**: a link or session is a guest's access, and an estimate is something the guest said; dropping them would destroy it silently. Stop issuing links, let sessions expire, and clear the rows deliberately before going back. Rolling the application back below this release is safe for existing data; the rows simply stop being consulted.

PR12E adds `AddArrivalRequestDecisions` (migration 39), additive on `ReservationArrivalRequests`: three NULL columns (`DecidedByStaffId`, `DecidedAtUtc`, `ApprovedNoShowDeadlineUtc`), the status check widened to `Approved`/`Declined`, a shape check (a `Pending` row carries none of them; a terminal row is `AfterHoursArrival` with its actor, a decision time between submission and the requested instant and, for an approval, a deadline not before that instant) and an FK from the actor to `StaffAccounts` (`Restrict`). Every existing row is `Pending` and is kept as it is. Its `Down` locks the table (`NOWAIT`) and **refuses while any request is decided or carries a decision column**; with only `Pending` rows left it drops the columns, keeps those rows and restores the old status check. Nothing is deleted to make it pass.

## Handoff

**PR 07 (e-mail).** Issue inside the transaction that writes the delivery; put the secret in the URL fragment only (never the path or query: they reach logs, proxies and `Referer`); send the page `Referrer-Policy: no-referrer`; never log, store in the outbox payload or render the secret anywhere except the one mail body. The outbox event contract is unchanged (`ReservationConfirmed` payload is `{"reservationId"}`); the handler decides when to issue (this release does not issue at creation).

**PR 09 (page) — done in Customer_Web (`BHA-CHECKOUT-001-customer-reservation-management-page.md`).** The contract it follows: spell the reservation id the same way in the exchange and in every later `/manage` call (the cookie path follows the exchange's spelling). Read the fragment, call `exchange` once with `credentials: "include"`, clear the fragment, then use `GET /manage` and the arrival update with the cookie and a CSRF token. Treat any `401` on `/manage` as "this session ended" and ask for a new link; the page must not retry an `exchange` with the same secret.

**Known limitation — a lost exchange response.** If the exchange commits but the response never reaches the browser, the link is spent and the session secret was never stored in a recoverable form: nothing can reissue that session or revive that link. The guest needs a **new link** (a resend flow does not exist in this release). The same holds when a link expires unused.

## Not in this release

Resend/search/public issuance routes (and no resend UI on the PR 09 page), a way to cancel or change a reservation from a management session, attaching a guest reservation to an account, management of a Hold-sourced reservation, session revocation or logout (a session ends only at its expiry), revoking older links when a new one is issued, e-mail handler/template/worker, a setting for the two lifetimes.
