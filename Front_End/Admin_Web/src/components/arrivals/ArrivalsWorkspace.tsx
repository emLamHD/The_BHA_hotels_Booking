"use client";

/**
 * BHA-CHECKOUT-001-PR11C: "Khách đến". A read-only list of the bookings the server says are due at the chosen Property today or were due yesterday and have not checked in. It records nothing and sends nothing: no check-in,
 * no no-show, no cancellation, no reminder. "Đến hạn kiểm tra" is only the server's signal for Staff to look; the browser never computes it, never filters by its own date or time zone and never moves a deadline with the guest's estimate.
 *
 * Honest parts: no request until the gate has a confirmed Staff session with a FrontDesk or Manager membership; the server alone decides access and whether the Property is in the pilot (a 403 and a 404 are said as such, never an
 * empty list); the list belongs to one Staff member, one Property and one request — a switch of Property or Staff, a sign-out, leaving the page or a failed refresh drops it, and an answer to an older request (even one that arrives
 * after its abort) or one that names another Property is never shown.
 *
 * BHA-CHECKOUT-001-PR13C: a Manager of the chosen Property also gets "Xem số dư" on a row. It opens one dialog that sends one GET for that booking (FolioBalanceDialog); no row reads a balance on load, nothing prefetches or polls,
 * and nothing is sent for a FrontDesk or for a Manager of another Property. The server still decides.
 *
 * BHA-CHECKOUT-001-PR13D: the same dialog lets that Manager record cash received (CashPayment.tsx); the list itself still records nothing. An attempt whose result is unknown is offered for reconcile in a panel OUTSIDE the
 * list, so a booking that has left the list, or a list that failed to load, never takes it away.
 */

