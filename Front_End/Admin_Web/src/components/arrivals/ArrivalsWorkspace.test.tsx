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
// PR12F: the request queue beside the list has its own tests (ArrivalRequestsPanel.test.tsx); here it only answers "nothing waiting" so these tests stay about the list.
vi.mock("@/lib/api/arrivalRequests", async (original) => ({ ...(await original<typeof import("@/lib/api/arrivalRequests")>()), readArrivalRequests: vi.fn(), decideArrivalRequest: vi.fn() }));
import { StaffSessionProvider, useStaffSession } from "@/components/auth/StaffSession";
import ArrivalsScreen from "./ArrivalsScreen";
import { dayBefore, showDate, showInZone } from "./ArrivalsWorkspace";
import { fetchStaffSession, staffLogout } from "@/lib/api/staff";
import { readArrivals } from "@/lib/api/arrivals";
import { readArrivalRequests } from "@/lib/api/arrivalRequests";

const membership = (propertyId: string, propertyName: string, role: "FrontDesk" | "Manager") => ({ propertyId, propertyName, timeZone: "Asia/Ho_Chi_Minh", role });
const DESK: StaffSession = {
  staffAccountId: "11111111-1111-1111-1111-111111111111", email: "desk@example.com", permissions: [],
  memberships: [membership("p1", "The BHA Riverside", "FrontDesk"), membership("p2", "The BHA Garden", "Manager")],
};
const OTHER_STAFF: StaffSession = { ...DESK, staffAccountId: "22222222-2222-2222-2222-222222222222", email: "other@example.com", memberships: [membership("p9", "Elsewhere", "Manager")] };

const item = (patch: Partial<ArrivalItem> = {}): ArrivalItem => ({
  reservationId: "r1", confirmationNumber: "BHA-1", guestDisplayName: "Nguyen Van A", checkIn: "2026-07-26", checkOut: "2026-07-27",
  estimatedArrival: null, noShowDeadlineUtc: null, isNoShowDue: null, ...patch,
});
const list = (propertyId: string, items: ArrivalItem[], patch: Partial<ReservationArrivals> = {}): ReservationArrivals => ({
  propertyId, localDate: "2026-07-26", timeZoneId: "Asia/Ho_Chi_Minh", items, ...patch,
});

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: DESK });
  vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(list(propertyId, [item()])));
  vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok({ propertyId, items: [], nextCursor: null }));
});
afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
});

const rows = () => screen.queryAllByTestId("arrival-row");

describe("access: nothing is asked before the gate says so", () => {
  it("sends nothing for an account with no FrontDesk or Manager membership", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...DESK, memberships: [] } });
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-no-permission")).toHaveTextContent("không có vai trò");
    expect(readArrivals).not.toHaveBeenCalled();
  });

  it("sends nothing without a session, and goes to sign-in for this page", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "unauthenticated" });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(router.replace).toHaveBeenCalledWith("/signin?returnTo=%2Farrivals"));
    expect(readArrivals).not.toHaveBeenCalled();
  });

  it("sends nothing while the session check is pending or failed", async () => {
    const pending = deferred<{ kind: "unauthenticated" }>();
    vi.mocked(fetchStaffSession).mockReturnValue(pending.promise);
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("staff-session-checking")).toBeInTheDocument();
    expect(readArrivals).not.toHaveBeenCalled();
    cleanup();
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "error", message: "Không kiểm tra được phiên." });
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("staff-session-error")).toBeInTheDocument();
    expect(readArrivals).not.toHaveBeenCalled();
  });

  it("sends nothing in LocalGate or with a bad access-mode setting", async () => {
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-needs-staff-mode")).toBeInTheDocument();
    cleanup();
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "nonsense");
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-config-error")).toBeInTheDocument();
    expect(readArrivals).not.toHaveBeenCalled();
    expect(fetchStaffSession).not.toHaveBeenCalled();
  });

  it("reads the first membership's property with an abort signal and offers every FrontDesk or Manager membership, trusting the server for the pilot", async () => {
    render(<ArrivalsScreen />);
    const select = await screen.findByTestId("arrivals-property");
    expect(within(select).getAllByRole("option").map((o) => o.textContent)).toEqual(["The BHA Riverside", "The BHA Garden"]);
    await waitFor(() => expect(readArrivals).toHaveBeenCalledWith("p1", expect.any(AbortSignal)));
    expect(readArrivals).toHaveBeenCalledTimes(1);
  });
});

