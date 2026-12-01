using System.Text.Json;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;

namespace TheBha.UnitTests;

/// <summary>BHA-CHECKOUT-001-PR11E: the delivery switches, the strict reading of the PR11D event and the reminder text.</summary>
public sealed class NoShowReviewEmailTests
{
    private static readonly Guid Property = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Reservation = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly DateTimeOffset Deadline = DateTimeOffset.Parse("2026-07-26T15:00:00Z");
    private static readonly Guid EventId = BookingEmailEvents.NoShowReviewDueEventId(Property, Reservation, Deadline);

    // ---- switches ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Delivery_is_off_by_default_and_the_worker_flag_does_not_turn_it_on()
    {
        var settings = new NoShowReminderOptions { WorkerEnabled = true, PropertyIds = [Property.ToString()] }.Build();
        Assert.False(settings.DeliveryEnabled);
        Assert.Null(settings.AdminWebOrigin);
        Assert.False(new NoShowReminderOptions().Build().DeliveryEnabled);
        Assert.False(NoShowReminderSettings.Default.DeliveryEnabled);
        Assert.True(new NoShowReminderOptions { DeliveryEnabled = true, AdminWebOrigin = "https://admin.example.test" }.Build().DeliveryEnabled); // and delivery does not need the worker
    }

    [Theory]
    [InlineData("https://admin.example.test", "https://admin.example.test")]
    [InlineData("https://admin.example.test/", "https://admin.example.test")]
    [InlineData("  https://Admin.Example.test:8443/  ", "https://admin.example.test:8443")]
    public void A_plain_https_origin_is_normalised_without_a_trailing_slash(string raw, string expected) =>
        Assert.Equal(expected, new NoShowReminderOptions { DeliveryEnabled = true, AdminWebOrigin = raw }.Build().AdminWebOrigin);

