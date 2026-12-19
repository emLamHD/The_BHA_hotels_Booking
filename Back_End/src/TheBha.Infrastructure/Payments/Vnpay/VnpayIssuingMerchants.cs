using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Payments.Vnpay;

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B: the merchant that may issue a new VNPAY link at a Property now, for <see cref="IPaymentIssuingMerchants"/>. The Property's merchant comes from <see cref="IPaymentExpectedMerchants"/> (server data, never a request) and is kept only when the selector grants it
/// <see cref="VnpayMerchantUse.IssuePay"/>: a missing, unknown or verify-only merchant gives none. Nothing registers it at runtime.
/// </summary>
public sealed class VnpayIssuingMerchants(IPaymentExpectedMerchants propertyMerchants, VnpayMerchantConfigSelector selector) : IPaymentIssuingMerchants
{
    public async Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken)
    {
        var code = await propertyMerchants.FindAsync(provider, propertyId, cancellationToken);
        var outcome = selector.TrySelect(code, VnpayMerchantUse.IssuePay, out var selected);
        return outcome == VnpayMerchantSelectionOutcome.Selected && selected is not null ? selected.TmnCode : null;
    }
}
