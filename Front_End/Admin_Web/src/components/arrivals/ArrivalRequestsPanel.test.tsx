/**
 * BHA-CHECKOUT-001-PR12F: the "Yêu cầu giờ đến" queue and the Manager's decision, through the real Staff gate with `me` and the two clients mocked.
 */
import React from "react";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { deferred, ok } from "@/components/website/websiteTestUtils";
import type { StaffSession } from "@/lib/api/staff";
import type { ArrivalRequestItem, ArrivalRequestPage } from "@/lib/api/arrivalRequests";

const router = { push: vi.fn(), replace: vi.fn() };
// Lets one test make the gate refuse the write slot (as another write or a sign-out in progress would) without changing anything else.
const slot = vi.hoisted(() => ({ refused: false }));
vi.mock("@/components/website/WebsiteAccessGate", async (original) => {
  const real = await original<typeof import("@/components/website/WebsiteAccessGate")>();
  return { ...real, useWebsiteHost: () => { const host = real.useWebsiteHost(); return slot.refused ? { ...host, beginWrite: () => false } : host; } };
});
vi.mock("next/navigation", () => ({ useRouter: () => router }));
vi.mock("@/lib/api/staff", async (original) => ({ ...(await original<typeof import("@/lib/api/staff")>()), fetchStaffSession: vi.fn(), staffLogout: vi.fn() }));
vi.mock("@/lib/api/arrivals", async (original) => ({ ...(await original<typeof import("@/lib/api/arrivals")>()), readArrivals: vi.fn() }));
vi.mock("@/lib/api/arrivalRequests", async (original) => ({ ...(await original<typeof import("@/lib/api/arrivalRequests")>()), readArrivalRequests: vi.fn(), decideArrivalRequest: vi.fn() }));
import { StaffSessionProvider, useStaffSession } from "@/components/auth/StaffSession";
import ArrivalsScreen from "./ArrivalsScreen";
import { fetchStaffSession, staffLogout } from "@/lib/api/staff";
import { readArrivals } from "@/lib/api/arrivals";
import { decideArrivalRequest, readArrivalRequests } from "@/lib/api/arrivalRequests";

const membership = (propertyId: string, propertyName: string, role: "FrontDesk" | "Manager") => ({ propertyId, propertyName, timeZone: "Asia/Ho_Chi_Minh", role });
const session = (staffAccountId: string, email: string, memberships: ReturnType<typeof membership>[]): StaffSession => ({ staffAccountId, email, permissions: [], memberships });
const MANAGER = session("11111111-1111-1111-1111-111111111111", "manager@example.com", [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "FrontDesk")]);
const DESK = session("11111111-1111-1111-1111-111111111111", "desk@example.com", [membership("p1", "The BHA Riverside", "FrontDesk")]);
const OTHER_STAFF = session("22222222-2222-2222-2222-222222222222", "other@example.com", [membership("p9", "Elsewhere", "Manager")]);

const request = (id: string, patch: Partial<ArrivalRequestItem> = {}): ArrivalRequestItem => ({
  requestId: id, reservationId: `res-${id}`, kind: "AfterHoursArrival", status: "Pending", arrivalDate: "2026-12-20", arrivalTime: "23:30", timeZoneId: "Asia/Ho_Chi_Minh",
  arrivalAtUtc: "2026-12-20T16:30:00+00:00", submittedAtUtc: "2026-12-19T03:00:00+00:00", ...patch,
});
const page = (propertyId: string, items: ArrivalRequestItem[], nextCursor: ArrivalRequestPage["nextCursor"] = null): ArrivalRequestPage => ({ propertyId, items, nextCursor });
const decision = (id: string, patch: Record<string, unknown> = {}) => ({
  requestId: id, reservationId: `res-${id}`, status: "Approved" as const, decidedAtUtc: "2026-12-20T10:00:00+00:00", noShowDeadlineUtc: "2026-12-20T16:30:00+00:00", replayed: false, ...patch,
});
const arrivals = (propertyId: string) => ({ propertyId, localDate: "2026-12-20", timeZoneId: "Asia/Ho_Chi_Minh", items: [] });

