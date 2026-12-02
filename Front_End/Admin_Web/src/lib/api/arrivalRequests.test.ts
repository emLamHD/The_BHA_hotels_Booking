/**
 * BHA-CHECKOUT-001-PR12F: the arrival-request client — what goes on the wire, what each status means, and which answers are accepted.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { decideArrivalRequest, parseArrivalRequestDecision, parseArrivalRequestPage, readArrivalRequests } from "./arrivalRequests";

const P = "11111111-1111-1111-1111-111111111111";
const R1 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1";
const R2 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa2";
const ITEM = {
  requestId: R1, reservationId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb1", kind: "AfterHoursArrival", status: "Pending", arrivalDate: "2026-12-20", arrivalTime: "23:30",
  timeZoneId: "Asia/Ho_Chi_Minh", arrivalAtUtc: "2026-12-20T16:30:00+00:00", submittedAtUtc: "2026-12-19T03:00:00.123456+00:00",
};
const PAGE = { propertyId: P, items: [ITEM], nextCursor: { afterArrivalAtUtc: "2026-12-20T16:30:00+00:00", afterRequestId: R1 } };
const DECISION = { requestId: R1, reservationId: ITEM.reservationId, status: "Approved", decidedAtUtc: "2026-12-20T10:00:00+00:00", noShowDeadlineUtc: "2026-12-20T16:30:00+00:00", replayed: false };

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

describe("readArrivalRequests on the wire", () => {
  it("is one credentialed, uncached GET of the encoded route, with no body and no query on the first page", async () => {
    const spy = respond(200, PAGE);
    vi.stubGlobal("fetch", spy);
    const signal = new AbortController().signal;

    const result = await readArrivalRequests("p 1/x", undefined, signal);

    expect(result).toEqual({ kind: "ok", data: PAGE });
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("https://localhost:7145/api/admin/v1/properties/p%201%2Fx/arrival-requests");
    expect(init).toMatchObject({ method: "GET", credentials: "include", cache: "no-store", redirect: "error", signal });
    expect(init.body).toBeUndefined();
    expect(init.headers).toEqual({ Accept: "application/json" });
  });

  it("sends the cursor pair exactly as the server wrote it, URL-encoded (a `+` offset must not turn into a space)", async () => {
    const spy = respond(200, { ...PAGE, nextCursor: null });
    vi.stubGlobal("fetch", spy);

    await readArrivalRequests(P, { afterArrivalAtUtc: "2026-12-20T16:30:00.5+00:00", afterRequestId: R2 });

    expect((spy.mock.calls[0] as [string])[0]).toBe(`https://localhost:7145/api/admin/v1/properties/${P}/arrival-requests?afterArrivalAtUtc=2026-12-20T16%3A30%3A00.5%2B00%3A00&afterRequestId=${R2}`);
  });

  it.each([
    [401, { kind: "unauthenticated" }],
    [403, { kind: "denied" }],
  ])("%s is its own kind, never an empty list", async (status, expected) => {
    vi.stubGlobal("fetch", respond(status));
    expect(await readArrivalRequests(P)).toEqual(expected);
  });

  it("404 and 400 are refusals that name their status; 5xx is an error; a network failure is not an answer", async () => {
    vi.stubGlobal("fetch", respond(404, { title: "nope" }));
    expect(await readArrivalRequests(P)).toMatchObject({ kind: "refused", status: 404 });
    vi.stubGlobal("fetch", respond(400, { detail: "bad cursor" }));
    expect(await readArrivalRequests(P)).toMatchObject({ kind: "refused", status: 400, detail: "bad cursor" });
    vi.stubGlobal("fetch", respond(503));
    expect(await readArrivalRequests(P)).toMatchObject({ kind: "error", status: 503 });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("offline")));
    expect(await readArrivalRequests(P)).toMatchObject({ kind: "network" });
  });

  it("sends nothing in LocalGate or with a bad API base", async () => {
    const spy = respond(200, PAGE);
    vi.stubGlobal("fetch", spy);
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    expect((await readArrivalRequests(P)).kind).toBe("config");
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "");
    expect((await decideArrivalRequest(P, R1, "Approve")).kind).toBe("config");
    expect(spy).not.toHaveBeenCalled();
  });
});

describe("the queue allowlist", () => {
  it("accepts the page, an empty page and a null cursor", () => {
    expect(parseArrivalRequestPage(PAGE)).toEqual(PAGE);
    expect(parseArrivalRequestPage({ propertyId: P, items: [], nextCursor: null })).toEqual({ propertyId: P, items: [], nextCursor: null });
  });

  it.each([
    ["an extra top-level member", { ...PAGE, total: 3 }],
    ["a missing nextCursor", { propertyId: P, items: [] }],
    ["a property that is not a GUID", { ...PAGE, propertyId: "p1" }],
    ["an item with an extra member (guest name)", { ...PAGE, items: [{ ...ITEM, guestName: "A" }] }],
    ["an item without a member", { ...PAGE, items: [{ ...ITEM, submittedAtUtc: undefined }] }],
    ["an unknown kind", { ...PAGE, items: [{ ...ITEM, kind: "Upgrade" }] }],
    ["a status other than Pending", { ...PAGE, items: [{ ...ITEM, status: "Approved" }] }],
    ["a time that is not HH:mm", { ...PAGE, items: [{ ...ITEM, arrivalTime: "24:00" }] }],
    ["an impossible date", { ...PAGE, items: [{ ...ITEM, arrivalDate: "2026-02-30" }] }],
    ["an instant without an offset", { ...PAGE, items: [{ ...ITEM, arrivalAtUtc: "2026-12-20T16:30:00" }] }],
    ["a request id that is not a GUID", { ...PAGE, items: [{ ...ITEM, requestId: "r1" }] }],
    ["a cursor with half its pair", { ...PAGE, nextCursor: { afterArrivalAtUtc: "2026-12-20T16:30:00+00:00" } }],
    ["a cursor with an extra member", { ...PAGE, nextCursor: { ...PAGE.nextCursor, x: 1 } }],
    ["a cursor with a bad instant", { ...PAGE, nextCursor: { ...PAGE.nextCursor, afterArrivalAtUtc: "soon" } }],
    ["an array", []],
  ])("rejects %s", (_, body) => {
    expect(parseArrivalRequestPage(body)).toBeNull();
  });

  it("a rejected answer is an invalid response, never data", async () => {
    vi.stubGlobal("fetch", respond(200, { ...PAGE, items: [{ ...ITEM, kind: "Upgrade" }] }));
    expect(await readArrivalRequests(P)).toMatchObject({ kind: "invalid-response" });
  });
});

describe("decideArrivalRequest on the wire", () => {
  it("is one credentialed POST of exactly {decision}, with no signal and no other member", async () => {
    const spy = respond(200, DECISION);
    vi.stubGlobal("fetch", spy);

    expect(await decideArrivalRequest(P, R1, "Approve")).toEqual({ kind: "ok", data: DECISION });

    expect(spy).toHaveBeenCalledTimes(1);
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe(`https://localhost:7145/api/admin/v1/properties/${P}/arrival-requests/${R1}/decision`);
    expect(init).toMatchObject({ method: "POST", credentials: "include", cache: "no-store", redirect: "error" });
    expect(init.signal).toBeUndefined();
    expect(init.body).toBe('{"decision":"Approve"}');
    expect(init.headers).toEqual({ Accept: "application/json", "Content-Type": "application/json" });
    await decideArrivalRequest(P, R1, "Decline");
    expect((spy.mock.calls[1] as [string, RequestInit])[1].body).toBe('{"decision":"Decline"}');
  });

  it.each([
    [401, { kind: "unauthenticated" }],
    [403, { kind: "denied" }],
    [404, { kind: "refused", status: 404 }],
    [409, { kind: "refused", status: 409 }],
    [400, { kind: "refused", status: 400 }],
    [429, { kind: "error", status: 429 }],
  ])("%s keeps its meaning", async (status, expected) => {
    vi.stubGlobal("fetch", respond(status, { title: "x" }));
    expect(await decideArrivalRequest(P, R1, "Approve")).toMatchObject(expected);
  });

  it("5xx, no answer, and an answer that is not the contract are unverified: the server may have written", async () => {
    vi.stubGlobal("fetch", respond(500));
    expect((await decideArrivalRequest(P, R1, "Approve")).kind).toBe("unverified");
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("offline")));
    expect((await decideArrivalRequest(P, R1, "Approve")).kind).toBe("unverified");
    vi.stubGlobal("fetch", respond(200, { ...DECISION, status: "Maybe" }));
    expect((await decideArrivalRequest(P, R1, "Approve")).kind).toBe("unverified");
  });
});

describe("the decision allowlist", () => {
  it("accepts an approval with its deadline and a decline with a null one", () => {
    expect(parseArrivalRequestDecision(DECISION)).toEqual(DECISION);
    const declined = { ...DECISION, status: "Declined", noShowDeadlineUtc: null, replayed: true };
    expect(parseArrivalRequestDecision(declined)).toEqual(declined);
  });

  it.each([
    ["an approval without a deadline", { ...DECISION, noShowDeadlineUtc: null }],
    ["a decline with a deadline", { ...DECISION, status: "Declined" }],
    ["an extra member", { ...DECISION, actor: "x" }],
    ["a missing replayed", { ...DECISION, replayed: undefined }],
    ["replayed as text", { ...DECISION, replayed: "false" }],
    ["a deadline without an offset", { ...DECISION, noShowDeadlineUtc: "2026-12-20T16:30:00" }],
    ["a status of Pending", { ...DECISION, status: "Pending" }],
    ["ids that are not GUIDs", { ...DECISION, requestId: "r1" }],
  ])("rejects %s", (_, body) => {
    expect(parseArrivalRequestDecision(body)).toBeNull();
  });
});