describe("what a failure says", () => {
  it.each([
    ["403", { kind: "denied" as const }, /không có quyền xem danh sách khách đến/],
    ["404", { kind: "refused" as const, status: 404, code: null, field: null, detail: "x" }, /chưa khả dụng tại cơ sở này/],
    ["network", { kind: "network" as const, message: "Không kết nối được tới máy chủ Admin." }, /Không kết nối được/],
    ["a bad answer", { kind: "invalid-response" as const, message: "Không đọc được câu trả lời của máy chủ Admin." }, /Không đọc được/],
  ])("%s is an error with Retry, never an empty list", async (_, result, text) => {
    vi.mocked(readArrivals).mockResolvedValue(result);
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-load-error")).toHaveTextContent(text);
    expect(screen.queryByTestId("arrivals-empty")).toBeNull();
    expect(screen.queryByTestId("arrivals-list")).toBeNull();
    expect(rows()).toHaveLength(0);
  });

  it("a 401 ends the session through the Staff session mechanism: the page asks to sign in again and keeps nothing", async () => {
    vi.mocked(readArrivals).mockResolvedValueOnce(ok(list("p1", [item()])));
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");
    vi.mocked(readArrivals).mockResolvedValue({ kind: "unauthenticated" });

    await userEvent.click(screen.getByTestId("arrivals-refresh"));

    expect(await screen.findByTestId("staff-session-required")).toHaveTextContent("Phiên đăng nhập Staff của bạn đã kết thúc");
    expect(screen.queryByTestId("arrivals-list")).toBeNull();
    expect(document.body.textContent).not.toContain("Nguyen Van A");
    expect(screen.getByText("Đăng nhập").closest("a")).toHaveAttribute("href", "/signin?returnTo=%2Farrivals");
  });

  it("a 403 drops the list, says the permission is missing, and re-reads the session like every other Staff page", async () => {
    vi.mocked(readArrivals).mockResolvedValueOnce(ok(list("p1", [item()])));
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");
    const sessionReads = vi.mocked(fetchStaffSession).mock.calls.length;
    vi.mocked(readArrivals).mockResolvedValue({ kind: "denied" });

    await userEvent.click(screen.getByTestId("arrivals-refresh"));

    expect(await screen.findByTestId("website-load-error")).toHaveTextContent("không có quyền");
    expect(document.body.textContent).not.toContain("Nguyen Van A");
    await waitFor(() => expect(vi.mocked(fetchStaffSession).mock.calls.length).toBeGreaterThan(sessionReads));
  });

  it("an answer that names another property, or a wrong shape, is an error and never shown", async () => {
    vi.mocked(readArrivals).mockResolvedValue(ok(list("p2", [item({ guestDisplayName: "Someone Else" })])));
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-load-error")).toHaveTextContent("cơ sở khác");
    expect(document.body.textContent).not.toContain("Someone Else");
  });
});

