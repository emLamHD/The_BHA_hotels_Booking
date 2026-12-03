import { describe, expect, it, vi } from "vitest";
import { ApiHttpError, ApiNetworkError } from "@/lib/api/errors";
import { CsrfTokenUnavailableError, RequestSupersededError } from "@/lib/api/csrf";
import { ManagementContractError, type AfterHoursRequestState, type ArrivalInput, type ManagedReservation } from "@/lib/api/reservationManagementService";
import { MANAGE, afterHoursBusy, afterHoursOffered, cancelOffered, createReservationManagementController, type ManageContext, type ReservationManagementController } from "./reservationManagement";

// BHA-CHECKOUT-001-PR12H: the guest's after-hours request in the controller: one GET per ready view, one POST per accepted send, then reads; never a second POST of its own.
const ID = "7b1f6c52-0a43-4d2e-9c1f-3d8a5e6b7c90";
const GUEST: ManageContext = { reservationId: ID, identityKey: "guest" };
const OWNER: ManageContext = { reservationId: ID, identityKey: "customer:a" };
const OTHER_ID = "11111111-2222-4333-8444-555555555555";
const ELSEWHERE: ManageContext = { reservationId: OTHER_ID, identityKey: "guest" };
const RES: ManagedReservation = {
  reservationId: ID, confirmationNumber: "BHA-1", status: "Confirmed", propertyId: "p", checkIn: "2026-12-01", checkOut: "2026-12-03", adults: 2, children: 0, rooms: 1,
  currencyCode: "VND", totalAmount: 3000000, confirmedAtUtc: "u", paymentMethod: "PayAtProperty", ledgerState: "Recorded", collectedAmount: 0, balanceDueAmount: 3000000,
  propertyTimeZoneId: "Asia/Ho_Chi_Minh", estimatedArrival: null, canSelfCancel: true,
};
const REQ_A = "0a5e6c52-1b43-4d2e-8c1f-3d8a5e6b7c91";
const REQ_B = "0b5e6c52-1b43-4d2e-8c1f-3d8a5e6b7c92";
const request = (over: Record<string, unknown> = {}) => ({
  requestId: REQ_A, status: "Pending" as const, arrivalDate: "2026-12-01", arrivalTime: "23:30", timeZoneId: "Asia/Ho_Chi_Minh", submittedAtUtc: "2026-11-30T10:00:00.000000+00:00", decidedAtUtc: null, approvedNoShowDeadlineUtc: null, ...over,
});
const none = (hint = true): AfterHoursRequestState => ({ reservationId: ID, canStartAfterHoursRequest: hint, request: null });
const pending = (over: Record<string, unknown> = {}): AfterHoursRequestState => ({ reservationId: ID, canStartAfterHoursRequest: false, request: request(over) });
const INPUT: ArrivalInput = { arrivalDate: "2026-12-01", arrivalTime: "23:30" };
const problem = (status: number, code?: string) => new ApiHttpError(status, { title: "t", status, code });
const deferred = <T,>() => { let resolve!: (v: T) => void; let reject!: (e: unknown) => void; const promise = new Promise<T>((a, b) => { resolve = a; reject = b; }); return { promise, resolve, reject }; };
const tick = () => new Promise((r) => setTimeout(r, 0));

async function rig(first: () => Promise<AfterHoursRequestState> = async () => none(), booking: ManagedReservation = RES) {
  let nextAH = first;
  let nextBooking: () => Promise<ManagedReservation> = async () => booking;
  const read = vi.fn<[string, AbortSignal], Promise<ManagedReservation>>().mockImplementation(async (id) => ({ ...(await nextBooking()), reservationId: id }));
  const readAfterHours = vi.fn<[string, AbortSignal], Promise<AfterHoursRequestState>>().mockImplementation(async (id) => ({ ...(await nextAH()), reservationId: id }));
  const requestAfterHours = vi.fn<[string, ArrivalInput, () => boolean], Promise<void>>().mockResolvedValue(undefined);
  const update = vi.fn<[string, ArrivalInput, () => boolean], Promise<ManagedReservation>>().mockImplementation(async () => ({ ...RES, estimatedArrival: { arrivalDate: "2026-12-01", arrivalTime: "20:00", timeZoneId: "z", updatedAtUtc: "u" } }));
  const cancel = vi.fn<[string, () => boolean], Promise<void>>().mockResolvedValue(undefined);
  const verifySession = vi.fn<[], Promise<string | null>>().mockResolvedValue("guest");
  const controller: ReservationManagementController = createReservationManagementController({
    exchange: vi.fn(), whenExchangeSettled: async () => {}, read, update, cancel, readAfterHours, requestAfterHours, requestSessionRefresh: vi.fn(), verifySession,
  });
  controller.bind(GUEST);
  await vi.waitFor(() => expect(["ready", "error", "unavailable"]).toContain(controller.getState().afterHours.read.status));
  const state = () => controller.getState();
  return {
    controller, read, readAfterHours, requestAfterHours, update, cancel, verifySession, state,
    serve: (fn: () => Promise<AfterHoursRequestState>) => { nextAH = fn; },
    serveBooking: (fn: () => Promise<ManagedReservation>) => { nextBooking = fn; },
    offered: () => { const s = state(); return afterHoursOffered(s.reservation, s.save, s.cancel, s.afterHours); },
    data: () => { const r = state().afterHours.read; return r.status === "ready" ? r.data : null; },
  };
}

