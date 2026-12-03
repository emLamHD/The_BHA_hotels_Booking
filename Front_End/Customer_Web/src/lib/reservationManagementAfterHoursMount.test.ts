import React, { StrictMode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mountMiniDom, type MiniDom } from "./reactDomTestkit";

// BHA-CHECKOUT-001-PR12H. The REAL page mounted with react-dom/client, the real controller, service and CSRF helper; only the HTTP client, the router, the customer session, the catalog and
// Headless UI's dialog are replaced. Controls are driven through the props React attached to the nodes: no browser events exist here.
vi.hoisted(() => { (globalThis as Record<string, unknown>).window ??= {}; });
const apiGetMock = vi.fn();
const apiUnsafeRequestMock = vi.fn();
vi.mock("@/lib/api/httpClient", () => ({
  apiGet: (...a: unknown[]) => apiGetMock(...a),
  apiUnsafeRequest: (...a: unknown[]) => apiUnsafeRequestMock(...a),
  mergeHeaders: (h: Record<string, string>) => h,
  isRequestCancelledError: () => false,
}));
vi.mock("next/navigation", () => ({ useRouter: () => ({ replace: vi.fn(), refresh: vi.fn(), push: vi.fn(), prefetch: vi.fn(), back: vi.fn() }), usePathname: () => "/" }));
vi.mock("next/link", () => ({ default: (props: { href: string; children?: React.ReactNode }) => React.createElement("a", { href: String(props.href) }, props.children) }));
vi.mock("@/components/StaySearchProvider", () => ({ useStaySearch: () => null }));
let session: { status: string; customer: unknown } = { status: "anonymous", customer: null };
vi.mock("@/app/CustomerSessionProvider", () => ({ useCustomerSession: () => ({ state: session, refreshSession: vi.fn(), verifySession: async () => (session.status === "authenticated" ? "customer:aaaaaaaa-0000-4000-8000-000000000001" : "guest") }) }));
vi.mock("@headlessui/react", async () => {
  const R = await import("react");
  const wrap = (tag: string) => ({ children }: { children?: React.ReactNode }) => R.createElement(tag, null, children);
  const Dialog = Object.assign(({ children }: { children?: React.ReactNode }) => R.createElement("div", { role: "dialog" }, children), { Title: wrap("h2"), Description: wrap("p"), Panel: wrap("div") });
  const Transition = Object.assign(({ show, children }: { show?: boolean; children?: React.ReactNode }) => (show ? children : null), { Child: ({ children }: { children?: React.ReactNode }) => children });
  return { Dialog, Transition };
});

import { resetCsrfStateForTests } from "@/lib/api/csrf";
import { ApiHttpError, ApiNetworkError } from "@/lib/api/errors";
import { loadPack, withI18n } from "@/lib/i18n/testkit";
import ManageReservation from "../app/reservations/[reservationId]/manage/ManageReservation";

