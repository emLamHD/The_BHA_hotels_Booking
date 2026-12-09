using TheBha.Domain.Common;

namespace TheBha.Domain.Bookings;

/// <summary>
/// Reservation aggregate root (ADR 0005). Owns identity, confirmation/cancellation
/// lifecycle, and ownership; every commercially sold room is a persisted
/// <see cref="ReservationUnit"/>. The aggregate itself carries no RoomTypeId/
/// RatePlanId/Rooms — those live at the Unit/UnitNight level.
/// </summary>
public sealed class Reservation
{
    private readonly List<ReservationUnit> _units = [];

    private Reservation()
    {
    }

    /// <summary>Creates a Reservation sourced from a confirmed Hold (<see cref="ReservationSource.Hold"/>). Direct creation goes through <see cref="CreateDirect"/>.</summary>
    public Reservation(
        Guid id,
        string confirmationNumber,
        Guid sourceHoldId,
        Guid propertyId,
        Guid? customerAccountId,
        string fullName,
        string email,
        string phone,
        DateOnly checkIn,
        DateOnly checkOut,
        int adults,
        int children,
        string currencyCode,
        ReservationStatus status,
        DateTimeOffset confirmedAtUtc,
        DateTimeOffset? cancelledAtUtc,
        string? cancellationReason,
        string? guestAccessTokenHash,
        IEnumerable<ReservationUnitPlan> units)
        : this(
            ReservationSource.Hold,
            DomainGuard.RequiredId(sourceHoldId, nameof(sourceHoldId)),
            id, confirmationNumber, propertyId, customerAccountId, fullName, email, phone, checkIn, checkOut,
            adults, children, currencyCode, status, confirmedAtUtc, cancelledAtUtc, cancellationReason,
            guestAccessTokenHash, units)
    {
    }

    private Reservation(
        ReservationSource source,
        Guid? sourceHoldId,
        Guid id,
        string confirmationNumber,
        Guid propertyId,
        Guid? customerAccountId,
        string fullName,
        string email,
        string phone,
        DateOnly checkIn,
        DateOnly checkOut,
        int adults,
        int children,
        string currencyCode,
        ReservationStatus status,
        DateTimeOffset confirmedAtUtc,
        DateTimeOffset? cancelledAtUtc,
        string? cancellationReason,
        string? guestAccessTokenHash,
        IEnumerable<ReservationUnitPlan> units)
    {
        BookingGuard.ValidateReservationHeader(id, propertyId, checkIn, checkOut, adults, children);
        var contact = BookingGuard.NormalizeContact(fullName, email, phone);
        var confirmedAt = BookingGuard.RequireUtc(confirmedAtUtc, nameof(confirmedAtUtc));
        ArgumentNullException.ThrowIfNull(units);
        var unitPlans = units.ToArray();
        if (unitPlans.Length < 1)
        {
            throw new DomainException("A Reservation must contain at least one Unit.");
        }

        Id = id;
        ConfirmationNumber = BookingGuard.NormalizeConfirmationNumber(confirmationNumber);
        Source = source;
        SourceHoldId = sourceHoldId;
        PropertyId = propertyId;
        CustomerAccountId = customerAccountId;
        FullName = contact.FullName;
        Email = contact.Email;
        Phone = contact.Phone;
        CheckIn = checkIn;
        CheckOut = checkOut;
        Adults = adults;
        Children = children;
        CurrencyCode = BookingGuard.NormalizeCurrency(currencyCode);
        Status = status;
        ConfirmedAtUtc = confirmedAt;
        CancelledAtUtc = cancelledAtUtc;
        GuestAccessTokenHash = BookingGuard.ValidateOwnership(customerAccountId, guestAccessTokenHash);

        foreach (var plan in unitPlans)
        {
            _units.Add(new ReservationUnit(
                Guid.NewGuid(),
                Id,
                propertyId,
                plan.RoomTypeId,
                plan.SourceInventoryHoldItemId,
                checkIn,
                checkOut,
                plan.Nights));
        }

        if (status == ReservationStatus.Cancelled)
        {
            foreach (var unit in _units)
            {
                unit.Cancel();
            }
        }

        TotalAmount = _units.SelectMany(unit => unit.Nights).Sum(night => night.UnitAmount);
        if (TotalAmount <= 0)
        {
            throw new DomainException("totalAmount must be greater than zero.");
        }

        CancellationReason = BookingGuard.ValidateCancellation(
            status,
            confirmedAt,
            cancelledAtUtc,
            cancellationReason);
    }