describe("the read (PR12H phase A)", () => {
  it("a ready view asks for the state once, after /manage, and shows none, Pending, Approved and Declined exactly as the server states them", async () => {
    const cases: AfterHoursRequestState[] = [
      none(true),
      none(false),
      pending(),
      { reservationId: ID, canStartAfterHoursRequest: true, request: request({ status: "Approved", decidedAtUtc: "2026-11-30T12:00:00.000000+00:00", approvedNoShowDeadlineUtc: "2026-12-01T16:30:00.000000+00:00" }) },
      { reservationId: ID, canStartAfterHoursRequest: true, request: request({ status: "Declined", decidedAtUtc: "2026-11-30T12:00:00.000000+00:00" }) },
    ];
    for (const answer of cases) {
      const t = await rig(async () => answer);
      expect(t.state().phase).toBe("ready");
      expect(t.readAfterHours).toHaveBeenCalledTimes(1);
      expect(t.readAfterHours).toHaveBeenCalledWith(ID, expect.any(AbortSignal));
      expect(t.data()).toEqual(answer);
      expect(t.state().afterHours.submit).toEqual({ status: "idle" });
      await tick();
      expect(t.readAfterHours).toHaveBeenCalledTimes(1); // no polling, no second read of its own
      expect(t.requestAfterHours).not.toHaveBeenCalled();
    }
  });

  it("a Pending request whose proposed time has long passed is still Pending, and it blocks a new one", async () => {
    const t = await rig(async () => pending({ arrivalDate: "2020-01-01" }));
    expect(t.data()?.request).toMatchObject({ status: "Pending", arrivalDate: "2020-01-01" });
    expect(t.offered()).toBe(false);
  });

  it("without the read wired nothing is asked and no section exists", async () => {
    const read = vi.fn().mockResolvedValue(RES);
    const controller = createReservationManagementController({ exchange: vi.fn(), whenExchangeSettled: async () => {}, read, update: vi.fn(), requestSessionRefresh: vi.fn(), verifySession: async () => "guest" });
    controller.bind(GUEST);
    await vi.waitFor(() => expect(controller.getState().phase).toBe("ready"));
    controller.submitAfterHours(INPUT);
    controller.checkAfterHours();
    await tick();
    expect(controller.getState().afterHours).toEqual({ read: { status: "idle" }, submit: { status: "idle" } });
  });

  it("404 hides the section and leaves the booking; 401 and 403 drop everything private through the page's own failure", async () => {
    const hidden = await rig(async () => { throw problem(404, "reservation.not-found"); });
    expect(hidden.state().afterHours.read).toEqual({ status: "unavailable" });
    expect(hidden.state().phase).toBe("ready");
    expect(hidden.state().reservation?.confirmationNumber).toBe("BHA-1");
    expect(hidden.offered()).toBe(false);

    for (const status of [401, 403]) {
      const refresh = vi.fn();
      const controller = createReservationManagementController({
        exchange: vi.fn(), whenExchangeSettled: async () => {}, read: async () => RES, update: vi.fn(), readAfterHours: async () => { throw problem(status, status === 401 ? "auth.session-invalid" : undefined); }, requestSessionRefresh: refresh, verifySession: async () => "guest",
      });
      controller.bind(GUEST);
      await vi.waitFor(() => expect(controller.getState().phase).toBe("failed"));
      expect(controller.getState().reservation).toBeNull();
      expect(controller.getState().afterHours).toEqual({ read: { status: "idle" }, submit: { status: "idle" } });
      expect(refresh).toHaveBeenCalledTimes(status === 401 ? 1 : 0); // an invalid customer session asks for a session read, as every other read
    }
  });

  it("a network error, a 5xx, a 429 and an unusable answer are a read error: only 'check again' (a GET) is offered, and it can recover", async () => {
    for (const failure of [new ApiNetworkError(), problem(500), problem(429), new ManagementContractError()]) {
      const t = await rig(async () => { throw failure; });
      expect(t.state().afterHours.read).toEqual({ status: "error" });
      expect(t.state().phase).toBe("ready");
      t.controller.submitAfterHours(INPUT);
      await tick();
      expect(t.requestAfterHours).not.toHaveBeenCalled(); // no state, no form
      t.serve(async () => pending());
      t.controller.checkAfterHours();
      await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
      expect(t.readAfterHours).toHaveBeenCalledTimes(2);
      expect(t.requestAfterHours).not.toHaveBeenCalled();
    }
  });

  it("an answer for another reservation is never shown", async () => {
    const t = await rig();
    t.readAfterHours.mockImplementation(async () => ({ ...none(), reservationId: OTHER_ID }));
    t.controller.checkAfterHours();
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("error"));
    expect(t.data()).toBeNull();
  });

  it("a late answer after the view changed is dropped: the other booking never shows this one's request", async () => {
    const slow = deferred<AfterHoursRequestState>();
    const t = await rig();
    t.readAfterHours.mockImplementationOnce(() => slow.promise); // the first booking's GET is still out...
    t.controller.checkAfterHours();
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("loading"));
    t.serve(async () => none(false)); // ...when the visitor opens another booking, which reads on its own
    t.controller.bind(ELSEWHERE); // another booking: everything private is cleared in this very call
    expect(t.state().afterHours.read.status).toBe("idle");
    await vi.waitFor(() => expect(t.data()).not.toBeNull());
    slow.resolve(pending({ requestId: REQ_B })); // the first view's GET answers late (it was issued for the first booking)
    await tick();
    expect(JSON.stringify(t.state().afterHours)).not.toContain(REQ_B);
    expect(t.state().bound?.reservationId).toBe(OTHER_ID);
  });

  it("another identity of the same booking starts from nothing and reads again", async () => {
    const t = await rig(async () => pending());
    t.controller.bind(OWNER);
    expect(t.state().afterHours.read.status).toBe("idle");
    t.serve(async () => none());
    await vi.waitFor(() => expect(t.data()?.request).toBeNull());
    expect(t.readAfterHours).toHaveBeenCalledTimes(2);
  });
});

