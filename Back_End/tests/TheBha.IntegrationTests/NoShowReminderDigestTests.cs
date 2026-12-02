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
/// BHA-CHECKOUT-001-PR11F: the no-show review DIGEST, from real bookings and the real PR11D scan, through the real collector (slot, membership, atomic write), the real dispatcher (fan-out, pre-send guard, retry) and the Resend
/// stub, on real PostgreSQL with a fixed clock. It carries every regression PR11E and its correction C1 had for the retired per-booking path (zones, guard races, recipients, retry, rollout), now through collect → dispatch.
/// The Property's wall clock is UTC+7: 22:00 of the check-in date (<c>CheckIn</c>, 26/07/2026) is 15:00Z, so the digest slot [15:00, 15:05) closes at 15:05Z. Synthetic data and a stub transport only.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class NoShowReminderDigestTests(PostgreSqlWebApplicationFactory factory) : ReservationManagementTestSupport(factory)
{
    private const string Origin = "https://admin.example.test";
    private const string DeskMail = "front@riverside.example";
    private const string ManagerMail = "manager@riverside.example";
    private const string FallbackMail = "fallback@riverside.example";
    private const string SourceType = "ReservationNoShowReviewDue";
    private const string DigestType = "ReservationNoShowReviewDigest";
    private static readonly Guid OtherPropertyId = Guid.Parse("10000000-0000-0000-0000-0000000000f2");

    private static DateTimeOffset Local(DateOnly day, string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time)), TimeSpan.FromHours(7)).ToUniversalTime();

    private DateTimeOffset Standard => Local(CheckIn, "22:00");

    /// <summary>The first instant the slot that starts at <see cref="Standard"/> counts as closed.</summary>
    private DateTimeOffset Closed => Standard.AddMinutes(5);

    // ---- the stack --------------------------------------------------------------------------------------------------------------------

    /// <summary>Watches (and, once, breaks) the host's own database commands: <see cref="Before"/> runs just before the pre-send guard's first read of an outbox event; <see cref="FailOn"/> throws once for the first command it matches;
    /// <see cref="BeforeCommand"/> runs an action once before the first command it matches.</summary>
    private sealed class Probe : DbCommandInterceptor
    {
        public volatile Func<Task>? Before;
        public volatile Func<string, bool>? FailOn;
        public volatile Func<string, bool>? BeforeCommandWhen;
        public volatile Func<Task>? BeforeCommand;
        public volatile Func<string, bool>? AfterCommandWhen;
        public volatile Func<Task>? AfterCommand;

        public override async ValueTask<int> NonQueryExecutedAsync(System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (AfterCommand is { } action && AfterCommandWhen is { } when && when(command.CommandText))
            {
                AfterCommand = null;
                await action(); // the command has run (and its row locks are held by the open transaction); the host is held right here
            }

            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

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

            await Act(text);
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await Act(command.CommandText);
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private async Task Act(string text)
        {
            if (FailOn is { } fail && fail(text))
            {
                FailOn = null;
                throw new InvalidOperationException("injected failure");
            }

            if (BeforeCommand is { } action && BeforeCommandWhen is { } when && when(text))
            {
                BeforeCommand = null;
                await action();
            }
        }
    }

    /// <summary>A host with the Direct sale on, the dispatcher on and its provider the stub, every PR11D/PR11E/PR11F switch on unless a parameter turns one off.</summary>
    private WebApplicationFactory<Program> Stack(
        ResendStub stub, bool delivery = true, bool provider = true, bool dispatch = true, bool reminders = true, bool arrivals = true, bool noShow = true, string? origin = Origin, Probe? probe = null,
        Guid[]? properties = null, Action<IServiceCollection>? services = null, bool digestWorker = false, params (string Key, string Value)[] extra)
    {
        var listed = properties ?? [PropertyId];
        var settings = new List<(string Key, string Value)>();
        if (dispatch) settings.Add(("Email:Outbox:DispatchEnabled", "true"));
        if (provider)
        {
            settings.Add(("Email:Outbox:Resend:ApiKey", OutboxTest.ApiKey));
            settings.Add(("Email:Outbox:Resend:FromAddress", OutboxTest.FromAddress));
        }

        if (reminders) settings.AddRange(listed.Select((id, index) => ($"Booking:NoShowReminders:PropertyIds:{index}", id.ToString())));
        if (arrivals) settings.AddRange(listed.Select((id, index) => ($"Booking:Arrivals:PropertyIds:{index}", id.ToString())));
        if (noShow) settings.AddRange(listed.Select((id, index) => ($"Booking:NoShow:PropertyIds:{index}", id.ToString())));
        if (delivery) settings.Add(("Booking:NoShowReminders:DeliveryEnabled", "true"));
        if (origin is not null) settings.Add(("Booking:NoShowReminders:AdminWebOrigin", origin));
        settings.AddRange(extra);
        return ManageHost(
            builder =>
            {
                builder.ConfigureServices(s => s.AddHttpClient(ResendEmailTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub));
                if (probe is not null)
                {
                    builder.ConfigureServices(s =>
                    {
                        s.RemoveAll<DbContextOptions<TheBhaDbContext>>();
                        s.RemoveAll<DbContextOptions>();
                        s.AddDbContext<TheBhaDbContext>(options => options.UseNpgsql(Factory.ConnectionString, npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure")).AddInterceptors(probe));
                    });
                }

                // The hosted digest worker is real and on whenever the gates are, so it would race the direct CollectAsync calls below (it passes at start-up, on the shared test clock): a stack silences it unless the case is about it.
                if (!digestWorker)
                {
                    builder.ConfigureServices(s =>
                    {
                        foreach (var worker in s.Where(descriptor => descriptor.ImplementationType?.Name == "NoShowReminderDigestWorker").ToList()) s.Remove(worker);
                    });
                }

                if (services is not null) builder.ConfigureServices(services);
            },
            [.. settings]);
    }

    // ---- data helpers ---------------------------------------------------------------------------------------------------------------

    private async Task<Guid> BookAsync(WebApplicationFactory<Program> host, string key, string name = "Nguyen Van A", string email = "guest@example.com", int startOffset = 3)
    {
        using var client = Https(host);
        var response = await PostAsync(client, key, Body(email: email, name: name, startOffset: startOffset), NewToken());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("reservationId").GetGuid();
    }

    private async Task<(Guid Id, string Token)> BookWithTokenAsync(WebApplicationFactory<Program> host, string key)
    {
        using var client = Https(host);
        var token = NewToken();
        var response = await PostAsync(client, key, Body(), token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("reservationId").GetGuid(), token);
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

    private static async Task CancelAsync(WebApplicationFactory<Program> host, Guid reservation, string token)
    {
        using var client = Https(host);
        var csrf = (await (await client.GetAsync("/api/v1/auth/csrf")).Content.ReadFromJsonAsync<Csrf>())!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reservations/{reservation}/cancel") { Content = JsonContent.Create(new { reason = "changed plans" }) };
        request.Headers.Add("X-Booking-Access-Token", token);
        request.Headers.Add(csrf.HeaderName, csrf.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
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
        await ExecuteAsync($"""INSERT INTO "Properties" ("Id","Name","Slug","Address","City","Country","TimeZone","CheckInTime","CheckOutTime","IsActive","CreatedAt","UpdatedAt","ContentVersion") SELECT '{OtherPropertyId}','Other Hotel','other-hotel-pr11f',"Address","City","Country","TimeZone","CheckInTime","CheckOutTime",true,now(),now(),1 FROM "Properties" WHERE "Id" = '{PropertyId}'""");

    /// <summary>A copy of a booking's row (no units or nights: the digest only reads the Reservation) with a new id, confirmation number and Property.</summary>
    private Task CloneReservationAsync(Guid template, Guid clone, Guid property, string confirmation) =>
        ExecuteAsync(
            $"""
            INSERT INTO "Reservations"
            SELECT (jsonb_populate_record(NULL::"Reservations", to_jsonb(t) || jsonb_build_object('Id', '{clone}'::uuid, 'PropertyId', '{property}'::uuid, 'ConfirmationNumber', '{confirmation}', 'GuestAccessTokenHash', md5(random()::text) || md5(random()::text)))).*
            FROM "Reservations" t WHERE t."Id" = '{template}'
            """);

    private static string PayloadOf(Guid reservation, DateTimeOffset deadline) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["reservationId"] = reservation.ToString("D"), ["deadlineUtc"] = BookingEmailEvents.DeadlineText(deadline) });

    /// <summary>A PR11D source event written by hand (the scan would not write one that is not due), by default old enough to be in any slot.</summary>
    private Task InsertSourceAsync(Guid reservation, DateTimeOffset deadline, string createdAt = "2000-01-01T00:00:00Z", Guid? property = null, string? status = null) =>
        ExecuteAsync(
            $"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc"{(status == "Completed" ? ",\"CompletedAtUtc\",\"LastOutcome\"" : string.Empty)}) VALUES ('{BookingEmailEvents.NoShowReviewDueEventId(property ?? PropertyId, reservation, deadline)}','{SourceType}',1,'{property ?? PropertyId}','{PayloadOf(reservation, deadline).Replace("{", "{{").Replace("}", "}}")}'::jsonb,'{status ?? "Pending"}',0,'{createdAt}','{createdAt}'{(status == "Completed" ? ",now(),'fanned-out'" : string.Empty)})""");

    /// <summary>BHA-CHECKOUT-001-PR12E: a Manager approves the booking's after-hours request (the check-in date at 23:30) through the real decision store, which extends the booking's no-show deadline to that time.</summary>
    private async Task ApproveAfterHoursAsync(WebApplicationFactory<Program> host, Guid reservation)
    {
        var staff = await AddStaffAsync("approver@example.com", StaffRole.Manager, null);
        var request = new ReservationArrivalRequest(Guid.NewGuid(), PropertyId, reservation, ArrivalRequestKind.AfterHoursArrival, CheckIn, new TimeOnly(23, 30), "Asia/Ho_Chi_Minh", Local(CheckIn, "23:30"), FixedUtc);
        await using (var context = Factory.CreateDbContext())
        {
            context.Add(request);
            await context.SaveChangesAsync();
        }

        await using var scope = host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IStaffArrivalRequestDecisionStore>().DecideAsync(PropertyId, request.Id, staff, ArrivalRequestDecision.Approve, CancellationToken.None);
        Assert.Equal(StaffArrivalRequestDecisionStatus.Decided, result.Status);
        Assert.Equal(Local(CheckIn, "23:30"), result.Decision!.NoShowDeadlineUtc);
    }

    private Task SetExtensionAsync(Guid reservation, DateTimeOffset until) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "ArrivalDeadlineExtendedUntilUtc" = '{until:O}' WHERE "Id" = '{reservation}'""");

    private Task CheckInAsync(Guid reservation) =>
        ExecuteAsync($"""UPDATE "Reservations" SET "CheckedInAtUtc" = now(), "CheckedInByStaffId" = (SELECT "Id" FROM "StaffAccounts" LIMIT 1) WHERE "Id" = '{reservation}'""");

    private static async Task<NoShowReminderScanResult> ScanAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INoShowReminderScan>().ScanAsync(CancellationToken.None);
    }

    private static async Task<NoShowReminderDigestResult> CollectAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INoShowReminderDigestCollector>().CollectAsync(CancellationToken.None);
    }

    private static Task<EmailOutboxBatchResult> RunAsync(WebApplicationFactory<Program> host) => OutboxTest.RunAsync(host.Services);

    private async Task<EmailOutboxDelivery[]> DeliveryRowsAsync() => [.. (await OutboxTest.DeliveriesAsync(Factory)).OrderBy(row => row.RecipientKey, StringComparer.Ordinal)];

    private async Task<(string Status, string Outcome, int Attempts)[]> RowsAsync() =>
        [.. (await DeliveryRowsAsync()).Select(row => (row.Status, row.LastOutcome ?? string.Empty, row.Attempts))];

    private Task<long> EventsAsync(string type, string? status = null) =>
        ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{type}' {(status is null ? string.Empty : $"AND \"Status\" = '{status}'")}""");

    private Task<string> DigestStateAsync() =>
        ScalarAsync<string>($"""SELECT coalesce(string_agg("Status" || '|' || coalesce("LastOutcome", '') || '|' || "FanoutAttempts", ';' ORDER BY "Id"), '') AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{DigestType}'""");

    private Task<string> SourcesAsync() =>
        ScalarAsync<string>($"""SELECT coalesce(string_agg("Status" || '|' || coalesce("LastOutcome", ''), ';' ORDER BY "CreatedAtUtc", "Id"), '') AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}'""");

    private static string Text(ResendStub.Call call) => call.Json.GetProperty("text").GetString()!;

    private static string Html(ResendStub.Call call) => call.Json.GetProperty("html").GetString()!;

    private static string Subject(ResendStub.Call call) => call.Json.GetProperty("subject").GetString()!;

    /// <summary>One booking made, two Property recipients, the PR11D scan at the standard deadline: the source event is queued. Nothing has been collected.</summary>
    private async Task<(WebApplicationFactory<Program> Host, ResendStub Stub, Guid Reservation)> DueAsync(string key, ResendStub? stub = null, Probe? probe = null, bool twoRecipients = true, params (string Key, string Value)[] extra)
    {
        await SeedAsync();
        if (twoRecipients)
        {
            await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
            await AddStaffAsync("manager.login@example.com", StaffRole.Manager, ManagerMail);
        }

        stub ??= new ResendStub();
        var host = Stack(stub, probe: probe, extra: extra);
        var reservation = await BookAsync(host, key);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        return (host, stub, reservation);
    }

    /// <summary>As <see cref="DueAsync"/>, then the slot closes and the collector seals its digest (one source, so one booking in it).</summary>
    private async Task<(WebApplicationFactory<Program> Host, ResendStub Stub, Guid Reservation)> DigestedAsync(string key, ResendStub? stub = null, Probe? probe = null, bool twoRecipients = true, params (string Key, string Value)[] extra)
    {
        var made = await DueAsync(key, stub, probe, twoRecipients, extra);
        Factory.Clock.UtcNow = Closed;
        var result = await CollectAsync(made.Host);
        Assert.Equal((1, 1), (result.Digests, result.Gathered));
        return made;
    }

    // ---- end to end -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Several_due_bookings_become_one_digest_mailed_once_to_each_current_recipient_with_the_count_and_the_link_and_nothing_about_a_guest()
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
        var direct = await BookAsync(host, "dg-direct", name: "Nguyen Van A");
        var held = await HoldBookAsync(host, "dg-hold");
        var confirmations = await ScalarAsync<string>("""SELECT string_agg("ConfirmationNumber", ',') AS "Value" FROM "Reservations" """);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(2, (await ScanAsync(host)).Enqueued);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Factory.Clock.UtcNow = Closed;
        var folio = await CountAsync("FolioEntries");

        var collected = await CollectAsync(host);

        Assert.Equal((1, 1, 2, 2), (collected.Properties, collected.Digests, collected.Gathered, collected.Sources)); // two bookings, one digest
        Assert.Empty(stub.CallList); // collecting sends nothing
        Assert.Equal("Completed|digested;Completed|digested", await SourcesAsync());
        Assert.Equal(2, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(1, await EventsAsync(DigestType, "Pending"));
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));

        var result = await RunAsync(host);

        Assert.Equal(new EmailOutboxBatchResult(1, 2), result);
        Assert.Equal([DeskMail, ManagerMail], stub.CallList.Select(call => call.To).Order().ToArray());
        var rows = await DeliveryRowsAsync();
        Assert.All(rows, row => Assert.Equal((NoShowReviewEmail.DigestStaffPurpose, EmailOutboxDelivery.StatusAccepted), (row.Purpose, row.Status)));
        Assert.All(rows, row => Assert.StartsWith("staff:", row.RecipientKey));
        Assert.Equal("Completed|fanned-out|0", await DigestStateAsync());
        foreach (var call in stub.CallList)
        {
            var all = Subject(call) + Text(call) + Html(call);
            Assert.Equal("Cần kiểm tra khách chưa đến - Riverside <b>&Spa", Subject(call));
            Assert.Contains("Có 2 đơn đặt phòng đã đến hạn kiểm tra khách chưa đến tại Riverside <b>&Spa", Text(call));
            Assert.Contains("Riverside &lt;b&gt;&amp;Spa", Html(call));
            Assert.DoesNotContain("<b>", Html(call));
            Assert.Equal([$"{Origin}/arrivals"], System.Text.RegularExpressions.Regex.Matches(Text(call), @"https://\S+").Select(match => match.Value).ToArray());
            Assert.Equal([$"{Origin}/arrivals"], System.Text.RegularExpressions.Regex.Matches(Html(call), @"https://[^\s<]+").Select(match => match.Value).ToArray());
            foreach (var secret in new[] { "Nguyen Van A", direct.ToString("D"), direct.ToString("N"), held.ToString("D"), held.ToString("N"), "guest@example.com", "desk.login@example.com", "manager.login@example.com", "other-manager@other.example", FallbackMail, "VND", "1.500.000", "token" }
                         .Concat(confirmations.Split(',')))
            {
                Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("Chưa có no-show nào được xác nhận", Text(call));
        }

        Assert.Equal(folio, await CountAsync("FolioEntries"));
        Assert.Equal(2, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "Reservations" WHERE "Status" = 'Confirmed' AND "CheckedInAtUtc" IS NULL"""));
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
        Factory.Clock.UtcNow = Closed;
        Assert.Equal(1, (await CollectAsync(host)).Digests);

        await RunAsync(host);

        Assert.Equal([FallbackMail], stub.CallList.Select(call => call.To).ToArray());
        Assert.Equal($"fallback:{PropertyId:N}", Assert.Single(await DeliveryRowsAsync()).RecipientKey);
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
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);

        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal(DeskMail, stub.CallList[0].To.ToLowerInvariant());
        Assert.DoesNotContain(stub.CallList, call => call.To is FallbackMail or "opted-out@riverside.example");
        Assert.Single(await DeliveryRowsAsync());
    }

    [Fact]
    public async Task With_nobody_to_tell_the_digest_completes_with_no_delivery_and_a_recipient_added_later_does_not_reopen_it()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        await SetFallbackAsync("other-fallback@other.example", OtherPropertyId); // another Property's fallback is never borrowed
        var stub = new ResendStub();
        using var host = Stack(stub);
        await BookAsync(host, "roster-none");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await DigestStateAsync());
        await SetFallbackAsync(FallbackMail); // somebody is added afterwards
        await RunAsync(host);
        Factory.Clock.UtcNow = Closed.AddMinutes(10);
        Assert.Equal(0, (await CollectAsync(host)).Digests); // nothing is left to gather: the source is closed
        await RunAsync(host);
        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
    }

    // ---- rollout: what exists, and what does not -------------------------------------------------------------------------------------

    private static bool HasHandler(IServiceProvider services, string type) =>
        services.CreateScope().ServiceProvider.GetServices<IEmailOutboxEventHandler>().Any(handler => handler.EventType == type);

    private static bool HasGuard(IServiceProvider services, string purpose) =>
        services.CreateScope().ServiceProvider.GetServices<IEmailDeliveryPreSendGuard>().Any(guard => guard.Purpose == purpose);

    [Fact]
    public async Task Everything_is_off_by_default_yet_both_guards_are_always_there_and_only_the_digest_handler_and_template_exist_when_delivery_and_the_provider_are_on()
    {
        await SeedAsync();
        using var defaults = Host(false);
        foreach (var type in new[] { SourceType, DigestType }) Assert.False(HasHandler(defaults.Services, type));
        Assert.True(HasGuard(defaults.Services, NoShowReviewEmail.DigestStaffPurpose));
        Assert.True(HasGuard(defaults.Services, NoShowReviewEmail.StaffPurpose)); // the retired per-booking purpose is still guarded
        Assert.False(defaults.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.DigestStaffTemplate));

        var stub = new ResendStub();
        foreach (var (delivery, provider) in new[] { (false, true), (true, false) })
        {
            using var off = Stack(stub, delivery: delivery, provider: provider);
            foreach (var type in new[] { SourceType, DigestType }) Assert.False(HasHandler(off.Services, type));
            Assert.True(HasGuard(off.Services, NoShowReviewEmail.DigestStaffPurpose));
            Assert.True(HasGuard(off.Services, NoShowReviewEmail.StaffPurpose));
            Assert.False(off.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.DigestStaffTemplate));
        }

        using var on = Stack(stub);
        Assert.True(HasHandler(on.Services, DigestType));
        Assert.False(HasHandler(on.Services, SourceType)); // PR11E's per-booking handler is gone: nothing claims a source event
        Assert.True(HasGuard(on.Services, NoShowReviewEmail.DigestStaffPurpose));
        Assert.True(HasGuard(on.Services, NoShowReviewEmail.StaffPurpose));
        Assert.True(on.Services.GetRequiredService<EmailTemplateRenderer>().Has(NoShowReviewEmail.DigestStaffTemplate));
        Assert.False(on.Services.GetRequiredService<EmailTemplateRenderer>().Has("no-show-reminder-staff")); // no parallel per-booking template
    }

    [Theory]
    [InlineData("delivery")]
    [InlineData("dispatch")]
    [InlineData("provider")]
    [InlineData("reminders")]
    [InlineData("arrivals")]
    [InlineData("no-show")]
    [InlineData("inactive")]
    public async Task Without_every_gate_nothing_is_collected_no_digest_member_or_provider_call_exists_and_the_sources_are_untouched(string gate)
    {
        var (producer, _, _) = await DueAsync("gate-" + gate);
        producer.Dispose();
        var stub = new ResendStub();
        if (gate == "inactive") await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        using var off = Stack(stub, delivery: gate != "delivery", dispatch: gate != "dispatch", provider: gate != "provider", reminders: gate != "reminders", arrivals: gate != "arrivals", noShow: gate != "no-show");
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(off);
        await RunAsync(off);

        Assert.Equal(0, result.Digests);
        Assert.Equal(0, await EventsAsync(DigestType));
        Assert.Equal(0, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal("Pending|", await SourcesAsync()); // not closed, not marked
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Empty(stub.CallList);
    }

    [Fact]
    public async Task With_delivery_off_a_queued_digest_stays_pending_costs_nothing_and_makes_no_delivery()
    {
        var (producer, _, _) = await DigestedAsync("off-1");
        producer.Dispose();
        var stub = new ResendStub();
        using var off = Stack(stub, delivery: false); // the dispatcher is on, the provider is configured, the handler does not exist

        var result = await RunAsync(off);

        Assert.Equal(new EmailOutboxBatchResult(0, 0), result);
        Assert.Equal("Pending||0", await DigestStateAsync()); // never selected: no attempt spent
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
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);

        await RunAsync(host);

        Assert.Contains("https://admin.example.test:8443/arrivals", Text(Assert.Single(stub.CallList)));
    }

    [Theory]
    [InlineData("reminders")]
    [InlineData("arrivals")]
    [InlineData("no-show")]
    public async Task A_property_that_left_a_pilot_between_collection_and_fan_out_gets_no_mail_and_the_closed_digest_is_not_reopened_when_it_comes_back(string pilot)
    {
        var (producer, _, _) = await DigestedAsync("pilot-" + pilot);
        producer.Dispose();
        var stub = new ResendStub();
        using (var off = Stack(stub, reminders: pilot != "reminders", arrivals: pilot != "arrivals", noShow: pilot != "no-show"))
        {
            await RunAsync(off);
        }

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await DigestStateAsync());
        using var back = Stack(stub);
        await RunAsync(back);
        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
    }

    [Fact]
    public async Task The_producers_flag_does_not_decide_delivery_a_source_queued_earlier_is_still_gathered_and_mailed_with_the_producer_worker_off()
    {
        var (producer, stub, _) = await DueAsync("worker-off"); // queued by a scan; no hosted producer has ever been on
        producer.Dispose();
        using var consumer = Stack(stub, extra: ("Booking:NoShowReminders:WorkerEnabled", "false"));
        Factory.Clock.UtcNow = Closed;
        Assert.Equal(1, (await CollectAsync(consumer)).Digests);

        await RunAsync(consumer);

        Assert.Equal([DeskMail, ManagerMail], stub.CallList.Select(call => call.To).Order().ToArray());
    }

    [Fact]
    public async Task The_hosted_digest_worker_collects_at_start_up_through_the_normal_entry_point_only_when_delivery_dispatch_and_the_provider_are_on()
    {
        var (producer, _, _) = await DueAsync("worker-entry"); // a source is queued
        producer.Dispose();
        Factory.Clock.UtcNow = Closed; // the slot is closed before any host below starts

        var stub = new ResendStub();
        foreach (var gate in new[] { "delivery", "dispatch", "provider" })
        {
            using var off = Stack(stub, delivery: gate != "delivery", dispatch: gate != "dispatch", provider: gate != "provider", digestWorker: true);
            _ = off.Server; // started: its hosted services run
            await Task.Delay(1500);
            Assert.Equal(0, await EventsAsync(DigestType)); // with a gate off the worker does nothing
        }

        using var on = Stack(stub, digestWorker: true);
        _ = on.Server;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await EventsAsync(DigestType) == 0)
        {
            await Task.Delay(100, timeout.Token);
        }

        Assert.Equal("Completed|digested", await SourcesAsync());
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Empty(stub.CallList); // the worker only gathers: the dispatcher sends
    }

    // ---- the slot, sealing and paging -------------------------------------------------------------------------------------------------

    private Guid DigestId(DateTimeOffset slotStart, Guid? property = null) => BookingEmailEvents.NoShowReviewDigestEventId(property ?? PropertyId, slotStart);

    private Task SetSourceCreatedAsync(Guid reservation, string createdAt, Guid? property = null) =>
        ExecuteAsync($"""UPDATE "EmailOutboxEvents" SET "CreatedAtUtc" = '{createdAt}' WHERE "Id" = '{BookingEmailEvents.NoShowReviewDueEventId(property ?? PropertyId, reservation, Standard)}'""");

    [Fact]
    public async Task A_slot_closes_at_its_end_exactly_a_source_just_inside_is_gathered_one_at_the_end_waits_for_the_next_slot_and_an_unclosed_slot_makes_no_digest()
    {
        var (host, stub, a) = await DueAsync("slot-a");
        using var _ = host;
        var b = await HoldBookAsync(host, "slot-b");
        Assert.Equal(1, (await ScanAsync(host)).Enqueued); // the second booking's source
        await SetSourceCreatedAsync(a, "2026-07-26T15:04:59.999999Z"); // one microsecond before the slot's end
        await SetSourceCreatedAsync(b, "2026-07-26T15:05:00Z"); // exactly at the end: not before it

        Factory.Clock.UtcNow = Closed.AddTicks(-10); // 15:04:59.999999: still inside the slot that starts at 15:00 (the slot [14:55, 15:00) is the one that has closed)
        Assert.Equal(0, (await CollectAsync(host)).Digests);
        Assert.Equal(0, await EventsAsync(DigestType));

        Factory.Clock.UtcNow = Closed; // 15:05:00: [15:00, 15:05) has closed
        var first = await CollectAsync(host);
        Assert.Equal((1, 1), (first.Digests, first.Gathered));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "DigestEventId" = '{DigestId(Standard)}'"""));
        Assert.Equal("Pending|;Completed|digested", string.Join(';', (await SourcesAsync()).Split(';').Order(StringComparer.Ordinal).Reverse())); // b waits, a is gathered

        Factory.Clock.UtcNow = Closed.AddMinutes(5);
        var second = await CollectAsync(host);
        Assert.Equal((1, 1), (second.Digests, second.Gathered));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "DigestEventId" = '{DigestId(Standard.AddMinutes(5))}'"""));
        Assert.Equal(2, await EventsAsync(DigestType));
        Assert.Empty(stub.CallList);
    }

    [Fact]
    public async Task A_sealed_digest_takes_no_late_member_a_source_committed_after_it_waits_for_the_next_slot_and_a_second_pass_in_the_slot_adds_nothing()
    {
        var (host, _, a) = await DueAsync("seal-a");
        using var _ = host;
        var b = await HoldBookAsync(host, "seal-b");
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        await ExecuteAsync($"""DELETE FROM "EmailOutboxEvents" WHERE "Id" = '{BookingEmailEvents.NoShowReviewDueEventId(PropertyId, b, Standard)}'"""); // b's source is not committed yet

        Factory.Clock.UtcNow = Closed;
        Assert.Equal((1, 1), ((await CollectAsync(host)).Digests, 1));
        await InsertSourceAsync(b, Standard, "2026-07-26T15:03:00Z"); // it commits late, with a creation time inside the slot that is already sealed
        Factory.Clock.UtcNow = Closed.AddMinutes(2);
        var again = await CollectAsync(host);
        Assert.Equal((0, 1), (again.Digests, again.Sealed)); // the same slot: sealed, nothing added
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "DigestEventId" = '{DigestId(Standard)}'"""));

        Factory.Clock.UtcNow = Closed.AddMinutes(5);
        Assert.Equal(1, (await CollectAsync(host)).Digests); // the next slot gathers it
        Assert.Equal(2, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(2, await EventsAsync(DigestType));
        Assert.NotEqual(Guid.Empty, a);
    }

    [Fact]
    public async Task An_empty_slot_makes_no_digest_and_no_mail_and_old_sources_are_not_backfilled_into_a_series_of_slots()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        Factory.Clock.UtcNow = Closed;
        var empty = await CollectAsync(host);
        Assert.Equal((1, 0), (empty.Properties, empty.Digests));
        Assert.Equal(0, await EventsAsync(DigestType));

        var a = await BookAsync(host, "backfill-a");
        var b = await HoldBookAsync(host, "backfill-b");
        await InsertSourceAsync(a, Standard, "2026-07-23T00:00:00Z"); // days older than the slot
        await InsertSourceAsync(b, Standard, "2026-07-26T14:57:00Z");

        var result = await CollectAsync(host);

        Assert.Equal((1, 2), (result.Digests, result.Gathered)); // ONE digest, for the slot that has just closed
        Assert.Equal(1, await EventsAsync(DigestType));
        Assert.Equal(DigestId(Standard), await ScalarAsync<Guid>($"""SELECT "Id" AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{DigestType}'"""));
        await RunAsync(host);
        Assert.Single(stub.CallList);
    }

    [Fact]
    public async Task A_full_first_page_of_malformed_sources_with_one_creation_time_does_not_hide_the_valid_ones_behind_it_and_many_pages_are_still_one_digest()
    {
        var (host, stub, _) = await DueAsync("pages-a");
        using var _ = host;
        await HoldBookAsync(host, "pages-b");
        Assert.Equal(1, (await ScanAsync(host)).Enqueued); // two valid sources, created at 15:00
        await ExecuteAsync(
            $"""
            INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc")
            SELECT gen_random_uuid(), '{SourceType}', 1, '{PropertyId}', jsonb_build_object('bad', g), 'Pending', 0, '2000-01-01T00:00:00Z', '2000-01-01T00:00:00Z' FROM generate_series(1, 101) g
            """); // 101 sources with the SAME creation time: the second page starts on the id tie-break
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host);

        Assert.Equal((101, 2, 1, 103), (result.Malformed, result.Gathered, result.Digests, result.Sources));
        Assert.Equal(1, await EventsAsync(DigestType));
        Assert.Equal(2, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(101, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "Status" = 'Failed' AND "LastOutcome" = 'payload-invalid'"""));
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "Status" = 'Pending'"""));
        await RunAsync(host);
        Assert.Equal(2, stub.CallList.Count); // two recipients, one mail each, for ONE digest
        Assert.Contains("Có 2 đơn", Text(stub.CallList[0]));
    }

    [Fact]
    public async Task Many_bookings_due_together_across_several_pages_are_still_one_digest_and_one_mail_per_recipient_with_the_whole_count()
    {
        var (host, stub, template) = await DueAsync("many-1"); // one real booking and its source, created at 15:00
        using var _ = host;
        await ExecuteAsync(
            $"""
            INSERT INTO "Reservations"
            SELECT (jsonb_populate_record(NULL::"Reservations", to_jsonb(t) || jsonb_build_object('Id', gen_random_uuid(), 'ConfirmationNumber', 'BHAMANY' || lpad(g::text, 6, '0'), 'GuestAccessTokenHash', md5(random()::text) || md5(random()::text)))).*
            FROM "Reservations" t, generate_series(1, 101) g WHERE t."Id" = '{template}'
            """);
        var clones = (await ScalarAsync<string>("""SELECT string_agg("Id"::text, ',') AS "Value" FROM "Reservations" WHERE "ConfirmationNumber" LIKE 'BHAMANY%'""")).Split(',').Select(Guid.Parse).ToArray();
        Assert.Equal(101, clones.Length);
        foreach (var clone in clones) await InsertSourceAsync(clone, Standard); // each a valid source with its own derived id, older than the first
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host); // 102 candidates: two pages of 100 and 2

        Assert.Equal((1, 102, 0, 102), (result.Digests, result.Gathered, result.Malformed, result.Sources));
        Assert.Equal(1, await EventsAsync(DigestType));
        Assert.Equal(102, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(102, await ScalarAsync<long>($"""SELECT count(DISTINCT "ReservationId") AS "Value" FROM "NoShowReminderDigestMembers" WHERE "DigestEventId" = '{DigestId(Standard)}'"""));
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "Status" = 'Pending'"""));
        Factory.Clock.UtcNow = Closed.AddMinutes(1);
        Assert.Equal((0, 1), ((await CollectAsync(host)).Digests, 1)); // a second pass inside the slot adds nothing
        Assert.Equal(1, await EventsAsync(DigestType));

        await RunAsync(host); // the handler and the guard re-check all 102 members

        Assert.Equal(2, stub.CallList.Count); // ONE digest: one mail per recipient, not 102
        Assert.All(stub.CallList, call => Assert.Contains("Có 102 đơn", Text(call)));
        Assert.Equal(2, (await DeliveryRowsAsync()).Length);
    }

    [Fact]
    public async Task Two_properties_are_independent_each_gets_its_own_digest_and_only_its_own_recipients()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        await SetFallbackAsync(FallbackMail, OtherPropertyId);
        var stub = new ResendStub();
        using var host = Stack(stub, properties: [PropertyId, OtherPropertyId]);
        var one = await BookAsync(host, "two-props");
        var clone = Guid.NewGuid();
        await CloneReservationAsync(one, clone, OtherPropertyId, "BHACLONEP2");
        await InsertSourceAsync(one, Standard);
        await InsertSourceAsync(clone, Standard, property: OtherPropertyId);
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host);
        await RunAsync(host);

        Assert.Equal((2, 2, 2), (result.Properties, result.Digests, result.Gathered));
        Assert.Equal(2, await EventsAsync(DigestType));
        Assert.Equal([FallbackMail, DeskMail], stub.CallList.Select(call => call.To).Order().ToArray());
        Assert.Contains("Other Hotel", Subject(stub.CallList.Single(call => call.To == FallbackMail)));
        Assert.DoesNotContain("Other Hotel", Subject(stub.CallList.Single(call => call.To == DeskMail)));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "PropertyId" = '{OtherPropertyId}'"""));
    }

    [Fact]
    public async Task Two_collectors_waiting_on_the_same_slot_make_one_digest_and_a_restart_finds_it_sealed()
    {
        var (first, stub, _) = await DueAsync("race-a");
        using var _ = first;
        using var second = Stack(stub);
        Factory.Clock.UtcNow = Closed;
        var key = BookingAdvisoryLockKeys.ForNoShowReminderDigest(PropertyId);

        await using var blocker = await HoldAdvisoryAsync(key);
        var a = CollectAsync(first);
        var b = CollectAsync(second);
        await WaitForWaitersAsync(key, 2); // both are queued on the Property's collector lock: a wrong key would never show two waiters
        Assert.Equal(0, await EventsAsync(DigestType));
        await ReleaseAsync(blocker, key);
        var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((1, 1), (results.Sum(result => result.Digests), results.Sum(result => result.Sealed)));
        Assert.Equal(1, await EventsAsync(DigestType));
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
        using var restarted = Stack(stub); // a new process, nothing remembered in memory
        var again = await CollectAsync(restarted);
        Assert.Equal((0, 1), (again.Digests, again.Sealed));
        Assert.Equal(1, await EventsAsync(DigestType));
    }

    // ---- the atomic write ---------------------------------------------------------------------------------------------------------

    private sealed class FailAfterInsert
    {
        public volatile bool On; // armed only for the collection: a booking's own e-mail event uses the same outbox
    }

    private sealed class FlakyOutbox(IEmailOutbox inner, FailAfterInsert failing) : IEmailOutbox
    {
        public async Task<EmailOutboxEnqueueStatus> EnqueueAsync(EmailOutboxEventRequest request, CancellationToken cancellationToken)
        {
            var status = await inner.EnqueueAsync(request, cancellationToken);
            return failing.On ? throw new InvalidOperationException("injected failure after the insert") : status;
        }
    }

    [Theory]
    [InlineData("enqueue")]
    [InlineData("member-insert")]
    [InlineData("source-update")]
    [InlineData("source-handled-elsewhere")]
    public async Task A_failure_at_any_step_of_the_write_rolls_back_the_digest_its_members_and_the_source_marks_and_the_next_pass_makes_exactly_one_digest(string failure)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var probe = new Probe();
        var flaky = new FailAfterInsert();
        var stub = new ResendStub();
        using var host = Stack(stub, probe: probe, services: s =>
        {
            if (failure != "enqueue") return;
            var original = s.Single(descriptor => descriptor.ServiceType == typeof(IEmailOutbox));
            s.Remove(original);
            s.AddScoped<IEmailOutbox>(provider => new FlakyOutbox((IEmailOutbox)ActivatorUtilities.CreateInstance(provider, original.ImplementationType!), flaky));
        });
        var reservation = await BookAsync(host, "atomic-" + failure);
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        Factory.Clock.UtcNow = Closed;
        flaky.On = failure == "enqueue";
        switch (failure)
        {
            case "member-insert": probe.FailOn = text => text.Contains("INSERT INTO \"NoShowReminderDigestMembers\"", StringComparison.Ordinal); break;
            case "source-update": probe.FailOn = text => text.Contains("UPDATE \"EmailOutboxEvents\"", StringComparison.Ordinal); break;
            case "source-handled-elsewhere":
                // An old instance (or anything else) closes the source between the collector's read and its marking: the counts no longer match.
                probe.BeforeCommandWhen = text => text.Contains("UPDATE \"EmailOutboxEvents\"", StringComparison.Ordinal);
                probe.BeforeCommand = () => ExecuteAsync($"""UPDATE "EmailOutboxEvents" SET "Status" = 'Completed', "CompletedAtUtc" = now(), "LastOutcome" = 'elsewhere' WHERE "EventType" = '{SourceType}'""");
                break;
        }

        var failed = await CollectAsync(host);

        Assert.Equal(1, failed.Failures);
        Assert.Equal(0, await EventsAsync(DigestType)); // no digest event
        Assert.Equal(0, await CountAsync("NoShowReminderDigestMembers")); // no member
        Assert.Equal(failure == "source-handled-elsewhere" ? "Completed|elsewhere" : "Pending|", await SourcesAsync()); // no source mark of ours
        Assert.Empty(stub.CallList);

        flaky.On = false;
        var retry = await CollectAsync(host);

        if (failure == "source-handled-elsewhere")
        {
            Assert.Equal(0, retry.Digests); // somebody else already closed it: nothing is left to gather
            Assert.Equal(0, await EventsAsync(DigestType));
        }
        else
        {
            Assert.Equal((1, 1, 0), (retry.Digests, retry.Gathered, retry.Failures));
            Assert.Equal(1, await EventsAsync(DigestType));
            Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
            Assert.Equal("Completed|digested", await SourcesAsync());
            Assert.Equal(0, (await CollectAsync(host)).Digests); // and a third pass adds nothing
            Assert.Equal(1, await EventsAsync(DigestType));
        }

        Assert.NotEqual(Guid.Empty, reservation);
    }

    private Task InsertEventRawAsync(Guid id, string type, Guid property, string status = "Pending") =>
        ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc"{(status == "Completed" ? ",\"CompletedAtUtc\"" : string.Empty)}) VALUES ('{id}','{type}',1,'{property}',jsonb_build_object('x',1),'{status}',0,now(),now(){(status == "Completed" ? ",now()" : string.Empty)})""");

    private Task InsertMemberRawAsync(Guid source, Guid digest, Guid property) =>
        ExecuteAsync($"""INSERT INTO "NoShowReminderDigestMembers" ("SourceEventId","DigestEventId","PropertyId","ReservationId","DeadlineUtc","CreatedAtUtc") VALUES ('{source}','{digest}','{property}','{Guid.NewGuid()}',now(),now())""");

    [Fact]
    public async Task The_database_itself_refuses_a_second_digest_for_a_source_another_propertys_events_and_a_source_that_is_its_own_digest()
    {
        await SeedAsync();
        await AddOtherPropertyAsync();
        Guid source = Guid.NewGuid(), digestOne = Guid.NewGuid(), digestTwo = Guid.NewGuid(), foreignDigest = Guid.NewGuid();
        await InsertEventRawAsync(source, SourceType, PropertyId, "Completed");
        await InsertEventRawAsync(digestOne, DigestType, PropertyId);
        await InsertEventRawAsync(digestTwo, DigestType, PropertyId);
        await InsertEventRawAsync(foreignDigest, DigestType, OtherPropertyId);
        await InsertMemberRawAsync(source, digestOne, PropertyId); // the one allowed assignment

        async Task Refused(string expected, Func<Task> action)
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(action);
            var actual = $"{failure.SqlState}:{failure.ConstraintName}";
            Assert.True(actual.StartsWith(expected, StringComparison.Ordinal), $"expected {expected}, the database said {actual}");
        }

        await Refused("23505:PK_NoShowReminderDigestMembers", () => InsertMemberRawAsync(source, digestTwo, PropertyId)); // a source belongs to one digest only
        var otherSource = Guid.NewGuid();
        await InsertEventRawAsync(otherSource, SourceType, PropertyId, "Completed");
        await Refused("23503:", () => InsertMemberRawAsync(otherSource, digestOne, OtherPropertyId)); // the member's Property must be the source's and the digest's
        await Refused("23503:", () => InsertMemberRawAsync(otherSource, foreignDigest, PropertyId)); // a digest of another Property cannot take this Property's source
        await Refused("23514:CK_NoShowReminderDigestMembers_Distinct", () => InsertMemberRawAsync(digestTwo, digestTwo, PropertyId));
        await Refused("23514:CK_NoShowReminderDigestMembers_Ids", () => InsertMemberRawAsync(Guid.Empty, digestOne, PropertyId));
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
        // Restrict: an event that has a member cannot be deleted.
        await Refused("23001:FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_So", () => ExecuteAsync($"""DELETE FROM "EmailOutboxEvents" WHERE "Id" = '{source}'"""));
        await Refused("23001:FK_NoShowReminderDigestMembers_EmailOutboxEvents_PropertyId_Di", () => ExecuteAsync($"""DELETE FROM "EmailOutboxEvents" WHERE "Id" = '{digestOne}'"""));
    }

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

    // ---- what a source looks like when the digest is made, and between collection and fan-out -------------------------------------------

    private async Task<DateTimeOffset> WindowEndAsync() => await Task.FromResult(Local(CheckIn.AddDays(2), "00:00"));

    [Theory]
    [InlineData("checked-in", "stale-reservation-checked-in")]
    [InlineData("extended-later", "stale-deadline-changed")]
    [InlineData("approved-after-hours", "stale-deadline-changed")] // PR12E: the extension is written by a real Manager approval, not by SQL
    [InlineData("cancelled", "stale-reservation-not-confirmed")]
    [InlineData("time-zone-unavailable", "stale-time-zone-unavailable")]
    [InlineData("window-closed", "stale-window-closed")]
    [InlineData("before-deadline", "stale-not-due")]
    public async Task A_stale_source_is_closed_with_a_safe_outcome_no_digest_is_made_for_it_and_nothing_is_sent(string change, string outcome)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub, extra: change == "approved-after-hours" ? new[] { ("Booking:ReservationManagement:ArrivalRequests:PropertyIds:0", PropertyId.ToString()) } : Array.Empty<(string, string)>());
        var (reservation, token) = await BookWithTokenAsync(host, "stale-" + change);
        if (change == "cancelled") await CancelAsync(host, reservation, token); // before the cut-off, so the API allows it
        await InsertSourceAsync(reservation, Standard);
        switch (change)
        {
            case "checked-in": await CheckInAsync(reservation); break;
            case "extended-later": await SetExtensionAsync(reservation, Local(CheckIn.AddDays(1), "01:30")); break;
            case "approved-after-hours": await ApproveAfterHoursAsync(host, reservation); break;
            case "time-zone-unavailable": await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Not/AZone' WHERE "Id" = '{PropertyId}'"""); break;
        }

        Factory.Clock.UtcNow = change switch { "window-closed" => (await WindowEndAsync()).AddHours(1), "before-deadline" => Standard.AddHours(-1), _ => Closed };

        var result = await CollectAsync(host);
        await RunAsync(host);

        Assert.Equal((0, 1), (result.Digests, result.Closed));
        Assert.Equal($"Completed|{outcome}", await SourcesAsync());
        Assert.Equal(0, await EventsAsync(DigestType));
        Assert.Equal(0, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Empty(stub.CallList);
    }

    [Fact]
    public async Task A_property_that_is_inactive_is_not_collected_and_its_sources_are_left_exactly_as_they_were()
    {
        var (host, stub, _) = await DueAsync("inactive-1");
        using var _ = host;
        await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'""");
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host);

        Assert.Equal((0, 0), (result.Properties, result.Digests));
        Assert.Equal("Pending|", await SourcesAsync());
        Assert.Empty(stub.CallList);
    }

    [Theory]
    [InlineData("checked-in")]
    [InlineData("extended-later")]
    [InlineData("property-inactive")]
    [InlineData("time-zone-unavailable")]
    [InlineData("window-closed")]
    public async Task When_every_source_goes_stale_between_collection_and_fan_out_the_digest_completes_with_no_mail(string change)
    {
        var (host, stub, reservation) = await DigestedAsync("fanout-stale-" + change);
        using var _ = host;
        switch (change)
        {
            case "checked-in": await CheckInAsync(reservation); break;
            case "extended-later": await SetExtensionAsync(reservation, Local(CheckIn.AddDays(1), "01:30")); break;
            case "property-inactive": await ExecuteAsync($"""UPDATE "Properties" SET "IsActive" = false WHERE "Id" = '{PropertyId}'"""); break;
            case "time-zone-unavailable": await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Not/AZone' WHERE "Id" = '{PropertyId}'"""); break;
            case "window-closed": Factory.Clock.UtcNow = (await WindowEndAsync()).AddHours(1); break;
        }

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal("Completed|fanned-out|0", await DigestStateAsync());
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers")); // the digest keeps what it gathered
    }

    [Fact]
    public async Task When_only_some_sources_go_stale_between_collection_and_fan_out_the_count_in_the_mail_is_the_ones_still_due()
    {
        var (host, stub, _) = await DueAsync("partial-a");
        using var _ = host;
        var second = await HoldBookAsync(host, "partial-b");
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        Factory.Clock.UtcNow = Closed;
        Assert.Equal((1, 2), ((await CollectAsync(host)).Digests, 2));
        await CheckInAsync(second);

        await RunAsync(host);

        Assert.Equal(2, stub.CallList.Count);
        Assert.All(stub.CallList, call => Assert.Contains("Có 1 đơn", Text(call)));
        Assert.Equal(2, await CountAsync("NoShowReminderDigestMembers"));
    }

    [Fact]
    public async Task The_guests_own_estimate_never_moves_the_deadline_so_a_booking_with_a_late_estimate_is_gathered_at_the_standard_deadline()
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "eta-1");
        await ExecuteAsync($"""INSERT INTO "ReservationArrivalEstimates" ("PropertyId", "ReservationId", "ArrivalDate", "ArrivalTime", "TimeZoneId", "UpdatedAtUtc") VALUES ('{PropertyId}', '{reservation}', '{CheckIn.AddDays(1):yyyy-MM-dd}', '02:00', 'Asia/Ho_Chi_Minh', now())""");
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(1, (await ScanAsync(host)).Enqueued);
        Factory.Clock.UtcNow = Closed;
        Assert.Equal(1, (await CollectAsync(host)).Digests);

        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal(Standard, await ScalarAsync<DateTimeOffset>("""SELECT "DeadlineUtc" AS "Value" FROM "NoShowReminderDigestMembers" """));
    }

    [Fact]
    public async Task An_extension_past_midnight_is_gathered_with_the_extended_deadline_once_it_is_reached_and_the_old_deadlines_source_is_closed_as_stale()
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
        await InsertSourceAsync(reservation, Standard); // an event written for the OLD (22:00) deadline
        Factory.Clock.UtcNow = extended.AddMinutes(5);

        var result = await CollectAsync(host);
        await RunAsync(host);

        Assert.Equal((1, 1, 1), (result.Digests, result.Gathered, result.Closed));
        Assert.Equal(extended, await ScalarAsync<DateTimeOffset>("""SELECT "DeadlineUtc" AS "Value" FROM "NoShowReminderDigestMembers" """));
        Assert.Contains("Completed|stale-deadline-changed", await SourcesAsync());
        Assert.Single(stub.CallList);
    }

    // ---- malformed sources and defective digests ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("extra-field", "payload-invalid")]
    [InlineData("missing-deadline", "payload-invalid")]
    [InlineData("number-type", "payload-invalid")]
    [InlineData("empty-guid", "payload-invalid")]
    [InlineData("uppercase-guid", "payload-invalid")]
    [InlineData("deadline-format", "payload-invalid")]
    [InlineData("event-id-mismatch", "event-id-mismatch")]
    [InlineData("unknown-reservation", "reservation-not-found")]
    [InlineData("other-property-reservation", "reservation-not-found")]
    public async Task A_malformed_source_is_recorded_as_a_failure_with_a_safe_code_and_never_blocks_the_valid_one_after_it(string defect, string code)
    {
        var (host, stub, valid) = await DueAsync("malformed-" + defect);
        using var _ = host;
        var reservation = Guid.NewGuid();
        var good = new Dictionary<string, object> { ["reservationId"] = reservation.ToString("D"), ["deadlineUtc"] = BookingEmailEvents.DeadlineText(Standard) };
        var eventId = BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, Standard);
        switch (defect)
        {
            case "extra-field": good["note"] = "x"; break;
            case "missing-deadline": good.Remove("deadlineUtc"); break;
            case "number-type": good["deadlineUtc"] = 20260726; break;
            case "empty-guid": good["reservationId"] = Guid.Empty.ToString("D"); break;
            case "uppercase-guid": good["reservationId"] = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee").ToString("D").ToUpperInvariant(); break;
            case "deadline-format": good["deadlineUtc"] = "2026-07-26T15:00:00Z"; break;
            case "event-id-mismatch": eventId = Guid.NewGuid(); break;
            case "other-property-reservation": // a real booking, but of ANOTHER Property: the lookup is scoped by both ids
                await AddOtherPropertyAsync();
                await CloneReservationAsync(valid, reservation, OtherPropertyId, "BHACLONEOP");
                break;
        }

        await ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc") VALUES ('{eventId}','{SourceType}',1,'{PropertyId}','{JsonSerializer.Serialize(good).Replace("{", "{{").Replace("}", "}}")}'::jsonb,'Pending',0,'2000-01-01T00:00:00Z','2000-01-01T00:00:00Z')""");
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host);
        await RunAsync(host);

        Assert.Equal((1, 1, 1), (result.Malformed, result.Gathered, result.Digests));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "Status" = 'Failed' AND "LastOutcome" = '{code}'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "Status" = 'Completed' AND "LastOutcome" = 'digested'"""));
        Assert.Equal(2, stub.CallList.Count); // the valid source was mailed to both recipients
        Assert.Contains("Có 1 đơn", Text(stub.CallList[0]));
    }

    [Theory]
    [InlineData("extra-field", "payload-invalid")]
    [InlineData("event-id-mismatch", "event-id-mismatch")]
    [InlineData("no-members", "digest-empty")]
    public async Task A_defective_digest_event_is_refused_with_a_safe_code_and_nothing_is_queued_or_sent(string defect, string code)
    {
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var id = BookingEmailEvents.NoShowReviewDigestEventId(PropertyId, Standard);
        var payload = $$"""{"slotStartUtc":"{{BookingEmailEvents.DeadlineText(Standard)}}"}""";
        if (defect == "extra-field") payload = $$"""{"slotStartUtc":"{{BookingEmailEvents.DeadlineText(Standard)}}","note":"x"}""";
        if (defect == "event-id-mismatch") id = Guid.NewGuid();
        await ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc") VALUES ('{id}','{DigestType}',1,'{PropertyId}','{payload.Replace("{", "{{").Replace("}", "}}")}'::jsonb,'Pending',0,'2000-01-01T00:00:00Z','2000-01-01T00:00:00Z')""");
        Factory.Clock.UtcNow = Closed;

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
        Assert.Equal($"Pending|{code}|1", await DigestStateAsync());
    }

    // ---- the pre-send guard: what changes between fan-out and send ---------------------------------------------------------------------

    private async Task<(WebApplicationFactory<Program> Host, ResendStub Stub, Guid Reservation, Probe Probe)> HookedAsync(string key, bool twoRecipients = true)
    {
        var probe = new Probe();
        var (host, stub, reservation) = await DigestedAsync(key, probe: probe, twoRecipients: twoRecipients);
        return (host, stub, reservation, probe);
    }

    [Fact]
    public async Task A_booking_checked_in_between_fan_out_and_send_stops_every_delivery_before_the_provider()
    {
        var (host, stub, reservation, probe) = await HookedAsync("g-checkin");
        using var _ = host;
        probe.Before = () => CheckInAsync(reservation);

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length); // fan-out did happen, then the guard stopped both
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "reservation-checked-in", 1), row));
        Assert.Null(probe.Before);
    }

    [Fact]
    public async Task An_extension_approved_between_fan_out_and_send_stops_the_old_deadlines_mail()
    {
        var (host, stub, reservation, probe) = await HookedAsync("g-extend");
        using var _ = host;
        probe.Before = () => SetExtensionAsync(reservation, Local(CheckIn.AddDays(1), "01:30"));

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "deadline-changed", 1), row));
        Assert.Null(probe.Before);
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
        var probe = new Probe();
        var stub = new ResendStub();
        using var host = Stack(stub, probe: probe);
        await BookAsync(host, "g-recipient-" + change);
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);
        probe.Before = () => ExecuteAsync(change switch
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
        var (host, stub, _, probe) = await HookedAsync("g-fallback", twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail); // the fallback exists at fan-out
        probe.Before = () => AddStaffAsync("late.login@example.com", StaffRole.FrontDesk, "late@riverside.example");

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
        var probe = new Probe();
        var stub = new ResendStub();
        using var host = Stack(stub, probe: probe);
        await BookAsync(host, "g-samekey");
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);
        // A opts out; B now holds the very same address. The address is still in the roster, under B's key.
        probe.Before = () => ExecuteAsync(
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
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(on);
        await RunAsync(on);
        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusPending, "rate-limited", 1)], await RowsAsync());

        using var off = Stack(stub, delivery: false); // no handler any more, but the guard is there and stops what was already fanned out
        Factory.Clock.UtcNow = Closed.AddMinutes(10);
        await RunAsync(off);

        Assert.Single(stub.CallList); // not called again
        Assert.Equal([(EmailOutboxDelivery.StatusFailed, "delivery-disabled", 2)], await RowsAsync());
    }

    [Fact]
    public async Task A_window_that_closes_while_the_guard_waits_is_enforced_on_a_fresh_clock_and_the_provider_is_never_called()
    {
        var probe = new Probe();
        var (host, stub, _) = await DueAsync("g-window", probe: probe);
        using var _ = host;
        var windowEnd = await WindowEndAsync();
        Factory.Clock.UtcNow = windowEnd.AddSeconds(-60); // open, with more than the 20 s call to spare, and a jump below the 90 s lease
        Assert.Equal(1, (await CollectAsync(host)).Digests);
        probe.Before = () =>
        {
            Factory.Clock.UtcNow = windowEnd.AddSeconds(1); // the guard has already read the clock; this is a slow read that ends after the window
            return Task.CompletedTask;
        };

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "window-closed", 1), row));
        Assert.Null(probe.Before);
    }

    [Fact]
    public async Task Too_little_time_before_the_window_closes_for_the_call_itself_stops_the_delivery()
    {
        var (host, stub, _) = await DueAsync("g-late");
        using var _ = host;
        Factory.Clock.UtcNow = (await WindowEndAsync()).AddSeconds(-5); // the window is open, but the 20 s call would end after it
        Assert.Equal(1, (await CollectAsync(host)).Digests);

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "window-closed", 1), row));
    }

    [Fact]
    public async Task A_property_whose_time_zone_becomes_unknown_after_fan_out_stops_every_delivery_and_no_zone_is_guessed()
    {
        var (host, stub, _, probe) = await HookedAsync("g-zone");
        using var _ = host;
        probe.Before = () => ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = 'Not/AZone' WHERE "Id" = '{PropertyId}'""");

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal((EmailOutboxDelivery.StatusFailed, "time-zone-unavailable", 1), row));
        Assert.Null(probe.Before);
    }

    [Fact]
    public async Task A_send_with_an_unknown_result_then_a_guard_stop_needs_reconciliation_and_never_calls_the_provider_again()
    {
        var stub = new ResendStub { Script = _ => Task.FromResult<ResendStub.Act>(new ResendStub.Act.Respond(500)) }; // the answer is lost: the mail may have gone
        var (host, _, reservation) = await DigestedAsync("g-unknown", stub, twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail);
        await RunAsync(host);
        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusPending, "server-error", 1)], await RowsAsync());

        await AddStaffAsync("checker.login@example.com", StaffRole.FrontDesk, null); // somebody to record the check-in; with no notification address, not a recipient
        await CheckInAsync(reservation);
        Factory.Clock.UtcNow = Closed.AddMinutes(30);
        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusNeedsReconciliation, "reservation-checked-in", 2)], await RowsAsync());
    }

    [Fact]
    public async Task A_retry_keeps_the_delivery_the_idempotency_key_and_the_frozen_message_even_if_the_property_is_renamed()
    {
        var stub = new ResendStub();
        stub.Script = call => Task.FromResult<ResendStub.Act>(call.Number == 1 ? new ResendStub.Act.Respond(429) : new ResendStub.Act.Normal());
        var (host, _, _) = await DigestedAsync("g-retry", stub, twoRecipients: false);
        using var _ = host;
        await SetFallbackAsync(FallbackMail);
        await RunAsync(host);
        var deliveryId = Assert.Single(await DeliveryRowsAsync()).Id;

        await ExecuteAsync($"""UPDATE "Properties" SET "Name" = 'Renamed Hotel' WHERE "Id" = '{PropertyId}'""");
        Factory.Clock.UtcNow = Closed.AddMinutes(10);
        await RunAsync(host);

        Assert.Equal(2, stub.CallList.Count);
        Assert.Equal($"bha-email-{deliveryId:N}", stub.CallList[0].IdempotencyKey);
        Assert.Equal(stub.CallList[0].IdempotencyKey, stub.CallList[1].IdempotencyKey);
        Assert.Equal(stub.CallList[0].Body, stub.CallList[1].Body); // the message stays as it was fanned out
        Assert.DoesNotContain("Renamed Hotel", stub.CallList[1].Body);
        Assert.Equal(1, stub.DistinctSends);
        Assert.Equal([(EmailOutboxDelivery.StatusAccepted, "accepted", 2)], await RowsAsync());
    }

    [Fact]
    public async Task When_one_source_of_the_digest_loses_its_window_between_attempts_the_same_frozen_message_goes_out_until_the_latest_window_and_when_all_do_it_stops()
    {
        // A checked in yesterday (its window ends at the start of Jul 27 local), B today (its window ends at the start of Jul 28 local): the digest holds both, the message says 2.
        var stub = new ResendStub();
        stub.Script = call => Task.FromResult<ResendStub.Act>(call.Number == 1 ? new ResendStub.Act.Respond(429) : new ResendStub.Act.Normal());
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        using var host = Stack(stub);
        await BookAsync(host, "latest-a", startOffset: 2); // check-in Jul 25
        await BookAsync(host, "latest-b", startOffset: 3); // check-in Jul 26
        Factory.Clock.UtcNow = Standard;
        Assert.Equal(2, (await ScanAsync(host)).Enqueued);
        Factory.Clock.UtcNow = Closed;
        Assert.Equal((1, 2), ((await CollectAsync(host)).Digests, 2));
        await RunAsync(host);
        Assert.Single(stub.CallList);
        Assert.Contains("Có 2 đơn", Text(stub.CallList[0]));

        // After the first booking's window (17:00Z on Jul 26) and before the second's (17:00Z on Jul 27): one source is left, the mail stays "2" and goes out.
        Factory.Clock.UtcNow = Local(CheckIn.AddDays(1), "02:00");
        await RunAsync(host);

        Assert.Equal(2, stub.CallList.Count);
        Assert.Equal(stub.CallList[0].IdempotencyKey, stub.CallList[1].IdempotencyKey);
        Assert.Equal(stub.CallList[0].Body, stub.CallList[1].Body);
        Assert.Contains("Có 2 đơn", Text(stub.CallList[1]));
        Assert.Equal([(EmailOutboxDelivery.StatusAccepted, "accepted", 2)], await RowsAsync());
    }

    [Fact]
    public async Task When_every_source_is_stale_by_the_second_attempt_the_guard_stops_the_delivery_and_nothing_is_re_rendered_or_re_sent()
    {
        var stub = new ResendStub { Script = _ => Task.FromResult<ResendStub.Act>(new ResendStub.Act.Respond(500)) }; // the first answer is lost: the mail may have gone
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        using var host = Stack(stub);
        var a = await BookAsync(host, "all-stale-a", startOffset: 2);
        var b = await BookAsync(host, "all-stale-b", startOffset: 3);
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);
        await RunAsync(host);
        Assert.Single(stub.CallList);

        await CheckInAsync(a);
        await CheckInAsync(b);
        Factory.Clock.UtcNow = Closed.AddMinutes(30); // inside the provider's idempotency window, so it is the guard that decides
        await RunAsync(host);

        Assert.Single(stub.CallList); // never called again
        Assert.Equal([(EmailOutboxDelivery.StatusNeedsReconciliation, "reservation-checked-in", 2)], await RowsAsync());
    }

    [Fact]
    public async Task Past_the_providers_idempotency_window_the_outbox_itself_stops_a_retry_even_before_any_guard_and_the_provider_is_not_called_again()
    {
        var stub = new ResendStub { Script = _ => Task.FromResult<ResendStub.Act>(new ResendStub.Act.Respond(500)) };
        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        using var host = Stack(stub);
        await BookAsync(host, "window-expired", startOffset: 3);
        Factory.Clock.UtcNow = Standard;
        await ScanAsync(host);
        Factory.Clock.UtcNow = Closed;
        await CollectAsync(host);
        await RunAsync(host);
        Assert.Single(stub.CallList);

        Factory.Clock.UtcNow = Closed.AddHours(30); // the booking's window is over too, and 30 h is past the 22 h the key is trusted
        await RunAsync(host);

        Assert.Single(stub.CallList);
        Assert.Equal([(EmailOutboxDelivery.StatusNeedsReconciliation, "window-expired", 2)], await RowsAsync());
    }

    [Fact]
    public async Task Two_dispatchers_running_together_fan_the_digest_out_once_and_send_each_mail_once()
    {
        var (first, stub, _) = await DigestedAsync("c-two");
        using var _ = first;
        using var second = Stack(stub);

        await Task.WhenAll(RunAsync(first), RunAsync(second));

        Assert.Equal(2, (await DeliveryRowsAsync()).Length);
        Assert.Equal(2, stub.CallList.Count);
        Assert.Equal(2, stub.DistinctSends);
        Assert.Equal("Completed|fanned-out|0", await DigestStateAsync());
        await RunAsync(first); // a re-run adds nothing
        Assert.Equal(2, stub.CallList.Count);
    }

    // ---- the zone's midnight (C1), through the digest -------------------------------------------------------------------------------

    private static DateTimeOffset FirstInstantOfLocalDate(TimeZoneInfo zone, DateOnly date)
    {
        var start = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddHours(-40);
        Assert.True(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, zone)) < date);
        for (var minute = 1; minute < 80 * 60; minute++)
        {
            var instant = start.AddMinutes(minute);
            if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(instant, zone)) >= date) return new DateTimeOffset(instant, TimeSpan.Zero);
        }

        throw new InvalidOperationException("The local date never reached the target in the scanned range.");
    }

    [Theory]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", -60, "sent")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", -10, "guard-stops")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", 0, "closed-at-collection")]
    [InlineData("Asia/Ho_Chi_Minh", "2026-07-26", "ordinary", 3600, "closed-at-collection")]
    [InlineData("America/Santiago", "2026-09-04", "gap", -60, "sent")]
    [InlineData("America/Santiago", "2026-09-04", "gap", -10, "guard-stops")]
    [InlineData("America/Santiago", "2026-09-04", "gap", 0, "closed-at-collection")]
    [InlineData("America/Santiago", "2026-09-04", "gap", 3600, "closed-at-collection")]
    [InlineData("America/Havana", "2024-11-01", "repeat", -60, "sent")]
    [InlineData("America/Havana", "2024-11-01", "repeat", -10, "guard-stops")]
    [InlineData("America/Havana", "2024-11-01", "repeat", 0, "closed-at-collection")]
    [InlineData("America/Havana", "2024-11-01", "repeat", 1800, "closed-at-collection")] // between the two occurrences of 00:00: a closed window does not reopen
    [InlineData("America/Havana", "2024-11-01", "repeat", 5400, "closed-at-collection")] // after the second occurrence
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", -60, "sent")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", -10, "guard-stops")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", 0, "closed-at-collection")]
    [InlineData("Pacific/Apia", "2011-12-28", "skipped-day", 3600, "closed-at-collection")]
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
            case "skipped-day": Assert.True(zone.IsInvalidTime(midnight)); break;
        }

        var windowEnd = FirstInstantOfLocalDate(zone, target);
        if (kind == "skipped-day")
        {
            Assert.Equal(target.AddDays(-1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowEnd.AddSeconds(-1), zone).DateTime));
            Assert.Equal(target.AddDays(1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(windowEnd, zone).DateTime));
        }

        var clock = windowEnd.AddSeconds(offsetSeconds);
        if (offsetSeconds < 0) Assert.Equal(checkIn.AddDays(1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock, zone).DateTime));

        await SeedAsync();
        await AddStaffAsync("desk.login@example.com", StaffRole.FrontDesk, DeskMail);
        var stub = new ResendStub();
        using var host = Stack(stub);
        var reservation = await BookAsync(host, "zone-" + kind + offsetSeconds);
        await ExecuteAsync($"""UPDATE "Properties" SET "TimeZone" = '{zoneId}' WHERE "Id" = '{PropertyId}'""");
        await ExecuteAsync($"""UPDATE "Reservations" SET "CheckIn" = '{checkIn:yyyy-MM-dd}', "CheckOut" = '{checkIn.AddDays(1):yyyy-MM-dd}' WHERE "Id" = '{reservation}'""");
        var deadline = ReservationNoShowRules.DeadlineUtc(checkIn, zone, null);
        await ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc") VALUES ('{BookingEmailEvents.NoShowReviewDueEventId(PropertyId, reservation, deadline)}','{SourceType}',1,'{PropertyId}','{PayloadOf(reservation, deadline).Replace("{", "{{").Replace("}", "}}")}'::jsonb,'Pending',0,'2000-01-01T00:00:00Z','2000-01-01T00:00:00Z')""");
        Factory.Clock.UtcNow = clock;

        var collected = await CollectAsync(host);
        await RunAsync(host);

        switch (expected)
        {
            case "sent":
                Assert.Equal(1, collected.Digests);
                Assert.Single(stub.CallList);
                Assert.Equal([(EmailOutboxDelivery.StatusAccepted, "accepted", 1)], await RowsAsync());
                break;
            case "guard-stops":
                Assert.Equal(1, collected.Digests);
                Assert.Empty(stub.CallList);
                Assert.Equal([(EmailOutboxDelivery.StatusFailed, "window-closed", 1)], await RowsAsync()); // fanned out, then stopped: not enough time for the call
                break;
            default:
                Assert.Equal((0, 1), (collected.Digests, collected.Closed));
                Assert.Equal("Completed|stale-window-closed", await SourcesAsync());
                Assert.Empty(stub.CallList);
                Assert.Equal(0, await CountAsync("EmailOutboxDeliveries"));
                break;
        }
    }

    // ---- the cutover from PR11E's per-booking path ------------------------------------------------------------------------------------

    private async Task<Guid> InsertLegacyDeliveryAsync(WebApplicationFactory<Program> host, bool uncertain)
    {
        var eventId = Guid.NewGuid();
        await ExecuteAsync($"""INSERT INTO "EmailOutboxEvents" ("Id","EventType","SchemaVersion","PropertyId","Payload","Status","FanoutAttempts","NextAttemptAtUtc","CreatedAtUtc","CompletedAtUtc","LastOutcome") VALUES ('{eventId}','{SourceType}',1,'{PropertyId}',jsonb_build_object('legacy',1),'Completed',0,now(),now(),now(),'fanned-out')""");
        var protector = host.Services.GetRequiredService<EmailOutboxProtector>();
        var recipient = protector.Protect(DeskMail);
        var message = protector.Protect("{\"subject\":\"s\",\"text\":\"t\",\"html\":\"h\"}");
        var id = Guid.NewGuid();
        await using var context = Factory.CreateDbContext();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "EmailOutboxDeliveries" ("Id","EventId","PropertyId","Purpose","RecipientKey","TemplateKey","Locale","ProtectedRecipient","ProtectedMessage","Status","Attempts","NextAttemptAtUtc","UncertainSend","CreatedAtUtc")
            VALUES ({id}, {eventId}, {PropertyId}, {NoShowReviewEmail.StaffPurpose}, 'staff:legacy', 'no-show-reminder-staff', 'vi', {recipient}, {message}, 'Pending', {(uncertain ? 1 : 0)}, {FixedUtc}, {uncertain}, {FixedUtc})
            """);
        return id;
    }

    [Theory]
    [InlineData(true, false, EmailOutboxDelivery.StatusFailed)]
    [InlineData(true, true, EmailOutboxDelivery.StatusNeedsReconciliation)]
    [InlineData(false, false, EmailOutboxDelivery.StatusFailed)]
    [InlineData(false, true, EmailOutboxDelivery.StatusNeedsReconciliation)]
    public async Task A_per_booking_delivery_queued_before_the_cutover_is_never_sent_with_delivery_on_or_off_and_keeps_its_history(bool deliveryOn, bool uncertain, string expectedStatus)
    {
        await SeedAsync();
        var stub = new ResendStub();
        using var host = Stack(stub, delivery: deliveryOn);
        var id = await InsertLegacyDeliveryAsync(host, uncertain);
        Factory.Clock.UtcNow = Closed;

        await RunAsync(host);

        Assert.Empty(stub.CallList);
        var row = Assert.Single(await DeliveryRowsAsync());
        Assert.Equal((id, expectedStatus, "legacy-retired"), (row.Id, row.Status, row.LastOutcome));
        Assert.Equal(1, await EventsAsync(SourceType, "Completed")); // its event and payload are kept as they were
    }

    [Fact]
    public async Task A_source_the_per_booking_path_already_completed_is_never_gathered_while_one_still_pending_from_before_the_cutover_is()
    {
        var (host, stub, pending) = await DueAsync("cutover-1");
        using var _ = host;
        var completed = await HoldBookAsync(host, "cutover-2");
        await InsertSourceAsync(completed, Standard, "2026-07-26T14:00:00Z", status: "Completed"); // fanned out by PR11E before the cutover
        Factory.Clock.UtcNow = Closed;

        var result = await CollectAsync(host);
        await RunAsync(host);

        Assert.Equal((1, 1), (result.Digests, result.Gathered));
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "ReservationId" = '{completed}'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "NoShowReminderDigestMembers" WHERE "ReservationId" = '{pending}'"""));
        Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) AS "Value" FROM "EmailOutboxEvents" WHERE "EventType" = '{SourceType}' AND "LastOutcome" = 'fanned-out'""")); // the old one is untouched
        Assert.All(stub.CallList, call => Assert.Contains("Có 1 đơn", Text(call)));
    }

    // ---- the lock order, proved on the real interleaving -------------------------------------------------------------------------------

    /// <summary>Who is waiting for what, right now: every ungranted lock, with what the waiting backend is running (a fixed word, never SQL text or data).</summary>
    private Task<string> WaitingAsync() => ScalarAsync<string>(
        """
        SELECT coalesce(string_agg(w, ',' ORDER BY w), '') AS "Value" FROM (
            SELECT l.locktype || ':' || CASE WHEN a.query LIKE '%pg_advisory_xact_lock%' THEN 'collector-lock' WHEN a.query LIKE '%ON CONFLICT%' THEN 'producer-enqueue' ELSE 'other' END AS w
            FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid WHERE NOT l.granted) waiting
        """);

    [Fact]
    public async Task A_collector_held_after_its_source_update_a_producer_rescan_a_second_collector_and_a_dispatcher_all_finish_with_no_lock_cycle()
    {
        var probe = new Probe();
        var (collectorHost, stub, bookingId) = await DueAsync("lock-order", probe: probe);
        using var _1 = collectorHost;
        using var producerHost = Stack(stub);
        using var secondCollector = Stack(stub);
        using var dispatcherHost = Stack(stub);
        Factory.Clock.UtcNow = Closed;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.AfterCommandWhen = text => text.Contains("UPDATE \"EmailOutboxEvents\"", StringComparison.Ordinal);
        probe.AfterCommand = async () =>
        {
            reached.SetResult();
            await release.Task;
        };

        var collecting = CollectAsync(collectorHost);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The first collector now holds its Property's collector lock, an uncommitted digest, its members and the very source row it has just updated, and stands still here.
        var rescan = ScanAsync(producerHost); // booking transition lock, then INSERT … ON CONFLICT on that same source
        var second = CollectAsync(secondCollector); // wants the Property's collector lock
        var dispatching = RunAsync(dispatcherHost); // the digest is not committed yet: there is nothing for it to claim
        var waiting = string.Empty;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            while (waiting != "advisory:collector-lock,transactionid:producer-enqueue" && !timeout.IsCancellationRequested)
            {
                await Task.Delay(50);
                waiting = await WaitingAsync();
            }
        }

        // The producer waits for the collector's transaction (never the other way round), the second collector waits for the collector lock, the dispatcher waits for nothing, and nobody waits on a booking lock.
        Assert.Equal("advisory:collector-lock,transactionid:producer-enqueue", waiting);
        Assert.Equal(1, await AdvisoryAsync(BookingAdvisoryLockKeys.ForNoShowReminderDigest(PropertyId), granted: false)); // exactly one waits for the collector lock (the second collector)...
        Assert.Equal(0, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(bookingId), granted: false)); // ...and nobody waits on the booking's transition lock (the producer holds it)
        Assert.Equal(1, await AdvisoryAsync(BookingAdvisoryLockKeys.ForReservationTransition(bookingId), granted: true));
        Assert.False(collecting.IsCompleted);
        release.SetResult();
        var results = await Task.WhenAll(collecting, second).WaitAsync(TimeSpan.FromSeconds(60)); // a lock cycle would hang or be killed by PostgreSQL (40P01 would fault a task)
        var rescanned = await rescan.WaitAsync(TimeSpan.FromSeconds(60));
        await dispatching.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((1, 1), (results[0].Digests, results[1].Sealed));
        Assert.Equal((0, 1), (rescanned.Enqueued, rescanned.Duplicates)); // the source it tried to queue again was the one the collector had just closed
        Assert.Equal(1, await EventsAsync(DigestType));
        Assert.Equal(1, await CountAsync("NoShowReminderDigestMembers"));
        Assert.Equal(string.Empty, await WaitingAsync());
        await RunAsync(dispatcherHost);
        Assert.Equal(2, (await DeliveryRowsAsync()).Length);
        Assert.Equal(2, stub.CallList.Count);
    }
}
