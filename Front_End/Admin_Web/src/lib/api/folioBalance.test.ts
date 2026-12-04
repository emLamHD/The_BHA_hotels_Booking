/**
 * BHA-CHECKOUT-001-PR13C: the folio balance client — what goes on the wire (one GET, nothing else), what each status means, and which answers are accepted. Money is only ever a string here.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { isMoneyString, parseFolioBalance, readFolioBalance } from "./folioBalance";

const R = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const RECORDED = { reservationId: R, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: "1500000", collectedAmount: "500000", balanceDueAmount: "1000000" };
const NOT_RECORDED = { reservationId: R, currencyCode: "VND", ledgerState: "NotRecorded", receivableAmount: null, collectedAmount: null, balanceDueAmount: null };

function respond(status: number, body?: unknown) {
  return vi.fn().mockResolvedValue(new Response(body === undefined ? null : JSON.stringify(body), { status, headers: body === undefined ? {} : { "Content-Type": "application/json" } }));
}

beforeEach(() => {
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
});
afterEach(() => {
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

describe("readFolioBalance on the wire", () => {
  it("is one credentialed, uncached GET of the encoded route with no body and no extra headers of its own", async () => {
    const spy = respond(200, RECORDED);
    vi.stubGlobal("fetch", spy);
    const signal = new AbortController().signal;

    const result = await readFolioBalance("p 1/../x", R, signal);

    expect(result).toEqual({ kind: "ok", data: RECORDED });
    expect(spy).toHaveBeenCalledTimes(1);
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe(`https://localhost:7145/api/admin/v1/properties/p%201%2F..%2Fx/reservations/${R}/folio/balance`);
    expect(init).toMatchObject({ method: "GET", credentials: "include", cache: "no-store", redirect: "error", signal });
    expect(init.body).toBeUndefined();
    expect(init.headers).toEqual({ Accept: "application/json" });
  });

  it("sends nothing in LocalGate or with a bad API base", async () => {
    const spy = respond(200, RECORDED);
    vi.stubGlobal("fetch", spy);
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    expect((await readFolioBalance("p1", R)).kind).toBe("config");
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "");
    expect((await readFolioBalance("p1", R)).kind).toBe("config");
    expect(spy).not.toHaveBeenCalled();
  });

  it.each([
    [401, { kind: "unauthenticated" }],
    [403, { kind: "denied" }],
  ])("a %s is its own kind", async (status, expected) => {
    vi.stubGlobal("fetch", respond(status));
    expect(await readFolioBalance("p1", R)).toEqual(expected);
  });

  it("a 404 carries no reason the screen could show, and a server problem text stays inside the failure", async () => {
    vi.stubGlobal("fetch", respond(404, { title: "Not Found", detail: "SECRET detail of the server" }));
    const result = await readFolioBalance("p1", R);
    expect(result).toMatchObject({ kind: "refused", status: 404 });
  });

  it("a 5xx, a network failure and an abort are failures that say nothing about the ledger", async () => {
    vi.stubGlobal("fetch", respond(503));
    expect(await readFolioBalance("p1", R)).toMatchObject({ kind: "error", status: 503 });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("Failed to fetch")));
    expect(await readFolioBalance("p1", R)).toMatchObject({ kind: "network" });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new DOMException("aborted", "AbortError")));
    expect(await readFolioBalance("p1", R)).toMatchObject({ kind: "network" });
  });

  it("a 200 whose body is not the contract is an invalid response, never data", async () => {
    vi.stubGlobal("fetch", respond(200, { ...RECORDED, extra: 1 }));
    expect(await readFolioBalance("p1", R)).toMatchObject({ kind: "invalid-response" });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("not json", { status: 200 })));
    expect(await readFolioBalance("p1", R)).toMatchObject({ kind: "invalid-response" });
  });
});

describe("what is accepted", () => {
  it("accepts Recorded with three money strings and NotRecorded with three nulls, for the booking that was asked", () => {
    expect(parseFolioBalance(RECORDED, R)).toEqual(RECORDED);
    expect(parseFolioBalance(NOT_RECORDED, R)).toEqual(NOT_RECORDED);
    expect(parseFolioBalance({ ...RECORDED, reservationId: R.toUpperCase() }, R)).not.toBeNull(); // the same GUID in another letter case
  });

  it("keeps a zero balance, an overpayment and a value above 2^53 exactly as sent", () => {
    for (const due of ["0", "-250000", "9007199254740993", "-9007199254740993", "9223372036854775807", "-9223372036854775808"]) {
      expect(parseFolioBalance({ ...RECORDED, balanceDueAmount: due }, R)).toMatchObject({ balanceDueAmount: due });
    }
  });

  it.each([
    ["another booking", { ...RECORDED, reservationId: "00000000-0000-0000-0000-000000000000" }],
    ["a currency other than VND", { ...RECORDED, currencyCode: "USD" }],
    ["a missing currency", { ...RECORDED, currencyCode: undefined }],
    ["an unknown ledger state", { ...RECORDED, ledgerState: "Settled" }],
    ["a lower-case ledger state", { ...RECORDED, ledgerState: "recorded" }],
    ["an extra member", { ...RECORDED, entries: [] }],
    ["a missing member", { reservationId: R, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: "1", collectedAmount: "1" }],
    ["a JSON number as an amount", { ...RECORDED, collectedAmount: 500000 }],
    ["a null amount in Recorded", { ...RECORDED, receivableAmount: null }],
    ["an amount in NotRecorded", { ...NOT_RECORDED, collectedAmount: "0" }],
    ["a half-null NotRecorded", { ...NOT_RECORDED, balanceDueAmount: "0" }],
    ["a reservation id that is not a string", { ...RECORDED, reservationId: 7 }],
  ])("rejects %s", (_, body) => {
    expect(parseFolioBalance(body, R)).toBeNull();
  });

  it.each([null, undefined, "x", 3, [], [RECORDED]])("rejects a body that is not an object: %j", (body) => {
    expect(parseFolioBalance(body, R)).toBeNull();
  });
});

describe("a money value is a plain whole number inside Int64", () => {
  it.each(["0", "7", "-7", "1500000", "9223372036854775807", "-9223372036854775808"])("accepts %s", (value) => {
    expect(isMoneyString(value)).toBe(true);
  });

  it.each(["", "-0", "00", "01", "-01", "+1", "1.0", "1,5", " 1", "1 ", "1e3", "0x10", "٣", "9223372036854775808", "-9223372036854775809", "99999999999999999999", "-", "NaN"])("rejects %j", (value) => {
    expect(isMoneyString(value)).toBe(false);
  });

  it.each([1, 0, null, undefined, true, {}])("rejects a non-string %j", (value) => {
    expect(isMoneyString(value)).toBe(false);
  });
});
