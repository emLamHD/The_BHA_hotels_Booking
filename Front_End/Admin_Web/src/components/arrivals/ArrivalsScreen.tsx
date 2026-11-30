"use client";

import React from "react";
import WebsiteAccessGate from "@/components/website/WebsiteAccessGate";
import ArrivalsWorkspace, { ARRIVALS_RULE } from "./ArrivalsWorkspace";

/** The gate and the workspace together, so the server page passes no function across the client boundary. */
export default function ArrivalsScreen() {
  return (
    <WebsiteAccessGate returnTo="/arrivals" rule={ARRIVALS_RULE}>
      <ArrivalsWorkspace />
    </WebsiteAccessGate>
  );
}