    public Guid Id { get; private set; }
    public string ConfirmationNumber { get; private set; } = string.Empty;
    public ReservationSource Source { get; private set; }

    /// <summary>The Hold this Reservation confirmed; <c>null</c> exactly when <see cref="Source"/> is <see cref="ReservationSource.Direct"/> (<c>CK_Reservations_Source</c>).</summary>
    public Guid? SourceHoldId { get; private set; }
    public Guid PropertyId { get; private set; }
    public Guid? CustomerAccountId { get; private set; }
    public string FullName { get; private set; } = string.Empty;
    public string Email { get; private set; } = string.Empty;
    public string Phone { get; private set; } = string.Empty;
    public DateOnly CheckIn { get; private set; }
    public DateOnly CheckOut { get; private set; }
    public int Adults { get; private set; }
    public int Children { get; private set; }
    public string CurrencyCode { get; private set; } = string.Empty;
    public decimal TotalAmount { get; private set; }
    public ReservationStatus Status { get; private set; }
    public DateTimeOffset ConfirmedAtUtc { get; private set; }
    public DateTimeOffset? CancelledAtUtc { get; private set; }
    public string? CancellationReason { get; private set; }
    public string? GuestAccessTokenHash { get; private set; }

    /// <summary>BHA-CHECKOUT-001-PR10A: when Staff recorded the guest's arrival (server clock, UTC); <c>null</c> until then, and for every Reservation that predates the column. <see cref="Status"/> stays Confirmed.</summary>
    public DateTimeOffset? CheckedInAtUtc { get; private set; }

    /// <summary>The Staff member who recorded the check-in (the audit actor); set exactly when <see cref="CheckedInAtUtc"/> is. Never published by the read route.</summary>
    public Guid? CheckedInByStaffId { get; private set; }

    /// <summary>BHA-CHECKOUT-001-PR10B: the fixed text a no-show puts in <see cref="CancellationReason"/>, because guest-facing contracts return that field. The Staff reason never goes there.</summary>
    public const string NoShowPublicReason = "The guest did not arrive.";

    /// <summary>When Staff confirmed the no-show (server clock, UTC; equals <see cref="CancelledAtUtc"/>); <c>null</c> for every other Reservation. A no-show is a Cancelled Reservation with these columns set: the commercial status set is unchanged.</summary>
    public DateTimeOffset? NoShowAtUtc { get; private set; }

    /// <summary>The Staff member who confirmed the no-show (the audit actor); set exactly when <see cref="NoShowAtUtc"/> is.</summary>
    public Guid? NoShowByStaffId { get; private set; }

    /// <summary>Why Staff confirmed it. Internal audit data: never published to a guest-facing contract.</summary>
    public string? NoShowReason { get; private set; }

    /// <summary>The deadline that applied at the moment of the no-show (<see cref="ReservationNoShowRules"/>), kept so a replay and an audit can show it.</summary>
    public DateTimeOffset? NoShowDeadlineUtc { get; private set; }

    /// <summary>The latest arrival deadline a Staff member approved (PR12E writes it through <see cref="ExtendArrivalDeadline"/>, PR10B only reads it); <c>null</c> = none, the standard cut-off applies.</summary>
    public DateTimeOffset? ArrivalDeadlineExtendedUntilUtc { get; private set; }

    /// <summary>BHA-CHECKOUT-001-PR12E: moves the approved arrival deadline later, never earlier, for a Confirmed Reservation that has not checked in. Nothing else about the Reservation changes.</summary>
    public void ExtendArrivalDeadline(DateTimeOffset untilUtc)
    {
        if (Status != ReservationStatus.Confirmed || CheckedInAtUtc is not null)
        {
            throw new DomainException("Only a Confirmed Reservation that has not checked in can have its arrival deadline extended.");
        }

        var until = BookingGuard.RequireUtc(untilUtc, nameof(untilUtc));
        if (ArrivalDeadlineExtendedUntilUtc is { } current && until <= current)
        {
            throw new DomainException("An arrival deadline can only be moved later.");
        }

        ArrivalDeadlineExtendedUntilUtc = until;
    }

    /// <summary>BHA-CHECKOUT-001-PR10C: the fixed text a Staff cancellation puts in <see cref="CancellationReason"/>, because guest-facing contracts return that field. The Staff reason never goes there.</summary>
    public const string StaffCancellationPublicReason = "The booking was cancelled by the property.";

