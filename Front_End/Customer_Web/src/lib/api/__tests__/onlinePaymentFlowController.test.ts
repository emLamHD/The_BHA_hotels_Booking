import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BookingHoldFlowAction, BookingHoldFlowState, bookingHoldFlowReducer, initialBookingHoldFlowState } from "../bookingHoldFlow";
import { createBookingHoldFlowController } from "../bookingHoldFlowController";
import { ONLINE_MARKER_TTL_MS, createOnlinePaymentMarker, isOnlinePaymentOffered } from "../onlinePayment";
import { resetApiBaseUrlCacheForTests } from "../env";
import { ApiHttpError, ApiNetworkError } from "../errors";
import { TEST_QUOTE } from "../quoteTestkit";
import type { CustomerSessionState } from "@/lib/customerSession";
import type { SelectedOfferSnapshot } from "../bookingHoldAttempt";

const post = vi.fn();
const get = vi.fn();
vi.mock("../csrf", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../csrf")>()),
  submitCsrfProtectedRequest: (...args: unknown[]) => post(...args),
}));
vi.mock("../httpClient", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../httpClient")>()),
  apiGet: (...args: unknown[]) => get(...args),
}));

const PROPERTY = "10000000-0000-0000-0000-000000000001";
const ATTEMPT_ID = "cccccccc-0000-4000-8000-000000000001";
const OFFER: SelectedOfferSnapshot = {
  propertyId: PROPERTY, roomTypeId: "30000000-0000-0000-0000-000000000001", ratePlanId: "60000000-0000-0000-0000-000000000001",
  checkIn: "2026-08-01", checkOut: "2026-08-03", adults: 2, children: 0, rooms: 1, quote: TEST_QUOTE,
};
const AMOUNT = String(TEST_QUOTE.totalAmount);
const CONTACT = { fullName: " Jane Doe ", email: "jane@example.com", phone: "+15551234567" };
const ANON: CustomerSessionState = { status: "anonymous", customer: null };
const AUTH: CustomerSessionState = { status: "authenticated", customer: { customerAccountId: "aaaaaaaa-0000-0000-0000-000000000001", email: "acc@example.com" } };
const READ = { attemptId: ATTEMPT_ID, status: "AwaitingPayment", currencyCode: "VND", totalAmount: AMOUNT, payableAmount: AMOUNT, expiresAtUtc: "2026-08-01T00:15:00+00:00", serverTimeUtc: "2026-08-01T00:00:00+00:00", checkoutUrl: "https://pay.example/x" };
const created = { status: 201, data: { ...READ } };
const problem = (status: number, code?: string) => new ApiHttpError(status, { title: "t", status, code });

function memoryStorage() {
  const stored = new Map<string, string>();
  return { stored, getItem: (k: string) => stored.get(k) ?? null, setItem: (k: string, v: string) => void stored.set(k, v), removeItem: (k: string) => void stored.delete(k) };
}

function rig(session: CustomerSessionState = ANON, storage: Parameters<typeof createOnlinePaymentMarker>[0] = memoryStorage()) {
  let state: BookingHoldFlowState = initialBookingHoldFlowState;
  let current = session;
  const marker = createOnlinePaymentMarker(storage, undefined, () => ticks);
  const controller = createBookingHoldFlowController({
    getState: () => state,
    dispatch: (action: BookingHoldFlowAction) => { state = bookingHoldFlowReducer(state, action); },
    getSession: () => current,
    requestSessionRefresh: () => undefined,
    onlineMarker: marker,
  });
  const open = () => { controller.selectOffer(OFFER, "label", { channel: "online" }); controller.updateContact(CONTACT); };
  return { controller, marker, open, get state() { return state; }, setSession: (s: CustomerSessionState) => { current = s; } };
}
const settled = async (r: { state: BookingHoldFlowState }) => vi.waitFor(() => expect(r.state.phase).not.toBe("submitting"));
const sent = (call: number) => ({ path: post.mock.calls[call][0], body: post.mock.calls[call][2], headers: post.mock.calls[call][3].headers as Record<string, string> });

