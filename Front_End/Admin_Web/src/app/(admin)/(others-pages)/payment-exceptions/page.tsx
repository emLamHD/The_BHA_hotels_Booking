import PaymentExceptionsScreen from "@/components/paymentExceptions/PaymentExceptionsScreen";
import PageBreadcrumb from "@/components/common/PageBreadCrumb";
import { Metadata } from "next";
import React from "react";

export const metadata: Metadata = {
  title: "Thanh toán cần xử lý | The BHA Admin",
  description: "Danh sách khoản thanh toán của cơ sở đang chờ người xem xét (chỉ xem).",
};

export default function Page() {
  return (
    <div className="flex flex-col gap-6">
      <PageBreadcrumb pageTitle="Thanh toán cần xử lý" />
      {/* BHA-CHECKOUT-001-PR17: no request until a confirmed Staff session has a Property membership; the server decides access and whether the Property is enabled. */}
      <PaymentExceptionsScreen />
    </div>
  );
}
