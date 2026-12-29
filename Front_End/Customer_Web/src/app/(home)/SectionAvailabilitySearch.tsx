"use client";

import React, { FC, FormEvent, useCallback, useEffect, useRef, useState } from "react";
import Heading from "@/shared/Heading";
import Input from "@/shared/Input";
import Select from "@/shared/Select";
import ButtonPrimary from "@/shared/ButtonPrimary";
import ButtonSecondary from "@/shared/ButtonSecondary";
import AvailabilityOfferCard from "@/components/AvailabilityOfferCard";
import BookingHoldPanel from "@/components/BookingHoldPanel";
import BookingMethodDialog from "@/components/BookingMethodDialog";
import { PendingOnlinePaymentNotice, useOnlinePaymentPending } from "@/components/OnlinePaymentPanel";
import { useCustomerSession } from "@/app/CustomerSessionProvider";
import { isOnlinePaymentOffered } from "@/lib/api/onlinePayment";
import { isDirectBookingEnabled } from "@/lib/api/directBookingRollout";
import { useBookingHoldFlow } from "@/app/BookingHoldProvider";
import { runIfAvailabilitySearchAllowed } from "@/lib/api/bookingHoldFlowController";
import { runAvailabilityFormSubmit } from "@/lib/api/availabilityFormSubmit";
import { searchAvailability } from "@/lib/api/availabilityService";
import { AvailabilityOfferDto, AvailabilityQuery, quoteOfOffer } from "@/lib/api/availabilityTypes";
import { AvailabilityDraft, AvailabilityFieldErrors } from "@/lib/api/availabilityValidation";
import { PropertyDto } from "@/lib/api/propertyTypes";
import { bookingFlowRoomTypeId, filterOffersForRoomType, sameId } from "@/lib/roomDetailsRoute";
import StayDatesRangeInput from "@/app/(listing-detail)/listing-stay-detail/StayDatesRangeInput";
import RoomGuestsInput from "@/app/(listing-detail)/listing-stay-detail/GuestsInput";
import { dateToIso, isoToDate, todayLocal } from "@/lib/staySearch";
import { apiErrorKey } from "@/lib/api/errorMessages";
import { useApiMessage } from "@/lib/i18n/apiMessage";
import { useDateFormat } from "@/lib/i18n/dates";
import { useI18n } from "@/lib/i18n/I18nProvider";
import { partyLine } from "@/lib/i18n/party";
import { isRequestCancelledError } from "@/lib/api/httpClient";

export interface SectionAvailabilitySearchProps {
  className?: string;
  properties: PropertyDto[];
  /**
   * CUST-WEB-SHOWCASE-001-CP02-C2: set on a room's own page. The search is then fixed to that room:
   * only offers for this RoomType are shown (never another room's), the layout is the compact
   * sidebar one, and the Hold panel is shown only when the booking in the app-level flow belongs to
   * this room.
   */
  lockedRoomType?: { id: string; name: string };
  /**
   * CP02-C3: a validated search that came with the page (the home page's search, carried in the URL).
   * It fills the form; with `autoSearch` the read-only availability request for it runs once on arrival.
   */
  initialDraft?: AvailabilityDraft | null;
  autoSearch?: boolean;
}

type SearchStatus = "initial" | "loading" | "success" | "empty" | "error";

interface SubmittedQuery extends AvailabilityQuery {
  propertyId: string;
  propertyName: string;
}

function pad(value: number): string {
  return String(value).padStart(2, "0");
}