    /// <summary>The instant from which this booking can no longer be cancelled (<see cref="ReservationCancellationRules"/>), saved when a Direct Reservation was confirmed at a Property in the cancellation pilot; <c>null</c> = no snapshot, the check-in date rule applies. Never recalculated.</summary>
    public DateTimeOffset? CancellationCutoffUtc { get; private set; }

    /// <summary>The Staff member who cancelled it for the guest (the audit actor); set exactly when <see cref="StaffCancellationReason"/> is.</summary>
    public Guid? CancelledByStaffId { get; private set; }

    /// <summary>Why Staff cancelled it. Internal audit data: never published to a guest-facing contract.</summary>
    public string? StaffCancellationReason { get; private set; }

    /// <summary>
    /// BHA-CHECKOUT-001-PR16I (ADR 0012 D12): the instant a Staff cancellation or no-show ended a reservation that was paid online, i.e. that a refund decision is now owed by the Manager of the Property. It equals
    /// <see cref="CancelledAtUtc"/> and is never changed once set; <c>null</c> for every other reservation. It records only that the payment needs handling: no amount, no refund, no penalty is implied by it.
    /// </summary>
    public DateTimeOffset? OnlinePaymentReviewRequiredAtUtc { get; private set; }

    public IReadOnlyList<ReservationUnit> Units => _units.AsReadOnly();

    /// <summary>The promotion snapshot: copied from the source Hold, or (Direct) saved with the Reservation's own prices; <c>null</c> when no promotion applied.</summary>
    public BookingPromotionApplication? PromotionApplication { get; private set; }

    /// <summary>
    /// Creates a Confirmed Reservation with no source Hold (BHA-CHECKOUT-001-PR01). Same ownership, date and price guards as the Hold-sourced
    /// constructor; every Unit must have no source Hold item, and a night sold below its list price needs the promotion snapshot that priced it
    /// (the snapshot is saved as given, never recalculated). No public route calls this yet.
    /// </summary>
    public static Reservation CreateDirect(
        Guid id,
        string confirmationNumber,
        Guid propertyId,
        Guid? customerAccountId,
        string fullName,
        string email,
        string phone,
        DateOnly checkIn,
        DateOnly checkOut,
        int adults,
        int children,
        string currencyCode,
        DateTimeOffset confirmedAtUtc,
        string? guestAccessTokenHash,
        IEnumerable<ReservationUnitPlan> units,
        AppliedPromotionSnapshot? promotion = null)
    {
        ArgumentNullException.ThrowIfNull(units);
        var unitPlans = units.ToArray();
        if (unitPlans.Any(plan => plan.SourceInventoryHoldItemId is not null))
        {
            throw new DomainException("A Direct Reservation cannot reference a source Hold item.");
        }

        var reservation = new Reservation(
            ReservationSource.Direct, null, id, confirmationNumber, propertyId, customerAccountId, fullName, email,
            phone, checkIn, checkOut, adults, children, currencyCode, ReservationStatus.Confirmed, confirmedAtUtc,
            null, null, guestAccessTokenHash, unitPlans);

        var nights = reservation.Units.SelectMany(unit => unit.Nights).ToList();
        var listTotal = nights.Sum(night => night.ListUnitAmount);
        var discountTotal = listTotal - reservation.TotalAmount;
        if (promotion is null)
        {
            if (discountTotal != 0)
            {
                throw new DomainException("A discounted night needs the promotion that priced it.");
            }
        }
        else
        {
            if (promotion.CurrencyCode is not null && promotion.CurrencyCode != reservation.CurrencyCode)
            {
                throw new DomainException("The promotion currency must match the Reservation currency.");
            }

            reservation.PromotionApplication = BookingPromotionApplication.ForReservation(id, promotion, listTotal, discountTotal);
        }

        return reservation;
    }

