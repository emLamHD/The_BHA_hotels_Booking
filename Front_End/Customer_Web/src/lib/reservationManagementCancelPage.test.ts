import React from "react";
import { describe, expect, it, vi } from "vitest";
import type { ManagedReservation } from "@/lib/api/reservationManagementService";
import { loadPack, renderWithI18n } from "@/lib/i18n/testkit";
import { MANAGE, cancelBlocksArrival, type CancelState, type SaveState } from "@/lib/reservationManagement";

vi.mock("next/navigation", () => ({ useRouter: () => ({ replace: vi.fn(), refresh: vi.fn() }) }));
vi.mock("@/app/CustomerSessionProvider", () => ({ useCustomerSession: () => ({ state: { status: "anonymous" }, refreshSession: vi.fn() }) }));
import { Details } from "../app/reservations/[reservationId]/manage/ManageReservation";

// BHA-CHECKOUT-001-PR12B: what the page shows for each state of the cancellation, in vi / en / fr.
const RES: ManagedReservation = {
  reservationId: "0b8f6c1e-5f3a-4b0e-9a57-0c2f6f6a1d11", confirmationNumber: "BHA-TEST-0001", status: "Confirmed", propertyId: "00000000-0000-0000-0000-000000000001",
  checkIn: "2026-12-10", checkOut: "2026-12-12", adults: 2, children: 0, rooms: 1, currencyCode: "VND", totalAmount: 2000000, confirmedAtUtc: "2026-11-25T03:00:00Z",
  paymentMethod: "PayAtProperty", ledgerState: "Recorded", collectedAmount: 0, balanceDueAmount: 2000000, propertyTimeZoneId: "Asia/Ho_Chi_Minh", estimatedArrival: null, canSelfCancel: true,
};
const noop = () => {};
const render = (over: { reservation?: ManagedReservation; save?: SaveState; cancel?: CancelState; locale?: string; wired?: boolean } = {}) =>
  renderWithI18n(
    React.createElement(Details, {
      reservation: over.reservation ?? RES, save: over.save ?? { status: "idle" }, onSubmit: noop, onCheckAgain: noop,
      ...(over.wired === false ? {} : { cancel: over.cancel ?? { status: "idle" }, onCancel: noop, onCheckCancel: noop }),
    }),
    over.locale ?? "en"
  );
