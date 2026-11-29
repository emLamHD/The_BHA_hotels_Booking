using TheBha.Application.Bookings;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR10B: the no-show pilot list is a validated allowlist; empty means off everywhere, and a bad value stops the host rather than being skipped.</summary>
public sealed class NoShowPilotTests
{
    private static readonly Guid Riverside = Guid.Parse("7f1c0000-0000-4000-8000-0000000000aa");

    [Fact]
    public void An_empty_or_default_list_allows_no_property()
    {
        Assert.False(new NoShowPilotOptions().Build().Allows(Riverside));
        Assert.False(NoShowPilot.Default.Allows(Riverside));
    }

    [Fact]
    public void A_listed_property_is_allowed_even_when_padded_and_another_is_not()
    {
        var pilot = new NoShowPilotOptions { PropertyIds = [$"  {Riverside:D}  "] }.Build();

        Assert.True(pilot.Allows(Riverside));
        Assert.False(pilot.Allows(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void An_invalid_or_empty_id_throws_naming_the_setting(string raw) =>
        Assert.Contains("Booking:NoShow:PropertyIds", Assert.Throws<InvalidOperationException>(() => new NoShowPilotOptions { PropertyIds = [raw] }.Build()).Message);

    [Fact]
    public void The_same_property_twice_throws() =>
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(() => new NoShowPilotOptions { PropertyIds = [Riverside.ToString(), Riverside.ToString().ToUpperInvariant()] }.Build()).Message);
}
