/**
 * BHA-CHECKOUT-001-R16-01B: the guest "pay in full online" start. It creates one payment attempt and reads it back with
 * the guest read cookie; it never opens or follows the payment page. The key, guest token and body live in memory only.
 */
import type { PriceQuote } from "./availabilityTypes";
import { ContactInput, SelectedOfferSnapshot, normalizeContact } from "./bookingHoldAttempt";
import { submitCsrfProtectedRequest } from "./csrf";
import { generateGuestAccessToken } from "./directBookingCredentials";
import { parseDirectBookingPropertyIds } from "./directBookingRollout";
import { getApiBaseUrl } from "./env";
import { ApiConfigError, ApiHttpError, ApiNetworkError } from "./errors";
import { apiGet, isRequestCancelledError } from "./httpClient";
import type { CustomerSessionState } from "@/lib/customerSession";

const ATTEMPTS_PATH = "/api/v1/payment-attempts";

export interface OnlinePaymentRequest {
  readonly propertyId: string;
  readonly roomTypeId: string;
  readonly ratePlanId: string;
  readonly checkIn: string;
  readonly checkOut: string;
  readonly adults: number;
  readonly children: number;
  readonly rooms: number;
  readonly fullName: string;
  readonly email: string;
  readonly phone: string;
  readonly option: "Full";
  readonly expectedTotalAmount: string;
  readonly expectedPayableAmount: string;
}

/** One send and every retry of it: exactly this key, guest token and body. */
export interface OnlinePaymentAttempt {
  readonly idempotencyKey: string;
  readonly guestAccessToken: string;
  readonly request: OnlinePaymentRequest;
}

/** An attempt this browser has read back with its cookie. The id stays in memory. */
export interface OnlinePaymentReady {
  attemptId: string;
  totalAmount: string;
  expiresAtUtc: string;
}

const isPayableQuote = (quote: PriceQuote): boolean =>
  quote.currencyCode === "VND" && Number.isSafeInteger(quote.totalAmount) && quote.totalAmount > 0;

/**
 * Default OFF: a build-time list of property ids, the same-origin `/api` proxy, a verified guest and a whole-đồng VND
 * price. It only decides whether the choice is offered; the API checks the property and both amounts again.
 */
export function isOnlinePaymentOffered(
  propertyId: string,
  quote: PriceQuote,
  session: CustomerSessionState,
  raw: string | undefined = process.env.NEXT_PUBLIC_ONLINE_PAYMENT_PROPERTY_IDS
): boolean {
  if (!parseDirectBookingPropertyIds(raw).has(propertyId.toLowerCase())) return false;
  if (process.env.BHA_API_PROXY_ENABLED !== "true" || session.status !== "anonymous" || !isPayableQuote(quote)) return false;
  try {
    // The read cookie is SameSite and host-only: it only works when the API is called through this page's own origin.
    return typeof window !== "undefined" && new URL(getApiBaseUrl()).origin === window.location.origin;
  } catch {
    return false;
  }
}

export function buildOnlinePaymentAttempt(offer: SelectedOfferSnapshot, contact: ContactInput): OnlinePaymentAttempt {
  if (!isPayableQuote(offer.quote)) throw new Error("Only a whole VND price can be paid online.");
  const { fullName, email, phone } = normalizeContact(contact);
  const amount = String(offer.quote.totalAmount);
  return Object.freeze({
    idempotencyKey: crypto.randomUUID(),
    guestAccessToken: generateGuestAccessToken(),
    request: Object.freeze({
      propertyId: offer.propertyId,
      roomTypeId: offer.roomTypeId,
      ratePlanId: offer.ratePlanId,
      checkIn: offer.checkIn,
      checkOut: offer.checkOut,
      adults: offer.adults,
      children: offer.children,
      rooms: offer.rooms,
      fullName,
      email,
      phone,
      option: "Full" as const,
      expectedTotalAmount: amount,
      expectedPayableAmount: amount,
    }),
  });
}