beforeEach(() => {
  slot.refused = false;
  vi.resetAllMocks();
  sessionStorage.clear();
  localStorage.clear();
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MANAGER });
  vi.mocked(readArrivals).mockImplementation(async (propertyId) => ok(arrivals(propertyId)));
  vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok(page(propertyId, [request("a1"), request("e1", { kind: "EarlyCheckIn", arrivalTime: "09:00", arrivalAtUtc: "2026-12-20T02:00:00+00:00" })])));
});
afterEach(() => {
  cleanup();
  vi.unstubAllEnvs();
});

const rows = () => screen.queryAllByTestId("arrival-request-row");
const rowOf = (id: string) => rows().find((r) => r.getAttribute("data-request") === id)!;
const open = async (id: string, action: "Duyệt" | "Từ chối") => {
  await userEvent.click(within(rowOf(id)).getByRole("button", { name: action }));
  return screen.findByTestId("arrival-request-dialog");
};
const confirm = () => userEvent.click(within(screen.getByTestId("arrival-request-confirm")).getByRole("button"));

describe("access: the queue is asked for only by a confirmed FrontDesk or Manager session", () => {
  it("sends nothing without a session, without a membership, while checking, or in LocalGate", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "unauthenticated" });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(router.replace).toHaveBeenCalled());
    cleanup();
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...DESK, memberships: [] } });
    render(<ArrivalsScreen />);
    await screen.findByTestId("website-no-permission");
    cleanup();
    const pending = deferred<{ kind: "unauthenticated" }>();
    vi.mocked(fetchStaffSession).mockReturnValue(pending.promise);
    render(<ArrivalsScreen />);
    await screen.findByTestId("staff-session-checking");
    cleanup();
    vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "LocalGate");
    render(<ArrivalsScreen />);
    await screen.findByTestId("website-needs-staff-mode");
    expect(readArrivalRequests).not.toHaveBeenCalled();
    expect(decideArrivalRequest).not.toHaveBeenCalled();
  });

  it("reads the first page of the chosen property only, with an abort signal and no cursor", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    expect(readArrivalRequests).toHaveBeenCalledTimes(1);
    expect(readArrivalRequests).toHaveBeenCalledWith("p1", undefined, expect.any(AbortSignal));
  });
});

describe("what the queue shows, and who may act", () => {
  it("shows the kind, the stored wall time with its zone and 'Đã nhận yêu cầu' — nothing about the guest", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    expect(within(rowOf("a1")).getByTestId("arrival-request-kind")).toHaveTextContent("Đến ngoài giờ");
    expect(within(rowOf("a1")).getByTestId("arrival-request-time")).toHaveTextContent("23:30 ngày 20/12/2026 (Asia/Ho_Chi_Minh)");
    expect(within(rowOf("a1")).getByTestId("arrival-request-status")).toHaveTextContent("Đã nhận yêu cầu");
    expect(within(rowOf("e1")).getByTestId("arrival-request-kind")).toHaveTextContent("Nhận phòng sớm");
    expect(screen.getByTestId("arrival-requests").textContent).not.toMatch(/@|BHA-|Nguyen/);
  });

  it("a Manager of this property can decide an AfterHoursArrival; an EarlyCheckIn is read only", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    expect(within(rowOf("a1")).getByRole("button", { name: "Duyệt" })).toBeEnabled();
    expect(within(rowOf("a1")).getByRole("button", { name: "Từ chối" })).toBeEnabled();
    expect(within(rowOf("e1")).queryByRole("button")).toBeNull();
    expect(within(rowOf("e1")).getByTestId("arrival-request-readonly")).toBeInTheDocument();
  });

  it("a FrontDesk sees the same rows with no write action at all, and a Manager elsewhere is not a Manager here", async () => {
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: DESK });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    expect(screen.queryByRole("button", { name: /Duyệt|Từ chối/ })).toBeNull();
    expect(screen.getAllByTestId("arrival-request-readonly")).toHaveLength(2);
    cleanup();
    // Manager at p1, FrontDesk at p2: switching to p2 removes the buttons.
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: MANAGER });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    expect(screen.getAllByRole("button", { name: "Duyệt" })).toHaveLength(1);
    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
    await waitFor(() => expect(screen.getByTestId("arrival-requests")).toHaveAttribute("data-property", "p2"));
    await screen.findAllByTestId("arrival-request-row");
    expect(screen.queryByRole("button", { name: /Duyệt|Từ chối/ })).toBeNull();
    expect(decideArrivalRequest).not.toHaveBeenCalled();
  });

  it("an empty answer says nothing is waiting, apart from a failure", async () => {
    vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok(page(propertyId, [])));
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("arrival-requests-empty")).toBeInTheDocument();
  });
});

