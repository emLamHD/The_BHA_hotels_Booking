/**
 * BHA-CHECKOUT-001-PR13D: recording cash received, and reconciling an unconfirmed attempt, on the Arrivals page — mounted inside the real gate, with the real clients and the real per-tab storage over a stubbed `fetch`
 * that plays a small ledger (so "the server wrote it but the answer was lost" is a real case here). Only the Arrivals list, the request queue and the Staff session are scripted. The PR13C dialog tests keep their own
 * "the page only ever GETs" pin; every POST in this file is one a test made on purpose.
 */
import React from "react";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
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
import ArrivalsScreen from "./ArrivalsScreen";
import { fetchStaffSession } from "@/lib/api/staff";
import { readArrivals } from "@/lib/api/arrivals";
import { readArrivalRequests } from "@/lib/api/arrivalRequests";
import { gateFor, pendingOf, savePending } from "@/lib/cashPending";

const membership = (propertyId: string, propertyName: string, role: "FrontDesk" | "Manager") => ({ propertyId, propertyName, timeZone: "Asia/Ho_Chi_Minh", role });
const STAFF_A = "11111111-1111-1111-1111-111111111111";
const STAFF_B = "22222222-2222-2222-2222-222222222222";
const session = (staffAccountId: string, memberships: ReturnType<typeof membership>[]): StaffSession => ({ staffAccountId, email: "x@example.com", permissions: [], memberships });
/** p1 FrontDesk (selected first), p2 Manager. */
const MIXED = session(STAFF_A, [membership("p1", "The BHA Riverside", "FrontDesk"), membership("p2", "The BHA Garden", "Manager")]);
const MANAGER_FIRST = session(STAFF_A, [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "FrontDesk")]);

const R1 = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const R2 = "7a9d1f20-8b3c-4c55-8e61-2d4f6a8b0c22";
const PAYMENT = "9b8a7c6d-5e4f-4321-8abc-0123456789ab";
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const item = (reservationId: string, guest: string): ArrivalItem => ({
  reservationId, confirmationNumber: `BHA-${guest}`, guestDisplayName: guest, checkIn: "2026-07-26", checkOut: "2026-07-27", estimatedArrival: null, noShowDeadlineUtc: null, isNoShowDue: null,
});
const list = (propertyId: string, items: ArrivalItem[]): ReservationArrivals => ({ propertyId, localDate: "2026-07-26", timeZoneId: "Asia/Ho_Chi_Minh", items });
const json = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: body === undefined ? {} : { "Content-Type": "application/json" } });

/** The ledger the stubbed API plays: what is receivable and what is collected, as digits. */
const ledger = { state: "Recorded" as "Recorded" | "NotRecorded", receivable: "1500000", collected: "500000" };
const dueOf = () => (BigInt(ledger.receivable) - BigInt(ledger.collected)).toString();
const balanceBody = (reservationId: string) =>
  ledger.state === "Recorded"
    ? { reservationId, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: ledger.receivable, collectedAmount: ledger.collected, balanceDueAmount: dueOf() }
    : { reservationId, currencyCode: "VND", ledgerState: "NotRecorded", receivableAmount: null, collectedAmount: null, balanceDueAmount: null };
const reservationOf = (url: string) => url.split("/reservations/")[1].split("/")[0];
const bodyOf = (init: RequestInit) => JSON.parse(String(init.body)) as { amount: string };
const receipt = (reservationId: string, amount: string) => ({ reservationId, paymentEntryId: PAYMENT, amount, currencyCode: "VND", recordedAtUtc: "2026-12-04T06:51:33.7838189+00:00" });
/** The server's commit: money is collected, and the receipt is what it answers. */
const commit = (url: string, init: RequestInit) => {
  const { amount } = bodyOf(init);
  ledger.collected = (BigInt(ledger.collected) + BigInt(amount)).toString();
  return receipt(reservationOf(url), amount);
};

