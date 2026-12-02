import { describe, expect, it, vi } from "vitest";
import { ApiHttpError, ApiNetworkError } from "@/lib/api/errors";
import { CsrfTokenUnavailableError, RequestSupersededError } from "@/lib/api/csrf";
import { ManagementContractError, type ManagedReservation } from "@/lib/api/reservationManagementService";
import { MANAGE, cancelBlocksArrival, cancelOffered, createReservationManagementController, type ManageContext, type ReservationManagementController } from "./reservationManagement";

// BHA-CHECKOUT-001-PR12B: the guest's own cancellation in the controller (one body-less POST, then reads; never a second POST of its own).
const ID = "7b1f6c52-0a43-4d2e-9c1f-3d8a5e6b7c90";
const GUEST: ManageContext = { reservationId: ID, identityKey: "guest" };
const OWNER: ManageContext = { reservationId: ID, identityKey: "customer:a" };
const OTHER: ManageContext = { reservationId: ID, identityKey: "customer:b" };
const RES: ManagedReservation = {
  reservationId: ID, confirmationNumber: "BHA-1", status: "Confirmed", propertyId: "p", checkIn: "2026-12-01", checkOut: "2026-12-03", adults: 2, children: 0, rooms: 1,
  currencyCode: "VND", totalAmount: 3000000, confirmedAtUtc: "u", paymentMethod: "PayAtProperty", ledgerState: "Recorded", collectedAmount: 0, balanceDueAmount: 3000000,
  propertyTimeZoneId: "Asia/Ho_Chi_Minh", estimatedArrival: null, canSelfCancel: true,
};
const CANCELLED: ManagedReservation = { ...RES, status: "Cancelled", canSelfCancel: false };
const problem = (status: number, code?: string) => new ApiHttpError(status, { title: "t", status, code });
const deferred = <T,>() => { let resolve!: (v: T) => void; let reject!: (e: unknown) => void; const promise = new Promise<T>((a, b) => { resolve = a; reject = b; }); return { promise, resolve, reject }; };
const tick = () => new Promise((r) => setTimeout(r, 0));

async function rig(first: ManagedReservation = RES) {
  let next: () => Promise<ManagedReservation> = async () => first;
  const reads: string[] = [];
  const read = vi.fn<[string, AbortSignal], Promise<ManagedReservation>>().mockImplementation(async (id) => { reads.push(id); return { ...(await next()), reservationId: id }; });
  const cancel = vi.fn<[string, () => boolean], Promise<void>>().mockResolvedValue(undefined);
  const update = vi.fn();
  const verifySession = vi.fn<[], Promise<string | null>>().mockResolvedValue("guest");
  const controller: ReservationManagementController = createReservationManagementController({
    exchange: vi.fn(), whenExchangeSettled: async () => {}, read, update, cancel, requestSessionRefresh: vi.fn(), verifySession,
  });
  controller.bind(GUEST);
  await vi.waitFor(() => expect(controller.getState().phase).toBe("ready"));
  return {
    controller, read, cancel, update, verifySession,
    reads: () => reads.length,
    /** What the next reads answer (a throwing function = a failed read). */
    serve: (fn: () => Promise<ManagedReservation>) => { next = fn; },
    state: () => controller.getState(),
    offered: () => { const s = controller.getState(); return cancelOffered(s.reservation, s.save, s.cancel); },
  };
}

