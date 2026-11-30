import ArrivalsScreen from "@/components/arrivals/ArrivalsScreen";
import PageBreadcrumb from "@/components/common/PageBreadCrumb";
import { Metadata } from "next";
import React from "react";

export const metadata: Metadata = {
  title: "Khách đến | The BHA Admin",
  description: "Danh sách khách đến hôm nay và hôm qua của cơ sở (chỉ xem).",
};

export default function Page() {
  return (
    <div className="flex flex-col gap-6">
      <PageBreadcrumb pageTitle="Khách đến" />
      {/* BHA-CHECKOUT-001-PR11C: no request until a confirmed Staff session has a FrontDesk or Manager membership; the server decides access and the pilot. */}
      <ArrivalsScreen />
    </div>
  );
}
