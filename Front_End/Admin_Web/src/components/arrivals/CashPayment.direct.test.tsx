/**
 * BHA-CHECKOUT-001-PR13D: the cash dialog on its own, with the page's write slot scripted. The Arrivals page mounts it once per opening and per Staff, so in the page a late answer can only reach an unmounted instance;
 * this file pins the guards themselves: a refused write slot sends nothing and makes no key, a late answer is never shown or handed to the Staff flow yet still applies its storage outcome, and a refusal clears
 * the tuple before the Staff flow can unmount anything.
 */
import React from "react";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { deferred } from "@/components/website/websiteTestUtils";

const host = { beginWrite: vi.fn(() => true), endWrite: vi.fn(), signingOut: false, onDenied: vi.fn(async () => undefined), onUnauthenticated: vi.fn(), notify: vi.fn(), setUnsaved: vi.fn() };
vi.mock("@/components/website/WebsiteAccessGate", () => ({ useWebsiteHost: () => host }));
import FolioBalanceDialog from "./FolioBalanceDialog";
import { gateFor, pendingOf, savePending } from "@/lib/cashPending";

const A = "11111111-1111-1111-1111-111111111111";
const B = "22222222-2222-2222-2222-222222222222";
const R1 = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const KEY = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
const TARGET = { reservationId: R1, confirmationNumber: "BHA-One", guestDisplayName: "One" };
const balance = { reservationId: R1, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: "1500000", collectedAmount: "500000", balanceDueAmount: "1000000" };
const receipt = { reservationId: R1, paymentEntryId: "9b8a7c6d-5e4f-4321-8abc-0123456789ab", amount: "500000", currencyCode: "VND", recordedAtUtc: "2026-12-04T06:51:33+00:00" };
const json = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: body === undefined ? {} : { "Content-Type": "application/json" } });
const fetchMock = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();
const posts = () => fetchMock.mock.calls.filter(([, init]) => init.method === "POST");
const btn = (testId: string) => within(screen.getByTestId(testId)).getByRole("button");

const dialog = (staff = A, canRecord = true) => <FolioBalanceDialog propertyId="p2" target={TARGET} cash={{ staffAccountId: staff, canRecord }} onClose={() => undefined} />;
const startConfirming = async (view: ReturnType<typeof render>, answer: Promise<Response>) => {
  fetchMock.mockImplementation(async (_url, init) => (init.method === "POST" ? answer : json(200, balance)));
  await screen.findByTestId("folio-balance-recorded");
  await userEvent.click(btn("cash-open"));
  await userEvent.type(screen.getByTestId("cash-amount"), "500000");
  await userEvent.click(btn("cash-continue"));
  expect(view.container).toBeTruthy();
};

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  host.beginWrite.mockReturnValue(true);
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubGlobal("fetch", fetchMock);
  fetchMock.mockImplementation(async () => json(200, balance));
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