describe("when the action is offered and when a confirmation is accepted (PR12B)", () => {
  it("needs the server's hint, a Confirmed booking, no unsettled cancellation and no arrival update in the way", () => {
    const idle = { status: "idle" } as const;
    expect(cancelOffered(RES, { status: "idle" }, idle)).toBe(true);
    expect(cancelOffered(RES, { status: "saved" }, { status: "error", messageKey: "k" })).toBe(true);
    expect(cancelOffered(null, { status: "idle" }, idle)).toBe(false);
    expect(cancelOffered({ ...RES, canSelfCancel: false }, { status: "idle" }, idle)).toBe(false);
    expect(cancelOffered({ ...RES, canSelfCancel: undefined as unknown as boolean }, { status: "idle" }, idle)).toBe(false);
    expect(cancelOffered(CANCELLED, { status: "idle" }, idle)).toBe(false);
    for (const cancel of [{ status: "sending" }, { status: "verifying" }, { status: "done" }, { status: "unverified" }, { status: "conflict", messageKey: "k", checking: false }] as const) expect(cancelOffered(RES, { status: "idle" }, cancel), cancel.status).toBe(false);
    for (const save of [{ status: "saving" }, { status: "verifying" }, { status: "unverified" }, { status: "conflict", messageKey: "k", checking: true }] as const) expect(cancelOffered(RES, save, idle), save.status).toBe(false);
  });

  it("a confirmation for a view that is not shown, a booking that cannot be cancelled or the wrong reservation sends nothing", async () => {
    const off = await rig({ ...RES, canSelfCancel: false });
    off.controller.submitCancel(ID);
    const done = await rig(CANCELLED);
    done.controller.submitCancel(ID);
    const wrong = await rig();
    wrong.controller.submitCancel("11111111-2222-4333-8444-555555555555");
    const loading = createReservationManagementController({ exchange: vi.fn(), whenExchangeSettled: async () => {}, read: vi.fn(), update: vi.fn(), cancel: vi.fn(), requestSessionRefresh: vi.fn(), verifySession: vi.fn() });
    loading.submitCancel(ID);
    const unwired = createReservationManagementController({ exchange: vi.fn(), whenExchangeSettled: async () => {}, read: async () => RES, update: vi.fn(), requestSessionRefresh: vi.fn(), verifySession: async () => "guest" });
    unwired.bind(GUEST);
    await vi.waitFor(() => expect(unwired.getState().phase).toBe("ready"));
    unwired.submitCancel(ID);
    await tick();
    expect([off.cancel, done.cancel, wrong.cancel].map((c) => c.mock.calls.length)).toEqual([0, 0, 0]);
    expect(unwired.getState().cancel).toEqual({ status: "idle" });
  });
});

describe("a 204 (PR12B)", () => {
  it("is followed by exactly one POST and a GET that starts after it; Cancelled is shown only when that GET says so", async () => {
    const t = await rig();
    const readsBefore = t.reads();
    const post = deferred<void>();
    t.cancel.mockReturnValueOnce(post.promise);
    t.serve(async () => CANCELLED);

    t.controller.submitCancel(ID);
    expect(t.state().cancel).toEqual({ status: "sending" });
    await tick();
    expect(t.reads()).toBe(readsBefore); // no GET until the POST has answered
    post.resolve();
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "done" }));

    expect(t.cancel).toHaveBeenCalledTimes(1);
    expect(t.cancel).toHaveBeenCalledWith(ID, expect.any(Function));
    expect(t.reads()).toBe(readsBefore + 1);
    expect(t.state().reservation?.status).toBe("Cancelled");
    expect(t.offered()).toBe(false);
  });

  it("with a GET that still shows Confirmed, or fails, never reopens the action: only 'check again' (a GET) is left, and a GET that shows Cancelled ends it", async () => {
    for (const failing of [false, true]) {
      const t = await rig();
      t.serve(failing ? async () => { throw new ApiNetworkError(); } : async () => ({ ...RES }));
      t.controller.submitCancel(ID);
      await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "unverified" }));
      expect(t.offered()).toBe(false);
      t.controller.submitCancel(ID); // nothing: the cancellation is unsettled
      const before = t.reads();
      t.serve(async () => ({ ...RES }));
      t.controller.verifyCancel();
      await vi.waitFor(() => expect(t.reads()).toBe(before + 1));
      await tick();
      expect(t.state().cancel).toEqual({ status: "unverified" });
      t.serve(async () => CANCELLED);
      t.controller.verifyCancel();
      await vi.waitFor(() => expect(t.state().reservation?.status).toBe("Cancelled"));
      expect(t.state().cancel).toEqual({ status: "idle" }); // shown as the booking's state, not credited to the click
      expect(t.cancel).toHaveBeenCalledTimes(1);
    }
  });
});

