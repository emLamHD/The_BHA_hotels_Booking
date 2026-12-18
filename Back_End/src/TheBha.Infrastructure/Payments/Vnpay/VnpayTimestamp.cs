using System.Globalization;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A3: the one place a VNPAY PAY 2.1.0 timestamp (<c>vnp_CreateDate</c>, <c>vnp_ExpireDate</c>) is written. Source: pay.html, "yyyyMMddHHmmss (Time zone GMT+7)".
/// The instant is passed in; nothing is read from a clock or the machine's time zone. GMT+7 is a fixed offset (Vietnam has no DST), the second is cut down (never rounded) and the invariant culture keeps another calendar or digit set out.
/// Callers keep the instant in a year range the offset change cannot overflow (the PAY builder checks 2000..9997 first).
/// </summary>
public static class VnpayTimestamp
{
    private static readonly TimeSpan GmtPlus7 = TimeSpan.FromHours(7);

    public static string Format(DateTimeOffset instant) => instant.ToOffset(GmtPlus7).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
