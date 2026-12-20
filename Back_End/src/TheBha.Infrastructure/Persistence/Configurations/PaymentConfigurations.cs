using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;

namespace TheBha.Infrastructure.Persistence.Configurations;

internal static class PaymentSql
{
    public const string NoUuid = "'00000000-0000-0000-0000-000000000000'::uuid";
    public const string Hash = "'^[0-9a-f]{64}$'";
}

/// <summary>
/// BHA-CHECKOUT-001-PR14 (S2 §4.2): the three payment tables. Additive: the foreign keys are declared from these tables' side and point at keys that already exist (InventoryHolds and Reservations by (PropertyId, Id)), so no existing
/// configuration changes. What the database refuses is listed per table in the CHECK names; what only a locked transaction can keep (a charge's reserved total equals its open refunds, one attempt per hold being created in the same transaction,
/// the hold of an attempt having no CustomerAccountId, a refund not exceeding what the folio holds) is deliberately not here.
/// </summary>
internal sealed class PaymentAttemptConfiguration : IEntityTypeConfiguration<PaymentAttempt>
{
    public void Configure(EntityTypeBuilder<PaymentAttempt> builder)
    {
        builder.ToTable("PaymentAttempts", table =>
        {
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Ids",
                $"\"Id\" <> {PaymentSql.NoUuid} AND \"PropertyId\" <> {PaymentSql.NoUuid} AND \"HoldId\" <> {PaymentSql.NoUuid} AND (\"ReservationId\" IS NULL OR \"ReservationId\" <> {PaymentSql.NoUuid}) AND (\"CustomerAccountId\" IS NULL OR \"CustomerAccountId\" <> {PaymentSql.NoUuid})");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Hashes",
                $"\"ScopeHash\" ~ {PaymentSql.Hash} AND \"KeyHash\" ~ {PaymentSql.Hash} AND \"RequestFingerprint\" ~ {PaymentSql.Hash} AND (\"GuestAccessTokenHash\" IS NULL OR \"GuestAccessTokenHash\" ~ {PaymentSql.Hash})");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Ownership",
                "(\"CustomerAccountId\" IS NOT NULL AND \"GuestAccessTokenHash\" IS NULL) OR (\"CustomerAccountId\" IS NULL AND \"GuestAccessTokenHash\" IS NOT NULL)");
            table.HasCheckConstraint("CK_PaymentAttempts_Option", "\"Option\" IN ('Full', 'Deposit30')");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Status",
                "\"Status\" IN ('Initiated', 'AwaitingPayment', 'Confirmed', 'Expired', 'Cancelled', 'Failed', 'NeedsReview')");
            table.HasCheckConstraint("CK_PaymentAttempts_Currency", "\"CurrencyCode\" = 'VND'");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Amounts",
                $"\"PayableAmount\" > 0 AND \"PayableAmount\" <= \"TotalAmount\" AND \"TotalAmount\" <= {PaymentAmountRules.MaxTotalAmount}");
            // Rule set 1 (D1 + D3): Full collects the total; Deposit30 collects min(total, ceil(30% of total)). The database holds the server's formula and accepts only version 1 (a later rule set needs its own migration), so no row can carry an amount the server did not decide.
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Rules",
                "\"RulesVersion\" = 1 AND \"PayableAmount\" = CASE \"Option\" WHEN 'Full' THEN \"TotalAmount\" ELSE LEAST(\"TotalAmount\", (\"TotalAmount\" * 30 + 99) / 100) END");
            table.HasCheckConstraint("CK_PaymentAttempts_Reservation", "(\"Status\" = 'Confirmed') = (\"ReservationId\" IS NOT NULL)");
            table.HasCheckConstraint("CK_PaymentAttempts_Session", "\"Status\" <> 'AwaitingPayment' OR \"ProviderSessionRef\" IS NOT NULL");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Provider",
                "btrim(\"Provider\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ProviderSessionRef\" IS NULL OR btrim(\"ProviderSessionRef\") <> '')");
            // PR17A8B: a bound merchant is a non-blank identifier; null stays valid for every older row and every provider that binds none.
            table.HasCheckConstraint("CK_PaymentAttempts_ProviderMerchant", "\"ProviderMerchant\" IS NULL OR btrim(\"ProviderMerchant\") <> ''");
            // PR17A4: a stored link and its transaction date come together, with a session reference; the date is 14 digits that spell a month, day and time of day.
            table.HasCheckConstraint(
                "CK_PaymentAttempts_StoredLink",
                "(\"CheckoutUrl\" IS NULL) = (\"CheckoutTransactionDate\" IS NULL) AND (\"CheckoutUrl\" IS NULL OR (\"ProviderSessionRef\" IS NOT NULL AND btrim(\"CheckoutUrl\") <> '' AND \"CheckoutTransactionDate\" ~ '^[0-9]{4}(0[1-9]|1[0-2])(0[1-9]|[12][0-9]|3[01])([01][0-9]|2[0-3])[0-5][0-9][0-5][0-9]$'))");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Observed",
                "(\"ObservedPaidTotal\" IS NULL) = (\"ObservedAtUtc\" IS NULL) AND (\"ObservedPaidTotal\" IS NULL OR \"ObservedPaidTotal\" > 0)");
            table.HasCheckConstraint(
                "CK_PaymentAttempts_Times",
                "\"ExpiresAtUtc\" = \"CreatedAtUtc\" + INTERVAL '15 minutes' AND \"UpdatedAtUtc\" >= \"CreatedAtUtc\" AND \"Version\" >= 0");
        });

        builder.HasKey(attempt => attempt.Id);
        builder.Property(attempt => attempt.GuestAccessTokenHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength();
        builder.Property(attempt => attempt.ScopeHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(attempt => attempt.KeyHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(attempt => attempt.RequestFingerprint).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(attempt => attempt.Option).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(attempt => attempt.CurrencyCode).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(attempt => attempt.TotalAmount).HasColumnType("bigint");
        builder.Property(attempt => attempt.PayableAmount).HasColumnType("bigint");
        builder.Property(attempt => attempt.Provider).HasMaxLength(PaymentFieldLimits.Provider).IsRequired();
        builder.Property(attempt => attempt.ProviderReference).HasMaxLength(PaymentFieldLimits.ProviderReference).IsRequired();
        builder.Property(attempt => attempt.ProviderMerchant).HasMaxLength(PaymentChargeEvidence.MaxMerchantLength);
        builder.Property(attempt => attempt.ProviderSessionRef).HasMaxLength(PaymentFieldLimits.ProviderSessionRef);
        builder.Property(attempt => attempt.CheckoutUrl).HasMaxLength(PaymentFieldLimits.CheckoutUrl);
        builder.Property(attempt => attempt.CheckoutTransactionDate).HasMaxLength(PaymentFieldLimits.CheckoutTransactionDate).IsFixedLength();
        builder.Property(attempt => attempt.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(attempt => attempt.ObservedPaidTotal).HasColumnType("bigint");
        builder.Property(attempt => attempt.ObservedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(attempt => attempt.ExpiresAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(attempt => attempt.CreatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(attempt => attempt.UpdatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(attempt => attempt.Version).IsConcurrencyToken();

        builder.HasIndex(attempt => new { attempt.ScopeHash, attempt.KeyHash }).IsUnique();
        builder.HasIndex(attempt => attempt.HoldId).IsUnique(); // H1: one hold, one attempt
        builder.HasIndex(attempt => attempt.ReservationId).IsUnique();
        builder.HasIndex(attempt => new { attempt.Provider, attempt.ProviderReference }).IsUnique();

        // BHA-CHECKOUT-001 reconciliation candidate index: PaymentReconciliationCandidateReader reads the attempts of these five statuses inside a window of ExpiresAtUtc, oldest first, as keyset pages ordered by (ExpiresAtUtc, Id). Without an index every page scans the table. The list must stay the
        // reader's own IN list, spelled the same way (PostgreSQL proves the reader's WHERE implies this predicate only while it does); a change to that list needs a migration here too.
        builder.HasIndex(attempt => new { attempt.ExpiresAtUtc, attempt.Id })
            .HasDatabaseName("IX_PaymentAttempts_ExpiresAtUtc_Id_Candidates")
            .HasFilter("\"Status\" IN ('Initiated', 'AwaitingPayment', 'Expired', 'Cancelled', 'Failed')");

        builder.HasOne<Property>()
            .WithMany()
            .HasForeignKey(attempt => attempt.PropertyId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<InventoryHold>()
            .WithMany()
            .HasForeignKey(attempt => new { attempt.PropertyId, attempt.HoldId })
            .HasPrincipalKey(hold => new { hold.PropertyId, hold.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Reservation>()
            .WithMany()
            .HasForeignKey(attempt => new { attempt.PropertyId, attempt.ReservationId })
            .HasPrincipalKey(reservation => new { reservation.PropertyId, reservation.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CustomerAccount>()
            .WithMany()
            .HasForeignKey(attempt => attempt.CustomerAccountId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentTransactionConfiguration : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> builder)
    {
        builder.ToTable("PaymentTransactions", table =>
        {
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Ids",
                $"\"Id\" <> {PaymentSql.NoUuid} AND (\"AttemptId\" IS NULL OR \"AttemptId\" <> {PaymentSql.NoUuid}) AND (\"OriginalTransactionId\" IS NULL OR \"OriginalTransactionId\" <> {PaymentSql.NoUuid}) AND (\"FolioEntryId\" IS NULL OR \"FolioEntryId\" <> {PaymentSql.NoUuid}) AND \"OriginalTransactionId\" IS DISTINCT FROM \"Id\"");
            table.HasCheckConstraint("CK_PaymentTransactions_Kind", "\"Kind\" IN ('Charge', 'Refund')");
            table.HasCheckConstraint("CK_PaymentTransactions_Currency", "\"CurrencyCode\" = 'VND'");
            table.HasCheckConstraint("CK_PaymentTransactions_Amount", $"\"Amount\" > 0 AND \"Amount\" <= {PaymentAmountRules.MaxTotalAmount}");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Provider",
                "btrim(\"Provider\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ProviderTransactionId\" IS NULL OR btrim(\"ProviderTransactionId\") <> '')");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Disposition",
                "\"Disposition\" IN ('Pending', 'Applicable', 'Applied', 'UnderReview', 'Failed')");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_RefundStatus",
                "\"RefundStatus\" IN ('Requested', 'Submitted', 'Succeeded', 'Failed', 'Cancelled')");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_ReviewReasonSet",
                "\"ReviewReason\" IN ('AttemptTerminal', 'SecondCharge', 'Mismatch', 'UnknownReference', 'NoStockLate', 'OutsideWindow', 'RefundMismatch', 'StopSell', 'CheckInPassed', 'InconsistentHold', 'SnapshotMismatch', 'PaidAtOutOfRange', 'WaitExpired')");
            // PR16J: what a pending charge waits for. Only a charge carries one, only while Pending or held for WaitExpired (which cannot exist without it).
            table.HasCheckConstraint(
                "CK_PaymentTransactions_WaitReasonSet",
                "\"WaitReason\" IN ('GatewayTimeMissing', 'HoldValidStockShort', 'PropertyInactive', 'RoomTypeInactive')");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Wait",
                "(\"WaitReason\" IS NULL OR (\"Kind\" = 'Charge' AND (\"Disposition\" = 'Pending' OR (\"Disposition\" = 'UnderReview' AND \"ReviewReason\" = 'WaitExpired')))) AND (\"ReviewReason\" IS DISTINCT FROM 'WaitExpired' OR \"WaitReason\" IS NOT NULL)");
            // A charge has the gateway's transaction id, a disposition and both totals, and nothing of a refund; a refund is the reverse and always points at a charge (OriginalKind, tested explicitly as NOT NULL and Charge, makes the composite foreign key refuse a refund as its target and cannot be skipped by a NULL).
            table.HasCheckConstraint(
                "CK_PaymentTransactions_ChargeShape",
                "\"Kind\" <> 'Charge' OR (\"ProviderTransactionId\" IS NOT NULL AND \"Disposition\" IS NOT NULL AND \"RefundReservedTotal\" IS NOT NULL AND \"RefundedTotal\" IS NOT NULL AND \"RefundStatus\" IS NULL AND \"RefundRequestKey\" IS NULL AND \"RequestFingerprint\" IS NULL AND \"OriginalTransactionId\" IS NULL AND \"OriginalKind\" IS NULL)");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_RefundShape",
                "\"Kind\" <> 'Refund' OR (\"RefundStatus\" IS NOT NULL AND \"RefundRequestKey\" IS NOT NULL AND btrim(\"RefundRequestKey\") <> '' AND \"RequestFingerprint\" IS NOT NULL AND \"OriginalTransactionId\" IS NOT NULL AND \"OriginalKind\" IS NOT NULL AND \"OriginalKind\" = 'Charge' AND \"Disposition\" IS NULL AND \"AttemptId\" IS NULL AND \"FolioEntryId\" IS NULL AND \"RefundReservedTotal\" IS NULL AND \"RefundedTotal\" IS NULL)");
            table.HasCheckConstraint("CK_PaymentTransactions_Fingerprint", $"\"RequestFingerprint\" IS NULL OR \"RequestFingerprint\" ~ {PaymentSql.Hash}");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_RefundTotals",
                "\"RefundedTotal\" IS NULL OR (\"RefundedTotal\" >= 0 AND \"RefundedTotal\" <= \"RefundReservedTotal\" AND \"RefundReservedTotal\" <= \"Amount\")");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Applied",
                "(\"Disposition\" IS NOT DISTINCT FROM 'Applied') = (\"FolioEntryId\" IS NOT NULL) AND (\"Disposition\" IS DISTINCT FROM 'Applied' OR \"AttemptId\" IS NOT NULL)");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Review",
                "(\"Kind\" <> 'Charge' OR ((\"Disposition\" = 'UnderReview') = (\"ReviewReason\" IS NOT NULL) AND \"ReviewReason\" IS DISTINCT FROM 'RefundMismatch')) AND (\"Kind\" <> 'Refund' OR \"ReviewReason\" IS NULL OR (\"ReviewReason\" = 'RefundMismatch' AND \"RefundStatus\" = 'Submitted'))");
            table.HasCheckConstraint(
                "CK_PaymentTransactions_Verified",
                "(\"Disposition\" IS NULL OR \"Disposition\" NOT IN ('Applicable', 'Applied', 'UnderReview') OR \"VerifiedAtUtc\" IS NOT NULL) AND (\"RefundStatus\" IS DISTINCT FROM 'Succeeded' OR \"VerifiedAtUtc\" IS NOT NULL)");
            table.HasCheckConstraint("CK_PaymentTransactions_Times", "\"UpdatedAtUtc\" >= \"CreatedAtUtc\" AND \"Version\" >= 0");
        });

        builder.HasKey(transaction => transaction.Id);
        builder.HasAlternateKey(transaction => new { transaction.Id, transaction.Kind });
        builder.Property(transaction => transaction.Provider).HasMaxLength(PaymentFieldLimits.Provider).IsRequired();
        builder.Property(transaction => transaction.ProviderReference).HasMaxLength(PaymentFieldLimits.ProviderReference).IsRequired();
        builder.Property(transaction => transaction.Kind).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(transaction => transaction.OriginalKind).HasConversion<string>().HasMaxLength(10);
        builder.Property(transaction => transaction.Amount).HasColumnType("bigint");
        builder.Property(transaction => transaction.CurrencyCode).HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property(transaction => transaction.ProviderTransactionId).HasMaxLength(PaymentFieldLimits.ProviderTransactionId);
        builder.Property(transaction => transaction.ReviewReason).HasConversion<string>().HasMaxLength(20);
        builder.Property(transaction => transaction.VerifiedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(transaction => transaction.Disposition).HasConversion<string>().HasMaxLength(20);
        builder.Property(transaction => transaction.WaitReason).HasConversion<string>().HasMaxLength(20);
        builder.Property(transaction => transaction.RefundReservedTotal).HasColumnType("bigint");
        builder.Property(transaction => transaction.RefundedTotal).HasColumnType("bigint");
        builder.Property(transaction => transaction.RefundStatus).HasConversion<string>().HasMaxLength(20);
        builder.Property(transaction => transaction.RefundRequestKey).HasMaxLength(PaymentFieldLimits.RefundRequestKey);
        builder.Property(transaction => transaction.RequestFingerprint).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength();
        builder.Property(transaction => transaction.CreatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(transaction => transaction.UpdatedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(transaction => transaction.Version).IsConcurrencyToken();

        // One money amount, one Charge row: the gateway's own transaction id is the identity (S2 §4.2). Refund rows are unique by the request key.
        builder.HasIndex(transaction => new { transaction.Provider, transaction.ProviderTransactionId, transaction.Kind })
            .IsUnique()
            .HasFilter("\"ProviderTransactionId\" IS NOT NULL");
        builder.HasIndex(transaction => transaction.RefundRequestKey).IsUnique();
        builder.HasIndex(transaction => transaction.FolioEntryId).IsUnique();
        builder.HasIndex(transaction => transaction.AttemptId);

        builder.HasOne<PaymentAttempt>()
            .WithMany()
            .HasForeignKey(transaction => transaction.AttemptId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PaymentTransaction>()
            .WithMany()
            .HasForeignKey(transaction => new { transaction.OriginalTransactionId, transaction.OriginalKind })
            .HasPrincipalKey(transaction => new { transaction.Id, transaction.Kind })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<FolioEntry>()
            .WithMany()
            .HasForeignKey(transaction => transaction.FolioEntryId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentProviderEventConfiguration : IEntityTypeConfiguration<PaymentProviderEvent>
{
    public void Configure(EntityTypeBuilder<PaymentProviderEvent> builder)
    {
        builder.ToTable("PaymentProviderEvents", table =>
        {
            table.HasCheckConstraint(
                "CK_PaymentProviderEvents_Ids",
                $"\"Id\" <> {PaymentSql.NoUuid} AND (\"AttemptId\" IS NULL OR \"AttemptId\" <> {PaymentSql.NoUuid})");
            table.HasCheckConstraint(
                "CK_PaymentProviderEvents_Text",
                "btrim(\"Provider\") <> '' AND btrim(\"ProviderEventId\") <> '' AND \"PayloadHash\" ~ " + PaymentSql.Hash);
            table.HasCheckConstraint(
                "CK_PaymentProviderEvents_Reference",
                "\"ProviderReference\" IS NULL OR (\"ProviderReference\" <> '' AND \"ProviderReference\" = btrim(\"ProviderReference\"))");
            table.HasCheckConstraint(
                "CK_PaymentProviderEvents_Source",
                "\"Source\" IS NULL OR \"Source\" IN ('VnpayAuthenticatedIpn')");
            table.HasCheckConstraint(
                "CK_PaymentProviderEvents_Status",
                "\"ProcessingStatus\" IN ('Received', 'Processed', 'Ignored', 'Rejected') AND (\"SignatureValid\" OR \"ProcessingStatus\" = 'Rejected')");
        });

        builder.HasKey(providerEvent => providerEvent.Id);
        builder.Property(providerEvent => providerEvent.Provider).HasMaxLength(PaymentFieldLimits.Provider).IsRequired();
        builder.Property(providerEvent => providerEvent.ProviderEventId).HasMaxLength(PaymentFieldLimits.ProviderEventId).IsRequired();
        builder.Property(providerEvent => providerEvent.ReceivedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(providerEvent => providerEvent.PayloadHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(providerEvent => providerEvent.ProviderReference).HasMaxLength(PaymentFieldLimits.ProviderReference);
        builder.Property(providerEvent => providerEvent.ProcessingStatus).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(providerEvent => providerEvent.Source).HasConversion<string>().HasMaxLength(32);

        builder.HasIndex(providerEvent => new { providerEvent.Provider, providerEvent.ProviderEventId }).IsUnique();
        builder.HasIndex(providerEvent => providerEvent.AttemptId);

        // PR16B: the inbox sweep reads only authenticated rows still Received, in (ReceivedAtUtc, Id) order; a partial index keeps that scan as small as the unprocessed backlog.
        builder.HasIndex(providerEvent => new { providerEvent.ReceivedAtUtc, providerEvent.Id })
            .HasDatabaseName("IX_PaymentProviderEvents_ReceivedAtUtc_Id_Received")
            .HasFilter("\"ProcessingStatus\" = 'Received' AND \"SignatureValid\"");

        builder.HasOne<PaymentAttempt>()
            .WithMany()
            .HasForeignKey(providerEvent => providerEvent.AttemptId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentChargeEvidenceConfiguration : IEntityTypeConfiguration<PaymentChargeEvidence>
{
    public void Configure(EntityTypeBuilder<PaymentChargeEvidence> builder)
    {
        builder.ToTable("PaymentChargeEvidence", table =>
        {
            table.HasCheckConstraint("CK_PaymentChargeEvidence_Ids", $"\"Id\" <> {PaymentSql.NoUuid}");
            table.HasCheckConstraint(
                "CK_PaymentChargeEvidence_Text",
                "btrim(\"Provider\") <> '' AND btrim(\"ProviderTransactionId\") <> '' AND btrim(\"ProviderReference\") <> '' AND (\"ReportedCurrency\" IS NULL OR char_length(\"ReportedCurrency\") >= 1) AND (\"ReportedMerchant\" IS NULL OR char_length(\"ReportedMerchant\") >= 1)");
            table.HasCheckConstraint("CK_PaymentChargeEvidence_Review", "\"ReviewReasons\" >= 0 AND \"ReviewReasons\" <= 63");
            // A value is NULL exactly when its Unrecordable flag (16 currency, 32 merchant) says it could not be stored: the flag is the only trace of what was dropped.
            table.HasCheckConstraint(
                "CK_PaymentChargeEvidence_Unrecordable",
                "(\"ReportedCurrency\" IS NULL) = ((\"ReviewReasons\" & 16) <> 0) AND (\"ReportedMerchant\" IS NULL) = ((\"ReviewReasons\" & 32) <> 0)");
            table.HasCheckConstraint("CK_PaymentChargeEvidence_Times", "\"ConflictObservedAtUtc\" IS NULL OR \"ConflictObservedAtUtc\" >= \"FirstObservedAtUtc\"");
        });

        builder.HasKey(evidence => evidence.Id);
        builder.Property(evidence => evidence.Provider).HasMaxLength(PaymentFieldLimits.Provider).IsRequired();
        builder.Property(evidence => evidence.ProviderTransactionId).HasMaxLength(PaymentFieldLimits.ProviderTransactionId).IsRequired();
        builder.Property(evidence => evidence.ProviderReference).HasMaxLength(PaymentFieldLimits.ProviderReference).IsRequired();
        builder.Property(evidence => evidence.ReportedAmount).HasColumnType("bigint");
        builder.Property(evidence => evidence.ReportedCurrency).HasMaxLength(PaymentChargeEvidence.MaxCurrencyLength);
        builder.Property(evidence => evidence.ReportedMerchant).HasMaxLength(PaymentChargeEvidence.MaxMerchantLength);
        builder.Property(evidence => evidence.ReviewReasons).HasConversion<int>();
        builder.Property(evidence => evidence.FirstObservedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(evidence => evidence.ConflictObservedAtUtc).HasColumnType("timestamp with time zone");
        builder.Property(evidence => evidence.ProviderPaidAtUtc).HasColumnType("timestamp with time zone");

        // One provider transaction, one piece of evidence: the provider's own transaction id is the identity, as for the Charge row it may become.
        builder.HasIndex(evidence => new { evidence.Provider, evidence.ProviderTransactionId }).IsUnique();
    }
}

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-2: the triage store of authentic IPN callbacks that did not match an attempt's merchant. Standalone on purpose: no foreign key (the reference may name no attempt), no status, no partial index, nothing a sweep could pick up. The database holds what the
/// verifier already proved about the seven fields (so a row can only be a callback that was accepted), that the event id is the evidence's own <c>ipn1:</c> plus the full digest, and that the relation is one of the three this table keeps.
/// </summary>
internal sealed class PaymentIpnObservationConfiguration : IEntityTypeConfiguration<PaymentIpnObservation>
{
    public void Configure(EntityTypeBuilder<PaymentIpnObservation> builder)
    {
        builder.ToTable("PaymentIpnObservations", table =>
        {
            table.HasCheckConstraint("CK_PaymentIpnObservations_Ids", $"\"Id\" <> {PaymentSql.NoUuid}");
            table.HasCheckConstraint(
                "CK_PaymentIpnObservations_Text",
                $"btrim(\"Provider\") <> '' AND \"PayloadHash\" ~ {PaymentSql.Hash} AND \"ProviderEventId\" = 'ipn1:' || \"PayloadHash\" AND \"ProviderReference\" <> '' AND \"ProviderReference\" = btrim(\"ProviderReference\") AND \"TmnCode\" ~ '^[A-Za-z0-9]+$'");
            table.HasCheckConstraint(
                "CK_PaymentIpnObservations_Fields",
                "\"AmountVnd\" > 0 AND \"ResponseCode\" ~ '^[0-9]{2}$' AND \"TransactionStatus\" ~ '^[0-9]{2}$' AND \"TransactionNo\" ~ '^[0-9]{1,15}$' AND (\"PayDate\" IS NULL OR \"PayDate\" ~ '^[0-9]{14}$')");
            table.HasCheckConstraint("CK_PaymentIpnObservations_Relation", "\"Relation\" IN ('NoAttempt', 'MerchantNotBound', 'MerchantMismatch')");
        });

        builder.HasKey(observation => observation.Id);
        builder.Property(observation => observation.Provider).HasMaxLength(PaymentFieldLimits.Provider).IsRequired();
        builder.Property(observation => observation.ProviderEventId).HasMaxLength(PaymentFieldLimits.ProviderEventId).IsRequired();
        builder.Property(observation => observation.PayloadHash).HasMaxLength(BookingFieldLimits.Sha256Hash).IsFixedLength().IsRequired();
        builder.Property(observation => observation.ProviderReference).HasMaxLength(PaymentFieldLimits.ProviderReference).IsRequired();
        builder.Property(observation => observation.TmnCode).HasMaxLength(PaymentChargeEvidence.MaxMerchantLength).IsRequired();
        builder.Property(observation => observation.AmountVnd).HasColumnType("bigint");
        builder.Property(observation => observation.ResponseCode).HasMaxLength(2).IsFixedLength().IsRequired();
        builder.Property(observation => observation.TransactionStatus).HasMaxLength(2).IsFixedLength().IsRequired();
        builder.Property(observation => observation.TransactionNo).HasMaxLength(PaymentIpnObservation.MaxTransactionNoLength).IsRequired();
        builder.Property(observation => observation.PayDate).HasMaxLength(PaymentIpnObservation.PayDateLength).IsFixedLength();
        builder.Property(observation => observation.Relation).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(observation => observation.ReceivedAtUtc).HasColumnType("timestamp with time zone");

        // The same key as the inbox, in this table: one authentic content, one observation. Never a TransactionNo key: a number of only zeros names no payment.
        builder.HasIndex(observation => new { observation.Provider, observation.ProviderEventId }).IsUnique();
    }
}