describe("failures of the queue, kept apart from the Arrivals list", () => {
  it.each([
    ["404 (gate off)", { kind: "refused" as const, status: 404, code: null, field: null, detail: "x" }, "arrival-requests-unavailable", /chưa khả dụng/],
    ["403", { kind: "denied" as const }, "arrival-requests-error", /không có quyền xem yêu cầu giờ đến/],
    ["network", { kind: "network" as const, message: "Không kết nối được tới máy chủ Admin." }, "arrival-requests-error", /Không kết nối được/],
    ["a bad answer", { kind: "invalid-response" as const, message: "Không đọc được câu trả lời của máy chủ Admin." }, "arrival-requests-error", /Không đọc được/],
    ["a 5xx", { kind: "error" as const, status: 503, message: "Máy chủ Admin trả lời HTTP 503." }, "arrival-requests-error", /503/],
  ])("%s is its own state, never an empty queue, and the Arrivals list stays", async (_, result, testId, text) => {
    vi.mocked(readArrivalRequests).mockResolvedValue(result);
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId(testId)).toHaveTextContent(text);
    expect(screen.queryByTestId("arrival-requests-empty")).toBeNull();
    expect(rows()).toHaveLength(0);
    expect(await screen.findByTestId("arrivals-list")).toBeInTheDocument();
  });

  it("a 401 ends the session through the Staff mechanism and keeps nothing", async () => {
    vi.mocked(readArrivalRequests).mockResolvedValue({ kind: "unauthenticated" });
    vi.mocked(fetchStaffSession).mockResolvedValueOnce({ kind: "authenticated", session: MANAGER }).mockResolvedValue({ kind: "unauthenticated" });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(screen.queryByTestId("arrival-requests")).toBeNull());
    expect(await screen.findByTestId("staff-session-required")).toBeInTheDocument();
    expect(rows()).toHaveLength(0);
  });

  it("an answer for another property, or a queue that fails on retry, is never shown as rows; Thử lại reads again", async () => {
    vi.mocked(readArrivalRequests).mockResolvedValueOnce(ok(page("p-other", [request("x1")]))).mockResolvedValueOnce(ok(page("p1", [request("a1")])));
    render(<ArrivalsScreen />);
    expect(await screen.findByTestId("arrival-requests-error")).toHaveTextContent("cơ sở khác");
    expect(rows()).toHaveLength(0);
    await userEvent.click(within(screen.getByTestId("arrival-requests-error")).getByRole("button", { name: "Thử lại" }));
    expect(await screen.findAllByTestId("arrival-request-row")).toHaveLength(1);
  });
});

