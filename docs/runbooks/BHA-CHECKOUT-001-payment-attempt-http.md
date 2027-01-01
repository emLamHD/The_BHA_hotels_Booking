# Runbook — Payment attempt over HTTP (BHA-CHECKOUT-001-PR15C1 boundary, PR15C2 session)

`POST /api/v1/payment-attempts` creates a payment attempt (an internal 15-minute Hold plus a `PaymentAttempt`), opens a hosted payment session for it and answers `201` with the link; the same request sent again is a replay answered `200`. `GET /api/v1/payment-attempts/{attemptId}` reads it. Online payment stays **OFF**: no Property is allowed by default and **the runtime registers no payment provider** (no adapter exists, and the provider is still an open Owner decision), so a new attempt is refused at the gates (the default empty allowlist: `409 payment.online-unavailable`; a Property allowed but no provider: `503 payment.provider-unavailable`) and writes no Hold or attempt. The only provider that exists is a fake in the test assembly.

## Switches

| Setting | Default | Effect |
|---|---|---|
| `Booking:OnlinePayment:PropertyIds` | none | Properties that may take a NEW attempt. Non-empty GUIDs, no duplicates, no alias: a bad value stops the host at startup. Nothing here selects a provider, and an allowlist alone opens nothing. |
| `Booking:AcceptingNewReservations` | `true` | Shared global stop (`503 booking.closed`). |
| `Booking:OnlinePayment:GuestReadCookie:Enabled` | off | Lets a guest read an attempt with a read-only cookie (see *Guest read cookie*). Only the text `true` (any case) turns it on. Needs the storefront origin in `Cors:AllowedOrigins`, and the storefront and `/api` on one origin. |
| `Booking:OnlinePayment:RateLimiting:PermitLimit` / `WindowSeconds` | `10` / `60` | Limit on the POST only, per client address (the trusted-proxy settings decide the address). |