const ID = "7b1f6c52-0a43-4d2e-9c1f-3d8a5e6b7c90";
const ID_B = "9c2f6c52-0a43-4d2e-9c1f-3d8a5e6b7caa";
const path = (id: string) => ({ manage: `/api/v1/reservations/${id}/manage`, ah: `/api/v1/reservations/${id}/manage/arrival-requests/after-hours`, post: `/api/v1/reservations/${id}/manage/arrival-requests`, eta: `/api/v1/reservations/${id}/manage/estimated-arrival`, cancel: `/api/v1/reservations/${id}/manage/cancel` });
const A = path(ID);
const CSRF = "/api/v1/auth/csrf";
const dto = (id = ID, over: Record<string, unknown> = {}) => ({
  reservationId: id, confirmationNumber: id === ID ? "BHA-1" : "BHA-2", status: "Confirmed", propertyId: "p", roomTypeId: "r", ratePlanId: "p", fullName: "Jane Doe", checkIn: "2026-12-01", checkOut: "2026-12-03",
  adults: 2, children: 0, rooms: 1, currencyCode: "VND", totalAmount: 3000000, confirmedAtUtc: "2026-11-25T02:00:00Z", cancelledAtUtc: null, cancellationReason: null, nights: [],
  paymentMethod: "PayAtProperty", ledgerState: "Recorded", receivableAmount: 3000000, collectedAmount: 0, balanceDueAmount: 3000000, propertyTimeZoneId: "Asia/Ho_Chi_Minh", estimatedArrival: null, canSelfCancel: true, ...over,
});
const request = (over: Record<string, unknown> = {}) => ({
  requestId: "0a5e6c52-1b43-4d2e-8c1f-3d8a5e6b7c91", status: "Pending", arrivalDate: "2026-12-01", arrivalTime: "23:30", timeZoneId: "Asia/Ho_Chi_Minh", submittedAtUtc: "2026-11-30T10:00:00.000000+00:00", decidedAtUtc: null, approvedNoShowDeadlineUtc: null, ...over,
});
const ahBody = (id = ID, hint = true, req: unknown = null) => ({ reservationId: id, canStartAfterHoursRequest: hint, request: req });
const posted = (id = ID) => ({ kind: "AfterHoursArrival", arrivalDate: "2026-12-01", arrivalTime: "23:30", propertyTimeZoneId: "Asia/Ho_Chi_Minh", requestId: "0a5e6c52-1b43-4d2e-8c1f-3d8a5e6b7c91", status: "Pending", submittedAtUtc: "2026-11-30T10:00:00.000000+00:00", id });

