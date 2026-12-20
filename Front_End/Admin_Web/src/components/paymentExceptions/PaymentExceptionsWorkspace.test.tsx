import React from "react";
import { readFileSync } from "node:fs";
import path from "node:path";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { deferred, ok } from "@/components/website/websiteTestUtils";
import type { StaffSession } from "@/lib/api/staff";
import type { PaymentExceptionItem, PaymentExceptionPage } from "@/lib/api/paymentExceptions";

const router = { push: vi.fn(), replace: vi.fn() };
vi.mock("next/navigation", () => ({ useRouter: () => router }));
vi.mock("@/lib/api/staff", async (original) => ({ ...(await original<typeof import("@/lib/api/staff")>()), fetchStaffSession: vi.fn(), staffLogout: vi.fn() }));
vi.mock("@/lib/api/paymentExceptions", async (original) => ({ ...(await original<typeof import("@/lib/api/paymentExceptions")>()), readPaymentExceptions: vi.fn() }));
import { StaffSessionProvider, useStaffSession } from "@/components/auth/StaffSession";
import PaymentExceptionsScreen from "./PaymentExceptionsScreen";
import WebsiteAccessGate, { useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { DENIED_MESSAGE, DESCRIPTION, DISPOSITION_LABEL, REASON_LABEL, UNAVAILABLE_MESSAGE } from "./PaymentExceptionsWorkspace";
import Page from "@/app/(admin)/(others-pages)/payment-exceptions/page";
import { fetchStaffSession, staffLogout } from "@/lib/api/staff";
import { readPaymentExceptions } from "@/lib/api/paymentExceptions";

const membership = (propertyId: string, propertyName: string, role: "FrontDesk" | "Manager") => ({ propertyId, propertyName, timeZone: "Asia/Ho_Chi_Minh", role });
const STAFF: StaffSession = {
  staffAccountId: "11111111-1111-1111-1111-111111111111", email: "manager@example.com", permissions: [],
  memberships: [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "FrontDesk")],
};
const OTHER_STAFF: StaffSession = { ...STAFF, staffAccountId: "22222222-2222-2222-2222-222222222222", email: "other@example.com", memberships: [membership("p9", "Elsewhere", "Manager")] };

const item = (patch: Partial<PaymentExceptionItem> = {}): PaymentExceptionItem => ({
  chargeId: "charge-1", attemptId: "attempt-1", disposition: "UnderReview", reviewReason: "Mismatch", evidenceConflictMarked: false, ...patch,
});
const page = (items: PaymentExceptionItem[], hasMore = false): PaymentExceptionPage => ({ items, hasMore });
type Answer = ReturnType<typeof ok<PaymentExceptionPage>>;
const refused404 = { kind: "refused" as const, status: 404, code: null, field: null, detail: "Property 7f3 is not in the pilot list" };

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: STAFF });
  vi.mocked(readPaymentExceptions).mockImplementation(async () => ok(page([item()])));
});
afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
});

const rows = () => screen.queryAllByTestId("payment-exception-row");

