using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TheBha.Application.Bookings;
using TheBha.Application.Notifications;
using TheBha.Domain.Bookings;
using TheBha.Domain.Notifications;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;
using TheBha.Infrastructure.Persistence.Notifications;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR11E: the no-show REVIEW reminder mail, from a real booking and the real PR11D scan through the real dispatcher (fan-out, pre-send guard, retry) to the Resend stub, on real PostgreSQL with a fixed clock.
/// Synthetic data and a stub transport only. The Property's wall clock is UTC+7: 22:00 of the check-in date (<c>CheckIn</c>, 26/07/2026) is 15:00Z.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class NoShowReminderDeliveryTests(PostgreSqlWebApplicationFactory factory) : ReservationManagementTestSupport(factory)
{
    private const string Origin = "https://admin.example.test";
    private const string DeskMail = "front@riverside.example";
    private const string ManagerMail = "manager@riverside.example";
    private const string FallbackMail = "fallback@riverside.example";
    private static readonly Guid OtherPropertyId = Guid.Parse("10000000-0000-0000-0000-0000000000f2");

    private static DateTimeOffset Local(DateOnly day, string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(7)).ToUniversalTime();

    private DateTimeOffset Standard => Local(CheckIn, "22:00");

    /// <summary>A host with the Direct sale on, the dispatcher on and its provider the stub, every PR11D/PR11E switch on unless a parameter turns one off.</summary>
    private WebApplicationFactory<Program> Stack(
        ResendStub stub, bool delivery = true, bool provider = true, bool reminders = true, bool arrivals = true, bool noShow = true, string? origin = Origin, GuardHook? hook = null, params (string Key, string Value)[] extra)
    {
        var settings = new List<(string Key, string Value)> { ("Email:Outbox:DispatchEnabled", "true") };
        if (provider)
        {
            settings.Add(("Email:Outbox:Resend:ApiKey", OutboxTest.ApiKey));
            settings.Add(("Email:Outbox:Resend:FromAddress", OutboxTest.FromAddress));
        }

        if (reminders) settings.Add(("Booking:NoShowReminders:PropertyIds:0", PropertyId.ToString()));
        if (arrivals) settings.Add(("Booking:Arrivals:PropertyIds:0", PropertyId.ToString()));
        if (noShow) settings.Add(("Booking:NoShow:PropertyIds:0", PropertyId.ToString()));
        if (delivery) settings.Add(("Booking:NoShowReminders:DeliveryEnabled", "true"));
        if (origin is not null) settings.Add(("Booking:NoShowReminders:AdminWebOrigin", origin));
        settings.AddRange(extra);
        return ManageHost(
            builder =>
            {
                builder.ConfigureServices(services => services.AddHttpClient(ResendEmailTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub));
                if (hook is not null)
                {
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<DbContextOptions<TheBhaDbContext>>();
                        services.RemoveAll<DbContextOptions>();
                        services.AddDbContext<TheBhaDbContext>(options => options.UseNpgsql(Factory.ConnectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure")).AddInterceptors(hook));
                    });
                }
            },
            [.. settings]);
    }

    /// <summary>Runs <see cref="Before"/> once, just before the pre-send guard's first read of the event (the first SELECT on the events table that is not the dispatcher's own claim): a change "between fan-out and send", or a slow guard.</summary>
    private sealed class GuardHook : DbCommandInterceptor
    {
        public volatile Func<Task>? Before;

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var text = command.CommandText;
            if (Before is { } run && text.Contains("SELECT", StringComparison.Ordinal) && text.Contains("\"EmailOutboxEvents\"", StringComparison.Ordinal)
                && !text.Contains("SKIP LOCKED", StringComparison.Ordinal) && text.Contains("\"EventType\"", StringComparison.Ordinal))
            {
                Before = null;
                await run();
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<Guid> BookAsync(WebApplicationFactory<Program> host, string key, string name = "Nguyen Van A", string email = "guest@example.com", int startOffset = 3)
    {
        using var client = Https(host);
        var response = await PostAsync(client, key, Body(email: email, name: name, startOffset: startOffset), NewToken());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("reservationId").GetGuid();
    }

    private async Task<Guid> HoldBookAsync(WebApplicationFactory<Program> host, string key)
    {
        using var client = Https(host);
        var held = await PostHoldAsync(client, key, HoldBody());
        Assert.Equal(HttpStatusCode.Created, held.StatusCode);
        var body = await JsonAsync(held);
        var confirmed = await ConfirmAsync(client, body.GetProperty("holdId").GetGuid(), body.GetProperty("guestAccessToken").GetString()!);
        Assert.Equal(HttpStatusCode.Created, confirmed.StatusCode);
        return (await JsonAsync(confirmed)).GetProperty("reservationId").GetGuid();
    }

    private Task SetFallbackAsync(string email, Guid? property = null) =>
        ExecuteAsync($"""INSERT INTO "BookingNotificationFallbacks" ("PropertyId","Email","Version","UpdatedAtUtc") VALUES ('{property ?? PropertyId}','{email}',1,now())""");

    private async Task<Guid> AddStaffAsync(string login, string role, string? notificationEmail, bool enabled = true, Guid? property = null)
    {
        var staffId = Guid.NewGuid();
        await using var context = Factory.CreateDbContext();
        context.StaffAccounts.Add(new StaffAccount
        {
            Id = staffId, Email = login, UserName = login, NormalizedEmail = login.ToUpperInvariant(), NormalizedUserName = login.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString(), ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedAtUtc = FixedUtc
        });
        context.StaffPropertyMemberships.Add(new StaffPropertyMembership { StaffAccountId = staffId, PropertyId = property ?? PropertyId, Role = role, CreatedAtUtc = FixedUtc });
        await context.SaveChangesAsync();
        if (notificationEmail is not null || !enabled)
        {
            var email = notificationEmail is null ? "NULL" : $"'{notificationEmail}'";
            await ExecuteAsync($"""INSERT INTO "StaffBookingNotificationPreferences" ("PropertyId","StaffAccountId","NotificationEmail","IsEnabled","Version","CreatedAtUtc","UpdatedAtUtc") VALUES ('{property ?? PropertyId}','{staffId}',{email},{(enabled ? "true" : "false")},1,now(),now())""");
        }

        return staffId;
    }

    private async Task AddOtherPropertyAsync() =>
        await ExecuteAsync($"""INSERT INTO "Properties" ("Id","Name","Slug","Address","City","Country","TimeZone","CheckInTime","CheckOutTime","IsActive","CreatedAt","UpdatedAt","ContentVersion") SELECT '{OtherPropertyId}','Other Hotel','other-hotel-pr11e',"Address","City","Country","TimeZone","CheckInTime","CheckOutTime",true,now(),now(),1 FROM "Properties" WHERE "Id" = '{PropertyId}'""");

    private static async Task<NoShowReminderScanResult> ScanAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INoShowReminderScan>().ScanAsync(CancellationToken.None);
    }

    private static Task<EmailOutboxBatchResult> RunAsync(WebApplicationFactory<Program> host) => OutboxTest.RunAsync(host.Services);

    private async Task<EmailOutboxDelivery[]> DeliveryRowsAsync() => [.. (await OutboxTest.DeliveriesAsync(Factory)).OrderBy(row => row.RecipientKey, StringComparer.Ordinal)];

    private Task<long> EventsOfTypeAsync(string? status = null) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{BookingEmailEvents.ReservationNoShowReviewDue}' {(status is null ? string.Empty : $"AND \"Status\" = '{status}'")}""");

    private Task<string> EventStateAsync() =>
        ScalarAsync<string>($"""SELECT string_agg("Status" || '|' || coalesce("LastOutcome", '') || '|' || "FanoutAttempts", ';' ORDER BY "Id") AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{BookingEmailEvents.ReservationNoShowReviewDue}'""");

    private static string Text(ResendStub.Call call) => call.Json.GetProperty("text").GetString()!;

    private static string Html(ResendStub.Call call) => call.Json.GetProperty("html").GetString()!;

    private static string Subject(ResendStub.Call call) => call.Json.GetProperty("subject").GetString()!;

    /// <summary>One booking made, two Property recipients, and the PR11D scan at the standard deadline: the event is queued and nothing has been fanned out.</summary>
    private async Task<(WebApplicationFactory<Program> Host, ResendStub Stub, Guid Reservation)> DueBookingAsync(string key, ResendStub? stub = null, GuardHook? hook = null, bool twoRecipients = true, params (string Key, string Value)[] extra)
    {
        await SeedAsync();
        if (twoRecipients)
        {
            await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
            await AddStaffAsync("manager.login@example.com", StaffRole.Manager, ManagerMail);
        }

        stub ??= new ResendStub();
        var host = Stack(stub, hook: hook, extra: extra);
        var reservation = await BookAsync(host, key);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        return (host, stub, reservation);
    }

    // ---- end to end -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_due_booking_is_mailed_once_to_each_current_recipient_with_the_arrivals_link_and_nothing_about_the_guest()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        await AddStaffAsync("manager.login@example.com", StaffRole.Manager, ManagerMail);
        await AddStaffAsync("no.address@example.com", StaffRole.FrontDesk, null); // a login address is never a recipient
        await AddStaffAsync("other.login@example.com", StaffRole.Manager, "other-manager@other.example", property: OtherPropertyId);
        await SetFallbackAsync(FallbackMail); // not used: Staff exist
        await ExecuteAsync($"""UPDATE "Properties" SET "Name" = 'Riverside <b>&Spa' WHERE "Id" = '{PropertyId}'""");
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "e2e-1", name: "Nguyen Van A");
        var confirmation = await ScalarAsync<string>("""SELECT "ConfirmationNumber" AS "Value" FROM "Reservations" """);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        var folio = await CountAsync("FolioEntries");

        var result = await RunAsync(host);

        Assert.Equal(new EmailOutboxBatchResult(1, 2), result);
        Assert.Equal([DeskMail, ManagerMail], stub.CallList.Select(call => call.To).Order().ToArray());
        var rows = await DeliveryRowsAsync();
        Assert.All(rows, row => Assert.Equal((NoShowReviewEmail.StaffPurpose, EmailOutboxDelivery.StatusAccepted), (row.Purpose, row.Status)));
        Assert.All(rows, row => Assert.StartsWith("staff:", row.RecipientKey)); // a stable key, never an address
        Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
        foreach (var call in stub.CallList)
        {
            var all = Subject(call) + Text(call) + Html(call);
            Assert.Equal("Cần kiểm tra khách chưa đến - Riverside <b>&Spa", Subject(call)); // a subject is text: never escaped
            Assert.Contains("Mốc đến hạn: 22:00 26/07/2026 (giờ Asia/Ho_Chi_Minh)", Text(call));
            Assert.Contains("Riverside &lt;b&gt;&amp;Spa", Html(call)); // the HTML part is escaped by the renderer
            Assert.DoesNotContain("<b>", Html(call));
            Assert.Equal([$"{Origin}/arrivals"], System.Text.RegularExpressions.Regex.Matches(Text(call), @"https://\S+").Select(match => match.Value).ToArray()); // exactly one link, no query, no fragment
            Assert.Equal([$"{Origin}/arrivals"], System.Text.RegularExpressions.Regex.Matches(Html(call), @"https://[^\s<]+").Select(match => match.Value).ToArray());
            foreach (var secret in new[] { "Nguyen Van A", confirmation, reservation.ToString("D"), reservation.ToString("N"), "guest@example.com", "desk.login@example.com", "manager.login@example.com", "other-manager@other.example", FallbackMail, "VND", "1.500.000", "token" })
            {
                Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("Chưa có no-show nào được xác nhận", Text(call)); // a reminder to review, never a notice that one was confirmed
        }

        // Nothing else was touched: the booking is as it was, with no hint, demand change or folio row.
        Assert.Equal("Confirmed", await ScalarAsync<string>($"""SELECT "Status" AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'"""));
        Assert.Equal(folio, await CountAsync("FolioEntries"));
    }

    // ---- helpers for the cases below ------------------------------------------------------------------------------------------------

    private static string PayloadOf(Guid reservation, DateTimeOffset deadline) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["reservationId"] = reservation.ToString("D"), ["deadlineUtc"] = BookingEmailEvents.DeadlineText(deadline) });

    private Task InsertEventAsync(Guid id, string payload, Guid? property = null) =>
        ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc") VALUES ('{id}','{BookingEmailEvents.ReservationNoShowReviewDue}',1,'{property ?? PropertyId}','{payload.Replace("{", "{{").Replace("}", "}}")}'::jsonb,'Pending',0,'2000-01-01T00:00:00Z','2000-01-01T00:00:00Z')""");

    private Task InsertDueEventAsync(Guid reservation) => InsertEventAsync(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, Standard), PayloadOf(reservation, Standard));

    private Task SetExtensionAsync(Guid reservation, DateTimeOffset until) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{until:O}' WHERE "Id" = '{reservation}'""");

    private Task CheckInAsync(Guid reservation) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "CheckedInAtUtc" = now(), "CheckedInByStaffId" = (SELECT "Id" FROM "StaffAccounts" LIMIT 1) WHERE "Id" = '{reservation}'""");

    private async Task<(Guid Id, string Token)> BookWithTokenAsync(WebApplicationFactory<Program> host, string key)
    {
        using var client = Https(host);
        var token = NewToken();
        var response = await PostAsync(client, key, Body(), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
    }

    private static async Task CancelAsync(WebApplicationFactory<Program> host, Guid reservation, string token)
    {
        using var client = Https(host);
        var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reservations/{reservation}/cancel") { Content = JsonContent.Create(new { reason = "changed plans" }) };
        request.Headers.Add("X-Booking-Access-Token", token);
        request.Headers.Add(csrf.HeaderName, csrf.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }

    private async Task<(string Status, string Outcome, int Attempts)[]> RowsAsync() =>
        [.. (await DeliveryRowsAsync()).Select(row => (row.Status, row.LastOutcome ?? string.Empty, row.Attempts))];

    private Task<long> AdvisoryAsync(long key, bool granted) => ScalarAsync<long>(
        $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND objsubid = 1 AND granted = {(granted ? "true" : "false")} AND classid::bigint = ((({key})::bigint >> 32) & 4294967295) AND objid::bigint = (({key})::bigint & 4294967295)""");

    private async Task WaitForWaitersAsync(long key, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await AdvisoryAsync(key, granted: false) < count)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<NpgsqlConnection> HoldAdvisoryAsync(long key)
    {
        var blocker = new NpgsqlConnection(Factory.ConnectionString);
        await blocker.OpenAsync();
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_lock({key})", blocker))
        {
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(0, await AdvisoryAsync(key, granted: false)); // nobody else is waiting yet, so a later count is only the callers under test
        return blocker;
    }

    private static async Task ReleaseAsync(NpgsqlConnection blocker, long key)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", blocker);
        await command.ExecuteNonQueryAsync();
    }

    // ---- recipients -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hold_sourced_booking_with_no_staff_address_goes_to_the_properties_own_fallback_and_never_to_another_property()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        await SetFallbackAsync(FallbackMail);
        await SetFallbackAsync("other-fallback@other.example", OtherPropertyId);
        await AddStaffAsync("other.login@example.com", StaffRole.Manager, "other-manager@other.example", property: OtherPropertyId);
        var stub = new ResendStub();
        using var host = Stack(stub);
        await HoldBookAsync(host, "hold-fallback");
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued); // a Hold-sourced booking is found and queued like a Direct one

        await RunAsync(host);

        Assert.Equal([FallbackMail], stub.CallList.Select(call => call.To).ToArray());
        var row = Assert.Single(await DeliveryRowsAsync());
        Assert.Equal($"fallback:{PropertyId:N}", row.RecipientKey);
    }

    [Fact]
    public async Task Recipients_are_de_duplicated_by_address_opt_outs_are_honoured_and_the_fallback_is_used_only_when_nobody_else_remains()
    {
        await SeedAsync();
        await AddStaffAsync("a.login@example.com", StaffRole.FrontDesk, DeskMail);
        await AddStaffAsync("b.login@example.com", StaffRole.Manager, DeskMail.ToUpperInvariant()); // the same address in another case: one mail
        await AddStaffAsync("c.login@example.com", StaffRole.Manager, "opted-out@riverside.example", enabled: false);
        await SetFallbackAsync(FallbackMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        await BookAsync(host, "roster-1");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);

        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal(DeskMail, stub.CallList[0].To.ToLowerInvariant());
        Assert.DoesNotContain(stub.CallList, call => call.To is FallbackMail or "opted-out@riverside.example");
        Assert.Single(await DeliveryRowsAsync());
    }

    [Fact]
    public async Task With_nobody_to_tell_the_event_completes_with_no_delivery_and_a_later_recipient_does_not_reopen_it()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        await SetFallbackAsync("other-fallback@other.example", OtherPropertyId); // another Property's fallback is never borrowed
        var stub = new ResendStub();
        using var host = Stack(stub);
        await BookAsync(host, "roster-none");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
        await SetFallbackAsync(FallbackMail); // somebody is added afterwards
        await RunAsync(host);
        await ScanAsync(host); // the producer finds the same event: a duplicate, nothing new
        await RunAsync(host);
        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
    }

    // ---- rollout: what exists, and what does not ------------------------------------------------------------------------------------

    private static bool HasReminderHandler(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetServices<IEmailOutboxEventHandler>().Any(handler => handler.EventType == BookingEmailEvents.ReservationNoShowReviewDue);

    private static bool HasReminderGuard(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetServices<IEmailDeliveryPreSendGuard>().Any(guard => guard.Purpose == NoShowReviewEmail.StaffPurpose);

    [Fact]
    public async Task Everything_is_off_by_default_yet_the_guard_is_always_there_and_the_handler_and_template_only_when_delivery_and_the_provider_are_on()
    {
        await SeedAsync();
        using var defaults = Host(false);
        Assert.False(HasReminderHandler(defaults.Services));
        Assert.True(HasReminderGuard(defaults.Services)); // a delivery fanned out earlier is still judged after the feature is switched off
        Assert.False(defaults.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.StaffTemplate));

        var stub = new ResendStub();
        foreach (var (delivery, provider) in new[] { (false, true), (true, false) })
        {
            using var off = Stack(stub, delivery: delivery, provider: provider);
            Assert.False(HasReminderHandler(off.Services));
            Assert.True(HasReminderGuard(off.Services));
            Assert.False(off.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.StaffTemplate));
        }

        using var on = Stack(stub);
        Assert.True(HasReminderHandler(on.Services));
        Assert.True(HasReminderGuard(on.Services));
        Assert.True(on.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.StaffTemplate));
    }

    [Fact]
    public async Task With_delivery_off_the_queued_event_stays_pending_costs_nothing_and_makes_no_delivery()
    {
        var (producer, _, _) = await DueBookingAsync("off-1");
        producer.Dispose();
        var stub = new ResendStub();
        using var off = Stack(stub, delivery: false); // the dispatcher is on, the provider is configured, the handler does not exist

        var result = await RunAsync(off);

        Assert.Equal(new EmailOutboxBatchResult(0, 0), result);
        Assert.Equal("Pending||0", await EventStateAsync()); // never selected: no attempt spent
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Empty(stub.CallList);
    }

    [Theory]
    [InlineData("http://secret-host.example")]
    [InlineData("https://secret-host.example/private-path")]
    [InlineData("https://secret-host.example/?q=1")]
    [InlineData("https://secret-host.example/#frag")]
    [InlineData("https://user:pw@secret-host.example")]
    [InlineData("ftp://secret-host.example")]
    [InlineData("secret-host.example")]
    public async Task A_bad_origin_stops_the_host_naming_the_setting_and_never_the_value(string origin)
    {
        await SeedAsync();
        using var host = Stack(new ResendStub(), origin: origin);

        var failure = Record.Exception(() => host.CreateClient());

        Assert.NotNull(failure);
        var text = failure.ToString();
        Assert.Contains("Booking:NoShowReminders:AdminWebOrigin", text);
        Assert.DoesNotContain("secret-host", text);
        Assert.DoesNotContain("private-path", text);
        Assert.DoesNotContain("user:pw", text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Delivery_on_needs_an_origin(string? origin)
    {
        await SeedAsync();
        using var host = Stack(new ResendStub(), origin: origin);

        var failure = Record.Exception(() => host.CreateClient());

        Assert.NotNull(failure);
        Assert.Contains("Booking:NoShowReminders:AdminWebOrigin", failure.ToString());
    }

    [Fact]
    public async Task A_good_origin_with_a_trailing_slash_and_a_port_is_accepted_and_written_into_the_link_without_the_slash()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub, origin: "https://admin.example.test:8443/");
        await BookAsync(host, "origin-1");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);

        await RunAsync(host);

        Assert.Contains("https://admin.example.test:8443/arrivals", Text(Assert.Single(stub.CallList)));
    }

    [Theory]
    [InlineData("reminders")]
    [InlineData("arrivals")]
    [InlineData("no-show")]
    public async Task A_property_that_left_a_pilot_before_fan_out_gets_no_mail_and_the_closed_event_is_not_reopened_when_it_comes_back(string pilot)
    {
        var (producer, _, _) = await DueBookingAsync("pilot-" + pilot);
        producer.Dispose();
        var stub = new ResendStub();
        using (var off = Stack(stub, reminders: pilot != "reminders", arrivals: pilot != "arrivals", noShow: pilot != "no-show"))
        {
            await RunAsync(off);
        }

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
        using var back = Stack(stub);
        await RunAsync(back);
        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
    }

    [Fact]
    public async Task The_workers_flag_does_not_decide_delivery_an_event_queued_earlier_is_still_mailed_with_the_worker_off()
    {
        var (producer, stub, _) = await DueBookingAsync("worker-off"); // queued by a scan; no hosted worker has ever been on
        producer.Dispose();
        using var consumer = Stack(stub, extra: ("Booking:NoShowReminders:WorkerEnabled", "false"));

        await RunAsync(consumer);

        Assert.Equal([DeskMail, ManagerMail], stub.CallList.Select(call => call.To).Order().ToArray());
    }

    // ---- the handler: valid but stale, and invalid -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("checked-in")]
    [InlineData("extended-later")]
    [InlineData("before-deadline")]
    [InlineData("window-closed")]
    [InlineData("property-inactive")]
    [InlineData("cancelled")]
    [InlineData("time-zone-unavailable")]
    public async Task A_valid_event_that_is_no_longer_true_completes_with_no_mail(string change)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var (reservation, token) = await BookWithTokenAsync(host, "stale-" + change);
        if (change == "cancelled") await CancelAsync(host, reservation, token); // before the cut-off, so the API allows it
        await InsertDueEventAsync(reservation);
        Factory.Clock.UtcNow = change switch
        {
            "before-deadline" => Standard.AddTicks(-1),
            "window-closed" => Local(CheckIn.AddDays(2), "00:00"),
            _ => Standard
        };
        switch (change)
        {
            case "checked-in": await CheckInAsync(reservation); break;
            case "extended-later": await SetExtensionAsync(reservation, Local(CheckIn.AddDays(1), "01:30")); break; // the deadline in force is no longer the event's
            case "property-inactive": await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'"""); break;
            case "time-zone-unavailable": await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Not/AZone' WHERE "Id" = '{PropertyId}'"""); break; // no zone is guessed: the event closes with a code
        }

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
    }

    [Fact]
    public async Task The_guests_own_estimate_never_moves_the_deadline_so_a_booking_with_a_late_estimate_is_mailed_at_the_standard_deadline()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "eta-1");
        await ExecuteAsync($"""INSERT INTO "ReservationArrivalEstimates" ("PropertyId", "ReservationId", "ArrivalDate", "ArrivalTime", "TimeZoneId", "UpdatedAtUtc") VALUES ('{PropertyId}', '{reservation}', '{CheckIn.AddDays(1):yyyy-MM-dd}', '02:00', 'Asia/Ho_Chi_Minh', now())""");
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);

        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Contains("22:00 26/07/2026", Text(stub.CallList[0]));
    }

    [Fact]
    public async Task An_extension_past_midnight_is_mailed_with_the_extended_deadline_once_it_is_reached_and_the_old_event_goes_stale()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "ext-1");
        var extended = Local(CheckIn.AddDays(1), "01:30");
        await SetExtensionAsync(reservation, extended);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(0, (await ScanAsync(host)).Enqueued); // not yet: the deadline in force is 01:30
        Factory.Clock.UtcNow = extended;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);

        await RunAsync(host);

        Assert.Contains("01:30 27/07/2026", Text(Assert.Single(stub.CallList)));
        await InsertDueEventAsync(reservation); // an event written for the OLD (22:00) deadline, found stale at fan-out
        await RunAsync(host);
        Assert.Single(stub.CallList);
    }

    [Theory]
    [InlineData("extra-field")]
    [InlineData("missing-deadline")]
    [InlineData("number-type")]
    [InlineData("empty-guid")]
    [InlineData("uppercase-guid")]
    [InlineData("deadline-format")]
    [InlineData("event-id-mismatch")]
    [InlineData("unknown-reservation")]
    [InlineData("other-property")]
    public async Task An_event_that_is_not_the_contract_is_refused_with_a_safe_code_and_nothing_is_queued_or_sent(string defect)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "bad-" + defect);
        var good = new Dictionary<string, object> { ["reservationId"] = reservation.ToString("D"), ["deadlineUtc"] = BookingEmailEvents.DeadlineText(Standard) };
        var eventId = BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, Standard);
        var eventProperty = PropertyId;
        var code = "payload-invalid";
        switch (defect)
        {
            case "extra-field": good["note"] = "x"; break;
            case "missing-deadline": good.Remove("deadlineUtc"); break;
            case "number-type": good["deadlineUtc"] = 20260726; break;
            case "empty-guid": good["reservationId"] = Guid.Empty.ToString("D"); break;
            case "uppercase-guid": good["reservationId"] = reservation.ToString("D").ToUpperInvariant(); break;
            case "deadline-format": good["deadlineUtc"] = "2026-07-26T15:00:00Z"; break;
            case "event-id-mismatch": eventId = Guid.NewGuid(); code = "event-id-mismatch"; break;
            case "other-property": // a well-formed event, but filed under another Property: the booking is looked up by BOTH ids, so it is not found there
                await AddOtherPropertyAsync();
                eventProperty = OtherPropertyId;
                eventId = BookingEmailEvents.NoShowReviewDueEventId(OtherPropertyId, reservation, Standard);
                code = "reservation-not-found";
                break;
            case "unknown-reservation":
                var stranger = Guid.NewGuid();
                good["reservationId"] = stranger.ToString("D");
                eventId = BookingEmailEvents.NoShowReviewDueEventId(PropertyId, stranger, Standard);
                code = "reservation-not-found";
                break;
        }

        await InsertEventAsync(eventId, JsonSerializer.Serialize(good), eventProperty);
        Factory.Clock.UtcNow = Standard;

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal($"Pending|{code}|1", await EventStateAsync()); // refused, counted, retried later by the outbox's own rule
    }

    // ---- the pre-send guard: what changes between fan-out and send ------------------------------------------------------------------

    private async Task<(WebApplicationFactory<Program> Host, ResendStub Stub, Guid Reservation, GuardHook Hook)> HookedAsync(string key, bool twoRecipients = true)
    {
        var hook = new GuardHook();
        var (host, stub, reservation) = await DueBookingAsync(key, hook: hook, twoRecipients: twoRecipients);
        return (host, stub, reservation, hook);
    }

    [Fact]
    public async Task A_booking_checked_in_between_fan_out_and_send_stops_every_delivery_before_the_provider()
    {
        var (host, stub, reservation, hook) = await HookedAsync("g-checkin");
        using var _ = host;
        hook.Before = () => CheckInAsync(reservation);

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length); // fan-out did happen, then the guard stopped both
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "reservation-checked-in", 1), row));
        Assert.Null(hook.Before); // the change really happened inside this run
    }

    [Fact]
    public async Task An_extension_approved_between_fan_out_and_send_stops_the_old_deadlines_mail()
    {
        var (host, stub, reservation, hook) = await HookedAsync("g-extend");
        using var _ = host;
        hook.Before = () => SetExtensionAsync(reservation, Local(CheckIn.AddDays(1), "01:30"));

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "deadline-changed", 1), row));
        Assert.Null(hook.Before);
    }

    [Theory]
    [InlineData("address-changed")]
    [InlineData("opted-out")]
    [InlineData("staff-disabled")]
    [InlineData("membership-lost")]
    public async Task A_recipient_whose_standing_changes_between_fan_out_and_send_is_stopped_alone_and_never_replaced(string change)
    {
        await SeedAsync();
        var deskId = await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        await AddStaffAsync("manager.login@example.com", StaffRole.Manager, ManagerMail);
        var hook = new GuardHook();
        var stub = new ResendStub();
        using var host = Stack(stub, hook: hook);
        await BookAsync(host, "g-recipient-" + change);
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        hook.Before = () => ExecuteAsync(change switch
        {
            "address-changed" => $"""UPDATE "StaffBookingNotificationPreferences" SET "NotificationEmail" = 'new-address@riverside.example' WHERE "StaffAccountId" = '{deskId}'""",
            "opted-out" => $"""UPDATE "StaffBookingNotificationPreferences" SET "IsEnabled" = false WHERE "StaffAccountId" = '{deskId}'""",
            "staff-disabled" => $"""UPDATE "StaffAccounts" SET "IsActive" = false, "DisabledAtUtc" = now() WHERE "Id" = '{deskId}'""",
            _ => $"""DELETE FROM "StaffPropertyMemberships" WHERE "StaffAccountId" = '{deskId}'"""
        });

        await RunAsync(host);

        Assert.Equal([ManagerMail], stub.CallList.Select(call => call.To).ToArray()); // the other recipient is unaffected; nothing went to the new address
        var rows = await DeliveryRowsAsync();
        Assert.Equal(2, rows.Length);
        var stopped = rows.Single(row => row.Status == EmailOutboxDelivery.StatusFailed);
        Assert.Equal(("recipient-revoked", $"staff:{deskId:N}"), (stopped.LastOutcome, stopped.RecipientKey));
        Assert.Equal(1, rows.Count(row => row.Status == EmailOutboxDelivery.StatusAccepted));
    }

    [Fact]
    public async Task A_fallback_delivery_is_stopped_once_a_staff_member_has_an_address()
    {
        var (host, stub, _, hook) = await HookedAsync("g-fallback", twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail); // the fallback was added after the event was queued, before fan-out
        hook.Before = () => AddStaffAsync("late.login@example.com", StaffRole.FrontDesk, "late@riverside.example");

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var row = Assert.Single(await DeliveryRowsAsync());
        Assert.Equal((EmailOutboxDelivery.StatusFailed, "recipient-revoked", $"fallback:{PropertyId:N}"), (row.Status, row.LastOutcome, row.RecipientKey));
    }

    [Fact]
    public async Task The_same_address_under_another_recipient_key_does_not_let_a_stopped_delivery_through()
    {
        await SeedAsync();
        var a = await AddStaffAsync("a.login@example.com", StaffRole.FrontDesk, DeskMail);
        var b = await AddStaffAsync("b.login@example.com", StaffRole.FrontDesk, null);
        var hook = new GuardHook();
        var stub = new ResendStub();
        using var host = Stack(stub, hook: hook);
        await BookAsync(host, "g-samekey");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        // A opts out; B now holds the very same address. The address is still in the roster, under B's key.
        hook.Before = () => ExecuteAsync(
            $"""
            UPDATE "StaffBookingNotificationPreferences" SET "IsEnabled" = false WHERE "StaffAccountId" = '{a}';
            INSERT INTO "StaffBookingNotificationPreferences" ("PropertyId","StaffAccountId","NotificationEmail","IsEnabled","Version","CreatedAtUtc","UpdatedAtUtc") VALUES ('{PropertyId}','{b}','{DeskMail}',true,1,now(),now())
            """);

        await RunAsync(host);

        Assert.Empty(stub.CallList); // an address-only check would have mailed it
        var row = Assert.Single(await DeliveryRowsAsync());
        Assert.Equal(($"staff:{a:N}", EmailOutboxDelivery.StatusFailed, "recipient-revoked"), (row.RecipientKey, row.Status, row.LastOutcome));
    }

    [Fact]
    public async Task Delivery_switched_off_after_fan_out_stops_the_old_delivery_for_good_through_the_guard_alone()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub { Script = _ => Task.FromResult<ResendStub.Act>(new ResendStub.Act.Respond(429)) }; // certainly not processed: the first attempt is refused
        using var on = Stack(stub);
        await BookAsync(on, "g-switch");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(on);
        await RunAsync(on);
        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusPending, "rate-limited", 1)], await RowsAsync());

        using var off = Stack(stub, delivery: false); // no handler any more, but the guard is there and stops what was already fanned out
        Factory.Clock.UtcNow = Standard.AddMinutes(10);
        await RunAsync(off);

        Assert.Single(stub.CallList); // not called again
        Assert.Equal([(EmailOutboxDelivery.StatusFailed, "delivery-disabled", 2)], await RowsAsync());
    }

    [Fact]
    public async Task A_window_that_closes_while_the_guard_waits_is_enforced_on_a_fresh_clock_and_the_provider_is_never_called()
    {
        var (host, stub, _, hook) = await HookedAsync("g-window");
        using var _ = host;
        var windowEnd = Local(CheckIn.AddDays(2), "00:00");
        Factory.Clock.UtcNow = windowEnd.AddSeconds(-60); // open, with more than the 20 s call to spare, and a jump below the 90 s lease
        hook.Before = () =>
        {
            Factory.Clock.UtcNow = windowEnd.AddSeconds(1); // the guard has already read the clock; this is a slow read that ends after the window
            return Task.CompletedTask;
        };

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "window-closed", 1), row));
        Assert.Null(hook.Before);
    }

    [Fact]
    public async Task Too_little_time_before_the_window_closes_for_the_call_itself_stops_the_delivery()
    {
        var (host, stub, _) = await DueBookingAsync("g-late");
        using var _ = host;
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(2), "00:00").AddSeconds(-5); // the window is open, but the 20 s call would end after it

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "window-closed", 1), row));
    }

    [Fact]
    public async Task A_property_whose_time_zone_becomes_unknown_after_fan_out_stops_every_delivery_and_no_zone_is_guessed()
    {
        var (host, stub, _, hook) = await HookedAsync("g-zone");
        using var _ = host;
        hook.Before = () => ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Not/AZone' WHERE "Id" = '{PropertyId}'""");

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "time-zone-unavailable", 1), row));
        Assert.Null(hook.Before);
    }

    [Fact]
    public async Task A_send_with_an_unknown_result_then_a_guard_stop_needs_reconciliation_and_never_calls_the_provider_again()
    {
        var stub = new ResendStub { Script = _ => Task.FromResult<ResendStub.Act>(new ResendStub.Act.Respond(500)) }; // the answer is lost: the mail may have gone
        var (host, _, reservation) = await DueBookingAsync("g-unknown", stub, twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail);
        await RunAsync(host);
        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusPending, "server-error", 1)], await RowsAsync());

        await AddStaffAsync("checker.login@example.com", StaffRole.FrontDesk, null); // somebody to record the check-in; with no notification address, not a recipient
        await CheckInAsync(reservation);
        Factory.Clock.UtcNow = Standard.AddMinutes(30);
        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusNeedsReconciliation, "reservation-checked-in", 2)], await RowsAsync());
    }

    [Fact]
    public async Task A_retry_keeps_the_delivery_the_idempotency_key_and_the_frozen_message_even_if_the_property_is_renamed()
    {
        var stub = new ResendStub();
        stub.Script = call => Task.FromResult<ResendStub.Act>(call.Number == 1 ? new ResendStub.Act.Respond(429) : new ResendStub.Act.Normal());
        var (host, _, _) = await DueBookingAsync("g-retry", stub, twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail);
        await RunAsync(host);
        var deliveryId = Assert.Single(await DeliveryRowsAsync()).Id;

        await ExecuteAsync($"""UPDATE "Properties" SET "Name" = 'Renamed Hotel' WHERE "Id" = '{PropertyId}'""");
        Factory.Clock.UtcNow = Standard.AddMinutes(10);
        await RunAsync(host);

        Assert.Equal(2, stub.CallList.Count);
        Assert.Equal($"bha-email-{deliveryId:N}", stub.CallList[0].IdempotencyKey);
        Assert.Equal(stub.CallList[0].IdempotencyKey, stub.CallList[1].IdempotencyKey);
        Assert.Equal(stub.CallList[0].Body, stub.CallList[1].Body); // the message stays as it was fanned out
        Assert.DoesNotContain("Renamed Hotel", stub.CallList[1].Body);
        Assert.Equal(1, stub.DistinctSends);
        Assert.Equal([(EmailOutboxDelivery.StatusAccepted, "accepted", 2)], await RowsAsync());
    }

    // ---- the window's end in every kind of zone (C1) -----------------------------------------------------------------------------------

    /// <summary>An independent reading of "the first instant the local date reaches <paramref name="date"/>": walks UTC minute by minute around it (every real transition is on a whole minute) and takes the FIRST crossing, so a repeated midnight counts at its earlier occurrence.</summary>
    private static DateTimeOffset FirstInstantOfLocalDate(TimeZoneInfo zone, DateOnly date)
    {
        var start = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddHours(-40);
        var previousDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, zone));
        Assert.True(previousDate < date);
        for (var minute = 1; minute < 80 * 60; minute++)
        {
            var instant = start.AddMinutes(minute);
            if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(instant, zone)) >= date) return new DateTimeOffset(instant, TimeSpan.Zero);
        }

        throw new InvalidOperationException("The local date never reached the target in the scanned range.");
    }

    // Per kind of zone: a booking whose deadline has passed and whose window is open until "the first instant of local check-in + 2". 60 s before it, with the 20 s call to spare, the mail goes; 10 s before it the call
    // would end after it (stopped by the guard); at it and after it the window is over. Midnight is ordinary (Riverside), skipped (a gap: Santiago 2026-09-06 00:00 -> 01:00), repeated (Havana 2024-11-03 01:00 -> 00:00,
    // the EARLIER occurrence ends the window) or the whole date is skipped (Apia 2011-12-30: the window ends at the first instant of the next local day that exists).
    [Theory]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", -60, "sent")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", -10, "guard-stops")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", 0, "closed-at-fan-out")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", 3600, "closed-at-fan-out")]
    [InlineData("America/Santiago", "2026-09-04", "gap", -60, "sent")]
    [InlineData("America/Santiago", "2026-09-04", "gap", -10, "guard-stops")]
    [InlineData("America/Santiago", "2026-09-04", "gap", 0, "closed-at-fan-out")]
    [InlineData("America/Santiago", "2026-09-04", "gap", 3600, "closed-at-fan-out")]
    [InlineData("America/Havana", "2024-11-01", "repeat", -60, "sent")]
    [InlineData("America/Havana", "2024-11-01", "repeat", -10, "guard-stops")]
    [InlineData("America/Havana", "2024-11-01", "repeat", 0, "closed-at-fan-out")]
    [InlineData("America/Havana", "2024-11-01", "repeat", 1800, "closed-at-fan-out")] // between the two occurrences of 00:00: a closed window does not reopen
    [InlineData("America/Havana", "2024-11-01", "repeat", 5400, "closed-at-fan-out")] // after the second occurrence
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", -60, "sent")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", -10, "guard-stops")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", 0, "closed-at-fan-out")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", 3600, "closed-at-fan-out")]
    public async Task The_window_ends_at_the_first_instant_the_local_date_reaches_check_in_plus_two_whatever_the_zone_does_at_midnight(string zoneId, string checkInText, string kind, int offsetSeconds, string expected)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var checkIn = DateOnly.Parse(checkInText);
        var target = checkIn.AddDays(2);
        var midnight = target.ToDateTime(TimeOnly.MinValue);
        switch (kind) // the fixture itself is checked on this runtime, so a red result cannot be a bad fixture
        {
            case "ordinary": Assert.False(zone.IsInvalidTime(midnight) || zone.IsAmbiguousTime(midnight)); break;
            case "gap": Assert.True(zone.IsInvalidTime(midnight)); Assert.False(zone.IsInvalidTime(target.ToDateTime(new TimeOnly(12, 0)))); break;
            case "repeat": Assert.True(zone.IsAmbiguousTime(midnight)); break;
            case "skipped-day": Assert.True(zone.IsInvalidTime(midnight)); break; // (TimeZoneInfo flags only 00:00; the real fact is below: no instant has this local date)
        }

        var windowEnd = FirstInstantOfLocalDate(zone, target);
        if (kind == "skipped-day")
        {
            Assert.Equal(target.AddDays(-1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowEnd.AddSeconds(-1), zone).DateTime));
            Assert.Equal(target.AddDays(1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowEnd, zone).DateTime)); // the date itself never happens
        }

        var clock = windowEnd.AddSeconds(offsetSeconds);
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock, zone).DateTime);
        if (offsetSeconds < 0) Assert.Equal(checkIn.AddDays(1), localToday); // before the end the booking is in its second day: only the window's end can stop it

        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "zone-" + kind + offsetSeconds);
        await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = '{zoneId}' WHERE "Id" = '{PropertyId}'""");
        await ExecuteAsync($"""UPDATE "Reservations" SET "CheckIn" = '{checkIn:yyyy-MM-dd}', "CheckOut" = '{checkIn.AddDays(1):yyyy-MM-dd}' WHERE "Id" = '{reservation}'""");
        var deadline = ReservationNoShowRules.DeadlineUtc(checkIn, zone, null);
        await InsertEventAsync(BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, deadline), PayloadOf(reservation, deadline));
        Factory.Clock.UtcNow = clock;

        await RunAsync(host);

        switch (expected)
        {
            case "sent":
                Assert.Single(stub.CallList);
                Assert.Equal([(EmailOutboxDelivery.StatusAccepted, "accepted", 1)], await RowsAsync());
                break;
            case "guard-stops":
                Assert.Empty(stub.CallList);
                Assert.Equal([(EmailOutboxDelivery.StatusFailed, "window-closed", 1)], await RowsAsync()); // fanned out, then stopped: not enough time for the call
                break;
            default:
                Assert.Empty(stub.CallList);
                Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
                Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
                break;
        }
    }

    // ---- again, together, and the lock order -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_dispatchers_running_together_fan_the_event_out_once_and_send_each_mail_once()
    {
        var (first, stub, _) = await DueBookingAsync("c-two");
        using var _ = first;
        using var second = Stack(stub);

        await Task.WhenAll(RunAsync(first), RunAsync(second));

        Assert.Equal(2, (await DeliveryRowsAsync()).Length);
        Assert.Equal(2, stub.CallList.Count);
        Assert.Equal(2, stub.DistinctSends);
        Assert.Equal("Completed|fanned-out|0", await EventStateAsync());
        await RunAsync(first); // a re-run adds nothing
        Assert.Equal(2, stub.CallList.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fan_out_and_a_producer_rescan_waiting_on_the_same_transition_lock_both_finish_with_no_deadlock_and_one_event(bool hold)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        await AddStaffAsync("manager.login@example.com", StaffRole.Manager, ManagerMail);
        var stub = new ResendStub();
        using var dispatcher = Stack(stub);
        using var producer = Stack(stub);
        var reservation = hold ? await HoldBookAsync(dispatcher, "c-lock-hold") : await BookAsync(dispatcher, "c-lock");
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(producer)).Enqueued);
        // The lock every cancel, check-in and no-show of this booking takes first, and the only one the producer and the fan-out take: the Hold's for a Hold-sourced booking, the Reservation's for a Direct one.
        var key = hold
            ? BookingAdvisoryLockKeys.ForHoldTransition(await ScalarAsync<Guid>($"""SELECT "SourceHoldId" AS "Value" FROM "Reservations" WHERE "Id" = '{reservation}'"""))
            : BookingAdvisoryLockKeys.ForReservationTransition(reservation);

        await using var blocker = await HoldAdvisoryAsync(key);
        var fanOut = RunAsync(dispatcher); // claims the event row (FOR UPDATE SKIP LOCKED), then waits for the lock
        var rescan = ScanAsync(producer); // reads the candidate, then waits for the lock
        await WaitForWaitersAsync(key, 2); // a wrong key would never show two waiters here
        await ReleaseAsync(blocker, key);
        await Task.WhenAll(fanOut, rescan).WaitAsync(TimeSpan.FromSeconds(60)); // a lock cycle would hang or be killed by PostgreSQL

        var again = await rescan;
        Assert.Equal((0, 1), (again.Enqueued, again.Duplicates));
        Assert.Equal(1, await EventsOfTypeAsync());
        Assert.Equal(2, (await DeliveryRowsAsync()).Length);
        Assert.Equal(2, stub.CallList.Count);
    }
}
