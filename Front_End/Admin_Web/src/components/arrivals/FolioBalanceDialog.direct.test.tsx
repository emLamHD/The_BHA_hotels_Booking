/**
 * BHA-CHECKOUT-001-PR13C: the dialog on its own. The Arrivals page mounts it once per opening, so in the page a late answer can only reach an unmounted instance. This file pins the guard inside the component too:
 * if the same mounted dialog is ever pointed at another booking (or Property), the read for the first is aborted and its late answer is never shown.
 */
import React from "react";
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { deferred } from "@/components/website/websiteTestUtils";

const host = { beginWrite: vi.fn(() => true), endWrite: vi.fn(), signingOut: false, onDenied: vi.fn(async () => undefined), onUnauthenticated: vi.fn(), notify: vi.fn(), setUnsaved: vi.fn() };
vi.mock("@/components/website/WebsiteAccessGate", () => ({ useWebsiteHost: () => host }));
import FolioBalanceDialog from "./FolioBalanceDialog";

const R1 = "3f2b8c1e-5d4a-4e7b-9a10-0c6d2e8f4b11";
const R2 = "7a9d1f20-8b3c-4c55-8e61-2d4f6a8b0c22";
const target = (reservationId: string, guest: string) => ({ reservationId, confirmationNumber: `BHA-${guest}`, guestDisplayName: guest });
const recorded = (reservationId: string, due: string) => ({ reservationId, currencyCode: "VND", ledgerState: "Recorded", receivableAmount: due, collectedAmount: "0", balanceDueAmount: due });
const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } });
const fetchMock = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();

beforeEach(() => {
  vi.resetAllMocks();
  host.beginWrite.mockReturnValue(true);
  vi.stubEnv("NEXT_PUBLIC_ADMIN_CALENDAR_ACCESS_MODE", "Staff");
  vi.stubEnv("NEXT_PUBLIC_API_BASE_URL", "https://localhost:7145");
  vi.stubGlobal("fetch", fetchMock);
});
afterEach(() => {
  expect(fetchMock.mock.calls.filter(([, init]) => init.method !== "GET")).toEqual([]);
  cleanup();
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

describe("a dialog pointed at another booking while it is mounted", () => {
  it("aborts the first read and never shows its late answer under the second booking", async () => {
    const first = deferred<Response>();
    const second = deferred<Response>();
    const signals: AbortSignal[] = [];
    fetchMock.mockImplementation((_url, init) => {
      signals.push(init.signal as AbortSignal);
      return (signals.length === 1 ? first : second).promise;
    });
    const view = render(<FolioBalanceDialog propertyId="p2" target={target(R1, "One")} onClose={() => undefined} />);
    await screen.findByTestId("folio-balance-loading");

    view.rerender(<FolioBalanceDialog propertyId="p2" target={target(R2, "Two")} onClose={() => undefined} />);
    await vi.waitFor(() => expect(signals).toHaveLength(2));
    expect(signals[0].aborted).toBe(true);
    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
      `https://localhost:7145/api/admin/v1/properties/p2/reservations/${R1}/folio/balance`,
      `https://localhost:7145/api/admin/v1/properties/p2/reservations/${R2}/folio/balance`,
    ]);

    first.resolve(json(recorded(R1, "111111")));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByTestId("folio-balance-recorded")).toBeNull();
    expect(document.body.textContent).not.toContain("111.111");
    expect(screen.getByTestId("folio-balance-loading")).toBeInTheDocument();

    second.resolve(json(recorded(R2, "222222")));
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("222.222 ₫");
    expect(screen.getByTestId("folio-balance-booking")).toHaveTextContent("Two");
  });

  it("the same for another Property", async () => {
    const first = deferred<Response>();
    fetchMock.mockImplementationOnce(() => first.promise);
    fetchMock.mockImplementationOnce(async () => json(recorded(R1, "444")));
    const view = render(<FolioBalanceDialog propertyId="p2" target={target(R1, "One")} onClose={() => undefined} />);
    await screen.findByTestId("folio-balance-loading");

    view.rerender(<FolioBalanceDialog propertyId="p3" target={target(R1, "One")} onClose={() => undefined} />);
    expect(await screen.findByTestId("folio-balance-due")).toHaveTextContent("444 ₫");
    first.resolve(json(recorded(R1, "999999")));
    await new Promise((resolve) => setTimeout(resolve, 30));

    expect(screen.getByTestId("folio-balance-due")).toHaveTextContent("444 ₫");
    expect(document.body.textContent).not.toContain("999.999");
  });
});