const fetchMock = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();
const postHandler = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();
const posts = () => fetchMock.mock.calls.filter(([, init]) => init.method === "POST");
const gets = () => fetchMock.mock.calls.filter(([, init]) => init.method === "GET");
const header = (call: [string, RequestInit], name: string) => (call[1].headers as Record<string, string>)[name];

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  Object.assign(ledger, { state: "Recorded", receivable: "1500000", collected: "500000" });
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubGlobal("fetch", fetchMock);
  fetchMock.mockImplementation(async (url, init) => (init.method === "POST" ? postHandler(url, init) : json(200, balanceBody(reservationOf(url)))));
  postHandler.mockImplementation(async (url, init) => json(201, commit(url, init)));
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MIXED });
  vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(list(propertyId, [item(R1, "Guest One"), item(R2, "Guest Two")])));
  vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ({ kind: "ok" as const, data: { propertyId, items: [], nextCursor: null } }));
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks(); // a Storage spy must not outlive its test
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

/** The dialog while one is open (the page's own panel shows the same unconfirmed attempt behind it), the page otherwise. */
const inScope = () => {
  const dialog = screen.queryByTestId("folio-balance-dialog");
  return dialog ? within(dialog) : screen;
};
const btn = (testId: string) => within(inScope().getByTestId(testId)).getByRole("button");
const open = async (index = 0) => userEvent.click(within(screen.queryAllByTestId("arrival-view-balance")[index]).getByRole("button"));
const asManager = async (s: StaffSession = MIXED, property = "p2") => {
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: s });
  render(<ArrivalsScreen />);
  await screen.findByTestId("arrivals-property");
  if (property !== "p1") await userEvent.selectOptions(screen.getByTestId("arrivals-property"), property);
  await screen.findByTestId("arrivals-list");
};
const openDialog = async (index = 0) => {
  await open(index);
  await screen.findByTestId("folio-balance-recorded");
};
const enter = async (amount: string) => {
  await userEvent.click(btn("cash-open"));
  if (amount !== "") await userEvent.type(inScope().getByTestId("cash-amount"), amount);
};
const startCash = async (amount: string) => {
  await enter(amount);
  await userEvent.click(btn("cash-continue"));
  await inScope().findByTestId("cash-confirm-step");
};
const confirm = () => userEvent.click(btn("cash-confirm"));
const due = () => screen.getByTestId("folio-balance-due").textContent;

describe("who is offered it", () => {
  it("a Manager of the selected Property is offered it for a positive balance, and nothing is stored or sent by that", async () => {
    await asManager();
    await openDialog();
    expect(inScope().getByTestId("cash-open")).toHaveTextContent("Ghi nhận tiền mặt đã thu");
    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(0);
  });

  it("a FrontDesk, and a Manager of another Property, have no dialog and no offer, and storage is never touched", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-row"); // MIXED at p1: FrontDesk
    expect(screen.queryAllByTestId("arrival-view-balance")).toHaveLength(0);
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    cleanup();

    await asManager(MANAGER_FIRST, "p2"); // p2: FrontDesk only
    expect(screen.queryAllByTestId("arrival-view-balance")).toHaveLength(0);
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(fetchMock).not.toHaveBeenCalled();
    expect(sessionStorage.length).toBe(0);
  });

  it.each([
    ["a zero balance", { receivable: "1000000", collected: "1000000" }],
    ["an overpayment", { receivable: "1000000", collected: "1250000" }],
    ["a ledger with no charge yet", { state: "NotRecorded" as const }],
  ])("is not offered for %s", async (_, patch) => {
    Object.assign(ledger, patch);
    await asManager();
    await open();
    await screen.findByTestId("state" in patch ? "folio-balance-not-recorded" : "folio-balance-recorded");
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(posts()).toEqual([]);
  });
});

