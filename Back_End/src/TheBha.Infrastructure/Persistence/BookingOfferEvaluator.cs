using Microsoft.EntityFrameworkCore;
using TheBha.Application.Bookings;
using TheBha.Application.Promotions;
using TheBha.Application.Properties;
using TheBha.Domain.Bookings;
using TheBha.Domain.Properties;

namespace TheBha.Infrastructure.Persistence;

internal sealed record BookingOfferRequest(
    Guid PropertyId,
    Guid RoomTypeId,
    Guid RatePlanId,
    DateOnly CheckIn,
    DateOnly CheckOut,
    int Adults,
    int Children,
    int Rooms,
    Guid? CustomerAccountId);

internal enum BookingOfferFailure
{
    Unauthorized,
    NotFound,
    Invalid,
    Conflict
}

/// <summary>Why a <see cref="BookingOfferFailure.Conflict"/> was answered, as a value (BHA-CHECKOUT-001-PR15C2): the payment-attempt route maps it to a code without reading the message. Hold and Direct ignore it and keep their message-based codes.</summary>
internal enum BookingOfferConflict
{
    PricingUnavailable,
    RoomsUnavailable,
    PricingOutOfRange
}

/// <summary>The nights of a stay that cannot take the rooms asked for: those under stop-sell, and those that are plain short. Both empty means the stay is available.</summary>
internal sealed record InventoryAvailability(IReadOnlyList<DateOnly> StopSellNights, IReadOnlyList<DateOnly> ShortNights)
{
    public bool IsAvailable => StopSellNights.Count == 0 && ShortNights.Count == 0;
}

/// <summary>What the guest would pay now: the priced stay, the rate plan's currency, and the per-night snapshot the commitment stores.</summary>
internal sealed record BookingOffer(PricedStay Priced, string CurrencyCode, NightlyCommitmentSnapshot[] NightPlan, string TimeZoneId)
{
    public PriceQuoteDto ToQuote() => new(
        CurrencyCode,
        Priced.FinalTotal,
        Priced.ListTotal,
        Priced.DiscountTotal,
        Priced.Nights.Select(night => new NightlyRateDto(night.StayDate, night.FinalAmount, night.ListAmount, night.DiscountAmount)).ToList(),
        Priced.ToDto());
}

internal sealed record BookingOfferResult(BookingOfferFailure? Failure, string? Error, BookingOffer? Offer, BookingOfferConflict? Conflict = null)
{
    public static BookingOfferResult Fail(BookingOfferFailure failure, string error, BookingOfferConflict? conflict = null) => new(failure, error, null, conflict);

    public static BookingOfferResult Of(BookingOffer offer) => new(null, null, offer);
}

/// <summary>
/// The one place a booking offer is checked and priced: active Property, RoomType and RatePlan, the Property-local date, occupancy, the nightly rates, the effective inventory of every night (physical capacity, blocks,
/// sellable limit, stop-sell, committed Reservation demand and Active Hold demand) and the price with the best Active promotion. Both the Hold and the Direct Reservation call it, after taking the same locks from
/// <see cref="BuildLockPlan"/>, so there is no second formula. The detail strings are the ones <c>PublicProblemCodes</c> resolves a code from: do not reword them.
/// </summary>
internal static class BookingOfferEvaluator
{
    public static DateOnly[] StayDates(DateOnly checkIn, DateOnly checkOut) =>
        Enumerable
            .Range(0, checkOut.DayNumber - checkIn.DayNumber)
            .Select(checkIn.AddDays)
            .Order()
            .ToArray();

    /// <summary>RoomType scope, then one key per night, sorted: the order every demand writer uses.</summary>
    public static LockPlan BuildLockPlan(Guid propertyId, Guid roomTypeId, DateOnly checkIn, DateOnly checkOut) =>
        new LockPlanBuilder()
            .WithRoomTypeScope(propertyId, roomTypeId)
            .WithInventory(propertyId, roomTypeId, StayDates(checkIn, checkOut))
            .Build();

