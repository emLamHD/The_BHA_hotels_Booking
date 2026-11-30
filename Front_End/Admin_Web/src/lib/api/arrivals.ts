import { call, type WebsiteResult } from "./website";

/**
 * BHA-CHECKOUT-001-PR11C: the Admin client of the read-only Arrivals list (`GET /api/admin/v1/properties/{propertyId}/arrivals`, PR11B). It only reads. Access and the pilot are decided by the server (401, 403, 404);
 * nothing here decides them. The answer is checked against the published allowlist before anything renders: an unknown or missing field, a wrong type or a half-null no-show pair is an invalid response, never data.
 * Dates stay as the plain `yyyy-MM-dd` strings the server sent (no browser date, no browser time zone).
 */

export interface ArrivalEstimate {
  date: string;
  /** `HH:mm` in `timeZoneId`, as the guest entered it. Informational: it never moves a deadline. */
  time: string;
  timeZoneId: string;
}

export interface ArrivalItem {
  reservationId: string;
  confirmationNumber: string;
  guestDisplayName: string;
  checkIn: string;
  checkOut: string;
  estimatedArrival: ArrivalEstimate | null;
  /** `null` (with `isNoShowDue`) while the Property is outside the no-show pilot. */
  noShowDeadlineUtc: string | null;
  isNoShowDue: boolean | null;
}

export interface ReservationArrivals {
  propertyId: string;
  /** Today on the Property's clock at the instant the server read. */
  localDate: string;
  timeZoneId: string;
  items: ArrivalItem[];
}

const rec = (x: unknown): x is Record<string, unknown> => typeof x === "object" && x !== null && !Array.isArray(x);
const text = (x: unknown): x is string => typeof x === "string" && x.trim() !== "";
const exactKeys = (x: Record<string, unknown>, keys: readonly string[]) => {
  const own = Object.keys(x);
  return own.length === keys.length && keys.every((key) => key in x);
};

export function isDateOnly(x: unknown): x is string {
  if (typeof x !== "string" || !/^\d{4}-\d{2}-\d{2}$/.test(x)) return false;
  const [y, m, d] = x.split("-").map(Number);
  const probe = new Date(Date.UTC(y, m - 1, d));
  return probe.getUTCFullYear() === y && probe.getUTCMonth() === m - 1 && probe.getUTCDate() === d;
}

function parseEstimate(x: unknown): ArrivalEstimate | null | undefined {
  if (x === null) return null;
  if (!rec(x) || !exactKeys(x, ["date", "time", "timeZoneId"]) || !isDateOnly(x.date) || typeof x.time !== "string" || !/^([01]\d|2[0-3]):[0-5]\d$/.test(x.time) || !text(x.timeZoneId)) return undefined;
  return { date: x.date, time: x.time, timeZoneId: x.timeZoneId };
}

export function parseArrivalItem(x: unknown): ArrivalItem | null {
  if (!rec(x) || !exactKeys(x, ["reservationId", "confirmationNumber", "guestDisplayName", "checkIn", "checkOut", "estimatedArrival", "noShowDeadlineUtc", "isNoShowDue"])) return null;
  if (!text(x.reservationId) || !text(x.confirmationNumber) || typeof x.guestDisplayName !== "string" || !isDateOnly(x.checkIn) || !isDateOnly(x.checkOut)) return null;
  const estimate = parseEstimate(x.estimatedArrival);
  if (estimate === undefined) return null;
  const deadline = x.noShowDeadlineUtc;
  const due = x.isNoShowDue;
  if (deadline !== null && (typeof deadline !== "string" || Number.isNaN(Date.parse(deadline)))) return null;
  if (due !== null && typeof due !== "boolean") return null;
  if ((deadline === null) !== (due === null)) return null; // the two no-show fields are present together or null together
  return {
    reservationId: x.reservationId, confirmationNumber: x.confirmationNumber, guestDisplayName: x.guestDisplayName, checkIn: x.checkIn, checkOut: x.checkOut,
    estimatedArrival: estimate, noShowDeadlineUtc: deadline as string | null, isNoShowDue: due as boolean | null,
  };
}

export function parseArrivals(x: unknown): ReservationArrivals | null {
  if (!rec(x) || !exactKeys(x, ["propertyId", "localDate", "timeZoneId", "items"]) || !text(x.propertyId) || !isDateOnly(x.localDate) || !text(x.timeZoneId) || !Array.isArray(x.items)) return null;
  const items: ArrivalItem[] = [];
  for (const entry of x.items) {
    const item = parseArrivalItem(entry);
    if (item === null) return null;
    items.push(item);
  }
  return { propertyId: x.propertyId, localDate: x.localDate, timeZoneId: x.timeZoneId, items };
}

export const readArrivals = (propertyId: string, signal?: AbortSignal): Promise<WebsiteResult<ReservationArrivals>> =>
  call<ReservationArrivals>("GET", `/api/admin/v1/properties/${encodeURIComponent(propertyId)}/arrivals`, undefined, { write: false, signal, parse: parseArrivals });