/** The device's wall clock (only `Date` is faked here) and, apart from it, its monotonic clock. */
const NOW = Date.parse("2026-08-01T00:00:00Z");
/** The time `READ` leaves: what the server says, whatever the device clock shows. */
const LEFT = 15 * 60_000;
let ticks = 0;
const record = (storage: ReturnType<typeof memoryStorage>) => JSON.parse(Array.from(storage.stored.values())[0] ?? "null");

beforeEach(() => { ticks = 0; post.mockReset(); get.mockReset(); vi.useFakeTimers({ now: NOW, toFake: ["Date"] }); });
afterEach(() => { vi.useRealTimers(); });

describe("online Full start", () => {
  it("writes the marker first, sends the Full amounts once, reads back by cookie and then scrubs", async () => {
    const r = rig();
    post.mockImplementation(() => { expect(r.marker.isActive()).toBe(true); return Promise.resolve(created); });
    get.mockResolvedValue(READ);
    r.open();
    r.controller.submitOnline();
    r.controller.submitOnline();
    await settled(r);

    expect(post).toHaveBeenCalledTimes(1);
    expect(sent(0).path).toBe("/api/v1/payment-attempts");
    expect(sent(0).body).toMatchObject({ option: "Full", expectedTotalAmount: AMOUNT, expectedPayableAmount: AMOUNT, fullName: "Jane Doe" });
    expect(Object.isFrozen(sent(0).body)).toBe(true);
    expect(sent(0).headers["Idempotency-Key"]).toMatch(/^[0-9a-f-]{36}$/);
    expect(sent(0).headers["X-Payment-Attempt-Token"]).toMatch(/^[A-Za-z0-9_-]{43}$/);
    expect(get.mock.calls[0][0]).toBe(`/api/v1/payment-attempts/${ATTEMPT_ID}`);
    expect(Object.keys(get.mock.calls[0][1])).toEqual(["signal"]);
    expect(r.state.online.ready).toEqual({ attemptId: ATTEMPT_ID, totalAmount: AMOUNT, expiresAtUtc: READ.expiresAtUtc });
    expect(r.state.online.attempt).toBeNull();
    expect(r.state.contact.email).toBe("");
    expect(JSON.stringify(r.state)).not.toContain("pay.example");
    expect(r.marker.isActive()).toBe(true);
  });

  it("a lost answer keeps the tuple and marker; the explicit retry resends exactly the same key, token and body", async () => {
    const r = rig();
    post.mockRejectedValueOnce(new ApiNetworkError()).mockResolvedValueOnce({ ...created, status: 200 });
    get.mockResolvedValue(READ);
    r.open();
    r.controller.submitOnline();
    await settled(r);
    expect(r.state.phase).toBe("uncertain");
    expect(r.marker.isActive()).toBe(true);
    // Panel changes cannot replace the tuple or start a second one.
    r.controller.selectOffer(OFFER, "other", { channel: "online" });
    r.controller.submitOnline();
    expect(r.controller.tryBeginAvailabilitySearch()).toBe(false);
    expect(post).toHaveBeenCalledTimes(1);

    r.controller.retryOnlineExact();
    r.controller.retryOnlineExact();
    await settled(r);
    expect(post).toHaveBeenCalledTimes(2);
    expect(sent(1).body).toBe(sent(0).body);
    expect(sent(1).headers).toEqual(sent(0).headers);
    expect(r.state.online.ready?.attemptId).toBe(ATTEMPT_ID);
    expect(r.marker.isActive()).toBe(true);
  });

  it.each<[string, () => unknown]>([
    ["404", () => Promise.reject(problem(404, "payment.attempt-not-found"))],
    ["another id", () => Promise.resolve({ ...READ, attemptId: "cccccccc-0000-4000-8000-000000000002" })],
    ["another status", () => Promise.resolve({ ...READ, status: "Expired" })],
    ["another amount", () => Promise.resolve({ ...READ, payableAmount: "1" })],
    ["no checkout link", () => Promise.resolve({ ...READ, checkoutUrl: null })],
    ["no deadline", () => Promise.resolve({ ...READ, expiresAtUtc: undefined })],
    ["a deadline that is not a time", () => Promise.resolve({ ...READ, expiresAtUtc: "soon" })],
    ["no server time", () => Promise.resolve({ ...READ, serverTimeUtc: undefined })],
    ["a server time that is not a time", () => Promise.resolve({ ...READ, serverTimeUtc: "soon" })],
    ["a server time without an offset", () => Promise.resolve({ ...READ, serverTimeUtc: "2026-08-01T00:00:00" })],
    ["a deadline without an offset", () => Promise.resolve({ ...READ, expiresAtUtc: "2026-08-01T00:15:00" })],
    ["an impossible deadline", () => Promise.resolve({ ...READ, expiresAtUtc: "2026-13-01T00:15:00Z" })],
    ["no body", () => Promise.resolve(undefined)],
  ])("a created attempt whose cookie read answers %s is never ready", async (_name, read) => {
    const r = rig();
    post.mockResolvedValue(created);
    get.mockImplementation(read);
    r.open();
    r.controller.submitOnline();
    await settled(r);
    expect(r.state.phase).toBe("uncertain");
    expect(r.state.online.ready).toBeNull();
    expect(r.marker.isActive()).toBe(true);
    ticks = LEFT; // still the unresolved bound, not the attempt's
    expect(r.marker.isActive()).toBe(true);
  });

  it.each<[number, string | undefined, "ended" | "kept", "ended" | "kept", boolean]>([
    // status, code, first send, after an unanswered send, marker left active when ended
    [409, "payment.price-changed", "ended", "ended", false],
    [409, "payment.rooms-unavailable", "ended", "ended", false],
    [429, "payment.quota-exceeded", "ended", "ended", false],
    [503, "booking.closed", "ended", "ended", false],
    [429, "payment.rate-limited", "ended", "kept", false],
    [400, "auth.csrf-invalid", "ended", "kept", false],
    [503, "payment.provider-unavailable", "ended", "kept", false],
    [503, "payment.session-unavailable", "kept", "kept", false],
    [409, "payment.attempt-expired", "ended", "ended", true],
    [500, undefined, "kept", "kept", false],
    [408, undefined, "kept", "kept", false],
  ])("%i %s: first send %s, after unknown %s", async (status, code, first, later, markerStays) => {
    for (const [unknownFirst, expected] of [[false, first], [true, later]] as const) {
      post.mockReset();
      if (unknownFirst) post.mockRejectedValueOnce(new ApiNetworkError());
      post.mockRejectedValue(problem(status, code));
      const r = rig();
      r.open();
      r.controller.submitOnline();
      await settled(r);
      if (unknownFirst) { r.controller.retryOnlineExact(); await settled(r); }
      expect(r.state.phase).toBe(expected === "ended" ? "known-error" : "uncertain");
      expect(r.state.online.attempt === null).toBe(expected === "ended");
      expect(r.marker.isActive()).toBe(expected === "kept" || markerStays);
    }
  });

  it("a refused price sends nothing more until the offer is chosen again", async () => {
    const r = rig();
    post.mockRejectedValue(problem(409, "payment.price-changed"));
    r.open();
    r.controller.submitOnline();
    await settled(r);
    expect(r.state.errorMessage).toBe("customer.online.priceChanged");
    r.controller.submitOnline();
    expect(post).toHaveBeenCalledTimes(1);
    r.open();
    expect(r.state.online.priceChanged).toBe(false);
  });

  it("sends nothing while a reloaded tab still has an active marker", () => {
    const storage = memoryStorage();
    createOnlinePaymentMarker(storage).set();
    const r = rig(ANON, storage);
    expect(post).not.toHaveBeenCalled();
    r.open();
    r.controller.submitOnline();
    r.controller.retryOnlineExact();
    expect(post).not.toHaveBeenCalled();
    expect(r.state.errorMessage).toBe("customer.online.pending");
  });

  it.each([
    ["missing", null],
    ["throwing", { getItem: () => null, setItem: () => { throw new Error("quota"); }, removeItem: () => undefined }],
    ["not retaining", { getItem: () => null, setItem: () => undefined, removeItem: () => undefined }],
  ])("sends nothing when tab storage is %s", (_name, storage) => {
    const r = rig(ANON, storage);
    r.open();
    r.controller.submitOnline();
    expect(post).not.toHaveBeenCalled();
    expect(r.state.errorMessage).toBe("customer.online.storageUnavailable");
  });

  it.each<CustomerSessionState>([AUTH, { status: "unknown", customer: null }, { status: "loading", customer: null }])("sends nothing for a %o session", (session) => {
    const r = rig(session);
    r.open();
    r.controller.submitOnline();
    expect(post).not.toHaveBeenCalled();
    expect(r.marker.isActive()).toBe(false);
  });
});

