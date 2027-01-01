using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TheBha.Application.Bookings;
using TheBha.Application.Customers;
using TheBha.Domain.Payments;

namespace TheBha.Application.Payments;

public static class PaymentAttemptLimits
{
    /// <summary>D10: a guest reads and replays an attempt only this long after it was created; it is independent of the hold's 15 minutes and of the late-money policy.</summary>
    public static readonly TimeSpan GuestAccessWindow = TimeSpan.FromHours(24);

    /// <summary>Attempts that still hold stock for one Property and one normalized e-mail. The e-mail only meters; it never grants access.</summary>
    public const int MaxHeldAttemptsPerEmail = 3;
}

/// <summary>
/// What may create a NEW attempt, already normalized (BHA-CHECKOUT-001-PR15B2; PR15C binds <c>Booking:OnlinePayment:PropertyIds</c> and the global stop to it). Nothing here is read from configuration by the core, and
/// <see cref="Denied"/> (nothing granted, no provider) is what a core built without a policy uses, so it refuses to create. A replay is never judged by it.
/// <paramref name="BindsMerchant"/> (PR17A8B) is the <see cref="IPaymentCheckoutGateway.BindsMerchant"/> of the very gateway whose provider is <paramref name="Provider"/>: only then is a NEW attempt bound to a merchant (and refused without one); false keeps the attempt
/// merchant-free whatever else is registered in the host.
/// </summary>
public sealed record OnlinePaymentPolicy(bool AcceptingNewReservations, IReadOnlySet<Guid> AllowedPropertyIds, string? Provider, bool BindsMerchant = false)
{
    public static OnlinePaymentPolicy Denied { get; } = new(true, new HashSet<Guid>(), null);
}

/// <summary>The booking request of an attempt plus what the guest chose and confirmed: the option and both amounts the server must reproduce (whole đồng; never a number the server takes on trust).</summary>
public sealed record PaymentAttemptRequest(
    Guid PropertyId,
    Guid RoomTypeId,
    Guid RatePlanId,
    DateOnly CheckIn,
    DateOnly CheckOut,
    int Adults,
    int Children,
    int Rooms,
    string? FullName,
    string? Email,
    string? Phone,
    PaymentOption Option,
    long ExpectedTotalAmount,
    long ExpectedPayableAmount);

/// <summary>What the core hands PR15C. No hold id, token or hash: <see cref="Provider"/>, <see cref="ProviderReference"/> and <see cref="ProviderSessionRef"/> are for the gateway step, not for the guest.</summary>
public sealed record PaymentAttemptView(
    Guid AttemptId,
    PaymentAttemptStatus Status,
    string CurrencyCode,
    long TotalAmount,
    long PayableAmount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Provider,
    string ProviderReference,
    string? ProviderSessionRef,
    StoredCheckoutLink? StoredLink = null,
    string? ProviderMerchant = null);

/// <summary>
/// BHA-CHECKOUT-001-PR17A4: the final checkout link of a gateway whose link cannot be rebuilt from its session reference, together with the transaction date text it was signed with. The two travel as one value: a link without its date, or a date without its link, is not a
/// session. Both are kept exactly as the gateway returned them. A signed link must not reach a log or a snapshot, so what a record prints for it is nothing.
/// </summary>
public sealed record StoredCheckoutLink(string Url, string TransactionDate)
{
    private bool PrintMembers(System.Text.StringBuilder builder) => false;
}

public enum PaymentAttemptCreationStatus
{
    Created,
    Replayed,
    Invalid,

    /// <summary>The customer session does not name a customer account.</summary>
    Unauthorized,

    /// <summary>No session and no usable guest token (missing, malformed or not canonical).</summary>
    CredentialInvalid,

    /// <summary>The Property, RoomType or RatePlan of the request does not exist.</summary>
    NotFound,

    /// <summary>A guest replay at or after the 24-hour window: the attempt is no longer reachable and nothing is created for that key.</summary>
    AttemptNotFound,
    Conflict,
    IdempotencyConflict,
    PriceChanged,