    [Theory]
    [InlineData("http://secret-host.example")]
    [InlineData("https://secret-host.example/private-path")]
    [InlineData("https://secret-host.example/?q=1")]
    [InlineData("https://secret-host.example?q=1")]
    [InlineData("https://secret-host.example/#frag")]
    [InlineData("https://secret-host.example#")]
    [InlineData("https://user:pw@secret-host.example")]
    [InlineData("https://user@secret-host.example")]
    [InlineData("ftp://secret-host.example")]
    [InlineData("secret-host.example")]
    [InlineData("//secret-host.example")]
    public void A_bad_origin_throws_naming_the_setting_and_never_the_value_even_while_delivery_is_off(string raw)
    {
        foreach (var delivery in new[] { false, true })
        {
            var message = Assert.Throws<InvalidOperationException>(() => new NoShowReminderOptions { DeliveryEnabled = delivery, AdminWebOrigin = raw }.Build()).Message;
            Assert.Contains("Booking:NoShowReminders:AdminWebOrigin", message);
            Assert.DoesNotContain("secret-host", message);
            Assert.DoesNotContain("private-path", message);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Delivery_on_requires_an_origin_but_delivery_off_does_not(string? raw)
    {
        Assert.Contains("AdminWebOrigin", Assert.Throws<InvalidOperationException>(() => new NoShowReminderOptions { DeliveryEnabled = true, AdminWebOrigin = raw }.Build()).Message);
        Assert.Null(new NoShowReminderOptions { AdminWebOrigin = raw }.Build().AdminWebOrigin);
    }

    // ---- the event, read strictly ------------------------------------------------------------------------------------------------

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static string Valid(string? reservation = null, string? deadline = null) =>
        $$"""{"reservationId":"{{reservation ?? Reservation.ToString("D")}}","deadlineUtc":"{{deadline ?? BookingEmailEvents.DeadlineText(Deadline)}}"}""";

    [Fact]
    public void The_pr11d_payload_is_read_back_exactly_in_either_key_order()
    {
        Assert.Equal((Reservation, Deadline), NoShowReviewEmail.ReadPayload(Json(Valid()), EventId, Property));
        var reversed = $$"""{"deadlineUtc":"{{BookingEmailEvents.DeadlineText(Deadline)}}","reservationId":"{{Reservation:D}}"}""";
        Assert.Equal((Reservation, Deadline), NoShowReviewEmail.ReadPayload(Json(reversed), EventId, Property));
        var request = BookingEmailEvents.NoShowReviewDueEvent(Property, Reservation, Deadline);
        Assert.Equal((Reservation, Deadline), NoShowReviewEmail.ReadPayload(Json(request.PayloadJson), request.EventId, request.PropertyId)); // what the producer writes
    }

    [Theory]
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T15:00:00.000000Z","note":"x"}""")] // a third field
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555"}""")]
    [InlineData("""{"deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")]
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T15:00:00.000000Z","deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")] // a repeated key
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","reservationId":"11111111-2222-4333-8444-555555555555"}""")]
    [InlineData("""{"reservationId":1,"deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")]
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":20260726}""")]
    [InlineData("""{"reservationId":"00000000-0000-0000-0000-000000000000","deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")]
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T15:00:00Z"}""")] // not the canonical form
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T15:00:00.000000+00:00"}""")]
    [InlineData("""{"reservationId":"11111111-2222-4333-8444-555555555555","deadlineUtc":"2026-07-26T22:00:00.000000Z"}""")] // not this event's id
    [InlineData("""{"reservationId":"{11111111-2222-4333-8444-555555555555}","deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")]
    [InlineData("""{"reservationId":"11111111222243338444555555555555","deadlineUtc":"2026-07-26T15:00:00.000000Z"}""")]
    [InlineData("""[]""")]
    [InlineData("""{}""")]
    [InlineData("""null""")]
    [InlineData("""{"reservationId":null,"deadlineUtc":null}""")]
    public void Anything_that_is_not_the_contract_is_refused_with_a_fixed_safe_code(string payload)
    {
        var failure = Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadPayload(Json(payload), EventId, Property));
        Assert.Contains(failure.Code, new[] { "payload-invalid", "event-id-mismatch" });
        Assert.DoesNotContain("1111", failure.Message); // nothing of the payload is echoed
    }

    [Fact]
    public void An_uppercase_guid_is_not_what_the_producer_writes_and_is_refused()
    {
        var lettered = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"); // the sample id has no letters, so upper-casing it would change nothing
        var id = BookingEmailEvents.NoShowReviewDueEventId(Property, lettered, Deadline);
        Assert.Equal((lettered, Deadline), NoShowReviewEmail.ReadPayload(Json(Valid(reservation: lettered.ToString("D"))), id, Property));
        var upper = Valid(reservation: lettered.ToString("D").ToUpperInvariant());
        Assert.Equal("payload-invalid", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadPayload(Json(upper), id, Property)).Code);
    }

    [Fact]
    public void An_event_id_that_is_not_the_one_derived_from_the_tuple_is_a_mismatch_and_so_is_a_foreign_property()
    {
        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadPayload(Json(Valid()), Guid.NewGuid(), Property)).Code);
        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadPayload(Json(Valid()), EventId, Guid.Parse("10000000-0000-0000-0000-000000000002"))).Code);
        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadPayload(Json(Valid()), EventId, Guid.Empty)).Code);
    }

    // ---- the text ----------------------------------------------------------------------------------------------------------------

    private static RenderedEmail Render(string property = "The BHA Riverside", string count = "3")
    {
        var renderer = new EmailTemplateRenderer([new NoShowReviewDigestEmailTemplate()]);
        return renderer.Render(NoShowReviewEmail.DigestStaffTemplate, "fr", new Dictionary<string, string>
        {
            ["propertyName"] = property, ["count"] = count, ["arrivalsUrl"] = NoShowReviewEmail.ArrivalsUrl("https://admin.example.test")
        });
    }

    [Fact]
    public void The_digest_is_vietnamese_whatever_locale_is_asked_for_says_how_many_and_has_one_plain_link_and_no_guest_or_booking_data()
    {
        var mail = Render();
        Assert.Equal("vi", mail.ResolvedLocale);
        Assert.Equal("Cần kiểm tra khách chưa đến - The BHA Riverside", mail.Subject);
        Assert.Contains("Có 3 đơn đặt phòng đã đến hạn kiểm tra khách chưa đến tại The BHA Riverside", mail.Text);
        Assert.Contains("https://admin.example.test/arrivals", mail.Text);
        Assert.Contains("https://admin.example.test/arrivals", mail.Html);
        foreach (var part in new[] { mail.Text, mail.Html })
        {
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(part, "https://"));
            Assert.DoesNotContain("arrivals?", part);
            Assert.DoesNotContain("arrivals#", part);
            Assert.DoesNotContain("{{", part); // every placeholder was filled
        }

        Assert.Contains("Chưa có no-show nào được xác nhận", mail.Text);
        Assert.DoesNotContain("đã xác nhận no-show", mail.Text + mail.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_property_name_is_escaped_in_the_html_part_and_the_subject_stays_one_line_of_plain_text()
    {
        var mail = Render("Riverside <b>&\nSpa");
        Assert.Contains("Riverside &lt;b&gt;&amp;", mail.Html);
        Assert.DoesNotContain("<b>", mail.Html);
        Assert.DoesNotContain('\n', mail.Subject);
        Assert.Equal("Cần kiểm tra khách chưa đến - Riverside <b>& Spa", mail.Subject);
    }

    [Fact]
    public void The_template_has_no_placeholder_for_any_guest_booking_or_payment_data()
    {
        var template = new NoShowReviewDigestEmailTemplate();
        var all = string.Join(' ', template.Locales.Values.SelectMany(text => new[] { text.Subject, text.Text, text.Html }));
        var placeholders = System.Text.RegularExpressions.Regex.Matches(all, @"\{\{([A-Za-z0-9_]+)\}\}").Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
        Assert.Equal(["arrivalsUrl", "count", "propertyName"], placeholders);
        Assert.Equal(["vi"], template.Locales.Keys.ToArray());
        Assert.Equal("vi", template.DefaultLocale);
        Assert.Equal("no-show-reminder-digest-staff", template.Key);
    }

    // ---- PR11F: the digest event --------------------------------------------------------------------------------------------------

    private static readonly DateTimeOffset Slot = DateTimeOffset.Parse("2026-07-26T15:00:00Z");

    [Fact]
    public void The_digest_event_has_its_type_version_property_one_payload_field_and_a_pinned_id()
    {
        var request = BookingEmailEvents.NoShowReviewDigestEvent(Property, Slot);
        Assert.Equal(Guid.Parse("c55f9638-c957-5c4d-b35c-ee80ab36b2fe"), request.EventId);
        Assert.Equal("ReservationNoShowReviewDigest", request.EventType);
        Assert.Equal(1, request.SchemaVersion);
        Assert.Equal(Property, request.PropertyId);
        Assert.Equal("""{"slotStartUtc":"2026-07-26T15:00:00.000000Z"}""", request.PayloadJson);
        Assert.Equal('5', request.EventId.ToString("D")[14]);
    }

    [Fact]
    public void A_digest_id_follows_the_property_and_the_slot_and_never_the_offset_or_the_culture()
    {
        var baseline = BookingEmailEvents.NoShowReviewDigestEventId(Property, Slot);
        Assert.Equal(baseline, BookingEmailEvents.NoShowReviewDigestEventId(Property, new DateTimeOffset(2026, 7, 26, 22, 0, 0, TimeSpan.FromHours(7)))); // the same instant
        Assert.NotEqual(baseline, BookingEmailEvents.NoShowReviewDigestEventId(Guid.Parse("10000000-0000-0000-0000-000000000002"), Slot));
        Assert.NotEqual(baseline, BookingEmailEvents.NoShowReviewDigestEventId(Property, Slot.AddMinutes(5)));
        Assert.NotEqual(baseline, BookingEmailEvents.NoShowReviewDueEventId(Property, Reservation, Slot)); // another event type, never a source id
        var before = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("ar-SA");
            Assert.Equal(baseline, BookingEmailEvents.NoShowReviewDigestEventId(Property, Slot));
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = before;
        }
    }

    [Theory]
    [InlineData("2026-07-26T15:00:00Z", "2026-07-26T15:00:00Z")]
    [InlineData("2026-07-26T15:04:59.9999999Z", "2026-07-26T15:00:00Z")]
    [InlineData("2026-07-26T15:05:00Z", "2026-07-26T15:05:00Z")]
    [InlineData("2026-07-26T16:59:59Z", "2026-07-26T16:55:00Z")]
    [InlineData("2026-07-26T23:59:59.9999999Z", "2026-07-26T23:55:00Z")]
    public void A_slot_starts_on_a_five_minute_utc_boundary_and_a_boundary_belongs_to_the_slot_it_starts(string instant, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), BookingEmailEvents.SlotStart(DateTimeOffset.Parse(instant)));

    [Fact]
    public void The_digest_payload_is_read_back_and_anything_else_is_refused_with_a_fixed_code()
    {
        var request = BookingEmailEvents.NoShowReviewDigestEvent(Property, Slot);
        Assert.Equal(Slot, NoShowReviewEmail.ReadDigestPayload(Json(request.PayloadJson), request.EventId, Property));
        foreach (var bad in new[]
        {
            """{"slotStartUtc":"2026-07-26T15:00:00.000000Z","x":1}""", """{}""", """[]""", """null""", """{"slotStartUtc":1}""", """{"slotStartUtc":null}""",
            """{"slotStartUtc":"2026-07-26T15:00:00.000000Z","slotStartUtc":"2026-07-26T15:00:00.000000Z"}""", // a repeated key
            """{"slotStartUtc":"2026-07-26T15:00:00Z"}""", // not the canonical form
            """{"slotStartUtc":"2026-07-26T15:03:00.000000Z"}""", // not on a five-minute boundary
            """{"slotStartUtc":"2026-07-26T15:00:00.000000+00:00"}"""
        })
        {
            Assert.Equal("payload-invalid", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadDigestPayload(Json(bad), request.EventId, Property)).Code);
        }

        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadDigestPayload(Json(request.PayloadJson), Guid.NewGuid(), Property)).Code);
        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadDigestPayload(Json(request.PayloadJson), request.EventId, Guid.Parse("10000000-0000-0000-0000-000000000002"))).Code);
        Assert.Equal("event-id-mismatch", Assert.Throws<EmailOutboxEventRejectedException>(() => NoShowReviewEmail.ReadDigestPayload(Json(request.PayloadJson), request.EventId, Guid.Empty)).Code);
    }

    [Fact]
    public void The_retired_per_booking_purpose_and_the_digest_purpose_are_different_words()
    {
        Assert.Equal("no-show-reminder.staff", NoShowReviewEmail.StaffPurpose);
        Assert.Equal("no-show-reminder.digest.staff", NoShowReviewEmail.DigestStaffPurpose);
    }

    // ---- C1: the zone facts the window tests rely on, checked on this runtime ----------------------------------------------------------

    [Fact]
    public void The_santiago_2019_fixture_is_what_the_correction_prompt_says_on_this_runtime()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        Assert.True(zone.IsInvalidTime(new DateTime(2019, 9, 8, 0, 0, 0)));
        Assert.Equal(new DateTime(2019, 9, 7, 23, 59, 59), TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2019, 9, 8, 3, 59, 59, DateTimeKind.Utc), zone));
        Assert.Equal(new DateTime(2019, 9, 8, 1, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2019, 9, 8, 4, 0, 0, DateTimeKind.Utc), zone));
    }

    [Fact]
    public void The_other_zone_facts_the_window_tests_use_hold_on_this_runtime()
    {
        Assert.True(TimeZoneInfo.FindSystemTimeZoneById("America/Santiago").IsInvalidTime(new DateTime(2026, 9, 6, 0, 0, 0)));
        Assert.True(TimeZoneInfo.FindSystemTimeZoneById("America/Havana").IsAmbiguousTime(new DateTime(2024, 11, 3, 0, 0, 0)));
        var apia = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Apia");
        Assert.True(apia.IsInvalidTime(new DateTime(2011, 12, 30, 0, 0, 0)));
        // The whole date is skipped: no instant has it. (TimeZoneInfo flags only its 00:00 as invalid, so the fact is stated on instants.)
        Assert.Equal(new DateTime(2011, 12, 29, 23, 59, 59), TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2011, 12, 30, 9, 59, 59, DateTimeKind.Utc), apia));
        Assert.Equal(new DateTime(2011, 12, 31, 0, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(new DateTime(2011, 12, 30, 10, 0, 0, DateTimeKind.Utc), apia));
    }
}