describe("the page's write slot", () => {
  it("a slot that is taken (a second click, a sign-out) sends nothing, stores nothing and makes no key", async () => {
    const uuid = vi.spyOn(globalThis.crypto, "randomUUID");
    const view = render(dialog());
    await startConfirming(view, new Promise(() => undefined));
    host.beginWrite.mockReturnValue(false);
    await userEvent.click(btn("cash-confirm"));
    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(0);
    expect(uuid).not.toHaveBeenCalled();
    expect(host.endWrite).not.toHaveBeenCalled(); // it was never taken, so it is not given back
    expect(screen.getByTestId("cash-confirm")).toBeInTheDocument();
  });

  it("a taken slot is given back exactly once after an answer, and also when the tuple cannot be stored", async () => {
    const view = render(dialog());
    await startConfirming(view, Promise.resolve(json(201, receipt)));
    await userEvent.click(btn("cash-confirm"));
    await screen.findByTestId("cash-receipt");
    expect(host.beginWrite).toHaveBeenCalledTimes(1);
    expect(host.endWrite).toHaveBeenCalledTimes(1);

    host.endWrite.mockClear();
    host.beginWrite.mockClear();
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new DOMException("full", "QuotaExceededError");
    });
    await userEvent.click(btn("cash-open"));
    await userEvent.type(screen.getByTestId("cash-amount"), "1");
    await userEvent.click(btn("cash-continue"));
    await userEvent.click(btn("cash-confirm"));
    await screen.findByTestId("cash-failed");
    expect(host.beginWrite).toHaveBeenCalledTimes(1);
    expect(host.endWrite).toHaveBeenCalledTimes(1);
    expect(posts()).toHaveLength(1);
  });

  it("an unconfirmed attempt that appears between the form and the lock (another Staff member, same tab) stops the send inside the lock", async () => {
    const view = render(dialog());
    await startConfirming(view, new Promise(() => undefined));
    host.beginWrite.mockImplementation(() => {
      savePending({ staffAccountId: B, propertyId: "p2", reservationId: R1, amount: "777777", key: "ffffffff-ffff-4fff-bfff-ffffffffffff" });
      return true;
    });
    await userEvent.click(btn("cash-confirm"));
    expect(posts()).toEqual([]);
    expect(host.endWrite).toHaveBeenCalledTimes(1);
    expect(pendingOf(A, "p2")).toEqual([]);
    expect(document.body.innerHTML).not.toContain("777777");
    expect(document.body.innerHTML).not.toContain("ffffffff-ffff-4fff");
  });

  it("a Manager right that is gone when the payment is confirmed sends nothing and closes the form", async () => {
    const view = render(dialog());
    await startConfirming(view, new Promise(() => undefined));
    view.rerender(dialog(A, false)); // the page no longer says Manager at this Property
    expect(screen.queryByTestId("cash-section")).toBeNull();
    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(0);
  });
});