const count = (kind: "get" | "post", p: string) => (kind === "get" ? apiGetMock : apiUnsafeRequestMock).mock.calls.filter((c) => c[0] === p).length;
const flush = () => new Promise((resolve) => setTimeout(resolve, 0));
const pack = loadPack("en");
const decode = (value: string) => value.replace(/&#x27;/g, "'").replace(/&amp;/g, "&").replace(/&quot;/g, '"');
const html = () => decode(dom.html());

let dom: MiniDom;
let manage: (id: string) => unknown;
let ah: (id: string) => Promise<unknown>;
beforeEach(() => {
  apiGetMock.mockReset();
  apiUnsafeRequestMock.mockReset();
  resetCsrfStateForTests();
  session = { status: "anonymous", customer: null };
  manage = (id) => dto(id);
  ah = async (id) => ahBody(id, true, null);
  apiGetMock.mockImplementation(async (p: string) => {
    if (p === CSRF) return { token: "t", headerName: "X-CSRF-TOKEN" };
    const id = /reservations\/([0-9a-f-]{36})\//.exec(p)?.[1] ?? ID;
    return p.endsWith("/after-hours") ? ah(id) : manage(id);
  });
  apiUnsafeRequestMock.mockImplementation(async () => ({ status: 201, data: posted() }));
  vi.stubGlobal("fetch", () => Promise.reject(new Error("offline")));
  dom = mountMiniDom({ location: { get hash() { return ""; }, pathname: `/reservations/${ID}/manage`, search: "" }, history: { state: null, replaceState: vi.fn() } });
});
afterEach(() => {
  dom.restore();
  vi.unstubAllGlobals();
});

type Found = { nodeName: string; textContent: string; childNodes: Found[]; attributes: Record<string, string>; [key: string]: unknown };
const walk = (node: Found, hit: (n: Found) => boolean): Found | null => {
  if (hit(node)) return node;
  for (const child of node.childNodes) { const found = walk(child, hit); if (found) return found; }
  return null;
};
const root = () => dom.container as unknown as Found;
const byTestId = (id: string) => walk(root(), (n) => n.attributes?.["data-testid"] === id);
const byId = (id: string) => walk(root(), (n) => n.attributes?.id === id);
const props = (node: Found) => node[Object.keys(node).find((k) => k.startsWith("__reactProps$")) as string] as Record<string, (e: unknown) => void>;
const button = (label: string) => walk(root(), (n) => n.nodeName === "BUTTON" && n.textContent === label);
const click = (label: string) => {
  const node = button(label);
  if (!node) throw new Error(`no button "${label}"`);
  props(node).onClick(undefined);
};
const page = (id = ID, strict = false) => {
  const el = withI18n(React.createElement(ManageReservation, { reservationId: id }), "en");
  return strict ? React.createElement(StrictMode, null, el) : el;
};
const mounted = async (id = ID) => {
  dom.render(page(id));
  await vi.waitFor(() => expect(dom.html()).toContain(id === ID ? "BHA-1" : "BHA-2"));
  await vi.waitFor(() => expect(count("get", path(id).ah)).toBeGreaterThan(0));
  await flush();
};
/** Types a time (and optionally picks a date) into the after-hours form and submits it twice in the same tick, like a double click. */
async function send(time: string, date?: string, times = 1) {
  if (date) props(byId("manage-ah-date") as Found).onChange({ target: { value: date } });
  props(byId("manage-ah-time") as Found).onChange({ target: { value: time } });
  await flush();
  const form = byTestId("manage-ah-form") as Found;
  for (let i = 0; i < times; i++) props(form).onSubmit({ preventDefault() {} });
}

describe("what the page shows (PR12H phase A)", () => {
  it("reads once after /manage, then shows the form for none with the hint open, and sends nothing by itself", async () => {
    await mounted();
    expect(count("get", A.manage)).toBe(1);
    expect(count("get", A.ah)).toBe(1);
    expect(html()).toContain(pack["customer.manage.afterHours.title"]);
    expect(byTestId("manage-ah-form")).not.toBeNull();
    expect(byTestId("manage-ah-request")).toBeNull();
    expect(count("post", A.post)).toBe(0);
    await flush();
    expect(count("get", A.ah)).toBe(1); // no polling
  });

  it("Pending is 'received, not approved', in the property's own zone, with no form, and stays Pending when its time has passed", async () => {
    ah = async () => ahBody(ID, false, request({ arrivalDate: "2020-01-01" }));
    await mounted();
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]);
    const requested = byTestId("manage-ah-requested")?.textContent ?? "";
    expect(requested).toContain("23:30");
    expect(requested).toContain("Asia/Ho_Chi_Minh");
    expect(html()).toContain(pack["customer.manage.afterHours.pendingNote"]);
    expect(byTestId("manage-ah-deadline")).toBeNull();
  });

  it("Approved shows the deadline of the decision, in the property's zone and labelled as such; Declined shows that it was declined", async () => {
    ah = async () => ahBody(ID, true, request({ status: "Approved", decidedAtUtc: "2026-11-30T12:00:00.000000+00:00", approvedNoShowDeadlineUtc: "2026-12-01T16:30:00+00:00" }));
    await mounted();
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.approved"]);
    const deadline = byTestId("manage-ah-deadline")?.textContent ?? "";
    expect(decode(deadline)).toContain("No-show deadline when it was approved:");
    expect(decode(deadline)).toContain("11:30 PM"); // 16:30 UTC is 23:30 at the property (UTC+7), not the browser's zone
    expect(decode(deadline)).toContain("Asia/Ho_Chi_Minh");
    expect(html()).toContain(pack["customer.manage.afterHours.deadlineNote"]);
    expect(html()).not.toContain(pack["customer.manage.afterHours.status.pending"]);
  });

  it("Declined", async () => {
    ah = async () => ahBody(ID, true, request({ status: "Declined", decidedAtUtc: "2026-11-30T12:00:00.000000+00:00" }));
    await mounted();
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.declined"]);
    expect(byTestId("manage-ah-deadline")).toBeNull();
  });

  it("a cancelled booking still shows its stored request, and the form stays shut even if the hint were open", async () => {
    manage = (id) => dto(id, { status: "Cancelled", canSelfCancel: false });
    ah = async () => ahBody(ID, true, request({ status: "Declined", decidedAtUtc: "2026-11-30T12:00:00.000000+00:00" }));
    await mounted();
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.declined"]);
    expect(byTestId("manage-ah-form")).toBeNull();
  });

  it("404 hides the section and keeps /manage; the booking details and the arrival form stay", async () => {
    ah = async () => { throw new ApiHttpError(404, { title: "t", status: 404, code: "reservation.not-found" }); };
    await mounted();
    expect(byTestId("manage-after-hours")).toBeNull();
    expect(html()).not.toContain(pack["customer.manage.afterHours.title"]);
    expect(html()).toContain(pack["customer.manage.eta.title"]);
  });

  it("a failed or unusable read says so and offers only 'Check again' (a GET), which recovers; nothing is sent", async () => {
    let fail = true;
    ah = async (id) => { if (fail) throw new ApiNetworkError(); return ahBody(id, false, request()); };
    await mounted();
    expect(byTestId("manage-ah-error")?.textContent).toBe(pack["customer.manage.afterHours.readError"]);
    expect(byTestId("manage-ah-form")).toBeNull();
    fail = false;
    const checks = walk(root(), (n) => n.nodeName === "BUTTON" && n.textContent === pack["customer.manage.eta.checkAgain"]) as Found;
    props(checks).onClick(undefined);
    await vi.waitFor(() => expect(byTestId("manage-ah-request")).not.toBeNull());
    expect(count("get", A.ah)).toBe(2);
    expect(count("post", A.post)).toBe(0);
    ah = async (id) => ({ reservationId: id }); // a body that is not the contract
    dom.render(page(ID_B));
    await vi.waitFor(() => expect(count("get", path(ID_B).ah)).toBeGreaterThan(0));
    await flush();
    expect(byTestId("manage-ah-error")).not.toBeNull();
  });

  it("another booking never shows the first one's request, even when the first one's answer arrives after the switch", async () => {
    let release!: (value: unknown) => void;
    const late = new Promise((resolve) => { release = resolve; });
    ah = (id) => (id === ID ? late : Promise.resolve(ahBody(id, false, request({ arrivalTime: "00:45" }))));
    dom.render(page(ID));
    await vi.waitFor(() => expect(count("get", A.ah)).toBe(1)); // A's GET is out and unanswered
    dom.render(page(ID_B)); // the visitor opens another booking
    await vi.waitFor(() => expect(html()).toContain("BHA-2"));
    await vi.waitFor(() => expect(byTestId("manage-ah-requested")?.textContent ?? "").toContain("00:45"));
    release(ahBody(ID, false, request({ arrivalTime: "23:30" })));
    await flush();
    await flush();
    expect(html()).toContain("BHA-2");
    expect(html()).not.toContain("BHA-1");
    expect(byTestId("manage-ah-requested")?.textContent ?? "").toContain("00:45");
    expect(html()).not.toContain("23:30");
  });
});

