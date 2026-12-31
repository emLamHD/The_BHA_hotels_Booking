"use client";

import React, { FC, FormEvent, useEffect, useRef, useSyncExternalStore } from "react";
import Input from "@/shared/Input";
import ButtonPrimary from "@/shared/ButtonPrimary";
import ButtonSecondary from "@/shared/ButtonSecondary";
import ConfirmedPrice from "@/components/ConfirmedPrice";
import { useBookingHoldFlow } from "@/app/BookingHoldProvider";
import { useCustomerSession } from "@/app/CustomerSessionProvider";
import { getOnlinePaymentMarker } from "@/lib/api/onlinePayment";
import { formatAsGiven } from "@/lib/i18n/display";
import { useApiMessage } from "@/lib/i18n/apiMessage";
import { useDateFormat } from "@/lib/i18n/dates";
import { useI18n } from "@/lib/i18n/I18nProvider";

/** Whether this tab's "an online payment may be pending" marker is active. False on the server render. */
export function useOnlinePaymentPending(): boolean {
  const marker = getOnlinePaymentMarker();
  return useSyncExternalStore(marker.subscribe, marker.isActive, () => false);
}

/** Whether the server's time for the attempt this page read back has run out. */
function useOnlinePaymentElapsed(): boolean {
  const marker = getOnlinePaymentMarker();
  return useSyncExternalStore(marker.subscribe, marker.hasElapsed, () => false);
}

/** Neutral status after a reload: nothing is resent and no new online payment starts while the marker is active. */
export const PendingOnlinePaymentNotice: FC<{ className?: string }> = ({ className = "" }) => {
  const { t } = useI18n();
  return (
    <p
      role="status"
      data-testid="online-pending"
      className={`rounded-2xl border border-neutral-200 bg-neutral-50 p-4 text-sm text-neutral-700 dark:border-neutral-700 dark:bg-neutral-800 dark:text-neutral-200 ${className}`}
    >
      {t("customer.online.pending")}
    </p>
  );
};

/**
 * BHA-CHECKOUT-001-R16-01B: the "pay in full online" form. Like the other booking panels it renders only from the
 * app-level flow. It ends at "the request was created and read back": there is no link to a payment page here.
 */
