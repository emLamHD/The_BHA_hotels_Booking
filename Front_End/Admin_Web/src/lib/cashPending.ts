import { isCanonicalUuid, isCashAmount } from "@/lib/api/cashPayment";

/**
 * BHA-CHECKOUT-001-PR13D: the one thing the browser keeps about a cash payment — and only from the moment the POST is about to be sent until the server's answer is known. It is the tuple the same request needs to be
 * sent again: Staff, Property, booking, amount and the Idempotency-Key. Never a balance, a receipt, guest data, a credential, a response or a payload; it is never logged or put in the page.
 *
 * `sessionStorage` is per tab: a closed tab, cleared storage or another machine loses it, and the runbook says what the operator does then. One record per Staff + Property + booking, under a name that holds all three,
 * so a Staff member only ever finds their own and another Staff member's record for the same booking is seen as "someone has an unconfirmed attempt" without its amount or key. Storage that cannot be read or written is
 * reported as unusable, and the caller then sends nothing.
 */

export interface PendingCash {
  staffAccountId: string;
  propertyId: string;
  reservationId: string;
  amount: string;
  key: string;
}

const PREFIX = "bha.admin.cash-pending.v1";
const lower = (id: string) => id.toLowerCase();
const head = (propertyId: string, reservationId?: string) => [PREFIX, lower(propertyId), ...(reservationId === undefined ? [] : [lower(reservationId)])].join("|") + "|";
const nameOf = (r: PendingCash) => head(r.propertyId, r.reservationId) + lower(r.staffAccountId);

/** The stored record, or `null` unless it is exactly a tuple of this shape whose name says the same Staff, Property and booking. */
function parse(name: string, text: string | null): PendingCash | null {
  if (text === null) return null;
  try {
    const x: unknown = JSON.parse(text);
    if (typeof x !== "object" || x === null || Array.isArray(x) || Object.keys(x).length !== 5) return null;
    const r = x as Record<string, unknown>;
    const ids = [r.staffAccountId, r.propertyId, r.reservationId];
    if (!ids.every((id): id is string => typeof id === "string" && id.length > 0) || !isCashAmount(r.amount) || !isCanonicalUuid(r.key)) return null;
    const record: PendingCash = { staffAccountId: r.staffAccountId as string, propertyId: r.propertyId as string, reservationId: r.reservationId as string, amount: r.amount, key: r.key };
    return nameOf(record) === name ? record : null;
  } catch {
    return null;
  }
}

const names = (store: Storage, prefix: string): string[] => Array.from({ length: store.length }, (_, i) => store.key(i)).filter((k): k is string => k !== null && k.startsWith(prefix));

/** Records whose FIRST send is on the wire right now (this tab, in memory only): name -> the key of that send, so another attempt under the same name is never taken for it. */
const firstSends = new Map<string, string>();

export type Gate =
  | { state: "free" }
  /** `firstSend`: its first POST is still on the wire, so it is "sending", not yet "unconfirmed". */
  | { state: "own"; record: PendingCash; firstSend: boolean }
  /** Another Staff member's unconfirmed attempt for this booking: nothing of it is exposed. */
  | { state: "other" }
  /** Storage cannot be used, or holds something under this booking's name that is not a record: no new attempt. */
  | { state: "storage" };

/** What stands in the way of a NEW attempt for this booking. */
export function gateFor(staffAccountId: string, propertyId: string, reservationId: string): Gate {
  try {
    const store = window.sessionStorage;
    const own = nameOf({ staffAccountId, propertyId, reservationId, amount: "1", key: "" });
    const stored = store.getItem(own);
    if (stored !== null) {
      const record = parse(own, stored);
      return record ? { state: "own", record, firstSend: firstSends.get(own) === record.key } : { state: "storage" };
    }
    return names(store, head(propertyId, reservationId)).length > 0 ? { state: "other" } : { state: "free" };
  } catch {
    return { state: "storage" };
  }
}

/** This Staff member's records at this Property, or `null` when storage cannot be read. */
export function pendingOf(staffAccountId: string, propertyId: string): PendingCash[] | null {
  try {
    const store = window.sessionStorage;
    return names(store, head(propertyId))
      .map((name) => parse(name, store.getItem(name)))
      .filter((r): r is PendingCash => r !== null && lower(r.staffAccountId) === lower(staffAccountId) && firstSends.get(nameOf(r)) !== r.key);
  } catch {
    return null;
  }
}

const listeners = new Set<() => void>();
/** A change in THIS tab (a `storage` event is never fired for it). */
export const subscribePending = (listener: () => void) => {
  listeners.add(listener);
  return () => void listeners.delete(listener);
};
const changed = () => listeners.forEach((listener) => listener());

/** Writes the record and reads it back; `false` (nothing stored) when the name is taken or the browser would not keep it. */
export function savePending(record: PendingCash): boolean {
  try {
    const store = window.sessionStorage;
    const name = nameOf(record);
    if (store.getItem(name) !== null) return false;
    const text = JSON.stringify(record);
    store.setItem(name, text);
    const kept = store.getItem(name) === text;
    if (!kept) store.removeItem(name);
    else changed();
    return kept;
  } catch {
    return false;
  }
}

/** Marks, or un-marks, THIS send (its key) as the first one on the wire; un-marking never touches another attempt's mark under the same name. */
export function markFirstSend(record: PendingCash, on: boolean): void {
  const name = nameOf(record);
  if (on) firstSends.set(name, record.key);
  else if (firstSends.get(name) === record.key) firstSends.delete(name);
  changed();
}

const sameTuple = (a: PendingCash, b: PendingCash) => nameOf(a) === nameOf(b) && a.amount === b.amount && a.key === b.key;

/**
 * Drops the stored record only while it is still exactly the tuple that was sent (Staff, Property, booking, amount and key). A record that is missing, corrupt, unreadable or belongs to another attempt —
 * a late answer of attempt A, with attempt B stored under the same name — stays untouched.
 */
export function clearPending(record: PendingCash): void {
  try {
    const store = window.sessionStorage;
    const name = nameOf(record);
    const stored = parse(name, store.getItem(name));
    if (stored && sameTuple(stored, record)) store.removeItem(name);
  } catch {
    // Nothing more can be done: the tuple stays, and the next gate check says so.
  }
  changed();
}