describe("when the form is offered (PR12H phase B)", () => {
  it("needs a valid GET of this view with the hint true, a Confirmed booking, and no other write of the view unsettled", async () => {
    const t = await rig();
    const ah = t.state().afterHours;
    const idle = { status: "idle" } as const;
    expect(afterHoursOffered(RES, idle, idle, ah)).toBe(true);
    expect(afterHoursOffered(RES, { status: "saved" }, { status: "error", messageKey: "k" }, ah)).toBe(true);
    expect(afterHoursOffered(null, idle, idle, ah)).toBe(false);
    expect(afterHoursOffered({ ...RES, status: "Cancelled" }, idle, idle, ah)).toBe(false); // history stays, the form does not open
    expect(afterHoursOffered({ ...RES, reservationId: OTHER_ID }, idle, idle, ah)).toBe(false);
    for (const read of [{ status: "idle" }, { status: "loading" }, { status: "unavailable" }, { status: "error" }, { status: "ready", data: none(false) }, { status: "ready", data: { ...none(true), canStartAfterHoursRequest: "true" as unknown as boolean } }] as const) {
      expect(afterHoursOffered(RES, idle, idle, { read, submit: { status: "idle" } }), JSON.stringify(read)).toBe(false);
    }
    for (const submit of [{ status: "sending" }, { status: "verifying" }, { status: "received" }, { status: "unverified" }, { status: "conflict", messageKey: "k", checking: false }] as const) {
      expect(afterHoursOffered(RES, idle, idle, { read: ah.read, submit }), submit.status).toBe(false);
    }
    for (const cancel of [{ status: "sending" }, { status: "verifying" }, { status: "done" }, { status: "unverified" }] as const) expect(afterHoursOffered(RES, idle, cancel, ah), cancel.status).toBe(false);
    for (const save of [{ status: "saving" }, { status: "verifying" }, { status: "unverified" }, { status: "conflict", messageKey: "k", checking: true }] as const) expect(afterHoursOffered(RES, save, idle, ah), save.status).toBe(false);
  });

  it("a send for a view without the hint, a cancelled booking, or the wrong state sends nothing", async () => {
    const off = await rig(async () => none(false));
    off.controller.submitAfterHours(INPUT);
    const cancelled = await rig(async () => none(true), { ...RES, status: "Cancelled", canSelfCancel: false });
    cancelled.controller.submitAfterHours(INPUT);
    const hidden = await rig(async () => { throw problem(404); });
    hidden.controller.submitAfterHours(INPUT);
    const loading = createReservationManagementController({ exchange: vi.fn(), whenExchangeSettled: async () => {}, read: vi.fn(), update: vi.fn(), requestAfterHours: vi.fn(), readAfterHours: vi.fn(), requestSessionRefresh: vi.fn(), verifySession: vi.fn() });
    loading.submitAfterHours(INPUT);
    await tick();
    expect([off, cancelled, hidden].map((r) => r.requestAfterHours.mock.calls.length)).toEqual([0, 0, 0]);
  });

  it("a date outside the check-in day and the next, or a time that is not HH:mm, is refused locally with 0 POSTs, and the visitor can correct it", async () => {
    const t = await rig();
    t.controller.submitAfterHours({ arrivalDate: "2026-12-05", arrivalTime: "23:30" });
    expect(t.state().afterHours.submit).toEqual({ status: "error", messageKey: MANAGE.etaInvalidDate });
    t.controller.submitAfterHours({ arrivalDate: "2026-12-02", arrivalTime: "24:30" });
    expect(t.state().afterHours.submit).toEqual({ status: "error", messageKey: MANAGE.etaInvalidTime });
    expect(t.requestAfterHours).not.toHaveBeenCalled();
    expect(t.offered()).toBe(true);
    t.controller.submitAfterHours({ arrivalDate: "2026-12-02", arrivalTime: "00:30" }); // the next day is valid
    await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe("received"));
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });
});