    public static async Task<BookingOfferResult> EvaluateAsync(
        TheBhaDbContext dbContext,
        BookingOfferRequest request,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        var stayDates = StayDates(request.CheckIn, request.CheckOut);

        if (request.CustomerAccountId is { } customerAccountId &&
            !await dbContext.CustomerAccounts
                .AsNoTracking()
                .AnyAsync(
                    account => account.Id == customerAccountId,
                    cancellationToken))
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Unauthorized,
                "A valid customer session is required.");
        }

        var property = await dbContext.Properties
            .AsNoTracking()
            .Where(item => item.Id == request.PropertyId && item.IsActive)
            .Select(item => new { item.Id, item.TimeZone })
            .SingleOrDefaultAsync(cancellationToken);
        if (property is null)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.NotFound,
                "The requested active property does not exist.");
        }

        var roomType = await dbContext.RoomTypes
            .AsNoTracking()
            .Where(item =>
                item.Id == request.RoomTypeId &&
                item.PropertyId == request.PropertyId &&
                item.IsActive)
            .Select(item => new { item.Id, item.MaxOccupancy })
            .SingleOrDefaultAsync(cancellationToken);
        if (roomType is null)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.NotFound,
                "The requested active room type does not exist in this property.");
        }

        var ratePlan = await dbContext.RatePlans
            .AsNoTracking()
            .Where(item =>
                item.Id == request.RatePlanId &&
                item.PropertyId == request.PropertyId &&
                item.IsActive)
            .Select(item => new { item.Id, item.CurrencyCode })
            .SingleOrDefaultAsync(cancellationToken);
        if (ratePlan is null)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.NotFound,
                "The requested active rate plan does not exist in this property.");
        }

        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(property.TimeZone);
        var localToday = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(utcNow, timeZone).DateTime);
        if (request.CheckIn < localToday)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Invalid,
                "checkIn cannot be earlier than the Property local date.");
        }

        var people = (long)request.Adults + request.Children;
        if (people > (long)roomType.MaxOccupancy * request.Rooms)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Invalid,
                "The requested occupancy exceeds the room type capacity.");
        }

        var rates = await dbContext.DailyRoomRates
            .AsNoTracking()
            .Where(item =>
                item.PropertyId == request.PropertyId &&
                item.RoomTypeId == request.RoomTypeId &&
                item.RatePlanId == request.RatePlanId &&
                item.StayDate >= request.CheckIn &&
                item.StayDate < request.CheckOut)
            .OrderBy(item => item.StayDate)
            .Select(item => new { item.StayDate, item.Amount })
            .ToListAsync(cancellationToken);
        if (rates.Count != stayDates.Length ||
            !rates.Select(rate => rate.StayDate).SequenceEqual(stayDates))
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Conflict,
                "Current pricing is unavailable for one or more stay dates.",
                BookingOfferConflict.PricingUnavailable);
        }

        var inventory = await CheckInventoryAsync(
            dbContext,
            request.PropertyId,
            request.RoomTypeId,
            request.CheckIn,
            request.CheckOut,
            request.Rooms,
            utcNow,
            excludeHoldId: null,
            cancellationToken);
        if (!inventory.IsAvailable)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Conflict,
                "The selected rooms are no longer available for the complete stay.",
                BookingOfferConflict.RoomsUnavailable);
        }

        // The one pricing function the quote also uses: the list rate, then the best Active promotion, if any.
        var promotionRules = await PromotionPricingRuleLoader.LoadActiveAsync(
            dbContext,
            request.PropertyId,
            cancellationToken);
        try
        {
            var priced = PromotionPricing.Price(
                rates.Select(rate => new ListNight(rate.StayDate, rate.Amount)).ToList(),
                request.Rooms,
                ratePlan.CurrencyCode,
                request.RoomTypeId,
                localToday,
                promotionRules);
            var nightPlan = priced.Nights.Select(night => new NightlyCommitmentSnapshot(
                    night.StayDate,
                    request.RatePlanId,
                    night.FinalAmount,
                    night.ListAmount))
                .ToArray();
            return BookingOfferResult.Of(new BookingOffer(priced, ratePlan.CurrencyCode, nightPlan, property.TimeZone));
        }
        catch (OverflowException)
        {
            return BookingOfferResult.Fail(
                BookingOfferFailure.Conflict,
                "Current pricing exceeds the supported amount range.",
                BookingOfferConflict.PricingOutOfRange);
        }
    }

    /// <summary>
    /// The per-night stock check both the offer and a payment attempt's late-money check use: usable physical capacity (blocks taken off), the controlled capacity (sellable limit, stop-sell), the Active Hold demand and the
    /// attributed Reservation demand, for every night of the stay. A night fails when what is left is less than <paramref name="rooms"/>; a failing night under stop-sell is told apart from a plain shortage.
    /// <paramref name="excludeHoldId"/> leaves one Hold out of the demand (the Hold of the attempt being checked). The caller holds the <see cref="BuildLockPlan"/> locks.
    /// </summary>
    public static async Task<InventoryAvailability> CheckInventoryAsync(
        TheBhaDbContext dbContext,
        Guid propertyId,
        Guid roomTypeId,
        DateOnly checkIn,
        DateOnly checkOut,
        int rooms,
        DateTimeOffset utcNow,
        Guid? excludeHoldId,
        CancellationToken cancellationToken)
    {
        var stayDates = StayDates(checkIn, checkOut);
        var activeRooms = await dbContext.PhysicalRooms
            .AsNoTracking()
            .CountAsync(
                room =>
                    room.PropertyId == propertyId &&
                    room.RoomTypeId == roomTypeId &&
                    room.OperationalStatus == OperationalStatus.Active,
                cancellationToken);
        var controls = await dbContext.DailyInventoryControls
            .AsNoTracking()
            .Where(control =>
                control.PropertyId == propertyId &&
                control.RoomTypeId == roomTypeId &&
                control.StayDate >= checkIn &&
                control.StayDate < checkOut)
            .Select(control => new
            {
                control.StayDate,
                control.SellableLimit,
                control.IsStopSell
            })
            .ToDictionaryAsync(control => control.StayDate, cancellationToken);
        var blockedRoomCounts = await PhysicalCapacityDataLoader.LoadBlockedRoomCountsAsync(
            dbContext,
            propertyId,
            checkIn,
            checkOut,
            cancellationToken);
        var committedDemand = await LoadCommittedDemandAsync(
            dbContext,
            propertyId,
            roomTypeId,
            checkIn,
            checkOut,
            utcNow,
            excludeHoldId,
            cancellationToken);

        List<DateOnly> stopSellNights = [];
        List<DateOnly> shortNights = [];
        foreach (var stayDate in stayDates)
        {
            controls.TryGetValue(stayDate, out var control);
            var usablePhysicalCapacity = PhysicalCapacityFormula.UsablePhysicalCapacity(
                activeRooms,
                blockedRoomCounts.GetValueOrDefault((roomTypeId, stayDate)));
            var controlledInventory = PhysicalCapacityFormula.ControlledCapacity(
                usablePhysicalCapacity,
                control?.SellableLimit,
                control?.IsStopSell == true);
            var remainingRooms = controlledInventory -
                committedDemand.GetValueOrDefault(stayDate);
            if (remainingRooms < rooms)
            {
                (control?.IsStopSell == true ? stopSellNights : shortNights).Add(stayDate);
            }
        }

        return new InventoryAvailability(stopSellNights, shortNights);
    }

    private static async Task<Dictionary<DateOnly, int>> LoadCommittedDemandAsync(
        TheBhaDbContext dbContext,
        Guid propertyId,
        Guid roomTypeId,
        DateOnly checkIn,
        DateOnly checkOut,
        DateTimeOffset utcNow,
        Guid? excludeHoldId,
        CancellationToken cancellationToken)
    {
        // Active, unexpired Hold demand, via the one shared query design also used by
        // the public availability projection and, in Phase 4, by assignment/block
        // mutation final-state validation (PMS-BE-001.2-C1).
        var activeHoldDemand = await PhysicalCapacityDataLoader.LoadActiveHoldDemandAsync(
            dbContext,
            propertyId,
            checkIn,
            checkOut,
            utcNow,
            cancellationToken,
            excludeHoldId);
        var holdDemand = activeHoldDemand
            .Where(entry => entry.Key.RoomTypeId == roomTypeId)
            .Select(entry => new { StayDate = entry.Key.StayDate, Rooms = entry.Value });

        // Assignment-aware reservation demand (blueprint §7 rules 1-7), via the one
        // shared query design also used by the public availability projection — a
        // cross-RoomType assignment can move a night's attribution into this RoomType
        // even though it was sold under a different one, or out of it even though it
        // was sold under this one.
        var attributedReservationDemand = await PhysicalCapacityDataLoader.LoadAttributedReservationDemandAsync(
            dbContext,
            propertyId,
            checkIn,
            checkOut,
            cancellationToken);
        var reservationDemand = attributedReservationDemand
            .Where(entry => entry.Key.RoomTypeId == roomTypeId)
            .Select(entry => new { StayDate = entry.Key.StayDate, Rooms = entry.Value });

        return holdDemand.Concat(reservationDemand)
            .GroupBy(row => row.StayDate)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Rooms));
    }
}
