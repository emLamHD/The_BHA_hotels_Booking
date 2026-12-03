import { beforeEach, describe, expect, it, vi } from "vitest";

const once = vi.fn();
const apiGetMock = vi.fn();
vi.mock("../csrf", async (importOriginal) => ({ ...(await importOriginal<typeof import("../csrf")>()), submitCsrfProtectedRequestOnce: (...a: unknown[]) => once(...a) }));
vi.mock("../httpClient", () => ({ apiGet: (...a: unknown[]) => apiGetMock(...a), apiUnsafeRequest: vi.fn(), mergeHeaders: vi.fn(), isRequestCancelledError: () => false }));

import { ManagementContractError, readAfterHoursRequest, requestAfterHoursArrival, toAfterHoursRequestState } from "../reservationManagementService";

// BHA-CHECKOUT-001-PR12H: the after-hours GET (PR12G) and POST (PR12C) as the page's transport sees them.
const ID = "7b1f6c52-0a43-4d2e-9c1f-3d8a5e6b7c90";
const RID = "0a5e6c52-1b43-4d2e-8c1f-3d8a5e6b7c91";
const AT = "2026-12-03T14:10:45.123456+00:00";
const DEADLINE = "2026-12-01T16:30:00+00:00";
const request = (over: Record<string, unknown> = {}) => ({
  requestId: RID, status: "Pending", arrivalDate: "2026-12-01", arrivalTime: "23:30", timeZoneId: "Asia/Ho_Chi_Minh", submittedAtUtc: AT, decidedAtUtc: null, approvedNoShowDeadlineUtc: null, ...over,
});
const body = (over: Record<string, unknown> = {}) => ({ reservationId: ID, canStartAfterHoursRequest: false, request: request(), ...over });
const bad = (data: unknown) => expect(() => toAfterHoursRequestState(data, ID)).toThrow(ManagementContractError);

beforeEach(() => { once.mockReset(); apiGetMock.mockReset(); });

describe("toAfterHoursRequestState: each state has its own shape", () => {
  it("none: a null request, with the hint either way", () => {
    for (const hint of [true, false]) expect(toAfterHoursRequestState(body({ canStartAfterHoursRequest: hint, request: null }), ID)).toEqual({ reservationId: ID, canStartAfterHoursRequest: hint, request: null });
  });

  it("Pending carries no decision; Approved carries the decision time and the deadline of that moment; Declined the time and no deadline", () => {
    const pending = toAfterHoursRequestState(body(), ID);
    expect(pending.request).toMatchObject({ status: "Pending", decidedAtUtc: null, approvedNoShowDeadlineUtc: null, arrivalTime: "23:30", timeZoneId: "Asia/Ho_Chi_Minh" });
    const approved = toAfterHoursRequestState(body({ canStartAfterHoursRequest: true, request: request({ status: "Approved", decidedAtUtc: AT, approvedNoShowDeadlineUtc: DEADLINE }) }), ID);
    expect(approved.request).toMatchObject({ status: "Approved", decidedAtUtc: AT, approvedNoShowDeadlineUtc: DEADLINE });
    const declined = toAfterHoursRequestState(body({ canStartAfterHoursRequest: true, request: request({ status: "Declined", decidedAtUtc: AT }) }), ID);
    expect(declined.request).toMatchObject({ status: "Declined", decidedAtUtc: AT, approvedNoShowDeadlineUtc: null });
  });

  it("keeps only the published members: nothing else of the body can reach the page", () => {
    const state = toAfterHoursRequestState(body({ staffId: "s", note: "n", request: request({ decidedByStaffId: "s", internalNote: "x" }) }), ID);
    expect(Object.keys(state).sort()).toEqual(["canStartAfterHoursRequest", "request", "reservationId"]);
    expect(Object.keys(state.request!).sort()).toEqual(["approvedNoShowDeadlineUtc", "arrivalDate", "arrivalTime", "decidedAtUtc", "requestId", "status", "submittedAtUtc", "timeZoneId"]);
  });

  it("refuses a body that does not fit its state", () => {
    bad(body({ request: request({ status: "Approved", decidedAtUtc: AT }) })); // Approved without a deadline
    bad(body({ request: request({ status: "Approved", approvedNoShowDeadlineUtc: DEADLINE }) })); // Approved without a decision time
    bad(body({ request: request({ status: "Declined", decidedAtUtc: AT, approvedNoShowDeadlineUtc: DEADLINE }) })); // Declined with a deadline
    bad(body({ request: request({ status: "Declined" }) })); // Declined without a decision time
    bad(body({ request: request({ decidedAtUtc: AT }) })); // Pending with a decision
    bad(body({ request: request({ approvedNoShowDeadlineUtc: DEADLINE }) })); // Pending with a deadline
    bad(body({ canStartAfterHoursRequest: true })); // Pending with the form hint open: the server would refuse a second one
    bad(body({ request: request({ status: "Expired" }) })); // there is no such state
  });

  it("refuses a missing, mistyped or foreign answer", () => {
    bad(undefined);
    bad(null);
    bad("x");
    bad({ reservationId: ID, canStartAfterHoursRequest: false }); // request member missing
    bad(body({ reservationId: "11111111-2222-4333-8444-555555555555" })); // another reservation
    bad(body({ reservationId: undefined }));
    bad(body({ canStartAfterHoursRequest: "true" }));
    bad(body({ canStartAfterHoursRequest: undefined }));
    bad(body({ request: "none" }));
    bad(body({ request: request({ requestId: "not-a-guid" }) }));
    bad(body({ request: request({ arrivalDate: "2026-12-1" }) }));
    bad(body({ request: request({ arrivalTime: "24:00" }) }));
    bad(body({ request: request({ arrivalTime: "23:30:00" }) }));
    bad(body({ request: request({ timeZoneId: "" }) }));
    bad(body({ request: request({ submittedAtUtc: "yesterday" }) }));
    bad(body({ request: request({ status: "Approved", decidedAtUtc: "later", approvedNoShowDeadlineUtc: DEADLINE }) }));
    bad(body({ request: request({ status: "Approved", decidedAtUtc: AT, approvedNoShowDeadlineUtc: "2026-13-45T99:00:00Z" }) }));
  });

  it("matches the reservation id in any case and returns the canonical one", () => {
    expect(toAfterHoursRequestState(body({ reservationId: ID.toUpperCase() }), ID).reservationId).toBe(ID);
  });
});