describe("one send (PR12H phase B)", () => {
  it("a valid 201 is followed by exactly one POST with exactly the payload and a GET that starts after it; what is shown is only what that GET says", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.requestAfterHours.mockReturnValueOnce(post.promise);
    t.serve(async () => pending());
    const readsBefore = t.readAfterHours.mock.calls.length;

    t.controller.submitAfterHours(INPUT);
    expect(t.state().afterHours.submit).toEqual({ status: "sending" });
    expect(t.offered()).toBe(false);
    await tick();
    expect(t.readAfterHours.mock.calls.length).toBe(readsBefore); // no GET until the POST answered
    expect(t.data()?.request).toBeNull(); // nothing is shown from the click itself
    post.resolve();
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "received" }));

    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    expect(t.requestAfterHours).toHaveBeenCalledWith(ID, INPUT, expect.any(Function));
    expect(t.readAfterHours.mock.calls.length).toBe(readsBefore + 1);
    expect(t.data()?.request).toMatchObject({ requestId: REQ_A, status: "Pending" });
    expect(t.offered()).toBe(false);
    t.controller.submitAfterHours(INPUT); // nothing: it was received, and the form is shut for this view
    await tick();
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("two clicks in the same tick send exactly one POST; a retry of the GET, a return to the tab and a stale callback send none", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.requestAfterHours.mockReturnValueOnce(post.promise);
    t.controller.submitAfterHours(INPUT);
    t.controller.submitAfterHours(INPUT);
    t.controller.submitAfterHours({ ...INPUT, arrivalTime: "23:45" });
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    post.resolve();
    await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe("received"));
    t.controller.submitAfterHours(INPUT); // the form is shut once it was received
    t.controller.checkAfterHours();
    t.controller.revalidate(); // a return to the tab reads again; it never sends
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    await tick();
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("a GET that still shows none or fails after a valid answer does not turn it into a failure, and the form stays shut for this view", async () => {
    for (const failing of [false, true]) {
      const t = await rig();
      t.serve(failing ? async () => { throw new ApiNetworkError(); } : async () => none(true));
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "received" }));
      expect(t.state().afterHours.read.status).toBe(failing ? "error" : "ready");
      expect(t.offered()).toBe(false);
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    }
  });

  it("a refusal before anything was written (400, 429, a CSRF token that could not be read) shows its text and reopens the form for the visitor's own next click only", async () => {
    const cases: Array<[unknown, string]> = [
      [problem(400, "validation.arrival-request-not-in-future"), "shared.apiError.validation.arrival-request-not-in-future"],
      [problem(400, "auth.csrf-invalid"), "shared.apiError.auth.csrf-invalid"],
      [problem(400), "shared.apiError.error.unknown"],
      [problem(429), "shared.apiError.auth.rate-limited"],
      [new CsrfTokenUnavailableError(), MANAGE.afterHoursNotSent],
    ];
    for (const [failure, key] of cases) {
      const t = await rig();
      t.requestAfterHours.mockRejectedValueOnce(failure);
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "error", messageKey: key }));
      const reads = t.readAfterHours.mock.calls.length;
      await tick();
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1); // no automatic retry
      expect(t.readAfterHours.mock.calls.length).toBe(reads);
      expect(t.offered()).toBe(true);
      t.controller.submitAfterHours(INPUT); // the visitor's own new action
      await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe("received"));
      expect(t.requestAfterHours).toHaveBeenCalledTimes(2);
    }
  });

  it("a 409 or 404 shuts the form, shows the refusal and reads once; the form returns only if that read allows it, and a 404 stays generic", async () => {
    const exists = await rig();
    exists.requestAfterHours.mockRejectedValueOnce(problem(409, "reservation.arrival-request-exists"));
    exists.serve(async () => pending());
    const reads = exists.readAfterHours.mock.calls.length;
    exists.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(exists.state().afterHours.submit).toEqual({ status: "error", messageKey: "shared.apiError.reservation.arrival-request-exists" }));
    expect(exists.readAfterHours.mock.calls.length).toBe(reads + 1);
    expect(exists.data()?.request?.status).toBe("Pending");
    expect(exists.offered()).toBe(false); // the read says there is one Pending: no form

    const gone = await rig();
    gone.requestAfterHours.mockRejectedValueOnce(problem(404, "reservation.arrival-request-unavailable"));
    gone.serve(async () => { throw problem(404, "reservation.not-found"); });
    gone.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(gone.state().afterHours.read.status).toBe("unavailable"));
    expect(JSON.stringify(gone.state().afterHours)).not.toContain("arrival-request-unavailable"); // never says why the gate refused
    expect(gone.state().phase).toBe("ready");

    const generic = await rig();
    generic.requestAfterHours.mockRejectedValueOnce(problem(404, "reservation.not-found"));
    generic.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(generic.state().afterHours.submit).toEqual({ status: "error", messageKey: MANAGE.afterHoursConflict }));
  });

  it("a 409 whose GET fails keeps the form shut and offers only 'check again' (a GET)", async () => {
    const t = await rig();
    t.requestAfterHours.mockRejectedValueOnce(problem(409, "reservation.arrival-request-not-allowed"));
    t.serve(async () => { throw new ApiNetworkError(); });
    t.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "conflict", messageKey: "shared.apiError.reservation.arrival-request-not-allowed", checking: false }));
    expect(t.offered()).toBe(false);
    t.controller.submitAfterHours(INPUT);
    await tick();
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    t.serve(async () => none(false));
    t.controller.checkAfterHours();
    await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe("error"));
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("401 and 403 on the POST drop everything private through the page's own failure", async () => {
    for (const status of [401, 403]) {
      const t = await rig();
      t.requestAfterHours.mockRejectedValueOnce(problem(status, "reservation.manage-session-invalid"));
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().phase).toBe("failed"));
      expect(t.state().reservation).toBeNull();
      expect(t.state().afterHours.read.status).toBe("idle");
    }
  });
});