describe("refusals (PR12B)", () => {
  it("409: a safe message, one read, and the action returns only when that read still offers it; the next send needs a new confirmation", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(409, "reservation.not-cancellable"));
    const before = t.reads();
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelConflict }));
    expect(t.reads()).toBe(before + 1);
    expect(t.offered()).toBe(true); // the read still says canSelfCancel
    t.controller.submitCancel(ID); // a new, explicit confirmation
    await vi.waitFor(() => expect(t.cancel).toHaveBeenCalledTimes(2));

    const closed = await rig();
    closed.cancel.mockRejectedValueOnce(problem(409, "reservation.not-cancellable"));
    closed.serve(async () => ({ ...RES, canSelfCancel: false }));
    closed.controller.submitCancel(ID);
    await vi.waitFor(() => expect(closed.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelConflict }));
    expect(closed.offered()).toBe(false);
    expect(closed.cancel).toHaveBeenCalledTimes(1);
  });

  it("409 whose read fails keeps the message, offers only 'check again', and that read never sends", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(409));
    t.serve(async () => { throw new ApiNetworkError(); });
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "conflict", messageKey: MANAGE.cancelConflict, checking: false }));
    expect(t.offered()).toBe(false);
    t.serve(async () => ({ ...RES }));
    t.controller.verifyCancel();
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelConflict }));
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });

  it("404 (the pilot was switched off, or access changed): the old action goes, and only what the new GET allows comes back", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(404, "reservation.not-found"));
    t.serve(async () => ({ ...RES, canSelfCancel: false }));
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelUnavailable }));
    expect(t.state().reservation?.canSelfCancel).toBe(false);
    expect(t.offered()).toBe(false);

    const gone = await rig();
    gone.cancel.mockRejectedValueOnce(problem(404, "reservation.not-found"));
    gone.serve(async () => { throw problem(404, "reservation.not-found"); });
    gone.controller.submitCancel(ID);
    await vi.waitFor(() => expect(gone.state().phase).toBe("failed"));
    expect(gone.state().failure).toBe("no-access");
    expect(gone.state().reservation).toBeNull();
  });

  it.each([401, 403])("%i (access lost): the details are removed and the existing no-access flow applies, with no read-then-offer", async (status) => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(status, status === 401 ? "reservation.manage-session-invalid" : undefined));
    const before = t.reads();
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().phase).toBe("failed"));
    expect(t.state().failure).toBe("no-access");
    expect(t.state().reservation).toBeNull();
    expect(t.reads()).toBe(before);
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });

  it("400 and 429 before anything was written are shown; every further send needs the guest's own confirmation", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(400, "auth.csrf-invalid"));
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: "shared.apiError.auth.csrf-invalid" }));
    expect(t.offered()).toBe(true);
    t.cancel.mockRejectedValueOnce(problem(429));
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: "shared.apiError.auth.rate-limited" }));
    expect(t.cancel).toHaveBeenCalledTimes(2); // each one was a confirmation of its own
  });

  it("a token that could not be read: nothing was sent, a clear message, the guest can confirm again", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(new CsrfTokenUnavailableError());
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelNotSent }));
    expect(t.offered()).toBe(true);
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.cancel).toHaveBeenCalledTimes(2));
  });
});

describe("an unknown outcome (PR12B)", () => {
  it.each([
    ["a lost connection", () => new ApiNetworkError()],
    ["a 5xx", () => problem(503)],
    ["a 2xx that is not 204", () => new ManagementContractError()],
  ])("%s: read, never send again; Confirmed or a failed read keeps it unsettled, Cancelled is shown as the booking's state", async (_name, error) => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(error());
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "unverified" }));
    expect(t.offered()).toBe(false);
    expect(t.cancel).toHaveBeenCalledTimes(1);

    t.serve(async () => CANCELLED);
    t.controller.verifyCancel();
    await vi.waitFor(() => expect(t.state().reservation?.status).toBe("Cancelled"));
    expect(t.state().cancel).toEqual({ status: "idle" }); // not "done": this click is not credited with a result that may have another cause
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });
});

