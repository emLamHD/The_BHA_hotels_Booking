import { call, type WebsiteResult } from "./website";
import { isDateOnly } from "./arrivals";

/**
 * BHA-CHECKOUT-001-PR12F: the Admin client of the arrival-request queue (`GET .../arrival-requests`, PR12D) and of the Manager's decision (`POST .../arrival-requests/{requestId}/decision`, PR12E).
 * Access, the pilot and the Manager permission are decided by the server (401, 403, 404); nothing here decides them. Both answers are checked against the published allowlist before anything renders:
 * an unknown or missing field, a wrong type or an unknown kind/status is an invalid response, never data. The decision body carries only `decision` — never an actor, a deadline, a fee or a reason.
 */

export type ArrivalRequestKind = "EarlyCheckIn" | "AfterHoursArrival";

export interface ArrivalRequestItem {
  requestId: string;
  reservationId: string;
  kind: ArrivalRequestKind;
  /** The queue only ever lists `Pending` ("received, not decided"). */
  status: "Pending";
  /** `yyyy-MM-dd` and `HH:mm` on the clock of `timeZoneId`, as stored at intake — never recomputed here. */
  arrivalDate: string;
  arrivalTime: string;
  timeZoneId: string;
  arrivalAtUtc: string;
  submittedAtUtc: string;
}

/** The sort key of the last item, sent back unchanged (the very strings the server wrote) to read the next page. */
export interface ArrivalRequestCursor {
  afterArrivalAtUtc: string;
  afterRequestId: string;
}

export interface ArrivalRequestPage {
  propertyId: string;
  items: ArrivalRequestItem[];
  nextCursor: ArrivalRequestCursor | null;
}

export type ArrivalRequestDecision = "Approve" | "Decline";

export interface ArrivalRequestDecisionResult {
  requestId: string;
  reservationId: string;
  status: "Approved" | "Declined";
  decidedAtUtc: string;
  /** The deadline that applied when approved (UTC instant); `null` for a decline. */
  noShowDeadlineUtc: string | null;
  replayed: boolean;
}

const rec = (x: unknown): x is Record<string, unknown> => typeof x === "object" && x !== null && !Array.isArray(x);
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const guid = (x: unknown): x is string => typeof x === "string" && GUID.test(x);
const text = (x: unknown): x is string => typeof x === "string" && x.trim() !== "";
/** An instant with an explicit offset, so it means the same moment in every browser. */
const instant = (x: unknown): x is string => typeof x === "string" && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/.test(x) && !Number.isNaN(Date.parse(x));
const exactKeys = (x: Record<string, unknown>, keys: readonly string[]) => {
  const own = Object.keys(x);
  return own.length === keys.length && keys.every((key) => key in x);
};

export function parseArrivalRequestItem(x: unknown): ArrivalRequestItem | null {
  if (!rec(x) || !exactKeys(x, ["requestId", "reservationId", "kind", "status", "arrivalDate", "arrivalTime", "timeZoneId", "arrivalAtUtc", "submittedAtUtc"])) return null;
  if (!guid(x.requestId) || !guid(x.reservationId) || (x.kind !== "EarlyCheckIn" && x.kind !== "AfterHoursArrival") || x.status !== "Pending") return null;
  if (!isDateOnly(x.arrivalDate) || typeof x.arrivalTime !== "string" || !/^([01]\d|2[0-3]):[0-5]\d$/.test(x.arrivalTime) || !text(x.timeZoneId) || !instant(x.arrivalAtUtc) || !instant(x.submittedAtUtc)) return null;
  return {
    requestId: x.requestId, reservationId: x.reservationId, kind: x.kind, status: "Pending", arrivalDate: x.arrivalDate, arrivalTime: x.arrivalTime,
    timeZoneId: x.timeZoneId, arrivalAtUtc: x.arrivalAtUtc, submittedAtUtc: x.submittedAtUtc,
  };
}

export function parseArrivalRequestPage(x: unknown): ArrivalRequestPage | null {
  if (!rec(x) || !exactKeys(x, ["propertyId", "items", "nextCursor"]) || !guid(x.propertyId) || !Array.isArray(x.items)) return null;
  const items: ArrivalRequestItem[] = [];
  for (const entry of x.items) {
    const item = parseArrivalRequestItem(entry);
    if (item === null) return null;
    items.push(item);
  }
  const cursor = x.nextCursor;
  if (cursor === null) return { propertyId: x.propertyId, items, nextCursor: null };
  if (!rec(cursor) || !exactKeys(cursor, ["afterArrivalAtUtc", "afterRequestId"]) || !instant(cursor.afterArrivalAtUtc) || !guid(cursor.afterRequestId)) return null;
  return { propertyId: x.propertyId, items, nextCursor: { afterArrivalAtUtc: cursor.afterArrivalAtUtc, afterRequestId: cursor.afterRequestId } };
}

export function parseArrivalRequestDecision(x: unknown): ArrivalRequestDecisionResult | null {
  if (!rec(x) || !exactKeys(x, ["requestId", "reservationId", "status", "decidedAtUtc", "noShowDeadlineUtc", "replayed"])) return null;
  if (!guid(x.requestId) || !guid(x.reservationId) || !instant(x.decidedAtUtc) || typeof x.replayed !== "boolean") return null;
  if (x.status === "Approved" && instant(x.noShowDeadlineUtc)) {
    return { requestId: x.requestId, reservationId: x.reservationId, status: "Approved", decidedAtUtc: x.decidedAtUtc, noShowDeadlineUtc: x.noShowDeadlineUtc, replayed: x.replayed };
  }
  if (x.status === "Declined" && x.noShowDeadlineUtc === null) {
    return { requestId: x.requestId, reservationId: x.reservationId, status: "Declined", decidedAtUtc: x.decidedAtUtc, noShowDeadlineUtc: null, replayed: x.replayed };
  }
  return null; // an approval without its deadline, a decline with one, or another status
}

const route = (propertyId: string) => `/api/admin/v1/properties/${encodeURIComponent(propertyId)}/arrival-requests`;

/** One page; `cursor` is exactly the pair the previous answer named (both values, URL-encoded: the offset's `+` must survive). */
export const readArrivalRequests = (propertyId: string, cursor?: ArrivalRequestCursor, signal?: AbortSignal): Promise<WebsiteResult<ArrivalRequestPage>> =>
  call<ArrivalRequestPage>(
    "GET",
    cursor ? `${route(propertyId)}?afterArrivalAtUtc=${encodeURIComponent(cursor.afterArrivalAtUtc)}&afterRequestId=${encodeURIComponent(cursor.afterRequestId)}` : route(propertyId),
    undefined,
    { write: false, signal, parse: parseArrivalRequestPage },
  );

/** One POST, no signal (a request on the wire is never abandoned: the server may already have written) and never retried here. */
export const decideArrivalRequest = (propertyId: string, requestId: string, decision: ArrivalRequestDecision): Promise<WebsiteResult<ArrivalRequestDecisionResult>> =>
  call<ArrivalRequestDecisionResult>("POST", `${route(propertyId)}/${encodeURIComponent(requestId)}/decision`, { decision }, { write: true, parse: parseArrivalRequestDecision });
