import { call, type WebsiteResult } from "./website";

/**
 * BHA-CHECKOUT-001-PR13C: the Admin client of the Manager's folio balance read (`GET /api/admin/v1/properties/{propertyId}/reservations/{reservationId}/folio/balance`, PR13A). It only reads. Access, the
 * pilot and the Manager permission are decided by the server (401, 403, 404); nothing here decides them. The answer is checked against the published contract before anything renders: an unknown or missing
 * field, another reservation, a currency other than VND, an unknown ledger state, or a money value that is not a plain whole number inside Int64 is an invalid response, never data.
 *
 * Money stays a string end to end (a JSON number loses precision above 2^53). BigInt is used only to check the Int64 range and to compare with zero; nothing here adds, subtracts or recomputes a figure.
 */

export type FolioBalance =
  | { reservationId: string; currencyCode: "VND"; ledgerState: "Recorded"; receivableAmount: string; collectedAmount: string; balanceDueAmount: string }
  /** No RoomCharge in the ledger: nothing is known about what is owed or paid (the three amounts are null). It does not mean unpaid. */
  | { reservationId: string; currencyCode: "VND"; ledgerState: "NotRecorded"; receivableAmount: null; collectedAmount: null; balanceDueAmount: null };

const rec = (x: unknown): x is Record<string, unknown> => typeof x === "object" && x !== null && !Array.isArray(x);
const exactKeys = (x: Record<string, unknown>, keys: readonly string[]) => {
  const own = Object.keys(x);
  return own.length === keys.length && keys.every((key) => key in x);
};

// Not `2n ** 63n`: the project targets ES2017, where BigInt literals do not compile.
const INT64_MIN = BigInt("-9223372036854775808");
const INT64_MAX = BigInt("9223372036854775807");

/** A signed whole number as the server writes it: no `+`, no fraction, no leading zero, no `-0`, inside Int64. */
export function isMoneyString(x: unknown): x is string {
  if (typeof x !== "string" || !/^(0|-?[1-9][0-9]*)$/.test(x)) return false;
  const value = BigInt(x);
  return value >= INT64_MIN && value <= INT64_MAX;
}

/** `null` when the body is not exactly the PR13A answer for `reservationId` (compared as the server wrote it, ignoring only letter case of the GUID). */
export function parseFolioBalance(x: unknown, reservationId: string): FolioBalance | null {
  if (!rec(x) || !exactKeys(x, ["reservationId", "currencyCode", "ledgerState", "receivableAmount", "collectedAmount", "balanceDueAmount"])) return null;
  if (typeof x.reservationId !== "string" || x.reservationId.toLowerCase() !== reservationId.toLowerCase() || x.currencyCode !== "VND") return null;
  const { receivableAmount: receivable, collectedAmount: collected, balanceDueAmount: due } = x;
  if (x.ledgerState === "Recorded") {
    return isMoneyString(receivable) && isMoneyString(collected) && isMoneyString(due)
      ? { reservationId: x.reservationId, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: receivable, collectedAmount: collected, balanceDueAmount: due }
      : null;
  }
  if (x.ledgerState === "NotRecorded") {
    return receivable === null && collected === null && due === null
      ? { reservationId: x.reservationId, currencyCode: "VND", ledgerState: "NotRecorded", receivableAmount: null, collectedAmount: null, balanceDueAmount: null }
      : null;
  }
  return null;
}

export const readFolioBalance = (propertyId: string, reservationId: string, signal?: AbortSignal): Promise<WebsiteResult<FolioBalance>> =>
  call<FolioBalance>("GET", `/api/admin/v1/properties/${encodeURIComponent(propertyId)}/reservations/${encodeURIComponent(reservationId)}/folio/balance`, undefined, {
    write: false,
    signal,
    parse: (data) => parseFolioBalance(data, reservationId),
  });
