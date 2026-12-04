/**
 * BHA-CHECKOUT-001-PR13C: "Xem số dư" on the Arrivals page, mounted inside the real gate with the real balance client over a stubbed `fetch`. Only the Arrivals list, the request queue and the Staff session are scripted.
 * Every test also pins that the page never sends anything but GET: no POST to cash-payments, ever.
 */
import React from "react";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { deferred, ok } from "@/components/website/websiteTestUtils";
import type { StaffSession } from "@/lib/api/staff";
import type { ArrivalItem, ReservationArrivals } from "@/lib/api/arrivals";

const router = { push: vi.fn(), replace: vi.fn() };
vi.mock("next/navigation", () => ({ useRouter: () => router }));
vi.mock("@/lib/api/staff", async (original) => ({ ...(await original<typeof import("@/lib/api/staff")>()), fetchStaffSession: vi.fn(), staffLogout: vi.fn() }));
vi.mock("@/lib/api/arrivals", async (original) => ({ ...(await original<typeof import("@/lib/api/arrivals")>()), readArrivals: vi.fn() }));
vi.mock("@/lib/api/arrivalRequests", async (original) => ({ ...(await original<typeof import("@/lib/api/arrivalRequests")>()), readArrivalRequests: vi.fn(), decideArrivalRequest: vi.fn() }));
import { StaffSessionProvider, useStaffSession } from "@/components/auth/StaffSession";
import ArrivalsScreen from "./ArrivalsScreen";
import { showVnd } from "./arrivalFormat";
import { fetchStaffSession, staffLogout } from "@/lib/api/staff";
import { readArrivals } from "@/lib/api/arrivals";
import { readArrivalRequests } from "@/lib/api/arrivalRequests";

const membership = (propertyId: string, propertyName: string, role: "FrontDesk" | "Manager") => ({ propertyId, propertyName, timeZone: "Asia/Ho_Chi_Minh", role });
const STAFF_A = "11111111-1111-1111-1111-111111111111";
const session = (staffAccountId: string, memberships: ReturnType<typeof membership>[]): StaffSession => ({ staffAccountId, email: "x@example.com", permissions: [], memberships });
/** p1 FrontDesk (selected first), p2 Manager, p3 FrontDesk. */
const MIXED = session(STAFF_A, [membership("p1", "The BHA Riverside", "FrontDesk"), membership("p2", "The BHA Garden", "Manager"), membership("p3", "The BHA Lake", "FrontDesk")]);
/** p2 is a Manager, p1 is not: the Manager of another Property only. */
const MANAGER_FIRST = session(STAFF_A, [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "FrontDesk")]);
const STAFF_B = session("22222222-2222-2222-2222-222222222222", [membership("p9", "Elsewhere", "Manager")]);

const R1 = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const R2 = "7a9d1f20-8b3c-4c55-8e61-2d4f6a8b0c22";
const item = (reservationId: string, guest: string, patch: Partial<ArrivalItem> = {}): ArrivalItem => ({
  reservationId, confirmationNumber: `BHA-${guest}`, guestDisplayName: guest, checkIn: "2026-07-26", checkOut: "2026-07-27",
  estimatedArrival: null, noShowDeadlineUtc: null, isNoShowDue: null, ...patch,
});
const list = (propertyId: string, items: ArrivalItem[]): ReservationArrivals => ({ propertyId, localDate: "2026-07-26", timeZoneId: "Asia/Ho_Chi_Minh", items });
const recorded = (reservationId: string, receivable: string, collected: string, due: string) => ({ reservationId, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: receivable, collectedAmount: collected, balanceDueAmount: due });
const notRecorded = (reservationId: string) => ({ reservationId, currencyCode: "VND", ledgerState: "NotRecorded", receivableAmount: null, collectedAmount: null, balanceDueAmount: null });
const json = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: body === undefined ? {} : { "Content-Type": "application/json" } });