describe("paging and refreshing", () => {
  const cursor1 = { afterArrivalAtUtc: "2026-12-20T16:30:00.5+00:00", afterRequestId: "a2" };

  it("Tải thêm sends exactly the server's cursor pair, keeps the server's order and shows a request that came twice once", async () => {
    vi.mocked(readArrivalRequests)
      .mockResolvedValueOnce(ok(page("p1", [request("a1"), request("a2")], cursor1)))
      .mockResolvedValueOnce(ok(page("p1", [request("a2"), request("a3")], null)));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");

    await userEvent.click(within(screen.getByTestId("arrival-requests-more")).getByRole("button"));

    await waitFor(() => expect(rows()).toHaveLength(3));
    expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["a1", "a2", "a3"]);
    expect(readArrivalRequests).toHaveBeenLastCalledWith("p1", cursor1, expect.any(AbortSignal));
    expect(screen.queryByTestId("arrival-requests-more")).toBeNull(); // the last page: no cursor, no button
  });

  it("Làm mới starts again from the first page and shows only the new answer", async () => {
    vi.mocked(readArrivalRequests)
      .mockResolvedValueOnce(ok(page("p1", [request("a1"), request("a2")], cursor1)))
      .mockResolvedValueOnce(ok(page("p1", [request("b1")], null)));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");

    await userEvent.click(screen.getByTestId("arrival-requests-refresh"));

    await waitFor(() => expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["b1"]));
    expect(readArrivalRequests).toHaveBeenLastCalledWith("p1", undefined, expect.any(AbortSignal));
    expect(screen.queryByTestId("arrival-requests-more")).toBeNull();
  });

  it("a refresh while a page is loading drops that page's late answer", async () => {
    const slow = deferred<ReturnType<typeof ok<ArrivalRequestPage>>>();
    vi.mocked(readArrivalRequests)
      .mockResolvedValueOnce(ok(page("p1", [request("a1")], cursor1)))
      .mockReturnValueOnce(slow.promise)
      .mockResolvedValueOnce(ok(page("p1", [request("b1")], null)));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await userEvent.click(within(screen.getByTestId("arrival-requests-more")).getByRole("button"));
    await userEvent.click(screen.getByTestId("arrival-requests-refresh"));
    await waitFor(() => expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["b1"]));

    slow.resolve(ok(page("p1", [request("late")], null)));
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["b1"]);
  });

  it("a failed Tải thêm keeps the rows read so far and says why beside the button; a 403 drops them", async () => {
    vi.mocked(readArrivalRequests)
      .mockResolvedValueOnce(ok(page("p1", [request("a1")], cursor1)))
      .mockResolvedValueOnce({ kind: "network", message: "Không kết nối được tới máy chủ Admin." })
      .mockResolvedValueOnce({ kind: "denied" });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await userEvent.click(within(screen.getByTestId("arrival-requests-more")).getByRole("button"));
    expect(await screen.findByTestId("arrival-requests-more-error")).toHaveTextContent("Không kết nối được");
    expect(rows()).toHaveLength(1);

    await userEvent.click(within(screen.getByTestId("arrival-requests-more")).getByRole("button"));

    expect(await screen.findByTestId("arrival-requests-error")).toHaveTextContent("không có quyền");
    expect(rows()).toHaveLength(0);
  });

  it("does not poll", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await new Promise((resolve) => setTimeout(resolve, 60));
    expect(readArrivalRequests).toHaveBeenCalledTimes(1);
  });
});

describe("scope: the queue belongs to one staff member and one property", () => {
  it("switching property empties it at once, aborts the read and never shows the old property's late answer", async () => {
    const slow = deferred<ReturnType<typeof ok<ArrivalRequestPage>>>();
    let first: AbortSignal | undefined;
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...MANAGER, memberships: [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "Manager")] } });
    vi.mocked(readArrivalRequests).mockImplementation((propertyId, _cursor, signal) => {
      if (propertyId === "p1") {
        first = signal;
        return slow.promise;
      }
      return Promise.resolve(ok(page(propertyId, [request("g1")])));
    });
    render(<ArrivalsScreen />);
    await waitFor(() => expect(first).toBeDefined());

    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");

    expect((await screen.findAllByTestId("arrival-request-row")).map((r) => r.getAttribute("data-request"))).toEqual(["g1"]);
    expect(first!.aborted).toBe(true);
    slow.resolve(ok(page("p1", [request("stale")])));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["g1"]);
    expect(screen.getByTestId("arrival-requests")).toHaveAttribute("data-property", "p2");
  });

  it("a different Staff member arriving while the previous member's read is pending: that read is aborted and its late answer is never shown", async () => {
    const slow = deferred<ReturnType<typeof ok<ArrivalRequestPage>>>();
    let first: AbortSignal | undefined;
    vi.mocked(readArrivalRequests).mockImplementation((propertyId, _cursor, signal) => {
      if (propertyId === "p1") {
        first = signal;
        return slow.promise;
      }
      return Promise.resolve(ok(page(propertyId, [request("b-only")])));
    });
    function Probe() {
      const { refresh } = useStaffSession();
      return <button type="button" data-testid="probe-refresh" onClick={() => void refresh()}>probe</button>;
    }
    render(<StaffSessionProvider><Probe /><ArrivalsScreen /></StaffSessionProvider>);
    await waitFor(() => expect(first).toBeDefined());
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: OTHER_STAFF });

    await userEvent.click(screen.getByTestId("probe-refresh"));

    expect((await screen.findAllByTestId("arrival-request-row")).map((r) => r.getAttribute("data-request"))).toEqual(["b-only"]);
    expect(first!.aborted).toBe(true);
    slow.resolve(ok(page("p1", [request("a-late")])));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["b-only"]);
  });

  it("leaving the page aborts the read in flight, and a sign-out in progress drops the queue and its dialog", async () => {
    const slow = deferred<ReturnType<typeof ok<ArrivalRequestPage>>>();
    let signal: AbortSignal | undefined;
    vi.mocked(readArrivalRequests).mockImplementationOnce((_p, _c, s) => {
      signal = s;
      return slow.promise;
    });
    const { unmount } = render(<ArrivalsScreen />);
    await waitFor(() => expect(signal).toBeDefined());
    unmount();
    expect(signal!.aborted).toBe(true);
    cleanup();

    const out = deferred<{ kind: "unconfirmed"; message: string }>();
    vi.mocked(staffLogout).mockReturnValue(out.promise);
    vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok(page(propertyId, [request("a1")])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");

    await userEvent.click(screen.getByText("Đăng xuất"));

    await waitFor(() => expect(screen.queryByTestId("arrival-requests")).toBeNull());
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();
    expect(decideArrivalRequest).not.toHaveBeenCalled();
    out.resolve({ kind: "unconfirmed", message: "Không xác nhận được việc đăng xuất." });
  });
});