describe("what it shows", () => {
  it("groups by the server's local date, today then yesterday, with the stored times and the property's clock for the deadline", async () => {
    vi.mocked(readArrivals).mockResolvedValue(ok(list("p1", [
      item({ reservationId: "y", guestDisplayName: "Yesterday Guest", confirmationNumber: "BHA-Y", checkIn: "2026-07-25", checkOut: "2026-07-26", isNoShowDue: true, noShowDeadlineUtc: "2026-07-25T15:00:00+00:00",
        estimatedArrival: { date: "2026-07-25", time: "09:30", timeZoneId: "Asia/Tokyo" } }),
      item({ reservationId: "t", guestDisplayName: "Today Guest", confirmationNumber: "BHA-T", isNoShowDue: false, noShowDeadlineUtc: "2026-07-26T15:00:00+00:00" }),
      item({ reservationId: "n", guestDisplayName: "No Monitor", confirmationNumber: "BHA-N" }),
    ])));
    render(<ArrivalsScreen />);

    const today = within(await screen.findByTestId("arrivals-group-today"));
    const yesterday = within(screen.getByTestId("arrivals-group-yesterday"));
    expect(screen.getByTestId("arrivals-group-today")).toHaveTextContent("Hôm nay · 26/07/2026");
    expect(screen.getByTestId("arrivals-group-yesterday")).toHaveTextContent("Hôm qua · 25/07/2026");
    expect(today.getAllByTestId("arrival-guest").map((n) => n.textContent)).toEqual(["Today Guest", "No Monitor"]);
    expect(yesterday.getAllByTestId("arrival-guest").map((n) => n.textContent)).toEqual(["Yesterday Guest"]);
    expect(screen.getByTestId("arrivals-local-date")).toHaveTextContent("The BHA Riverside · ngày địa phương 26/07/2026 (Asia/Ho_Chi_Minh)");

    const y = within(yesterday.getByTestId("arrival-row"));
    expect(y.getByTestId("arrival-confirmation")).toHaveTextContent("BHA-Y");
    expect(y.getByTestId("arrival-stay")).toHaveTextContent("25/07/2026 → 26/07/2026");
    expect(y.getByTestId("arrival-eta")).toHaveTextContent("09:30 ngày 25/07/2026 (Asia/Tokyo)"); // the stored time and zone, not converted
    expect(y.getByTestId("arrival-due")).toHaveTextContent("Đến hạn kiểm tra");
    expect(y.getByTestId("arrival-deadline")).toHaveTextContent("Hạn: 22:00 25/07/2026 (Asia/Ho_Chi_Minh)"); // 15:00Z on the property's UTC+7 clock
    const [t, n] = today.getAllByTestId("arrival-row").map((r) => within(r));
    expect(t.getByTestId("arrival-due")).toHaveTextContent("Chưa đến hạn");
    expect(t.getByTestId("arrival-eta")).toHaveTextContent("Chưa khai");
    expect(n.getByTestId("arrival-due")).toHaveTextContent("Theo dõi no-show chưa bật");
    expect(n.queryByTestId("arrival-deadline")).toBeNull();
  });

  it("does not use the browser's clock: the same answer groups the same whatever 'now' is", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date("2030-01-01T00:00:00Z"));
    try {
      render(<ArrivalsScreen />);
      expect(await within(await screen.findByTestId("arrivals-group-today")).findByTestId("arrival-row")).toBeInTheDocument();
      expect(screen.getByTestId("arrivals-group-yesterday-empty")).toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  });

  it("keeps a row the server sent outside today and yesterday (in its own group) instead of dropping it", async () => {
    vi.mocked(readArrivals).mockResolvedValue(ok(list("p1", [item({ checkIn: "2026-07-20", checkOut: "2026-07-21", guestDisplayName: "Old Guest" })])));
    render(<ArrivalsScreen />);
    expect(within(await screen.findByTestId("arrivals-group-other")).getByTestId("arrival-guest")).toHaveTextContent("Old Guest");
  });

  it("an empty answer says there is nobody, and a loading state shows first", async () => {
    const pending = deferred<ReturnType<typeof ok<ReservationArrivals>>>();
    vi.mocked(readArrivals).mockReturnValue(pending.promise);
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("website-loading")).toBeInTheDocument();
    pending.resolve(ok(list("p1", [])));
    expect(await screen.findByTestId("arrivals-empty")).toHaveTextContent("Không có đơn nào");
    expect(rows()).toHaveLength(0);
  });

  it("has no action beyond refreshing: no check-in, no-show, cancel, extend or charge, and nothing stored or logged", async () => {
    const logs = [vi.spyOn(console, "log"), vi.spyOn(console, "warn"), vi.spyOn(console, "error"), vi.spyOn(console, "info")].map((spy) => spy.mockImplementation(() => undefined));
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");

    const names = screen.getAllByRole("button").map((b) => b.textContent);
    expect(names).toEqual(expect.arrayContaining(["Làm mới"]));
    for (const name of names) expect(name).not.toMatch(/nhận phòng|check-in|no-show|hủy|gia hạn|thu|nhắc/i);
    expect(screen.queryByRole("link", { name: /nhận phòng|check-in/i })).toBeNull();
    expect(JSON.stringify({ ...sessionStorage, ...localStorage })).not.toContain("Nguyen Van A");
    for (const spy of logs) expect(JSON.stringify(spy.mock.calls)).not.toContain("Nguyen Van A");
    vi.restoreAllMocks();
  });
});

