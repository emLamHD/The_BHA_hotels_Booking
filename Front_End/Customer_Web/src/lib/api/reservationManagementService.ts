import { apiGet } from "./httpClient";
import { submitCsrfProtectedRequestOnce } from "./csrf";

/**
 * BHA-CHECKOUT-001-PR09: the three PR06 calls behind the reservation management page
 * (`docs/runbooks/BHA-CHECKOUT-001-reservation-management.md`). The reservation id is written in ONE spelling, the lowercase
 * 36-character form the confirmation e-mail carries, in every call: the session cookie's path follows the spelling of the exchange
 * request and browsers match cookie paths case-sensitively.
 */

const GUID_D = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The canonical lowercase `D` form of a reservation id, or null when the text is not exactly a 36-character GUID (nothing is requested then). */
export function canonicalReservationId(raw: unknown): string | null {
  return typeof raw === "string" && GUID_D.test(raw) ? raw.toLowerCase() : null;
}

export const managePath = (reservationId: string) => `/api/v1/reservations/${reservationId}/manage`;

/** A success status with a body that is not the documented shape: the outcome is unknown, never "done". */
export class ManagementContractError extends Error {
  constructor() {
    super("The server returned an unexpected reservation management response.");
    this.name = "ManagementContractError";
  }
}

export interface EstimatedArrival {
  arrivalDate: string;
  arrivalTime: string;
  timeZoneId: string;
  updatedAtUtc: string;
}

/** What the page shows. Only fields it uses are kept (no guest name, e-mail, phone or ids of rooms/plans). */
export interface ManagedReservation {
  reservationId: string;
  confirmationNumber: string;
  status: string;
  propertyId: string;
  checkIn: string;
  checkOut: string;
  adults: number;
  children: number;
  rooms: number;
  currencyCode: string;
  totalAmount: number;
  confirmedAtUtc: string;
  paymentMethod: string;
  ledgerState: "NotRecorded" | "Recorded";
  collectedAmount: number | null;
  balanceDueAmount: number | null;
  propertyTimeZoneId: string;
  estimatedArrival: EstimatedArrival | null;
  /** PR12B: the server's display hint that `POST /manage/cancel` would be accepted right now. Only a literal `true` counts; a missing, null or mistyped field (an older server) is false. */
  canSelfCancel: boolean;
}

const isNumber = (value: unknown): value is number => typeof value === "number" && Number.isFinite(value);
const isText = (value: unknown): value is string => typeof value === "string" && value !== "";
const DATE = /^\d{4}-\d{2}-\d{2}$/;
const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;

function toEstimatedArrival(data: unknown): EstimatedArrival | null {
  if (data === null || data === undefined) return null;
  if (typeof data === "object") {
    const e = data as Record<string, unknown>;
    if (typeof e.arrivalDate === "string" && DATE.test(e.arrivalDate) && typeof e.arrivalTime === "string" && TIME.test(e.arrivalTime) && isText(e.timeZoneId)) {
      return { arrivalDate: e.arrivalDate, arrivalTime: e.arrivalTime, timeZoneId: e.timeZoneId, updatedAtUtc: typeof e.updatedAtUtc === "string" ? e.updatedAtUtc : "" };
    }
  }
  throw new ManagementContractError();
}

/** Accepts only a body for exactly this reservation that carries everything the page shows; the amounts are kept as the API sent them. */
export function toManagedReservation(data: unknown, reservationId: string): ManagedReservation {
  if (typeof data === "object" && data !== null) {
    const r = data as Record<string, unknown>;
    const recorded = r.ledgerState === "Recorded";
    if (
      typeof r.reservationId === "string" &&
      r.reservationId.toLowerCase() === reservationId &&
      isText(r.confirmationNumber) &&
      isText(r.status) &&
      isText(r.propertyId) &&
      typeof r.checkIn === "string" && DATE.test(r.checkIn) &&
      typeof r.checkOut === "string" && DATE.test(r.checkOut) &&
      isNumber(r.adults) && isNumber(r.children) && isNumber(r.rooms) &&
      isText(r.currencyCode) &&
      isNumber(r.totalAmount) &&
      typeof r.confirmedAtUtc === "string" &&
      r.paymentMethod === "PayAtProperty" &&
      (recorded || r.ledgerState === "NotRecorded") &&
      isText(r.propertyTimeZoneId) &&
      // A recorded ledger carries its amounts; NotRecorded carries none and none is inferred.
      (!recorded || (isNumber(r.collectedAmount) && isNumber(r.balanceDueAmount)))
    ) {
      return {
        reservationId,
        confirmationNumber: r.confirmationNumber as string,
        status: r.status as string,
        propertyId: r.propertyId as string,
        checkIn: r.checkIn as string,
        checkOut: r.checkOut as string,
        adults: r.adults as number,
        children: r.children as number,
        rooms: r.rooms as number,
        currencyCode: r.currencyCode as string,
        totalAmount: r.totalAmount as number,
        confirmedAtUtc: r.confirmedAtUtc as string,
        paymentMethod: "PayAtProperty",
        ledgerState: recorded ? "Recorded" : "NotRecorded",
        collectedAmount: recorded ? (r.collectedAmount as number) : null,
        balanceDueAmount: recorded ? (r.balanceDueAmount as number) : null,
        propertyTimeZoneId: r.propertyTimeZoneId as string,
        estimatedArrival: toEstimatedArrival(r.estimatedArrival),
        canSelfCancel: r.canSelfCancel === true,
      };
    }
  }
  throw new ManagementContractError();
}

