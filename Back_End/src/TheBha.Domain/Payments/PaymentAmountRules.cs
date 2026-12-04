using TheBha.Domain.Bookings;
using TheBha.Domain.Common;

namespace TheBha.Domain.Payments;

/// <summary>What the guest chooses to pay online: the whole receivable, or the fixed deposit (BHA-CHECKOUT-001 S2 O2). The amount itself is never a client input (O3).</summary>
public enum PaymentOption
{
    Full,
    Deposit30
}

/// <summary>The amounts the server decided for one attempt, with the rule set that decided them. Frozen at the attempt: it is never recomputed from today's prices or promotions (S2 D2).</summary>
public readonly record struct PaymentQuote(PaymentOption Option, long TotalAmount, long PayableAmount, int RulesVersion);

/// <summary>
/// The one place that turns a confirmed receivable into the amount to collect (S2 §4.3, Owner decisions D1 and D3 of BHA-CHECKOUT-001-PR14): Full = the receivable; Deposit30 = min(receivable, ceil(30% of it)), in whole đồng,
/// by integer arithmetic only (no decimal or floating point in the result). Anything that is not a positive whole number of VND inside the supported range is refused, never rounded.
/// </summary>
public static class PaymentAmountRules
{
    /// <summary>Rule set 1 = D1 (30% of the receivable after promotions) + D3 (round up to a đồng, at most the receivable). A different formula is a new version, never an edit.</summary>
    public const int CurrentVersion = 1;

    public const int DepositPercent = 30;

    /// <summary>The integer part of numeric(18,2), the type of Reservation.TotalAmount: the largest receivable the system can hold. It also keeps total × 30 far inside <see cref="long"/>.</summary>
    public const long MaxTotalAmount = 9_999_999_999_999_999L;

    /// <summary>The hold's decimal total as whole đồng. VND only; not above zero, not fractional, or above <see cref="MaxTotalAmount"/> is refused.</summary>
    public static long ToTotal(decimal total, string currencyCode)
    {
        if (BookingGuard.NormalizeCurrency(currencyCode) != FolioEntry.Vnd)
        {
            throw new DomainException("currencyCode must be VND: online payment holds whole đồng only.");
        }

        return RequireSupported(FolioEntry.ToVnd(total), nameof(total));
    }

    /// <summary>ceil(total × 30 / 100), at most total, exact: <c>(total × 30 + 99) / 100</c> in checked <see cref="long"/> arithmetic.</summary>
    public static long Deposit(long total)
    {
        RequireSupported(total, nameof(total));
        return Math.Min(total, checked((total * DepositPercent + 99) / 100));
    }

    public static PaymentQuote Quote(PaymentOption option, long total)
    {
        RequireSupported(total, nameof(total));
        return option switch
        {
            PaymentOption.Full => new PaymentQuote(option, total, total, CurrentVersion),
            PaymentOption.Deposit30 => new PaymentQuote(option, total, Deposit(total), CurrentVersion),
            _ => throw new DomainException("option is invalid.")
        };
    }

    public static PaymentQuote Quote(PaymentOption option, decimal total, string currencyCode) => Quote(option, ToTotal(total, currencyCode));

    internal static long RequireSupported(long amount, string parameterName)
    {
        if (amount <= 0)
        {
            throw new DomainException($"{parameterName} must be greater than zero.");
        }

        if (amount > MaxTotalAmount)
        {
            throw new DomainException($"{parameterName} is outside the supported range.");
        }

        return amount;
    }
}