describe("access: nothing is asked before the gate says so", () => {
  it("sends nothing for an account with no Property", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...STAFF, memberships: [] } });
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-no-permission")).toHaveTextContent("chưa thuộc cơ sở nào");
    expect(readPaymentExceptions).not.toHaveBeenCalled();
  });

  it("sends nothing without a session, and goes to sign-in for this page", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "unauthenticated" });
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(router.replace).toHaveBeenCalledWith("/signin?returnTo=%2Fpayment-exceptions"));
    expect(readPaymentExceptions).not.toHaveBeenCalled();
  });

  it("sends nothing while the session check is pending or failed", async () => {
    const pending = deferred<{ kind: "unauthenticated" }>();
    vi.mocked(fetchStaffSession).mockReturnValue(pending.promise);
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("staff-session-checking")).toBeInTheDocument();
    expect(readPaymentExceptions).not.toHaveBeenCalled();
    cleanup();
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "error", message: "Không kiểm tra được phiên." });
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("staff-session-error")).toBeInTheDocument();
    expect(readPaymentExceptions).not.toHaveBeenCalled();
  });

  it("sends nothing in LocalGate or with a bad access-mode setting", async () => {
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-needs-staff-mode")).toBeInTheDocument();
    cleanup();
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "nonsense");
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-config-error")).toBeInTheDocument();
    expect(readPaymentExceptions).not.toHaveBeenCalled();
    expect(fetchStaffSession).not.toHaveBeenCalled();
  });

  it("offers every Property of the session whatever the role (the server judges the role), reads the first one once with an abort signal, and never polls", async () => {
    render(<PaymentExceptionsScreen />);
    const select = await screen.findByTestId("payment-exceptions-property");
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual(["The BHA Riverside", "The BHA Garden"]);
    await waitFor(() => expect(readPaymentExceptions).toHaveBeenCalledWith("p1", expect.any(AbortSignal)));
    await screen.findByTestId("payment-exception-row");
    await new Promise((resolve) => setTimeout(resolve, 150));
    expect(readPaymentExceptions).toHaveBeenCalledTimes(1);
  });

  it("has no timer, no re-read on focus or visibility and no second request path in its own source", () => {
    for (const file of ["PaymentExceptionsWorkspace.tsx", "PaymentExceptionsScreen.tsx"]) {
      const source = readFileSync(path.join(__dirname, file), "utf8");
      expect(source, file).not.toMatch(/setInterval|setTimeout|requestAnimationFrame|visibilitychange|addEventListener|EventSource|WebSocket|signalr/i);
    }
    const client = readFileSync(path.join(__dirname, "../../lib/api/paymentExceptions.ts"), "utf8");
    expect(client).not.toMatch(/"POST"|setInterval|setTimeout/);
  });
});

describe("what the server's answer shows", () => {
  it("is loading first, then the rows with their ids, state and reason", async () => {
    const pending = deferred<Answer>();
    vi.mocked(readPaymentExceptions).mockReturnValue(pending.promise);
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-loading")).toBeInTheDocument();
    pending.resolve(ok(page([
      item(),
      item({ chargeId: "charge-2", attemptId: "attempt-2", disposition: "Pending", reviewReason: null, evidenceConflictMarked: true }),
      item({ chargeId: "charge-3", attemptId: "attempt-3", reviewReason: "SomethingNew" }),
    ])));

    await waitFor(() => expect(rows()).toHaveLength(3));
    const [first, second, third] = rows();
    expect(within(first).getByTestId("payment-exception-charge")).toHaveTextContent("charge-1");
    expect(within(first).getByTestId("payment-exception-attempt")).toHaveTextContent("attempt-1");
    expect(within(first).getByTestId("payment-exception-disposition")).toHaveTextContent(DISPOSITION_LABEL.UnderReview);
    expect(within(first).getByTestId("payment-exception-reason")).toHaveTextContent(`${REASON_LABEL.Mismatch} (Mismatch)`);
    expect(within(first).queryByTestId("payment-exception-conflict")).toBeNull();
    expect(within(second).getByTestId("payment-exception-conflict")).toBeInTheDocument();
    expect(within(second).getByTestId("payment-exception-disposition")).toHaveTextContent(DISPOSITION_LABEL.Pending);
    expect(within(second).getByTestId("payment-exception-reason")).toHaveTextContent("—");
    expect(within(third).getByTestId("payment-exception-reason").textContent).toBe("SomethingNew");
    expect(screen.queryByTestId("payment-exceptions-has-more")).toBeNull();
    cleanup();
    // The conflict badge follows the flag alone: a Pending row without it is not called conflicted, and an UnderReview row with it is.
    vi.mocked(readPaymentExceptions).mockResolvedValue(ok(page([
      item({ chargeId: "p-no", disposition: "Pending", reviewReason: null, evidenceConflictMarked: false }),
      item({ chargeId: "r-yes", evidenceConflictMarked: true }),
    ])));
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(rows()).toHaveLength(2));
    expect(within(rows()[0]).queryByTestId("payment-exception-conflict")).toBeNull();
    expect(within(rows()[1]).getByTestId("payment-exception-conflict")).toBeInTheDocument();
  });

  it("an empty page is an empty state, not an error; hasMore says there is more and nothing else (no count, no pager)", async () => {
    vi.mocked(readPaymentExceptions).mockResolvedValue(ok(page([])));
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("payment-exceptions-empty")).toHaveTextContent("The BHA Riverside");
    expect(screen.queryByTestId("payment-exceptions-has-more")).toBeNull();
    cleanup();
    vi.mocked(readPaymentExceptions).mockResolvedValue(ok(page([item()], true)));
    render(<PaymentExceptionsScreen />);
    const more = await screen.findByTestId("payment-exceptions-has-more");
    expect(more).toHaveTextContent("Còn khoản khác");
    expect(more.textContent).not.toMatch(/\d/);
    expect(screen.queryByText(/trang sau|tiếp theo|tổng/i)).toBeNull();
  });

  it("shows no amount, provider detail, refund action or any control besides the Property selector and Sign out", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByTestId("payment-exception-row");
    expect(document.body.textContent).not.toMatch(/₫|VND|vnpay|momo|provider/i);
    expect(screen.getAllByRole("button").map((b) => b.textContent)).toEqual(["Đăng xuất"]);
    expect(within(screen.getByTestId("payment-exceptions-list")).queryAllByRole("link")).toHaveLength(0);
  });
});

