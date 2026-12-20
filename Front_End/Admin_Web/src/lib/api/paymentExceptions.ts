import { call, type WebsiteResult } from "./website";

/**
 * BHA-CHECKOUT-001-ROADMAP-PR17-ADMIN-PAYMENT-EXCEPTIONS-WEB: the Admin client of the read-only payment exception queue (`GET /api/admin/v1/properties/{propertyId}/payment-exceptions?limit=`, PR17 HTTP). It only reads. The server alone
 * decides access (a Manager of that Property AND the Property in its own list): 401, 403 and 404 come back as such and nothing here guesses them. The answer is checked against the published allowlist of fields before anything
 * renders: an unknown or missing field or a wrong type is an invalid response, never data. It carries no Property id, so the screen ties an answer to its Property by request, never by content.
 * Internal ids and what tells the two kinds apart, nothing else: no amount, provider detail or guest data is part of it.
 */

export type PaymentExceptionDisposition = "UnderReview" | "Pending";

export interface PaymentExceptionItem {
  chargeId: string;
  attemptId: string;
  /** `UnderReview` with a `reviewReason`, or `Pending` with `evidenceConflictMarked`. Not a decision. */
  disposition: PaymentExceptionDisposition;
  /** A backend reason code. A code this build does not know is shown as it is, never dropped. */
  reviewReason: string | null;
  evidenceConflictMarked: boolean;
}

export interface PaymentExceptionPage {
  items: PaymentExceptionItem[];
  /** Only "there are more of this Property's Charges"; the server sends no total. */
  hasMore: boolean;
}

/** The page size asked for (the server's own default); the screen shows the first page only. */
export const PAYMENT_EXCEPTION_LIMIT = 50;

const rec = (x: unknown): x is Record<string, unknown> => typeof x === "object" && x !== null && !Array.isArray(x);
const text = (x: unknown): x is string => typeof x === "string" && x.trim() !== "";
const exactKeys = (x: Record<string, unknown>, keys: readonly string[]) => {
  const own = Object.keys(x);
  return own.length === keys.length && keys.every((key) => key in x);
};

export function parsePaymentExceptionItem(x: unknown): PaymentExceptionItem | null {
  if (!rec(x) || !exactKeys(x, ["chargeId", "attemptId", "disposition", "reviewReason", "evidenceConflictMarked"])) return null;
  if (!text(x.chargeId) || !text(x.attemptId) || (x.disposition !== "UnderReview" && x.disposition !== "Pending")) return null;
  if (x.reviewReason !== null && !text(x.reviewReason)) return null;
  if (typeof x.evidenceConflictMarked !== "boolean") return null;
  return { chargeId: x.chargeId, attemptId: x.attemptId, disposition: x.disposition, reviewReason: x.reviewReason as string | null, evidenceConflictMarked: x.evidenceConflictMarked };
}

export function parsePaymentExceptionPage(x: unknown): PaymentExceptionPage | null {
  if (!rec(x) || !exactKeys(x, ["items", "hasMore"]) || !Array.isArray(x.items) || typeof x.hasMore !== "boolean") return null;
  const items: PaymentExceptionItem[] = [];
  for (const entry of x.items) {
    const item = parsePaymentExceptionItem(entry);
    if (item === null) return null;
    items.push(item);
  }
  return { items, hasMore: x.hasMore };
}

export const readPaymentExceptions = (propertyId: string, signal?: AbortSignal): Promise<WebsiteResult<PaymentExceptionPage>> =>
  call<PaymentExceptionPage>("GET", `/api/admin/v1/properties/${encodeURIComponent(propertyId)}/payment-exceptions?limit=${PAYMENT_EXCEPTION_LIMIT}`, undefined, { write: false, signal, parse: parsePaymentExceptionPage });
