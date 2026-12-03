using TheBha.Application.Bookings;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR13A: the folio-read list shares the PropertyAllowlist parser; off by default, a listed Property is allowed, a bad value names its own setting.</summary>
public sealed class FolioPilotTests
{
    private static readonly Guid Riverside = Guid.Parse("7f1c0000-0000-4000-8000-0000000000aa");

    [Fact]
    public void An_empty_list_allows_no_property_and_a_padded_listed_one_is_allowed()
    {
        Assert.False(new FolioPilotOptions().Build().Allows(Riverside));
        Assert.False(FolioPilot.Default.Allows(Riverside));
        var pilot = new FolioPilotOptions { PropertyIds = [$" {Riverside:D} "] }.Build();
        Assert.True(pilot.Allows(Riverside));
        Assert.False(pilot.Allows(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void An_invalid_id_throws_naming_the_folio_setting(string raw) =>
        Assert.Contains("Booking:Folio:PropertyIds", Assert.Throws<InvalidOperationException>(() => new FolioPilotOptions { PropertyIds = [raw] }.Build()).Message);

    [Fact]
    public void The_same_property_twice_throws() =>
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(() => new FolioPilotOptions { PropertyIds = [Riverside.ToString(), Riverside.ToString()] }.Build()).Message);
}
