/**
 * BHA-CHECKOUT-001-PR13D: the per-tab tuple of an unconfirmed cash attempt — what is stored, who can see it, and what happens when storage cannot be trusted.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { clearPending, gateFor, markFirstSend, pendingOf, savePending, subscribePending, type PendingCash } from "./cashPending";

const A = "11111111-1111-1111-1111-111111111111";
const B = "22222222-2222-2222-2222-222222222222";
const P = "10000000-0000-0000-0000-000000000001";
const Q = "10000000-0000-0000-0000-000000000002";
const R1 = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const R2 = "7a9d1f20-8b3c-4c55-8e61-2d4f6a8b0c22";
const KEY = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
const record = (patch: Partial<PendingCash> = {}): PendingCash => ({ staffAccountId: A, propertyId: P, reservationId: R1, amount: "500000", key: KEY, ...patch });

beforeEach(() => sessionStorage.clear());
afterEach(() => vi.restoreAllMocks());

describe("saving and finding the tuple", () => {
  it("stores exactly the five members, under one name per Staff, Property and booking, and finds it as the owner's", () => {
    expect(savePending(record())).toBe(true);
    expect(sessionStorage.length).toBe(1);
    const [name] = Object.keys(sessionStorage);
    expect(name).toContain(R1);
    expect(JSON.parse(sessionStorage.getItem(name)!)).toEqual(record());
    expect(gateFor(A, P, R1)).toEqual({ state: "own", record: record(), firstSend: false });
    expect(pendingOf(A, P)).toEqual([record()]);
  });

  it("never stores a balance, a receipt, guest data or anything else, and nothing in localStorage", () => {
    savePending(record());
    expect(Object.keys(JSON.parse(sessionStorage.getItem(Object.keys(sessionStorage)[0])!)).sort()).toEqual(["amount", "key", "propertyId", "reservationId", "staffAccountId"]);
    expect(localStorage.length).toBe(0);
  });

  it("does not overwrite: a second attempt for the same booking is refused and the first tuple is kept", () => {
    expect(savePending(record())).toBe(true);
    expect(savePending(record({ amount: "1", key: "ffffffff-ffff-4fff-bfff-ffffffffffff" }))).toBe(false);
    expect(pendingOf(A, P)).toEqual([record()]);
  });

  it("is free when there is nothing, and the GUID letter case makes no difference", () => {
    expect(gateFor(A, P, R1)).toEqual({ state: "free" });
    savePending(record());
    expect(gateFor(A.toUpperCase(), P.toUpperCase(), R1.toUpperCase())).toMatchObject({ state: "own" });
  });

  it("clearing removes it, for the owner and in the gate", () => {
    savePending(record());
    clearPending(record());
    expect(sessionStorage.length).toBe(0);
    expect(gateFor(A, P, R1)).toEqual({ state: "free" });
    expect(pendingOf(A, P)).toEqual([]);
  });
});

describe("clearing only ever drops the tuple that was sent", () => {
  const stored = () => sessionStorage.getItem(sessionStorage.key(0) as string);

  it.each([
    ["another key", { key: "ffffffff-ffff-4fff-bfff-ffffffffffff" }],
    ["another amount", { amount: "999" }],
  ])("a record under the same name with %s is left alone", (_, other) => {
    savePending(record(other));
    const before = stored();
    clearPending(record());
    expect(stored()).toBe(before);
    expect(gateFor(A, P, R1)).toMatchObject({ state: "own", record: record(other) });
  });

  it("a missing record stays missing and another booking's, Staff's or Property's record is not touched", () => {
    savePending(record({ reservationId: R2 }));
    savePending(record({ staffAccountId: B }));
    clearPending(record());
    expect(sessionStorage.length).toBe(2);
  });

  it("something corrupt under the name is kept, so the gate still says storage", () => {
    savePending(record());
    const name = sessionStorage.key(0) as string;
    sessionStorage.setItem(name, "{not json");
    clearPending(record());
    expect(sessionStorage.getItem(name)).toBe("{not json");
    expect(gateFor(A, P, R1)).toEqual({ state: "storage" });
  });

  it("an unreadable storage is not changed and does not throw", () => {
    savePending(record());
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new DOMException("denied", "SecurityError");
    });
    expect(() => clearPending(record())).not.toThrow();
    vi.restoreAllMocks();
    expect(sessionStorage.length).toBe(1);
  });

  it("the end of an earlier first send does not take the mark of a newer one under the same name", () => {
    const newer = record({ amount: "777", key: "ffffffff-ffff-4fff-bfff-ffffffffffff" });
    savePending(newer);
    markFirstSend(newer, true);
    markFirstSend(record(), false); // the late end of the earlier attempt
    expect(gateFor(A, P, R1)).toMatchObject({ state: "own", firstSend: true });
    expect(pendingOf(A, P)).toEqual([]);
    markFirstSend(newer, false);
    expect(pendingOf(A, P)).toEqual([newer]);
  });
});

describe("who sees what", () => {
  it("another Staff member's tuple for the same booking is only 'other': nothing of it is in the answer", () => {
    savePending(record({ staffAccountId: B }));
    const gate = gateFor(A, P, R1);
    expect(gate).toEqual({ state: "other" });
    expect(JSON.stringify(gate)).not.toContain("500000");
    expect(JSON.stringify(gate)).not.toContain(KEY);
    expect(pendingOf(A, P)).toEqual([]);
  });

  it("another booking, another Property and another Staff are separate: each sees only its own", () => {
    savePending(record());
    savePending(record({ reservationId: R2, amount: "7" }));
    savePending(record({ propertyId: Q }));
    savePending(record({ staffAccountId: B }));
    expect(pendingOf(A, P)?.map((r) => r.reservationId).sort()).toEqual([R1, R2].sort());
    expect(pendingOf(A, Q)?.map((r) => r.reservationId)).toEqual([R1]);
    expect(pendingOf(B, P)?.map((r) => r.staffAccountId)).toEqual([B]);
    expect(gateFor(A, P, R2)).toMatchObject({ state: "own", record: { amount: "7" } });
    expect(gateFor(A, Q, R2)).toEqual({ state: "free" });
  });

  it("a record in flight for its FIRST send is not offered for reconcile yet, but still blocks a new attempt", () => {
    const r = record();
    savePending(r);
    markFirstSend(r, true);
    expect(gateFor(A, P, R1)).toMatchObject({ state: "own", firstSend: true });
    expect(pendingOf(A, P)).toEqual([]);
    markFirstSend(r, false);
    expect(pendingOf(A, P)).toEqual([r]);
  });
});

describe("storage that cannot be trusted blocks, and never guesses", () => {
  it("a browser that will not store is a failed save", () => {
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new DOMException("full", "QuotaExceededError");
    });
    expect(savePending(record())).toBe(false);
    expect(sessionStorage.length).toBe(0);
  });

  it("a write that does not read back is a failed save and leaves nothing", () => {
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => undefined);
    expect(savePending(record())).toBe(false);
    expect(sessionStorage.length).toBe(0);
  });

  it("unreadable storage blocks the gate and hides the list", () => {
    savePending(record({ reservationId: R2 }));
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new DOMException("denied", "SecurityError");
    });
    expect(gateFor(A, P, R1)).toEqual({ state: "storage" });
    expect(pendingOf(A, P)).toBeNull();
    expect(savePending(record())).toBe(false);
  });

  it.each([
    ["not JSON", "{"],
    ["an extra member", JSON.stringify({ ...record(), balance: "1" })],
    ["a missing member", JSON.stringify({ propertyId: P })],
    ["an amount that is not canonical", JSON.stringify(record({ amount: "05" }))],
    ["a key that is not a UUID", JSON.stringify(record({ key: "nope" }))],
    ["a record that names another booking than its name", JSON.stringify(record({ reservationId: R2 }))],
  ])("something under this booking's name that is %s blocks a new attempt", (_, text) => {
    savePending(record());
    sessionStorage.setItem(Object.keys(sessionStorage)[0], text);
    expect(gateFor(A, P, R1)).toEqual({ state: "storage" });
    expect(pendingOf(A, P)).toEqual([]);
  });
});

describe("changes in this tab", () => {
  it("tell a listener about a save, a clear and a first-send mark, and stop after unsubscribe", () => {
    const listener = vi.fn();
    const off = subscribePending(listener);
    savePending(record());
    markFirstSend(record(), true);
    markFirstSend(record(), false);
    clearPending(record());
    expect(listener).toHaveBeenCalledTimes(4);
    off();
    savePending(record());
    expect(listener).toHaveBeenCalledTimes(4);
  });
});
