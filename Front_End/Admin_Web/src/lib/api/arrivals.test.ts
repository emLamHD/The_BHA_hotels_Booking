/**
 * BHA-CHECKOUT-001-PR11C: the Arrivals client — what goes on the wire, what each status means, and which answers are accepted.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { parseArrivals, readArrivals } from "./arrivals";

const ITEM = {
  reservationId: "r1", confirmationNumber: "BHA-1", guestDisplayName: "Guest One", checkIn: "2026-07-26", checkOut: "2026-07-27",
  estimatedArrival: { date: "2026-07-26", time: "09:30", timeZoneId: "Asia/Tokyo" }, noShowDeadlineUtc: "2026-07-26T15:00:00+00:00", isNoShowDue: false,
};
const BODY = { propertyId: "p1", localDate: "2026-07-26", timeZoneId: "Asia/Ho_Chi_Minh", items: [ITEM] };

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

describe("readArrivals on the wire", () => {
  it("is one credentialed, uncached GET of the encoded route with no body and no extra headers of its own", async () => {
    const spy = respond(200, BODY);
    vi.stubGlobal("fetch", spy);
    const signal = new AbortController().signal;

    const result = await readArrivals("p 1/../x", signal);

    expect(result).toEqual({ kind: "ok", data: BODY });
    expect(spy).toHaveBeenCalledTimes(1);
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("https://localhost:7145/api/admin/v1/properties/p%201%2F..%2Fx/arrivals");
    expect(init).toMatchObject({ method: "GET", credentials: "include", cache: "no-store", redirect: "error", signal });
    expect(init.body).toBeUndefined();
    expect(init.headers).toEqual({ Accept: "application/json" });
  });

  it("sends nothing in LocalGate or with a bad API base", async () => {
    const spy = respond(200, BODY);
    vi.stubGlobal("fetch", spy);
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    expect((await readArrivals("p1")).kind).toBe("config");
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "");
    expect((await readArrivals("p1")).kind).toBe("config");
    expect(spy).not.toHaveBeenCalled();
  });

  it.each([
    [401, "unauthenticated"],
    [403, "denied"],
    [404, "refused"],
    [500, "error"],
  ])("tells HTTP %i apart as %s, never as an empty list", async (status, kind) => {
    vi.stubGlobal("fetch", respond(status, { title: "x" }));
    const result = await readArrivals("p1");
    expect(result.kind).toBe(kind);
    expect("data" in result).toBe(false);
    if (result.kind === "refused") expect(result.status).toBe(404);
  });

  it("says network when nothing answers and invalid-response for a 200 that is not the contract", async () => {
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("offline")));
    expect((await readArrivals("p1")).kind).toBe("network");
    vi.stubGlobal("fetch", respond(200, { ...BODY, items: "nope" }));
    expect((await readArrivals("p1")).kind).toBe("invalid-response");
    vi.stubGlobal("fetch", respond(200));
    expect((await readArrivals("p1")).kind).toBe("invalid-response");
  });
});

describe("parseArrivals: the published allowlist", () => {
  it("accepts every no-show state, an absent estimate and an empty list", () => {
    const off = { ...ITEM, noShowDeadlineUtc: null, isNoShowDue: null, estimatedArrival: null };
    const due = { ...ITEM, reservationId: "r2", isNoShowDue: true };
    expect(parseArrivals({ ...BODY, items: [off, ITEM, due] })?.items.map((i) => i.isNoShowDue)).toEqual([null, false, true]);
    expect(parseArrivals({ ...BODY, items: [] })?.items).toEqual([]);
  });

  it.each([
    ["an extra top-level field", { ...BODY, version: 1 }],
    ["a missing top-level field", { propertyId: "p1", localDate: "2026-07-26", items: [] }],
    ["an extra item field (contact)", { ...BODY, items: [{ ...ITEM, email: "g@example.com" }] }],
    ["a missing item field", { ...BODY, items: [{ ...ITEM, confirmationNumber: undefined }] }],
    ["an extra estimate field", { ...BODY, items: [{ ...ITEM, estimatedArrival: { ...ITEM.estimatedArrival, updatedAtUtc: "2026-07-01T00:00:00Z" } }] }],
    ["a deadline without its due flag", { ...BODY, items: [{ ...ITEM, isNoShowDue: null }] }],
    ["a due flag without its deadline", { ...BODY, items: [{ ...ITEM, noShowDeadlineUtc: null }] }],
    ["a deadline that is not an instant", { ...BODY, items: [{ ...ITEM, noShowDeadlineUtc: "soon" }] }],
    ["a due flag that is not a boolean", { ...BODY, items: [{ ...ITEM, isNoShowDue: "true" }] }],
    ["an impossible date", { ...BODY, items: [{ ...ITEM, checkIn: "2026-02-30" }] }],
    ["a date with a time", { ...BODY, localDate: "2026-07-26T00:00:00" }],
    ["an estimate time that is not HH:mm", { ...BODY, items: [{ ...ITEM, estimatedArrival: { ...ITEM.estimatedArrival, time: "9:30" } }] }],
    ["a blank estimate zone", { ...BODY, items: [{ ...ITEM, estimatedArrival: { ...ITEM.estimatedArrival, timeZoneId: " " } }] }],
    ["an array instead of an object", [BODY]],
    ["an item that is not an object", { ...BODY, items: [null] }],
  ])("refuses %s", (_, body) => {
    expect(parseArrivals(body)).toBeNull();
  });

  it("keeps the estimate's own time zone and the dates as the plain strings it was given", () => {
    const parsed = parseArrivals(BODY)!;
    expect(parsed.items[0].estimatedArrival).toEqual({ date: "2026-07-26", time: "09:30", timeZoneId: "Asia/Tokyo" });
    expect(parsed.localDate).toBe("2026-07-26");
    expect(parsed.items[0].noShowDeadlineUtc).toBe("2026-07-26T15:00:00+00:00");
  });
});