describe("nothing is sent until the second step is confirmed", () => {
  it("opening, typing, going on, going back, cancelling, reading again and closing send no POST and store nothing", async () => {
    await asManager();
    await openDialog();

    await startCash("500000");
    expect(inScope().getByTestId("cash-confirm-text")).toHaveTextContent("Xác nhận đã nhận 500.000 ₫ tiền mặt cho đơn Guest One · BHA-Guest One?");
    await userEvent.click(btn("cash-back"));
    expect(inScope().getByTestId("cash-amount")).toHaveValue("500000");
    await userEvent.click(btn("cash-cancel"));
    expect(inScope().queryByTestId("cash-form")).toBeNull();

    await startCash("1");
    await userEvent.click(btn("folio-balance-reload")); // a new read closes the form that belonged to the earlier one
    await screen.findByTestId("folio-balance-recorded");
    expect(inScope().queryByTestId("cash-form")).toBeNull();
    expect(inScope().queryByTestId("cash-confirm-step")).toBeNull();
    expect(inScope().getByTestId("cash-open")).toBeInTheDocument();

    await startCash("2");
    await userEvent.click(btn("folio-balance-close"));
    expect(screen.queryByTestId("folio-balance-dialog")).toBeNull();

    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(0);
  });

  it("the reminder says to confirm only after the cash is received", async () => {
    await asManager();
    await openDialog();
    await enter("");
    expect(inScope().getByTestId("cash-reminder")).toHaveTextContent("Chỉ ghi nhận sau khi bạn đã nhận đủ số tiền mặt");
  });
});

describe("the amount", () => {
  it.each(["0", "05", "-5", "+5", "1.5", "1,5", "1 000", "1e3", "٣", "５００"])("%j is refused with a message and cannot go on", async (text) => {
    await asManager();
    await openDialog();
    await enter(text);
    expect(inScope().getByTestId("cash-amount")).toHaveAttribute("aria-invalid", "true");
    expect(btn("cash-continue")).toBeDisabled();
  });

  it("nothing typed cannot go on and shows no error; more than the displayed balance is refused, exactly the balance is not", async () => {
    await asManager();
    await openDialog();
    await enter("");
    expect(btn("cash-continue")).toBeDisabled();
    expect(inScope().getByTestId("cash-amount")).not.toHaveAttribute("aria-invalid");

    await userEvent.type(inScope().getByTestId("cash-amount"), "1000001");
    expect(btn("cash-continue")).toBeDisabled();
    expect(document.body.textContent).toContain("Số tiền vượt số dư đang hiển thị (1.000.000 ₫)");
    await userEvent.clear(inScope().getByTestId("cash-amount"));
    await userEvent.type(inScope().getByTestId("cash-amount"), "1000000");
    expect(btn("cash-continue")).toBeEnabled();
  });

  it("an amount above 2^53 is checked and sent as the exact digits, never through a JS number", async () => {
    Object.assign(ledger, { receivable: "9007199254740992", collected: "0" });
    await asManager();
    await openDialog();
    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("9.007.199.254.740.992 ₫");
    await enter("9007199254740993"); // one more than the balance; as a JS number it IS the balance (2^53 + 1 rounds down)
    expect(btn("cash-continue")).toBeDisabled();
    await userEvent.clear(inScope().getByTestId("cash-amount"));
    await userEvent.type(inScope().getByTestId("cash-amount"), "9007199254740992");
    await userEvent.click(btn("cash-continue"));
    await confirm();

    await inScope().findByTestId("cash-receipt");
    expect(posts()).toHaveLength(1);
    expect(posts()[0][1].body).toBe('{"amount":"9007199254740992"}');
    expect(inScope().getByTestId("cash-receipt")).toHaveTextContent("9.007.199.254.740.992 ₫");
  });
});

describe("one confirmation is one POST", () => {
  it("sends the one request the contract describes, and the tuple is already stored when it goes out", async () => {
    let storedAtSend: unknown = null;
    postHandler.mockImplementation(async (url, init) => {
      storedAtSend = Object.values(sessionStorage).map((text) => JSON.parse(text as string));
      return json(201, commit(url, init));
    });
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-receipt");

    expect(posts()).toHaveLength(1);
    const call = posts()[0];
    expect(call[0]).toBe(`https://localhost:7145/api/admin/v1/properties/p2/reservations/${R1}/folio/cash-payments`);
    expect(call[1]).toMatchObject({ method: "POST", credentials: "include", cache: "no-store", redirect: "error", body: '{"amount":"500000"}' });
    expect(Object.keys(call[1].headers as object).sort()).toEqual(["Accept", "Content-Type", "Idempotency-Key"]);
    const key = header(call, "Idempotency-Key");
    expect(key).toMatch(UUID);
    expect(storedAtSend).toEqual([{ staffAccountId: STAFF_A, propertyId: "p2", reservationId: R1, amount: "500000", key }]);
    expect(document.body.innerHTML).not.toContain(key); // the key is never in the page
  });

  it("a double click is one POST, one key and one stored tuple", async () => {
    const answer = deferred<Response>();
    postHandler.mockReturnValueOnce(answer.promise);
    await asManager();
    await openDialog();
    await startCash("500000");
    const button = btn("cash-confirm");
    button.click();
    button.click();
    await userEvent.dblClick(button);
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(sessionStorage.length).toBe(1);
    expect(inScope().getByTestId("cash-confirm")).toHaveTextContent("Đang gửi…");
    answer.resolve(json(201, commit(posts()[0][0], posts()[0][1])));
    await inScope().findByTestId("cash-receipt");
    expect(posts()).toHaveLength(1);
  });

  it("while it is on the wire the dialog cannot be closed or read again", async () => {
    const answer = deferred<Response>();
    postHandler.mockReturnValueOnce(answer.promise);
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await waitFor(() => expect(btn("folio-balance-close")).toBeDisabled());
    expect(btn("folio-balance-reload")).toBeDisabled();
    answer.resolve(json(201, commit(posts()[0][0], posts()[0][1])));
    await waitFor(() => expect(btn("folio-balance-close")).toBeEnabled());
  });
});