    /// <summary>The current price cannot be charged online (another currency, a fractional đồng, outside the range).</summary>
    AmountUnsupported,

    /// <summary>Global stop: no new reservation is taken (PR15C: 503).</summary>
    NotAccepting,

    /// <summary>The Property is not allowed to take online payment (PR15C: 409).</summary>
    PropertyNotAllowed,

    /// <summary>No provider is configured for new attempts (PR15C: 503, before any stock is held).</summary>
    ProviderUnavailable,
    QuotaExceeded,

    /// <summary>The attempt exists but no usable payment session could be made or shown now (gateway timeout or temporary error, a reference or link the server refuses, a stored session that conflicts). Nothing is lost: ask again with the same key.</summary>
    SessionUnavailable,

    /// <summary>The attempt reached its own expiry (or is Expired) without a usable session: nothing is opened and nothing is extended.</summary>
    AttemptExpired
}

/// <summary>Why <see cref="PaymentAttemptCreationStatus.Conflict"/> was answered, as a value: the stores say it, so nothing downstream reads it back out of a message.</summary>
public enum PaymentAttemptConflictReason
{
    RoomsUnavailable,
    PricingUnavailable,
    PricingOutOfRange,

    /// <summary>The offer exists but a hold or attempt cannot be made from it.</summary>
    OfferNotBookable
}

public sealed record PaymentAttemptCreationResult(
    PaymentAttemptCreationStatus Status,
    PaymentAttemptView? Attempt,
    string? Error,
    PriceQuoteDto? Quote = null,
    PaymentQuote? Amounts = null,
    PaymentAttemptConflictReason? ConflictReason = null,
    string? CheckoutUrl = null)
{
    public static PaymentAttemptCreationResult Of(PaymentAttemptCreationStatus status, string error) => new(status, null, error);

    public static PaymentAttemptCreationResult Conflict(PaymentAttemptConflictReason reason, string error) => new(PaymentAttemptCreationStatus.Conflict, null, error, ConflictReason: reason);

    public static PaymentAttemptCreationResult Created(PaymentAttemptView attempt) => new(PaymentAttemptCreationStatus.Created, attempt, null);

    public static PaymentAttemptCreationResult Replayed(PaymentAttemptView attempt) => new(PaymentAttemptCreationStatus.Replayed, attempt, null);

    public static PaymentAttemptCreationResult PriceChanged(PriceQuoteDto quote, PaymentQuote amounts) =>
        new(PaymentAttemptCreationStatus.PriceChanged, null, "The price changed since it was shown.", quote, amounts);
}

public enum PaymentAttemptReadStatus
{
    Found,
    NotFound
}

/// <summary>The attempt for its owner and, only while a session can still be paid, the checkout link (rebuilt, never stored; null otherwise). <c>ServerTimeUtc</c> is the instant <see cref="PaymentAttemptSessionRead"/> judged the expiry at.</summary>
public sealed record PaymentAttemptReadResult(PaymentAttemptReadStatus Status, PaymentAttemptView? Attempt, string? CheckoutUrl = null, DateTimeOffset? ServerTimeUtc = null)
{
    public static PaymentAttemptReadResult NotFound { get; } = new(PaymentAttemptReadStatus.NotFound, null);
}

/// <summary>A normalized, owner-resolved request: exactly one of <see cref="CustomerAccountId"/> and <see cref="GuestAccessTokenHash"/> is set; <see cref="EmailKey"/> is the e-mail lower-cased, for the quota only.</summary>
public sealed record PreparedPaymentAttempt(
    PaymentAttemptRequest Request,
    Guid? CustomerAccountId,
    string? GuestAccessTokenHash,
    string ScopeHash,
    string KeyHash,
    string RequestFingerprint,
    string EmailKey);

public enum PaymentSessionRecordStatus
{
    /// <summary>The reference is the stored one now (kept as it was, or stored for the first time).</summary>
    Recorded,

    /// <summary>PR17A8B: the attempt is bound to a merchant and the gateway reported none or another one: nothing was stored and the row is as it was.</summary>
    MerchantMismatch,