A new attempt needs all three: the stop open, the Property listed, and a registered `IPaymentCheckoutGateway` (its `Provider` becomes the attempt's provider). They are checked in this order: global stop (`503 booking.closed`) → Property not in the allowlist (`409 payment.online-unavailable`, which includes the default empty list) → no provider (`503 payment.provider-unavailable`). A refusal at one of them stops before the e-mail quota and the stock locks and writes no Hold or attempt. An existing attempt is **replayed whatever the three are now**.

## POST

Headers: `Idempotency-Key` (one lower-case UUID), `X-Payment-Attempt-Token` (guest only: client-generated, 32 random bytes, base64url without padding, refused with a session), `X-CSRF-TOKEN`. Each is read raw and sent once: a repeat or a comma-joined value is `400`. Body: the booking fields plus `option` (`Full` or `Deposit30`, exact), `expectedTotalAmount` and `expectedPayableAmount` as whole-đồng digit strings (no sign, separator or leading zero; a JSON number is refused). Unknown members and unreadable bodies are `400 validation.body-invalid` with no framework text. A rejected session cookie is `401 auth.session-invalid`, never a guest.

Steps, each in its own transaction scope:

1. **Tx A** (one READ COMMITTED transaction; the headers, body and credential are validated first): the idempotency key lock, then the replay (owner, the 24-hour guest window, the fingerprint) before the stop, the allowlist, the provider, the quota, the price and the stock; for a new attempt the e-mail quota lock, the room-type and per-night locks, the shared offer evaluator, and one Hold plus one attempt together.
2. **Tx B**: the gateway call, **outside** every transaction and lock, with the attempt's own stored `ProviderReference`, payable amount and expiry. At most one gateway call per HTTP request; a retry never makes a new reference. The gateway is asked at most once per request even when two requests with one key arrive together: both ask for the same reference and the adapter makes it one session.
3. **Tx C1**: a short transaction under `BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId)` that keeps the session reference once (the same one again changes nothing; another one is refused and the stored one kept) and moves `Initiated` to `AwaitingPayment` only while the attempt is unexpired. The row and the clock are read after the lock. An `Initiated` attempt found at or after its expiry becomes `Expired` (the Hold is not touched) and still keeps the reference; a status that moved on (`Confirmed`, `NeedsReview`, `Cancelled`, `Failed`) is never lowered.

The clock is read before the gateway call and again before a link is shown. `now >= ExpiresAtUtc` is expired and final: nothing is reopened or extended.

| Outcome | HTTP | Code |
|---|---|---|
| Created and the session is usable | 201, `Location: /api/v1/payment-attempts/{id}` (relative; never built from the Host header) | — |
| Replay with a usable session; or a replay of `Confirmed`/`NeedsReview`/`Cancelled`/`Failed` (link `null`) | 200 | — |
| Property/room type/rate plan not found | 404 | `booking.selection-not-found` |
| Guest replay after the 24-hour window, or not the owner | 404 | `payment.attempt-not-found` |
| Stop on, new attempt | 503 | `booking.closed` |
| Property not allowed, new attempt | 409 | `payment.online-unavailable` |
| No capability, or another provider's, or none for a replay that needs the gateway | 503 | `payment.provider-unavailable` |
| Gateway timeout / temporary error / unknown outcome, a reference or link the server refuses, a stored session that conflicts | 503 | `payment.session-unavailable` |
| At or after expiry, or `Expired` | 409 | `payment.attempt-expired` |
| Same key, other body | 409 | `payment.idempotency-conflict` |
| Price changed | 409 | `payment.price-changed` (adds `totalAmount`, `payableAmount` as digit strings and `currencyCode`) |
| Not enough rooms / no price for the stay / price out of range / amount not chargeable / offer cannot be held | 409 | `payment.rooms-unavailable` / `payment.pricing-unavailable` / `payment.pricing-out-of-range` / `payment.amount-unsupported` / `payment.offer-not-bookable` |
| Quota of attempts holding rooms for one e-mail | 429 | `payment.quota-exceeded` |
| Rate limit of the address (answered before anything else) | 429 | `payment.rate-limited` |

After a `503 payment.session-unavailable` the attempt and its Hold are kept with their original expiry: send **the same key, body and credential** again; the retry is a `200` replay once the session can be opened and recorded (it may be `503 payment.session-unavailable` again, or `409 payment.attempt-expired` if the attempt has expired meanwhile). No time to retry is promised and `Retry-After` is never sent. A cancelled request is not turned into an answer. A database failure before Tx C1 commits is the sanitized `500`; the same request retries the same attempt and reference.

## GET

The owner (customer session, the guest's token within 24 hours of creation, or the guest read cookie below) gets `200` with `attemptId`, `status`, `currencyCode`, `totalAmount`, `payableAmount` (strings), `expiresAtUtc`, `checkoutUrl` and `serverTimeUtc`. `serverTimeUtc` is on this `200` only (never on a `POST` answer): the API clock's one reading that also judged `checkoutUrl`'s expiry, so `serverTimeUtc >= expiresAtUtc` means the server holds the attempt elapsed, and `expiresAtUtc - serverTimeUtc` is the time left. A client times that on a monotonic clock; its own wall clock, the HTTP `Date` header and a `null` link alone prove nothing about expiry. `checkoutUrl` is the payment page **only** while the status is `AwaitingPayment`, `now < expiresAtUtc`, a session reference is stored and a capability of the attempt's own provider rebuilds a valid link; otherwise it is `null` (the status shown is the stored one). Every other case — unknown or non-GUID id, no or wrong credential, another owner, an expired guest window — is the same `404 payment.attempt-not-found`. An invalid customer session cookie returns `401`. An invalid guest read cookie returns `404` when the request relies on it for authorization. A repeated token header returns `400`. Read only: it never calls the gateway and never writes, extends or expires anything.

## Guest read cookie (R16-01A, default off)

**Issued** on a guest `201` or `200` replay, only when the flag is on, the request's one `Origin` header is allowed by the create CORS policy (`Cors:AllowedOrigins`; `Host` and forwarding headers are never consulted, so a same-origin proxy deployment must list the storefront origin too), the request carries exactly one `Sec-Fetch-Site: same-origin`, and the read window is still open. Antiforgery applies to the POST as always. Never on an account request, a refusal, a `503` or a GET.

`.TheBha.PaymentAttemptRead`: host-only, `HttpOnly`, `Secure`, `SameSite=Lax` (fixed), path `{PathBase}/api/v1/payment-attempts/{attemptId}`, so two attempts hold two independent cookies. `Expires` is the persisted `CreatedAtUtc` + 24 hours in whole seconds; no GET or replay moves it. The value is protected by ASP.NET Data Protection (purpose `TheBha.PaymentAttempt.GuestRead.v1`) and holds only the version, the attempt id and that deadline: no token, hash, contact data or provider reference. It needs the same durable key ring as antiforgery; a lost ring makes old cookies unreadable.

**Supported topology.** The browser sees the storefront and `/api` on one HTTPS origin, and the rewrite or proxy passes `Sec-Fetch-Site` through unchanged (one that strips it fails closed). Calling an API on a different origin, same-site or not, is **unsupported** for cookie auth even when CORS allows the caller: no cookie is issued and none is accepted. A missing, repeated or comma-joined value, `same-site`, `cross-site`, `none` or anything else does the same; the POST answers as usual and a cookie-only GET is `404 payment.attempt-not-found`. A client without Fetch Metadata keeps the token-header and account-session paths, which never look at it. The storefront rewrite has not been verified against this yet (R16-01B).

**Used** only by a guest GET that carries exactly one `Sec-Fetch-Site: same-origin` and sends **no** `X-Payment-Attempt-Token` header at all. A wrong, empty or malformed header, a bad session or a signed-in account never falls back to it. The locator must be the lower-case id in the cookie; a repeated, unreadable, other-purpose, other-attempt or expired cookie is the same `404 payment.attempt-not-found`. The row must be guest-owned, inside the 24-hour window and end it at the cookie's deadline. The answer is the normal GET answer, `no-store`. The cookie authorizes no POST. There is no per-cookie revocation before the deadline short of turning the flag off.

A lost cookie is recovered by replaying the POST with the original key, body and token, while that replay still succeeds: after the 15-minute payment expiry an unpaid attempt answers `409 payment.attempt-expired` and sets no cookie. The OpenAPI document does not describe the cookie.

## Checkout links

The link is never stored and is rebuilt from the stored session reference. `IPaymentCheckoutGateway.CheckoutOrigin` (from the adapter, never from a request, forwarded header, CORS, query, body or the adapter's own answer) must be a plain HTTPS authority: no user information, path, query or fragment. A link is shown only when it is HTTPS, on that exact origin (scheme, canonical host, effective port), without user information or fragment, and equal to the link `BuildCheckoutUrl` builds for the same reference. A relative, non-HTTPS, ambiguous (whitespace, control character, backslash) or off-origin link, and a reference that is blank, padded, longer than 256 characters or has a control character, are `payment.session-unavailable`. The adapter's contract is that `CreateSessionAsync` is idempotent for one `ProviderReference` and the same parameters (also for concurrent requests and a lost answer) and that a non-final failure is `PaymentGatewayUnavailableException`; only that, a `TimeoutException` or the adapter's own cancellation (not the request's) is mapped to `503`. Any other exception is the sanitized `500` and the attempt is kept. No log line carries a session reference, a link, a provider reference, a key or a token.

## Boundary of the routes (PR15C1, unchanged)

CORS: a Customer origin gets credentials, and each path advertises only its own grant: the create path lists method `POST` and headers `Content-Type`, `Idempotency-Key`, `X-Payment-Attempt-Token`, `X-CSRF-TOKEN`; the read path lists method `GET` and header `X-Payment-Attempt-Token` (a browser may cache every method a path lists). A preflight for any other method/path pairing gets no `Access-Control-Allow-*` grant. Every response of both routes (preflight, antiforgery, binding, routing, 429 included) is `Cache-Control: no-store`.

## Not here (PR16 and later)

The real provider adapter and its registration, webhooks, money handling, cancelling a Hold through a failed or cancelled attempt, Hold → Reservation, refunds and the worker. D5–D9 and D12 stay open.
