/**
 * BHA-CHECKOUT-001-ROADMAP-PR17-ADMIN-PAYMENT-EXCEPTIONS-WEB: the payment exception queue client — what goes on the wire, what each status means, and which answers are accepted.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PAYMENT_EXCEPTION_LIMIT, parsePaymentExceptionItem, parsePaymentExceptionPage, readPaymentExceptions } from "./paymentExceptions";

const ITEM = { chargeId: "c1", attemptId: "a1", disposition: "UnderReview", reviewReason: "Mismatch", evidenceConflictMarked: false };
const PENDING = { chargeId: "c2", attemptId: "a2", disposition: "Pending", reviewReason: null, evidenceConflictMarked: true };
const BODY = { items: [ITEM, PENDING], hasMore: true };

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

describe("readPaymentExceptions on the wire", () => {
  it("is one credentialed, uncached GET of the encoded route with the page size, no body and no extra headers of its own", async () => {
    const spy = respond(200, BODY);
    vi.stubGlobal("fetch", spy);
    const signal = new AbortController().signal;

    const result = await readPaymentExceptions("p 1/../x", signal);

    expect(result).toEqual({ kind: "ok", data: BODY });
    expect(spy).toHaveBeenCalledTimes(1);
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe(`https://localhost:7145/api/admin/v1/properties/p%201%2F..%2Fx/payment-exceptions?limit=${PAYMENT_EXCEPTION_LIMIT}`);
    expect(init).toMatchObject({ method: "GET", credentials: "include", cache: "no-store", redirect: "error", signal });
    expect(init.body).toBeUndefined();
    expect(init.headers).toEqual({ Accept: "application/json" });
  });

  it("sends nothing in LocalGate or with a bad API base", async () => {
    const spy = respond(200, BODY);
    vi.stubGlobal("fetch", spy);
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    expect((await readPaymentExceptions("p1")).kind).toBe("config");
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "");
    expect((await readPaymentExceptions("p1")).kind).toBe("config");
    expect(spy).not.toHaveBeenCalled();
  });

  it.each([
    [401, "unauthenticated"],
    [403, "denied"],
    [404, "refused"],
    [500, "error"],
  ])("tells HTTP %i apart as %s, never as an empty list", async (status, kind) => {
    vi.stubGlobal("fetch", respond(status, { title: "x" }));
    expect((await readPaymentExceptions("p1")).kind).toBe(kind);
  });

  it("a lost answer is `network`, a body that is not the published shape is `invalid-response`", async () => {
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("offline")));
    expect((await readPaymentExceptions("p1")).kind).toBe("network");
    vi.stubGlobal("fetch", respond(200, { ...BODY, items: "nope" }));
    expect((await readPaymentExceptions("p1")).kind).toBe("invalid-response");
    vi.stubGlobal("fetch", respond(200));
    expect((await readPaymentExceptions("p1")).kind).toBe("invalid-response");
  });
});

describe("the published shape is the only one accepted", () => {
  it("accepts both kinds, an empty page and a reason code it does not know", () => {
    expect(parsePaymentExceptionPage(BODY)).toEqual(BODY);
    expect(parsePaymentExceptionPage({ items: [], hasMore: false })).toEqual({ items: [], hasMore: false });
    expect(parsePaymentExceptionItem({ ...ITEM, reviewReason: "SomethingNew" })?.reviewReason).toBe("SomethingNew");
  });

  it.each([
    ["an extra top-level field", { ...BODY, total: 2 }],
    ["a missing hasMore", { items: [] }],
    ["a non-boolean hasMore", { items: [], hasMore: "yes" }],
    ["an extra item field (an amount)", { items: [{ ...ITEM, amount: 1 }], hasMore: false }],
    ["a missing item field", { items: [{ chargeId: "c1", attemptId: "a1", disposition: "Pending", evidenceConflictMarked: true }], hasMore: false }],
    ["a disposition that is not on the queue", { items: [{ ...ITEM, disposition: "Applied" }], hasMore: false }],
    ["a blank id", { items: [{ ...ITEM, chargeId: " " }], hasMore: false }],
    ["a non-boolean conflict mark", { items: [{ ...ITEM, evidenceConflictMarked: "no" }], hasMore: false }],
    ["a blank reason", { items: [{ ...ITEM, reviewReason: "" }], hasMore: false }],
    ["an array instead of the page", [ITEM]],
    ["null", null],
  ])("refuses %s", (_, body) => {
    expect(parsePaymentExceptionPage(body)).toBeNull();
  });
});