    /// <summary>Another session (reference, link or date) was stored first and is kept; the one offered was not stored.</summary>
    ReferenceConflict,
    NotFound
}

/// <summary>Tx C1's answer: what the row says after the step, whatever the step changed. The caller decides from it what the guest may be told.</summary>
public sealed record PaymentSessionRecordResult(PaymentSessionRecordStatus Status, PaymentAttemptView? Attempt);

public interface IPaymentAttemptStore
{
    Task<PaymentAttemptCreationResult> CreateAsync(PreparedPaymentAttempt request, CancellationToken cancellationToken);

    /// <summary>
    /// Tx C1: one short READ COMMITTED transaction under the attempt's own lock that keeps the gateway's session reference (once; the same one again changes nothing) and, only while the attempt is still Initiated and unexpired, moves it to AwaitingPayment.
    /// An Initiated attempt found at or after its expiry becomes Expired (the hold is not touched) and still keeps the reference; an attempt that has moved on (Confirmed, NeedsReview, …) keeps its status.
    /// <paramref name="link"/> (PR17A4) is the stored link and its date of a gateway that issues one; it is written with the reference in the same step, the first valid commit wins, and a later offer of another reference, link or date changes nothing (<see cref="PaymentSessionRecordStatus.ReferenceConflict"/>).
    /// </summary>
    /// <param name="providerMerchant">
    /// PR17A8B: the merchant the gateway reports it used. An attempt bound to a merchant at creation stores a session only when this equals the bound one exactly (ordinal), else <see cref="PaymentSessionRecordStatus.MerchantMismatch"/> and nothing changes; this step never binds a merchant
    /// and ignores the value for an attempt that has none.
    /// </param>
    Task<PaymentSessionRecordResult> RecordSessionAsync(Guid attemptId, string providerSessionRef, StoredCheckoutLink? link, CancellationToken cancellationToken, string? providerMerchant = null);

    Task<PaymentAttemptReadResult> ReadAsync(Guid attemptId, Guid? customerAccountId, string? guestAccessTokenHash, CancellationToken cancellationToken);

    /// <summary>R16-01A: the read of a verified guest binding, not of a bare id: the row must be guest-owned, inside the guest window, and end it at exactly <paramref name="readDeadlineUnixSeconds"/>.</summary>
    Task<PaymentAttemptReadResult> ReadGuestBoundAsync(Guid attemptId, long readDeadlineUnixSeconds, CancellationToken cancellationToken);
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A8B: the merchant that may issue a NEW payment link for one provider at one Property, from the server's own configuration and never from a request. Null or blank means none (no basis, or the merchant may not issue). It is asked inside Tx A, after the replay lookup
/// and only for a new attempt, so it must read configuration already in memory or in the same database and make no network call. Nothing registers one at runtime; a test host does. Apart from <see cref="IPaymentExpectedMerchants"/> on purpose: that one answers what a charge is compared with
/// and is registered for workers, so reusing it would turn binding on wherever a verifier is wired.
/// </summary>
public interface IPaymentIssuingMerchants
{
    Task<string?> FindAsync(string provider, Guid propertyId, CancellationToken cancellationToken);
}

public interface IPaymentAttemptCreation
{
    /// <summary><paramref name="clientAddress"/> (PR17A5) is the connection address from the edge, used only by a provider that signs it into its link; it is not part of the request, its fingerprint or anything stored.</summary>
    Task<PaymentAttemptCreationResult> CreateAsync(string? idempotencyKey, string? guestAttemptToken, PaymentAttemptRequest request, CancellationToken cancellationToken, System.Net.IPAddress? clientAddress = null);
}

public interface IPaymentAttemptRead
{
    Task<PaymentAttemptReadResult> GetAsync(Guid attemptId, string? guestAttemptToken, CancellationToken cancellationToken);
}

/// <summary>The rules that need no database: the key, the D10 guest token, the owner scope and the canonical fingerprint.</summary>
public static class PaymentAttemptSecurity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>One UUID in its lower-case canonical form (the 36-character "D" form), not empty.</summary>
    public static bool IsValidKey(string? key) =>
        Guid.TryParseExact(key, "D", out var parsed) && parsed != Guid.Empty && string.Equals(key, parsed.ToString("D"), StringComparison.Ordinal);

