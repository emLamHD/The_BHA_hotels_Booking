"use client";

/**
 * BHA-CHECKOUT-001-ROADMAP-PR17-ADMIN-PAYMENT-EXCEPTIONS-WEB: "Thanh toán cần xử lý". A read-only list of the Charges of the chosen Property that wait for a person (under review, or still pending with a conflict on their own evidence).
 * It records nothing and sends nothing but one GET: no refund, no approval, no money, no provider call, no polling. It shows internal ids and the state/reason the server sent; no amount and no provider detail.
 *
 * Access is the server's alone (a Manager of the Property AND the Property in the server's own list). The browser derives nothing from a role name: every Property of the session is offered, and a refusal is said as the server gave it.
 * A 404 is one generic "not available" sentence, so a Property that does not exist and one that is not switched on look the same.
 *
 * The list belongs to one Staff member, one Property and one request: a switch of Property or Staff, a sign-out or leaving the page drops it at once and aborts its read, and an answer to an older request (even one that arrives
 * after its abort) is never shown. The answer names no Property, so this is tied to the request, never to the content.
 */

import React, { useCallback, useEffect, useId, useRef, useState } from "react";
import { type GateRule, useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { ErrorPanel, LoadingPanel, TABLE_CLASSES } from "@/components/website/WebsiteUi";
import { useStaffSession } from "@/components/auth/StaffSession";
import { readPaymentExceptions, type PaymentExceptionItem, type PaymentExceptionPage } from "@/lib/api/paymentExceptions";

/** Display only: a session with at least one Property. The server decides the role and the Property's switch again on every request. */
export const PAYMENT_EXCEPTIONS_RULE: GateRule = {
  isAllowed: (session) => session.memberships.length > 0,
  noPermission: "Tài khoản này chưa thuộc cơ sở nào nên không xem được danh sách thanh toán cần xử lý. Quyền theo từng cơ sở do người vận hành cấp. Chưa có yêu cầu nào được gửi.",
  signInPrompt: "Hãy đăng nhập để xem danh sách thanh toán cần xử lý.",
};

const CARD = "rounded-2xl border border-gray-200 bg-white p-5 dark:border-gray-800 dark:bg-white/[0.03]";
const FIELD = "h-11 w-full rounded-lg border border-gray-300 bg-transparent px-4 py-2.5 text-sm text-gray-800 shadow-theme-xs focus:border-brand-300 focus:outline-hidden focus:ring-3 focus:ring-brand-500/10 dark:border-gray-700 dark:bg-gray-900 dark:text-white/90";
const BADGE = "inline-flex items-center rounded-full px-2.5 py-0.5 text-xs font-medium";

export const DESCRIPTION = "Các khoản thu cần xem xét đã gắn với lượt thanh toán của cơ sở.";
export const UNAVAILABLE_MESSAGE = "Danh sách thanh toán cần xử lý chưa khả dụng cho cơ sở này.";
export const DENIED_MESSAGE = "Máy chủ từ chối: tài khoản này không có quyền xem danh sách thanh toán cần xử lý tại cơ sở này.";

export const DISPOSITION_LABEL = { UnderReview: "Đang chờ xem xét", Pending: "Đang chờ" } as const;
const DISPOSITION_TONE = {
  UnderReview: "bg-warning-50 text-warning-700 dark:bg-warning-500/15 dark:text-warning-300",
  Pending: "bg-gray-100 text-gray-700 dark:bg-white/10 dark:text-gray-200",
} as const;

/**
 * Short Vietnamese wording for the backend's review codes, grounded in the `PaymentReviewReason` doc comments and ADR 0012 for the first nine. `SecondCharge`, `Mismatch`, `UnknownReference` and `RefundMismatch` have no
 * written definition in those sources, so their label is deliberately neutral. The code is always shown beside the label, so a label never stands in for what the server actually said; a code this build does not know is shown alone.
 */
export const REASON_LABEL: Record<string, string> = {
  AttemptTerminal: "Lần thanh toán đã bị hủy hoặc thất bại",
  NoStockLate: "Tiền về muộn khi đã hết phòng",
  OutsideWindow: "Tiền về sau thời hạn đối soát 7 ngày",
  WaitExpired: "Đã hết thời gian chờ xử lý",
  StopSell: "Ngày ở đang ngừng bán",
  CheckInPassed: "Đã qua ngày nhận phòng",
  InconsistentHold: "Giữ chỗ không nhất quán",
  SnapshotMismatch: "Bản chụp giá không khớp",
  PaidAtOutOfRange: "Thời điểm thanh toán nằm ngoài vòng đời lần thanh toán",
  SecondCharge: "Khoản thu thứ hai",
  Mismatch: "Không khớp",
  UnknownReference: "Tham chiếu không xác định",
  RefundMismatch: "Hoàn tiền không khớp",
};

type View = { status: "loading" } | { status: "ready"; data: PaymentExceptionPage } | { status: "unavailable" } | { status: "error"; message: string };

export default function PaymentExceptionsWorkspace() {
  const { state } = useStaffSession();
  const host = useWebsiteHost();
  // Every Property of the session: the role is the server's to judge, not this screen's.
  const memberships = state.status === "authenticated" ? state.session.memberships : [];
  const [propertyId, setPropertyId] = useState<string>(memberships[0]?.propertyId ?? "");
  const selected = memberships.find((m) => m.propertyId === propertyId) ?? memberships[0];
  const selectId = useId();
  const staffAccountId = state.status === "authenticated" ? state.session.staffAccountId : "";
  if (!selected) return null;

  return (
    <div className="flex flex-col gap-4">
      {/* The page's one heading is the breadcrumb title (page.tsx); the sentence below is not a heading. */}
      <p className="max-w-3xl text-sm text-gray-500 dark:text-gray-400" data-testid="payment-exceptions-description">{DESCRIPTION}</p>
      {memberships.length > 1 && (
        <div className={CARD}>
          <label htmlFor={selectId} className="flex max-w-sm flex-col gap-1 text-sm font-medium text-gray-700 dark:text-gray-300">
            Cơ sở
            <select id={selectId} data-testid="payment-exceptions-property" className={FIELD} value={selected.propertyId} onChange={(e) => setPropertyId(e.target.value)}>
              {memberships.map((m) => (
                <option key={m.propertyId} value={m.propertyId}>{m.propertyName}</option>
              ))}
            </select>
          </label>
        </div>
      )}
      {/* A sign-out in progress drops the list at once. The key remounts it (and aborts its read) on a Property or Staff switch, so nothing of the old scope is shown while the new read is on its way. */}
      {host.signingOut ? null : <ExceptionList key={`${staffAccountId}:${selected.propertyId}`} propertyId={selected.propertyId} propertyName={selected.propertyName} />}
    </div>
  );
}

function ExceptionList({ propertyId, propertyName }: { propertyId: string; propertyName: string }) {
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
    const result = await readPaymentExceptions(propertyId, next.signal);
    if (generation.current !== mine || next.signal.aborted) return; // an older request, one answered after its abort, or one answered after this list was dropped
    switch (result.kind) {
      case "ok":
        setView({ status: "ready", data: result.data });
        return;
      case "unauthenticated":
        setView({ status: "error", message: "Phiên đăng nhập Staff của bạn đã kết thúc." });
        hostRef.current.onUnauthenticated();
        return;
      case "denied":
        setView({ status: "error", message: DENIED_MESSAGE });
        void hostRef.current.onDenied();
        return;
      case "refused":
        // 404 (no such Property, or not switched on) and any other refusal say one thing: the server's reason is never shown.
        setView({ status: "unavailable" });
        return;
      case "unverified":
      case "network":
      case "error":
      case "invalid-response":
      case "config":
        setView({ status: "error", message: result.message });
    }
  }, [propertyId]);

  // The list mounts as "loading" (one mount per Staff and Property). A retry empties it first: the previous answer is never kept as if it were still current.
  const retry = () => {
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

  if (view.status === "loading") return <LoadingPanel what="danh sách thanh toán cần xử lý" />;
  if (view.status === "unavailable") {
    return <p role="alert" data-testid="payment-exceptions-unavailable" className={`${CARD} text-sm text-gray-700 dark:text-gray-300`}>{UNAVAILABLE_MESSAGE}</p>;
  }
  if (view.status === "error") return <ErrorPanel message={view.message} onRetry={retry} />;
  return <ExceptionBody data={view.data} propertyId={propertyId} propertyName={propertyName} />;
}