describe("the Manager's decision: dialog", () => {
  it("opening and closing the dialog (Hủy, Escape, the close button) sends nothing; it shows the proposed time and what Approve and Decline mean", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");

    await open("a1", "Duyệt");
    expect(screen.getByTestId("arrival-request-dialog-time")).toHaveTextContent("23:30 ngày 20/12/2026 (Asia/Ho_Chi_Minh)");
    expect(screen.getByTestId("arrival-request-dialog-effect")).toHaveTextContent(/không để hạn no-show của đơn sớm hơn giờ này/);
    expect(screen.getByTestId("arrival-request-dialog-effect")).toHaveTextContent(/không đổi giờ nhận phòng, giá hay phí/);
    await userEvent.click(within(screen.getByTestId("arrival-request-cancel")).getByRole("button"));
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();

    await open("a1", "Từ chối");
    expect(screen.getByTestId("arrival-request-dialog-effect")).toHaveTextContent(/Hạn no-show của đơn không đổi/);
    await userEvent.keyboard("{Escape}");
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();

    await open("a1", "Duyệt");
    await userEvent.click(screen.getByRole("button", { name: "" })); // the dialog's unnamed close (×) button
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();
    expect(decideArrivalRequest).not.toHaveBeenCalled();
  });
});

describe("the Manager's decision: one POST and what it says", () => {
  it("Approve sends exactly one POST for this property and request, shows the server's deadline, re-reads the queue from the first page and the Arrivals list", async () => {
    vi.mocked(decideArrivalRequest).mockResolvedValue(ok(decision("a1")));
    vi.mocked(readArrivalRequests).mockResolvedValueOnce(ok(page("p1", [request("a1")]))).mockResolvedValueOnce(ok(page("p1", [])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await screen.findByTestId("arrivals-list");
    expect(readArrivals).toHaveBeenCalledTimes(1);
    await open("a1", "Duyệt");

    await confirm();

    const outcome = await screen.findByTestId("arrival-request-outcome");
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
    expect(decideArrivalRequest).toHaveBeenCalledWith("p1", "a1", "Approve");
    expect(within(outcome).getByTestId("arrival-request-deadline")).toHaveTextContent("Hạn no-show tại thời điểm duyệt: 23:30 20/12/2026 (Asia/Ho_Chi_Minh) · 2026-12-20T16:30:00+00:00");
    expect(outcome.querySelector("[data-deadline-utc]")).toHaveAttribute("data-deadline-utc", "2026-12-20T16:30:00+00:00");
    await waitFor(() => expect(readArrivalRequests).toHaveBeenCalledTimes(2));
    expect(readArrivalRequests).toHaveBeenLastCalledWith("p1", undefined, expect.any(AbortSignal));
    await waitFor(() => expect(rows()).toHaveLength(0)); // a terminal request leaves through the server's own filter
    await waitFor(() => expect(readArrivals).toHaveBeenCalledTimes(2));
    expect(readArrivals).toHaveBeenLastCalledWith("p1", expect.any(AbortSignal));
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();
  });

  it("Decline sends Decline, says the deadline is unchanged, re-reads the queue and leaves the Arrivals list alone", async () => {
    vi.mocked(decideArrivalRequest).mockResolvedValue(ok(decision("a1", { status: "Declined", noShowDeadlineUtc: null })));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await screen.findByTestId("arrivals-list");
    await open("a1", "Từ chối");

    await confirm();

    const outcome = await screen.findByTestId("arrival-request-outcome");
    expect(decideArrivalRequest).toHaveBeenCalledWith("p1", "a1", "Decline");
    expect(outcome).toHaveTextContent("Đã từ chối");
    expect(outcome).toHaveTextContent("không đổi hạn no-show");
    await waitFor(() => expect(readArrivalRequests).toHaveBeenCalledTimes(2));
    expect(readArrivals).toHaveBeenCalledTimes(1);
  });

  it("a replay shows the original result and says nothing more was written", async () => {
    vi.mocked(decideArrivalRequest).mockResolvedValue(ok(decision("a1", { replayed: true, decidedAtUtc: "2026-12-19T09:00:00+00:00", noShowDeadlineUtc: "2026-12-20T17:00:00+00:00" })));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");

    await confirm();

    const outcome = await screen.findByTestId("arrival-request-outcome");
    expect(within(outcome).getByTestId("arrival-request-replayed")).toHaveTextContent("đã được ghi trước đó");
    expect(outcome.querySelector("[data-decided-at]")).toHaveAttribute("data-decided-at", "2026-12-19T09:00:00+00:00");
    expect(within(outcome).getByTestId("arrival-request-deadline")).toHaveTextContent("00:00 21/12/2026"); // the returned UTC deadline on the stored zone's clock
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("a replay's deadline is the one that applied at the decision, labelled so; the re-read Arrivals list shows the booking's different current one and neither overwrites the other", async () => {
    const stay = { reservationId: "res-a1", confirmationNumber: "BHA-1", guestDisplayName: "Guest", checkIn: "2026-12-20", checkOut: "2026-12-21", estimatedArrival: null, isNoShowDue: false };
    vi.mocked(readArrivals)
      .mockResolvedValueOnce(ok({ ...arrivals("p1"), items: [{ ...stay, noShowDeadlineUtc: "2026-12-20T17:00:00+00:00" }] }))
      .mockResolvedValue(ok({ ...arrivals("p1"), items: [{ ...stay, noShowDeadlineUtc: "2026-12-21T01:00:00+00:00" }] })); // lengthened since the original approval
    vi.mocked(decideArrivalRequest).mockResolvedValue(ok(decision("a1", { replayed: true, decidedAtUtc: "2026-12-19T09:00:00+00:00", noShowDeadlineUtc: "2026-12-20T17:00:00+00:00" })));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await screen.findByTestId("arrival-deadline");
    await open("a1", "Duyệt");

    await confirm();

    const outcome = await screen.findByTestId("arrival-request-outcome");
    await waitFor(() => expect(screen.getByTestId("arrival-deadline")).toHaveTextContent("Hạn: 08:00 21/12/2026")); // the list's own, current deadline (01:00Z)
    const original = within(outcome).getByTestId("arrival-request-deadline");
    expect(original).toHaveTextContent("Hạn no-show tại thời điểm duyệt: 00:00 21/12/2026 (Asia/Ho_Chi_Minh) · 2026-12-20T17:00:00+00:00"); // the original (17:00Z), not the newer one
    expect(original).not.toHaveTextContent(/hiện tại/);
    expect(original).not.toHaveTextContent("2026-12-21T01:00:00");
    expect(outcome).not.toHaveTextContent("08:00 21/12/2026");
    expect(readArrivals).toHaveBeenCalledTimes(2);
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("a double click sends one POST, and nothing else can be started while it is on the wire", async () => {
    const wire = deferred<ReturnType<typeof ok<ReturnType<typeof decision>>>>();
    vi.mocked(decideArrivalRequest).mockReturnValue(wire.promise);
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    const button = within(screen.getByTestId("arrival-request-confirm")).getByRole("button");

    await userEvent.dblClick(button);

    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
    expect(screen.getByText("Đăng xuất")).toBeDisabled(); // the gate's write slot is held
    expect(within(screen.getByTestId("arrival-request-cancel")).getByRole("button")).toBeDisabled();
    await userEvent.keyboard("{Escape}");
    expect(screen.getByTestId("arrival-request-dialog")).toBeInTheDocument(); // a request on the wire is never abandoned by closing
    wire.resolve(ok(decision("a1")));
    await screen.findByTestId("arrival-request-outcome");
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("when the gate refuses the write slot (another write, or a sign-out, is in progress) confirming sends nothing", async () => {
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    slot.refused = true;
    await userEvent.click(screen.getByRole("button", { name: "Hủy" })); // re-render so the panel sees the refusing host
    await open("a1", "Duyệt");

    await confirm();

    expect(decideArrivalRequest).not.toHaveBeenCalled();
    expect(screen.getByTestId("arrival-request-dialog")).toBeInTheDocument();
  });

  it("401 ends the session; 403 drops the queue and its buttons and re-checks the permission", async () => {
    vi.mocked(decideArrivalRequest).mockResolvedValueOnce({ kind: "unauthenticated" });
    vi.mocked(fetchStaffSession).mockResolvedValueOnce({ kind: "authenticated", session: MANAGER }).mockResolvedValue({ kind: "unauthenticated" });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    await confirm();
    expect(await screen.findByTestId("staff-session-required")).toBeInTheDocument();
    expect(rows()).toHaveLength(0);
    cleanup();

    vi.mocked(fetchStaffSession).mockReset().mockResolvedValue({ kind: "authenticated", session: MANAGER });
    vi.mocked(decideArrivalRequest).mockClear().mockResolvedValueOnce({ kind: "denied" });
    vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok(page(propertyId, [request("a1")])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    await confirm();
    expect(await screen.findByTestId("arrival-requests-error")).toHaveTextContent("không có quyền quyết định");
    expect(rows()).toHaveLength(0);
    expect(screen.queryByRole("button", { name: "Duyệt" })).toBeNull();
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it.each([
    [404, "arrival-request-gone"],
    [409, "arrival-request-gone"],
  ])("%s says the request is gone or changed, applied nothing, and reads the queue again", async (status, testId) => {
    vi.mocked(decideArrivalRequest).mockResolvedValue({ kind: "refused", status, code: null, field: null, detail: "x" });
    vi.mocked(readArrivalRequests).mockResolvedValueOnce(ok(page("p1", [request("a1")]))).mockResolvedValueOnce(ok(page("p1", [])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");

    await confirm();

    expect(await screen.findByTestId(testId)).toHaveTextContent("không còn khả dụng hoặc đã thay đổi");
    await waitFor(() => expect(readArrivalRequests).toHaveBeenCalledTimes(2));
    expect(screen.queryByTestId("arrival-request-outcome")).toBeNull();
    expect(readArrivals).toHaveBeenCalledTimes(1);
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("400 and 429 say nothing was written and do not re-read or retry", async () => {
    vi.mocked(decideArrivalRequest)
      .mockResolvedValueOnce({ kind: "refused", status: 400, code: null, field: null, detail: "x" })
      .mockResolvedValueOnce({ kind: "error", status: 429, message: "Máy chủ Admin từ chối yêu cầu (HTTP 429)." });
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    await confirm();
    expect(await screen.findByTestId("arrival-request-refused")).toHaveTextContent("Chưa có gì được ghi");
    await open("a1", "Duyệt");
    await confirm();
    expect(await screen.findByTestId("arrival-request-failed")).toHaveTextContent(/Quá nhiều yêu cầu.*Chưa có gì được ghi/);
    expect(decideArrivalRequest).toHaveBeenCalledTimes(2); // one per confirmation, never a retry
    expect(readArrivalRequests).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["no answer or a 5xx", { kind: "unverified" as const, message: "Máy chủ Admin không trả lời, nên thay đổi có thể đã hoặc chưa được lưu." }],
    ["an answer that is not the contract", { kind: "invalid-response" as const, message: "Không đọc được câu trả lời của máy chủ Admin." }],
    ["an answer about another request", { kind: "ok" as const, data: decision("zzz") }],
    ["an answer with the other decision", { kind: "ok" as const, data: decision("a1", { status: "Declined", noShowDeadlineUtc: null }) }],
  ])("%s is unconfirmed: no result is claimed, the actions stay off until the queue is read again, and nothing is retried", async (_, result) => {
    vi.mocked(decideArrivalRequest).mockResolvedValue(result);
    vi.mocked(readArrivalRequests).mockResolvedValueOnce(ok(page("p1", [request("a1")]))).mockResolvedValueOnce(ok(page("p1", []))); // the item is gone on the re-read
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");

    await confirm();

    const warning = await screen.findByTestId("arrival-request-unconfirmed");
    expect(warning).toHaveTextContent("Chưa xác nhận được kết quả");
    expect(warning).toHaveTextContent("không tự gửi lại");
    expect(screen.queryByTestId("arrival-request-outcome")).toBeNull();
    expect(within(rowOf("a1")).getByRole("button", { name: "Duyệt" })).toBeDisabled();
    expect(within(rowOf("a1")).getByRole("button", { name: "Từ chối" })).toBeDisabled();
    expect(readArrivals).toHaveBeenCalledTimes(1); // an unconfirmed Approve does not refresh the Arrivals list as if it had succeeded

    await userEvent.click(within(screen.getByTestId("arrival-request-check-server")).getByRole("button"));

    await waitFor(() => expect(screen.queryByTestId("arrival-request-unconfirmed")).toBeNull());
    expect(await screen.findByTestId("arrival-requests-empty")).toBeInTheDocument();
    expect(screen.queryByTestId("arrival-request-outcome")).toBeNull(); // the item leaving proves nothing about which decision was written
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("a Staff or property change while the POST is on the wire: its answer is never shown or used (no re-read, no Arrivals refresh)", async () => {
    const wire = deferred<ReturnType<typeof ok<ReturnType<typeof decision>>>>();
    vi.mocked(decideArrivalRequest).mockReturnValue(wire.promise);
    vi.mocked(fetchStaffSession).mockResolvedValue({ kind: "authenticated", session: { ...MANAGER, memberships: [membership("p1", "The BHA Riverside", "Manager"), membership("p2", "The BHA Garden", "Manager")] } });
    vi.mocked(readArrivalRequests).mockImplementation(async (propertyId) => ok(page(propertyId, [request(`${propertyId}-r`)])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("p1-r", "Duyệt");
    await confirm();
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
    const reads = vi.mocked(readArrivalRequests).mock.calls.length;
    const listReads = vi.mocked(readArrivals).mock.calls.length;

    await userEvent.selectOptions(screen.getByTestId("arrivals-property"), "p2");
    await waitFor(() => expect(screen.getByTestId("arrival-requests")).toHaveAttribute("data-property", "p2"));
    wire.resolve(ok(decision("p1-r")));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.queryByTestId("arrival-request-outcome")).toBeNull();
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();
    expect(rows().map((r) => r.getAttribute("data-request"))).toEqual(["p2-r"]);
    expect(vi.mocked(readArrivalRequests).mock.calls.length).toBe(reads + 1); // only p2's own first read
    expect(vi.mocked(readArrivals).mock.calls.length).toBe(listReads + 1);
    expect(screen.getByText("Đăng xuất")).toBeEnabled(); // the write slot was released
    expect(decideArrivalRequest).toHaveBeenCalledTimes(1);
  });

  it("the dialog does not outlive the request: if the list was re-read without it, confirming sends nothing", async () => {
    vi.mocked(readArrivalRequests).mockResolvedValueOnce(ok(page("p1", [request("a1")]))).mockResolvedValueOnce(ok(page("p1", [])));
    render(<ArrivalsScreen />);
    await screen.findAllByTestId("arrival-request-row");
    await open("a1", "Duyệt");
    // Làm mới sits behind the dialog's overlay for a user, but a refresh can still land (here: triggered directly) and the item is gone.
    screen.getByTestId("arrival-requests-refresh").click();
    await waitFor(() => expect(screen.queryByTestId("arrival-requests-empty")).not.toBeNull());

    await confirm();

    expect(decideArrivalRequest).not.toHaveBeenCalled();
    expect(screen.queryByTestId("arrival-request-dialog")).toBeNull();
  });
});
