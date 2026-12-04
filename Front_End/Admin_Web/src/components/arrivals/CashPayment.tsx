"use client";

/**
 * BHA-CHECKOUT-001-PR13D: a Manager records cash received at the desk, from the folio dialog of one Arrivals row, and reconciles an attempt whose result is unknown.
 *
 * Nothing is sent until the Manager has typed an amount AND pressed "Xác nhận đã nhận tiền" on a second step; opening, closing, cancelling, going back, reloading the page and reading the balance again send no POST. The balance
 * shown only helps validate the amount (positive whole đồng, not above it); the server alone decides access, the pilot gates and every business rule.
 *
 * One send, in this order: re-check Staff, Property, booking, the read the amount came from and the amount; take the page's synchronous write slot (a second click sends nothing and mints no key); check that no unconfirmed
 * attempt of this booking is stored; make a key; store the tuple and read it back (no store, no POST); send. A valid receipt (PR13B) is "recorded". No answer, a 5xx or a 2xx that is not the receipt is "Chưa xác nhận được
 * kết quả": the tuple stays, no new attempt for that booking is allowed in this tab, and the balance cannot settle it — only "Đối chiếu bằng lần gửi cũ", which sends the SAME booking, amount and key again (the server then answers
 * the first receipt, or records it for the first time if it never got the earlier request). Reconcile never looks at the balance and never edits the amount.
 *
 * A late answer for a view that is gone is not shown, but its storage outcome still applies (a valid receipt, or a definite refusal of a first send, ends the attempt), so nothing is left locked for no reason. It only ever drops the tuple that was sent: if another attempt is stored under the same name by then, that one stays.
 */