describe("refresh and retry", () => {
  it("Làm mới empties the list while it reads and shows only the new answer; no polling", async () => {
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");
    const next = deferred<ReturnType<typeof ok<ReservationArrivals>>>();
    vi.mocked(readArrivals).mockReturnValue(next.promise);

    await userEvent.click(screen.getByTestId("arrivals-refresh"));

    expect(await screen.findByTestId("website-loading")).toBeInTheDocument();
    expect(rows()).toHaveLength(0); // the old list is not kept as the current answer
    next.resolve(ok(list("p1", [item({ guestDisplayName: "Fresh Guest" })])));
    expect(await screen.findByText("Fresh Guest")).toBeInTheDocument();
    expect(readArrivals).toHaveBeenCalledTimes(2);
  });

  it("a failed refresh leaves an error, not the old table; Thử lại reads again", async () => {
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");
    vi.mocked(readArrivals).mockResolvedValueOnce({ kind: "network", message: "Không kết nối được tới máy chủ Admin." });

    await userEvent.click(screen.getByTestId("arrivals-refresh"));

    expect(await screen.findByTestId("website-load-error")).toBeInTheDocument();
    expect(rows()).toHaveLength(0);
    vi.mocked(readArrivals).mockResolvedValue(ok(list("p1", [item({ guestDisplayName: "Back Again" })])));
    await userEvent.click(screen.getByText("Thử lại"));
    expect(await screen.findByText("Back Again")).toBeInTheDocument();
  });
});