describe("sending one request (PR12H phase B)", () => {
  it("two confirmations in the same tick send exactly one POST with exactly the payload, then the page reads again and shows what the server returns; no further POST on a reload or a return", async () => {
    await mounted();
    const readsBefore = count("get", A.ah);
    ah = async (id) => ahBody(id, false, request());
    await send("23:30", "2026-12-01", 2);
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.afterHours.received"]));

    expect(count("post", A.post)).toBe(1);
    const call = apiUnsafeRequestMock.mock.calls.find((c) => c[0] === A.post)!;
    expect(call[1]).toBe("POST");
    expect(call[2]).toEqual({ kind: "AfterHoursArrival", arrivalDate: "2026-12-01", arrivalTime: "23:30" });
    expect(count("get", A.ah)).toBe(readsBefore + 1);
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]);
    expect(byTestId("manage-ah-form")).toBeNull();
    // The form left the page, so focus is on the status line rather than lost with the button.
    expect((globalThis as unknown as { document: { activeElement: { attributes: Record<string, string> } } }).document.activeElement.attributes["data-testid"]).toBe("manage-ah-progress");

    dom.render(page(ID)); // the same page again, and a return to the tab
    (globalThis as unknown as { window: { fire?: (t: string) => void } }).window.fire?.("focus");
    await flush();
    await flush();
    expect(count("post", A.post)).toBe(1);
    dom.render(null); // the page leaves...
    dom.render(page(ID)); // ...and a reload: a fresh page reads Pending from the server and sends nothing
    await vi.waitFor(() => expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]));
    expect(count("post", A.post)).toBe(1);
  });

  it("StrictMode's double mount adds no POST", async () => {
    dom.render(page(ID, true));
    await vi.waitFor(() => expect(byTestId("manage-ah-form")).not.toBeNull());
    ah = async (id) => ahBody(id, false, request());
    await send("23:30");
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.afterHours.received"]));
    expect(count("post", A.post)).toBe(1);
  });

  it("a time the visitor did not fill in is refused on the page with 0 POSTs and 0 CSRF reads", async () => {
    await mounted();
    await send("", undefined);
    await flush();
    expect(html()).toContain(pack["customer.manage.eta.error.time"]);
    expect(count("post", A.post)).toBe(0);
    expect(apiGetMock.mock.calls.filter((c) => c[0] === CSRF).length).toBe(0);
  });

  it("a lost answer: the page says it cannot tell, offers only 'Check again', sends nothing more, and shows the record the server really returns", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiNetworkError(); });
    await send("23:30");
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.afterHours.unverified"]));
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(button(pack["customer.manage.eta.checkAgain"])).not.toBeNull();
    expect(count("post", A.post)).toBe(1);

    ah = async (id) => ahBody(id, false, request()); // the server does hold a request now
    click(pack["customer.manage.eta.checkAgain"]);
    await vi.waitFor(() => expect(byTestId("manage-ah-request")).not.toBeNull());
    expect(html()).toContain(pack["customer.manage.afterHours.unverified"]); // still unsettled for this view
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(html()).not.toContain(pack["customer.manage.afterHours.received"]); // the record is not credited to the click
    expect(count("post", A.post)).toBe(1);
  });

  for (const afterwards of ["pending", "404"] as const) {
    it(`after a lost answer and a read that shows ${afterwards === "pending" ? "Pending" : "nothing (404)"}, the arrival update and the cancellation still work and the request is never sent again (C1)`, async () => {
      await mounted();
      apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiNetworkError(); });
      ah = async (id) => (afterwards === "pending" ? ahBody(id, false, request()) : Promise.reject(new ApiHttpError(404, { title: "t", status: 404, code: "reservation.not-found" })));
      await send("23:30");
      await vi.waitFor(() => expect(count("post", A.post)).toBe(1));
      await vi.waitFor(() => expect(byTestId("manage-ah-form")).toBeNull());
      await flush();
      if (afterwards === "pending") expect(byTestId("manage-ah-request")).not.toBeNull();
      else expect(byTestId("manage-after-hours")).toBeNull();
      expect(button(pack["customer.manage.cancel.action"])).not.toBeNull(); // the cancellation is offered again: an unknown after-hours result does not lock it

      apiUnsafeRequestMock.mockImplementationOnce(async () => ({ status: 200, data: dto(ID, { estimatedArrival: { arrivalDate: "2026-12-01", arrivalTime: "20:00", timeZoneId: "Asia/Ho_Chi_Minh", updatedAtUtc: "u" } }) }));
      props(byId("manage-eta-time") as Found).onChange({ target: { value: "20:00" } });
      await flush();
      props(walk(root(), (n) => n.nodeName === "FORM" && n.attributes?.["aria-labelledby"] === "manage-eta-title") as Found).onSubmit({ preventDefault() {} });
      await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.eta.saved"]));
      expect(count("post", A.eta)).toBe(1);

      apiUnsafeRequestMock.mockImplementationOnce(async () => { manage = (id) => dto(id, { status: "Cancelled", canSelfCancel: false }); return { status: 204, data: undefined }; });
      click(pack["customer.manage.cancel.action"]);
      await flush();
      click(pack["customer.manage.cancel.confirm"]);
      await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.cancel.done"]));
      expect(count("post", A.cancel)).toBe(1);
      expect(count("post", A.post)).toBe(1); // still the one and only after-hours POST
    });
  }

  it("while the verifying GET has not answered after a lost answer, the arrival update and the cancellation still work, and the late GET opens no form for the cancelled booking (C2)", async () => {
    await mounted();
    let release!: (value: unknown) => void;
    const held = new Promise((resolve) => { release = resolve; });
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiNetworkError(); });
    ah = () => held as Promise<unknown>;
    await send("23:30");
    await vi.waitFor(() => expect(count("post", A.post)).toBe(1));
    await vi.waitFor(() => expect(count("get", A.ah)).toBe(2)); // the verifying GET is out and unanswered
    await flush();
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(button(pack["customer.manage.cancel.action"])).not.toBeNull();

    apiUnsafeRequestMock.mockImplementationOnce(async () => ({ status: 200, data: dto(ID, { estimatedArrival: { arrivalDate: "2026-12-01", arrivalTime: "20:00", timeZoneId: "Asia/Ho_Chi_Minh", updatedAtUtc: "u" } }) }));
    props(byId("manage-eta-time") as Found).onChange({ target: { value: "20:00" } });
    await flush();
    props(walk(root(), (n) => n.nodeName === "FORM" && n.attributes?.["aria-labelledby"] === "manage-eta-title") as Found).onSubmit({ preventDefault() {} });
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.eta.saved"]));
    expect(count("post", A.eta)).toBe(1);

    apiUnsafeRequestMock.mockImplementationOnce(async () => { manage = (id) => dto(id, { status: "Cancelled", canSelfCancel: false }); return { status: 204, data: undefined }; });
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.cancel.done"]));
    expect(count("post", A.cancel)).toBe(1);

    release(ahBody(ID, true, null)); // the late GET says a form may be offered: the booking is cancelled
    await flush();
    await flush();
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(count("post", A.post)).toBe(1);
  });

  it("a refusal shows its own text and keeps the form for the visitor's next click (400), or reads again and follows the server (409)", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiHttpError(400, { title: "t", status: 400, code: "validation.arrival-request-not-in-future" }); });
    await send("23:30");
    await vi.waitFor(() => expect(byTestId("manage-ah-error")?.textContent).toBe(pack["shared.apiError.validation.arrival-request-not-in-future"]));
    expect(byTestId("manage-ah-form")).not.toBeNull();
    expect(count("post", A.post)).toBe(1);

    ah = async (id) => ahBody(id, false, request());
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiHttpError(409, { title: "t", status: 409, code: "reservation.arrival-request-exists" }); });
    await send("23:45");
    await vi.waitFor(() => expect(decode(byTestId("manage-ah-error")?.textContent ?? "")).toBe(pack["shared.apiError.reservation.arrival-request-exists"]));
    expect(byTestId("manage-ah-form")).toBeNull();
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]);
    expect(count("post", A.post)).toBe(2);
  });

  it("the arrival update and the cancellation keep working beside a Pending request, and the section stays as the server said", async () => {
    ah = async (id) => ahBody(id, false, request());
    await mounted();
    const readsBefore = count("get", A.ah);
    apiUnsafeRequestMock.mockImplementationOnce(async () => ({ status: 200, data: dto(ID, { estimatedArrival: { arrivalDate: "2026-12-01", arrivalTime: "20:00", timeZoneId: "Asia/Ho_Chi_Minh", updatedAtUtc: "u" } }) }));
    props(byId("manage-eta-time") as Found).onChange({ target: { value: "20:00" } });
    await flush();
    props(walk(root(), (n) => n.nodeName === "FORM" && n.attributes?.["aria-labelledby"] === "manage-eta-title") as Found).onSubmit({ preventDefault() {} });
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.eta.saved"]));
    expect(count("post", A.eta)).toBe(1);
    expect(count("post", A.post)).toBe(0);
    expect(count("get", A.ah)).toBe(readsBefore); // an arrival update does not re-read after-hours
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]);

    apiUnsafeRequestMock.mockImplementationOnce(async () => { manage = (id) => dto(id, { status: "Cancelled", canSelfCancel: false }); return { status: 204, data: undefined }; });
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(html()).toContain(pack["customer.manage.cancel.done"]));
    expect(count("post", A.cancel)).toBe(1);
    expect(byTestId("manage-ah-status")?.textContent).toBe(pack["customer.manage.afterHours.status.pending"]); // the history stays; the form is shut
  });
});