    /// <summary>
    /// Records the guest's arrival (PR10A.2). Only a Confirmed Reservation that is not yet checked in; the stay dates, Units, nights and folio are untouched. The time window is the caller's
    /// (<see cref="ReservationCheckInRules"/>); <paramref name="utcNow"/> must be server-derived.
    /// </summary>
    public void RecordCheckIn(Guid staffId, DateTimeOffset utcNow)
    {
        if (Status != ReservationStatus.Confirmed)
        {
            throw new DomainException("Only a Confirmed Reservation can be checked in.");
        }

        if (CheckedInAtUtc is not null)
        {
            throw new DomainException("The Reservation is already checked in.");
        }

        var at = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (at < ConfirmedAtUtc)
        {
            throw new DomainException("checkedInAtUtc cannot be earlier than confirmedAtUtc.");
        }

        CheckedInByStaffId = DomainGuard.RequiredId(staffId, nameof(staffId));
        CheckedInAtUtc = at;
    }

    /// <summary>
    /// Ends the commitment of a guest who did not arrive (PR10B): the same demand-removal as <see cref="Cancel"/> (every Unit leaves Committed, nothing is deleted), without its date cut-off, and only for a
    /// Confirmed Reservation that has not checked in, once <paramref name="deadlineUtc"/> has been reached. <paramref name="utcNow"/> must be server-derived and <paramref name="deadlineUtc"/> must come from
    /// <see cref="ReservationNoShowRules"/>; neither is request data.
    /// </summary>
    public void RecordNoShow(Guid staffId, string reason, DateTimeOffset utcNow, DateTimeOffset deadlineUtc)
    {
        if (Status != ReservationStatus.Confirmed)
        {
            throw new DomainException("Only a Confirmed Reservation can be marked as a no-show.");
        }

        if (CheckedInAtUtc is not null)
        {
            throw new DomainException("The guest has already checked in.");
        }

        var at = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (at < ConfirmedAtUtc)
        {
            throw new DomainException("noShowAtUtc cannot be earlier than confirmedAtUtc.");
        }

        var deadline = BookingGuard.RequireUtc(deadlineUtc, nameof(deadlineUtc));
        if (!ReservationNoShowRules.IsDue(at, deadline))
        {
            throw new DomainException("The no-show deadline has not been reached.");
        }

        var normalized = DomainGuard.Required(reason, nameof(reason), BookingFieldLimits.NoShowReason);
        var actor = DomainGuard.RequiredId(staffId, nameof(staffId)); // every input is checked before anything changes
        foreach (var unit in _units)
        {
            unit.Cancel();
        }

        Status = ReservationStatus.Cancelled;
        CancelledAtUtc = at;
        CancellationReason = NoShowPublicReason;
        NoShowAtUtc = at;
        NoShowByStaffId = actor;
        NoShowReason = normalized;
        NoShowDeadlineUtc = deadline;
    }

    /// <summary>Records that this ended, online-paid reservation owes a payment decision (D12), at the instant it ended. Only a Cancelled reservation; a second call keeps the first instant.</summary>
    public void RequireOnlinePaymentReview()
    {
        if (Status != ReservationStatus.Cancelled || CancelledAtUtc is null)
        {
            throw new DomainException("Only a cancelled Reservation can need an online payment review.");
        }

        OnlinePaymentReviewRequiredAtUtc ??= CancelledAtUtc;
    }

    internal void AttachPromotionApplication(BookingPromotionApplication application)
    {
        PromotionApplication = application;
    }

    /// <summary>Saves the cancellation cutoff of a Direct Reservation, once, at creation (PR10C). <paramref name="cutoffUtc"/> comes from <see cref="ReservationCancellationRules"/>; it may already be past (booked after it).</summary>
    public void SnapshotCancellationCutoff(DateTimeOffset cutoffUtc)
    {
        if (Source != ReservationSource.Direct)
        {
            throw new DomainException("Only a Direct Reservation carries a cancellation cutoff.");
        }

        if (CancellationCutoffUtc is not null)
        {
            throw new DomainException("The cancellation cutoff is already saved.");
        }

        CancellationCutoffUtc = BookingGuard.RequireUtc(cutoffUtc, nameof(cutoffUtc));
    }

    /// <summary>
    /// The pure window rule behind every cancellation (PR10C, shared with the read signal of PR12B): with a saved <see cref="CancellationCutoffUtc"/> strictly before that instant, otherwise strictly before the
    /// Property-local check-in date. It looks at neither status nor check-in, which the callers judge first.
    /// </summary>
    public bool IsWithinCancellationWindow(DateTimeOffset utcNow, DateOnly propertyLocalDate) =>
        CancellationCutoffUtc is { } cutoff ? utcNow < cutoff : propertyLocalDate < CheckIn;

