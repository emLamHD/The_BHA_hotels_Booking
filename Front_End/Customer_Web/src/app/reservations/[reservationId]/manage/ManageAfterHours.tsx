"use client";

import React, { FC, FormEvent, useEffect, useRef, useState } from "react";
import ButtonPrimary from "@/shared/ButtonPrimary";
import ButtonSecondary from "@/shared/ButtonSecondary";
import { useApiMessage } from "@/lib/i18n/apiMessage";
import { useDateFormat } from "@/lib/i18n/dates";
import { useI18n } from "@/lib/i18n/I18nProvider";
import { MANAGE, afterHoursOffered, arrivalDates, formatInstantAt, type AfterHoursState, type CancelState, type SaveState } from "@/lib/reservationManagement";
import type { AfterHoursRequest, ManagedReservation } from "@/lib/api/reservationManagementService";

const FIELD =
  "block w-full rounded-2xl border border-neutral-200 bg-white px-4 py-3 text-sm focus:border-primary-300 focus:ring focus:ring-primary-200 focus:ring-opacity-50 dark:border-neutral-700 dark:bg-neutral-900";

/**
 * BHA-CHECKOUT-001-PR12H: "After-hours arrival" on the management page. What is shown is only what the controller holds for exactly this booking and identity: the stored request exactly as the server's GET states it
 * (Pending is "received, not approved yet"; the approved deadline is the snapshot of the decision), and, only while `afterHoursOffered` says so, one form whose button asks the controller for one POST.
 * Date and time are the property's own wall clock (nothing is converted through the browser's zone); the server judges them.
 */
const RequestView: FC<{ request: AfterHoursRequest }> = ({ request }) => {
  const { t, formatLocale } = useI18n();
  const dates = useDateFormat();
  const zone = request.timeZoneId;
  const label =
    request.status === "Pending" ? MANAGE.afterHoursPending
    : request.status === "Approved" ? MANAGE.afterHoursApproved
    : MANAGE.afterHoursDeclined;
  return (
    <div className="space-y-2 rounded-2xl border border-neutral-200 p-4 dark:border-neutral-700" data-testid="manage-ah-request" data-status={request.status}>
      <p className="font-medium" data-testid="manage-ah-status">{t(label)}</p>
      <p className="text-sm text-neutral-6000 dark:text-neutral-300" data-testid="manage-ah-requested">{t(MANAGE.afterHoursRequested, { date: dates.stayDate(request.arrivalDate), time: request.arrivalTime, zone })}</p>
      {request.status === "Pending" && <p className="text-sm text-neutral-6000 dark:text-neutral-300">{t(MANAGE.afterHoursPendingNote)}</p>}
      {request.status === "Approved" && request.approvedNoShowDeadlineUtc && (
        <>
          <p className="text-sm font-medium" data-testid="manage-ah-deadline">{t(MANAGE.afterHoursDeadline, { deadline: formatInstantAt(request.approvedNoShowDeadlineUtc, formatLocale, zone), zone })}</p>
          <p className="text-sm text-neutral-6000 dark:text-neutral-300">{t(MANAGE.afterHoursDeadlineNote)}</p>
        </>
      )}
    </div>
  );
};