/**
 * `POST /manage/exchange` with `{ token }`: consumes the one-time link and sets the session cookie. Handed to the transport ONCE through the
 * no-retry CSRF path (the shared helper would replay it after an antiforgery failure). No signal: aborting cannot un-consume a link, it would only
 * lose the answer. A 2xx whose body is not this reservation's is a {@link ManagementContractError} (unknown outcome). `stillCurrent` is the initiating view's
 * validity, asked right before the hand-over (see `submitCsrfProtectedRequestOnce`): a view that is gone sends nothing. `onHandedOver` (PR09-C13) is called at that hand-over, never otherwise.
 */
export async function exchangeManagementLink(reservationId: string, token: string, stillCurrent?: () => boolean, onHandedOver?: () => void): Promise<void> {
  const response = await submitCsrfProtectedRequestOnce<unknown>(`${managePath(reservationId)}/exchange`, "POST", { token }, {}, stillCurrent, onHandedOver);
  const body = response.data as { reservationId?: unknown; expiresAtUtc?: unknown } | undefined;
  if (
    response.status !== 200 ||
    typeof body !== "object" || body === null ||
    typeof body.reservationId !== "string" || body.reservationId.toLowerCase() !== reservationId ||
    typeof body.expiresAtUtc !== "string"
  ) {
    throw new ManagementContractError();
  }
}

/** `GET /manage` with the cookie (and the customer session cookie, if any): safe to repeat. */
export async function readManagedReservation(reservationId: string, options: { signal?: AbortSignal } = {}): Promise<ManagedReservation> {
  return toManagedReservation(await apiGet<unknown>(managePath(reservationId), { signal: options.signal }), reservationId);
}

export interface ArrivalInput {
  /** `yyyy-MM-dd`, the property's calendar date. */
  arrivalDate: string;
  /** `HH:mm`, the property's wall clock. */
  arrivalTime: string;
}

/** `POST /manage/estimated-arrival` with exactly `{ arrivalDate, arrivalTime }`, once (never replayed here), and only while `stillCurrent` (the initiating view) says so. Answers the updated reservation. */
export async function updateEstimatedArrival(reservationId: string, input: ArrivalInput, stillCurrent?: () => boolean): Promise<ManagedReservation> {
  const response = await submitCsrfProtectedRequestOnce<unknown>(
    `${managePath(reservationId)}/estimated-arrival`,
    "POST",
    { arrivalDate: input.arrivalDate, arrivalTime: input.arrivalTime },
    {},
    stillCurrent
  );
  if (response.status !== 200) throw new ManagementContractError();
  const updated = toManagedReservation(response.data, reservationId);
  // A successful update answers the updated reservation, so it must carry exactly the arrival that was sent (a read may have no estimate, this answer may not). Anything
  // else (missing, null, another date or time) is not "saved": it is an unusable answer, and the caller takes its unknown-result path.
  if (updated.estimatedArrival?.arrivalDate !== input.arrivalDate || updated.estimatedArrival?.arrivalTime !== input.arrivalTime) throw new ManagementContractError();
  return updated;
}

/**
 * `POST /manage/cancel` (PR12A): no body, no token, once (never replayed here), and only while `stillCurrent` (the initiating view) says so. The API answers exactly `204` for a cancellation and for a replay;
 * any other 2xx is not a documented answer, so the outcome is unknown ({@link ManagementContractError}) and the caller reads the booking instead of assuming.
 */