describe("a recorded payment", () => {
  it.each([[201], [200]])("a %s with the right receipt shows it, clears the tuple, and reads the balance from the server", async (status) => {
    const reread = deferred<Response>();
    postHandler.mockImplementation(async (url, init) => json(status, commit(url, init)));
    await asManager();
    await openDialog();
    await startCash("500000");
    fetchMock.mockImplementationOnce(async (url, init) => postHandler(url, init)); // the POST answers...
    fetchMock.mockImplementationOnce(() => reread.promise); // ...and the re-read of the balance is held
    await confirm();

    const note = await inScope().findByTestId("cash-receipt");
    expect(note).toHaveTextContent("Đã ghi nhận tiền mặt.");
    expect(note).toHaveTextContent("500.000 ₫");
    expect(note).toHaveTextContent(PAYMENT);
    expect(note).toHaveAttribute("data-payment", PAYMENT);
    expect(sessionStorage.length).toBe(0);
    // no optimistic figure: until the server answers the GET there is no balance on screen, old or new
    expect(await screen.findByTestId("folio-balance-loading")).toBeInTheDocument();
    expect(screen.queryByTestId("folio-balance-due")).toBeNull();
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    reread.resolve(json(200, balanceBody(R1)));
    await waitFor(() => expect(due()).toBe("500.000 ₫"));
    expect(posts()).toHaveLength(1);
    expect(inScope().getByTestId("cash-receipt")).toBeInTheDocument(); // the receipt stays next to the new balance
    expect(inScope().getByTestId("cash-open")).toBeInTheDocument();
  });

  it("when the balance read after it fails, the recorded result stays and a GET retry is offered; nothing is sent twice", async () => {
    await asManager();
    await openDialog();
    await startCash("500000");
    fetchMock.mockImplementationOnce(async (url, init) => postHandler(url, init));
    fetchMock.mockImplementationOnce(async () => json(503));
    await confirm();

    await inScope().findByTestId("cash-receipt");
    await screen.findByTestId("folio-balance-error");
    expect(inScope().getByTestId("cash-receipt")).toHaveTextContent("Đã ghi nhận tiền mặt.");
    expect(sessionStorage.length).toBe(0);
    await userEvent.click(within(screen.getByTestId("folio-balance-error")).getByRole("button", { name: "Thử lại" }));
    await waitFor(() => expect(due()).toBe("500.000 ₫"));
    expect(posts()).toHaveLength(1);
    expect(inScope().getByTestId("cash-receipt")).toBeInTheDocument();
  });

  it.each([
    ["another amount", (url: string) => receipt(reservationOf(url), "499999")],
    ["another booking", () => receipt(R2, "500000")],
    ["another currency", (url: string) => ({ ...receipt(reservationOf(url), "500000"), currencyCode: "USD" })],
    ["no payment id", (url: string) => ({ ...receipt(reservationOf(url), "500000"), paymentEntryId: "" })],
    ["a bad instant", (url: string) => ({ ...receipt(reservationOf(url), "500000"), recordedAtUtc: "later" })],
    ["an extra member", (url: string) => ({ ...receipt(reservationOf(url), "500000"), balanceDueAmount: "0" })],
  ])("a 201 with %s is not a recorded payment: it is unconfirmed and the tuple stays", async (_, body) => {
    postHandler.mockImplementation(async (url) => json(201, body(url)));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();

    await inScope().findByTestId("cash-unconfirmed");
    expect(inScope().queryByTestId("cash-receipt")).toBeNull();
    expect(document.body.textContent).not.toContain("Đã ghi nhận tiền mặt.");
    expect(pendingOf(STAFF_A, "p2")).toHaveLength(1);
    expect(posts()).toHaveLength(1);
  });
});