describe("one request at a time (PR12B)", () => {
  it("a second click or Enter in the same tick, and one while the POST is out, send nothing", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.cancel.mockReturnValueOnce(post.promise);
    t.controller.submitCancel(ID);
    t.controller.submitCancel(ID);
    t.controller.submitCancel(ID);
    await tick();
    t.controller.submitCancel(ID);
    expect(t.cancel).toHaveBeenCalledTimes(1);
    post.resolve();
    await vi.waitFor(() => expect(t.state().cancel.status).not.toBe("sending"));
  });

  it("an arrival update and a cancellation exclude each other, in both orders", async () => {
    const a = await rig();
    const post = deferred<void>();
    a.cancel.mockReturnValueOnce(post.promise);
    a.controller.submitCancel(ID);
    a.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "21:00" });
    await tick();
    expect(a.update).not.toHaveBeenCalled(); // the cancellation came first
    post.resolve();

    const b = await rig();
    const save = deferred<ManagedReservation>();
    b.update.mockReturnValueOnce(save.promise);
    b.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "21:00" });
    b.controller.submitCancel(ID);
    await tick();
    expect(b.cancel).not.toHaveBeenCalled(); // the update came first
    save.resolve({ ...RES, estimatedArrival: { arrivalDate: "2026-12-01", arrivalTime: "21:00", timeZoneId: "Asia/Ho_Chi_Minh", updatedAtUtc: "u" } });
    await vi.waitFor(() => expect(b.state().save.status).toBe("saved"));
    b.controller.submitCancel(ID); // once settled, the other opens again
    await vi.waitFor(() => expect(b.cancel).toHaveBeenCalledTimes(1));
  });
});

describe("the view changes while a cancellation is under way (PR12B)", () => {
  it("another identity while the POST still waits for its CSRF token: 0 POSTs are handed over and the new view is untouched", async () => {
    const t = await rig();
    const token = deferred<void>();
    let handed = 0;
    t.cancel.mockImplementationOnce(async (_id, stillCurrent) => {
      await token.promise;
      if (!stillCurrent()) throw new RequestSupersededError();
      handed += 1;
    });
    t.controller.submitCancel(ID);
    expect(t.state().cancel).toEqual({ status: "sending" });
    t.controller.bind(OWNER);
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    token.resolve();
    await tick();

    expect(handed).toBe(0);
    expect(t.state().bound).toEqual(OWNER);
    expect(t.state().cancel).toEqual({ status: "idle" }); // the old view's answer is not in the new one
    expect(t.offered()).toBe(true);
  });

  it("after the hand-over a change of identity drops the old answer, and coming back to the same booking and identity keeps the hold: no action until a read shows the result", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.cancel.mockReturnValueOnce(post.promise); // handed over: it can no longer be recalled
    t.controller.submitCancel(ID);
    t.controller.bind(OWNER);
    await vi.waitFor(() => expect(t.state().bound).toEqual(OWNER));
    post.resolve(); // the old view's 204 arrives: nothing is published for another identity
    await tick();
    expect(t.state().cancel).toEqual({ status: "idle" });
    expect(t.state().reservation?.status).toBe("Confirmed");

    t.controller.bind(GUEST); // the same booking and identity again: the POST may still be applied
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    expect(t.state().cancel).toEqual({ status: "unverified" });
    expect(t.offered()).toBe(false);
    t.serve(async () => CANCELLED);
    t.controller.verifyCancel();
    await vi.waitFor(() => expect(t.state().reservation?.status).toBe("Cancelled"));
    expect(t.state().cancel).toEqual({ status: "idle" });
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });

  it("a return from the background (revalidation) while the POST is out: the GET that began under it can not reopen the form, even after a 409 releases the hold", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.cancel.mockReturnValueOnce(post.promise);
    t.controller.submitCancel(ID);
    t.controller.revalidate(); // the details leave the view; a GET starts under the unsettled cancellation
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    expect(t.state().cancel).toEqual({ status: "unverified" });
    expect(t.offered()).toBe(false);

    post.reject(problem(409)); // the old POST's refusal arrives later: its view is gone, so nothing is shown from it
    await tick();
    expect(t.state().cancel).toEqual({ status: "unverified" }); // the stale GET still does not open the form
    t.controller.verifyCancel(); // a read that began after the refusal
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "idle" }));
    expect(t.offered()).toBe(true);
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });

  it("a GET still on its way when a 409 releases the hold began before that answer, so even when it lands afterwards it can not reopen the form", async () => {
    const t = await rig();
    const post = deferred<void>();
    const get = deferred<ManagedReservation>();
    t.cancel.mockReturnValueOnce(post.promise);
    t.controller.submitCancel(ID);
    t.serve(() => get.promise);
    t.controller.revalidate(); // the new view's GET starts while the cancellation is unsettled
    await vi.waitFor(() => expect(t.read).toHaveBeenCalledTimes(2));
    post.reject(problem(409)); // the refusal releases the hold while that GET is still out
    await tick();
    get.resolve({ ...RES }); // Confirmed, canSelfCancel true: the answer of a read that may predate the POST's effect
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    expect(t.state().cancel).toEqual({ status: "unverified" });
    expect(t.offered()).toBe(false);
    t.serve(async () => ({ ...RES })); // a read that began after the refusal is what opens it
    t.controller.verifyCancel();
    await vi.waitFor(() => expect(t.offered()).toBe(true));
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });

  it("a view that is disposed while the POST is out publishes nothing and starts no read", async () => {
    const t = await rig();
    const post = deferred<void>();
    t.cancel.mockReturnValueOnce(post.promise);
    t.controller.submitCancel(ID);
    const reads = t.reads();
    t.controller.dispose();
    post.resolve();
    await tick();
    expect(t.reads()).toBe(reads);
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });
});

