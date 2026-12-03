"use client";

/**
 * BHA-CHECKOUT-001-PR12F: "Yêu cầu giờ đến" on the Arrivals page. The queue of early check-in / after-hours arrival requests the guest sent (PR12D), and the Manager's approve / decline of an AfterHoursArrival request (PR12E).
 *
 * Honest parts: the queue and the Arrivals list are two reads whose access the server decides on its own — a failure here never touches the list beside it. The panel belongs to one Staff member and one Property (the
 * Arrivals screen mounts it per Property, the gate per Staff): a switch, a sign-out or leaving the page drops its data, its cursor and its dialog, aborts a read still waiting, and an answer that arrives later is never shown or used.
 * Paging uses exactly the cursor pair the server last sent; nothing polls. The buttons only appear for a Manager of this Property on a Pending AfterHoursArrival (the server checks again); opening or closing the dialog sends
 * nothing; a confirmation sends exactly one POST, holds the gate's write slot so a second click cannot send another, is never retried, and — when no answer arrives — says the result is unconfirmed instead of guessing.
 * The browser never computes the new no-show deadline: it shows the one the server returned.
 */

import React, { useCallback, useEffect, useRef, useState } from "react";
import { useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { ActionButton, Banner, DialogActions, DialogShell, TABLE_CLASSES, type Tone } from "@/components/website/WebsiteUi";
import {
  decideArrivalRequest, readArrivalRequests,
  type ArrivalRequestCursor, type ArrivalRequestDecision, type ArrivalRequestDecisionResult, type ArrivalRequestItem,
} from "@/lib/api/arrivalRequests";
import type { WebsiteFailure } from "@/lib/api/website";
import { showDate, showInZone } from "./arrivalFormat";

const CARD = "rounded-2xl border border-gray-200 bg-white p-5 dark:border-gray-800 dark:bg-white/[0.03]";
const BADGE = "inline-flex items-center rounded-full bg-gray-100 px-2.5 py-0.5 text-xs font-medium text-gray-700 dark:bg-white/10 dark:text-gray-200";

export const KIND_LABEL = { EarlyCheckIn: "Nhận phòng sớm", AfterHoursArrival: "Đến ngoài giờ" } as const;

type Queue =
  | { status: "loading" }
  | { status: "unavailable" }
  | { status: "error"; message: string }
  | { status: "ready"; items: ArrivalRequestItem[]; nextCursor: ArrivalRequestCursor | null; more: "idle" | "loading" | { error: string } };

interface Notice { tone: Tone; testId: string; body: React.ReactNode }
interface Target { request: ArrivalRequestItem; decision: ArrivalRequestDecision; propertyId: string; staffAccountId: string }

/** The server's order, first occurrence wins: a request that appears on two pages is shown once. */
const mergeUnique = (current: ArrivalRequestItem[], next: ArrivalRequestItem[]) => {
  const seen = new Set(current.map((item) => item.requestId));
  return [...current, ...next.filter((item) => !seen.has(item.requestId) && seen.add(item.requestId))];
};

const storedTime = (item: ArrivalRequestItem) => `${item.arrivalTime} ngày ${showDate(item.arrivalDate)} (${item.timeZoneId})`;

export default function ArrivalRequestsPanel({ propertyId, staffAccountId, canDecide, onApproved }: { propertyId: string; staffAccountId: string; canDecide: boolean; onApproved: () => void }) {
  const host = useWebsiteHost();
  const hostRef = useRef(host);
  const live = useRef({ propertyId, staffAccountId, canDecide, onApproved });
  useEffect(() => {
    hostRef.current = host;
    live.current = { propertyId, staffAccountId, canDecide, onApproved };
  });
  const [queue, setQueue] = useState<Queue>({ status: "loading" });
  const [target, setTarget] = useState<Target | null>(null);
  const [sending, setSending] = useState(false);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [unconfirmed, setUnconfirmed] = useState(false);
  const scope = useRef(0); // bumped when this panel goes away: an answer from before is dropped
  const reads = useRef(0);
  const controller = useRef<AbortController | null>(null);
  const itemsRef = useRef<ArrivalRequestItem[]>([]);
  const items = queue.status === "ready" ? queue.items : null;
  useEffect(() => {
    itemsRef.current = items ?? [];
  }, [items]);

  /** One read at a time: a new one (refresh, load more, re-read after a decision) abandons the one before; `null` = it was superseded or aborted. */
  const read = useCallback(async (cursor?: ArrivalRequestCursor) => {
    controller.current?.abort();
    const mine = ++reads.current;
    const next = new AbortController();
    controller.current = next;
    const result = await readArrivalRequests(propertyId, cursor, next.signal);
    return reads.current === mine && !next.signal.aborted ? result : null;
  }, [propertyId]);

  /** What a failed read means; `true` when the data held so far must go (the session, the permission or the route is gone). */
  const failure = useCallback((result: WebsiteFailure): { drop: boolean; message: string } => {
    switch (result.kind) {
      case "unauthenticated":
        hostRef.current.onUnauthenticated();
        return { drop: true, message: "Phiên đăng nhập Staff của bạn đã kết thúc." };
      case "denied":
        void hostRef.current.onDenied();
        return { drop: true, message: "Máy chủ từ chối: tài khoản này không có quyền xem yêu cầu giờ đến tại cơ sở này." };
      case "refused":
        return result.status === 404
          ? { drop: true, message: "" }
          : { drop: false, message: `Máy chủ từ chối yêu cầu (HTTP ${result.status}).` };
      default:
        return { drop: false, message: result.message };
    }
  }, []);

  const loadFirst = useCallback(async () => {
    setQueue({ status: "loading" });
    const result = await read();
    if (result === null) return;
    if (result.kind === "ok") {
      if (result.data.propertyId.toLowerCase() !== propertyId.toLowerCase()) {
        setQueue({ status: "error", message: "Máy chủ trả về dữ liệu của cơ sở khác nên không hiển thị." });
        return;
      }
      setUnconfirmed(false); // a read that succeeded is the "check the server" the unconfirmed decision asked for
      setNotice((n) => (n?.testId === "arrival-request-unconfirmed" ? null : n));
      setQueue({ status: "ready", items: mergeUnique([], result.data.items), nextCursor: result.data.nextCursor, more: "idle" });
      return;
    }
    const { drop, message } = failure(result);
    setQueue(drop && result.kind === "refused" && result.status === 404 ? { status: "unavailable" } : { status: "error", message });
  }, [read, failure, propertyId]);

  const loadMore = useCallback(async (cursor: ArrivalRequestCursor) => {
    setQueue((q) => (q.status === "ready" ? { ...q, more: "loading" } : q));
    const result = await read(cursor);
    if (result === null) return;
    if (result.kind === "ok") {
      if (result.data.propertyId.toLowerCase() !== propertyId.toLowerCase()) {
        setQueue({ status: "error", message: "Máy chủ trả về dữ liệu của cơ sở khác nên không hiển thị." });
        return;
      }
      setQueue((q) => (q.status === "ready" ? { status: "ready", items: mergeUnique(q.items, result.data.items), nextCursor: result.data.nextCursor, more: "idle" } : q));
      return;
    }
    const { drop, message } = failure(result);
    if (drop) setQueue(result.kind === "refused" ? { status: "unavailable" } : { status: "error", message });
    else setQueue((q) => (q.status === "ready" ? { ...q, more: { error: message } } : q));
  }, [read, failure, propertyId]);

  useEffect(() => {
    void loadFirst();
    return () => {
      scope.current += 1;
      reads.current += 1;
      controller.current?.abort();
    };
  }, [loadFirst]);

  const submit = async () => {
    if (!target) return;
    const { request, decision } = target;
    const now = live.current;
    // The scope is checked at the moment of sending, not when the dialog opened.
    const stillMine = target.propertyId === now.propertyId && target.staffAccountId === now.staffAccountId && now.canDecide && request.kind === "AfterHoursArrival" && itemsRef.current.some((item) => item.requestId === request.requestId);
    if (!stillMine) {
      setTarget(null);
      return;
    }
    if (!host.beginWrite()) return; // synchronous: a second click, or a sign-out in progress, sends nothing
    const mine = scope.current;
    setSending(true);
    let result: Awaited<ReturnType<typeof decideArrivalRequest>>;
    try {
      result = await decideArrivalRequest(propertyId, request.requestId, decision);
    } finally {
      host.endWrite();
    }
    if (scope.current !== mine) return; // the Staff, the Property or the page changed while it was on the wire: the old answer is never shown or used
    setSending(false);
    setTarget(null);
    settle(request, decision, result);
  };

  const settle = (request: ArrivalRequestItem, decision: ArrivalRequestDecision, result: Awaited<ReturnType<typeof decideArrivalRequest>>) => {
    const unknown = (why: string) => {
      setUnconfirmed(true);
      setNotice({ tone: "warning", testId: "arrival-request-unconfirmed", body: <><p className="font-medium">Chưa xác nhận được kết quả.</p><p className="mt-1">{why} Một quyết định có thể đã hoặc chưa được ghi; hệ thống không tự gửi lại. Hãy đọc lại hàng đợi từ máy chủ trước khi làm gì tiếp.</p></> });
    };
    switch (result.kind) {
      case "ok": {
        const d: ArrivalRequestDecisionResult = result.data;
        if (d.requestId !== request.requestId || d.reservationId !== request.reservationId || d.status !== (decision === "Approve" ? "Approved" : "Declined")) {
          unknown("Máy chủ trả lời không khớp với yêu cầu đã gửi.");
          return;
        }
        setNotice({
          tone: "success", testId: "arrival-request-outcome",
          body: (
            <div data-status={d.status} data-replayed={String(d.replayed)} data-decided-at={d.decidedAtUtc} data-deadline-utc={d.noShowDeadlineUtc ?? ""}>
              <p className="font-medium">{d.status === "Approved" ? "Đã duyệt" : "Đã từ chối"} yêu cầu {KIND_LABEL[request.kind].toLowerCase()} lúc {storedTime(request)}.</p>
              {d.noShowDeadlineUtc ? (
                <p className="mt-1" data-testid="arrival-request-deadline">Hạn no-show tại thời điểm duyệt: {showInZone(d.noShowDeadlineUtc, request.timeZoneId)} ({request.timeZoneId}) · {d.noShowDeadlineUtc}.</p>
              ) : (
                <p className="mt-1">Quyết định này không đổi hạn no-show của đơn.</p>
              )}
              {d.replayed && <p className="mt-1" data-testid="arrival-request-replayed">Quyết định này đã được ghi trước đó; đây là kết quả gốc, chưa ghi thêm gì.</p>}
            </div>
          ),
        });
        void loadFirst();
        if (d.status === "Approved") live.current.onApproved();
        return;
      }
      case "unauthenticated":
        setQueue({ status: "error", message: "Phiên đăng nhập Staff của bạn đã kết thúc." });
        hostRef.current.onUnauthenticated();
        return;
      case "denied":
        setQueue({ status: "error", message: "Máy chủ từ chối: tài khoản này không có quyền quyết định yêu cầu giờ đến tại cơ sở này." });
        void hostRef.current.onDenied();
        return;
      case "refused":
        if (result.status === 404 || result.status === 409) {
          setNotice({ tone: "warning", testId: "arrival-request-gone", body: "Yêu cầu này không còn khả dụng hoặc đã thay đổi; thao tác vừa rồi không được áp dụng. Danh sách đã được đọc lại từ máy chủ." });
          void loadFirst();
        } else {
          setNotice({ tone: "error", testId: "arrival-request-refused", body: "Máy chủ từ chối thao tác này (dữ liệu không hợp lệ). Chưa có gì được ghi." });
        }
        return;
      case "error":
        setNotice({ tone: "error", testId: "arrival-request-failed", body: result.status === 429 ? "Quá nhiều yêu cầu trong thời gian ngắn. Chưa có gì được ghi; hãy thử lại sau ít phút." : `Máy chủ từ chối thao tác này (HTTP ${result.status}). Chưa có gì được ghi.` });
        return;
      case "config":
        setNotice({ tone: "error", testId: "arrival-request-failed", body: `${result.message} Chưa có gì được gửi.` });
        return;
      case "unverified":
      case "network":
      case "invalid-response":
        unknown(result.message);
    }
  };

  const busy = sending || unconfirmed || queue.status !== "ready";

  return (
    <section className="flex flex-col gap-3" data-testid="arrival-requests" data-property={propertyId}>
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-base font-semibold text-gray-800 dark:text-white/90">Yêu cầu giờ đến</h2>
          <p className="mt-1 max-w-3xl text-sm text-gray-600 dark:text-gray-300">
            Yêu cầu nhận phòng sớm hoặc đến ngoài giờ khách đã gửi và còn chờ. {canDecide ? "Quản lý của cơ sở có thể duyệt hoặc từ chối yêu cầu đến ngoài giờ; nhận phòng sớm chỉ để xem." : "Bạn chỉ xem: chỉ Quản lý (Manager) của cơ sở mới duyệt hoặc từ chối."}
          </p>
        </div>
        <button type="button" data-testid="arrival-requests-refresh" onClick={() => void loadFirst()} disabled={sending} className="rounded-lg border border-gray-300 px-3 py-1.5 text-sm font-medium text-gray-700 hover:bg-gray-50 disabled:opacity-50 dark:border-gray-700 dark:text-gray-200 dark:hover:bg-white/5">
          Làm mới
        </button>
      </div>
      {notice && <Banner tone={notice.tone} testId={notice.testId} onDismiss={unconfirmed ? undefined : () => setNotice(null)}>{notice.body}</Banner>}
      {unconfirmed && (
        <div>
          <ActionButton testId="arrival-request-check-server" onClick={() => void loadFirst()} disabled={queue.status === "loading"} variant="outline">Đọc lại hàng đợi</ActionButton>
        </div>
      )}
      {queue.status === "loading" && <p role="status" data-testid="arrival-requests-loading" className={`${CARD} text-sm text-gray-600 dark:text-gray-300`}>Đang tải yêu cầu giờ đến…</p>}
      {queue.status === "unavailable" && <p data-testid="arrival-requests-unavailable" className={`${CARD} text-sm text-gray-600 dark:text-gray-300`}>Yêu cầu giờ đến chưa khả dụng tại cơ sở này.</p>}
      {queue.status === "error" && (
        <div role="alert" data-testid="arrival-requests-error" className="rounded-2xl border border-error-300 bg-error-50 px-4 py-4 text-sm text-error-800 dark:border-error-500/30 dark:bg-error-500/10 dark:text-error-200">
          <span>{queue.message}</span>
          <button type="button" onClick={() => void loadFirst()} className="ml-3 rounded-lg border border-error-300 px-3 py-1 text-sm font-medium hover:bg-error-100 dark:border-error-500/40 dark:hover:bg-white/5">Thử lại</button>
        </div>
      )}
      {queue.status === "ready" && (queue.items.length === 0 ? (
        <p data-testid="arrival-requests-empty" className={`${CARD} text-sm text-gray-600 dark:text-gray-300`}>Không có yêu cầu giờ đến nào đang chờ.</p>
      ) : (
        <div className={TABLE_CLASSES.wrap}>
          <table className={TABLE_CLASSES.table}>
            <thead className={TABLE_CLASSES.head}>
              <tr>
                <th className={TABLE_CLASSES.headCell}>Loại</th>
                <th className={TABLE_CLASSES.headCell}>Giờ đến đề nghị</th>
                <th className={TABLE_CLASSES.headCell}>Trạng thái</th>
                <th className={TABLE_CLASSES.headCell}>Xử lý</th>
              </tr>
            </thead>
            <tbody>
              {queue.items.map((item) => {
                const decidable = canDecide && item.kind === "AfterHoursArrival";
                return (
                  <tr key={item.requestId} className={TABLE_CLASSES.row} data-testid="arrival-request-row" data-request={item.requestId} data-reservation={item.reservationId}>
                    <td className={TABLE_CLASSES.cell} data-testid="arrival-request-kind">{KIND_LABEL[item.kind]}</td>
                    <td className={TABLE_CLASSES.cell} data-testid="arrival-request-time">{storedTime(item)}</td>
                    <td className={TABLE_CLASSES.cell}><span className={BADGE} data-testid="arrival-request-status">Đã nhận yêu cầu</span></td>
                    <td className={TABLE_CLASSES.cell}>
                      {decidable ? (
                        <div className="flex gap-2">
                          <ActionButton testId="arrival-request-approve" size="sm" disabled={busy} onClick={() => setTarget({ request: item, decision: "Approve", propertyId, staffAccountId })}>Duyệt</ActionButton>
                          <ActionButton testId="arrival-request-decline" size="sm" variant="outline" disabled={busy} onClick={() => setTarget({ request: item, decision: "Decline", propertyId, staffAccountId })}>Từ chối</ActionButton>
                        </div>
                      ) : (
                        <span className="text-xs text-gray-500 dark:text-gray-400" data-testid="arrival-request-readonly">Chỉ xem</span>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      ))}
      {queue.status === "ready" && queue.nextCursor && (
        <div className="flex flex-wrap items-center gap-3">
          <ActionButton testId="arrival-requests-more" variant="outline" disabled={queue.more === "loading" || sending} onClick={() => loadMore(queue.nextCursor!)}>
            {queue.more === "loading" ? "Đang tải…" : "Tải thêm"}
          </ActionButton>
          {typeof queue.more === "object" && <span role="alert" data-testid="arrival-requests-more-error" className="text-sm text-error-600 dark:text-error-400">{queue.more.error}</span>}
        </div>
      )}
      {target && (
        <DialogShell title={target.decision === "Approve" ? "Duyệt yêu cầu đến ngoài giờ" : "Từ chối yêu cầu đến ngoài giờ"} busy={sending} onClose={() => setTarget(null)} testId="arrival-request-dialog">
          <div className="flex flex-col gap-3 text-sm text-gray-700 dark:text-gray-300">
            <p data-testid="arrival-request-dialog-time">Giờ khách đề nghị đến: <span className="font-medium">{storedTime(target.request)}</span>.</p>
            {target.decision === "Approve" ? (
              <p data-testid="arrival-request-dialog-effect">Duyệt: máy chủ sẽ không để hạn no-show của đơn sớm hơn giờ này; nếu đơn đã có hạn muộn hơn thì giữ nguyên. Hạn cuối cùng do máy chủ tính và hiện sau khi duyệt. Việc duyệt không đổi giờ nhận phòng, giá hay phí.</p>
            ) : (
              <p data-testid="arrival-request-dialog-effect">Từ chối: chỉ ghi quyết định này. Hạn no-show của đơn không đổi.</p>
            )}
          </div>
          <DialogActions>
            <ActionButton testId="arrival-request-cancel" variant="outline" disabled={sending} onClick={() => setTarget(null)}>Hủy</ActionButton>
            <ActionButton testId="arrival-request-confirm" disabled={sending} onClick={() => void submit()}>{sending ? "Đang gửi…" : target.decision === "Approve" ? "Xác nhận duyệt" : "Xác nhận từ chối"}</ActionButton>
          </DialogActions>
        </DialogShell>
      )}
    </section>
  );
}
