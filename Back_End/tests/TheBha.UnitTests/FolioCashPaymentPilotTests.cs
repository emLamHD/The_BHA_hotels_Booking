using TheBha.Application.Bookings;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR13B: the cash-payment list shares the PropertyAllowlist parser; off by default and independent of the folio-read list, a listed Property is allowed, a bad value names its own setting.</summary>
public sealed class FolioCashPaymentPilotTests
{
    private static readonly Guid Riverside = Guid.Parse("7f1c0000-0000-4000-8000-0000000000aa");

    [Fact]
    public void An_empty_list_allows_no_property_and_is_independent_of_the_read_list()
    {
        Assert.False(new FolioCashPaymentPilotOptions().Build().Allows(Riverside));
        Assert.False(FolioCashPaymentPilot.Default.Allows(Riverside));
        Assert.False(new FolioCashPaymentPilotOptions().Build().Allows(Guid.Empty));
        var pilot = new FolioCashPaymentPilotOptions { CashPaymentPropertyIds = [$" {Riverside:D} "] }.Build();
        Assert.True(pilot.Allows(Riverside));
        Assert.False(pilot.Allows(Guid.NewGuid()));
        var read = new FolioPilotOptions { PropertyIds = [Riverside.ToString()] }.Build(); // listed to read, not to write
        Assert.True(read.Allows(Riverside));
        Assert.False(new FolioCashPaymentPilotOptions().Build().Allows(Riverside));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void An_invalid_id_throws_naming_the_cash_payment_setting_not_the_read_one(string raw)
    {
        var message = Assert.Throws<InvalidOperationException>(() => new FolioCashPaymentPilotOptions { CashPaymentPropertyIds = [raw] }.Build()).Message;
        Assert.Contains("Booking:Folio:CashPaymentPropertyIds", message);
    }
}