const ManageAfterHours: FC<{
  reservation: ManagedReservation;
  save: SaveState;
  cancel: CancelState;
  afterHours: AfterHoursState;
  onSubmit: (date: string, time: string) => void;
  onCheckAgain: () => void;
}> = ({ reservation, save, cancel, afterHours, onSubmit, onCheckAgain }) => {
  const { t, has } = useI18n();
  const dates = useDateFormat();
  const message = useApiMessage();
  const [first, second] = arrivalDates(reservation.checkIn);
  const [date, setDate] = useState(first);
  const [time, setTime] = useState("");
  // Another booking shows a clean form.
  useEffect(() => {
    setDate(first);
    setTime("");
  }, [first, reservation.reservationId]);

  const { read, submit } = afterHours;
  const progressRef = useRef<HTMLDivElement>(null);
  // The form leaves the page as soon as the send starts, so focus moves to the status line instead of being lost with the button (as the cancel action does).
  useEffect(() => {
    if (submit.status === "sending" || submit.status === "received") progressRef.current?.focus();
  }, [submit.status]);
  if (read.status === "idle" || read.status === "unavailable") return null;

  const offered = afterHoursOffered(reservation, save, cancel, afterHours);
  const busy = submit.status === "sending" || submit.status === "verifying" || (submit.status === "conflict" && submit.checking);
  const canCheckAgain = !busy && (read.status === "error" || submit.status === "unverified" || (submit.status === "conflict" && !submit.checking));
  const statusText =
    read.status === "loading" && submit.status === "idle" ? t(MANAGE.afterHoursLoading)
    : submit.status === "sending" ? t(MANAGE.afterHoursSending)
    : submit.status === "verifying" ? t(MANAGE.afterHoursVerifying)
    : submit.status === "received" ? t(MANAGE.afterHoursReceived)
    : submit.status === "unverified" ? t(MANAGE.afterHoursUnverified)
    : "";
  const errorKey = submit.status === "error" || submit.status === "conflict" ? submit.messageKey : read.status === "error" ? MANAGE.afterHoursReadError : "";
  const zone = reservation.propertyTimeZoneId;
  const dateId = "manage-ah-date";
  const timeId = "manage-ah-time";
  const noteId = "manage-ah-note";

  const send = (event: FormEvent) => {
    event.preventDefault();
    onSubmit(date, time);
  };

  return (
    <section className="space-y-5" aria-labelledby="manage-ah-title" data-testid="manage-after-hours">
      <h3 id="manage-ah-title" className="text-2xl font-semibold">{t(MANAGE.afterHoursTitle)}</h3>
      {read.status === "ready" && read.data.request && <RequestView request={read.data.request} />}
      <div ref={progressRef} tabIndex={-1} className="min-h-[1.5rem] outline-none" role="status" aria-live="polite" data-testid="manage-ah-progress">
        {statusText && <p className={`text-sm ${submit.status === "received" ? "text-green-600 dark:text-green-400" : "text-neutral-6000 dark:text-neutral-300"}`}>{statusText}</p>}
      </div>
      {errorKey && <p role="alert" className="text-sm text-red-600 dark:text-red-400" data-testid="manage-ah-error">{has(errorKey) ? t(errorKey) : message(errorKey)}</p>}
      {offered && (
        <form className="space-y-5" onSubmit={send} noValidate data-testid="manage-ah-form">
          <p id={noteId} className="text-sm text-neutral-6000 dark:text-neutral-300">{t(MANAGE.afterHoursHelp, { zone })}</p>
          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor={dateId} className="mb-1 block text-sm font-medium">{t(MANAGE.etaDate)}</label>
              <select id={dateId} className={FIELD} value={date} aria-describedby={noteId} onChange={(e) => setDate(e.target.value)}>
                {[first, second].map((value) => (
                  <option key={value} value={value}>{dates.stayDate(value)}</option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor={timeId} className="mb-1 block text-sm font-medium">{t(MANAGE.etaTime)}</label>
              <input id={timeId} type="time" step={60} className={FIELD} value={time} aria-describedby={noteId} onChange={(e) => setTime(e.target.value)} />
            </div>
          </div>
          <ButtonPrimary type="submit">{t(MANAGE.afterHoursSend)}</ButtonPrimary>
        </form>
      )}
      {canCheckAgain && (
        <div className="flex flex-wrap gap-3">
          <ButtonSecondary type="button" onClick={onCheckAgain}>{t(MANAGE.etaCheckAgain)}</ButtonSecondary>
        </div>
      )}
    </section>
  );
};

export default ManageAfterHours;