import React, { useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { ActionButton, DialogActions, TextField } from "@/components/website/WebsiteUi";
import { endsAttempt, isCashAmount, newIdempotencyKey, postCashPayment, toCashOutcome, type CashOutcome, type CashReceipt } from "@/lib/api/cashPayment";
import type { FolioBalance } from "@/lib/api/folioBalance";
import { clearPending, gateFor, markFirstSend, pendingOf, savePending, subscribePending, type Gate, type PendingCash } from "@/lib/cashPending";
import { showVnd } from "./arrivalFormat";

const BOX = "rounded-lg border px-4 py-3 text-sm";
const WARN = `${BOX} border-warning-300 bg-warning-50 text-warning-800 dark:border-warning-500/30 dark:bg-warning-500/10 dark:text-warning-200`;
const BAD = `${BOX} border-error-300 bg-error-50 text-error-800 dark:border-error-500/30 dark:bg-error-500/10 dark:text-error-200`;
const GOOD = `${BOX} border-success-300 bg-success-50 text-success-800 dark:border-success-500/30 dark:bg-success-500/10 dark:text-success-200`;

const STORAGE_NOTE = "Trình duyệt không lưu hoặc không đọc được dữ liệu lượt ghi nhận của tab này, nên chưa thể ghi nhận tiền mặt an toàn. Chưa có gì được gửi.";
const OTHER_NOTE = "Trong tab này, một tài khoản Staff khác có lần ghi nhận tiền mặt cho đơn này chưa xác nhận được kết quả. Chưa thể ghi nhận lượt mới: hãy để tài khoản đó đăng nhập lại và bấm “Đối chiếu bằng lần gửi cũ”, hoặc đối chiếu theo quy trình vận hành.";
const gateNote = (gate: Gate) => (gate.state === "other" ? OTHER_NOTE : STORAGE_NOTE);

/** What a refusal says, never the server's text. A 404 says no more than "not available". */
function say(outcome: CashOutcome, mode: "first" | "reconcile"): string {
  let text: string;
  switch (outcome.kind) {
    case "refused":
      text = outcome.status === 404 ? "Thao tác chưa khả dụng cho đơn hoặc cơ sở này."
        : outcome.status === 409 ? "Máy chủ từ chối: đơn đã hủy hoặc chưa có khoản phải thu, hoặc số tiền vượt số dư hiện tại. Hãy đọc lại số dư."
        : outcome.status === 400 ? "Máy chủ báo yêu cầu không hợp lệ."
        : `Máy chủ từ chối yêu cầu (HTTP ${outcome.status}).`;
      break;
    case "rejected": text = `Máy chủ từ chối yêu cầu (HTTP ${outcome.status}).`; break;
    case "denied": text = "Máy chủ từ chối: tài khoản này không có quyền ghi nhận thu tiền mặt tại cơ sở này."; break;
    case "unauthenticated": text = "Phiên đăng nhập Staff của bạn đã kết thúc."; break;
    case "not-sent": text = "Chưa cấu hình kết nối tới máy chủ Admin; chưa gửi gì."; break;
    default: text = "Vẫn chưa xác nhận được kết quả: máy chủ không trả lời rõ."; break;
  }
  if (outcome.kind === "unknown") return `${text} Không có gì bị đổi ở trình duyệt; có thể đối chiếu lại.`;
  return mode === "first" ? `${text} Chưa có khoản thu nào được ghi.` : `${text} Lượt cũ vẫn chưa xác nhận nên chưa thể ghi lại cùng đơn trong tab này.`;
}

type Sent = { outcome: CashOutcome; current: boolean } | { blocked: string } | null;

/** The one place that sends. `null` = nothing was sent (the write slot was taken); `current` = the Staff and Property are still the ones it was sent for. */
function useCashSend(staffAccountId: string, propertyId: string, onBusy?: (busy: boolean) => void) {
  const host = useWebsiteHost();
  const live = useRef({ host, onBusy });
  useEffect(() => {
    live.current = { host, onBusy };
  }, [host, onBusy]);
  const scope = useRef(0);
  useEffect(() => () => void (scope.current += 1), [staffAccountId, propertyId]);
  const [sending, setSending] = useState(false);

  const send = async (prepare: () => PendingCash | string, mode: "first" | "reconcile"): Promise<Sent> => {
    if (!live.current.host.beginWrite()) return null; // synchronous: a second click, or a sign-out in progress, sends nothing
    const prepared = prepare();
    if (typeof prepared === "string") {
      live.current.host.endWrite();
      return { blocked: prepared };
    }
    const mine = scope.current;
    setSending(true);
    live.current.onBusy?.(true);
    if (mode === "first") markFirstSend(prepared, true);
    let outcome: CashOutcome;
    try {
      outcome = toCashOutcome(await postCashPayment(prepared.propertyId, prepared.reservationId, prepared.amount, prepared.key));
    } finally {
      live.current.host.endWrite();
    }
    if (endsAttempt(outcome, mode)) clearPending(prepared); // before the Staff flow below, which can unmount this
    if (mode === "first") markFirstSend(prepared, false);
    const current = scope.current === mine;
    if (current) {
      setSending(false);
      live.current.onBusy?.(false);
      if (outcome.kind === "unauthenticated") live.current.host.onUnauthenticated();
      else if (outcome.kind === "denied") void live.current.host.onDenied();
    }
    return { outcome, current };
  };
  return { sending, send };
}

const GATE_UNKNOWN = "unknown";
function useGate(staffAccountId: string, propertyId: string, reservationId: string): Gate | null {
  const snapshot = useSyncExternalStore(subscribePending, () => JSON.stringify(gateFor(staffAccountId, propertyId, reservationId)), () => GATE_UNKNOWN);
  return useMemo(() => (snapshot === GATE_UNKNOWN ? null : (JSON.parse(snapshot) as Gate)), [snapshot]);
}
function usePendingList(staffAccountId: string, propertyId: string): PendingCash[] {
  const snapshot = useSyncExternalStore(subscribePending, () => JSON.stringify(pendingOf(staffAccountId, propertyId)), () => "[]");
  return useMemo(() => (JSON.parse(snapshot) as PendingCash[] | null) ?? [], [snapshot]);
}

function ReceiptNote({ receipt, lead }: { receipt: CashReceipt; lead: string }) {
  return (
    <div role="status" data-testid="cash-receipt" data-payment={receipt.paymentEntryId} className={GOOD}>
      <p className="font-medium">{lead}</p>
      <p className="mt-1">Biên nhận nội bộ: {showVnd(receipt.amount)} · bút toán <span className="font-mono">{receipt.paymentEntryId}</span> · lúc {receipt.recordedAtUtc} (UTC).</p>
    </div>
  );
}

/** An attempt whose result is unknown, from the stored tuple alone: no balance, no booking row, no amount to choose. */
function ReconcileBlock({ record, onRecorded, onReread, onBusy }: { record: PendingCash; onRecorded: (receipt: CashReceipt) => void; onReread?: () => void; onBusy?: (busy: boolean) => void }) {
  const { sending, send } = useCashSend(record.staffAccountId, record.propertyId, onBusy);
  const [note, setNote] = useState<{ text: string; reread: boolean } | null>(null);
  const reconcile = async () => {
    const sent = await send(() => record, "reconcile");
    if (sent === null || "blocked" in sent || !sent.current) return;
    if (sent.outcome.kind === "recorded") {
      onRecorded(sent.outcome.receipt);
      return;
    }
    setNote({ text: say(sent.outcome, "reconcile"), reread: sent.outcome.kind === "refused" && sent.outcome.status === 409 });
  };
  return (
    <div role="alert" data-testid="cash-unconfirmed" className={WARN}>
      <p className="font-medium">Chưa xác nhận được kết quả</p>
      <p className="mt-1">
        Lần ghi nhận {showVnd(record.amount)} tiền mặt cho đơn <span className="font-mono">{record.reservationId}</span> đã được gửi nhưng chưa biết máy chủ có ghi hay không. Số dư không cho biết điều đó. Chưa thể ghi nhận lượt mới cho đơn này trong tab này.
      </p>
      <p className="mt-1">
        “Đối chiếu bằng lần gửi cũ” gửi lại đúng đơn, số tiền và mã chống gửi trùng của lần trước. Nếu máy chủ đã ghi, bạn nhận lại biên nhận cũ và không có khoản thu nào thêm; nếu máy chủ chưa nhận lần trước, lượt này ghi khoản thu lần đầu.
      </p>
      {note && <p className="mt-2 font-medium" data-testid="cash-reconcile-note">{note.text}</p>}
      <div className="mt-3 flex flex-wrap gap-3">
        <ActionButton testId="cash-reconcile" onClick={() => void reconcile()} disabled={sending}>{sending ? "Đang đối chiếu…" : "Đối chiếu bằng lần gửi cũ"}</ActionButton>
        {note?.reread && onReread && <ActionButton testId="cash-reread" variant="outline" onClick={onReread}>Đọc lại số dư</ActionButton>}
      </div>
    </div>
  );
}

type Phase =
  | { k: "idle" }
  | { k: "entering" | "confirming"; scope: string; amount: string }
  | { k: "done"; receipt: CashReceipt; lead: string }
  | { k: "failed"; message: string; reread: boolean };

function amountError(text: string, due: string): string | null {
  if (!/^[1-9][0-9]*$/.test(text)) return "Chỉ nhập chữ số của một số đồng nguyên dương: không bắt đầu bằng 0, không dấu phân cách.";
  if (!isCashAmount(text)) return "Số tiền vượt giới hạn cho phép.";
  return BigInt(text) > BigInt(due) ? `Số tiền vượt số dư đang hiển thị (${showVnd(due)}).` : null;
}

export interface CashSectionProps {
  staffAccountId: string;
  propertyId: string;
  reservationId: string;
  bookingLabel: string;
  /** The balance this dialog just read, or `null` while it reads, failed, or has nothing to show. */
  balance: FolioBalance | null;
  /** Which successful read `balance` came from. */
  readId: number | null;
  canRecord: boolean;
  onReread: () => void;
  onBusy: (busy: boolean) => void;
}

export function CashPaymentSection({ staffAccountId, propertyId, reservationId, bookingLabel, balance, readId, canRecord, onReread, onBusy }: CashSectionProps) {
  const gate = useGate(staffAccountId, propertyId, reservationId);
  const { sending, send } = useCashSend(staffAccountId, propertyId, onBusy);
  const [phase, setPhase] = useState<Phase>({ k: "idle" });
  if (!canRecord || gate === null) return null;

  const due = balance?.ledgerState === "Recorded" && BigInt(balance.balanceDueAmount) > BigInt(0) ? balance.balanceDueAmount : null;
  const scopeNow = `${staffAccountId}|${propertyId}|${reservationId}|${readId}`;
  // A form belongs to the read it was opened on: a new read, a failed one or a read in progress closes it.
  const form = (phase.k === "entering" || phase.k === "confirming") && due !== null && phase.scope === scopeNow ? phase : null;
  const recorded = (receipt: CashReceipt, lead: string) => {
    setPhase({ k: "done", receipt, lead });
    onReread();
  };

  const confirm = async () => {
    if (form?.k !== "confirming" || due === null || amountError(form.amount, due) !== null) {
      setPhase({ k: "idle" });
      return;
    }
    const amount = form.amount;
    const sent = await send(() => {
      const now = gateFor(staffAccountId, propertyId, reservationId);
      if (now.state !== "free") return gateNote(now);
      let key: string;
      try {
        key = newIdempotencyKey();
      } catch {
        return "Trình duyệt không tạo được mã chống gửi trùng nên chưa gửi gì.";
      }
      const record: PendingCash = { staffAccountId, propertyId, reservationId, amount, key };
      return savePending(record) ? record : STORAGE_NOTE;
    }, "first");
    if (sent === null) return;
    if ("blocked" in sent) {
      setPhase({ k: "failed", message: sent.blocked, reread: false });
      return;
    }
    if (!sent.current) return;
    const { outcome } = sent;
    if (outcome.kind === "recorded") recorded(outcome.receipt, "Đã ghi nhận tiền mặt.");
    else if (outcome.kind === "unknown") setPhase({ k: "idle" }); // the stored tuple now offers the reconcile
    else setPhase({ k: "failed", message: say(outcome, "first"), reread: outcome.kind === "refused" && outcome.status === 409 });
  };

  const error = form && form.amount !== "" && due !== null ? amountError(form.amount, due) : null;
  return (
    <div className="flex flex-col gap-3" data-testid="cash-section">
      {phase.k === "done" && <ReceiptNote receipt={phase.receipt} lead={phase.lead} />}
      {phase.k === "failed" && (
        <div role="alert" data-testid="cash-failed" className={BAD}>
          <p>{phase.message}</p>
          {phase.reread && <div className="mt-2"><ActionButton testId="cash-reread" variant="outline" onClick={onReread}>Đọc lại số dư</ActionButton></div>}
        </div>
      )}
      {gate.state === "own" && !gate.firstSend ? (
        <ReconcileBlock record={gate.record} onRecorded={(receipt) => recorded(receipt, "Đã đối chiếu: máy chủ xác nhận khoản thu này.")} onReread={onReread} onBusy={onBusy} />
      ) : gate.state !== "free" && gate.state !== "own" ? (
        due !== null && <p className={WARN} data-testid="cash-blocked">{gateNote(gate)}</p>
      ) : form?.k === "entering" ? (
        <div className={`${BOX} flex flex-col gap-3 border-gray-200 dark:border-gray-800`} data-testid="cash-form">
          <p className="font-medium" data-testid="cash-reminder">Chỉ ghi nhận sau khi bạn đã nhận đủ số tiền mặt này từ khách. Chưa có gì được gửi cho đến khi bạn xác nhận ở bước sau.</p>
          <TextField label="Số tiền mặt đã thu (đồng)" value={form.amount} onChange={(amount) => setPhase({ ...form, amount })} inputMode="numeric" testId="cash-amount" error={error} hint={`Tối đa bằng số dư đang hiển thị: ${showVnd(due!)}.`} autoFocus />
          <DialogActions>
            <ActionButton testId="cash-cancel" variant="outline" onClick={() => setPhase({ k: "idle" })}>Hủy</ActionButton>
            <ActionButton testId="cash-continue" disabled={form.amount === "" || error !== null} onClick={() => setPhase({ ...form, k: "confirming" })}>Tiếp tục</ActionButton>
          </DialogActions>
        </div>
      ) : form?.k === "confirming" ? (
        <div className={`${BOX} flex flex-col gap-2 border-gray-200 dark:border-gray-800`} data-testid="cash-confirm-step">
          <p className="font-medium" data-testid="cash-confirm-text">Xác nhận đã nhận {showVnd(form.amount)} tiền mặt cho đơn {bookingLabel}?</p>
          <p>Chỉ bấm xác nhận khi tiền đã ở trong tay bạn. Khoản này được ghi vào sổ folio của máy chủ; màn hình này không có nút sửa hay xóa.</p>
          <DialogActions>
            <ActionButton testId="cash-back" variant="outline" disabled={sending} onClick={() => setPhase({ ...form, k: "entering" })}>Quay lại</ActionButton>
            <ActionButton testId="cash-confirm" disabled={sending} onClick={() => void confirm()}>{sending ? "Đang gửi…" : "Xác nhận đã nhận tiền"}</ActionButton>
          </DialogActions>
        </div>
      ) : (
        due !== null && <div><ActionButton testId="cash-open" variant="outline" onClick={() => setPhase({ k: "entering", scope: scopeNow, amount: "" })}>Ghi nhận tiền mặt đã thu</ActionButton></div>
      )}
    </div>
  );
}

/**
 * Outside the Arrivals list on purpose: a booking that has left the list (or a list that failed) must not take the reconcile away. It shows this Staff member's own unconfirmed attempts at the selected Property, read from
 * this tab's storage after the gate has confirmed Staff and Property, and it never invents a booking row.
 */
export function UnconfirmedCashPanel({ staffAccountId, propertyId, canRecord }: { staffAccountId: string; propertyId: string; canRecord: boolean }) {
  const records = usePendingList(staffAccountId, propertyId);
  const [receipt, setReceipt] = useState<{ receipt: CashReceipt; lead: string } | null>(null);
  if (!canRecord || (records.length === 0 && !receipt)) return null;
  return (
    <div className="flex flex-col gap-3" data-testid="cash-pending-panel">
      {receipt && <ReceiptNote receipt={receipt.receipt} lead={receipt.lead} />}
      {records.map((record) => (
        <ReconcileBlock key={record.reservationId} record={record} onRecorded={(r) => setReceipt({ receipt: r, lead: "Đã đối chiếu: máy chủ xác nhận khoản thu này. Số dư của đơn đọc lại được từ danh sách Khách đến nếu đơn còn ở đó." })} />
      ))}
    </div>
  );
}