export async function cancelManagedReservation(reservationId: string, stillCurrent?: () => boolean): Promise<void> {
  const response = await submitCsrfProtectedRequestOnce<unknown>(`${managePath(reservationId)}/cancel`, "POST", undefined, {}, stillCurrent);
  if (response.status !== 204) throw new ManagementContractError();
}

export type AfterHoursStatus = "Pending" | "Approved" | "Declined";

/** PR12H: the guest's own after-hours request as `GET /manage/arrival-requests/after-hours` states it. Only the published members are kept (no staff actor, note or payment data). */
export interface AfterHoursRequest {
  requestId: string;
  status: AfterHoursStatus;
  /** `yyyy-MM-dd` and `HH:mm`: the property's wall clock as stored at intake, with the zone of that moment. */
  arrivalDate: string;
  arrivalTime: string;
  timeZoneId: string;
  submittedAtUtc: string;
  decidedAtUtc: string | null;
  /** The no-show deadline that applied when a Manager approved it (a snapshot, never the booking's current deadline); null unless Approved. */
  approvedNoShowDeadlineUtc: string | null;
}

export interface AfterHoursRequestState {
  reservationId: string;
  /** The server's display hint that a request may be offered; only a literal `true` counts. `POST` still judges the time. */
  canStartAfterHoursRequest: boolean;
  request: AfterHoursRequest | null;
}

const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/;
const isInstant = (value: unknown): value is string => typeof value === "string" && INSTANT.test(value) && !Number.isNaN(Date.parse(value));
const STATUSES: readonly string[] = ["Pending", "Approved", "Declined"];

function toAfterHoursRequest(data: unknown): AfterHoursRequest | null {
  if (data === null) return null;
  if (typeof data === "object" && data !== undefined) {
    const r = data as Record<string, unknown>;
    if (
      typeof r.requestId === "string" && GUID_D.test(r.requestId) &&
      typeof r.status === "string" && STATUSES.includes(r.status) &&
      typeof r.arrivalDate === "string" && DATE.test(r.arrivalDate) &&
      typeof r.arrivalTime === "string" && TIME.test(r.arrivalTime) &&
      isText(r.timeZoneId) && isInstant(r.submittedAtUtc)
    ) {
      // The shape of each state: Pending carries no decision; Approved carries the decision time and the deadline of that moment; Declined the decision time and no deadline.
      const decided = r.decidedAtUtc ?? null;
      const deadline = r.approvedNoShowDeadlineUtc ?? null;
      const shaped =
        r.status === "Pending" ? decided === null && deadline === null
        : r.status === "Approved" ? isInstant(decided) && isInstant(deadline)
        : isInstant(decided) && deadline === null;
      if (shaped) {
        return {
          requestId: r.requestId.toLowerCase(), status: r.status as AfterHoursStatus, arrivalDate: r.arrivalDate, arrivalTime: r.arrivalTime, timeZoneId: r.timeZoneId, submittedAtUtc: r.submittedAtUtc,
          decidedAtUtc: decided as string | null, approvedNoShowDeadlineUtc: deadline as string | null,
        };
      }
    }
  }
  throw new ManagementContractError();
}

/** Accepts only a body for exactly this reservation. A Pending request with the hint open is contradictory (the server would refuse a second one) and is not shown as a form. */
export function toAfterHoursRequestState(data: unknown, reservationId: string): AfterHoursRequestState {
  if (typeof data === "object" && data !== null) {
    const r = data as Record<string, unknown>;
    if (typeof r.reservationId === "string" && r.reservationId.toLowerCase() === reservationId && typeof r.canStartAfterHoursRequest === "boolean") {
      const request = toAfterHoursRequest(r.request);
      if (!(request?.status === "Pending" && r.canStartAfterHoursRequest)) return { reservationId, canStartAfterHoursRequest: r.canStartAfterHoursRequest, request };
    }
  }
  throw new ManagementContractError();
}

export const afterHoursPath = (reservationId: string) => `${managePath(reservationId)}/arrival-requests/after-hours`;

/** `GET /manage/arrival-requests/after-hours` (PR12G) with the cookies as they are: read-only, safe to repeat. */
export async function readAfterHoursRequest(reservationId: string, options: { signal?: AbortSignal } = {}): Promise<AfterHoursRequestState> {
  return toAfterHoursRequestState(await apiGet<unknown>(afterHoursPath(reservationId), { signal: options.signal }), reservationId);
}

