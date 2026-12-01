using System.Globalization;
using System.Text.Json;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR11D: the reminder switches (off by default, a validated allowlist) and the event identity: ReservationConfirmed unchanged, ReservationNoShowReviewDue deterministic.</summary>
public sealed class NoShowReminderTests
{
    private static readonly Guid Riverside = Guid.Parse("7f1c0000-0000-4000-8000-0000000000aa");
    private static readonly Guid Property = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Reservation = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly DateTimeOffset Deadline = DateTimeOffset.Parse("2026-07-26T15:00:00Z");

    [Fact]
    public void Everything_is_off_by_default()
    {
        var settings = new NoShowReminderOptions().Build();
        Assert.False(settings.WorkerEnabled);
        Assert.Empty(settings.PropertyIds);
        Assert.False(settings.Lists(Riverside));
        Assert.False(NoShowReminderSettings.Default.WorkerEnabled);
        Assert.Equal(TimeSpan.FromMinutes(5), NoShowReminderSettings.ScanInterval);
    }

    [Fact]
    public void A_listed_property_is_listed_even_when_padded_and_the_worker_flag_is_separate()
    {
        var settings = new NoShowReminderOptions { WorkerEnabled = true, PropertyIds = [$"  {Riverside:D}  "] }.Build();
        Assert.True(settings.WorkerEnabled);
        Assert.True(settings.Lists(Riverside));
        Assert.False(settings.Lists(Guid.NewGuid()));
        Assert.False(new NoShowReminderOptions { PropertyIds = [Riverside.ToString()] }.Build().WorkerEnabled);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void An_invalid_id_throws_naming_this_setting_not_a_neighbouring_one(string raw)
    {
        var message = Assert.Throws<InvalidOperationException>(() => new NoShowReminderOptions { PropertyIds = [raw] }.Build()).Message;
        Assert.Contains("Booking:NoShowReminders:PropertyIds", message);
        Assert.DoesNotContain("Arrivals", message);
    }

    [Fact]
    public void The_same_property_twice_throws() =>
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(() => new NoShowReminderOptions { PropertyIds = [Riverside.ToString(), Riverside.ToString()] }.Build()).Message);

    [Fact]
    public void The_options_carry_no_page_size_setting() =>
        Assert.Null(typeof(NoShowReminderOptions).GetProperty("PageSize"));

    // ---- ReservationConfirmed is exactly what it was ---------------------------------------------------------------------------

    private static readonly Guid ConfirmedBaselineId = Guid.Parse("ffb6106a-fe50-55e8-bff2-7f1d7d80c645"); // measured on the baseline before PR11D

    [Fact]
    public void ReservationConfirmed_keeps_its_id_and_its_envelope()
    {
        Assert.Equal(ConfirmedBaselineId, BookingEmailEvents.EventId(BookingEmailEvents.ReservationConfirmed, Reservation));
        var request = BookingEmailEvents.ReservationConfirmedEvent(Property, Reservation);
        Assert.Equal(ConfirmedBaselineId, request.EventId);
        Assert.Equal("ReservationConfirmed", request.EventType);
        Assert.Equal(1, request.SchemaVersion);
        Assert.Equal(Property, request.PropertyId);
        using var payload = JsonDocument.Parse(request.PayloadJson);
        Assert.Equal(["reservationId"], payload.RootElement.EnumerateObject().Select(field => field.Name).ToArray());
        Assert.Equal("11111111-2222-4333-8444-555555555555", payload.RootElement.GetProperty("reservationId").GetString());
    }

    [Fact]
    public void A_different_event_type_about_the_same_reservation_still_gets_a_different_id() =>
        Assert.NotEqual(ConfirmedBaselineId, BookingEmailEvents.EventId("ReservationCancelled", Reservation));

    // PR11F: the PR11D source event is exactly what it was. Measured on the baseline (a8b1ab3b) before the digest contract was added to this file.
    [Fact]
    public void The_pr11d_source_event_keeps_its_id_and_payload()
    {
        var request = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
        Assert.Equal(Guid.Parse("b3fa29bc-f959-5c6e-b7d5-4cb2a79abe8d"), request.EventId);
        Assert.Equal("ReservationNoShowReviewDue", request.EventType);
        Assert.Equal(1, request.SchemaVersion);
        Assert.Equal("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T15:00:00.000000Z"}""", request.PayloadJson);
    }

    // ---- ReservationNoShowReviewDue ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_review_event_has_its_type_version_property_and_exactly_two_payload_fields()
    {
        var request = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
        Assert.Equal("ReservationNoShowReviewDue", request.EventType);
        Assert.Equal(1, request.SchemaVersion);
        Assert.Equal(Property, request.PropertyId);
        using var payload = JsonDocument.Parse(request.PayloadJson);
        Assert.Equal(["deadlineUtc", "reservationId"], payload.RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("2026-07-26T15:00:00.000000Z", payload.RootElement.GetProperty("deadlineUtc").GetString());
        Assert.Equal("11111111-2222-4333-8444-555555555555", payload.RootElement.GetProperty("reservationId").GetString());
        Assert.Equal(request.EventId, BookingEmailEvents.NoShowReviewDueEventId(Property, Reservation, Deadline));
        Assert.Equal('5', request.EventId.ToString("D")[14]); // UUID version 5, like every outbox event id
    }

    [Fact]
    public void The_same_instant_in_another_offset_is_the_same_id_and_the_same_utc_payload()
    {
        var plus7 = new DateTimeOffset(2026, 7, 26, 22, 0, 0, TimeSpan.FromHours(7));
        var minus5 = new DateTimeOffset(2026, 7, 26, 10, 0, 0, TimeSpan.FromHours(-5));
        var a = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
        var b = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, plus7);
        var c = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, minus5);
        Assert.Equal(a.EventId, b.EventId);
        Assert.Equal(a.EventId, c.EventId);
        Assert.Equal(a.PayloadJson, b.PayloadJson);
        Assert.Equal(a.PayloadJson, c.PayloadJson);
        Assert.EndsWith("Z\"}", a.PayloadJson);
    }

    [Fact]
    public void Changing_the_property_the_reservation_or_the_deadline_changes_the_id()
    {
        var baseline = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline).EventId;
        var ids = new[]
        {
            BookingEmailEvents.NoShowReviewDueEvent(Guid.Parse("10000000-0000-0000-0000-000000000002"), Reservation, Deadline).EventId,
            BookingEmailEvents.NoShowReviewDueEvent(Property, Guid.Parse("11111111-2222-4333-8444-555555555556"), Deadline).EventId,
            BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline.AddSeconds(1)).EventId,
            BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline.AddTicks(10)).EventId, // one microsecond later
            BookingEmailEvents.EventId("ReservationNoShowReviewDue", Reservation) // not the reservation-only rule
        };
        Assert.DoesNotContain(baseline, ids);
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void Below_a_microsecond_does_not_matter_because_the_database_cannot_keep_it()
    {
        var a = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline.AddTicks(3));
        var b = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline.AddTicks(9));
        Assert.Equal(BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline).EventId, a.EventId);
        Assert.Equal(a.EventId, b.EventId);
        Assert.Equal(a.PayloadJson, b.PayloadJson);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    [InlineData("fr-FR")]
    public void The_id_and_the_payload_do_not_depend_on_the_culture_of_the_process(string culture)
    {
        var expected = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
            var actual = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
            Assert.Equal(expected.EventId, actual.EventId);
            Assert.Equal(expected.PayloadJson, actual.PayloadJson);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = before;
        }
    }
}