/** Local-date-only default for the form's initial value; a UX convenience, not a validation authority. */
function localDateIso(offsetDays: number): string {
  const now = new Date();
  now.setDate(now.getDate() + offsetDays);
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

/** The pack key of the message for a failed search; the form translates it when it renders. */
function describeError(error: unknown): string {
  return apiErrorKey(error, "customer.search.genericError");
}

const SectionAvailabilitySearch: FC<SectionAvailabilitySearchProps> = ({
  className = "",
  properties,
  lockedRoomType,
  initialDraft,
  autoSearch = false,
}) => {
  const { t, content } = useI18n();
  const dates = useDateFormat();
  const apiMessage = useApiMessage();
  const compact = !!lockedRoomType;
  const lockedRoomTypeId = lockedRoomType?.id;
  const [propertyId, setPropertyId] = useState<string>(properties[0]?.id ?? "");
  const [draft, setDraft] = useState<AvailabilityDraft>(() =>
    initialDraft
      ? initialDraft
      : compact
        ? // the template's field says "Add dates" until the visitor picks some
          { checkIn: "", checkOut: "", adults: "2", children: "0", rooms: "1" }
        : {
            checkIn: localDateIso(0),
            checkOut: localDateIso(1),
            adults: "1",
            children: "0",
            rooms: "1",
          }
  );
  const [fieldErrors, setFieldErrors] = useState<AvailabilityFieldErrors>({});
  const [status, setStatus] = useState<SearchStatus>("initial");
  const [offers, setOffers] = useState<AvailabilityOfferDto[]>([]);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [submittedQuery, setSubmittedQuery] = useState<SubmittedQuery | null>(null);

  const {
    state: holdFlowState,
    selectOffer,
    tryBeginAvailabilitySearch,
    isAvailabilitySearchLocked,
  } = useBookingHoldFlow();
  const holdPhase = holdFlowState.phase;
  // Search, retry-search, every Availability input, and offer switching are
  // all blocked while a Hold attempt is in flight, its outcome is
  // unresolved, it has already succeeded, or the confirmation lifecycle
  // (confirming/confirm-known-error/confirm-uncertain/reservation-result)
  // is underway or resolved (no second Hold, ever). Read directly from the
  // authoritative controller predicate — the same one `tryBeginAvailabilitySearch()`
  // uses internally — so this display/accessibility value can never drift
  // from the phase list the reducer/controller actually enforce. This value
  // only drives *display*; the actual behavioral authority remains the
  // synchronous `tryBeginAvailabilitySearch()` gate below, which a stale
  // render of this boolean can never bypass.
  const flowLocked = isAvailabilitySearchLocked();

  const activeRequest = useRef<AbortController | null>(null);
  const latestRequestId = useRef(0);

  const runSearch = useCallback(
    (targetPropertyId: string, query: AvailabilityQuery, propertyName: string) => {
      // `runIfAvailabilitySearchAllowed` consults the single authoritative,
      // synchronous coordinator gate and performs *none* of the side
      // effects below (no abort, no request-identity bump, no local state
      // change, no network call) unless it accepts the operation. On
      // acceptance, it has already synchronously invalidated any current
      // Hold offer selection, so a same-tick Hold submit afterward can
      // never use the now-obsolete offer.
      runIfAvailabilitySearchAllowed(tryBeginAvailabilitySearch, () => {
        // Abort any in-flight attempt before starting a new one, and bump
        // the request identity so an older response that resolves later
        // (even post-abort) can never overwrite a newer attempt's state.
        activeRequest.current?.abort();
        const controller = new AbortController();
        activeRequest.current = controller;
        const requestId = ++latestRequestId.current;

        setStatus("loading");
        setErrorMessage(null);
        setSubmittedQuery({ propertyId: targetPropertyId, propertyName, ...query });

        searchAvailability(targetPropertyId, query, { signal: controller.signal })
          .then((data) => {
            if (requestId !== latestRequestId.current || controller.signal.aborted) {
              return;
            }
            const shown = lockedRoomTypeId ? filterOffersForRoomType(data, lockedRoomTypeId) : data;
            setOffers(shown);
            setStatus(shown.length === 0 ? "empty" : "success");
          })
          .catch((error) => {
            if (isRequestCancelledError(error) || controller.signal.aborted) {
              return;
            }
            if (requestId !== latestRequestId.current) {
              return;
            }
            setOffers([]);
            setErrorMessage(describeError(error));
            setStatus("error");
          });
      });
    },
    [tryBeginAvailabilitySearch, lockedRoomTypeId]
  );

  useEffect(() => {
    return () => {
      activeRequest.current?.abort();
    };
  }, []);

  // If the live Property list changes such that the selected Property is no
  // longer present, abort any in-flight request using it and deterministically
  // fall back to the first still-valid Property rather than silently keeping
  // stale results attributed to a Property that no longer exists.
  useEffect(() => {
    if (properties.length === 0) {
      return;
    }
    const stillValid = properties.some((property) => property.id === propertyId);
    if (!stillValid) {
      activeRequest.current?.abort();
      latestRequestId.current += 1;
      setPropertyId(properties[0].id);
      setStatus("initial");
      setOffers([]);
      setErrorMessage(null);
      setSubmittedQuery(null);
    }
  }, [properties, propertyId]);

  const handleSubmit = (event?: FormEvent<HTMLFormElement>) => {
    event?.preventDefault();
    // The authoritative same-tick Hold-flow lock is consulted first, inside
    // `runAvailabilityFormSubmit`, *before* draft validation or any
    // field-error state change — never the React-rendered `flowLocked`
    // boolean, which can still read `false` in the exact tick a Hold
    // submit/retry already acquired the coordinator's synchronous lock. A
    // locked same-tick submit is therefore a complete no-op regardless of
    // whether the current draft is valid or invalid.
    runAvailabilityFormSubmit(draft, {
      isAvailabilitySearchLocked,
      setFieldErrors,
      runSearch: (query) => {
        const property = properties.find((item) => item.id === propertyId);
        runSearch(propertyId, query, property?.name ?? t("customer.search.propertyFallback"));
      },
    });
  };

  const handleRetryLastSearch = () => {
    if (isAvailabilitySearchLocked() || !submittedQuery) {
      return;
    }
    const { propertyId: pid, propertyName, ...query } = submittedQuery;
    runSearch(pid, query, propertyName);
  };

  // BHA-CHECKOUT-001-PR08: for a pilot property "Book" first asks how to pay; the offer waits here, selecting nothing.
  const [choiceOffer, setChoiceOffer] = useState<AvailabilityOfferDto | null>(null);
  const chosenBooking = useRef<{ offer: AvailabilityOfferDto; channel: "direct" | "online" } | null>(null);
  // BHA-CHECKOUT-001-R16-01B: "pay in full online" is offered inside that same choice, only to a guest and only when opted in.
  const { state: customerSession } = useCustomerSession();
  const onlinePending = useOnlinePaymentPending();
  const onlineChoice =
    choiceOffer && submittedQuery && isOnlinePaymentOffered(submittedQuery.propertyId, quoteOfOffer(choiceOffer), customerSession)
      ? onlinePending
        ? "pending"
        : "available"
      : "off";

  const chooseBooking = (channel: "direct" | "online") => {
    chosenBooking.current = choiceOffer ? { offer: choiceOffer, channel } : null;
    setChoiceOffer(null);
  };

  const handleSelectOffer = (offer: AvailabilityOfferDto, channel?: "direct" | "online") => {
    if (flowLocked || !submittedQuery) {
      return;
    }
    if (!channel && isDirectBookingEnabled(submittedQuery.propertyId)) {
      setChoiceOffer(offer);
      return;
    }
    selectOffer(
      {
        propertyId: submittedQuery.propertyId,
        roomTypeId: offer.roomTypeId,
        ratePlanId: offer.ratePlanId,
        checkIn: submittedQuery.checkIn,
        checkOut: submittedQuery.checkOut,
        adults: submittedQuery.adults,
        children: submittedQuery.children,
        rooms: submittedQuery.rooms,
        quote: quoteOfOffer(offer),
      },
      t("customer.search.offerLabel", {
        room: content("roomType", offer.roomTypeId, "name", offer.roomTypeName ?? t("customer.booking.offer.roomTypeFallback")),
        rate: content("ratePlan", offer.ratePlanId, "name", offer.ratePlanName ?? t("customer.booking.offer.ratePlanFallback")),
        property: content("property", submittedQuery.propertyId, "name", submittedQuery.propertyName),
      }),
      channel ? { channel } : undefined
    );
  };

  // Arriving with a valid search (from the home page): run it once. It is a read-only availability
  // request; the Hold flow's own gate still decides whether it may start.
  const autoSearched = useRef(false);
  useEffect(() => {
    if (!autoSearch || !initialDraft || autoSearched.current || properties.length === 0) return;
    autoSearched.current = true;
    handleSubmit();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  if (properties.length === 0) {
    return null;
  }

  const asCount = (value: string, fallback: number) => {
    const parsed = parseInt(value, 10);
    return Number.isFinite(parsed) ? parsed : fallback;
  };

  const renderCompactForm = () => (
    <form onSubmit={handleSubmit} noValidate className="space-y-4">
      <div className="flex flex-col border border-neutral-200 dark:border-neutral-700 rounded-3xl">
        <StayDatesRangeInput
          className="flex-1 z-[11]"
          startDate={isoToDate(draft.checkIn)}
          endDate={isoToDate(draft.checkOut)}
          minDate={todayLocal()}
          disabled={flowLocked}
          onDatesChange={([start, end]) =>
            setDraft((current) => ({
              ...current,
              checkIn: start ? dateToIso(start) : "",
              checkOut: end ? dateToIso(end) : "",
            }))
          }
        />
        <div className="w-full border-b border-neutral-200 dark:border-neutral-700"></div>
        <RoomGuestsInput
          className="flex-1"
          adults={asCount(draft.adults, 1)}
          childrenCount={asCount(draft.children, 0)}
          rooms={asCount(draft.rooms, 1)}
          disabled={flowLocked}
          onChange={(patch) =>
            setDraft((current) => ({
              ...current,
              adults: patch.adults !== undefined ? String(patch.adults) : current.adults,
              children: patch.children !== undefined ? String(patch.children) : current.children,
              rooms: patch.rooms !== undefined ? String(patch.rooms) : current.rooms,
            }))
          }
        />
      </div>
      {(fieldErrors.checkIn || fieldErrors.checkOut || fieldErrors.adults || fieldErrors.children || fieldErrors.rooms) && (
        <p role="alert" className="text-xs text-red-600 dark:text-red-400">
          {apiMessage(fieldErrors.checkIn ?? fieldErrors.checkOut ?? fieldErrors.adults ?? fieldErrors.children ?? fieldErrors.rooms ?? "")}
        </p>
      )}
      <div>
        <ButtonPrimary type="submit" className="w-full" disabled={flowLocked}>
          {t("customer.search.submit")}
        </ButtonPrimary>
      </div>
    </form>
  );

  return (
    <div className={`nc-SectionAvailabilitySearch relative ${className}`}>
      {!compact && (
        <Heading desc={t("customer.search.description")}>
          {t("customer.search.heading")}
        </Heading>
      )}

      {compact ? (
        renderCompactForm()
      ) : (
      <form onSubmit={handleSubmit} noValidate className="space-y-4">
        <div
          className={
            compact
              ? "grid grid-cols-2 gap-4"
              : "grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-6 gap-4"
          }
        >
          {!compact && (
            <div>
              <label
                htmlFor="availability-property"
                className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
              >
                {t("customer.search.property")}
              </label>
              <Select
                id="availability-property"
                value={propertyId}
                disabled={flowLocked}
                onChange={(event) => setPropertyId(event.target.value)}
              >
                {properties.map((property) => (
                  <option key={property.id} value={property.id}>
                    {content("property", property.id, "name", property.name ?? t("customer.search.propertyFallback"))}
                  </option>
                ))}
              </Select>
            </div>
          )}

          <div>
            <label
              htmlFor="availability-checkin"
              className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
            >
              {t("customer.room.checkIn")}
            </label>
            <Input
              id="availability-checkin"
              type="date"
              value={draft.checkIn}
              disabled={flowLocked}
              onChange={(event) =>
                setDraft((current) => ({ ...current, checkIn: event.target.value }))
              }
              aria-invalid={!!fieldErrors.checkIn}
              aria-describedby={fieldErrors.checkIn ? "availability-checkin-error" : undefined}
            />
            {fieldErrors.checkIn && (
              <p
                id="availability-checkin-error"
                role="alert"
                className="mt-1 text-xs text-red-600 dark:text-red-400"
              >
                {fieldErrors.checkIn}
              </p>
            )}
          </div>

          <div>
            <label
              htmlFor="availability-checkout"
              className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
            >
              {t("customer.room.checkOut")}
            </label>
            <Input
              id="availability-checkout"
              type="date"
              value={draft.checkOut}
              disabled={flowLocked}
              onChange={(event) =>
                setDraft((current) => ({ ...current, checkOut: event.target.value }))
              }
              aria-invalid={!!fieldErrors.checkOut}
              aria-describedby={fieldErrors.checkOut ? "availability-checkout-error" : undefined}
            />
            {fieldErrors.checkOut && (
              <p
                id="availability-checkout-error"
                role="alert"
                className="mt-1 text-xs text-red-600 dark:text-red-400"
              >
                {apiMessage(fieldErrors.checkOut)}
              </p>
            )}
          </div>

          <div>
            <label
              htmlFor="availability-adults"
              className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
            >
              {t("customer.search.adults")}
            </label>
            <Input
              id="availability-adults"
              type="number"
              min={1}
              step={1}
              inputMode="numeric"
              value={draft.adults}
              disabled={flowLocked}
              onChange={(event) =>
                setDraft((current) => ({ ...current, adults: event.target.value }))
              }
              aria-invalid={!!fieldErrors.adults}
              aria-describedby={fieldErrors.adults ? "availability-adults-error" : undefined}
            />
            {fieldErrors.adults && (
              <p
                id="availability-adults-error"
                role="alert"
                className="mt-1 text-xs text-red-600 dark:text-red-400"
              >
                {apiMessage(fieldErrors.adults)}
              </p>
            )}
          </div>

          <div>
            <label
              htmlFor="availability-children"
              className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
            >
              {t("customer.search.children")}
            </label>
            <Input
              id="availability-children"
              type="number"
              min={0}
              step={1}
              inputMode="numeric"
              value={draft.children}
              disabled={flowLocked}
              onChange={(event) =>
                setDraft((current) => ({ ...current, children: event.target.value }))
              }
              aria-invalid={!!fieldErrors.children}
              aria-describedby={fieldErrors.children ? "availability-children-error" : undefined}
            />
            {fieldErrors.children && (
              <p
                id="availability-children-error"
                role="alert"
                className="mt-1 text-xs text-red-600 dark:text-red-400"
              >
                {apiMessage(fieldErrors.children)}
              </p>
            )}
          </div>

          <div>
            <label
              htmlFor="availability-rooms"
              className="block text-sm font-medium text-neutral-700 dark:text-neutral-300 mb-1"
            >
              {t("customer.search.rooms")}
            </label>
            <Input
              id="availability-rooms"
              type="number"
              min={1}
              max={10}
              step={1}
              inputMode="numeric"
              value={draft.rooms}
              disabled={flowLocked}
              onChange={(event) =>
                setDraft((current) => ({ ...current, rooms: event.target.value }))
              }
              aria-invalid={!!fieldErrors.rooms}
              aria-describedby={fieldErrors.rooms ? "availability-rooms-error" : undefined}
            />
            {fieldErrors.rooms && (
              <p
                id="availability-rooms-error"
                role="alert"
                className="mt-1 text-xs text-red-600 dark:text-red-400"
              >
                {apiMessage(fieldErrors.rooms)}
              </p>
            )}
          </div>
        </div>

        <div>
          <ButtonPrimary type="submit" disabled={flowLocked}>
            {t("customer.search.submit")}
          </ButtonPrimary>
        </div>
      </form>
      )}

      <div className={compact ? "mt-6" : "mt-8"}>
        {status === "initial" && (
          <p className="text-sm text-neutral-500 dark:text-neutral-400">
            {t("customer.search.initial")}
          </p>
        )}

        {status === "loading" && (
          <div
            role="status"
            aria-live="polite"
            className="py-10 text-center text-neutral-500 dark:text-neutral-400"
          >
            {t("customer.search.loading")}
          </div>
        )}

        {status === "error" && (
          <div
            role="alert"
            className="py-10 flex flex-col items-center text-center space-y-4"
          >
            <p className="text-neutral-600 dark:text-neutral-300">{apiMessage(errorMessage ?? "")}</p>
            <ButtonSecondary onClick={handleRetryLastSearch} disabled={flowLocked}>
              {t("customer.search.retry")}
            </ButtonSecondary>
          </div>
        )}

        {status === "empty" && submittedQuery && (
          <div
            role="status"
            className="py-10 text-center text-neutral-500 dark:text-neutral-400"
          >
            {lockedRoomType
              ? t("customer.search.emptyRoom", {
                  room: content("roomType", lockedRoomType.id, "name", lockedRoomType.name),
                  property: content("property", submittedQuery.propertyId, "name", submittedQuery.propertyName),
                  summary: partyLine(t, dates, submittedQuery),
                })
              : t("customer.search.empty", {
                  property: content("property", submittedQuery.propertyId, "name", submittedQuery.propertyName),
                  summary: partyLine(t, dates, submittedQuery),
                })}
          </div>
        )}

        {status === "success" && submittedQuery && (
          <>
            <p className="text-sm text-neutral-500 dark:text-neutral-400 mb-4">
              {t("customer.search.showing", {
                name: lockedRoomType
                  ? content("roomType", lockedRoomType.id, "name", lockedRoomType.name)
                  : content("property", submittedQuery.propertyId, "name", submittedQuery.propertyName),
                summary: partyLine(t, dates, submittedQuery),
              })}
            </p>
            <div
              className={
                compact
                  ? "grid gap-4 grid-cols-1"
                  : "grid gap-6 md:gap-8 grid-cols-1 sm:grid-cols-2 xl:grid-cols-3"
              }
            >
              {offers.map((offer) => (
                <AvailabilityOfferCard
                  key={`${offer.roomTypeId}:${offer.ratePlanId}`}
                  data={offer}
                  onHold={() => handleSelectOffer(offer)}
                  bookLabel={isDirectBookingEnabled(submittedQuery.propertyId)}
                  holdDisabled={flowLocked}
                  hideMedia={compact}
                />
              ))}
            </div>
          </>
        )}

        <BookingMethodDialog
          open={choiceOffer !== null}
          onClose={() => setChoiceOffer(null)}
          onChooseDirect={() => chooseBooking("direct")}
          online={onlineChoice}
          onChooseOnline={() => chooseBooking("online")}
          // The selection is made once the dialog has left and focus is back, so the form's heading can take focus last.
          onClosed={() => {
            const chosen = chosenBooking.current;
            chosenBooking.current = null;
            // Headless UI hands focus back to the "Book" button a frame after it unmounts; selecting after that lets the form's heading keep focus.
            if (chosen) requestAnimationFrame(() => requestAnimationFrame(() => handleSelectOffer(chosen.offer, chosen.channel)));
          }}
        />

        {onlinePending && !holdFlowState.online.active && <PendingOnlinePaymentNotice className="mt-8" />}

        {holdPhase !== "idle" &&
          (!lockedRoomType || sameId(bookingFlowRoomTypeId(holdFlowState), lockedRoomType.id)) && (
            <BookingHoldPanel className="mt-8" />
          )}
      </div>
    </div>
  );
};

export default SectionAvailabilitySearch;