/**
 * `POST /manage/arrival-requests` (PR12C) with exactly `{ kind: "AfterHoursArrival", arrivalDate, arrivalTime }`, once (never replayed here), and only while `stillCurrent` (the initiating view) says so.
 * The API answers 201 for a new request and 200 for the replay of the same Pending one; either must describe exactly the request that was sent, otherwise the outcome is unknown ({@link ManagementContractError})
 * and the caller reads the state instead of assuming. The answer is not shown: the page shows what the GET returns.
 */
export async function requestAfterHoursArrival(reservationId: string, input: ArrivalInput, stillCurrent?: () => boolean): Promise<void> {
  const response = await submitCsrfProtectedRequestOnce<unknown>(
    `${managePath(reservationId)}/arrival-requests`,
    "POST",
    { kind: "AfterHoursArrival", arrivalDate: input.arrivalDate, arrivalTime: input.arrivalTime },
    {},
    stillCurrent
  );
  const body = response.data as Record<string, unknown> | undefined;
  if (
    (response.status !== 201 && response.status !== 200) ||
    typeof body !== "object" || body === null ||
    typeof body.requestId !== "string" || !GUID_D.test(body.requestId) ||
    body.kind !== "AfterHoursArrival" || body.status !== "Pending" ||
    body.arrivalDate !== input.arrivalDate || body.arrivalTime !== input.arrivalTime ||
    !isText(body.propertyTimeZoneId) || !isInstant(body.submittedAtUtc)
  ) {
    throw new ManagementContractError();
  }
}

/**
 * One exchange per link-open, even if the page is mounted again while the request is out: the second mount joins the first's request instead of
 * sending anything, and a read that starts meanwhile waits for it (a read before the cookie exists would answer 401 for a link that is about to work).
 * Kept at module scope on purpose; it holds a promise and two flags, never the token.
 *
 * PR09-C13: an entry is either LIVE or DEAD. Live: its POST was handed to the transport (`handedOver`, can no longer be recalled), or it still waits for its CSRF token and its
 * initiating view is current. Dead: not handed over and `stillCurrent()` is false; the view's epoch only goes up, so it can never send. A dead entry is not joined, not waited for
 * (a read that waited would be stuck behind a held CSRF response) and is replaced by the next attempt; its late cleanup removes only its own entry.
 */
interface ExchangeEntry {
  promise: Promise<void>;
  handedOver: boolean;
  stillCurrent: () => boolean;
  onHandedOver: Set<() => void>;
}

const exchangesInFlight = new Map<string, ExchangeEntry>();

const isDead = (entry: ExchangeEntry) => !entry.handedOver && !entry.stillCurrent();

type ExchangeSender = (id: string, token: string, stillCurrent: () => boolean, onHandedOver: () => void) => Promise<void>;

/** `onHandedOver` is called when the POST this call belongs to is handed to the transport (at once, for a joined request that already was). */
export function exchangeOnce(
  reservationId: string,
  token: string,
  send: ExchangeSender = exchangeManagementLink,
  stillCurrent: () => boolean = () => true,
  onHandedOver?: () => void
): Promise<void> {
  const running = exchangesInFlight.get(reservationId);
  if (running && !isDead(running)) {
    if (onHandedOver) {
      if (running.handedOver) onHandedOver();
      else running.onHandedOver.add(onHandedOver);
    }
    return running.promise;
  }
  const entry: ExchangeEntry = { promise: Promise.resolve(), handedOver: false, stillCurrent, onHandedOver: new Set(onHandedOver ? [onHandedOver] : []) };
  entry.promise = send(reservationId, token, stillCurrent, () => {
    entry.handedOver = true;
    entry.onHandedOver.forEach((notify) => notify());
  }).finally(() => {
    if (exchangesInFlight.get(reservationId) === entry) exchangesInFlight.delete(reservationId);
  });
  exchangesInFlight.set(reservationId, entry);
  return entry.promise;
}

/** Resolves when no live exchange of this reservation is outstanding (its failure is the exchanging caller's to report, not this waiter's). A dead one will send nothing and is not waited for. */
export function whenExchangeSettled(reservationId: string): Promise<void> {
  const running = exchangesInFlight.get(reservationId);
  return running && !isDead(running) ? running.promise.then(() => undefined, () => undefined) : Promise.resolve();
}