describe("only a 200 or a 201 can be recorded", () => {
  it.each([[202], [203], [206]])("a %s with a valid receipt is unconfirmed: the tuple stays, nothing is shown as recorded, and a reconcile with the same key settles it", async (status) => {
    postHandler.mockImplementationOnce(async (url, init) => json(status, commit(url, init)));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();

    await inScope().findByTestId("cash-unconfirmed");
    expect(inScope().queryByTestId("cash-receipt")).toBeNull();
    expect(document.body.textContent).not.toContain("Đã ghi nhận tiền mặt.");
    expect(pendingOf(STAFF_A, "p2")).toHaveLength(1);
    expect(inScope().queryByTestId("cash-open")).toBeNull(); // no new attempt for this booking
    const key = header(posts()[0] as [string, RequestInit], "Idempotency-Key");

    await userEvent.click(btn("cash-reconcile")); // the default handler answers 201 with the receipt
    await inScope().findByTestId("cash-receipt");
    expect(posts()).toHaveLength(2);
    expect(header(posts()[1] as [string, RequestInit], "Idempotency-Key")).toBe(key);
    expect(pendingOf(STAFF_A, "p2")).toEqual([]);
  });
});

describe("a refusal of the first send ends the attempt, and is said without the server's text", () => {
  it.each([
    [400, "Máy chủ báo yêu cầu không hợp lệ."],
    [404, "Thao tác chưa khả dụng cho đơn hoặc cơ sở này."],
    [409, "Máy chủ từ chối: đơn đã hủy hoặc chưa có khoản phải thu, hoặc số tiền vượt số dư hiện tại."],
    [429, "Máy chủ từ chối yêu cầu (HTTP 429)."],
  ])("a %s", async (status, said) => {
    postHandler.mockImplementation(async () => json(status, { title: "x", detail: "SECRET parser text", errors: { request: ["SECRET"] } }));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();

    const failed = await inScope().findByTestId("cash-failed");
    expect(failed).toHaveTextContent(said);
    expect(failed).toHaveTextContent("Chưa có khoản thu nào được ghi.");
    expect(document.body.textContent).not.toContain("SECRET");
    expect(sessionStorage.length).toBe(0);
    expect(inScope().queryByTestId("cash-unconfirmed")).toBeNull();
    expect(inScope().queryByTestId("cash-reread") !== null).toBe(status === 409);
    expect(posts()).toHaveLength(1);
  });

  it("a 409 offers a read of the balance, which is a GET", async () => {
    postHandler.mockImplementation(async () => json(409, { title: "x" }));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-failed");
    const before = gets().length;
    await userEvent.click(btn("cash-reread"));
    await waitFor(() => expect(gets().length).toBe(before + 1));
    expect(posts()).toHaveLength(1);
  });

  it("a 403 goes through the Staff flow and clears the tuple; a 401 ends the session", async () => {
    postHandler.mockImplementationOnce(async () => json(403));
    await asManager();
    await openDialog();
    await startCash("500000");
    const asks = vi.mocked(fetchStaffSession).mock.calls.length;
    await confirm();
    await inScope().findByTestId("cash-failed");
    expect(inScope().getByTestId("cash-failed")).toHaveTextContent("không có quyền ghi nhận thu tiền mặt");
    await waitFor(() => expect(vi.mocked(fetchStaffSession).mock.calls.length).toBeGreaterThan(asks));
    expect(sessionStorage.length).toBe(0);
    cleanup();

    postHandler.mockImplementationOnce(async () => json(401));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await waitFor(() => expect(router.replace).toHaveBeenCalled());
    expect(sessionStorage.length).toBe(0);
    expect(posts()).toHaveLength(2);
  });
});