describe("scope: the list belongs to one staff member, one property and one request", () => {
  it("a late answer for the property just left is never shown, even after its request was aborted", async () => {
    const slow = deferred<ReturnType<typeof ok<ReservationArrivals>>>();
    let firstSignal: AbortSignal | undefined;
    vi.mocked(readArrivals).mockImplementation((propertyId, signal) => {
      if (propertyId === "p1") {
        firstSignal = signal;
        return slow.promise;
      }
      return Promise.resolve(ok(list(propertyId, [item({ guestDisplayName: "Garden Guest" })])));
    });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(firstSignal).toBeDefined());

    await userEvent.selectOptions(await screen.findByTestId("arrivals-property"), "p2");
    expect(await screen.findByText("Garden Guest")).toBeInTheDocument();
    expect(firstSignal!.aborted).toBe(true);
    slow.resolve(ok(list("p1", [item({ guestDisplayName: "Riverside Guest" })])));
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(screen.queryByText("Riverside Guest")).toBeNull();
    expect(screen.getByTestId("arrivals-list")).toHaveAttribute("data-property", "p2");
    expect(screen.getByTestId("arrivals-local-date")).toHaveTextContent("The BHA Garden");
  });

  it("switching property empties the list at once: the old property's rows are gone while the new one loads", async () => {
    const next = deferred<ReturnType<typeof ok<ReservationArrivals>>>();
    render(<ArrivalsScreen />);
    await screen.findByTestId("arrival-row");
    vi.mocked(readArrivals).mockReturnValue(next.promise);

    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");

    expect(await screen.findByTestId("website-loading")).toBeInTheDocument();
    expect(rows()).toHaveLength(0);
    expect(readArrivals).toHaveBeenLastCalledWith("p2", expect.any(AbortSignal));
    next.resolve(ok(list("p2", [])));
  });

  it("a different Staff member is a new page: the previous member's list is never shown to them", async () => {
    vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(list(propertyId, [item({ guestDisplayName: propertyId === "p9" ? "Staff B Guest" : "Staff A Guest" })])));
    render(<ArrivalsScreen />);
    await screen.findByText("Staff A Guest");
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: OTHER_STAFF });
    vi.mocked(readArrivals).mockResolvedValueOnce({ kind: "denied" }); // the next read is refused, which re-reads `me`: it now answers another account

    await userEvent.click(screen.getByTestId("arrivals-refresh"));

    expect(await screen.findByText("Staff B Guest")).toBeInTheDocument();
    expect(screen.queryByText("Staff A Guest")).toBeNull();
    expect(readArrivals).toHaveBeenLastCalledWith("p9", expect.any(AbortSignal));
  });

  it("a different Staff member arriving while the previous member's read is still pending: that read is aborted and its late answer is never shown", async () => {
    const slow = deferred<ReturnType<typeof ok<ReservationArrivals>>>();
    let firstSignal: AbortSignal | undefined;
    vi.mocked(readArrivals).mockImplementation((propertyId, signal) => {
      if (propertyId === "p1") {
        firstSignal = signal;
        return slow.promise;
      }
      return Promise.resolve(ok(list(propertyId, [item({ guestDisplayName: "Staff B Guest" })])));
    });
    // The shell's own session (the gate reuses it), with a probe that re-reads `me` the way a 403 or a focus check would.
    function Probe() {
      const { refresh } = useStaffSession();
      return <button type="button" data-testid="probe-refresh" onClick={() => void refresh()}>probe</button>;
    }
    render(<StaffSessionProvider><Probe /><ArrivalsScreen /></StaffSessionProvider>);
    await waitFor(() => expect(firstSignal).toBeDefined());
    expect(screen.getByTestId("website-loading")).toBeInTheDocument();
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: OTHER_STAFF });

    await userEvent.click(screen.getByTestId("probe-refresh"));

    expect(await screen.findByText("Staff B Guest")).toBeInTheDocument();
    expect(readArrivals).toHaveBeenLastCalledWith("p9", expect.any(AbortSignal));
    expect(firstSignal!.aborted).toBe(true);
    slow.resolve(ok(list("p1", [item({ guestDisplayName: "Staff A Guest" })])));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByText("Staff A Guest")).toBeNull();
    expect(screen.getByTestId("arrivals-list")).toHaveAttribute("data-property", "p9");
  });

  it("a sign-out in progress drops the list at once; a failed one reads the server again", async () => {
    const out = deferred<{ kind: "unconfirmed"; message: string }>();
    vi.mocked(staffLogout).mockReturnValue(out.promise);
    render(<ArrivalsScreen />);
    await screen.findByText("Nguyen Van A");

    await userEvent.click(screen.getByText("Đăng xuất"));

    await waitFor(() => expect(screen.queryByText("Nguyen Van A")).toBeNull());
    expect(screen.queryByTestId("arrivals-list")).toBeNull();
    out.resolve({ kind: "unconfirmed", message: "Không xác nhận được việc đăng xuất." });
    expect(await screen.findByText("Nguyen Van A")).toBeInTheDocument(); // still signed in, so a fresh read is shown
    expect(readArrivals).toHaveBeenCalledTimes(2);
  });

  it("a completed sign-out leaves no list", async () => {
    vi.mocked(staffLogout).mockResolvedValue({ kind: "logged-out" });
    render(<ArrivalsScreen />);
    await screen.findByText("Nguyen Van A");

    await userEvent.click(screen.getByText("Đăng xuất"));

    expect(await screen.findByTestId("staff-session-required")).toBeInTheDocument();
    expect(document.body.textContent).not.toContain("Nguyen Van A");
  });

  it("leaving the page aborts the read in flight", async () => {
    let signal: AbortSignal | undefined;
    vi.mocked(readArrivals).mockImplementation((_, s) => {
      signal = s;
      return new Promise(() => undefined);
    });
    const view = render(<ArrivalsScreen />);
    await waitFor(() => expect(signal).toBeDefined());

    view.unmount();

    expect(signal!.aborted).toBe(true);
  });
});

describe("date helpers", () => {
  it("shows date-only values as text and finds the day before without the browser's zone", () => {
    expect(showDate("2026-07-26")).toBe("26/07/2026");
    expect(dayBefore("2026-03-01")).toBe("2026-02-28");
    expect(dayBefore("2027-01-01")).toBe("2026-12-31");
  });

  it("puts a UTC instant on the property's clock and says UTC when the zone is unknown", () => {
    expect(showInZone("2026-07-26T15:00:00+00:00", "Asia/Ho_Chi_Minh")).toBe("22:00 26/07/2026");
    expect(showInZone("2026-07-26T18:30:00Z", "Asia/Ho_Chi_Minh")).toBe("01:30 27/07/2026"); // past midnight there
    expect(showInZone("2026-07-26T15:00:00Z", "Not/AZone")).toBe("2026-07-26T15:00:00Z (UTC)");
  });
});
