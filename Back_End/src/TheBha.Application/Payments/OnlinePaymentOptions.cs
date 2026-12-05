namespace TheBha.Application.Payments;

/// <summary>
/// BHA-CHECKOUT-001-PR15C: <c>Booking:OnlinePayment:PropertyIds</c>, the one switch that lets a Property take NEW online-payment attempts. Empty by default and read from no other key. The provider is never configured here: it can only
/// come from a registered <see cref="IPaymentGateway"/>, so a host without an adapter holds no stock for a payment. Validated when the host starts, like <c>BookingIntakeOptions</c>.
/// </summary>
public sealed class OnlinePaymentOptions
{
    public const string SectionName = "Booking:OnlinePayment";

    public string[] PropertyIds { get; set; } = [];

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the setting when a value cannot work, so a bad value stops the host before it listens.</summary>
    public IReadOnlySet<Guid> BuildPropertyIds()
    {
        var ids = new HashSet<Guid>();
        foreach (var raw in PropertyIds ?? [])
        {
            if (!Guid.TryParse(raw?.Trim(), out var id) || id == Guid.Empty)
            {
                throw new InvalidOperationException("Booking:OnlinePayment:PropertyIds must contain only non-empty Property ids (GUIDs).");
            }

            if (!ids.Add(id))
            {
                throw new InvalidOperationException("Booking:OnlinePayment:PropertyIds lists the same Property twice.");
            }
        }

        return ids;
    }
}