function ExceptionBody({ data, propertyId, propertyName }: { data: PaymentExceptionPage; propertyId: string; propertyName: string }) {
  return (
    <div className="flex flex-col gap-4" data-testid="payment-exceptions-list" data-property={propertyId}>
      {data.items.length === 0 ? (
        <p className={`${CARD} text-sm text-gray-600 dark:text-gray-300`} data-testid="payment-exceptions-empty">Không có khoản thanh toán nào đang chờ xử lý tại {propertyName}.</p>
      ) : (
        <div className={TABLE_CLASSES.wrap}>
          <table className={TABLE_CLASSES.table}>
            <thead className={TABLE_CLASSES.head}>
              <tr>
                <th className={TABLE_CLASSES.headCell}>Mã nhận diện</th>
                <th className={TABLE_CLASSES.headCell}>Trạng thái và lý do</th>
              </tr>
            </thead>
            <tbody>
              {data.items.map((item) => (
                <ExceptionRow key={item.chargeId} item={item} />
              ))}
            </tbody>
          </table>
        </div>
      )}
      {data.hasMore && (
        <p className={`${CARD} text-sm text-gray-700 dark:text-gray-300`} role="status" data-testid="payment-exceptions-has-more">Còn khoản khác chưa hiển thị ở đây.</p>
      )}
    </div>
  );
}

function ExceptionRow({ item }: { item: PaymentExceptionItem }) {
  const label = item.reviewReason === null ? null : REASON_LABEL[item.reviewReason];
  return (
    <tr className={TABLE_CLASSES.row} data-testid="payment-exception-row" data-charge={item.chargeId}>
      {/* Two stacked columns, not four: the ids and the state/reason stay readable on a phone without sideways scrolling. */}
      <td className={`${TABLE_CLASSES.cell} font-mono text-xs break-all`}>
        <span className="block font-sans text-gray-500 dark:text-gray-400">Khoản thu</span>
        <span className="block" data-testid="payment-exception-charge">{item.chargeId}</span>
        <span className="mt-2 block font-sans text-gray-500 dark:text-gray-400">Lần thanh toán</span>
        <span className="block" data-testid="payment-exception-attempt">{item.attemptId}</span>
      </td>
      <td className={TABLE_CLASSES.cell}>
        <span className={`${BADGE} ${DISPOSITION_TONE[item.disposition]}`} data-testid="payment-exception-disposition">{DISPOSITION_LABEL[item.disposition]}</span>
        {item.evidenceConflictMarked && (
          <span className={`${BADGE} ml-2 bg-warning-50 text-warning-700 dark:bg-warning-500/15 dark:text-warning-300`} data-testid="payment-exception-conflict">Bằng chứng có xung đột</span>
        )}
        <span className="mt-2 block" data-testid="payment-exception-reason">
          {item.reviewReason === null ? "—" : label ? <>{label} <span className="font-mono text-xs text-gray-500 dark:text-gray-400">({item.reviewReason})</span></> : item.reviewReason}
        </span>
      </td>
    </tr>
  );
}