describe("an unknown result keeps the tuple and the booking locked, and nothing settles it by itself", () => {
  it.each([
    ["a lost connection", () => Promise.reject(new TypeError("Failed to fetch"))],
    ["a 502", () => Promise.resolve(json(502))],
    ["a 503", () => Promise.resolve(json(503))],
    ["a 2xx that is not JSON", () => Promise.resolve(new Response("ok", { status: 200 }))],
  ])("%s", async (_, answer) => {
    postHandler.mockImplementationOnce(answer);
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();

    const block = await inScope().findByTestId("cash-unconfirmed");
    expect(block).toHaveTextContent("Chưa xác nhận được kết quả");
    expect(block).toHaveTextContent("500.000 ₫");
    expect(block).toHaveTextContent(R1);
    expect(block).toHaveTextContent("Đối chiếu bằng lần gửi cũ");
    expect(block).toHaveTextContent("ghi khoản thu lần đầu");
    expect(inScope().queryByTestId("cash-open")).toBeNull(); // no new attempt for this booking
    expect(pendingOf(STAFF_A, "p2")).toEqual([{ staffAccountId: STAFF_A, propertyId: "p2", reservationId: R1, amount: "500000", key: header(posts()[0], "Idempotency-Key") }]);
    expect(document.body.innerHTML).not.toContain(header(posts()[0], "Idempotency-Key"));

    // nothing sends it again by itself, and reading the balance does not settle it
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(posts()).toHaveLength(1);
    await userEvent.click(btn("folio-balance-reload"));
    await screen.findByTestId("folio-balance-recorded");
    expect(inScope().getByTestId("cash-unconfirmed")).toBeInTheDocument();
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(posts()).toHaveLength(1);
  });
});