describe("an unknown result (PR12H phase B)", () => {
  const unknowns: Array<[string, () => unknown]> = [["a lost answer", () => new ApiNetworkError()], ["a 5xx", () => problem(503)], ["an unusable 2xx", () => new ManagementContractError()]];

  it("is settled by reading only: the POST is never sent again, the form stays shut for the view, and no read credits or blames the click", async () => {
    for (const [name, failure] of unknowns) {
      const t = await rig();
      t.requestAfterHours.mockRejectedValueOnce(failure());
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().afterHours.submit, name).toEqual({ status: "unverified" }));
      expect(t.offered()).toBe(false);
      expect(afterHoursBusy(t.state().afterHours)).toBe(false); // the POST has ended: only a second after-hours send is shut (C1)
      t.serve(async () => none(true)); // the GET shows nothing and the hint open: it proves nothing about the lost POST
      t.controller.checkAfterHours();
      await vi.waitFor(() => expect(t.data()?.canStartAfterHoursRequest).toBe(true));
      expect(t.state().afterHours.submit).toEqual({ status: "unverified" });
      expect(t.offered()).toBe(false);
      t.controller.submitAfterHours(INPUT);
      await tick();
      expect(t.requestAfterHours, name).toHaveBeenCalledTimes(1);
    }
  });

  it("shows the record the server really returns without assigning it to the click", async () => {
    const t = await rig();
    t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError());
    t.serve(async () => pending());
    t.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "unverified" }));
    expect(t.data()?.request).toMatchObject({ requestId: REQ_A, status: "Pending" });
  });

  it("a failed read leaves it unverified too, and 'check again' reads without sending", async () => {
    const t = await rig();
    t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError());
    t.serve(async () => { throw new ApiNetworkError(); });
    t.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "unverified" }));
    expect(t.state().afterHours.read.status).toBe("error");
    t.serve(async () => none(true));
    t.controller.checkAfterHours();
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("survives a return to the tab and a re-read of the same booking and identity: still closed even if the GET says none with the hint open, and 0 extra POSTs", async () => {
    const t = await rig();
    t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError());
    t.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "unverified" }));

    t.serve(async () => none(true));
    t.controller.revalidate(); // the details leave, the session is verified, GET /manage and GET after-hours run again
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(t.data()).toEqual(none(true));
    expect(t.state().afterHours.submit).toEqual({ status: "unverified" });
    expect(t.offered()).toBe(false);
    t.controller.submitAfterHours(INPUT);
    await tick();
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);

    t.controller.bind(OWNER); // another identity of the booking is another view: it has its own state (and its own POST)
    t.controller.bind(GUEST); // back to the first: its unsettled request is still unsettled
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(t.state().afterHours.submit).toEqual({ status: "unverified" });
    expect(t.offered()).toBe(false);
  });

  it("while the POST is out the arrival update and the cancellation wait, in the controller and in the shared UI rule", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.requestAfterHours.mockReturnValueOnce(post.promise);
    t.controller.submitAfterHours(INPUT);
    expect(t.state().afterHours.submit).toEqual({ status: "sending" });
    t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
    t.controller.submitCancel(ID);
    await tick();
    expect(t.update).not.toHaveBeenCalled();
    expect(t.cancel).not.toHaveBeenCalled();
    const s = t.state();
    expect(afterHoursBusy(s.afterHours)).toBe(true);
    expect(cancelOffered(s.reservation, s.save, s.cancel, s.afterHours)).toBe(false);
    expect(cancelOffered(s.reservation, s.save, s.cancel)).toBe(true); // it is the after-hours state that shuts it
    t.controller.revalidate(); // a re-read while the POST is out does not turn "sending" into "settled"
    await tick();
    t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
    expect(t.update).not.toHaveBeenCalled();
    post.resolve();
    // The POST ended after the re-read moved the view's epoch: the marker must not stay on "sending" with nothing out.
    await vi.waitFor(() => expect(afterHoursBusy(t.state().afterHours)).toBe(false));
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("a POST that is lost after a re-read moved the view's epoch ends as unverified, not stuck on sending, and the others work (C1)", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.requestAfterHours.mockReturnValueOnce(post.promise);
    t.controller.submitAfterHours(INPUT);
    t.controller.revalidate(); // same booking and identity: the epoch moves on while the POST is out
    await tick();
    expect(t.state().afterHours.submit).toEqual({ status: "sending" });
    post.reject(new ApiNetworkError());
    await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "unverified" }));
    expect(afterHoursBusy(t.state().afterHours)).toBe(false);
    t.controller.submitAfterHours(INPUT);
    t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
    await vi.waitFor(() => expect(t.state().save.status).toBe("saved"));
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.cancel).toHaveBeenCalledTimes(1));
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    expect(t.update).toHaveBeenCalledTimes(1);
  });

  // C2: only the client's own POST turn is shared. A follow-up GET that has not answered (after an unknown result, after a 409, or after a valid 201/200) holds nothing but the after-hours form itself.
  const ETA = { arrivalDate: "2026-12-01", arrivalTime: "20:00" };
  for (const [name, arrange, wanted] of [
    ["an unknown result", (t: Awaited<ReturnType<typeof rig>>) => t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError()), "verifying"],
    ["a 409 refusal", (t: Awaited<ReturnType<typeof rig>>) => t.requestAfterHours.mockRejectedValueOnce(problem(409, "reservation.arrival-request-exists")), "conflict"],
    ["a valid 201/200", (_t: Awaited<ReturnType<typeof rig>>) => undefined, "verifying"],
  ] as const) {
    it(`a GET that has not answered after ${name} holds neither the arrival update nor the cancellation; one POST in total; the late GET opens no form for a cancelled booking`, async () => {
      const t = await rig();
      const held = deferred<AfterHoursRequestState>();
      arrange(t);
      t.serve(() => held.promise);
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe(wanted));
      expect(afterHoursBusy(t.state().afterHours)).toBe(false);
      expect(t.offered()).toBe(false);

      t.controller.submitArrival(ETA);
      await vi.waitFor(() => expect(t.state().save.status).toBe("saved"));
      expect(t.update).toHaveBeenCalledTimes(1);
      const s = t.state();
      expect(cancelOffered(s.reservation, s.save, s.cancel, s.afterHours)).toBe(true);
      t.serveBooking(async () => ({ ...RES, status: "Cancelled", canSelfCancel: false }));
      t.controller.submitCancel(ID);
      await vi.waitFor(() => expect(t.state().cancel.status).toBe("done"));
      expect(t.cancel).toHaveBeenCalledTimes(1);
      t.controller.submitAfterHours(INPUT);
      await tick();
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1);

      held.resolve(none(true)); // the late GET says "a form may be offered": the booking is cancelled, so none opens
      await tick();
      await tick();
      expect(t.offered()).toBe(false);
      t.controller.submitAfterHours(INPUT);
      await tick();
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
      expect(t.state().reservation?.status).toBe("Cancelled");
    });
  }

  it("a GET that answers after the view changed shows nothing of the old view, and the old POST is not sent again (C2)", async () => {
    const t = await rig();
    const held = deferred<AfterHoursRequestState>();
    t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError());
    t.serve(() => held.promise);
    t.controller.submitAfterHours(INPUT);
    await vi.waitFor(() => expect(t.state().afterHours.submit.status).toBe("verifying"));
    t.serve(async () => none(false)); // the next view reads normally
    t.controller.bind(ELSEWHERE);
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    held.resolve(pending({ requestId: REQ_B }));
    await tick();
    await tick();
    expect(JSON.stringify(t.state().afterHours)).not.toContain(REQ_B);
    expect(t.state().afterHours.submit).toEqual({ status: "idle" });
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  // C1: a lost answer shuts only a second after-hours send. Once the POST has ended the arrival update and the cancellation follow their own guards, whatever a read then shows.
  for (const [name, serveAfter] of [
    ["a GET that shows Pending", async () => pending()],
    ["a GET that answers 404 (gate off or access changed)", async () => { throw problem(404, "reservation.not-found"); }],
    ["a GET that shows none", async () => none(true)],
  ] as const) {
    it(`after a lost answer and ${name}: no POST is repeated, and the arrival update and the cancellation still work`, async () => {
      const t = await rig();
      t.requestAfterHours.mockRejectedValueOnce(new ApiNetworkError());
      t.serve(serveAfter);
      t.controller.submitAfterHours(INPUT);
      await vi.waitFor(() => expect(t.state().afterHours.submit).toEqual({ status: "unverified" }));
      expect(afterHoursBusy(t.state().afterHours)).toBe(false);
      expect(t.offered()).toBe(false); // the resend stays shut
      t.controller.submitAfterHours(INPUT);
      await tick();
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1);

      t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
      await vi.waitFor(() => expect(t.state().save.status).toBe("saved"));
      expect(t.update).toHaveBeenCalledTimes(1);
      expect(t.state().afterHours.submit.status).not.toBe("sending");
      expect(t.offered()).toBe(false); // an arrival update does not reopen the resend

      const s = t.state();
      expect(cancelOffered(s.reservation, s.save, s.cancel, s.afterHours)).toBe(true);
      t.serveBooking(async () => ({ ...RES, status: "Cancelled", canSelfCancel: false }));
      t.controller.submitCancel(ID);
      await vi.waitFor(() => expect(t.state().cancel.status).toBe("done"));
      expect(t.cancel).toHaveBeenCalledTimes(1);
      t.controller.checkAfterHours();
      await tick();
      expect(t.requestAfterHours).toHaveBeenCalledTimes(1); // still the one and only POST
    });
  }

  it("an arrival update in flight keeps the request from being sent, and a cancellation does too", async () => {
    const saving = await rig();
    const eta = deferred<ManagedReservation>();
    saving.update.mockReturnValueOnce(eta.promise);
    saving.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
    expect(saving.state().save.status).toBe("saving");
    expect(saving.offered()).toBe(false);
    saving.controller.submitAfterHours(INPUT);
    await tick();
    expect(saving.requestAfterHours).not.toHaveBeenCalled();
    eta.resolve({ ...RES });
    await vi.waitFor(() => expect(saving.state().save.status).toBe("saved"));
    expect(saving.state().afterHours.read.status).toBe("ready"); // an arrival update does not touch the after-hours answer
    expect(saving.offered()).toBe(true);

    const cancelling = await rig();
    const post = deferred<void>();
    cancelling.cancel.mockReturnValueOnce(post.promise);
    cancelling.controller.submitCancel(ID);
    expect(cancelling.state().cancel.status).toBe("sending");
    cancelling.controller.submitAfterHours(INPUT);
    await tick();
    expect(cancelling.requestAfterHours).not.toHaveBeenCalled();
    post.resolve();
  });
});