const fetchMock = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();
const calls = () => fetchMock.mock.calls.map(([url, init]) => ({ method: init.method, url }));
const balanceUrl = (propertyId: string, reservationId: string) => `https://localhost:7145/api/admin/v1/properties/${propertyId}/reservations/${reservationId}/folio/balance`;

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubGlobal("fetch", fetchMock);
  fetchMock.mockImplementation(async (url) => json(200, recorded(url.split("/reservations/")[1].split("/")[0], "1500000", "500000", "1000000")));
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MIXED });
  vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(list(propertyId, [item(R1, "Guest One"), item(R2, "Guest Two")])));
  vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ({ kind: "ok" as const, data: { propertyId, items: [], nextCursor: null } }));
});
afterEach(() => {
  // The whole page may only ever GET: a cash payment is a POST, and nothing here sends one.
  expect(calls().filter((c) => c.method !== "GET")).toEqual([]);
  expect(calls().filter((c) => /cash-payments/.test(c.url))).toEqual([]);
  cleanup();
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

const viewButtons = () => screen.queryAllByTestId("arrival-view-balance");
const open = async (index = 0) => userEvent.click(within(viewButtons()[index]).getByRole("button"));
const asManager = async () => {
  render(<ArrivalsScreen />);
  await screen.findByTestId("arrivals-property");
  await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
  await screen.findAllByTestId("arrival-row");
};

describe("who sees the action, and nothing is read until it is used", () => {
  it("a Manager of the selected Property sees it on every row, and not one request goes out before the click", async () => {
    await asManager();
    expect(viewButtons()).toHaveLength(2);
    expect(screen.getByRole("columnheader", { name: "Số dư" })).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("a FrontDesk at the selected Property sees no action and no column, and no request is ever sent", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-row");
    expect(viewButtons()).toHaveLength(0);
    expect(screen.queryByRole("columnheader", { name: "Số dư" })).toBeNull();
    expect(screen.queryByText("Xem số dư")).toBeNull();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("a Manager of another Property gets nothing at this one: the action follows the selected Property, in both directions", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MANAGER_FIRST });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-row");
    expect(viewButtons()).toHaveLength(2); // p1: Manager

    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2"); // p2: FrontDesk only
    await screen.findAllByTestId("arrival-row");
    expect(screen.getByTestId("arrivals-list")).toHaveAttribute("data-property", "p2");
    expect(viewButtons()).toHaveLength(0);

    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p1");
    await screen.findAllByTestId("arrival-row");
    expect(viewButtons()).toHaveLength(2);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("is not offered without a confirmed Staff session, and nothing is sent", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "unauthenticated" });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(router.replace).toHaveBeenCalled());
    expect(viewButtons()).toHaveLength(0);
    expect(fetchMock).not.toHaveBeenCalled();
  });
});

