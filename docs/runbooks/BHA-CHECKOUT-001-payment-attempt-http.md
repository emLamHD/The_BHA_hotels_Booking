# Runbook — Payment attempt HTTP boundary (BHA-CHECKOUT-001-PR15C1)

This slice exposes **the boundary only**. `GET /api/v1/payment-attempts/{attemptId}` reads an attempt; `POST /api/v1/payment-attempts` validates and applies the gates and **never creates anything**: no Hold, no attempt, no gateway call, no replay. Creating an attempt over HTTP (`201`/`200`, Tx A → B → C1, `checkoutUrl`) is PR15C2. Online payment stays **OFF**: no Property is allowed by default and the runtime registers no payment provider.

## Switches

| Setting | Default | Effect |
|---|---|---|
| `Booking:OnlinePayment:PropertyIds` | none | Properties that may take a NEW attempt. Non-empty GUIDs, no duplicates, no alias: a bad value stops the host at startup. Nothing here selects a provider. |
| `Booking:AcceptingNewReservations` | `true` | Shared global stop (`503 booking.closed`). |
| `Booking:OnlinePayment:RateLimiting:PermitLimit` / `WindowSeconds` | `10` / `60` | Limit on the POST only, per client address (the trusted-proxy settings decide the address). |

## POST (what it answers today)

Headers: `Idempotency-Key` (one lower-case UUID), `X-Payment-Attempt-Token` (guest only: client-generated, 32 random bytes, base64url without padding, refused with a session), `X-CSRF-TOKEN`. Each is read raw and sent once: a repeat or a comma-joined value is `400`. Body: the booking fields plus `option` (`Full` or `Deposit30`, exact), `expectedTotalAmount` and `expectedPayableAmount` as whole-đồng digit strings (no sign, separator or leading zero; a JSON number is refused). Unknown members and unreadable bodies are `400 validation.body-invalid` with no framework text.

Order: validation and credential → `503 booking.closed` → `409 payment.online-unavailable` (Property not in the allowlist) → `503 payment.provider-unavailable`. A rejected session cookie is `401 auth.session-invalid`, never a guest. No Origin header (same site) needs no CORS. Customer origins get credentials, and each path advertises only its own grant: `POST /api/v1/payment-attempts` lists method `POST` and headers `Content-Type`, `Idempotency-Key`, `X-Payment-Attempt-Token`, `X-CSRF-TOKEN`; `GET /api/v1/payment-attempts/{id}` lists method `GET` and header `X-Payment-Attempt-Token` (a browser may cache every method a path lists, so the lists are not shared). A preflight for any other method/path pairing gets no `Access-Control-Allow-*` grant (the shared Customer policy allows any method, so these two paths are answered before it). `429 payment.rate-limited` is answered before anything else.

## GET

The owner (customer session, or the guest's token within 24 hours of creation) gets `200` with `attemptId`, `status`, `currencyCode`, `totalAmount`, `payableAmount` (strings), `expiresAtUtc` and `checkoutUrl` (always `null` for now). Every other case — unknown or non-GUID id, no or wrong credential, another owner, an expired guest window — is the same `404 payment.attempt-not-found`. A bad cookie is `401`, a repeated token header `400`. Read only: it never writes, extends or expires anything.

Every response of both routes (preflight, antiforgery, binding, routing, 429 included) is `Cache-Control: no-store`. The token and the key are never logged.

## Not here (PR15C2 and later)

POST success, the payment session (Tx B/C1), `CheckoutOrigin`/`BuildCheckoutUrl`, the real provider adapter, webhooks, money handling, Hold → Reservation, refunds and the worker. D5–D9 and D12 stay open.