describe("the view changes around a send (PR12H phase B)", () => {
  it("a view replaced before the hand-over (the CSRF token is still pending) sends 0 POSTs and shows nothing of it", async () => {
    const t = await rig();
    const token = deferred<void>();
    let handedOver = 0;
    t.requestAfterHours.mockImplementationOnce(async (_id, _input, stillCurrent) => {
      await token.promise; // waiting for the CSRF token
      if (!stillCurrent()) throw new RequestSupersededError();
      handedOver += 1;
    });
    t.controller.submitAfterHours(INPUT);
    expect(t.state().afterHours.submit).toEqual({ status: "sending" });
    t.controller.bind(OWNER); // another identity while the token is pending
    token.resolve();
    await tick();
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(handedOver).toBe(0);
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    expect(t.state().afterHours.submit).toEqual({ status: "idle" }); // the new view owes nothing to the old click
    expect(t.offered()).toBe(true);
    t.controller.bind(GUEST); // the first view again: nothing was sent, so nothing is unsettled
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(t.state().afterHours.submit).toEqual({ status: "idle" });
  });

  it("a view replaced while the POST is out never shows its late answer, and the unsettled request keeps its view closed when it returns", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.requestAfterHours.mockReturnValueOnce(post.promise);
    t.controller.submitAfterHours(INPUT);
    t.controller.bind(ELSEWHERE);
    t.serve(async () => pending({ requestId: REQ_B }));
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    post.resolve(); // the first view's POST answers late
    await tick();
    expect(t.state().bound?.reservationId).toBe(OTHER_ID);
    expect(t.state().afterHours.submit).toEqual({ status: "idle" });
    expect(t.readAfterHours.mock.calls.every((c) => c[0] === ID || c[0] === OTHER_ID)).toBe(true);
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
  });

  it("a POST of a view that was replaced and never answered keeps that view shut when it returns", async () => {
    const t = await rig();
    t.requestAfterHours.mockImplementationOnce(() => new Promise<void>(() => {})); // never answers: the result stays unknown
    t.controller.submitAfterHours(INPUT);
    t.controller.bind(OWNER);
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    t.controller.bind(GUEST);
    await vi.waitFor(() => expect(t.state().afterHours.read.status).toBe("ready"));
    expect(t.state().afterHours.submit).toEqual({ status: "sending" }); // the POST of that view never answered: it is still out, and it shuts the others of that view
    expect(t.offered()).toBe(false);
    t.controller.submitAfterHours(INPUT);
    t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "20:00" });
    t.controller.submitCancel(ID);
    await tick();
    expect(t.requestAfterHours).toHaveBeenCalledTimes(1);
    expect(t.update).not.toHaveBeenCalled();
    expect(t.cancel).not.toHaveBeenCalled();
  });

  it("dispose drops what is on its way and nothing is requested afterwards", async () => {
    const slow = deferred<AfterHoursRequestState>();
    const t = await rig();
    t.serve(() => slow.promise);
    t.controller.checkAfterHours();
    t.controller.dispose();
    slow.resolve(pending());
    await tick();
    expect(t.requestAfterHours).not.toHaveBeenCalled();
    expect(JSON.stringify(t.state().afterHours)).not.toContain(REQ_A);
  });
});
