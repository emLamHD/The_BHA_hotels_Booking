"use client";

import React from "react";
import WebsiteAccessGate from "@/components/website/WebsiteAccessGate";
import PaymentExceptionsWorkspace, { PAYMENT_EXCEPTIONS_RULE } from "./PaymentExceptionsWorkspace";

/** The gate and the workspace together, so the server page passes no function across the client boundary. */
export default function PaymentExceptionsScreen() {
  return (
    <WebsiteAccessGate returnTo="/payment-exceptions" rule={PAYMENT_EXCEPTIONS_RULE} quietStillValid>
      <PaymentExceptionsWorkspace />
    </WebsiteAccessGate>
  );
}