import React, { useCallback, useEffect, useId, useRef, useState } from "react";
import { type GateRule, useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { ActionButton, ErrorPanel, LoadingPanel, PageHeader, TABLE_CLASSES } from "@/components/website/WebsiteUi";
import { readArrivals, type ArrivalItem, type ReservationArrivals } from "@/lib/api/arrivals";
import { useStaffSession } from "@/components/auth/StaffSession";
import { dayBefore, showDate, showInZone } from "./arrivalFormat";
import ArrivalRequestsPanel from "./ArrivalRequestsPanel";
import { UnconfirmedCashPanel } from "./CashPayment";
import FolioBalanceDialog, { type FolioBalanceTarget } from "./FolioBalanceDialog";

/** Display only: the server checks the permission at the route's Property again. */
export const ARRIVALS_RULE: GateRule = {
  isAllowed: (session) => session.memberships.some((m) => m.role === "FrontDesk" || m.role === "Manager"),
  noPermission: "Tài khoản này không có vai trò Lễ tân (FrontDesk) hoặc Quản lý (Manager) ở cơ sở nào nên không xem được danh sách khách đến. Quyền theo từng cơ sở do người vận hành cấp. Chưa có yêu cầu nào được gửi.",
  signInPrompt: "Hãy đăng nhập để xem danh sách khách đến.",
};

const CARD = "rounded-2xl border border-gray-200 bg-white p-5 dark:border-gray-800 dark:bg-white/[0.03]";
const FIELD = "h-11 w-full rounded-lg border border-gray-300 bg-transparent px-4 py-2.5 text-sm text-gray-800 shadow-theme-xs focus:border-brand-300 focus:outline-hidden focus:ring-3 focus:ring-brand-500/10 dark:border-gray-700 dark:bg-gray-900 dark:text-white/90";
const BADGE = "inline-flex items-center rounded-full px-2.5 py-0.5 text-xs font-medium";

export const DUE_LABEL = { true: "Đến hạn kiểm tra", false: "Chưa đến hạn", null: "Theo dõi no-show chưa bật" } as const;
const DUE_TONE = {
  true: "bg-warning-50 text-warning-700 dark:bg-warning-500/15 dark:text-warning-300",
  false: "bg-gray-100 text-gray-700 dark:bg-white/10 dark:text-gray-200",
  null: "bg-gray-50 text-gray-500 dark:bg-white/5 dark:text-gray-400",
} as const;

export { dayBefore, showDate, showInZone };

type View = { status: "loading" } | { status: "ready"; data: ReservationArrivals } | { status: "error"; message: string };

export default function ArrivalsWorkspace() {
  const { state } = useStaffSession();
  const host = useWebsiteHost();
  const memberships = state.status === "authenticated" ? state.session.memberships.filter((m) => m.role === "FrontDesk" || m.role === "Manager") : [];
  const [propertyId, setPropertyId] = useState<string>(memberships[0]?.propertyId ?? "");
  const selected = memberships.find((m) => m.propertyId === propertyId) ?? memberships[0];
  const [listReads, setListReads] = useState(0);
  const selectId = useId();
  const staffAccountId = state.status === "authenticated" ? state.session.staffAccountId : "";
  if (!selected) return null;

  return (
    <div className="flex flex-col gap-4">
      <PageHeader title="Khách đến">
        Các đơn đã xác nhận, chưa nhận phòng, có ngày đến là hôm nay hoặc hôm qua theo đồng hồ của cơ sở. Danh sách chỉ để xem: màn hình này không nhận phòng, không xác nhận no-show, không hủy đơn và không gửi nhắc nào. Quản lý có thể xem số dư folio của từng đơn và ghi nhận tiền mặt đã thu trong hộp thoại số dư.
      </PageHeader>
      {memberships.length > 1 && (
        <div className={CARD}>
          <label htmlFor={selectId} className="flex max-w-sm flex-col gap-1 text-sm font-medium text-gray-700 dark:text-gray-300">
            Cơ sở
            <select id={selectId} data-testid="arrivals-property" className={FIELD} value={selected.propertyId} onChange={(e) => setPropertyId(e.target.value)}>
              {memberships.map((m) => (
                <option key={m.propertyId} value={m.propertyId}>{m.propertyName}</option>
              ))}
            </select>
          </label>
        </div>
      )}
      {/* A sign-out in progress drops the list at once; the key remounts it (and aborts its read) on a Property switch. A Staff switch remounts the whole workspace in the gate. */}
      {host.signingOut ? null : (
        <>
          {/* An approval remounts the list (a fresh read, so the no-show deadline shown is the server's current one). */}
          <ArrivalsList
            key={`${selected.propertyId}:${listReads}`}
            propertyId={selected.propertyId}
            propertyName={selected.propertyName}
            staffAccountId={staffAccountId}
            canViewBalance={selected.role === "Manager"}
          />
          {/* BHA-CHECKOUT-001-PR12F: its own read and its own failures; the Manager's buttons exist only for a Manager membership at this Property. */}
          <ArrivalRequestsPanel
            key={selected.propertyId}
            propertyId={selected.propertyId}
            staffAccountId={staffAccountId}
            canDecide={memberships.some((m) => m.propertyId === selected.propertyId && m.role === "Manager")}
            onApproved={() => setListReads((n) => n + 1)}
          />
          {/* BHA-CHECKOUT-001-PR13D: this Staff member's own unconfirmed cash attempts at this Property, from this tab's storage; not part of the list. */}
          <UnconfirmedCashPanel
            key={`${selected.propertyId}:${staffAccountId}`}
            propertyId={selected.propertyId}
            staffAccountId={staffAccountId}
            canRecord={selected.role === "Manager"}
          />
        </>
      )}
    </div>
  );
}

function ArrivalsList({ propertyId, propertyName, staffAccountId, canViewBalance }: { propertyId: string; propertyName: string; staffAccountId: string; canViewBalance: boolean }) {
  const host = useWebsiteHost();
  const hostRef = useRef(host);
  useEffect(() => {
    hostRef.current = host;
  }, [host]);
  const [view, setView] = useState<View>({ status: "loading" });
  const generation = useRef(0);
  const controller = useRef<AbortController | null>(null);

  const fetchNow = useCallback(async () => {
    controller.current?.abort();
    const mine = ++generation.current;
    const next = new AbortController();
    controller.current = next;
    const result = await readArrivals(propertyId, next.signal);
    if (generation.current !== mine || next.signal.aborted) return; // an older request, or one answered after its abort
    switch (result.kind) {
      case "ok":
        setView(result.data.propertyId === propertyId
          ? { status: "ready", data: result.data }
          : { status: "error", message: "Máy chủ trả về dữ liệu của cơ sở khác nên không hiển thị." });
        return;
      case "unauthenticated":
        setView({ status: "error", message: "Phiên đăng nhập Staff của bạn đã kết thúc." });
        hostRef.current.onUnauthenticated();
        return;
      case "denied":
        setView({ status: "error", message: "Máy chủ từ chối: tài khoản này không có quyền xem danh sách khách đến tại cơ sở này." });
        void hostRef.current.onDenied();
        return;
      case "refused":
        setView({ status: "error", message: result.status === 404 ? "Danh sách khách đến chưa khả dụng tại cơ sở này." : `Máy chủ từ chối yêu cầu (HTTP ${result.status}).` });
        return;
      case "unverified":
      case "network":
      case "error":
      case "invalid-response":
      case "config":
        setView({ status: "error", message: result.message });
    }
  }, [propertyId]);

  // The list mounts as "loading" (one mount per Property). A refresh or retry empties it first: the previous list is never kept as if it were still the current answer.
  const reload = () => {
    setView({ status: "loading" });
    void fetchNow();
  };

  useEffect(() => {
    // eslint-disable-next-line react-hooks/set-state-in-effect -- starts the one read of this mount; its answer (after an await) is the only setState, and a stale or aborted one is dropped
    void fetchNow();
    return () => {
      generation.current += 1;
      controller.current?.abort();
    };
  }, [fetchNow]);

  if (view.status === "loading") return <LoadingPanel what="danh sách khách đến" />;
  if (view.status === "error") return <ErrorPanel message={view.message} onRetry={reload} />;
  return <ArrivalsBody data={view.data} propertyName={propertyName} staffAccountId={staffAccountId} canViewBalance={canViewBalance} onRefresh={reload} />;
}

function groupOf(data: ReservationArrivals): { key: string; title: string; items: ArrivalItem[] }[] {
  const yesterday = dayBefore(data.localDate);
  const today = data.items.filter((i) => i.checkIn === data.localDate);
  const before = data.items.filter((i) => i.checkIn === yesterday);
  const other = data.items.filter((i) => i.checkIn !== data.localDate && i.checkIn !== yesterday);
  return [
    { key: "today", title: `Hôm nay · ${showDate(data.localDate)}`, items: today },
    { key: "yesterday", title: `Hôm qua · ${showDate(yesterday)}`, items: before },
    { key: "other", title: "Ngày khác", items: other },
  ].filter((group) => group.key !== "other" || group.items.length > 0);
}

/** What a balance dialog was opened for. The Staff and Property are checked again when it renders, and `opens` makes every opening a new mount (a late answer of an earlier one can never reach it). */
interface BalanceOpening { target: FolioBalanceTarget; propertyId: string; staffAccountId: string; opens: number }

function ArrivalsBody({ data, propertyName, staffAccountId, canViewBalance, onRefresh }: { data: ReservationArrivals; propertyName: string; staffAccountId: string; canViewBalance: boolean; onRefresh: () => void }) {
  const [opening, setOpening] = useState<BalanceOpening | null>(null);
  const opens = useRef(0);
  const open = (item: ArrivalItem) => setOpening({
    target: { reservationId: item.reservationId, confirmationNumber: item.confirmationNumber, guestDisplayName: item.guestDisplayName },
    propertyId: data.propertyId, staffAccountId, opens: ++opens.current,
  });
  return (
    <div className="flex flex-col gap-4" data-testid="arrivals-list" data-property={data.propertyId}>
      <div className={`${CARD} flex flex-wrap items-center justify-between gap-3`}>
        <p className="text-sm text-gray-700 dark:text-gray-300" data-testid="arrivals-local-date">
          {propertyName} · ngày địa phương <span className="font-medium">{showDate(data.localDate)}</span> ({data.timeZoneId})
        </p>
        <button type="button" data-testid="arrivals-refresh" onClick={onRefresh} className="rounded-lg border border-gray-300 px-3 py-1.5 text-sm font-medium text-gray-700 hover:bg-gray-50 dark:border-gray-700 dark:text-gray-200 dark:hover:bg-white/5">
          Làm mới
        </button>
      </div>
      {data.items.length === 0 ? (
        <p className={`${CARD} text-sm text-gray-600 dark:text-gray-300`} data-testid="arrivals-empty">Không có đơn nào cần đến hôm nay hoặc hôm qua.</p>
      ) : (
        groupOf(data).map((group) => (
          <section key={group.key} data-testid={`arrivals-group-${group.key}`} className="flex flex-col gap-2">
            <h2 className="text-base font-semibold text-gray-800 dark:text-white/90">{group.title} <span className="text-sm font-normal text-gray-500">({group.items.length})</span></h2>
            {group.items.length === 0 ? (
              <p className="text-sm text-gray-500 dark:text-gray-400" data-testid={`arrivals-group-${group.key}-empty`}>Không có đơn.</p>
            ) : (
              <div className={TABLE_CLASSES.wrap}>
                <table className={TABLE_CLASSES.table}>
                  <thead className={TABLE_CLASSES.head}>
                    <tr>
                      <th className={TABLE_CLASSES.headCell}>Khách</th>
                      <th className={TABLE_CLASSES.headCell}>Mã xác nhận</th>
                      <th className={TABLE_CLASSES.headCell}>Đến → đi</th>
                      <th className={TABLE_CLASSES.headCell}>Giờ đến khách tự khai</th>
                      <th className={TABLE_CLASSES.headCell}>No-show</th>
                      {canViewBalance && <th className={TABLE_CLASSES.headCell}>Số dư</th>}
                    </tr>
                  </thead>
                  <tbody>
                    {group.items.map((item) => (
                      <ArrivalRow key={item.reservationId} item={item} propertyZone={data.timeZoneId} onViewBalance={canViewBalance ? () => open(item) : undefined} />
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </section>
        ))
      )}
      {canViewBalance && opening && opening.propertyId === data.propertyId && opening.staffAccountId === staffAccountId && (
        <FolioBalanceDialog
          key={`${opening.staffAccountId}:${opening.propertyId}:${opening.target.reservationId}:${opening.opens}`}
          propertyId={opening.propertyId}
          target={opening.target}
          cash={{ staffAccountId, canRecord: canViewBalance }}
          onClose={() => setOpening(null)}
        />
      )}
    </div>
  );
}

function ArrivalRow({ item, propertyZone, onViewBalance }: { item: ArrivalItem; propertyZone: string; onViewBalance?: () => void }) {
  const due = String(item.isNoShowDue) as keyof typeof DUE_LABEL;
  return (
    <tr className={TABLE_CLASSES.row} data-testid="arrival-row" data-reservation={item.reservationId}>
      <td className={TABLE_CLASSES.cell} data-testid="arrival-guest">{item.guestDisplayName}</td>
      <td className={`${TABLE_CLASSES.cell} font-mono`} data-testid="arrival-confirmation">{item.confirmationNumber}</td>
      <td className={TABLE_CLASSES.cell} data-testid="arrival-stay">{showDate(item.checkIn)} → {showDate(item.checkOut)}</td>
      <td className={TABLE_CLASSES.cell} data-testid="arrival-eta">
        {item.estimatedArrival ? `${item.estimatedArrival.time} ngày ${showDate(item.estimatedArrival.date)} (${item.estimatedArrival.timeZoneId})` : "Chưa khai"}
      </td>
      <td className={TABLE_CLASSES.cell}>
        <span className={`${BADGE} ${DUE_TONE[due]}`} data-testid="arrival-due">{DUE_LABEL[due]}</span>
        {item.noShowDeadlineUtc && (
          <span className="mt-1 block text-xs text-gray-500 dark:text-gray-400" data-testid="arrival-deadline">
            Hạn: {showInZone(item.noShowDeadlineUtc, propertyZone)} ({propertyZone})
          </span>
        )}
      </td>
      {onViewBalance && (
        <td className={`${TABLE_CLASSES.cell} whitespace-nowrap`}>
          <ActionButton testId="arrival-view-balance" variant="outline" onClick={onViewBalance}>Xem số dư</ActionButton>
        </td>
      )}
    </tr>
  );
}