/** The POST or the cookie read did not give the documented answer: the attempt may exist, so the outcome stays open. */
export class OnlinePaymentUnconfirmedError extends Error {
  constructor() {
    super("The payment request could not be confirmed.");
    this.name = "OnlinePaymentUnconfirmedError";
  }
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

const asRecord = (value: unknown): Record<string, unknown> =>
  typeof value === "object" && value !== null ? (value as Record<string, unknown>) : {};

/**
 * POSTs the attempt, then reads that attempt id back with the cookie alone (no token header). Only a read of exactly
 * that id, awaiting the confirmed amount, is ready. The API shows `checkoutUrl` only while the attempt has not
 * expired; it is checked and dropped here, never followed.
 */
export async function startOnlinePayment(
  attempt: OnlinePaymentAttempt,
  options: { signal?: AbortSignal } = {}
): Promise<OnlinePaymentReady> {
  const created = await submitCsrfProtectedRequest<unknown>(ATTEMPTS_PATH, "POST", attempt.request, {
    signal: options.signal,
    headers: { "Idempotency-Key": attempt.idempotencyKey, "X-Payment-Attempt-Token": attempt.guestAccessToken },
  });
  const attemptId = asRecord(created.data).attemptId;
  if ((created.status !== 200 && created.status !== 201) || typeof attemptId !== "string" || !GUID.test(attemptId)) {
    throw new OnlinePaymentUnconfirmedError();
  }

  let read: Record<string, unknown>;
  try {
    read = asRecord(await apiGet<unknown>(`${ATTEMPTS_PATH}/${attemptId}`, { signal: options.signal }));
  } catch (error) {
    if (isRequestCancelledError(error)) throw error;
    throw new OnlinePaymentUnconfirmedError(); // never a proof that nothing was created
  }
  const amount = attempt.request.expectedTotalAmount;
  const { expiresAtUtc, checkoutUrl } = read;
  if (
    read.attemptId !== attemptId ||
    read.status !== "AwaitingPayment" ||
    read.currencyCode !== "VND" ||
    read.totalAmount !== amount ||
    read.payableAmount !== amount ||
    typeof expiresAtUtc !== "string" ||
    Number.isNaN(Date.parse(expiresAtUtc)) ||
    typeof checkoutUrl !== "string" ||
    checkoutUrl === ""
  ) {
    throw new OnlinePaymentUnconfirmedError();
  }
  return { attemptId, totalAmount: amount, expiresAtUtc };
}

/**
 * Refusals the API gives only after it has found no attempt for this Idempotency-Key: they mean nothing was created,
 * even when an earlier send of the same attempt had no answer. `payment.provider-unavailable` and
 * `payment.attempt-expired` can follow a created attempt and are deliberately not here.
 */
const NEVER_CREATED: ReadonlySet<string> = new Set([
  "booking.closed",
  "booking.selection-not-found",
  "payment.online-unavailable",
  "payment.price-changed",
  "payment.rooms-unavailable",
  "payment.pricing-unavailable",
  "payment.pricing-out-of-range",
  "payment.amount-unsupported",
  "payment.offer-not-bookable",
  "payment.quota-exceeded",
]);

const MESSAGES: Readonly<Record<string, string>> = {
  "booking.closed": "shared.apiError.booking.closed",
  "auth.csrf-invalid": "shared.apiError.auth.csrf-invalid",
  "auth.session-invalid": "shared.apiError.auth.session-invalid",
  "payment.rate-limited": "shared.apiError.auth.rate-limited",
  "payment.rooms-unavailable": "shared.apiError.hold.rooms-unavailable",
  "payment.price-changed": "customer.online.priceChanged",
  "payment.quota-exceeded": "customer.online.error.quota",
  "payment.attempt-expired": "customer.online.error.expired",
};

function messageKey(error: unknown): string {
  if (error instanceof ApiNetworkError) return "shared.apiError.network";
  if (error instanceof ApiConfigError) return "shared.apiError.config";
  const code = error instanceof ApiHttpError ? error.problem.code ?? "" : "";
  if (code.startsWith("validation.")) return `shared.apiError.${code}`;
  return MESSAGES[code] ?? "customer.online.error.unavailable";
}

export type OnlinePaymentFailure =
  /** Proved: no attempt exists. The operation ends and the pending marker may be cleared. */
  | { kind: "not-created"; message: string; priceChanged: boolean }
  /** The attempt ran out: the operation ends, the marker stays (it was neither read back nor proved absent). */
  | { kind: "expired"; message: string }
  /** An attempt may exist: keep the tuple. `message` is what a refused send said, if it said anything. */
  | { kind: "keep"; message: string | null };

/** `unresolved`: an earlier send of this same attempt had no usable answer. */
export function classifyOnlineFailure(error: unknown, unresolved: boolean): OnlinePaymentFailure {
  const http = error instanceof ApiHttpError ? error : null;
  const code = http?.problem.code;
  if (code === "payment.attempt-expired") return { kind: "expired", message: messageKey(error) };
  const refusedFirstSend =
    !unresolved &&
    (error instanceof ApiConfigError ||
      (http !== null && ((http.status >= 400 && http.status < 500 && http.status !== 408) || code === "payment.provider-unavailable")));
  if ((code && NEVER_CREATED.has(code)) || refusedFirstSend) {
    return { kind: "not-created", message: messageKey(error), priceChanged: code === "payment.price-changed" };
  }
  return { kind: "keep", message: http && http.status < 500 ? messageKey(error) : null };
}

const MARKER_KEY = "bha.online-payment.pending";
/** A UI safeguard counted from the local start; it is not the API's deadline and says nothing about the Hold. */
export const ONLINE_MARKER_TTL_MS = 24 * 60 * 60 * 1000;
/** Longest single wait for the expiry notice: timers can stall while a device sleeps, the deadline does not. */
const MARKER_RECHECK_MS = 60_000;

/** "An online payment of this tab may be pending." Version and timestamps only; it authorizes nothing. */
export interface OnlinePaymentMarker {
  isActive: () => boolean;
  /** False when it could not be written and read back: the caller must then send nothing. */
  set: () => boolean;
  clear: () => void;
  subscribe: (listener: () => void) => () => void;
}

export function createOnlinePaymentMarker(
  storage: Pick<Storage, "getItem" | "setItem" | "removeItem"> | null,
  now: () => number = Date.now
): OnlinePaymentMarker {
  const listeners = new Set<() => void>();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const deadline = (): number => {
    try {
      const { version, startedAt, expiresAt } = asRecord(JSON.parse(storage?.getItem(MARKER_KEY) ?? "null"));
      return version === 1 && typeof startedAt === "number" && typeof expiresAt === "number"
        ? Math.min(expiresAt, startedAt + ONLINE_MARKER_TTL_MS)
        : 0;
    } catch {
      return 0;
    }
  };
  const isActive = () => now() < deadline();
  /** One timer, only while someone listens: it tells them to re-read `isActive`, and does nothing else. */
  const watch = () => {
    clearTimeout(timer);
    const left = deadline() - now();
    if (!listeners.size || left <= 0) return;
    timer = setTimeout(() => (isActive() ? watch() : notify()), Math.min(left, MARKER_RECHECK_MS));
  };
  const notify = () => {
    watch();
    listeners.forEach((listener) => listener());
  };
  return {
    isActive,
    set() {
      const startedAt = now();
      const text = JSON.stringify({ version: 1, startedAt, expiresAt: startedAt + ONLINE_MARKER_TTL_MS });
      try {
        if (!storage) return false;
        storage.setItem(MARKER_KEY, text);
        if (storage.getItem(MARKER_KEY) !== text) return false;
      } catch {
        return false;
      }
      notify();
      return true;
    },
    clear() {
      try {
        storage?.removeItem(MARKER_KEY);
      } catch {
        // left in place: the tab stays blocked until it expires
      }
      notify();
    },
    subscribe(listener) {
      listeners.add(listener);
      watch();
      return () => {
        listeners.delete(listener);
        watch();
      };
    },
  };
}

let tabMarker: OnlinePaymentMarker | undefined;

export function getOnlinePaymentMarker(): OnlinePaymentMarker {
  if (!tabMarker) {
    let storage: Storage | null = null;
    try {
      storage = typeof window === "undefined" ? null : window.sessionStorage;
    } catch {
      storage = null;
    }
    tabMarker = createOnlinePaymentMarker(storage);
  }
  return tabMarker;
}