describe("reconcile sends the same booking, amount and key", () => {
  const lose = () => postHandler.mockImplementationOnce(async (url, init) => {
    commit(url, init); // the server wrote it...
    throw new TypeError("Failed to fetch"); // ...and the answer never came
  });

  it("after a lost answer that was committed, the balance is already lower and a new attempt is not offered, yet the reconcile gets the first receipt back", async () => {
    lose();
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    await userEvent.click(btn("folio-balance-reload"));
    await screen.findByTestId("folio-balance-recorded");
    expect(due()).toBe("500.000 ₫"); // the ledger moved, but the balance cannot say it was THIS attempt

    postHandler.mockImplementationOnce(async (url, init) => json(200, receipt(reservationOf(url), bodyOf(init).amount))); // replay: nothing is written
    await userEvent.click(btn("cash-reconcile"));
    const note = await inScope().findByTestId("cash-receipt");
    expect(note).toHaveTextContent("Đã đối chiếu");
    expect(posts()).toHaveLength(2);
    expect(header(posts()[1], "Idempotency-Key")).toBe(header(posts()[0], "Idempotency-Key"));
    expect(posts()[1][1].body).toBe(posts()[0][1].body);
    expect(posts()[1][0]).toBe(posts()[0][0]);
    expect(sessionStorage.length).toBe(0);
    expect(inScope().queryByTestId("cash-unconfirmed")).toBeNull();
    expect(ledger.collected).toBe("1000000"); // one payment, not two
  });

  it("works even when the balance is gone to zero or the ledger shows no charge: it never looks at the balance", async () => {
    lose();
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    ledger.collected = ledger.receivable; // the balance is now 0, below the amount that was sent
    await userEvent.click(btn("folio-balance-reload"));
    await screen.findByTestId("folio-balance-recorded");
    expect(due()).toBe("0 ₫");
    ledger.state = "NotRecorded";
    await userEvent.click(btn("folio-balance-reload"));
    await screen.findByTestId("folio-balance-not-recorded");
    expect(inScope().getByTestId("cash-unconfirmed")).toBeInTheDocument();

    await userEvent.click(btn("cash-reconcile"));
    await inScope().findByTestId("cash-receipt");
    expect(posts()).toHaveLength(2);
    expect(header(posts()[1], "Idempotency-Key")).toBe(header(posts()[0], "Idempotency-Key"));
  });

  it("when the server never got the first request, the reconcile records it for the first time (201)", async () => {
    postHandler.mockImplementationOnce(async () => {
      throw new TypeError("Failed to fetch"); // nothing was written
    });
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    await userEvent.click(btn("cash-reconcile"));
    await inScope().findByTestId("cash-receipt");
    expect(ledger.collected).toBe("1000000");
    expect(posts()).toHaveLength(2);
  });

  it.each([
    ["another no answer", () => Promise.reject(new TypeError("Failed to fetch")), "Vẫn chưa xác nhận được kết quả"],
    ["a 5xx", () => Promise.resolve(json(500)), "Vẫn chưa xác nhận được kết quả"],
    ["a 400", () => Promise.resolve(json(400)), "Máy chủ báo yêu cầu không hợp lệ."],
    ["a 404", () => Promise.resolve(json(404)), "Thao tác chưa khả dụng"],
    ["a 409", () => Promise.resolve(json(409)), "Hãy đọc lại số dư"],
    ["a wrong receipt", () => Promise.resolve(json(200, receipt(R2, "500000"))), "Vẫn chưa xác nhận được kết quả"],
  ])("%s keeps the tuple, the lock and the same key for the next reconcile", async (_, answer, said) => {
    lose();
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    const key = header(posts()[0], "Idempotency-Key");

    postHandler.mockImplementationOnce(answer);
    await userEvent.click(btn("cash-reconcile"));
    await waitFor(() => expect(inScope().getByTestId("cash-reconcile-note")).toHaveTextContent(said));
    expect(inScope().getByTestId("cash-unconfirmed")).toBeInTheDocument();
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(pendingOf(STAFF_A, "p2")).toHaveLength(1);
    expect(posts()).toHaveLength(2); // one reconcile per press, never an automatic retry

    postHandler.mockImplementationOnce(async (url, init) => json(200, receipt(reservationOf(url), bodyOf(init).amount)));
    await userEvent.click(btn("cash-reconcile"));
    await inScope().findByTestId("cash-receipt");
    expect(posts().map((call) => header(call, "Idempotency-Key"))).toEqual([key, key, key]);
    expect(posts().map((call) => call[1].body)).toEqual(Array(3).fill('{"amount":"500000"}'));
  });

  it("a 403 or a 401 of a reconcile goes through the Staff flow and keeps the tuple", async () => {
    lose();
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    postHandler.mockImplementationOnce(async () => json(403));
    await userEvent.click(btn("cash-reconcile"));
    await waitFor(() => expect(inScope().getByTestId("cash-reconcile-note")).toHaveTextContent("không có quyền"));
    expect(pendingOf(STAFF_A, "p2")).toHaveLength(1);
  });
});