describe("an answer that arrives after its view is gone", () => {
  const sendAndLeave = async (answer: ReturnType<typeof deferred<Response>>, leave: (view: ReturnType<typeof render>) => void) => {
    const view = render(dialog());
    await startConfirming(view, answer.promise);
    await userEvent.click(btn("cash-confirm"));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(sessionStorage.length).toBe(1);
    leave(view);
  };
  const settle = () => new Promise((resolve) => setTimeout(resolve, 30));

  it.each([
    ["the dialog closes", (view: ReturnType<typeof render>) => view.unmount()],
    ["the Staff member changes", (view: ReturnType<typeof render>) => view.rerender(dialog(B))],
  ])("a valid receipt after %s is not shown and does not call the Staff flow, but ends the attempt in storage", async (_, leave) => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, leave);
    answer.resolve(json(201, receipt));
    await settle();
    expect(screen.queryByTestId("cash-receipt")).toBeNull();
    expect(document.body.textContent).not.toContain("Đã ghi nhận tiền mặt.");
    expect(pendingOf(A, "p2")).toEqual([]);
    expect(host.onUnauthenticated).not.toHaveBeenCalled();
    expect(host.endWrite).toHaveBeenCalledTimes(1);
  });

  it.each([
    [409, "refuses"],
    [403, "forbids"],
    [401, "ends the session of"],
  ])("a %s after the view is gone ends the first attempt in storage and never reaches the new view or the Staff flow", async (status) => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, (view) => view.rerender(dialog(B)));
    answer.resolve(json(status));
    await settle();
    expect(pendingOf(A, "p2")).toEqual([]);
    expect(host.onUnauthenticated).not.toHaveBeenCalled();
    expect(host.onDenied).not.toHaveBeenCalled();
    expect(screen.queryByTestId("cash-failed")).toBeNull();
  });

  const B_KEY = "ffffffff-ffff-4fff-bfff-ffffffffffff";
  /** Attempt A is on the wire; it is ended elsewhere and a NEWER attempt B (same Staff, Property, booking) is stored before A's answer arrives. */
  const replaceWithNewer = () => {
    sessionStorage.clear();
    expect(savePending({ staffAccountId: A, propertyId: "p2", reservationId: R1, amount: "777777", key: B_KEY })).toBe(true);
  };

  it.each([
    ["a valid 201", () => json(201, receipt)],
    ["a valid 200", () => json(200, receipt)],
    ["a 409", () => json(409)],
    ["a 403", () => json(403)],
    ["a 401", () => json(401)],
  ])("the late answer of attempt A (%s) leaves attempt B's stored tuple, its gate and the view alone", async (_, answerOf) => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, (view) => view.rerender(dialog(B))); // A's view is gone
    replaceWithNewer();
    const stored = sessionStorage.getItem(sessionStorage.key(0) as string);
    answer.resolve(answerOf());
    await settle();
    expect(sessionStorage.getItem(sessionStorage.key(0) as string)).toBe(stored);
    expect(pendingOf(A, "p2")).toEqual([expect.objectContaining({ key: B_KEY, amount: "777777" })]);
    expect(host.onUnauthenticated).not.toHaveBeenCalled();
    expect(host.onDenied).not.toHaveBeenCalled();
    expect(screen.queryByTestId("cash-receipt")).toBeNull();
    expect(screen.queryByTestId("cash-failed")).toBeNull();
  });

  it("the late answer of the same tuple still ends the original attempt and changes no old view", async () => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, (view) => view.rerender(dialog(B)));
    answer.resolve(json(201, receipt));
    await settle();
    expect(sessionStorage.length).toBe(0);
    expect(screen.queryByTestId("cash-receipt")).toBeNull();
    expect(document.body.textContent).not.toContain("Đã ghi nhận tiền mặt.");
    expect(host.onUnauthenticated).not.toHaveBeenCalled();
  });

  it("an unknown result of attempt A does not touch attempt B either", async () => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, (view) => view.unmount());
    replaceWithNewer();
    answer.resolve(json(503));
    await settle();
    expect(pendingOf(A, "p2")).toEqual([expect.objectContaining({ key: B_KEY })]);
  });

  it("an unknown result after the view is gone keeps the tuple, so the owner can still reconcile", async () => {
    const answer = deferred<Response>();
    await sendAndLeave(answer, (view) => view.unmount());
    answer.resolve(json(503));
    await settle();
    expect(pendingOf(A, "p2")).toHaveLength(1);
    expect(host.endWrite).toHaveBeenCalledTimes(1);
  });

  it("a reconcile answered late: a valid receipt ends it, a refusal keeps it", async () => {
    savePending({ staffAccountId: A, propertyId: "p2", reservationId: R1, amount: "500000", key: KEY });
    const refused = deferred<Response>();
    const first = render(dialog());
    fetchMock.mockImplementation(async (_url, init) => (init.method === "POST" ? refused.promise : json(200, balance)));
    await userEvent.click(btn("cash-reconcile"));
    await waitFor(() => expect(posts()).toHaveLength(1));
    first.unmount();
    refused.resolve(json(409));
    await settle();
    expect(pendingOf(A, "p2")).toHaveLength(1); // after an unknown result a 4xx proves nothing about the earlier send

    const valid = deferred<Response>();
    const second = render(dialog());
    fetchMock.mockImplementation(async (_url, init) => (init.method === "POST" ? valid.promise : json(200, balance)));
    await userEvent.click(btn("cash-reconcile"));
    await waitFor(() => expect(posts()).toHaveLength(2));
    second.unmount();
    valid.resolve(json(200, receipt));
    await settle();
    expect(pendingOf(A, "p2")).toEqual([]);
    expect(posts().map(([, init]) => (init.headers as Record<string, string>)["Idempotency-Key"])).toEqual([KEY, KEY]);
  });
});

describe("the tuple is cleared before the Staff flow can unmount anything", () => {
  it.each([["onUnauthenticated", 401], ["onDenied", 403]] as const)("a %s of a first send finds storage already empty", async (name, status) => {
    let seen: unknown = "not called";
    host[name].mockImplementation((() => {
      seen = gateFor(A, "p2", R1);
    }) as never);
    const view = render(dialog());
    await startConfirming(view, Promise.resolve(json(status)));
    await userEvent.click(btn("cash-confirm"));
    await waitFor(() => expect(host[name]).toHaveBeenCalledTimes(1));
    expect(seen).toEqual({ state: "free" });
  });

  it("a reconcile's 401 or 403 keeps the tuple even though the Staff flow is called", async () => {
    savePending({ staffAccountId: A, propertyId: "p2", reservationId: R1, amount: "500000", key: KEY });
    render(dialog());
    fetchMock.mockImplementation(async (_url, init) => (init.method === "POST" ? json(403) : json(200, balance)));
    await userEvent.click(btn("cash-reconcile"));
    await waitFor(() => expect(host.onDenied).toHaveBeenCalledTimes(1));
    expect(pendingOf(A, "p2")).toHaveLength(1);
  });
});
