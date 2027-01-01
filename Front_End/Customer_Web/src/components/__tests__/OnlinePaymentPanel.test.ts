import React from "react";
import { describe, expect, it, vi } from "vitest";
import { BookingHoldFlowState, bookingHoldFlowReducer, initialBookingHoldFlowState } from "@/lib/api/bookingHoldFlow";
import type { SelectedOfferSnapshot } from "@/lib/api/bookingHoldAttempt";
import { TEST_QUOTE } from "@/lib/api/quoteTestkit";
import { loadPack, renderWithI18n } from "@/lib/i18n/testkit";
import type { CustomerSessionState } from "@/lib/customerSession";

const mocked = vi.hoisted(() => ({ state: null as unknown, session: null as unknown }));
vi.mock("@/app/BookingHoldProvider", () => ({
  useBookingHoldFlow: () => ({ state: mocked.state, updateContact: () => undefined, submitOnline: () => undefined, retryOnlineExact: () => undefined }),
}));
vi.mock("@/app/CustomerSessionProvider", () => ({ useCustomerSession: () => ({ state: mocked.session, refreshSession: () => undefined }) }));

import OnlinePaymentPanel, { PendingOnlinePaymentNotice } from "../OnlinePaymentPanel";

const OFFER: SelectedOfferSnapshot = {
  propertyId: "10000000-0000-0000-0000-000000000001", roomTypeId: "30000000-0000-0000-0000-000000000001", ratePlanId: "60000000-0000-0000-0000-000000000001",
  checkIn: "2026-08-01", checkOut: "2026-08-03", adults: 2, children: 0, rooms: 1, quote: TEST_QUOTE,
};
const selected = (): BookingHoldFlowState => bookingHoldFlowReducer(initialBookingHoldFlowState, { type: "offer-selected", offer: OFFER, label: "Offer label", online: true });
const ANON: CustomerSessionState = { status: "anonymous", customer: null };
const AUTH: CustomerSessionState = { status: "authenticated", customer: { customerAccountId: "aaaaaaaa-0000-0000-0000-000000000001", email: "acc@example.com" } };
const READY: BookingHoldFlowState = { ...selected(), online: { ...selected().online, ready: { attemptId: "cccccccc-0000-4000-8000-000000000001", totalAmount: "3000000", expiresAtUtc: "2026-08-01T00:15:00Z" } } };

const render = (state: BookingHoldFlowState, session: CustomerSessionState, locale: string) => {
  mocked.state = state;
  mocked.session = session;
  return renderWithI18n(React.createElement(OnlinePaymentPanel), locale);
};
const RAW_KEY = /\b(customer|shared)\.(online|direct|booking|apiError)\.[A-Za-z.-]+/;

describe("OnlinePaymentPanel", () => {
  it.each(["vi", "en", "fr"])("shows no raw key in %s, in every state it can be in", (locale) => {
    const known = (code: string): BookingHoldFlowState => ({ ...selected(), phase: "known-error", errorMessage: code });
    const states: BookingHoldFlowState[] = [
      selected(), READY, { ...selected(), phase: "submitting" },
      { ...selected(), phase: "uncertain", online: { ...selected().online, retryErrorMessage: "shared.apiError.auth.rate-limited" } },
      ...[
        "customer.online.priceChanged", "customer.online.error.quota", "customer.online.error.expired", "customer.online.error.unavailable",
        "customer.online.guestOnly", "customer.online.pending", "customer.online.storageUnavailable", "customer.direct.credentialUnavailable",
        "shared.apiError.booking.closed", "shared.apiError.hold.rooms-unavailable", "shared.apiError.auth.csrf-invalid", "shared.apiError.auth.session-invalid",
      ].map(known),
    ];
    for (const state of states) {
      for (const session of [ANON, AUTH, { status: "loading", customer: null } as CustomerSessionState]) {
        expect(render(state, session, locale)).not.toMatch(RAW_KEY);
      }
    }
    expect(renderWithI18n(React.createElement(PendingOnlinePaymentNotice), locale)).not.toMatch(RAW_KEY);
  });

  it("ready stays on checkout: the amount, no payment link, no attempt id and no form", () => {
    const html = render(READY, ANON, "en");
    expect(html).toContain("Payment request created");
    expect(html).toMatch(/3,000,000/);
    expect(html).not.toMatch(/<a |href=|<form|cccccccc/);
  });

  it("an unresolved request offers only the exact resend", () => {
    const html = render({ ...selected(), phase: "uncertain" }, ANON, "en");
    expect(html).toContain("Send the same request again");
    expect(html).not.toContain('type="submit"');
  });

  it.each([AUTH, { status: "unknown", customer: null } as CustomerSessionState])("cannot be submitted without a verified guest (%o)", (session) => {
    expect(render(selected(), session, "en")).toMatch(/<button[^>]*disabled=""[^>]*type="submit"|<button[^>]*type="submit"[^>]*disabled=""/);
  });
});

describe("language packs carry every online text with the same placeholders", () => {
  const KEYS = Object.keys(loadPack("vi")).filter((key) => key.startsWith("customer.online."));
  const placeholders = (text: string) => Array.from(text.matchAll(/\{(\w+)[,}]/g)).map((m) => m[1]).sort();
  it("has the expected number of keys", () => expect(KEYS.length).toBe(17));
  it.each(KEYS)("%s in vi/en/fr", (key) => {
    const [vi, en, fr] = ["vi", "en", "fr"].map((l) => loadPack(l)[key]);
    for (const text of [vi, en, fr]) expect(text && text.length).toBeGreaterThan(0);
    expect(placeholders(en)).toEqual(placeholders(vi));
    expect(placeholders(fr)).toEqual(placeholders(vi));
  });
});