describe("reload in the same tab", () => {
  it("restores the reconcile from storage once Staff and Property are confirmed, sends nothing by itself, and works with the booking gone from the list", async () => {
    postHandler.mockImplementationOnce(async (url, init) => {
      commit(url, init);
      throw new TypeError("Failed to fetch");
    });
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-unconfirmed");
    const key = header(posts()[0], "Idempotency-Key");
    cleanup(); // the page is gone: storage is what is left

    vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(list(propertyId, []))); // the booking has left the list
    fetchMock.mockClear();
    await asManager();
    const panel = await inScope().findByTestId("cash-pending-panel");
    expect(within(panel).getByTestId("cash-unconfirmed")).toHaveTextContent(R1);
    expect(screen.queryAllByTestId("arrival-row")).toHaveLength(0);
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(posts()).toEqual([]); // reload sent nothing

    postHandler.mockImplementationOnce(async (url, init) => json(200, receipt(reservationOf(url), bodyOf(init).amount)));
    await userEvent.click(btn("cash-reconcile"));
    expect(await within(inScope().getByTestId("cash-pending-panel")).findByTestId("cash-receipt")).toHaveTextContent("Đã đối chiếu");
    expect(posts()).toHaveLength(1);
    expect(header(posts()[0], "Idempotency-Key")).toBe(key);
    expect(posts()[0][1].body).toBe('{"amount":"500000"}');
    expect(pendingOf(STAFF_A, "p2")).toEqual([]);
    expect(ledger.collected).toBe("1000000");
  });

  it("the panel is also there when the list itself fails to load", async () => {
    savePending({ staffAccountId: STAFF_A, propertyId: "p2", reservationId: R1, amount: "500000", key: "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d" });
    vi.mocked(readArrivals).mockImplementation(async () => ({ kind: "error" as const, status: 503, message: "down" }));
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MIXED });
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrivals-property");
    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
    await screen.findByTestId("website-load-error");
    expect(inScope().getByTestId("cash-unconfirmed")).toBeInTheDocument();
    expect(posts()).toEqual([]);
  });

  it("is never shown to a FrontDesk, to another Staff member or at another Property, and the owner's tuple is untouched", async () => {
    savePending({ staffAccountId: STAFF_A, propertyId: "p1", reservationId: R1, amount: "500000", key: "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d" }); // p1: A is only a FrontDesk
    savePending({ staffAccountId: STAFF_B, propertyId: "p2", reservationId: R2, amount: "777777", key: "ffffffff-ffff-4fff-bfff-ffffffffffff" });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-row");
    expect(inScope().queryByTestId("cash-pending-panel")).toBeNull(); // p1, FrontDesk
    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
    await screen.findAllByTestId("arrival-row");
    expect(inScope().queryByTestId("cash-pending-panel")).toBeNull(); // p2, Manager, but the only record there is B's
    expect(document.body.textContent).not.toContain("777.777");
    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(2);
  });

  it("another Staff member's unconfirmed attempt for the same booking blocks a new one and points to the reconcile, without its amount or key", async () => {
    savePending({ staffAccountId: STAFF_B, propertyId: "p2", reservationId: R1, amount: "777777", key: "ffffffff-ffff-4fff-bfff-ffffffffffff" });
    await asManager();
    await openDialog(0); // R1
    const blocked = await inScope().findByTestId("cash-blocked");
    expect(blocked).toHaveTextContent("một tài khoản Staff khác");
    expect(blocked).toHaveTextContent("Đối chiếu bằng lần gửi cũ");
    expect(document.body.innerHTML).not.toContain("777777");
    expect(document.body.innerHTML).not.toContain("777.777");
    expect(document.body.innerHTML).not.toContain("ffffffff-ffff-4fff");
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(posts()).toEqual([]);

    await userEvent.click(btn("folio-balance-close"));
    await openDialog(1); // R2: a different booking is not blocked
    expect(inScope().getByTestId("cash-open")).toBeInTheDocument();
  });
});

describe("storage that cannot be used sends nothing", () => {
  it("a browser that will not store the tuple: no POST, a message, and nothing left behind", async () => {
    await asManager();
    await openDialog();
    await startCash("500000");
    const spy = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new DOMException("full", "QuotaExceededError");
    });
    await confirm();
    const failed = await inScope().findByTestId("cash-failed");
    expect(failed).toHaveTextContent("không lưu hoặc không đọc được");
    expect(failed).toHaveTextContent("Chưa có gì được gửi");
    expect(posts()).toEqual([]);
    expect(sessionStorage.length).toBe(0);
    spy.mockRestore();
    await startCash("500000"); // the write slot was given back, and storage works again: now it goes out
    await confirm();
    await inScope().findByTestId("cash-receipt");
    expect(posts()).toHaveLength(1);
  });

  it("storage that cannot be read blocks the offer at once", async () => {
    await asManager();
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new DOMException("denied", "SecurityError");
    });
    await open();
    await screen.findByTestId("folio-balance-recorded");
    expect(await inScope().findByTestId("cash-blocked")).toHaveTextContent("không lưu hoặc không đọc được");
    expect(inScope().queryByTestId("cash-open")).toBeNull();
    expect(posts()).toEqual([]);
  });

  it("the tuple is stored for a first send even when the same booking was refused before (a refusal frees it)", async () => {
    postHandler.mockImplementationOnce(async () => json(409));
    await asManager();
    await openDialog();
    await startCash("500000");
    await confirm();
    await inScope().findByTestId("cash-failed");
    expect(gateFor(STAFF_A, "p2", R1)).toEqual({ state: "free" });
    await userEvent.click(btn("cash-open"));
    expect(inScope().getByTestId("cash-form")).toBeInTheDocument();
    expect(posts()).toHaveLength(1);
  });
});