describe("opening one booking", () => {
  it("sends exactly one GET for that booking at that Property, says it is loading, then shows the ledger", async () => {
    const answer = deferred<Response>();
    fetchMock.mockReturnValueOnce(answer.promise);
    await asManager();

    await open(1);

    expect(await screen.findByTestId("folio-balance-loading")).toBeInTheDocument();
    expect(screen.getByTestId("folio-balance-booking")).toHaveTextContent("Guest Two");
    expect(calls()).toEqual([{ method: "GET", url: balanceUrl("p2", R2) }]);
    const init = fetchMock.mock.calls[0][1];
    expect(init).toMatchObject({ credentials: "include", cache: "no-store" });
    answer.resolve(json(200, recorded(R2, "1500000", "500000", "1000000")));
    expect(await screen.findByTestId("folio-balance-recorded")).toBeInTheDocument();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(readArrivals).toHaveBeenCalledTimes(2); // the list read on load and after the property change; the dialog never re-reads it
  });

  it("a positive balance: what is receivable, what was collected and what is still due, taken from the ledger", async () => {
    await asManager();
    await open();
    const view = await screen.findByTestId("folio-balance-recorded");
    expect(view).toHaveAttribute("data-sign", "positive");
    expect(screen.getByTestId("folio-receivable")).toHaveTextContent("1.500.000 ₫");
    expect(screen.getByTestId("folio-collected")).toHaveTextContent("500.000 ₫");
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("1.000.000 ₫");
    expect(screen.getByTestId("folio-balance-meaning")).toHaveTextContent("Còn phải thu 1.000.000 ₫.");
  });

  it("a zero balance says it is settled, and is not confused with a missing ledger", async () => {
    fetchMock.mockResolvedValue(json(200, recorded(R1, "1500000", "1500000", "0")));
    await asManager();
    await open();
    expect(await screen.findByTestId("folio-balance-recorded")).toHaveAttribute("data-sign", "zero");
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("0 ₫");
    expect(screen.getByTestId("folio-balance-meaning")).toHaveTextContent("Đã thu đủ");
    expect(screen.queryByTestId("folio-balance-not-recorded")).toBeNull();
  });

  it("a negative balance is an overpayment, said as such, with the sign kept on the figure", async () => {
    fetchMock.mockResolvedValue(json(200, recorded(R1, "1500000", "1750000", "-250000")));
    await asManager();
    await open();
    expect(await screen.findByTestId("folio-balance-recorded")).toHaveAttribute("data-sign", "negative");
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("−250.000 ₫");
    expect(screen.getByTestId("folio-balance-meaning")).toHaveTextContent("Thu vượt 250.000 ₫");
    expect(screen.getByTestId("folio-balance-meaning")).not.toHaveTextContent("Còn phải thu");
  });

  it("keeps every digit above 2^53, which a JS number would round", async () => {
    expect(String(Number("9007199254740993"))).not.toBe("9007199254740993"); // the trap this test is about
    fetchMock.mockResolvedValue(json(200, recorded(R1, "9007199254740993", "1", "9007199254740992")));
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");
    expect(screen.getByTestId("folio-receivable")).toHaveTextContent("9.007.199.254.740.993 ₫");
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("9.007.199.254.740.992 ₫");
  });

  it("keeps the Int64 limits exact, both signs", async () => {
    fetchMock.mockResolvedValue(json(200, recorded(R1, "9223372036854775807", "0", "-9223372036854775808")));
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");
    expect(screen.getByTestId("folio-receivable")).toHaveTextContent("9.223.372.036.854.775.807 ₫");
    expect(screen.getByTestId("folio-balance-meaning")).toHaveTextContent("Thu vượt 9.223.372.036.854.775.808 ₫");
  });

  it("NotRecorded says no balance is recorded: not 0, not unpaid, no figures", async () => {
    fetchMock.mockResolvedValue(json(200, notRecorded(R1)));
    await asManager();
    await open();
    const box = await screen.findByTestId("folio-balance-not-recorded");
    expect(box).toHaveTextContent("Chưa ghi nhận số dư folio");
    expect(box).toHaveTextContent("không phải số dư 0");
    const dialog = screen.getByTestId("folio-balance-dialog");
    expect(within(dialog).queryByTestId("folio-balance-due")).toBeNull();
    expect(dialog.textContent).not.toMatch(/₫/);
    expect(dialog.textContent).not.toMatch(/Còn phải thu|Đã thu đủ|Thu vượt/);
  });

  it("opening it shows no field and no confirm: the money action is only an offer, and nothing is sent (PR13D narrows the PR13C 'read only' pin)", async () => {
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");
    const dialog = screen.getByTestId("folio-balance-dialog");
    expect(within(dialog).queryAllByRole("textbox")).toHaveLength(0);
    expect(within(dialog).queryAllByRole("spinbutton")).toHaveLength(0);
    expect(within(dialog).getAllByRole("button").map((b) => b.textContent).filter(Boolean)).toEqual(expect.arrayContaining(["Đọc lại", "Đóng"]));
    for (const button of within(dialog).getAllByRole("button")) expect(button.textContent ?? "").not.toMatch(/xác nhận đã nhận|thanh toán|payment/i);
    expect(within(dialog).getByTestId("cash-open")).toBeInTheDocument(); // the offer, not a payment
    expect(within(dialog).queryByTestId("cash-confirm")).toBeNull();
    expect(screen.getByTestId("folio-balance-footnote").textContent).toContain("Chỉ khi bạn bấm");
  });
});

