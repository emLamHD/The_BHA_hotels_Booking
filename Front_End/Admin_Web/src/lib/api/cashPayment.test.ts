/**
 * BHA-CHECKOUT-001-PR13D: the cash payment client — what goes on the wire (one POST, one key, the one-member body), which answers are a recorded payment, what each other answer means, and which of them end an attempt.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { endsAttempt, isCanonicalUuid, isCashAmount, newIdempotencyKey, parseCashReceipt, postCashPayment, toCashOutcome, type CashOutcome } from "./cashPayment";

const R = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const KEY = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
const RECEIPT = { reservationId: R, paymentEntryId: "9b8a7c6d-5e4f-4321-8abc-0123456789ab", amount: "500000", currencyCode: "VND", recordedAtUtc: "2026-12-04T06:51:33.7838189+00:00" };

const respond = (status: number, body?: unknown) =>
  vi.fn().mockResolvedValue(new Response(body === undefined ? null : JSON.stringify(body), { status, headers: body === undefined ? {} : { "Content-Type": "application/json" } }));

beforeEach(() => {
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
});
afterEach(() => {
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

describe("postCashPayment on the wire", () => {
  it("is one credentialed POST of the encoded route with the one key and exactly the one-member body", async () => {
    const spy = respond(201, RECEIPT);
    vi.stubGlobal("fetch", spy);

    const result = await postCashPayment("p 1/../x", R, "500000", KEY);

    expect(result).toEqual({ kind: "ok", data: RECEIPT });
    expect(spy).toHaveBeenCalledTimes(1);
    const [url, init] = spy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe(`https://localhost:7145/api/admin/v1/properties/p%201%2F..%2Fx/reservations/${R}/folio/cash-payments`);
    expect(init).toMatchObject({ method: "POST", credentials: "include", cache: "no-store", redirect: "error" });
    expect(init.signal).toBeUndefined(); // an abort cannot say whether the server got it
    expect(init.body).toBe('{"amount":"500000"}');
    expect(init.headers).toEqual({ Accept: "application/json", "Content-Type": "application/json", "Idempotency-Key": KEY });
  });

  it("keeps an amount above 2^53 exactly as the digits it was given", async () => {
    const spy = respond(201, { ...RECEIPT, amount: "9007199254740993" });
    vi.stubGlobal("fetch", spy);
    expect((await postCashPayment("p1", R, "9007199254740993", KEY)).kind).toBe("ok");
    expect((spy.mock.calls[0][1] as RequestInit).body).toBe('{"amount":"9007199254740993"}');
  });

  it("sends nothing in LocalGate or with a bad API base", async () => {
    const spy = respond(201, RECEIPT);
    vi.stubGlobal("fetch", spy);
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    expect((await postCashPayment("p1", R, "500000", KEY)).kind).toBe("config");
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "");
    expect((await postCashPayment("p1", R, "500000", KEY)).kind).toBe("config");
    expect(spy).not.toHaveBeenCalled();
  });

  it("a 200 (the first receipt again) is the same recorded result as a 201", async () => {
    vi.stubGlobal("fetch", respond(200, RECEIPT));
    expect(await postCashPayment("p1", R, "500000", KEY)).toEqual({ kind: "ok", data: RECEIPT });
  });
});

describe("a receipt is exactly the PR13B one for this booking and this amount", () => {
  it("accepts it, with the GUID in another letter case and the instant as Z or +00:00 with any fraction", () => {
    expect(parseCashReceipt(RECEIPT, R, "500000")).toEqual(RECEIPT);
    expect(parseCashReceipt({ ...RECEIPT, reservationId: R.toUpperCase() }, R, "500000")).not.toBeNull();
    for (const at of ["2026-12-04T06:51:33Z", "2026-12-04T06:51:33.1+00:00", "2026-12-04T06:51:33.7838189Z"]) {
      expect(parseCashReceipt({ ...RECEIPT, recordedAtUtc: at }, R, "500000")).not.toBeNull();
    }
  });

  it.each([
    ["another booking", { reservationId: "00000000-0000-0000-0000-000000000001" }],
    ["another amount", { amount: "500001" }],
    ["an amount with a leading zero", { amount: "0500000" }],
    ["a JSON number as the amount", { amount: 500000 }],
    ["a currency other than VND", { currencyCode: "USD" }],
    ["a missing currency", { currencyCode: undefined }],
    ["a payment id that is not a UUID", { paymentEntryId: "not-a-uuid" }],
    ["the all-zero payment id", { paymentEntryId: "00000000-0000-0000-0000-000000000000" }],
    ["a payment id that is a number", { paymentEntryId: 7 }],
    ["an instant that is not a date", { recordedAtUtc: "yesterday" }],
    ["an instant with another offset", { recordedAtUtc: "2026-12-04T06:51:33+07:00" }],
    ["an instant with no zone", { recordedAtUtc: "2026-12-04T06:51:33" }],
    ["an impossible date", { recordedAtUtc: "2026-13-45T25:61:61Z" }],
    ["an instant that is a number", { recordedAtUtc: 1796367093000 }],
    ["an extra member", { balanceDueAmount: "0" }],
  ])("rejects %s", (_, patch) => {
    expect(parseCashReceipt({ ...RECEIPT, ...patch }, R, "500000")).toBeNull();
  });

  it("rejects a missing member and a body that is not an object", () => {
    const missing: Partial<typeof RECEIPT> = { ...RECEIPT };
    delete missing.recordedAtUtc;
    expect(parseCashReceipt(missing, R, "500000")).toBeNull();
    for (const body of [null, undefined, "x", 3, [], [RECEIPT]]) expect(parseCashReceipt(body, R, "500000")).toBeNull();
  });

  it.each([[202], [203], [206], [226]])("a %s with a perfectly valid receipt is not 'recorded' either: only 200 and 201 are", async (status) => {
    vi.stubGlobal("fetch", respond(status, RECEIPT));
    expect(toCashOutcome(await postCashPayment("p1", R, "500000", KEY))).toEqual({ kind: "unknown" });
    vi.stubGlobal("fetch", respond(204));
    expect(toCashOutcome(await postCashPayment("p1", R, "500000", KEY))).toEqual({ kind: "unknown" });
  });

  it("a 2xx with such a body is not 'recorded': it is an unknown result", async () => {
    vi.stubGlobal("fetch", respond(201, { ...RECEIPT, amount: "1" }));
    expect(toCashOutcome(await postCashPayment("p1", R, "500000", KEY))).toEqual({ kind: "unknown" });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("not json", { status: 200 })));
    expect(toCashOutcome(await postCashPayment("p1", R, "500000", KEY))).toEqual({ kind: "unknown" });
  });
});

describe("what each answer means", () => {
  const outcome = async (spy: ReturnType<typeof vi.fn>) => {
    vi.stubGlobal("fetch", spy);
    return toCashOutcome(await postCashPayment("p1", R, "500000", KEY));
  };

  it("a valid receipt is recorded; no answer, a 5xx and an abort say nothing about the ledger", async () => {
    expect(await outcome(respond(201, RECEIPT))).toEqual({ kind: "recorded", receipt: RECEIPT });
    expect(await outcome(vi.fn().mockRejectedValue(new TypeError("Failed to fetch")))).toEqual({ kind: "unknown" });
    expect(await outcome(vi.fn().mockRejectedValue(new DOMException("aborted", "AbortError")))).toEqual({ kind: "unknown" });
    for (const status of [500, 502, 503, 504]) expect(await outcome(respond(status))).toEqual({ kind: "unknown" });
  });

  it.each([
    [400, { kind: "refused", status: 400 }],
    [404, { kind: "refused", status: 404 }],
    [409, { kind: "refused", status: 409 }],
    [401, { kind: "unauthenticated" }],
    [403, { kind: "denied" }],
    [415, { kind: "rejected", status: 415 }],
    [429, { kind: "rejected", status: 429 }],
  ])("a %s is its own kind, and its text is never carried", async (status, expected) => {
    expect(await outcome(respond(status, { title: "x", detail: "SECRET detail of the server" }))).toEqual(expected);
  });

  const KINDS: CashOutcome[] = [
    { kind: "recorded", receipt: RECEIPT as never },
    { kind: "unknown" },
    { kind: "unauthenticated" },
    { kind: "denied" },
    { kind: "refused", status: 409 },
    { kind: "rejected", status: 429 },
    { kind: "not-sent" },
  ];

  it("a valid receipt ends the attempt in both modes; an unknown result in neither", () => {
    expect(endsAttempt(KINDS[0], "first")).toBe(true);
    expect(endsAttempt(KINDS[0], "reconcile")).toBe(true);
    expect(endsAttempt(KINDS[1], "first")).toBe(false);
    expect(endsAttempt(KINDS[1], "reconcile")).toBe(false);
  });

  it("every definite refusal ends a FIRST send, and none ends a reconcile (it proves nothing about the earlier send)", () => {
    for (const refusal of KINDS.slice(2)) {
      expect(endsAttempt(refusal, "first"), refusal.kind).toBe(true);
      expect(endsAttempt(refusal, "reconcile"), refusal.kind).toBe(false);
    }
  });
});

describe("the amount and the key", () => {
  it.each(["1", "500000", "9007199254740993", "9223372036854775807"])("accepts %s", (value) => expect(isCashAmount(value)).toBe(true));
  it.each(["", "0", "-5", "+5", "05", "1.5", "1,5", " 5", "5 ", "1e3", "９", "9223372036854775808", "99999999999999999999"])("rejects %j", (value) => expect(isCashAmount(value)).toBe(false));
  it.each([5, 0, null, undefined, {}])("rejects a non-string %j", (value) => expect(isCashAmount(value)).toBe(false));

  it("a new key is a canonical lower-case version 4 UUID, with or without randomUUID", () => {
    expect(newIdempotencyKey()).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    vi.stubGlobal("crypto", { getRandomValues: (a: Uint8Array) => a.fill(0xff) });
    const fallback = newIdempotencyKey();
    expect(fallback).toBe("ffffffff-ffff-4fff-bfff-ffffffffffff");
    expect(isCanonicalUuid(fallback)).toBe(true);
    expect(isCanonicalUuid("00000000-0000-0000-0000-000000000000")).toBe(false);
  });
});