const OnlinePaymentPanel: FC<{ className?: string }> = ({ className = "" }) => {
  const { state, updateContact, submitOnline, retryOnlineExact } = useBookingHoldFlow();
  const { state: session, refreshSession } = useCustomerSession();
  const { t, formatLocale } = useI18n();
  const message = useApiMessage();
  const dates = useDateFormat();
  const pending = useOnlinePaymentPending();
  const elapsed = useOnlinePaymentElapsed();
  const { phase, offer, offerLabel, contact, fieldErrors, errorMessage, online } = state;
  const headingRef = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    headingRef.current?.focus();
    // Headline changes only (a new selection or a resolved outcome), never on a keystroke.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phase, offer?.roomTypeId, offer?.ratePlanId, online.ready]);

  useEffect(() => {
    if (!fieldErrors) return;
    const first = (["fullName", "email", "phone"] as const).find((field) => fieldErrors[field]);
    if (first) document.getElementById(`online-${first === "fullName" ? "full-name" : first}`)?.focus();
  }, [fieldErrors]);

  if (!offer) return null;
  const locked = phase === "submitting" || phase === "uncertain";
  const verifying = session.status === "loading" || session.status === "unknown";
  const card = `nc-OnlinePaymentPanel rounded-3xl border border-neutral-200/80 dark:border-neutral-700 bg-white dark:bg-neutral-900 p-6 space-y-4 ${className}`;
  const heading = (text: string) => (
    <h3 ref={headingRef} tabIndex={-1} className="text-lg font-semibold outline-none">
      {text}
    </h3>
  );

  if (online.ready) {
    // Past the server's deadline nothing is presented as payable or held any more.
    return (
      <div data-testid={elapsed ? "online-elapsed" : "online-ready"} className={card}>
        {heading(t(elapsed ? "customer.online.heading" : "customer.online.ready.title"))}
        <p className="text-sm text-neutral-500 dark:text-neutral-400">{offerLabel}</p>
        <p role="status" className="text-sm text-neutral-600 dark:text-neutral-300">
          {elapsed
            ? t("customer.online.error.expired")
            : t("customer.online.ready.body", {
                total: formatAsGiven(Number(online.ready.totalAmount), "VND", formatLocale),
                time: dates.instant(online.ready.expiresAtUtc),
              })}
        </p>
      </div>
    );
  }

  const field = (id: "full-name" | "email" | "phone", prop: "fullName" | "email" | "phone", type: string, auto: string, label: string) => (
    <div>
      <label htmlFor={`online-${id}`} className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1">
        {label}
      </label>
      <Input
        id={`online-${id}`}
        type={type}
        autoComplete={auto}
        value={contact[prop]}
        disabled={locked}
        onChange={(event) => updateContact({ ...contact, [prop]: event.target.value })}
        aria-invalid={!!fieldErrors?.[prop]}
        aria-describedby={fieldErrors?.[prop] ? `online-${id}-error` : undefined}
      />
      {fieldErrors?.[prop] && (
        <p id={`online-${id}-error`} role="alert" className="mt-1 text-xs text-red-600 dark:text-red-400">
          {message(fieldErrors[prop] as string)}
        </p>
      )}
    </div>
  );

  return (
    <div data-testid="online-payment-panel" className={card}>
      {heading(t("customer.online.heading"))}
      <p className="text-sm text-neutral-500 dark:text-neutral-400">{offerLabel}</p>

      <ConfirmedPrice quote={offer.quote} label={t("customer.booking.priceChanged.confirming")} />
      <p className="text-sm text-neutral-600 dark:text-neutral-300">
        {t("customer.online.note", { total: formatAsGiven(offer.quote.totalAmount, offer.quote.currencyCode, formatLocale) })}
      </p>

      {pending && !locked && <PendingOnlinePaymentNotice />}

      <div role="status" aria-live="polite" className="text-sm text-neutral-600 dark:text-neutral-300">
        {session.status === "anonymous" && t("customer.direct.owner.guest")}
        {session.status === "authenticated" && t("customer.online.guestOnly")}
        {verifying && (
          <span className="flex flex-wrap items-center gap-3">
            {t("customer.direct.owner.verifying")}
            <ButtonSecondary type="button" onClick={refreshSession} disabled={session.status === "loading"}>
              {t("customer.direct.owner.reverify")}
            </ButtonSecondary>
          </span>
        )}
      </div>

      <form
        onSubmit={(event: FormEvent<HTMLFormElement>) => {
          event.preventDefault();
          submitOnline();
        }}
        noValidate
        className="space-y-4"
      >
        {field("full-name", "fullName", "text", "name", t("customer.booking.hold.fullName"))}
        {field("email", "email", "email", "email", t("customer.booking.hold.email"))}
        {field("phone", "phone", "tel", "tel", t("customer.booking.hold.phone"))}

        {phase === "submitting" && (
          <div role="status" aria-live="polite" className="text-sm text-neutral-500 dark:text-neutral-400">
            {t("customer.online.sending")}
          </div>
        )}

        {phase === "known-error" && errorMessage && (
          <div role="alert" data-testid="online-error" className="text-sm text-red-600 dark:text-red-400">
            {message(errorMessage)}
          </div>
        )}

        {phase === "uncertain" && (
          <div role="alert" data-testid="online-uncertain" className="space-y-2 text-sm text-amber-700 dark:text-amber-400">
            <p>{t("customer.online.uncertain")}</p>
            {online.retryErrorMessage && <p data-testid="online-retry-rejected">{message(online.retryErrorMessage)}</p>}
            <ButtonSecondary type="button" onClick={retryOnlineExact}>
              {t("customer.direct.retry")}
            </ButtonSecondary>
          </div>
        )}

        {phase !== "uncertain" && (
          <ButtonPrimary
            type="submit"
            loading={phase === "submitting"}
            disabled={locked || pending || online.priceChanged || session.status !== "anonymous"}
          >
            {phase === "submitting" ? t("customer.online.sending") : t("customer.online.confirm")}
          </ButtonPrimary>
        )}
      </form>
    </div>
  );
};

export default OnlinePaymentPanel;