describe("what a failure says", () => {
  it.each([
    ["403", 403, /không có quyền xem số dư folio/],
    ["404", 404, /Số dư chưa khả dụng cho đơn này\./],
    ["500", 500, /HTTP 500/],
  ])("%s is a fixed message, never the server's own text, and never a figure", async (_, status, text) => {
    fetchMock.mockResolvedValue(json(status, { title: "x", detail: "SECRET stack trace of the server", receivableAmount: "7777777" }));
    await asManager();
    await open();
    const error = await screen.findByTestId("folio-balance-error");
    expect(error).toHaveTextContent(text);
    expect(document.body.textContent).not.toContain("SECRET");
    expect(document.body.textContent).not.toContain("7.777.777");
    expect(screen.queryByTestId("folio-balance-recorded")).toBeNull();
  });

  it("a 404 does not guess why: no mention of the gate, the Property, the booking or the ledger", async () => {
    fetchMock.mockResolvedValue(json(404));
    await asManager();
    await open();
    const text = (await screen.findByTestId("folio-balance-error")).textContent ?? "";
    expect(text).not.toMatch(/pilot|gate|thử nghiệm|cơ sở|không tồn tại|hủy|ledger|folio/i);
  });

  it("a 403 re-reads the Staff session like every other Staff page", async () => {
    fetchMock.mockResolvedValue(json(403));
    await asManager();
    const sessionReads = vi.mocked(fetchStaffSession).mock.calls.length;
    await open();
    await screen.findByTestId("folio-balance-error");
    await waitFor(() => expect(vi.mocked(fetchStaffSession).mock.calls.length).toBeGreaterThan(sessionReads));
  });

  it("a 401 ends the session through the Staff session mechanism and shows no figure", async () => {
    fetchMock.mockResolvedValue(json(401));
    await asManager();
    await open();
    expect(await screen.findByTestId("staff-session-required")).toHaveTextContent("Phiên đăng nhập Staff của bạn đã kết thúc");
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull();
    expect(screen.queryByTestId("arrivals-list")).toBeNull();
  });

  it.each([
    ["another booking", (id: string) => recorded(R2 === id ? R1 : R2, "1", "1", "0")],
    ["a currency other than VND", (id: string) => ({ ...recorded(id, "1", "1", "0"), currencyCode: "USD" })],
    ["an unknown ledger state", (id: string) => ({ ...recorded(id, "1", "1", "0"), ledgerState: "Settled" })],
    ["a money value that is a JSON number", (id: string) => ({ ...recorded(id, "1", "1", "0"), balanceDueAmount: 0 })],
    ["a money value with a leading zero", (id: string) => recorded(id, "1500000", "500000", "01000000")],
    ["a money value beyond Int64", (id: string) => recorded(id, "9223372036854775808", "1", "1")],
    ["NotRecorded carrying an amount", (id: string) => ({ ...notRecorded(id), balanceDueAmount: "0" })],
    ["Recorded carrying a null", (id: string) => ({ ...recorded(id, "1", "1", "0"), collectedAmount: null })],
    ["an extra member", (id: string) => ({ ...recorded(id, "1", "1", "0"), entries: [] })],
    ["a body that is not an object", () => ["x"]],
  ])("a 200 with %s is rendered as nothing: an error with Thử lại, never a figure", async (_, make) => {
    fetchMock.mockImplementation(async (url) => json(200, make(url.split("/reservations/")[1].split("/")[0])));
    await asManager();
    await open(1);
    expect(await screen.findByTestId("folio-balance-error")).toHaveTextContent("Không đọc được câu trả lời");
    for (const id of ["folio-balance-recorded", "folio-balance-not-recorded", "folio-receivable", "folio-balance-due"]) expect(screen.queryByTestId(id)).toBeNull();
    expect(screen.getByTestId("folio-balance-dialog").textContent).not.toMatch(/₫/);
    expect(within(screen.getByTestId("folio-balance-error")).getByRole("button", { name: "Thử lại" })).toBeEnabled();
    expect(screen.queryByTestId("folio-balance-reload")).toBeNull(); // one way to read again after a failure: the error panel's own
  });

  it("a network failure offers Thử lại; pressing it sends one more GET, empties the view first, and shows the new answer", async () => {
    fetchMock.mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await asManager();
    await open();
    expect(await screen.findByTestId("folio-balance-error")).toHaveTextContent("Không kết nối được");
    expect(calls()).toHaveLength(1);
    const again = deferred<Response>();
    fetchMock.mockReturnValueOnce(again.promise);

    await userEvent.click(within(screen.getByTestId("folio-balance-error")).getByRole("button", { name: "Thử lại" }));

    expect(await screen.findByTestId("folio-balance-loading")).toBeInTheDocument();
    expect(screen.queryByTestId("folio-balance-error")).toBeNull();
    expect(calls()).toHaveLength(2);
    again.resolve(json(200, recorded(R1, "100", "40", "60")));
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("60 ₫");
  });

  it("Đọc lại on a shown balance drops the old figures while the new answer is on its way", async () => {
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");
    const again = deferred<Response>();
    fetchMock.mockReturnValueOnce(again.promise);

    await userEvent.click(within(screen.getByTestId("folio-balance-reload")).getByRole("button"));

    expect(await screen.findByTestId("folio-balance-loading")).toBeInTheDocument();
    expect(screen.queryByTestId("folio-balance-recorded")).toBeNull();
    expect(screen.queryByTestId("folio-balance-reload")).toBeNull(); // no second read while one is pending
    again.resolve(json(200, recorded(R1, "100", "100", "0")));
    expect(await screen.findByTestId("folio-balance-recorded")).toHaveAttribute("data-sign", "zero");
    expect(calls()).toHaveLength(2);
  });

  it("a failed balance read costs the page nothing: the Arrivals list and the request queue are still there after closing", async () => {
    fetchMock.mockResolvedValue(json(404));
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-error");

    await userEvent.click(within(screen.getByTestId("folio-balance-close")).getByRole("button"));

    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    expect(screen.getAllByTestId("arrival-row")).toHaveLength(2);
    expect(screen.getByTestId("arrival-requests")).toBeInTheDocument();
    expect(readArrivalRequests).toHaveBeenCalledTimes(2); // once per Property shown, none for the balance
  });
});

