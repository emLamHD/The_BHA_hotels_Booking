"use client";

import React, { FC, Fragment, useEffect, useRef, useState } from "react";
import { Dialog, Transition } from "@headlessui/react";
import ButtonPrimary from "@/shared/ButtonPrimary";
import ButtonSecondary from "@/shared/ButtonSecondary";
import { useApiMessage } from "@/lib/i18n/apiMessage";
import { useI18n } from "@/lib/i18n/I18nProvider";
import { MANAGE, cancelOffered, type AfterHoursState, type CancelState, type SaveState } from "@/lib/reservationManagement";
import type { ManagedReservation } from "@/lib/api/reservationManagementService";

/**
 * BHA-CHECKOUT-001-PR12B: "Cancel booking" on the management page. The action shows only while `cancelOffered` says so (the server's `canSelfCancel`, a Confirmed booking, nothing of this view unsettled);
 * opening or dismissing the dialog sends nothing, and only "Confirm cancellation" calls `onConfirm` (which the controller turns into one POST). The dialog is local to this component, so whatever removes
 * the details (another booking or identity, sign-out, a return from the background, unmount) removes it too. Nothing here promises a fee or a refund.
 */
const ManageCancel: FC<{
  reservation: ManagedReservation;
  save: SaveState;
  cancel: CancelState;
  afterHours?: AfterHoursState;
  onConfirm: () => void;
  onCheckAgain: () => void;
}> = ({ reservation, save, cancel, afterHours, onConfirm, onCheckAgain }) => {
  const { t, has } = useI18n();
  const message = useApiMessage();
  const [open, setOpen] = useState(false);
  const keepRef = useRef<HTMLButtonElement>(null);
  const statusRef = useRef<HTMLDivElement>(null);
  const offered = cancelOffered(reservation, save, cancel, afterHours);

  // The action leaves the page as soon as the cancellation starts, so focus moves to the status line instead of being lost with the button (again one tick after the dialog has finished leaving: its focus trap otherwise drops focus to the page when it unmounts, seen in the browser smoke).
  useEffect(() => {
    if (cancel.status === "sending" || cancel.status === "done") statusRef.current?.focus();
  }, [cancel.status]);

  const statusKey =
    cancel.status === "sending" ? MANAGE.cancelSending
    : cancel.status === "verifying" ? MANAGE.cancelVerifying
    : cancel.status === "unverified" ? MANAGE.cancelUnverified
    : cancel.status === "done" ? MANAGE.cancelDone
    : "";
  const errorKey = cancel.status === "error" || cancel.status === "conflict" ? cancel.messageKey : "";
  const canCheckAgain = cancel.status === "unverified" || (cancel.status === "conflict" && !cancel.checking);
  if (!offered && !statusKey && !errorKey) return null;

  const confirm = () => {
    setOpen(false);
    onConfirm();
  };

  return (
    <div className="space-y-4" data-testid="manage-cancel">
      <div ref={statusRef} tabIndex={-1} role="status" aria-live="polite" className="outline-none" data-testid="manage-cancel-status">
        {statusKey && <p className={`text-sm ${cancel.status === "done" ? "text-green-600 dark:text-green-400" : "text-neutral-6000 dark:text-neutral-300"}`}>{t(statusKey)}</p>}
      </div>
      {errorKey && <p role="alert" className="text-sm text-red-600 dark:text-red-400" data-testid="manage-cancel-error">{has(errorKey) ? t(errorKey) : message(errorKey)}</p>}
      <div className="flex flex-wrap gap-3">
        {canCheckAgain && <ButtonSecondary type="button" onClick={onCheckAgain}>{t(MANAGE.etaCheckAgain)}</ButtonSecondary>}
        {offered && <ButtonSecondary type="button" onClick={() => setOpen(true)}>{t(MANAGE.cancelAction)}</ButtonSecondary>}
      </div>
      <Transition appear show={open && offered} as={Fragment} afterLeave={() => { if (statusKey) setTimeout(() => statusRef.current?.focus(), 0); }}>
        <Dialog as="div" className="relative z-50" onClose={() => setOpen(false)} initialFocus={keepRef}>
          <Transition.Child as={Fragment} enter="duration-200" enterFrom="opacity-0" enterTo="opacity-100" leave="duration-150" leaveFrom="opacity-100" leaveTo="opacity-0">
            <div className="fixed inset-0 bg-black/60 dark:bg-black/70" aria-hidden="true" />
          </Transition.Child>
          <div className="fixed inset-0 flex items-center justify-center overflow-y-auto p-4">
            <Transition.Child as={Fragment} enter="duration-200" enterFrom="opacity-0 scale-95" enterTo="opacity-100 scale-100" leave="duration-150" leaveFrom="opacity-100 scale-100" leaveTo="opacity-0 scale-95">
              <Dialog.Panel data-testid="manage-cancel-dialog" className="w-full max-w-lg space-y-5 rounded-2xl bg-white p-6 shadow-xl dark:bg-neutral-800">
                <Dialog.Title className="text-xl font-semibold">{t(MANAGE.cancelTitle)}</Dialog.Title>
                <Dialog.Description className="text-sm text-neutral-6000 dark:text-neutral-300">{t(MANAGE.cancelBody)}</Dialog.Description>
                <div className="flex flex-col-reverse gap-3 sm:flex-row sm:justify-end">
                  <button ref={keepRef} type="button" data-testid="manage-cancel-keep" onClick={() => setOpen(false)} className="nc-Button relative h-auto inline-flex items-center justify-center rounded-full transition-colors text-sm sm:text-base font-medium px-4 py-3 sm:px-6 bg-white text-neutral-700 border border-neutral-200 hover:bg-neutral-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-primary-6000 dark:bg-neutral-900 dark:text-neutral-200 dark:border-neutral-700">
                    {t(MANAGE.cancelKeep)}
                  </button>
                  <ButtonPrimary type="button" onClick={confirm}>{t(MANAGE.cancelConfirm)}</ButtonPrimary>
                </div>
              </Dialog.Panel>
            </Transition.Child>
          </div>
        </Dialog>
      </Transition>
    </div>
  );
};

export default ManageCancel;