describe("C1: a refusal whose verification read is pending or fails (PR12B)", () => {
  it.each([
    ["a network failure", () => new ApiNetworkError(), "network"],
    ["a 503", () => problem(503), "server"],
  ] as const)("404 hides the old details at once and keeps them hidden while the GET is pending or fails with %s; only a permitted GET brings the booking back", async (_name, error, failure) => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(404, "reservation.not-found"));
    const gate = deferred<ManagedReservation>();
    t.serve(() => gate.promise);
    const before = t.reads();
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().phase).toBe("loading"));
    expect(t.state().reservation).toBeNull(); // the stale details are gone while the GET is out
    t.controller.submitCancel(ID);
    t.controller.submitArrival({ arrivalDate: "2026-12-01", arrivalTime: "21:00" });
    await tick();
    expect(t.cancel).toHaveBeenCalledTimes(1);
    expect(t.update).not.toHaveBeenCalled();

    gate.reject(error());
    await vi.waitFor(() => expect(t.state().phase).toBe("failed"));
    expect(t.state().failure).toBe(failure);
    expect(t.state().reservation).toBeNull(); // still hidden: nothing was permitted
    expect(t.reads()).toBe(before + 1);

    t.serve(async () => ({ ...RES, canSelfCancel: false }));
    t.controller.retry(); // the page's "try again": a GET
    await vi.waitFor(() => expect(t.state().phase).toBe("ready"));
    expect(t.state().reservation?.canSelfCancel).toBe(false);
    expect(t.offered()).toBe(false);
    expect(t.reads()).toBe(before + 2);
    expect(t.cancel).toHaveBeenCalledTimes(1); // no POST of any kind came from the reads
    expect(t.update).not.toHaveBeenCalled();
  });

  it("409 then a failing verification GET keeps the arrival form shut in the controller, until a successful 'check again' (a GET) opens it; one update goes out then", async () => {
    const t = await rig();
    t.cancel.mockRejectedValueOnce(problem(409, "reservation.not-cancellable"));
    const gate = deferred<ManagedReservation>();
    t.serve(() => gate.promise);
    const input = { arrivalDate: "2026-12-01", arrivalTime: "21:00" };
    t.controller.submitCancel(ID);
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "conflict", messageKey: MANAGE.cancelConflict, checking: true }));
    expect(cancelBlocksArrival(t.state().cancel)).toBe(true);
    t.controller.submitArrival(input);
    gate.reject(new ApiNetworkError());
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "conflict", messageKey: MANAGE.cancelConflict, checking: false }));
    expect(cancelBlocksArrival(t.state().cancel)).toBe(true); // the form must say so too: the controller rejects here
    t.controller.submitArrival(input);
    await tick();
    expect(t.update).not.toHaveBeenCalled();
    expect(t.state().save).toEqual({ status: "idle" }); // nothing was started silently

    const readsBefore = t.reads();
    t.serve(async () => ({ ...RES }));
    t.controller.verifyCancel();
    await vi.waitFor(() => expect(t.state().cancel).toEqual({ status: "error", messageKey: MANAGE.cancelConflict }));
    expect(t.reads()).toBe(readsBefore + 1);
    expect(cancelBlocksArrival(t.state().cancel)).toBe(false);
    t.update.mockResolvedValueOnce({ ...RES, estimatedArrival: { ...input, timeZoneId: "Asia/Ho_Chi_Minh", updatedAtUtc: "u" } });
    t.controller.submitArrival(input);
    await vi.waitFor(() => expect(t.state().save.status).toBe("saved"));
    expect(t.update).toHaveBeenCalledTimes(1);
    expect(t.cancel).toHaveBeenCalledTimes(1);
  });
});