describe("scope: the figures belong to one Staff member, one Property, one booking and one opening", () => {
  it("closing aborts the read, and an answer that arrives after it is never shown, not even when the same booking is opened again", async () => {
    const first = deferred<Response>();
    const second = deferred<Response>();
    const signals: AbortSignal[] = [];
    fetchMock.mockImplementation((_url, init) => {
      signals.push(init.signal as AbortSignal);
      return (signals.length === 1 ? first : second).promise;
    });
    await asManager();

    await open();
    await screen.findByTestId("folio-balance-loading");
    await userEvent.click(within(screen.getByTestId("folio-balance-close")).getByRole("button"));
    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    expect(signals[0].aborted).toBe(true);
    await open();
    await screen.findByTestId("folio-balance-loading");
    expect(signals).toHaveLength(2);

    first.resolve(json(200, recorded(R1, "111111", "0", "111111")));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByTestId("folio-balance-recorded")).toBeNull();
    expect(document.body.textContent).not.toContain("111.111");
    expect(screen.getByTestId("folio-balance-loading")).toBeInTheDocument();

    second.resolve(json(200, recorded(R1, "222222", "0", "222222")));
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("222.222 ₫");
  });

  it("opening another booking replaces the dialog: the first booking's figures never appear under the second", async () => {
    const first = deferred<Response>();
    fetchMock.mockImplementationOnce(() => first.promise);
    await asManager();
    await open(0);
    await screen.findByTestId("folio-balance-loading");
    await userEvent.click(within(screen.getByTestId("folio-balance-close")).getByRole("button"));
    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    await open(1);
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("1.000.000 ₫");
    expect(screen.getByTestId("folio-balance-booking")).toHaveTextContent("Guest Two");

    first.resolve(json(200, recorded(R1, "5", "5", "0")));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.getByTestId("folio-balance-booking")).toHaveTextContent("Guest Two");
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("1.000.000 ₫");
    expect(calls().map((c) => c.url)).toEqual([balanceUrl("p2", R1), balanceUrl("p2", R2)]);
  });

  it("switching Property drops the dialog at once, aborts the read, and a late answer is never shown", async () => {
    const slow = deferred<Response>();
    let signal: AbortSignal | undefined;
    fetchMock.mockImplementation((_url, init) => {
      signal = init.signal as AbortSignal;
      return slow.promise;
    });
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-loading");

    fireEvent.change(screen.getByTestId("arrivals-property"), { target: { value: "p1" } });

    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    expect(signal!.aborted).toBe(true);
    slow.resolve(json(200, recorded(R1, "333333", "0", "333333")));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(document.body.textContent).not.toContain("333.333");
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull();
    expect(viewButtons()).toHaveLength(0); // p1 is FrontDesk
  });

  it("coming back to the same Property and booking is a new reading: it asks again and shows only that answer", async () => {
    const stale = deferred<Response>();
    fetchMock.mockImplementationOnce(() => stale.promise);
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-loading");
    fireEvent.change(screen.getByTestId("arrivals-property"), { target: { value: "p1" } });
    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    fireEvent.change(screen.getByTestId("arrivals-property"), { target: { value: "p2" } });
    await screen.findAllByTestId("arrival-row");
    fetchMock.mockImplementationOnce(async () => json(200, recorded(R1, "444", "0", "444")));

    await open();
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("444 ₫");
    stale.resolve(json(200, recorded(R1, "999999", "0", "999999")));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("444 ₫");
    expect(document.body.textContent).not.toContain("999.999");
  });

  it("a different Staff member is a new page: the previous member's read is aborted and its figures never reach them", async () => {
    const slow = deferred<Response>();
    let signal: AbortSignal | undefined;
    fetchMock.mockImplementation((_url, init) => {
      signal = init.signal as AbortSignal;
      return slow.promise;
    });
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MANAGER_FIRST });
    function Probe() {
      const { refresh } = useStaffSession();
      return <button type="button" data-testid="probe-refresh" onClick={() => void refresh()}>probe</button>;
    }
    render(<StaffSessionProvider><Probe /><ArrivalsScreen /></StaffSessionProvider>);
    await screen.findAllByTestId("arrival-row");
    await open();
    await screen.findByTestId("folio-balance-loading");
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: STAFF_B });

    await userEvent.click(screen.getByTestId("probe-refresh"));

    await waitFor(() => expect(screen.getByTestId("arrivals-list")).toHaveAttribute("data-property", "p9"));
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull();
    expect(signal!.aborted).toBe(true);
    slow.resolve(json(200, recorded(R1, "555555", "0", "555555")));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(document.body.textContent).not.toContain("555.555");
    expect(calls()).toHaveLength(1); // the new member sent nothing: no figure is read until they open one
  });

  it("a sign-out in progress drops the dialog and its figures at once; a late answer is never shown", async () => {
    const out = deferred<{ kind: "unconfirmed"; message: string }>();
    vi.mocked(staffLogout).mockReturnValue(out.promise);
    const slow = deferred<Response>();
    let signal: AbortSignal | undefined;
    fetchMock.mockImplementation((_url, init) => {
      signal = init.signal as AbortSignal;
      return slow.promise;
    });
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-loading");

    await userEvent.click(screen.getByText("Đăng xuất"));

    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());
    expect(signal!.aborted).toBe(true);
    slow.resolve(json(200, recorded(R1, "666666", "0", "666666")));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(document.body.textContent).not.toContain("666.666");
    out.resolve({ kind: "unconfirmed", message: "Không xác nhận được việc đăng xuất." });
    await screen.findAllByTestId("arrival-row");
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull(); // the dialog does not come back by itself
    expect(calls()).toHaveLength(1);
  });

  it("figures are gone after a completed sign-out", async () => {
    vi.mocked(staffLogout).mockResolvedValue({ kind: "logged-out" });
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");

    await userEvent.click(screen.getByText("Đăng xuất"));

    expect(await screen.findByTestId("staff-session-required")).toBeInTheDocument();
    expect(document.body.textContent).not.toContain("1.000.000");
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull();
  });

  it("leaving the page aborts the read in flight", async () => {
    let signal: AbortSignal | undefined;
    fetchMock.mockImplementation((_url, init) => {
      signal = init.signal as AbortSignal;
      return new Promise<Response>(() => undefined);
    });
    const view = render(<ArrivalsScreen />);
    await screen.findByTestId("arrivals-property");
    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
    await screen.findAllByTestId("arrival-row");
    await open();
    await waitFor(() => expect(signal).toBeDefined());

    view.unmount();

    expect(signal!.aborted).toBe(true);
  });
});

