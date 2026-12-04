"use client";

/**
 * BHA-CHECKOUT-001-PR13C: "Xem số dư" on one Arrivals row. A Manager reads what the folio ledger says about ONE booking (PR13A). Read only: no form, no payment, no POST.
 *
 * Honest parts: the dialog is mounted per opening (the Arrivals list keys it by Staff, Property, booking and opening count), so it sends exactly one GET when it opens and none before; a read again happens only when
 * the Manager presses "Đọc lại" (a shown balance) or "Thử lại" (after a failure). Closing it, switching booking/Property/Staff, signing out or leaving the page unmounts it: the read is aborted, the figures are gone, and an answer that arrives later (even after its
 * abort, even for the same booking opened again) is dropped by this mount's generation. Nothing is stored in the browser. Money is the server's string, shown by text only (never a JS number); a negative balance is an
 * overpayment; "NotRecorded" means the ledger has no charge yet — not 0 and not "unpaid". The server alone decides access: 403 and 404 are said as such, 404 without guessing why.
 */

import React, { useCallback, useEffect, useRef, useState } from "react";
import { useWebsiteHost } from "@/components/website/WebsiteAccessGate";
import { ActionButton, DialogActions, DialogShell, ErrorPanel, LoadingPanel } from "@/components/website/WebsiteUi";
import { readFolioBalance, type FolioBalance } from "@/lib/api/folioBalance";
import { showVnd } from "./arrivalFormat";

type View = { status: "loading" } | { status: "ready"; balance: FolioBalance } | { status: "error"; message: string };

export interface FolioBalanceTarget {
  reservationId: string;
  confirmationNumber: string;
  guestDisplayName: string;
}

const sign = (balanceDue: string) => (balanceDue.startsWith("-") ? "negative" : balanceDue === "0" ? "zero" : "positive");

const SENTENCE = {
  positive: (due: string) => `Còn phải thu ${showVnd(due)}.`,
  zero: () => "Đã thu đủ: số dư bằng 0 ₫.",
  negative: (due: string) => `Thu vượt ${showVnd(due.slice(1))}: khách đã trả nhiều hơn khoản phải thu.`,
} as const;

export default function FolioBalanceDialog({ propertyId, target, onClose }: { propertyId: string; target: FolioBalanceTarget; onClose: () => void }) {
  const host = useWebsiteHost();
  const hostRef = useRef(host);
  useEffect(() => {
    hostRef.current = host;
  }, [host]);
  const [view, setView] = useState<View>({ status: "loading" });
  const generation = useRef(0);
  const controller = useRef<AbortController | null>(null);
  const { reservationId } = target;

  const fetchNow = useCallback(async () => {
    controller.current?.abort();
    const mine = ++generation.current;
    const next = new AbortController();
    controller.current = next;
    const result = await readFolioBalance(propertyId, reservationId, next.signal);
    if (generation.current !== mine || next.signal.aborted) return; // an older read, or one answered after its abort
    switch (result.kind) {
      case "ok":
        setView({ status: "ready", balance: result.data });
        return;
      case "unauthenticated":
        setView({ status: "error", message: "Phiên đăng nhập Staff của bạn đã kết thúc." });
        hostRef.current.onUnauthenticated();
        return;
      case "denied":
        setView({ status: "error", message: "Máy chủ từ chối: tài khoản này không có quyền xem số dư folio tại cơ sở này." });
        void hostRef.current.onDenied();
        return;
      case "refused":
        setView({ status: "error", message: result.status === 404 ? "Số dư chưa khả dụng cho đơn này." : `Máy chủ từ chối yêu cầu (HTTP ${result.status}).` });
        return;
      case "unverified":
      case "network":
      case "error":
      case "invalid-response":
      case "config":
        setView({ status: "error", message: result.message });
    }
  }, [propertyId, reservationId]);

  // A read again empties the view first: the previous figures are never kept as if they were the current answer.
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

  return (
    <DialogShell title="Số dư folio" busy={false} onClose={onClose} testId="folio-balance-dialog" wide>
      <div className="flex flex-col gap-3 text-sm text-gray-700 dark:text-gray-300">
        <p data-testid="folio-balance-booking">
          <span className="font-medium">{target.guestDisplayName}</span> · <span className="font-mono">{target.confirmationNumber}</span>
        </p>
        {/* The Admin's shared panels: the error one carries the "Thử lại" that reads again. */}
        {view.status === "loading" && <div data-testid="folio-balance-loading"><LoadingPanel what="số dư folio" /></div>}
        {view.status === "error" && <div data-testid="folio-balance-error"><ErrorPanel message={view.message} onRetry={reload} /></div>}
        {view.status === "ready" && view.balance.ledgerState === "NotRecorded" && (
          <div data-testid="folio-balance-not-recorded" className="rounded-lg border border-gray-200 px-4 py-3 dark:border-gray-800">
            <p className="font-medium text-gray-800 dark:text-white/90">Chưa ghi nhận số dư folio</p>
            <p className="mt-1">Sổ folio của đơn này chưa có khoản phải thu nào, nên chưa biết khách còn nợ hay đã trả. Đây không phải số dư 0 và không có nghĩa khách chưa trả tiền.</p>
          </div>
        )}
        {view.status === "ready" && view.balance.ledgerState === "Recorded" && (
          <RecordedBalance balance={view.balance} />
        )}
        <p className="text-xs text-gray-500 dark:text-gray-400">Chỉ để xem, đọc từ sổ folio của máy chủ. Màn hình này không ghi nhận thu tiền.</p>
      </div>
      <DialogActions>
        {view.status === "ready" && <ActionButton testId="folio-balance-reload" variant="outline" onClick={reload}>Đọc lại</ActionButton>}
        <ActionButton testId="folio-balance-close" onClick={onClose}>Đóng</ActionButton>
      </DialogActions>
    </DialogShell>
  );
}

function RecordedBalance({ balance }: { balance: Extract<FolioBalance, { ledgerState: "Recorded" }> }) {
  const kind = sign(balance.balanceDueAmount);
  return (
    <div data-testid="folio-balance-recorded" data-sign={kind} className="flex flex-col gap-3">
      <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-1">
        <dt>Khoản phải thu</dt>
        <dd className="text-right font-mono" data-testid="folio-receivable">{showVnd(balance.receivableAmount)}</dd>
        <dt>Đã thu</dt>
        <dd className="text-right font-mono" data-testid="folio-collected">{showVnd(balance.collectedAmount)}</dd>
        <dt className="font-medium text-gray-800 dark:text-white/90">Số dư</dt>
        <dd className="text-right font-mono font-medium text-gray-800 dark:text-white/90" data-testid="folio-balance-due">{showVnd(balance.balanceDueAmount)}</dd>
      </dl>
      <p data-testid="folio-balance-meaning" className="font-medium text-gray-800 dark:text-white/90">{SENTENCE[kind](balance.balanceDueAmount)}</p>
    </div>
  );
}