describe("the page's heading and description", () => {
  it("has exactly one heading named after the page (the breadcrumb's), the one-sentence description under it, the breadcrumb navigation, and no second title in the content", async () => {
    render(<Page />);
    await screen.findByTestId("payment-exception-row");
    expect(screen.getAllByRole("heading").map((h) => h.textContent)).toEqual(["Thanh toán cần xử lý"]);
    expect(screen.getByRole("navigation")).toHaveTextContent("Home");
    expect(screen.getByTestId("payment-exceptions-description").textContent).toBe("Các khoản thu cần xem xét đã gắn với lượt thanh toán của cơ sở.");
    expect(screen.getByTestId("payment-exceptions-description").tagName).toBe("P");
    expect(DESCRIPTION).toBe("Các khoản thu cần xem xét đã gắn với lượt thanh toán của cơ sở.");
  });

  it("the screen on its own renders no heading of its own", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByTestId("payment-exception-row");
    expect(screen.queryAllByRole("heading")).toHaveLength(0);
  });
});

describe("what a failure says", () => {
  it("401 ends the session: the gate goes to sign-in and no row is kept", async () => {
    vi.mocked(readPaymentExceptions).mockResolvedValue({ kind: "unauthenticated" });
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(router.replace).toHaveBeenCalledWith("/signin?returnTo=%2Fpayment-exceptions"));
    expect(rows()).toHaveLength(0);
  });

  it("403 says so, re-reads `me`, and keeps no row", async () => {
    vi.mocked(readPaymentExceptions).mockResolvedValue({ kind: "denied" });
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-load-error")).toHaveTextContent(DENIED_MESSAGE);
    await waitFor(() => expect(fetchStaffSession).toHaveBeenCalledTimes(2));
    expect(rows()).toHaveLength(0);
  });

  it("403 on a Property, then `me` answers the same valid session: `me` is read, only the page's own refusal is shown (no general 'permission still valid' notice), the old rows do not return and the queue is not asked again", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByTestId("payment-exception-row");
    vi.mocked(readPaymentExceptions).mockResolvedValue({ kind: "denied" });
    expect(vi.mocked(fetchStaffSession)).toHaveBeenCalledTimes(1);
    const asked = vi.mocked(readPaymentExceptions).mock.calls.length;

    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p2");

    expect(await screen.findByTestId("website-load-error")).toHaveTextContent(DENIED_MESSAGE);
    await waitFor(() => expect(fetchStaffSession).toHaveBeenCalledTimes(2)); // `me` is still re-read
    await new Promise((resolve) => setTimeout(resolve, 60));
    expect(screen.queryByTestId("website-notice")).toBeNull();
    expect(document.body.textContent).not.toMatch(/vẫn còn hiệu lực/);
    expect(screen.getByTestId("website-load-error")).toHaveTextContent(DENIED_MESSAGE); // the Property's deny state stays
    expect(rows()).toHaveLength(0);
    expect(screen.queryByText("charge-1")).toBeNull();
    expect(vi.mocked(readPaymentExceptions).mock.calls.length).toBe(asked + 1); // the one 403 request, no second GET for it
    expect(screen.getByTestId("payment-exceptions-property")).toHaveValue("p2"); // the session itself is intact
  });

  it("403 when `me` shows the session lost its membership: the gate still closes the page (unchanged)", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByTestId("payment-exception-row");
    vi.mocked(readPaymentExceptions).mockResolvedValue({ kind: "denied" });
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...STAFF, memberships: [] } });

    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p2");

    expect(await screen.findByTestId("website-no-permission")).toBeInTheDocument();
    expect(rows()).toHaveLength(0);
  });

  it("contrast: any other gate caller keeps the general notice after a 403 with a still-valid session; only the opt-in page drops it", async () => {
    function Deny() {
      const host = useWebsiteHost();
      return <button type="button" data-testid="deny" onClick={() => void host.onDenied()}>deny</button>;
    }
    render(<WebsiteAccessGate returnTo="/arrivals" rule={{ isAllowed: () => true, noPermission: "x", signInPrompt: "y" }}><Deny /></WebsiteAccessGate>);
    await userEvent.click(await screen.findByTestId("deny"));
    expect(await screen.findByTestId("website-notice")).toHaveTextContent("dù quyền của bạn vẫn còn hiệu lực");
    cleanup();
    render(<WebsiteAccessGate returnTo="/payment-exceptions" quietStillValid rule={{ isAllowed: () => true, noPermission: "x", signInPrompt: "y" }}><Deny /></WebsiteAccessGate>);
    await userEvent.click(await screen.findByTestId("deny"));
    await waitFor(() => expect(fetchStaffSession).toHaveBeenCalledTimes(4)); // two mounts, two denials
    await new Promise((resolve) => setTimeout(resolve, 60));
    expect(screen.queryByTestId("website-notice")).toBeNull();
  });

  it("404 is one generic sentence that gives no reason and no Retry, and drops what was shown before", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByTestId("payment-exception-row");
    vi.mocked(readPaymentExceptions).mockResolvedValue(refused404);

    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p2");

    const note = await screen.findByTestId("payment-exceptions-unavailable");
    expect(note).toHaveTextContent(UNAVAILABLE_MESSAGE);
    expect(document.body.textContent).not.toMatch(/pilot|7f3|danh sách cho phép|allowlist|không tồn tại|chưa bật/i);
    expect(within(note).queryByRole("button")).toBeNull();
    expect(rows()).toHaveLength(0);
  });

  it("a lost answer is an error with Retry; Retry sends exactly one more request, on the user's action only", async () => {
    vi.mocked(readPaymentExceptions).mockResolvedValueOnce({ kind: "network", message: "Không kết nối được tới máy chủ Admin." });
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-load-error")).toHaveTextContent("Không kết nối được");
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(readPaymentExceptions).toHaveBeenCalledTimes(1);

    await userEvent.click(screen.getByText("Thử lại"));

    expect(await screen.findByTestId("payment-exception-row")).toBeInTheDocument();
    expect(readPaymentExceptions).toHaveBeenCalledTimes(2);
  });

  it("a bad answer is an error, never an empty list", async () => {
    vi.mocked(readPaymentExceptions).mockResolvedValue({ kind: "invalid-response", message: "Không đọc được câu trả lời của máy chủ Admin." });
    render(<PaymentExceptionsScreen />);
    expect(await screen.findByTestId("website-load-error")).toHaveTextContent("Không đọc được");
    expect(screen.queryByTestId("payment-exceptions-empty")).toBeNull();
  });
});

