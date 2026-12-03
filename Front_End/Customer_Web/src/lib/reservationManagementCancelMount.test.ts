import React, { StrictMode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mountMiniDom, type MiniDom } from "./reactDomTestkit";

// BHA-CHECKOUT-001-PR12B. The REAL page mounted with react-dom/client, the real controller, service and CSRF helper; only the HTTP client, the router, the customer session, the catalog and
// Headless UI's dialog (which needs a browser) are replaced. Clicks go through the props React attached to the nodes: no browser events exist here.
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
const MANAGE_PATH = `/api/v1/reservations/${ID}/manage`;
const CANCEL = `${MANAGE_PATH}/cancel`;
const CSRF = "/api/v1/auth/csrf";
// PR12H: the page also reads GET /manage/arrival-requests/after-hours; these tests are about the cancel action, so that route is answered 404 (the arrival-request pilot is off) and its section stays hidden.
const serveGet = async (path: string, body: unknown) => {
  if (path === CSRF) return { token: "t", headerName: "X-CSRF-TOKEN" };
  if (path.endsWith("/arrival-requests/after-hours")) throw new ApiHttpError(404, { title: "t", status: 404, code: "reservation.not-found" });
  return body;
};
const DTO = {
  reservationId: ID, confirmationNumber: "BHA-1", status: "Confirmed", propertyId: "p", roomTypeId: "r", ratePlanId: "p", fullName: "Jane Doe", checkIn: "2026-12-01", checkOut: "2026-12-03",
  adults: 2, children: 0, rooms: 1, currencyCode: "VND", totalAmount: 3000000, confirmedAtUtc: "2026-11-25T02:00:00Z", cancelledAtUtc: null, cancellationReason: null, nights: [],
  paymentMethod: "PayAtProperty", ledgerState: "Recorded", receivableAmount: 3000000, collectedAmount: 0, balanceDueAmount: 3000000, propertyTimeZoneId: "Asia/Ho_Chi_Minh", estimatedArrival: null, canSelfCancel: true,
};
const posts = () => apiUnsafeRequestMock.mock.calls.filter((c) => c[0] === CANCEL).length;
const reads = () => apiGetMock.mock.calls.filter((c) => c[0] === MANAGE_PATH).length;
const flush = () => new Promise((resolve) => setTimeout(resolve, 0));
const pack = loadPack("en");
const decode = (value: string) => value.replace(/&#x27;/g, "'").replace(/&amp;/g, "&");

let dom: MiniDom;
let served: Record<string, unknown>;
beforeEach(() => {
  apiGetMock.mockReset();
  apiUnsafeRequestMock.mockReset();
  resetCsrfStateForTests();
  session = { status: "anonymous", customer: null };
  served = { ...DTO };
  apiGetMock.mockImplementation(async (path: string) => serveGet(path, served));
  apiUnsafeRequestMock.mockImplementation(async () => { served = { ...DTO, status: "Cancelled", canSelfCancel: false }; return { status: 204, data: undefined }; });
  vi.stubGlobal("fetch", () => Promise.reject(new Error("offline")));
  dom = mountMiniDom({ location: { get hash() { return ""; }, pathname: `/reservations/${ID}/manage`, search: "" }, history: { state: null, replaceState: vi.fn() } });
});
afterEach(() => {
  dom.restore();
  vi.unstubAllGlobals();
});

type Found = { nodeName: string; textContent: string; childNodes: Found[]; [key: string]: unknown };
const walk = (node: Found, hit: (n: Found) => boolean): Found | null => {
  if (hit(node)) return node;
  for (const child of node.childNodes) { const found = walk(child, hit); if (found) return found; }
  return null;
};
const button = (label: string) => walk(dom.container as unknown as Found, (n) => n.nodeName === "BUTTON" && n.textContent === label);
const click = (label: string) => {
  const node = button(label);
  if (!node) throw new Error(`no button "${label}"`);
  (node[Object.keys(node).find((k) => k.startsWith("__reactProps$")) as string] as { onClick: () => void }).onClick();
};
const page = (strict = false) => {
  const el = withI18n(React.createElement(ManageReservation, { reservationId: ID }), "en");
  return strict ? React.createElement(StrictMode, null, el) : el;
};
const mounted = async () => {
  dom.render(page());
  await vi.waitFor(() => expect(dom.html()).toContain("BHA-1"));
};

describe("the cancel action on the mounted page (PR12B)", () => {
  it("opening and dismissing the dialog sends nothing; confirming sends exactly one body-less POST and then reads the booking, which now shows Cancelled", async () => {
    await mounted();
    const readsBefore = reads();
    click(pack["customer.manage.cancel.action"]);
    await flush();
    expect(decode(dom.html())).toContain(pack["customer.manage.cancel.title"]);
    click(pack["customer.manage.cancel.keep"]);
    await flush();
    expect(decode(dom.html())).not.toContain(pack["customer.manage.cancel.title"]);
    expect(posts()).toBe(0);
    expect(apiGetMock.mock.calls.filter((c) => c[0] === CSRF).length).toBe(0); // not even the token was asked for

    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    click(pack["customer.manage.cancel.confirm"]); // a second click in the same tick
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancel.done"]));

    expect(posts()).toBe(1);
    const post = apiUnsafeRequestMock.mock.calls.find((c) => c[0] === CANCEL)!;
    expect(post[1]).toBe("POST");
    expect(post[2]).toBeUndefined(); // no body: no token, no reason, nothing of the booking
    expect(reads()).toBe(readsBefore + 1);
    expect(decode(dom.html())).toContain(pack["customer.manage.cancelledNotice"]);
    expect(button(pack["customer.manage.cancel.action"])).toBeNull();
    // The action left the page, so focus is on the status line rather than lost with the button.
    expect((globalThis as unknown as { document: { activeElement: { attributes: Record<string, string> } } }).document.activeElement.attributes["data-testid"]).toBe("manage-cancel-status");
    await flush();
    expect(posts()).toBe(1);
  });

  it("a signed-in owner uses the same path (the account is the credential), and StrictMode's double mount adds no POST", async () => {
    session = { status: "authenticated", customer: { customerAccountId: "AAAAAAAA-0000-4000-8000-000000000001" } };
    dom.render(page(true));
    await vi.waitFor(() => expect(dom.html()).toContain("BHA-1"));
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancel.done"]));
    expect(posts()).toBe(1);
  });

  it("offers no action for a server that does not send the hint, nor for one that says false; the arrival form still works", async () => {
    for (const body of [(({ canSelfCancel: _omitted, ...rest }) => rest)(DTO), { ...DTO, canSelfCancel: false }, { ...DTO, canSelfCancel: "true" }]) {
      served = body;
      dom.render(page());
      await vi.waitFor(() => expect(dom.html()).toContain("BHA-1"));
      expect(button(pack["customer.manage.cancel.action"])).toBeNull();
      expect(decode(dom.html())).toContain(pack["customer.manage.eta.title"]);
      dom.render(null);
      await flush();
    }
    expect(posts()).toBe(0);
  });

  it("a 409 is shown safely, the booking is read once, and the action is back only if that read still offers it", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { served = { ...DTO, canSelfCancel: false }; throw new ApiHttpError(409, { title: "t", status: 409, code: "reservation.not-cancellable" }); });
    const readsBefore = reads();
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancel.error.conflict"]));
    expect(posts()).toBe(1);
    expect(reads()).toBe(readsBefore + 1);
    expect(button(pack["customer.manage.cancel.action"])).toBeNull();
  });

  it("a lost answer: the page says it cannot tell, offers only 'Check again', sends nothing more, and a read that shows Cancelled settles it", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new Error("socket closed"); });
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancel.unverified"]));
    expect(button(pack["customer.manage.cancel.action"])).toBeNull();
    click(pack["customer.manage.eta.checkAgain"]);
    await flush();
    expect(posts()).toBe(1);
    served = { ...DTO, status: "Cancelled", canSelfCancel: false };
    click(pack["customer.manage.eta.checkAgain"]);
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancelledNotice"]));
    expect(posts()).toBe(1);
  });
});