describe("readAfterHoursRequest", () => {
  it("is a GET of the exact path with the caller's signal and nothing else", async () => {
    apiGetMock.mockResolvedValue(body({ request: null }));
    const signal = new AbortController().signal;
    expect((await readAfterHoursRequest(ID, { signal })).request).toBeNull();
    expect(apiGetMock).toHaveBeenCalledTimes(1);
    expect(apiGetMock).toHaveBeenCalledWith(`/api/v1/reservations/${ID}/manage/arrival-requests/after-hours`, { signal });
  });

  it("an unusable body is a contract error", async () => {
    apiGetMock.mockResolvedValue({ reservationId: ID });
    await expect(readAfterHoursRequest(ID)).rejects.toBeInstanceOf(ManagementContractError);
  });
});

describe("requestAfterHoursArrival", () => {
  const sent = { kind: "AfterHoursArrival", arrivalDate: "2026-12-01", arrivalTime: "23:30", propertyTimeZoneId: "Asia/Ho_Chi_Minh", requestId: RID, status: "Pending", submittedAtUtc: AT };

  it("POSTs exactly { kind, arrivalDate, arrivalTime } to the exact path through the no-retry CSRF path, asking the caller's view before the hand-over", async () => {
    once.mockResolvedValue({ status: 201, data: sent });
    const current = () => true;
    await requestAfterHoursArrival(ID, { arrivalDate: "2026-12-01", arrivalTime: "23:30" }, current);
    expect(once).toHaveBeenCalledTimes(1);
    expect(once).toHaveBeenCalledWith(`/api/v1/reservations/${ID}/manage/arrival-requests`, "POST", { kind: "AfterHoursArrival", arrivalDate: "2026-12-01", arrivalTime: "23:30" }, {}, current);
    expect(Object.keys(once.mock.calls[0][2]).sort()).toEqual(["arrivalDate", "arrivalTime", "kind"]); // no offset, token, fee or deadline
  });

  it("takes a 201 and the 200 replay of the same request", async () => {
    for (const status of [201, 200]) {
      once.mockResolvedValueOnce({ status, data: sent });
      await expect(requestAfterHoursArrival(ID, { arrivalDate: "2026-12-01", arrivalTime: "23:30" })).resolves.toBeUndefined();
    }
  });

  it("a 2xx that is not the documented answer for this very request is a contract error (unknown outcome), never success", async () => {
    const input = { arrivalDate: "2026-12-01", arrivalTime: "23:30" };
    const answers: Array<{ status: number; data: unknown }> = [
      { status: 204, data: undefined },
      { status: 202, data: sent },
      { status: 201, data: undefined },
      { status: 201, data: {} },
      { status: 201, data: { ...sent, kind: "EarlyCheckIn" } },
      { status: 201, data: { ...sent, status: "Approved" } },
      { status: 201, data: { ...sent, arrivalDate: "2026-12-02" } },
      { status: 201, data: { ...sent, arrivalTime: "23:45" } },
      { status: 201, data: { ...sent, requestId: "x" } },
      { status: 201, data: { ...sent, propertyTimeZoneId: "" } },
      { status: 201, data: { ...sent, submittedAtUtc: "soon" } },
    ];
    for (const answer of answers) {
      once.mockResolvedValueOnce(answer);
      await expect(requestAfterHoursArrival(ID, input), JSON.stringify(answer)).rejects.toBeInstanceOf(ManagementContractError);
    }
  });

  it("lets a refusal of the transport through unchanged", async () => {
    const refusal = new Error("refused");
    once.mockRejectedValueOnce(refusal);
    await expect(requestAfterHoursArrival(ID, { arrivalDate: "2026-12-01", arrivalTime: "23:30" })).rejects.toBe(refusal);
  });
});
