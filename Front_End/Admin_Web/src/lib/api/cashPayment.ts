import { call, type WebsiteResult } from "./website";

/**
 * BHA-CHECKOUT-001-PR13D: the Admin client of the Manager's cash payment record (`POST /api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/cash-payments`, PR13B). The body is exactly
 * `{"amount":"<whole dong>"}` and the one `Idempotency-Key` header carries a canonical UUID: no actor, currency or time is ever sent. Access, the pilot and the Manager permission are the server's call.
 *
 * Money stays a string end to end. A 201 or 200 counts as "recorded" only when its body is exactly the PR13B receipt for THIS booking and THE amount that was sent; anything else that came back with a 2xx (a 202, a 204, a wrong
 * receipt) is "not confirmed". The POST carries no AbortSignal on purpose: an abort cannot say whether the server got the request, so a late answer is dropped by the caller instead.
 */

export interface CashReceipt {
  reservationId: string;
  paymentEntryId: string;
  amount: string;
  currencyCode: "VND";
  recordedAtUtc: string;
}

const INT64_MAX = BigInt("9223372036854775807");
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NIL = "00000000-0000-0000-0000-000000000000";
/** System.Text.Json writes a UTC DateTimeOffset as `…+00:00` (or `Z`), with up to seven fraction digits. */
const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|\+00:00)$/;

/** A positive whole number as plain digits (no sign, no leading zero, no separator) inside Int64: the one shape the server accepts. */
export const isCashAmount = (x: unknown): x is string => typeof x === "string" && /^[1-9][0-9]*$/.test(x) && BigInt(x) <= INT64_MAX;

export const isCanonicalUuid = (x: unknown): x is string => typeof x === "string" && UUID.test(x) && x !== NIL;

/** A random version 4 UUID in lower case, the form the server requires. */
export function newIdempotencyKey(): string {
  const c = globalThis.crypto;
  if (typeof c?.randomUUID === "function") return c.randomUUID().toLowerCase();
  const b = c.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const h = Array.from(b, (n) => n.toString(16).padStart(2, "0")).join("");
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** `null` unless the body is exactly the PR13B receipt for `reservationId` and `amount` (the GUID compared ignoring letter case). */
export function parseCashReceipt(x: unknown, reservationId: string, amount: string): CashReceipt | null {
  if (typeof x !== "object" || x === null || Array.isArray(x)) return null;
  const own = Object.keys(x);
  if (own.length !== 5 || !["reservationId", "paymentEntryId", "amount", "currencyCode", "recordedAtUtc"].every((key) => key in x)) return null;
  const r = x as Record<string, unknown>;
  if (typeof r.reservationId !== "string" || r.reservationId.toLowerCase() !== reservationId.toLowerCase()) return null;
  if (r.amount !== amount || r.currencyCode !== "VND" || !isCanonicalUuid(r.paymentEntryId)) return null;
  if (typeof r.recordedAtUtc !== "string" || !INSTANT.test(r.recordedAtUtc) || Number.isNaN(Date.parse(r.recordedAtUtc))) return null;
  return { reservationId: r.reservationId, paymentEntryId: r.paymentEntryId, amount, currencyCode: "VND", recordedAtUtc: r.recordedAtUtc };
}

export const postCashPayment = (propertyId: string, reservationId: string, amount: string, key: string): Promise<WebsiteResult<CashReceipt>> =>
  call<CashReceipt>("POST", `/api/admin/v1/properties/${encodeURIComponent(propertyId)}/reservations/${encodeURIComponent(reservationId)}/folio/cash-payments`, { amount }, {
    write: true,
    headers: { "Idempotency-Key": key },
    // Only a 201 (new entry) or a 200 (the first receipt again) can be "recorded"; any other 2xx, whatever its body, is "not confirmed".
    parse: (data, _headers, status) => (status === 200 || status === 201 ? parseCashReceipt(data, reservationId, amount) : null),
  });

/** What one send came to. `unknown` is the only kind that says nothing about the ledger. */
export type CashOutcome =
  | { kind: "recorded"; receipt: CashReceipt }
  | { kind: "unknown" }
  | { kind: "unauthenticated" }
  | { kind: "denied" }
  /** 400, 404 or 409: the server answered and applied nothing. */
  | { kind: "refused"; status: number }
  /** Any other non-2xx the helper says was not applied (415, 429…). */
  | { kind: "rejected"; status: number }
  /** The request never left the browser (no API base, or LocalGate). */
  | { kind: "not-sent" };

export function toCashOutcome(result: WebsiteResult<CashReceipt>): CashOutcome {
  switch (result.kind) {
    case "ok": return { kind: "recorded", receipt: result.data };
    case "unauthenticated": return { kind: "unauthenticated" };
    case "denied": return { kind: "denied" };
    case "refused": return { kind: "refused", status: result.status };
    case "error": return { kind: "rejected", status: result.status };
    case "config": return { kind: "not-sent" };
    // No answer, a 5xx, a 2xx that is not the receipt, or an abort: the server may or may not have written it.
    default: return { kind: "unknown" };
  }
}

/**
 * Whether this answer ends the attempt, so the stored tuple is dropped. A valid receipt always does. A definite refusal does only for the FIRST send (the key was never accepted anywhere); after an unknown
 * result a 4xx proves nothing about the earlier send, so a reconcile keeps the tuple. An unknown result never does.
 */
export const endsAttempt = (outcome: CashOutcome, mode: "first" | "reconcile"): boolean => outcome.kind === "recorded" || (mode === "first" && outcome.kind !== "unknown");