describe("C1: what stays on the page while a refusal is verified (PR12B)", () => {
  const disabledInForm = () => (/<form[\s\S]*<\/form>/.exec(dom.html())?.[0].match(/<(?:select|input|button)\b[^>]*\sdisabled=""/g) ?? []).length;
  const gated = () => {
    let release!: (value: unknown) => void;
    let fail!: (error: unknown) => void;
    const gate = new Promise((resolve, reject) => { release = resolve; fail = reject; });
    apiGetMock.mockImplementation(async (path: string) => serveGet(path, gate));
    return { release, fail };
  };

  it("a 404 removes the booking from the page at once, keeps it away while the GET is pending and after it fails, and a GET-only retry brings back what the server permits", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiHttpError(404, { title: "t", status: 404, code: "reservation.not-found" }); });
    const gate = gated();
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(dom.html()).not.toContain("BHA-1")); // gone while the GET is out
    expect(button(pack["customer.manage.cancel.action"])).toBeNull();
    gate.fail(new ApiNetworkError());
    await vi.waitFor(() => expect(button(pack["customer.manage.retry"])).not.toBeNull());
    expect(dom.html()).not.toContain("BHA-1"); // still hidden after a failed GET
    expect(posts()).toBe(1);

    const readsBefore = reads();
    served = { ...DTO, canSelfCancel: false };
    apiGetMock.mockImplementation(async (path: string) => serveGet(path, served));
    click(pack["customer.manage.retry"]);
    await vi.waitFor(() => expect(dom.html()).toContain("BHA-1"));
    expect(reads()).toBe(readsBefore + 1);
    expect(posts()).toBe(1); // the retry was a GET, nothing was sent again
    expect(button(pack["customer.manage.cancel.action"])).toBeNull(); // the permitted read says no action
  });

  it("a 409 whose GET fails leaves the arrival form disabled (not an enabled save that does nothing); 'check again' reopens it", async () => {
    await mounted();
    apiUnsafeRequestMock.mockImplementationOnce(async () => { throw new ApiHttpError(409, { title: "t", status: 409, code: "reservation.not-cancellable" }); });
    const gate = gated();
    click(pack["customer.manage.cancel.action"]);
    await flush();
    click(pack["customer.manage.cancel.confirm"]);
    await vi.waitFor(() => expect(decode(dom.html())).toContain(pack["customer.manage.cancel.error.conflict"]));
    expect(disabledInForm()).toBe(3); // while the GET is out
    gate.fail(new ApiNetworkError());
    await vi.waitFor(() => expect(button(pack["customer.manage.eta.checkAgain"])).not.toBeNull());
    expect(disabledInForm()).toBe(3); // the controller rejects an update here, so the form says so
    expect(dom.html()).toContain("BHA-1");

    apiGetMock.mockImplementation(async (path: string) => serveGet(path, served));
    click(pack["customer.manage.eta.checkAgain"]);
    await vi.waitFor(() => expect(disabledInForm()).toBe(0));
    expect(posts()).toBe(1);
  });
});
