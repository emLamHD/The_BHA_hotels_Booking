using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TheBha.Application.Bookings;
using TheBha.Domain.Bookings;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace TheBha.IntegrationTests;

[Collection(PostgreSqlCollection.Name)]
public sealed class BookingHoldConfirmationApiTests(PostgreSqlWebApplicationFactory factory, ITestOutputHelper output)
{
    private static readonly DateTimeOffset FixedUtc =
        DateTimeOffset.Parse("2026-07-22T18:30:00Z");
    private static readonly DateOnly LocalToday = new(2026, 7, 23);
    private static readonly Guid PropertyId =
        Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid DeluxeRoomTypeId =
        Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid FamilyRoomTypeId =
        Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid RatePlanId =
        Guid.Parse("60000000-0000-0000-0000-000000000001");
    private const string StrongPassword = "Strong!Password123";

    [Fact]
    public async Task Guest_confirms_with_original_token_and_receives_created_with_location()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Guest-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        var response = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.Contains($"/api/v1/reservations/", location, StringComparison.Ordinal);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ReservationStatus.Confirmed.ToString(), body.GetProperty("status").GetString());
        Assert.Equal(FixedUtc, body.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("cancelledAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("cancellationReason").ValueKind);
        var responseJson = body.GetRawText();
        foreach (var forbidden in new[]
                 {
                     "customerAccountId",
                     "guestAccessTokenHash",
                     "guestAccessToken",
                     "idempotencyKeyHash",
                     "requestFingerprint"
                 })
        {
            Assert.DoesNotContain(forbidden, responseJson, StringComparison.OrdinalIgnoreCase);
        }

        await using var context = factory.CreateDbContext();
        var reservation = await context.Reservations
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .SingleAsync();
        Assert.Equal(holdId, reservation.SourceHoldId);
        Assert.Null(reservation.CustomerAccountId);
        Assert.Equal(
            BookingHoldRequestSecurity.Sha256Hex(guestToken),
            reservation.GuestAccessTokenHash);
        var hold = await context.InventoryHolds.SingleAsync(item => item.Id == holdId);
        Assert.Equal(BookingHoldStatus.Confirmed, hold.Status);
    }

    [Fact]
    public async Task Sequential_replay_returns_same_reservation_without_new_token_or_reprice()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Replay-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        var first = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();

        await using (var pricing = factory.CreateDbContext())
        {
            var rate = await pricing.DailyRoomRates.SingleAsync(item =>
                item.RoomTypeId == DeluxeRoomTypeId &&
                item.RatePlanId == RatePlanId &&
                item.StayDate == LocalToday);
            rate.UpdateAmount(9_999_999m, FixedUtc.AddMinutes(1));
            await pricing.SaveChangesAsync();
        }

        var replay = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = await replay.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(
            firstBody.GetProperty("reservationId").GetGuid(),
            replayBody.GetProperty("reservationId").GetGuid());
        Assert.Equal(
            firstBody.GetProperty("confirmationNumber").GetString(),
            replayBody.GetProperty("confirmationNumber").GetString());
        Assert.Equal(
            firstBody.GetProperty("confirmedAtUtc").GetDateTimeOffset(),
            replayBody.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        Assert.Equal(
            firstBody.GetProperty("totalAmount").GetDecimal(),
            replayBody.GetProperty("totalAmount").GetDecimal());

        await using var context = factory.CreateDbContext();
        Assert.Equal(1, await context.Reservations.CountAsync());
        Assert.Equal(1, await context.ReservationUnitNights.CountAsync());
    }

    [Fact]
    public async Task Incoherent_persisted_contact_field_fails_replay_closed_without_mutation()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Incoherent-Contact-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var first = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        await using (var context = factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE "Reservations" SET "FullName" = 'Corrupted Name'
                 WHERE "SourceHoldId" = {holdId}
                 """);
        }

        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);

        await using var verify = factory.CreateDbContext();
        Assert.Equal(1, await verify.Reservations.CountAsync());
        var reservation = await verify.Reservations.SingleAsync();
        Assert.Equal("Corrupted Name", reservation.FullName);
    }

    [Fact]
    public async Task Incoherent_persisted_ownership_fails_replay_closed_without_mutation()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Incoherent-Owner-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var first = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var otherHash = BookingHoldRequestSecurity.Sha256Hex(
            new CryptographicGuestAccessTokenGenerator().Generate());

        await using (var context = factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE "Reservations" SET "GuestAccessTokenHash" = {otherHash}
                 WHERE "SourceHoldId" = {holdId}
                 """);
        }

        // The original guest token still authorizes against the (untouched) Hold,
        // so the request reaches the coherence gate rather than being rejected as
        // unauthorized/not-found.
        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);

        await using var verify = factory.CreateDbContext();
        Assert.Equal(1, await verify.Reservations.CountAsync());
        var reservation = await verify.Reservations.SingleAsync();
        Assert.Equal(otherHash, reservation.GuestAccessTokenHash);
    }

    [Fact]
    public async Task Incoherent_persisted_night_amount_fails_replay_closed_without_mutation()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Incoherent-Night-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var first = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var reservationId = (await first.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("reservationId").GetGuid();

        await using (var context = factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE "ReservationUnitNights"
                 SET "UnitAmount" = 999999, "ListUnitAmount" = 999999
                 WHERE "ReservationUnitId" IN (
                     SELECT "Id" FROM "ReservationUnits" WHERE "ReservationId" = {reservationId}
                 )
                 """);
        }

        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);

        await using var verify = factory.CreateDbContext();
        Assert.Equal(1, await verify.Reservations.CountAsync());
        Assert.All(
            await verify.ReservationUnits
                .Where(unit => unit.ReservationId == reservationId)
                .SelectMany(unit => unit.Nights)
                .ToListAsync(),
            night => Assert.Equal(999999m, night.UnitAmount));
    }

    [Fact]
    public async Task Authenticated_confirmation_persists_no_guest_hash()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var customerId = await CreateCustomerAsync(client, "confirm-owner@example.com");

        var created = await CreateHoldAsync(client, "Confirm-Auth-Key", DeluxeRoomTypeId);
        var holdId = created.GetProperty("holdId").GetGuid();

        var response = await ConfirmAsync(client, holdId, null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        await using var context = factory.CreateDbContext();
        var reservation = await context.Reservations.SingleAsync();
        Assert.Equal(customerId, reservation.CustomerAccountId);
        Assert.Null(reservation.GuestAccessTokenHash);
    }

    [Fact]
    public async Task Exact_expiry_boundary_and_after_expiry_conflict_without_creating_reservation()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Expiry-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);

        factory.Clock.UtcNow = FixedUtc.AddMinutes(16);
        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
        var hold = await context.InventoryHolds.SingleAsync();
        Assert.Equal(BookingHoldStatus.Active, hold.Status);
    }

    [Fact]
    public async Task Replay_after_the_original_expiry_time_still_succeeds_without_waiting_on_inventory()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-ReplayAfterExpiry-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        var first = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();

        factory.Clock.UtcNow = FixedUtc.AddMinutes(30);

        await using var blockerConnection = new NpgsqlConnection(factory.ConnectionString);
        await blockerConnection.OpenAsync();
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
        try
        {
            await AcquireAdvisoryLockAsync(
                blockerConnection,
                BookingAdvisoryLockKeys.ForInventory(PropertyId, DeluxeRoomTypeId, LocalToday),
                CancellationToken.None);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var replay = await ConfirmAsync(client, holdId, guestToken, timeout.Token);

            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayBody = await replay.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(
                firstBody.GetProperty("reservationId").GetGuid(),
                replayBody.GetProperty("reservationId").GetGuid());
            Assert.Equal(
                firstBody.GetProperty("confirmationNumber").GetString(),
                replayBody.GetProperty("confirmationNumber").GetString());
            Assert.Equal(
                firstBody.GetProperty("confirmedAtUtc").GetDateTimeOffset(),
                replayBody.GetProperty("confirmedAtUtc").GetDateTimeOffset());
        }
        finally
        {
            await blockerTransaction.RollbackAsync();
        }

        await using var context = factory.CreateDbContext();
        Assert.Equal(1, await context.Reservations.CountAsync());
    }

    [Fact]
    public async Task Cancelled_hold_conflicts_and_missing_hold_is_not_disclosed()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Cancelled-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        await using (var context = factory.CreateDbContext())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"InventoryHolds\" SET \"Status\" = 'Cancelled' WHERE \"Id\" = {holdId}");
        }

        AssertProblem(await ConfirmAsync(client, holdId, guestToken), HttpStatusCode.Conflict);
        AssertProblem(
            await ConfirmAsync(client, Guid.NewGuid(), guestToken),
            HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Wrong_foreign_and_missing_credentials_are_not_disclosing()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Wrong-Cred-Key", DeluxeRoomTypeId);
        var holdId = created.GetProperty("holdId").GetGuid();
        var otherToken = new CryptographicGuestAccessTokenGenerator().Generate();

        AssertProblem(
            await ConfirmAsync(client, holdId, otherToken),
            HttpStatusCode.NotFound);
        AssertProblem(
            await ConfirmAsync(client, holdId, null),
            HttpStatusCode.Unauthorized);
        AssertProblem(
            await ConfirmAsync(client, holdId, "not-a-valid-token"),
            HttpStatusCode.Unauthorized);

        var otherCustomerClient = factory.CreateClient();
        await CreateCustomerAsync(otherCustomerClient, "other-confirm@example.com");
        AssertProblem(
            await ConfirmAsync(otherCustomerClient, holdId, null),
            HttpStatusCode.NotFound);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
    }

    [Fact]
    public async Task Guest_token_cannot_confirm_an_authenticated_holds_reservation()
    {
        await SeedFixedAsync();
        using var ownerApplication = WithGenerousLoginRateLimit();
        using var ownerClient = ownerApplication.CreateClient();
        await CreateCustomerAsync(ownerClient, "confirm-owner-negative@example.com");
        var created = await CreateHoldAsync(ownerClient, "Confirm-AuthOwned-Key", DeluxeRoomTypeId);
        var holdId = created.GetProperty("holdId").GetGuid();
        var unrelatedGuestToken = new CryptographicGuestAccessTokenGenerator().Generate();

        using var anonymousClient = factory.CreateClient();
        AssertProblem(
            await ConfirmAsync(anonymousClient, holdId, unrelatedGuestToken),
            HttpStatusCode.NotFound);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
        var hold = await context.InventoryHolds.SingleAsync();
        Assert.Equal(BookingHoldStatus.Active, hold.Status);
    }

    [Fact]
    public async Task Guest_token_for_one_hold_cannot_confirm_another_with_identical_contact_details()
    {
        // ValidRequest() always uses the same fullName/email/phone, so two
        // independently created guest Holds are identical-contact by
        // construction here - the only thing distinguishing them is each
        // one's own opaque token.
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var createdA = await CreateHoldAsync(client, "Confirm-Identical-A-Key", DeluxeRoomTypeId);
        var holdIdA = createdA.GetProperty("holdId").GetGuid();
        var createdB = await CreateHoldAsync(client, "Confirm-Identical-B-Key", FamilyRoomTypeId);
        var tokenB = createdB.GetProperty("guestAccessToken").GetString()!;

        AssertProblem(
            await ConfirmAsync(client, holdIdA, tokenB),
            HttpStatusCode.NotFound);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
    }

    [Fact]
    public async Task Matching_contact_email_alone_does_not_grant_confirm_ownership_without_the_guest_token()
    {
        const string SharedEmail = "shared-confirm-contact@example.com";
        await SeedFixedAsync();
        using var guestClient = factory.CreateClient();
        var holdResponse = await PostHoldAsync(
            guestClient,
            "Confirm-SharedEmail-Guest-Key",
            ValidRequest(DeluxeRoomTypeId) with { Email = SharedEmail });
        Assert.Equal(HttpStatusCode.Created, holdResponse.StatusCode);
        var holdId = (await holdResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("holdId").GetGuid();

        using var authenticatedApplication = WithGenerousLoginRateLimit();
        using var authenticatedClient = authenticatedApplication.CreateClient();
        await CreateCustomerAsync(authenticatedClient, SharedEmail);

        AssertProblem(
            await ConfirmAsync(authenticatedClient, holdId, null),
            HttpStatusCode.NotFound);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
    }

    [Fact]
    public async Task Confirmation_requires_antiforgery_token()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Antiforgery-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/booking-holds/{holdId}/confirm");
        request.Headers.Add("X-Booking-Access-Token", guestToken);
        var response = await client.SendAsync(request);

        AssertProblem(response, HttpStatusCode.BadRequest);
        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
    }

    [Fact]
    public async Task Invalid_customer_cookie_is_not_silently_ignored()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Invalid-Cookie-Key", DeluxeRoomTypeId);
        var holdId = created.GetProperty("holdId").GetGuid();

        client.DefaultRequestHeaders.Add("Cookie", ".TheBha.Customer=tampered-value");
        AssertProblem(
            await ConfirmAsync(client, holdId, null),
            HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Successful_confirmation_leaves_availability_unchanged()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var before = await GetAvailableRoomsAsync(client, "DLX-KING");

        var created = await CreateHoldAsync(client, "Confirm-Availability-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var afterHold = await GetAvailableRoomsAsync(client, "DLX-KING");
        Assert.Equal(before - 1, afterHold);

        var response = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var afterConfirm = await GetAvailableRoomsAsync(client, "DLX-KING");

        Assert.Equal(afterHold, afterConfirm);
    }

    [Fact]
    public async Task First_confirmation_uses_hold_snapshot_despite_stop_sell_limit_and_catalog_changes()
    {
        // The active Hold is already committed demand and an immutable
        // commercial snapshot; none of these post-Hold server/catalog changes
        // may affect a still-pending first confirmation.
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-CatalogChange-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var originalTotal = created.GetProperty("totalAmount").GetDecimal();
        var originalNights = created.GetProperty("nights").EnumerateArray()
            .Select(night => night.GetProperty("unitAmount").GetDecimal())
            .ToArray();

        await using (var context = factory.CreateDbContext())
        {
            var existingControls = await context.DailyInventoryControls
                .Where(control =>
                    control.PropertyId == PropertyId &&
                    control.RoomTypeId == DeluxeRoomTypeId &&
                    control.StayDate == LocalToday)
                .ToListAsync();
            context.DailyInventoryControls.RemoveRange(existingControls);
            context.DailyInventoryControls.Add(new DailyInventoryControl(
                Guid.NewGuid(),
                PropertyId,
                DeluxeRoomTypeId,
                LocalToday,
                0,
                true,
                FixedUtc.AddMinutes(1)));

            (await context.RoomTypes.SingleAsync(roomType => roomType.Id == DeluxeRoomTypeId))
                .Deactivate(FixedUtc.AddMinutes(1));
            (await context.RatePlans.SingleAsync(ratePlan => ratePlan.Id == RatePlanId))
                .Deactivate(FixedUtc.AddMinutes(1));
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE "PhysicalRooms" SET "OperationalStatus" = 'Inactive'
                 WHERE "PropertyId" = {PropertyId} AND "RoomTypeId" = {DeluxeRoomTypeId}
                 """);

            await context.SaveChangesAsync();
        }

        var response = await ConfirmAsync(client, holdId, guestToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(originalTotal, body.GetProperty("totalAmount").GetDecimal());
        var confirmedNightAmounts = body.GetProperty("nights").EnumerateArray()
            .Select(night => night.GetProperty("unitAmount").GetDecimal())
            .ToArray();
        Assert.Equal(originalNights, confirmedNightAmounts);

        await using var verify = factory.CreateDbContext();
        var reservation = await verify.Reservations
            .Include(item => item.Units)
            .ThenInclude(unit => unit.Nights)
            .SingleAsync();
        Assert.Equal(originalTotal, reservation.TotalAmount);
        Assert.All(
            reservation.Units.SelectMany(unit => unit.Nights),
            night => Assert.Contains(night.UnitAmount, originalNights));
    }

    [Fact]
    public async Task Concurrent_same_hold_confirmation_persists_exactly_one_reservation()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var created = await CreateHoldAsync(client, "Confirm-Concurrent-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        using var firstClient = factory.CreateClient();
        using var secondClient = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var responses = await Task.WhenAll(
            ConfirmAsync(firstClient, holdId, guestToken, timeout.Token),
            ConfirmAsync(secondClient, holdId, guestToken, timeout.Token));

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.Created],
            responses.Select(response => response.StatusCode).Order().ToArray());
        var bodies = await Task.WhenAll(
            responses.Select(response =>
                response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token)));
        Assert.Equal(
            bodies[0].GetProperty("reservationId").GetGuid(),
            bodies[1].GetProperty("reservationId").GetGuid());

        await using var context = factory.CreateDbContext();
        Assert.Equal(1, await context.Reservations.CountAsync());
        Assert.Equal(1, await context.ReservationUnitNights.CountAsync());
    }

    [Fact]
    public async Task Concurrent_overlapping_multi_night_confirmations_complete_without_deadlock()
    {
        // DLX-KING has two active physical rooms at baseline (day+1 alone
        // carries a seeded sellable-limit of 1, so these ranges deliberately
        // avoid it), so two 1-room, 3-night Holds with a two-night overlap
        // can both be created; each confirmation then acquires the exact
        // BE-003.3 inventory-lock identity for every one of its nights, in
        // ascending stay-date order, so the two overlapping lock sets can
        // only ever contend, never form a lock cycle.
        await SeedFixedAsync();
        using var setupClient = factory.CreateClient();
        Assert.Equal(2, await GetAvailableRoomsAsync(setupClient, "DLX-KING"));

        var earlyRequest = ValidRequest(DeluxeRoomTypeId) with
        {
            CheckIn = LocalToday.AddDays(2),
            CheckOut = LocalToday.AddDays(5)
        };
        var lateRequest = ValidRequest(DeluxeRoomTypeId) with
        {
            CheckIn = LocalToday.AddDays(3),
            CheckOut = LocalToday.AddDays(6)
        };
        var earlyCreated = await PostHoldAsync(setupClient, "MultiNight-Early-Key", earlyRequest);
        Assert.Equal(HttpStatusCode.Created, earlyCreated.StatusCode);
        var lateCreated = await PostHoldAsync(setupClient, "MultiNight-Late-Key", lateRequest);
        Assert.Equal(HttpStatusCode.Created, lateCreated.StatusCode);
        var earlyBody = await earlyCreated.Content.ReadFromJsonAsync<JsonElement>();
        var lateBody = await lateCreated.Content.ReadFromJsonAsync<JsonElement>();
        var earlyHoldId = earlyBody.GetProperty("holdId").GetGuid();
        var lateHoldId = lateBody.GetProperty("holdId").GetGuid();
        var earlyToken = earlyBody.GetProperty("guestAccessToken").GetString()!;
        var lateToken = lateBody.GetProperty("guestAccessToken").GetString()!;

        using var earlyClient = factory.CreateClient();
        using var lateClient = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var responses = await Task.WhenAll(
            ConfirmAsync(earlyClient, earlyHoldId, earlyToken, timeout.Token),
            ConfirmAsync(lateClient, lateHoldId, lateToken, timeout.Token));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));

        await using var context = factory.CreateDbContext();
        Assert.Equal(2, await context.Reservations.CountAsync());
        Assert.Equal(
            1,
            await context.Reservations.CountAsync(reservation => reservation.SourceHoldId == earlyHoldId));
        Assert.Equal(
            1,
            await context.Reservations.CountAsync(reservation => reservation.SourceHoldId == lateHoldId));
        Assert.Equal(3, await context.ReservationUnitNights.CountAsync(
            night => context.ReservationUnits
                .Where(unit => context.Reservations
                    .Where(reservation => reservation.SourceHoldId == earlyHoldId)
                    .Select(reservation => reservation.Id)
                    .Contains(unit.ReservationId))
                .Select(unit => unit.Id)
                .Contains(night.ReservationUnitId)));
    }

    [Fact]
    public async Task Confirmation_versus_new_hold_creation_cannot_overbook_last_room()
    {
        await SeedFixedAsync();
        using var setupClient = factory.CreateClient();
        var created = await CreateHoldAsync(setupClient, "Confirm-LastRoom-Key", FamilyRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        Assert.Equal(0, await GetAvailableRoomsAsync(setupClient, "FAMILY"));

        using var confirmClient = factory.CreateClient();
        using var newHoldClient = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var confirmTask = ConfirmAsync(confirmClient, holdId, guestToken, timeout.Token);
        var newHoldTask = PostHoldAsync(
            newHoldClient,
            "Confirm-LastRoom-Competing-Key",
            ValidRequest(FamilyRoomTypeId),
            timeout.Token);
        await Task.WhenAll(confirmTask, newHoldTask);

        var confirmResponse = await confirmTask;
        var newHoldResponse = await newHoldTask;
        Assert.Equal(HttpStatusCode.Created, confirmResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, newHoldResponse.StatusCode);

        Assert.Equal(0, await GetAvailableRoomsAsync(setupClient, "FAMILY"));
        await using var context = factory.CreateDbContext();
        Assert.Equal(1, await context.Reservations.CountAsync());
        Assert.Equal(1, await context.InventoryHolds.CountAsync());
        Assert.Equal(
            0,
            await context.InventoryHolds.CountAsync(hold => hold.Status == BookingHoldStatus.Active));
    }

    [Fact]
    public async Task Expiry_is_rechecked_after_waiting_for_the_inventory_lock()
    {
        await SeedFixedAsync();
        using var setupClient = factory.CreateClient();
        var created = await CreateHoldAsync(setupClient, "Confirm-ExpiryWait-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();

        var inventoryLock = BookingAdvisoryLockKeys.ForInventory(
            PropertyId,
            DeluxeRoomTypeId,
            LocalToday);
        await using var blockerConnection = new NpgsqlConnection(factory.ConnectionString);
        await blockerConnection.OpenAsync();
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
        await AcquireAdvisoryLockAsync(blockerConnection, inventoryLock, CancellationToken.None);

        using var client = factory.CreateClient();
        var confirmTask = ConfirmAsync(client, holdId, guestToken);
        await WaitUntilLockIsHeldAsync(
            BookingAdvisoryLockKeys.ForHoldTransition(holdId),
            TimeSpan.FromSeconds(10));

        factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
        await blockerTransaction.RollbackAsync();

        var response = await confirmTask;
        AssertProblem(response, HttpStatusCode.Conflict);
        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
    }

    [Fact]
    public async Task Cancelling_the_request_releases_its_own_hold_transition_lock()
    {
        // The blocker holds only the INVENTORY lock, never the Hold-transition
        // lock, so observing the transition lock as held proves the confirmation
        // request itself acquired it and is now the one waiting on inventory -
        // not merely observing the blocker's own lock.
        await SeedFixedAsync();
        using var setupClient = factory.CreateClient();
        var created = await CreateHoldAsync(setupClient, "Confirm-Cancel-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var transitionLock = BookingAdvisoryLockKeys.ForHoldTransition(holdId);
        var inventoryLock = BookingAdvisoryLockKeys.ForInventory(
            PropertyId,
            DeluxeRoomTypeId,
            LocalToday);

        await using var blockerConnection = new NpgsqlConnection(factory.ConnectionString);
        await blockerConnection.OpenAsync();
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
        try
        {
            await AcquireAdvisoryLockAsync(blockerConnection, inventoryLock, CancellationToken.None);

            using var client = factory.CreateClient();
            var csrf = await GetCsrfAsync(client, CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/v1/booking-holds/{holdId}/confirm");
            request.Headers.Add("X-Booking-Access-Token", guestToken);
            request.Headers.Add(csrf.HeaderName, csrf.Token);
            var operation = client.SendAsync(request, cancellation.Token);

            // Cancel only once the request's backend is parked behind the
            // blocker's inventory lock. A cancel that reaches a backend before
            // the statement does can be ignored by PostgreSQL; Npgsql may then
            // give up only on the client side after its 2 s cancellation
            // timeout, leaving that backend holding its transition lock until
            // the blocker lets go. This was shown with an artificially delayed
            // data path; it is not established as the cause of any CI failure.
            var requestPid = await WaitUntilBackendIsBlockedByAsync(
                blockerConnection.ProcessID,
                TimeSpan.FromSeconds(10));
            // That very backend holds its own transition lock (the blocker never
            // touches that key) and waits on the inventory lock the blocker holds.
            await AssertAdvisoryLockAsync(requestPid, transitionLock, granted: true);
            await AssertAdvisoryLockAsync(requestPid, inventoryLock, granted: false);
            await AssertAdvisoryLockAsync(blockerConnection.ProcessID, inventoryLock, granted: true);
            Assert.False(await CanAcquireAdvisoryLockAsync(inventoryLock));

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await operation);

            // Prove the request's own transition lock is released by
            // cancellation alone, while the blocker's inventory lock is still
            // held - this cannot be explained by the blocker's lock, since the
            // blocker never acquired the transition lock in the first place.
            // Awaited inside this try: on a timeout the snapshot is written while the blocker's transaction is
            // still open (its rollback is the finally below), and the original timeout is rethrown unchanged.
            await WaitWithLockSnapshotAsync(
                () => WaitUntilLockIsAvailableAsync(transitionLock, TimeSpan.FromSeconds(10)),
                requestPid,
                blockerConnection.ProcessID,
                transitionLock,
                inventoryLock,
                text => output.WriteLine(text));

            Assert.False(await CanAcquireAdvisoryLockAsync(inventoryLock));

            await using var context = factory.CreateDbContext();
            Assert.Empty(await context.Reservations.ToListAsync());
            Assert.Empty(await context.ReservationUnitNights.ToListAsync());
            var hold = await context.InventoryHolds.SingleAsync();
            Assert.Equal(BookingHoldStatus.Active, hold.Status);
        }
        finally
        {
            await blockerTransaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task The_lock_snapshot_tells_a_waiting_backend_from_a_holding_one_and_an_absent_backend_from_an_absent_lock_without_printing_a_key_or_a_statement()
    {
        // Two backends and two locks owned by this test (random keys): the stand-in for the request holds the
        // transition-class lock and parks behind the stand-in for the blocker, which holds the inventory-class lock.
        var transitionLock = BookingAdvisoryLockKeys.ForHoldTransition(Guid.NewGuid());
        var inventoryLock = BookingAdvisoryLockKeys.ForInventory(Guid.NewGuid(), Guid.NewGuid(), LocalToday);
        var unpooled = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Pooling = false }.ConnectionString;
        await using var blocker = new NpgsqlConnection(unpooled);
        await blocker.OpenAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await AcquireAdvisoryLockAsync(blocker, inventoryLock, CancellationToken.None);
        var request = new NpgsqlConnection(unpooled);
        await request.OpenAsync();
        var requestPid = request.ProcessID;
        await request.BeginTransactionAsync();
        await AcquireAdvisoryLockAsync(request, transitionLock, CancellationToken.None);
        using var abandon = new CancellationTokenSource();
        var parked = AcquireAdvisoryLockAsync(request, inventoryLock, abandon.Token);
        string whileWaiting;
        try
        {
            Assert.Equal(requestPid, await WaitUntilBackendIsBlockedByAsync(blocker.ProcessID, TimeSpan.FromSeconds(10)));
            whileWaiting = await ObservedLockStateAsync(requestPid, blocker.ProcessID, transitionLock, inventoryLock);
        }
        finally
        {
            abandon.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parked);
        await request.DisposeAsync();
        var requestGone = $"request backend {requestPid}: absent from pg_stat_activity";
        var afterRequestGone = "";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!afterRequestGone.Contains(requestGone) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50);
            afterRequestGone = await ObservedLockStateAsync(requestPid, blocker.ProcessID, transitionLock, inventoryLock);
        }

        await blockerTransaction.RollbackAsync();
        var afterBlockerReleased = await ObservedLockStateAsync(requestPid, blocker.ProcessID, transitionLock, inventoryLock);

        // Waiting versus holding: the request waits on the inventory lock and holds the transition one; the blocker the reverse.
        Assert.Contains($"request backend {requestPid}: state=active wait=Lock/advisory inTransaction=True blockedBy=blocker", whileWaiting);
        Assert.Contains($"blocker backend {blocker.ProcessID}: state=idle in transaction", whileWaiting);
        Assert.Contains("inTransaction=True blockedBy=none", whileWaiting.Split(Environment.NewLine)[2]);
        Assert.Contains("HoldTransition: request=granted blocker=absent", whileWaiting);
        Assert.Contains("Inventory: request=waiting blocker=granted", whileWaiting);
        Assert.Contains("other advisory locks of the two backends: 0", whileWaiting);
        // Absent backend: its locks are "no backend", not "absent"; the blocker's lock is still there.
        Assert.Contains(requestGone, afterRequestGone);
        Assert.Contains("HoldTransition: request=n/a(no backend) blocker=absent", afterRequestGone);
        Assert.Contains("Inventory: request=n/a(no backend) blocker=granted", afterRequestGone);
        // Absent lock on a present backend: the blocker is still connected, outside any transaction, with nothing locked.
        Assert.Contains($"blocker backend {blocker.ProcessID}: state=idle ", afterBlockerReleased);
        Assert.Contains("inTransaction=False blockedBy=none", afterBlockerReleased);
        Assert.Contains("Inventory: request=n/a(no backend) blocker=absent", afterBlockerReleased);
        foreach (var text in new[] { whileWaiting, afterRequestGone, afterBlockerReleased })
        {
            Assert.StartsWith("Lock snapshot at ", text);
            foreach (var forbidden in new[]
            {
                transitionLock.ToString(), inventoryLock.ToString(), factory.ConnectionString, "SELECT", "pg_advisory", "pg_locks", "ANY(", "Password", "Username", "Host="
            })
            {
                Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
            }
        }
    }

    private const int NoSuchBackend = 2_000_000_001; // above any Linux pid, so no backend of the server can be it

    private static async Task ThrowTheOriginalAsync(Exception original)
    {
        await Task.Yield();
        throw original;
    }

    [Theory]
    [InlineData("snapshot-taken")]
    [InlineData("snapshot-cannot-connect")]
    [InlineData("writer-throws")]
    public async Task A_timeout_is_rethrown_unchanged_with_its_snapshot_written_to_the_output_even_when_the_snapshot_or_the_writer_fails(string scenario)
    {
        var original = new TimeoutException("The confirmation operation did not release the expected advisory lock.");
        var written = new List<string>();
        var unreachable = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Port = 1 };
        var connection = scenario == "snapshot-cannot-connect" ? unreachable.ConnectionString : null;
        Action<string> write = scenario == "writer-throws"
            ? _ => throw new InvalidOperationException("SECRET-WRITER-DOWN")
            : written.Add;
        var started = DateTimeOffset.UtcNow;

        var thrown = await Assert.ThrowsAsync<TimeoutException>(
            () => WaitWithLockSnapshotAsync(() => ThrowTheOriginalAsync(original), NoSuchBackend, NoSuchBackend + 1, 33L, 44L, write, connection));

        Assert.True(DateTimeOffset.UtcNow - started < LockSnapshotBudget + TimeSpan.FromSeconds(3));
        Assert.Same(original, thrown); // not a new exception: no wrapper, no inner exception, no second throw site of its own
        Assert.Null(thrown.InnerException);
        Assert.Equal("The confirmation operation did not release the expected advisory lock.", thrown.Message);
        Assert.Contains(nameof(ThrowTheOriginalAsync), thrown.StackTrace); // the frame where it was first thrown survives the rethrow
        Assert.DoesNotContain("SECRET", thrown.ToString());
        switch (scenario)
        {
            case "snapshot-taken":
                var text = Assert.Single(written); // written on its own, not carried by the exception
                Assert.StartsWith("Lock snapshot at ", text);
                Assert.Contains($"request backend {NoSuchBackend}: absent from pg_stat_activity", text);
                break;
            case "snapshot-cannot-connect":
                text = Assert.Single(written);
                Assert.Contains("snapshot unavailable (", text);
                foreach (var forbidden in new[] { unreachable.ConnectionString, unreachable.Host!, "Failed to connect", "refused", "Password" })
                {
                    Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
                }

                break;
            default:
                Assert.Empty(written); // the writer threw: nothing was recorded, and still the original timeout came out
                break;
        }
    }

    [Fact]
    public async Task A_wait_that_succeeds_or_fails_for_another_reason_takes_no_snapshot_and_passes_through_untouched()
    {
        var written = new List<string>();
        var unreachable = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Port = 1 }.ConnectionString;

        await WaitWithLockSnapshotAsync(() => Task.CompletedTask, NoSuchBackend, NoSuchBackend + 1, 33L, 44L, written.Add, unreachable);
        var other = new InvalidOperationException("another reason");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WaitWithLockSnapshotAsync(() => ThrowTheOriginalAsync(other), NoSuchBackend, NoSuchBackend + 1, 33L, 44L, written.Add, unreachable));

        Assert.Same(other, thrown);
        Assert.Empty(written);
    }

    [Fact]
    public async Task Forced_failure_before_commit_releases_both_lock_classes_and_leaves_no_partial_state()
    {
        await SeedFixedAsync();
        using var setupClient = factory.CreateClient();
        var created = await CreateHoldAsync(setupClient, "Confirm-ForcedFailure-Key", DeluxeRoomTypeId);
        var guestToken = created.GetProperty("guestAccessToken").GetString()!;
        var holdId = created.GetProperty("holdId").GetGuid();
        var transitionLock = BookingAdvisoryLockKeys.ForHoldTransition(holdId);
        var inventoryLock = BookingAdvisoryLockKeys.ForInventory(
            PropertyId,
            DeluxeRoomTypeId,
            LocalToday);

        using var interceptingApplication = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<TheBhaDbContext>>();
                services.RemoveAll<TheBhaDbContext>();
                services.AddDbContext<TheBhaDbContext>(options =>
                    options.UseNpgsql(
                            factory.ConnectionString,
                            npgsql => npgsql.MigrationsAssembly("TheBha.Infrastructure"))
                        .AddInterceptors(new ThrowBeforeReservationInsertInterceptor()));
            }));
        using var client = interceptingApplication.CreateClient();

        var response = await ConfirmAsync(client, holdId, guestToken);
        Assert.False(response.IsSuccessStatusCode);
        Assert.True((int)response.StatusCode >= 500);

        await using var context = factory.CreateDbContext();
        Assert.Empty(await context.Reservations.ToListAsync());
        Assert.Empty(await context.ReservationUnitNights.ToListAsync());
        var hold = await context.InventoryHolds.SingleAsync();
        Assert.Equal(BookingHoldStatus.Active, hold.Status);

        Assert.True(await CanAcquireAdvisoryLockAsync(transitionLock));
        Assert.True(await CanAcquireAdvisoryLockAsync(inventoryLock));
    }

    [Fact]
    public async Task OpenApi_documents_confirmation_endpoint_and_guest_header()
    {
        await SeedFixedAsync();
        using var client = factory.CreateClient();
        var swagger = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var operation = swagger.GetProperty("paths")
            .GetProperty("/api/v1/booking-holds/{holdId}/confirm")
            .GetProperty("post");
        var headerNames = operation.GetProperty("parameters")
            .EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .ToArray();
        Assert.Contains("X-Booking-Access-Token", headerNames);
        Assert.Contains("X-CSRF-TOKEN", headerNames);
        foreach (var status in new[] { "200", "201", "401", "404", "409" })
        {
            Assert.True(operation.GetProperty("responses").TryGetProperty(status, out _));
        }

        var securitySchemeIds = operation.GetProperty("security")
            .EnumerateArray()
            .SelectMany(requirement => requirement.EnumerateObject())
            .Select(scheme => scheme.Name)
            .ToArray();
        Assert.DoesNotContain("bearer", securitySchemeIds, StringComparer.OrdinalIgnoreCase);
        Assert.All(
            securitySchemeIds,
            id => Assert.Equal("CustomerCookie", id, StringComparer.Ordinal));
    }

    private async Task<JsonElement> CreateHoldAsync(
        HttpClient client,
        string idempotencyKey,
        Guid roomTypeId)
    {
        var response = await PostHoldAsync(client, idempotencyKey, ValidRequest(roomTypeId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<HttpResponseMessage> ConfirmAsync(
        HttpClient client,
        Guid holdId,
        string? guestAccessToken,
        CancellationToken cancellationToken = default)
    {
        var csrf = await GetCsrfAsync(client, cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/booking-holds/{holdId}/confirm");
        if (guestAccessToken is not null)
        {
            request.Headers.Add("X-Booking-Access-Token", guestAccessToken);
        }

        request.Headers.Add(csrf.HeaderName, csrf.Token);
        return await client.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// The whole PostgreSQL integration collection shares one factory and
    /// therefore one login rate-limiter counter across every test class. Tests
    /// that only incidentally need a login (not testing rate-limiting itself)
    /// use an isolated host with a generously raised limit, mirroring the
    /// existing WithWebHostBuilder + UseSetting override pattern
    /// CustomerAuthenticationTests already uses to test the opposite
    /// direction (a deliberately low limit).
    /// </summary>
    private WebApplicationFactory<Program> WithGenerousLoginRateLimit() =>
        factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Authentication:RateLimiting:LoginPermitLimit", "1000"));

    private async Task<int> GetAvailableRoomsAsync(HttpClient client, string code)
    {
        var payload = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/properties/{PropertyId}/availability" +
            $"?checkIn={LocalToday:yyyy-MM-dd}&checkOut={LocalToday.AddDays(1):yyyy-MM-dd}" +
            "&adults=1&children=0&rooms=1");
        var offer = payload.EnumerateArray()
            .SingleOrDefault(item => item.GetProperty("roomTypeCode").GetString() == code);
        return offer.ValueKind == JsonValueKind.Undefined
            ? 0
            : offer.GetProperty("availableRooms").GetInt32();
    }

    private static ApiRequest ValidRequest(Guid roomTypeId) =>
        new(
            PropertyId,
            roomTypeId,
            RatePlanId,
            LocalToday,
            LocalToday.AddDays(1),
            1,
            0,
            1,
            "Guest Name",
            "guest@example.com",
            "+84 123 4567");

    private static async Task<HttpResponseMessage> PostHoldAsync(
        HttpClient client,
        string idempotencyKey,
        object payload,
        CancellationToken cancellationToken = default)
    {
        var csrf = await GetCsrfAsync(client, cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/booking-holds")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Headers.Add(csrf.HeaderName, csrf.Token);
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<CsrfResponse> GetCsrfAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        var response = await client.GetAsync("/api/v1/auth/csrf", cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CsrfResponse>(
            cancellationToken: cancellationToken))!;
    }

    private async Task<bool> CanAcquireAdvisoryLockAsync(long lockKey)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_xact_lock(@lockKey)";
        command.Parameters.AddWithValue("lockKey", lockKey);
        var acquired = (bool)(await command.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();
        return acquired;
    }

    private static async Task AcquireAdvisoryLockAsync(
        NpgsqlConnection connection,
        long lockKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_advisory_xact_lock(@lockKey)";
        command.Parameters.AddWithValue("lockKey", lockKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task WaitUntilLockIsHeldAsync(long lockKey, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!await CanAcquireAdvisoryLockAsync(lockKey))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            "The confirmation operation did not acquire the expected advisory lock.");
    }

    private async Task<int> WaitUntilBackendIsBlockedByAsync(int blockerProcessId, TimeSpan timeout)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT pid FROM pg_stat_activity " +
            "WHERE datname = current_database() AND wait_event_type = 'Lock' " +
            "AND wait_event = 'advisory' AND @blocker = ANY(pg_blocking_pids(pid))";
        command.Parameters.AddWithValue("blocker", blockerProcessId);
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var waiting = new List<int>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    waiting.Add(reader.GetInt32(0));
                }
            }

            if (waiting.Count > 0)
            {
                return Assert.Single(waiting);
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            "The confirmation operation never waited on the blocker's advisory lock.");
    }

    private async Task AssertAdvisoryLockAsync(int processId, long lockKey, bool granted)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // An advisory lock key is stored split in two: classid is its high and
        // objid its low 32 bits.
        command.CommandText =
            "SELECT granted FROM pg_locks " +
            "WHERE locktype = 'advisory' AND pid = @pid AND classid = @classId AND objid = @objectId";
        command.Parameters.AddWithValue("pid", processId);
        command.Parameters.Add(new NpgsqlParameter("classId", NpgsqlTypes.NpgsqlDbType.Oid)
        {
            Value = (uint)((ulong)lockKey >> 32)
        });
        command.Parameters.Add(new NpgsqlParameter("objectId", NpgsqlTypes.NpgsqlDbType.Oid)
        {
            Value = (uint)((ulong)lockKey & uint.MaxValue)
        });
        var actual = await command.ExecuteScalarAsync();
        Assert.NotNull(actual);
        Assert.Equal(granted, (bool)actual);
    }

    private async Task WaitUntilLockIsAvailableAsync(long lockKey, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await CanAcquireAdvisoryLockAsync(lockKey))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            "The confirmation operation did not release the expected advisory lock.");
    }

    private static readonly TimeSpan LockSnapshotBudget = TimeSpan.FromSeconds(5);

    private static (uint ClassId, uint ObjectId) SplitLockKey(long lockKey) =>
        ((uint)((ulong)lockKey >> 32), (uint)((ulong)lockKey & uint.MaxValue));

    /// <summary>
    /// A read-only picture of two known backends and two known advisory locks, taken on a connection of its own within
    /// <see cref="LockSnapshotBudget"/>. It tells apart a backend that is absent, a lock that is absent from a backend that is
    /// present, and a snapshot that could not be taken. It prints no key, statement, connection string, token or message,
    /// and it never throws.
    /// </summary>
    private async Task<string> ObservedLockStateAsync(
        int requestPid,
        int blockerPid,
        long transitionLock,
        long inventoryLock,
        string? connectionString = null)
    {
        var header = $"Lock snapshot at {DateTime.UtcNow:O} (read-only, own connection, {LockSnapshotBudget.TotalSeconds:0} s budget):";
        try
        {
            using var budget = new CancellationTokenSource(LockSnapshotBudget);
            var builder = new NpgsqlConnectionStringBuilder(connectionString ?? factory.ConnectionString)
            {
                Pooling = false,
                Timeout = 3,
                CommandTimeout = 3,
                ApplicationName = "o4-lock-snapshot"
            };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(budget.Token);
            var pids = new[] { requestPid, blockerPid };

            var backends = new Dictionary<int, (string State, string Wait, bool InTransaction, int[] BlockedBy)>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT pid, coalesce(state, 'none'), coalesce(wait_event_type, 'none') || '/' || coalesce(wait_event, 'none'), " +
                    "xact_start IS NOT NULL, pg_blocking_pids(pid) FROM pg_stat_activity WHERE pid = ANY(@pids)";
                command.Parameters.AddWithValue("pids", pids);
                await using var reader = await command.ExecuteReaderAsync(budget.Token);
                while (await reader.ReadAsync(budget.Token))
                {
                    backends[reader.GetInt32(0)] =
                        (reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetFieldValue<int[]>(4));
                }
            }

            var labels = new Dictionary<(uint, uint), string>
            {
                [SplitLockKey(transitionLock)] = "HoldTransition",
                [SplitLockKey(inventoryLock)] = "Inventory"
            };
            var locks = new Dictionary<(int, string), string>();
            var others = 0;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT pid, classid, objid, granted FROM pg_locks WHERE locktype = 'advisory' AND pid = ANY(@pids)";
                command.Parameters.AddWithValue("pids", pids);
                await using var reader = await command.ExecuteReaderAsync(budget.Token);
                while (await reader.ReadAsync(budget.Token))
                {
                    if (labels.TryGetValue((reader.GetFieldValue<uint>(1), reader.GetFieldValue<uint>(2)), out var label))
                    {
                        locks[(reader.GetInt32(0), label)] = reader.GetBoolean(3) ? "granted" : "waiting";
                    }
                    else
                    {
                        others++;
                    }
                }
            }

            string Backend(string who, int pid) => backends.TryGetValue(pid, out var found)
                ? $"  {who} backend {pid}: state={found.State} wait={found.Wait} inTransaction={found.InTransaction} blockedBy=" +
                  (found.BlockedBy.Length == 0
                      ? "none"
                      : string.Join('+', found.BlockedBy.Select(other => other == requestPid ? "request" : other == blockerPid ? "blocker" : "other")))
                : $"  {who} backend {pid}: absent from pg_stat_activity";
            string Lock(int pid, string label) =>
                locks.TryGetValue((pid, label), out var state) ? state : backends.ContainsKey(pid) ? "absent" : "n/a(no backend)";

            return string.Join(
                Environment.NewLine,
                header,
                Backend("request", requestPid),
                Backend("blocker", blockerPid),
                $"  HoldTransition: request={Lock(requestPid, "HoldTransition")} blocker={Lock(blockerPid, "HoldTransition")}",
                $"  Inventory: request={Lock(requestPid, "Inventory")} blocker={Lock(blockerPid, "Inventory")}",
                $"  other advisory locks of the two backends: {others}");
        }
        catch (Exception exception)
        {
            // Only the type name: the message of a failed connection can carry a host, a port or a user.
            return header + Environment.NewLine + $"  snapshot unavailable ({exception.GetType().Name})";
        }
    }

    /// <summary>
    /// Runs <paramref name="wait"/>. If it times out, writes the lock snapshot through <paramref name="write"/> and rethrows the
    /// very same timeout (<c>throw;</c>, so message and stack are the original's). Anything else, and a wait that succeeds,
    /// passes through with no snapshot taken.
    /// </summary>
    private async Task WaitWithLockSnapshotAsync(
        Func<Task> wait,
        int requestPid,
        int blockerPid,
        long transitionLock,
        long inventoryLock,
        Action<string> write,
        string? connectionString = null)
    {
        try
        {
            await wait();
        }
        catch (TimeoutException)
        {
            string text;
            try
            {
                text = await ObservedLockStateAsync(requestPid, blockerPid, transitionLock, inventoryLock, connectionString);
            }
            catch (Exception exception)
            {
                text = $"Lock snapshot unavailable ({exception.GetType().Name})";
            }

            try
            {
                write(text);
            }
            catch (Exception)
            {
                // A writer that fails (for instance a finished test's output) must not hide the timeout.
            }

            throw;
        }
    }

    private async Task SeedFixedAsync()
    {
        factory.Clock.UtcNow = FixedUtc;
        await factory.ResetDatabaseAsync();
        await using var context = factory.CreateDbContext();
        await new DevelopmentDataSeeder(context, new FixedTimeProvider(FixedUtc))
            .SeedAsync(CancellationToken.None);
    }

    private async Task<Guid> CreateCustomerAsync(HttpClient client, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var userManager = scope.ServiceProvider
            .GetRequiredService<UserManager<CustomerAccount>>();
        var account = new CustomerAccount
        {
            Id = Guid.NewGuid(),
            Email = email,
            UserName = email
        };
        var result = await userManager.CreateAsync(account, StrongPassword);
        Assert.True(result.Succeeded);
        var login = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return account.Id;
    }

    private static void AssertProblem(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(
            "application/problem+json",
            response.Content.Headers.ContentType?.MediaType);
    }

    private sealed record CsrfResponse(string Token, string HeaderName);

    private sealed record ApiRequest(
        Guid PropertyId,
        Guid RoomTypeId,
        Guid RatePlanId,
        DateOnly CheckIn,
        DateOnly CheckOut,
        int Adults,
        int Children,
        int Rooms,
        string FullName,
        string Email,
        string Phone);

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
    }

    /// <summary>
    /// Test-host-only EF Core interceptor that forces a failure exactly at the
    /// Reservation insert, i.e. strictly after both the Hold-transition and
    /// inventory advisory locks have already been acquired but strictly before
    /// commit - proving rollback releases both lock classes and leaves no
    /// partial state. Registered only for one dedicated WebApplicationFactory
    /// host; production DI registration is never touched.
    /// </summary>
    private sealed class ThrowBeforeReservationInsertInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            ThrowIfTargetCommand(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfTargetCommand(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            ThrowIfTargetCommand(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfTargetCommand(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static void ThrowIfTargetCommand(DbCommand command)
        {
            if (command.CommandText.Contains(
                    "INSERT INTO \"Reservations\"",
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Forced test failure immediately before the Reservation insert.");
            }
        }
    }
}