const decode = (value: string) => value.replace(/&#x27;/g, "'").replace(/&amp;/g, "&").replace(/&quot;/g, '"').replace(/&#39;/g, "'");
const text = (locale: string, key: string) => decode(loadPack(locale)[key]);
const disabledControls = (html: string) => (/<form[\s\S]*<\/form>/.exec(html)?.[0].match(/<(?:select|input|button)\b[^>]*\sdisabled=""/g) ?? []).length;
const CANCEL_KEYS = Object.values(MANAGE).filter((key) => key.startsWith("customer.manage.cancel."));

describe("the cancellation text (PR12B)", () => {
  it("exists in vi, en and fr for every key, and promises no fee and no refund", () => {
    expect(CANCEL_KEYS.length).toBe(12);
    for (const locale of ["vi", "en", "fr"]) {
      const pack = loadPack(locale);
      for (const key of CANCEL_KEYS) {
        expect(pack[key], `${locale} ${key}`).toBeTruthy();
        expect(pack[key], `${locale} ${key}`).not.toMatch(/\b(fees?|refunds?|charges?|reimburse\w*)\b|phí|hoàn tiền|remboursement|frais|rembours/i);
      }
    }
  });
});

describe("the action and the status for each state (PR12B)", () => {
  it("is offered when the server says so, in every language, and the closed dialog says nothing yet", () => {
    for (const locale of ["vi", "en", "fr"]) {
      const html = decode(render({ locale }));
      expect(html, locale).toContain(text(locale, MANAGE.cancelAction));
      expect(html, locale).not.toContain(text(locale, MANAGE.cancelConfirm)); // opening is a separate, explicit step
      expect(html, locale).not.toContain(text(locale, MANAGE.cancelBody));
    }
  });

  it("is absent when the hint is false (or the page is wired without it), the booking is Cancelled, or an arrival update is in the way", () => {
    const action = text("en", MANAGE.cancelAction);
    expect(decode(render({ reservation: { ...RES, canSelfCancel: false } }))).not.toContain(action);
    expect(decode(render({ wired: false }))).not.toContain(action);
    expect(decode(render({ reservation: { ...RES, status: "Cancelled", canSelfCancel: false } }))).not.toContain(action);
    expect(decode(render({ reservation: { ...RES, status: "Cancelled", canSelfCancel: true } }))).not.toContain(action); // a stale hint never outranks the status
    for (const save of [{ status: "saving" }, { status: "verifying" }, { status: "unverified" }] as SaveState[]) expect(decode(render({ save })), save.status).not.toContain(action);
  });

  it("shows progress and hides the action while a request or read is out, and offers only 'check again' when the result is not established", () => {
    const action = text("en", MANAGE.cancelAction);
    const again = text("en", "customer.manage.eta.checkAgain");
    for (const [cancel, key] of [[{ status: "sending" }, MANAGE.cancelSending], [{ status: "verifying" }, MANAGE.cancelVerifying]] as [CancelState, string][]) {
      const html = decode(render({ cancel }));
      expect(html, cancel.status).toContain(text("en", key));
      expect(html, cancel.status).not.toContain(action);
      expect(html, cancel.status).not.toContain(`>${again}<`); // no check-again while a request is out
    }
    const unverified = decode(render({ cancel: { status: "unverified" } }));
    expect(unverified).toContain(text("en", MANAGE.cancelUnverified));
    expect(unverified).toContain(again);
    expect(unverified).not.toContain(action);
    const conflict = decode(render({ cancel: { status: "conflict", messageKey: MANAGE.cancelConflict, checking: false } }));
    expect(conflict).toContain(text("en", MANAGE.cancelConflict));
    expect(conflict).toContain(again);
    const checking = decode(render({ cancel: { status: "conflict", messageKey: MANAGE.cancelConflict, checking: true } }));
    expect(checking).toContain(text("en", MANAGE.cancelConflict));
    expect(checking).not.toContain(action);
  });

  it("a known refusal is shown with the action still there (the guest decides again); done is announced on a Cancelled booking", () => {
    const refused = decode(render({ cancel: { status: "error", messageKey: MANAGE.cancelNotSent } }));
    expect(refused).toContain(text("en", MANAGE.cancelNotSent));
    expect(refused).toContain(text("en", MANAGE.cancelAction));
    const done = decode(render({ reservation: { ...RES, status: "Cancelled", canSelfCancel: false }, cancel: { status: "done" } }));
    expect(done).toContain(text("en", MANAGE.cancelDone));
    expect(done).toContain(text("en", "customer.manage.cancelledNotice")); // the PR09 cancelled presentation is reused
    expect(done).not.toContain(text("en", "customer.manage.money.payAtProperty")); // no pay-at-property note, no balance row
    expect(done).not.toContain('data-testid="manage-balance"');
  });

  it("shuts the arrival form while the cancellation is unsettled (date, time and save are disabled)", () => {
    for (const cancel of [{ status: "sending" }, { status: "verifying" }, { status: "unverified" }, { status: "conflict", messageKey: MANAGE.cancelConflict, checking: true }] as CancelState[]) {
      expect(disabledControls(render({ cancel })), cancel.status).toBe(3);
    }
    for (const cancel of [{ status: "idle" }, { status: "error", messageKey: MANAGE.cancelNotSent }] as CancelState[]) expect(disabledControls(render({ cancel })), cancel.status).toBe(0);
  });

  it("C1: the form is shut for exactly the states in which the controller rejects an arrival update (one shared rule), including a conflict whose check failed", () => {
    const every: CancelState[] = [
      { status: "idle" }, { status: "sending" }, { status: "verifying" }, { status: "unverified" }, { status: "done" },
      { status: "conflict", messageKey: MANAGE.cancelConflict, checking: true }, { status: "conflict", messageKey: MANAGE.cancelConflict, checking: false },
      { status: "error", messageKey: MANAGE.cancelNotSent },
    ];
    for (const cancel of every) expect(disabledControls(render({ cancel })) === 3, `${cancel.status}${"checking" in cancel ? ` checking=${cancel.checking}` : ""}`).toBe(cancelBlocksArrival(cancel));
  });
});
