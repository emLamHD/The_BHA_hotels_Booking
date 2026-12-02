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
| `Booking:ReservationManagement:RateLimiting:PermitLimit` / `WindowSeconds` | 10 / 60 | Per connection address (forwarded headers only from the configured trusted proxy), only on the exchange route; the host does not start unless both are positive. The 429 is `booking.rate-limited` (the `/api/v1/reservations` prefix wording), `no-store`. |
| `Authentication:Cookie:SameSite` | `Lax` | Shared with the customer and antiforgery cookies. |

Link lifetime (72 h, `ttl` argument) and session lifetime (24 h) are constants in `ReservationManagementRules`, not settings.

## Migration and rollback

Migration `AddReservationManagementAccess` only adds three tables, **empty on deploy**, nothing read or backfilled: `ReservationManagementLinks` (hash, expiry, `ConsumedAtUtc`; unique `TokenHash`), `ReservationManagementSessions` (hash, expiry; unique `SessionHash` and unique `LinkId`, so one link makes one session) and `ReservationArrivalEstimates`. All three reference `Reservations(PropertyId, Id)` (Restrict), so a row can only name a reservation of its own Property.

`Down` locks the three tables (`ACCESS EXCLUSIVE … NOWAIT`) and **refuses while any row exists in any of them**: a link or session is a guest's access, and an estimate is something the guest said; dropping them would destroy it silently. Stop issuing links, let sessions expire, and clear the rows deliberately before going back. Rolling the application back below this release is safe for existing data; the rows simply stop being consulted.

## Handoff

**PR 07 (e-mail).** Issue inside the transaction that writes the delivery; put the secret in the URL fragment only (never the path or query: they reach logs, proxies and `Referer`); send the page `Referrer-Policy: no-referrer`; never log, store in the outbox payload or render the secret anywhere except the one mail body. The outbox event contract is unchanged (`ReservationConfirmed` payload is `{"reservationId"}`); the handler decides when to issue (this release does not issue at creation).

**PR 09 (page) — done in Customer_Web (`BHA-CHECKOUT-001-customer-reservation-management-page.md`).** The contract it follows: spell the reservation id the same way in the exchange and in every later `/manage` call (the cookie path follows the exchange's spelling). Read the fragment, call `exchange` once with `credentials: "include"`, clear the fragment, then use `GET /manage` and the arrival update with the cookie and a CSRF token. Treat any `401` on `/manage` as "this session ended" and ask for a new link; the page must not retry an `exchange` with the same secret.

**Known limitation — a lost exchange response.** If the exchange commits but the response never reaches the browser, the link is spent and the session secret was never stored in a recoverable form: nothing can reissue that session or revive that link. The guest needs a **new link** (a resend flow does not exist in this release). The same holds when a link expires unused.

## Not in this release

Resend/search/public issuance routes (and no resend UI on the PR 09 page), a way to cancel or change a reservation from a management session, attaching a guest reservation to an account, management of a Hold-sourced reservation, session revocation or logout (a session ends only at its expiry), revoking older links when a new one is issued, e-mail handler/template/worker, a setting for the two lifetimes.