describe("scope: the list belongs to one staff member, one property and one request", () => {
  it("switching Property: the old rows go at once, the old request is aborted, and its late answer never overwrites the new one even when the transport ignores the abort", async () => {
    const slowA = deferred<Answer>();
    const slowB = deferred<Answer>();
    let signalA: AbortSignal | undefined;
    vi.mocked(readPaymentExceptions).mockImplementation((propertyId, signal) => {
      if (propertyId === "p1") {
        signalA = signal;
        return slowA.promise; // the mock never rejects on abort: a transport that ignores it
      }
      return slowB.promise;
    });
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(signalA).toBeDefined());

    await userEvent.selectOptions(await screen.findByTestId("payment-exceptions-property"), "p2");

    expect(signalA!.aborted).toBe(true);
    expect(rows()).toHaveLength(0);
    expect(readPaymentExceptions).toHaveBeenLastCalledWith("p2", expect.any(AbortSignal));
    slowB.resolve(ok(page([item({ chargeId: "garden-charge" })])));
    expect(await screen.findByText("garden-charge")).toBeInTheDocument();
    slowA.resolve(ok(page([item({ chargeId: "riverside-charge" })])));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.queryByText("riverside-charge")).toBeNull();
    expect(screen.getByTestId("payment-exceptions-list")).toHaveAttribute("data-property", "p2");
  });

  it("data of A is gone the moment B is selected, while B is still loading", async () => {
    render(<PaymentExceptionsScreen />);
    await screen.findByText("charge-1");
    const next = deferred<Answer>();
    vi.mocked(readPaymentExceptions).mockReturnValue(next.promise);

    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p2");

    expect(await screen.findByTestId("website-loading")).toBeInTheDocument();
    expect(screen.queryByText("charge-1")).toBeNull();
    next.resolve(ok(page([])));
  });

  it("a late answer after the user came back to the first Property is the new request's, not the old one's", async () => {
    const first = deferred<Answer>();
    const second = deferred<Answer>();
    const calls: AbortSignal[] = [];
    vi.mocked(readPaymentExceptions).mockImplementation((propertyId, signal) => {
      calls.push(signal!);
      return propertyId === "p1" ? (calls.length === 1 ? first.promise : second.promise) : Promise.resolve(ok(page([])));
    });
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(calls).toHaveLength(1));
    await userEvent.selectOptions(await screen.findByTestId("payment-exceptions-property"), "p2");
    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p1");
    await waitFor(() => expect(calls).toHaveLength(3));

    second.resolve(ok(page([item({ chargeId: "fresh" })])));
    expect(await screen.findByText("fresh")).toBeInTheDocument();
    first.resolve(ok(page([item({ chargeId: "stale" })])));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.queryByText("stale")).toBeNull();
    expect(calls[0].aborted).toBe(true);
  });

  it("a different Staff member arriving while the previous member's read is pending: that read is aborted, its late answer is dropped, and only the new session's result is shown", async () => {
    const slow = deferred<Answer>();
    let firstSignal: AbortSignal | undefined;
    vi.mocked(readPaymentExceptions).mockImplementation((propertyId, signal) => {
      if (propertyId === "p1") {
        firstSignal = signal;
        return slow.promise;
      }
      return Promise.resolve(ok(page([item({ chargeId: "staff-b-charge" })])));
    });
    function Probe() {
      const { refresh } = useStaffSession();
      return <button type="button" data-testid="probe-refresh" onClick={() => void refresh()}>probe</button>;
    }
    render(<StaffSessionProvider><Probe /><PaymentExceptionsScreen /></StaffSessionProvider>);
    await waitFor(() => expect(firstSignal).toBeDefined());
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: OTHER_STAFF });

    await userEvent.click(screen.getByTestId("probe-refresh"));

    expect(await screen.findByText("staff-b-charge")).toBeInTheDocument();
    expect(readPaymentExceptions).toHaveBeenLastCalledWith("p9", expect.any(AbortSignal));
    expect(firstSignal!.aborted).toBe(true);
    slow.resolve(ok(page([item({ chargeId: "staff-a-charge" })])));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByText("staff-a-charge")).toBeNull();
    expect(screen.getByTestId("payment-exceptions-list")).toHaveAttribute("data-property", "p9");
  });

  it("a different Staff member after a refused read is a new page: the previous member's rows are never shown to them", async () => {
    vi.mocked(readPaymentExceptions).mockImplementation(async (propertyId) => ok(page([item({ chargeId: propertyId === "p9" ? "staff-b-charge" : "staff-a-charge" })])));
    render(<PaymentExceptionsScreen />);
    await screen.findByText("staff-a-charge");
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: OTHER_STAFF });
    vi.mocked(readPaymentExceptions).mockResolvedValueOnce({ kind: "denied" });

    await userEvent.selectOptions(screen.getByTestId("payment-exceptions-property"), "p2");

    expect(await screen.findByText("staff-b-charge")).toBeInTheDocument();
    expect(screen.queryByText("staff-a-charge")).toBeNull();
  });

  it("a sign-out in progress drops the list at once and aborts it; a failed one reads the server again", async () => {
    const out = deferred<{ kind: "unconfirmed"; message: string }>();
    vi.mocked(staffLogout).mockReturnValue(out.promise);
    let signal: AbortSignal | undefined;
    vi.mocked(readPaymentExceptions).mockImplementation(async (_, s) => {
      signal = s;
      return ok(page([item({ chargeId: "mine" })]));
    });
    render(<PaymentExceptionsScreen />);
    await screen.findByText("mine");

    await userEvent.click(screen.getByText("Đăng xuất"));

    await waitFor(() => expect(screen.queryByText("mine")).toBeNull());
    expect(screen.queryByTestId("payment-exceptions-list")).toBeNull();
    expect(signal!.aborted).toBe(true);
    out.resolve({ kind: "unconfirmed", message: "Không xác nhận được việc đăng xuất." });
    expect(await screen.findByText("mine")).toBeInTheDocument();
    expect(readPaymentExceptions).toHaveBeenCalledTimes(2);
  });

  it("a completed sign-out while a read is held leaves no list, and the late answer is dropped", async () => {
    const slow = deferred<Answer>();
    let signal: AbortSignal | undefined;
    vi.mocked(readPaymentExceptions).mockImplementation((_, s) => {
      signal = s;
      return slow.promise;
    });
    vi.mocked(staffLogout).mockResolvedValue({ kind: "logged-out" });
    render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(signal).toBeDefined());

    await userEvent.click(screen.getByText("Đăng xuất"));

    expect(await screen.findByTestId("staff-session-required")).toBeInTheDocument();
    expect(signal!.aborted).toBe(true);
    slow.resolve(ok(page([item({ chargeId: "late-after-logout" })])));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(document.body.textContent).not.toContain("late-after-logout");
  });

  it("leaving the page aborts the read in flight, and a late answer after that changes nothing and logs nothing", async () => {
    const slow = deferred<Answer>();
    let signal: AbortSignal | undefined;
    vi.mocked(readPaymentExceptions).mockImplementation((_, s) => {
      signal = s;
      return slow.promise;
    });
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const view = render(<PaymentExceptionsScreen />);
    await waitFor(() => expect(signal).toBeDefined());

    view.unmount();
    expect(signal!.aborted).toBe(true);
    slow.resolve(ok(page([item()])));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(errors).not.toHaveBeenCalled();
    errors.mockRestore();
  });
});