describe("nothing is kept", () => {
  it("the figures are in no browser storage and in no console output", async () => {
    const logs = [vi.spyOn(console, "log"), vi.spyOn(console, "warn"), vi.spyOn(console, "error"), vi.spyOn(console, "info")].map((spy) => spy.mockImplementation(() => undefined));
    fetchMock.mockResolvedValue(json(200, recorded(R1, "1234567", "7", "1234560")));
    await asManager();
    await open();
    await screen.findByTestId("folio-balance-recorded");
    await userEvent.click(within(screen.getByTestId("folio-balance-close")).getByRole("button"));
    await waitFor(() => expect(screen.queryByTestId("folio-balance-dialog")).toBeNull());

    const stored = JSON.stringify({ ...sessionStorage, ...localStorage });
    for (const needle of ["1234567", "1234560", "1.234.567", "Guest One", R1]) {
      expect(stored).not.toContain(needle);
      for (const spy of logs) expect(JSON.stringify(spy.mock.calls)).not.toContain(needle);
    }
    expect(document.body.textContent).not.toContain("1.234.567");
    vi.restoreAllMocks();
  });
});

describe("showVnd", () => {
  it.each([
    ["0", "0 ₫"], ["7", "7 ₫"], ["999", "999 ₫"], ["1000", "1.000 ₫"], ["1500000", "1.500.000 ₫"], ["-1500000", "−1.500.000 ₫"],
    ["9007199254740993", "9.007.199.254.740.993 ₫"], ["-9223372036854775808", "−9.223.372.036.854.775.808 ₫"],
  ])("%s → %s, by text only", (input, shown) => {
    expect(showVnd(input)).toBe(shown);
  });
});