    /// <summary>
    /// D10: 32 random bytes as base64url without padding, <b>canonical</b>: the shared validator accepts a 43-character text whose last character carries non-zero unused bits (it decodes to the same bytes), so the text is also re-encoded
    /// and must be the very input. The hash is the shared SHA-256 hex of the raw text; the raw token is never kept.
    /// </summary>
    public static bool TryHashToken(string? rawToken, out string tokenHash)
    {
        tokenHash = string.Empty;
        if (!BookingAccessTokenValidator.TryHash(rawToken, out var hash))
        {
            return false;
        }

        // The validator accepted the characters and the 32 decoded bytes; the text must also be what those bytes encode to (43 characters, no padding).
        var bytes = Convert.FromBase64String(rawToken!.Replace('-', '+').Replace('_', '/') + "=");
        var canonical = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (bytes.Length != 32 || !string.Equals(canonical, rawToken, StringComparison.Ordinal))
        {
            return false;
        }

        tokenHash = hash;
        return true;
    }

    public static string ScopeHash(Guid propertyId, string ownerScope) => BookingHoldRequestSecurity.Sha256Hex($"payment:v1:{propertyId:D}:{ownerScope}");

    public static string KeyHash(string idempotencyKey) => BookingHoldRequestSecurity.Sha256Hex($"payment:v1:key:{idempotencyKey}");

    /// <summary>Its own version, so it never equals a Hold's or a Direct request's. Every meaningful input, length-prefixed: the booking request, the contact snapshot, the owner, the option and both expected amounts.</summary>
    public static string Fingerprint(PaymentAttemptRequest normalized, string ownerScope)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "thebha-payment-attempt-request:v1");
        Append(hash, normalized.PropertyId.ToString("D"));
        Append(hash, normalized.RoomTypeId.ToString("D"));
        Append(hash, normalized.RatePlanId.ToString("D"));
        Append(hash, normalized.CheckIn.ToString("yyyy-MM-dd", culture));
        Append(hash, normalized.CheckOut.ToString("yyyy-MM-dd", culture));
        Append(hash, normalized.Adults.ToString(culture));
        Append(hash, normalized.Children.ToString(culture));
        Append(hash, normalized.Rooms.ToString(culture));
        Append(hash, normalized.FullName!);
        Append(hash, normalized.Email!);
        Append(hash, normalized.Phone!);
        Append(hash, ownerScope);
        Append(hash, normalized.Option.ToString());
        Append(hash, normalized.ExpectedTotalAmount.ToString(culture));
        Append(hash, normalized.ExpectedPayableAmount.ToString(culture));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR15B2. Validates and normalizes a request with the rules the Hold and Direct routes use, resolves who owns the attempt, and hands the store everything needed to find a replay. A valid customer session owns the attempt by its