describe("a verified attempt that is still awaiting payment", () => {
  const UNRESOLVED = { version: 1, startedAt: NOW, expiresAt: NOW + ONLINE_MARKER_TTL_MS };
  const VERIFIED = { ...UNRESOLVED, kind: "verified-active" };

  /** Sends once and reads it back; `read` overrides the cookie read. */
  async function start(storage: Parameters<typeof createOnlinePaymentMarker>[0] = memoryStorage(), read: Record<string, unknown> = {}) {
    const r = rig(ANON, storage);
    post.mockResolvedValue(created);
    get.mockResolvedValue({ ...READ, ...read });
    r.open();
    r.controller.submitOnline();
    await settled(r);
    return r;
  }
  /** A new search, the offer chosen again and an explicit submit: how many POSTs there have been afterwards. */
  const tryAgain = (r: ReturnType<typeof rig>) => {
    r.controller.tryBeginAvailabilitySearch();
    r.open();
    r.controller.submitOnline();
    return post.mock.calls.length;
  };

  it("blocks another online start after a new search, a new offer and a same-tab reload", async () => {
    const storage = memoryStorage();
    const r = await start(storage);
    expect(r.state.online.ready).not.toBeNull();
    expect(record(storage)).toEqual(VERIFIED);
    expect(storage.stored.size).toBe(1);

    expect(tryAgain(r)).toBe(1);
    const reloaded = rig(ANON, storage);
    reloaded.open();
    reloaded.controller.submitOnline();

    expect(post).toHaveBeenCalledTimes(1);
    expect(r.state.errorMessage).toBe("customer.online.pending");
    expect(reloaded.state.errorMessage).toBe("customer.online.pending");
  });

  it.each([0, 10 * 60_000, 86_400_000, -86_400_000])("ends on the server's time left with the device clock off by %i ms", async (skew) => {
    vi.setSystemTime(NOW + skew);
    const r = await start();
    expect(r.state.online.ready).not.toBeNull();
    ticks = LEFT - 1;
    expect([r.marker.isActive(), r.marker.hasElapsed()]).toEqual([true, false]);
    expect(tryAgain(r)).toBe(1);
    ticks = LEFT;
    expect([r.marker.isActive(), r.marker.hasElapsed()]).toEqual([false, true]);
    post.mockReturnValue(new Promise(() => undefined));
    expect(tryAgain(r)).toBe(2);
    expect(sent(1).headers["Idempotency-Key"]).not.toBe(sent(0).headers["Idempotency-Key"]);
    expect(sent(1).headers["X-Payment-Attempt-Token"]).not.toBe(sent(0).headers["X-Payment-Attempt-Token"]);
  });

  it("is not released by a device clock that jumps while the page is mounted", async () => {
    const r = await start();
    vi.setSystemTime(NOW + 2 * ONLINE_MARKER_TTL_MS);
    expect([r.marker.isActive(), r.marker.hasElapsed()]).toEqual([true, false]);
    expect(tryAgain(r)).toBe(1);
  });

  it("after a reload knows only the original bound, even past the payment deadline", async () => {
    const storage = memoryStorage();
    await start(storage);
    const reloaded = createOnlinePaymentMarker(storage, undefined, () => 0);
    vi.setSystemTime(NOW + ONLINE_MARKER_TTL_MS - 1);
    expect([reloaded.isActive(), reloaded.hasElapsed()]).toEqual([true, false]);
    vi.setSystemTime(NOW + ONLINE_MARKER_TTL_MS);
    expect(reloaded.isActive()).toBe(false);
  });

  it("never counts past 24h, whatever time the server leaves", async () => {
    const r = await start(undefined, { expiresAtUtc: "2026-09-01T00:00:00+00:00" });
    ticks = ONLINE_MARKER_TTL_MS;
    expect(r.marker.hasElapsed()).toBe(true);
  });

  it.each(["2026-07-31T23:59:59+00:00", "2026-08-01T00:00:00+00:00"])("a read the server holds elapsed (deadline %s) is not ready and drops this operation's marker", async (expiresAtUtc) => {
    const storage = memoryStorage();
    const r = await start(storage, { expiresAtUtc, checkoutUrl: null });
    expect(r.state.online.ready).toBeNull();
    expect(r.state.phase).toBe("known-error");
    expect(r.state.errorMessage).toBe("customer.online.error.expired");
    expect(r.state.online.attempt).toBeNull();
    expect(storage.stored.size).toBe(0);
    expect(r.marker.isActive()).toBe(false);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it("an elapsed read on a late retry never removes a newer operation's marker", async () => {
    const storage = memoryStorage();
    const r = rig(ANON, storage);
    post.mockRejectedValueOnce(new ApiNetworkError()).mockResolvedValueOnce({ ...created, status: 200 });
    get.mockResolvedValue({ ...READ, expiresAtUtc: READ.serverTimeUtc, checkoutUrl: null });
    r.open();
    r.controller.submitOnline();
    await settled(r);
    vi.setSystemTime(NOW + ONLINE_MARKER_TTL_MS);
    createOnlinePaymentMarker(storage).set(); // another document of this tab, after the first bound
    const newer = Array.from(storage.stored);
    r.controller.retryOnlineExact();
    await settled(r);
    expect(r.state.errorMessage).toBe("customer.online.error.expired");
    expect(Array.from(storage.stored)).toEqual(newer);
  });

  it("is not ready when the verified record cannot be stored; the unresolved guard and the exact retry stay", async () => {
    const storage = memoryStorage();
    let writes = 0;
    const r = await start({ ...storage, setItem: (k: string, v: string): void => { if (++writes > 1) throw new Error("quota"); storage.setItem(k, v); } });
    expect(r.state.phase).toBe("uncertain");
    expect(r.state.online.ready).toBeNull();
    expect(r.state.online.retryErrorMessage).toBeNull();
    expect(record(storage)).toEqual(UNRESOLVED);
    expect(tryAgain(r)).toBe(1);
    r.controller.retryOnlineExact();
    await settled(r);
    expect(post).toHaveBeenCalledTimes(2);
    expect(sent(1).body).toBe(sent(0).body);
    expect(sent(1).headers).toEqual(sent(0).headers);
  });

  it.each<[string, (storage: ReturnType<typeof memoryStorage>) => void]>([
    ["the original bound has passed", () => vi.setSystemTime(NOW + ONLINE_MARKER_TTL_MS)],
    ["the marker is gone", (storage) => storage.stored.clear()],
  ])("is not ready when no guard can be kept because %s", async (_name, lose) => {
    const storage = memoryStorage();
    const r = rig(ANON, storage);
    post.mockRejectedValueOnce(new ApiNetworkError()).mockResolvedValueOnce({ ...created, status: 200 });
    get.mockResolvedValue(READ);
    r.open();
    r.controller.submitOnline();
    await settled(r);
    lose(storage);
    const left = Array.from(storage.stored);
    r.controller.retryOnlineExact();
    await settled(r);
    expect(r.state.phase).toBe("uncertain");
    expect(r.state.online.ready).toBeNull();
    expect(r.state.online.attempt).not.toBeNull();
    expect(Array.from(storage.stored)).toEqual(left);
  });
});

describe("pending marker", () => {
  it("stores only a version and two timestamps and lapses 24h after the local start", () => {
    let now = 1_000;
    const storage = memoryStorage();
    const marker = createOnlinePaymentMarker(storage, () => now);
    expect(marker.set()).toBe(1_000);
    expect(JSON.parse(Array.from(storage.stored.values())[0])).toEqual({ version: 1, startedAt: 1_000, expiresAt: 1_000 + ONLINE_MARKER_TTL_MS });
    now = 999 + ONLINE_MARKER_TTL_MS;
    expect(marker.isActive()).toBe(true);
    now = 1_000 + ONLINE_MARKER_TTL_MS;
    expect(marker.isActive()).toBe(false);
  });
});

describe("pending marker expiry while mounted", () => {
  beforeEach(() => { vi.useRealTimers(); vi.useFakeTimers({ now: 1_000 }); });

  /** What `useSyncExternalStore` does: re-read the snapshot each time the store says so. */
  const mount = (marker: ReturnType<typeof createOnlinePaymentMarker>) => {
    const seen: boolean[] = [];
    return { seen, unmount: marker.subscribe(() => seen.push(marker.isActive())) };
  };

  it("tells a mounted subscriber at the deadline, without a reload, a storage write or a send", () => {
    const storage = memoryStorage();
    createOnlinePaymentMarker(storage).set(); // left by the document before this one
    const r = rig(ANON, storage);
    const view = mount(r.marker);
    const written = Array.from(storage.stored);
    r.open();

    vi.advanceTimersByTime(ONLINE_MARKER_TTL_MS - 1);
    expect(view.seen).toEqual([]);
    vi.advanceTimersByTime(1);
    expect(view.seen).toEqual([false]);
    expect(Array.from(storage.stored)).toEqual(written);
    expect(post).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);

    post.mockReturnValue(new Promise(() => undefined));
    r.controller.submitOnline(); // only now, and only because the guest asked
    expect(post).toHaveBeenCalledTimes(1);
  });

  it("an older marker's timer never expires a replacement, and clear or the last unmount cancels it", () => {
    const marker = createOnlinePaymentMarker(memoryStorage());
    marker.set();
    const view = mount(marker);
    vi.advanceTimersByTime(ONLINE_MARKER_TTL_MS - 1_000);
    marker.set();
    vi.advanceTimersByTime(1_000); // the first deadline
    expect(view.seen).toEqual([true]);
    expect(marker.isActive()).toBe(true);
    vi.advanceTimersByTime(ONLINE_MARKER_TTL_MS - 1_000);
    expect(view.seen).toEqual([true, false]);

    marker.set();
    marker.clear();
    expect(vi.getTimerCount()).toBe(0);
    marker.set();
    const second = mount(marker);
    view.unmount();
    expect(vi.getTimerCount()).toBe(1);
    second.unmount();
    expect(vi.getTimerCount()).toBe(0);
  });

  /** Both clocks of a mounted page move on together. */
  const pass = (ms: number) => { ticks += ms; vi.advanceTimersByTime(ms); };

  it("counts the verified time on its own timer, listened to or not, then drops the record and tells the page", () => {
    const storage = memoryStorage();
    const marker = createOnlinePaymentMarker(storage, undefined, () => ticks);
    const view = mount(marker); // nothing stored yet
    expect(marker.verify(marker.set()!, 90_000)).toBe(true);
    pass(89_999);
    expect(storage.stored.size).toBe(1);
    pass(1);
    expect(storage.stored.size).toBe(0);
    expect(view.seen).toEqual([true, true, false]);
    expect(marker.hasElapsed()).toBe(true);
    expect(vi.getTimerCount()).toBe(0);

    view.unmount();
    expect(marker.verify(marker.set()!, 30_000)).toBe(true);
    pass(30_000);
    expect(storage.stored.size).toBe(0);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("an earlier operation's countdown or release never touches a newer marker", () => {
    const storage = memoryStorage();
    const marker = createOnlinePaymentMarker(storage, undefined, () => ticks);
    const first = marker.set()!;
    marker.verify(first, 30_000);
    pass(1);
    const second = marker.set()!;
    const newer = Array.from(storage.stored);
    marker.release(first);
    expect(marker.verify(first, 30_000)).toBe(false);
    pass(60_000);
    expect(Array.from(storage.stored)).toEqual(newer);
    expect([marker.isActive(), marker.hasElapsed()]).toEqual([true, false]);
    marker.release(second);
    expect(storage.stored.size).toBe(0);
  });

  it("notices a deadline that passed while timers were stalled", () => {
    const marker = createOnlinePaymentMarker(memoryStorage());
    marker.set();
    const view = mount(marker);
    vi.setSystemTime(Date.now() + ONLINE_MARKER_TTL_MS); // the clock moves, no timer has run
    vi.advanceTimersByTime(60_000);
    expect(view.seen).toEqual([false]);
  });

  it("expiry leaves an unresolved attempt and its explicit exact retry as they were", async () => {
    const r = rig();
    post.mockRejectedValue(new ApiNetworkError());
    mount(r.marker);
    r.open();
    r.controller.submitOnline();
    await vi.advanceTimersByTimeAsync(ONLINE_MARKER_TTL_MS);
    expect(r.marker.isActive()).toBe(false);
    expect(r.state.phase).toBe("uncertain");
    r.controller.submitOnline();
    r.open();
    r.controller.submitOnline();
    expect(post).toHaveBeenCalledTimes(1);

    r.controller.retryOnlineExact();
    await vi.advanceTimersByTimeAsync(0);
    expect(post).toHaveBeenCalledTimes(2);
    expect(sent(1).body).toBe(sent(0).body);
    expect(sent(1).headers).toEqual(sent(0).headers);
  });
});

describe("opt-in", () => {
  afterEach(() => { vi.unstubAllEnvs(); vi.unstubAllGlobals(); resetApiBaseUrlCacheForTests(); });

  it("is off by default and needs the list, the same-origin proxy, a guest and a whole VND price", () => {
    vi.stubEnv("BHA_API_PROXY_ENABLED", "true");
    vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://shop.example");
    vi.stubGlobal("window", { location: { origin: "https://shop.example" } });
    resetApiBaseUrlCacheForTests();
    const offered = (over: { raw?: string; session?: CustomerSessionState; quote?: typeof TEST_QUOTE } = {}) =>
      isOnlinePaymentOffered(PROPERTY, over.quote ?? TEST_QUOTE, over.session ?? ANON, "raw" in over ? over.raw : PROPERTY);

    expect(offered()).toBe(true);
    expect(offered({ raw: undefined })).toBe(false);
    expect(offered({ raw: `${PROPERTY},nope` })).toBe(false);
    expect(offered({ session: AUTH })).toBe(false);
    expect(offered({ quote: { ...TEST_QUOTE, currencyCode: "USD" } })).toBe(false);
    expect(offered({ quote: { ...TEST_QUOTE, totalAmount: 100.5 } })).toBe(false);
    vi.stubGlobal("window", { location: { origin: "https://other.example" } });
    expect(offered()).toBe(false);
    vi.stubGlobal("window", { location: { origin: "https://shop.example" } });
    vi.stubEnv("BHA_API_PROXY_ENABLED", "false");
    expect(offered()).toBe(false);
  });
});