    private void RequireWithinCancellationWindow(DateTimeOffset utcNow, DateOnly propertyLocalDate)
    {
        if (IsWithinCancellationWindow(utcNow, propertyLocalDate))
        {
            return;
        }

        throw new DomainException(
            CancellationCutoffUtc is not null
                ? "The cancellation cut-off of this Reservation has passed."
                : "The Reservation cannot be cancelled on or after the Property-local check-in date.");
    }

    /// <summary>
    /// A Staff member cancels for the guest (PR10C): the same demand-removal and the same window as <see cref="Cancel"/> (no override), for a Confirmed Reservation that has not checked in. Throws when it is already
    /// cancelled (the caller decides a replay from the stored facts). <see cref="CancellationReason"/> is the fixed public text; the Staff reason and actor live only in <see cref="StaffCancellationReason"/> and
    /// <see cref="CancelledByStaffId"/>. Every input is checked before anything changes.
    /// </summary>
    public void CancelByStaff(Guid staffId, string reason, DateTimeOffset utcNow, DateOnly propertyLocalDate)
    {
        if (Status != ReservationStatus.Confirmed)
        {
            throw new DomainException("Only a Confirmed Reservation can be cancelled.");
        }

        if (CheckedInAtUtc is not null)
        {
            throw new DomainException("The guest has already checked in.");
        }

        var at = BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (at < ConfirmedAtUtc)
        {
            throw new DomainException("cancelledAtUtc cannot be earlier than confirmedAtUtc.");
        }

        RequireWithinCancellationWindow(at, propertyLocalDate);
        var normalized = DomainGuard.Required(reason, nameof(reason), BookingFieldLimits.CancellationReason);
        var actor = DomainGuard.RequiredId(staffId, nameof(staffId));
        foreach (var unit in _units)
        {
            unit.Cancel();
        }

        Status = ReservationStatus.Cancelled;
        CancelledAtUtc = at;
        CancellationReason = StaffCancellationPublicReason;
        CancelledByStaffId = actor;
        StaffCancellationReason = normalized;
    }

    /// <summary>
    /// Transitions this Reservation from <see cref="ReservationStatus.Confirmed"/> to
    /// <see cref="ReservationStatus.Cancelled"/>, enforced strictly before the Property-local
    /// <paramref name="propertyLocalDate"/> reaches <see cref="CheckIn"/>. Atomically transitions
    /// every still-<see cref="CommitmentStatus.Committed"/> <see cref="ReservationUnit"/> to
    /// <see cref="CommitmentStatus.Cancelled"/> (ADR 0005 item 7, blueprint §15.10 rule 30) —
    /// this work item exposes only whole-Reservation cancellation, never an independent
    /// per-Unit endpoint. Already-<see cref="ReservationStatus.Cancelled"/> is an idempotent
    /// no-op that preserves the original <see cref="CancelledAtUtc"/> and
    /// <see cref="CancellationReason"/> even if called again at or after the check-in cutoff.
    /// <paramref name="utcNow"/> and <paramref name="propertyLocalDate"/> must be
    /// server-derived; this method never accepts client time. PR10C: a Reservation that carries a
    /// <see cref="CancellationCutoffUtc"/> is cancellable strictly before that instant INSTEAD of by the
    /// check-in date rule (it can be cancelled on its check-in day until the cutoff).
    /// </summary>
    public void Cancel(string reason, DateTimeOffset utcNow, DateOnly propertyLocalDate)
    {
        if (Status == ReservationStatus.Cancelled)
        {
            return;
        }

        if (Status != ReservationStatus.Confirmed)
        {
            throw new DomainException("Only a Confirmed Reservation can be cancelled.");
        }

        if (CheckedInAtUtc is not null)
        {
            throw new DomainException("The guest has already checked in.");
        }

        BookingGuard.RequireUtc(utcNow, nameof(utcNow));
        if (utcNow < ConfirmedAtUtc)
        {
            throw new DomainException("cancelledAtUtc cannot be earlier than confirmedAtUtc.");
        }

        RequireWithinCancellationWindow(utcNow, propertyLocalDate);

        var normalizedReason = DomainGuard.Required(
            reason,
            nameof(reason),
            BookingFieldLimits.CancellationReason);

        foreach (var unit in _units)
        {
            unit.Cancel();
        }

        Status = ReservationStatus.Cancelled;
        CancelledAtUtc = utcNow;
        CancellationReason = normalizedReason;
    }
}