/// account id and a guest token with it is refused (never merged); without a session the guest owns it by a client-generated token (D10) whose hash alone is kept.
/// </summary>
public sealed class PaymentAttemptCreation(ICurrentCustomer currentCustomer, IPaymentAttemptStore store) : IPaymentAttemptCreation
{
    public async Task<PaymentAttemptCreationResult> CreateAsync(string? idempotencyKey, string? guestAttemptToken, PaymentAttemptRequest request, CancellationToken cancellationToken, System.Net.IPAddress? clientAddress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PaymentAttemptSecurity.IsValidKey(idempotencyKey))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, "Idempotency-Key must be one lower-case UUID.");
        }

        if (!Enum.IsDefined(request.Option))
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, "option is invalid.");
        }

        if (request.ExpectedTotalAmount <= 0 || request.ExpectedTotalAmount > PaymentAmountRules.MaxTotalAmount ||
            request.ExpectedPayableAmount <= 0 || request.ExpectedPayableAmount > PaymentAmountRules.MaxTotalAmount)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, "expected amounts must be whole đồng above zero and inside the supported range.");
        }

        var requestError = BookingHoldRequestSecurity.TryNormalizeRequest(
            new CreateBookingHoldRequest(
                request.PropertyId, request.RoomTypeId, request.RatePlanId, request.CheckIn, request.CheckOut, request.Adults, request.Children, request.Rooms,
                request.FullName, request.Email, request.Phone),
            out var normalizedBooking);
        if (requestError is not null)
        {
            return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, requestError);
        }

        Guid? customerAccountId = null;
        string? guestAccessTokenHash = null;
        string ownerScope;
        if (currentCustomer.IsAuthenticated)
        {
            if (currentCustomer.CustomerAccountId is not { } resolvedId || resolvedId == Guid.Empty)
            {
                return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Unauthorized, "A valid customer session is required.");
            }

            if (!string.IsNullOrEmpty(guestAttemptToken))
            {
                return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.Invalid, "A guest token cannot be sent together with a customer session.");
            }

            customerAccountId = resolvedId;
            ownerScope = $"customer:{resolvedId:D}";
        }
        else
        {
            if (string.IsNullOrEmpty(guestAttemptToken))
            {
                return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.CredentialInvalid, "A customer session or a guest token is required.");
            }

            if (!PaymentAttemptSecurity.TryHashToken(guestAttemptToken, out var tokenHash))
            {
                return PaymentAttemptCreationResult.Of(PaymentAttemptCreationStatus.CredentialInvalid, "The supplied guest token is malformed.");
            }

            guestAccessTokenHash = tokenHash;
            ownerScope = $"guest:{tokenHash}";
        }

        var normalized = request with
        {
            FullName = normalizedBooking.FullName,
            Email = normalizedBooking.Email,
            Phone = normalizedBooking.Phone
        };
        return await store.CreateAsync(
            new PreparedPaymentAttempt(
                normalized,
                customerAccountId,
                guestAccessTokenHash,
                PaymentAttemptSecurity.ScopeHash(normalized.PropertyId, ownerScope),
                PaymentAttemptSecurity.KeyHash(idempotencyKey!),
                PaymentAttemptSecurity.Fingerprint(normalized, ownerScope),
                normalized.Email!.ToLowerInvariant()),
            cancellationToken);
    }
}

/// <summary>Reads one attempt for its owner only. Any credential problem is the same answer as an attempt that does not exist.</summary>
public sealed class PaymentAttemptRead(ICurrentCustomer currentCustomer, IPaymentAttemptStore store) : IPaymentAttemptRead
{
    public Task<PaymentAttemptReadResult> GetAsync(Guid attemptId, string? guestAttemptToken, CancellationToken cancellationToken)
    {
        if (attemptId == Guid.Empty)
        {
            return Task.FromResult(PaymentAttemptReadResult.NotFound);
        }

        if (currentCustomer.IsAuthenticated)
        {
            return currentCustomer.CustomerAccountId is { } id && id != Guid.Empty && string.IsNullOrEmpty(guestAttemptToken)
                ? store.ReadAsync(attemptId, id, null, cancellationToken)
                : Task.FromResult(PaymentAttemptReadResult.NotFound);
        }

        return PaymentAttemptSecurity.TryHashToken(guestAttemptToken, out var tokenHash)
            ? store.ReadAsync(attemptId, null, tokenHash, cancellationToken)
            : Task.FromResult(PaymentAttemptReadResult.NotFound);
    }
}

/// <summary>R16-01A: the read a verified guest binding allows, for its one attempt. Built only after the binding was validated; never registered.</summary>
public sealed class PaymentAttemptBoundRead(IPaymentAttemptStore store, Guid boundAttemptId, long readDeadlineUnixSeconds) : IPaymentAttemptRead
{
    public Task<PaymentAttemptReadResult> GetAsync(Guid attemptId, string? guestAttemptToken, CancellationToken cancellationToken) =>
        attemptId == boundAttemptId && guestAttemptToken is null
            ? store.ReadGuestBoundAsync(attemptId, readDeadlineUnixSeconds, cancellationToken)
            : Task.FromResult(PaymentAttemptReadResult.NotFound);
}
