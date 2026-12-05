using Microsoft.EntityFrameworkCore;
using Npgsql;
using TheBha.Domain.Bookings;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.ContentPack;
using TheBha.Infrastructure.Persistence;
using static TheBha.IntegrationTests.FolioTestSupport;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR14 P2: the same disposable-database harness for "AddOnlinePaymentFoundation" (migration 40): the real chain up to migration 39 with synthetic reservations. Up adds only three empty tables (every other catalog line, row and
/// index is as it was); the database itself refuses a hold or reservation of another Property, a second attempt for one hold or request, an amount the server did not decide, a charge or refund of the wrong shape, a refund that points at a refund,
/// more refunded than reserved or reserved than charged, and a notification that is not signed being processed. Down is refused while ANY of the three tables holds a row (each tested alone), also with a writer that has not committed, and succeeds on empty tables.
/// Nothing is deleted to make Down pass. What the database cannot see (a charge's reserved total equals its open refunds, the hold of an attempt having no CustomerAccountId, a refund within the folio's Payment) is asserted nowhere here: it belongs to the locked transactions of PR15–PR18.
/// </summary>
public sealed partial class ReservationCheckInMigrationTests
{
    private const string PaymentMigration = "20261204190533_AddOnlinePaymentFoundation";
    private static readonly string[] PaymentTables = ["PaymentAttempts", "PaymentTransactions", "PaymentProviderEvents"];
    private static readonly DateTimeOffset PaymentNow = DateTimeOffset.Parse("2026-12-05T03:00:00Z");
    private static string Hex(char c) => new(c, 64);

    /// <summary>The catalog one item per entry; a constraint definition PostgreSQL prints over several lines is one entry.</summary>
    private async Task<HashSet<string>> CatalogItemsAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT replace(item, E'\n', ' ') FROM (
                SELECT 'col|' || table_name || '|' || column_name || '|' || data_type || '|' || is_nullable AS item FROM information_schema.columns WHERE table_schema = 'public'
                UNION ALL SELECT 'con|' || conrelid::regclass::text || '|' || conname || '|' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = 'public'::regnamespace
                UNION ALL SELECT 'idx|' || indexdef FROM pg_indexes WHERE schemaname = 'public'
            ) s
            """, connection);
        var items = new HashSet<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) items.Add(reader.GetString(0));
        return items;
    }

    private async Task<string> ExistingTablesFingerprintAsync()
    {
        var parts = new List<string> { await ReservationSideFingerprintAsync() };
        foreach (var table in new[] { "InventoryHolds", "InventoryHoldItems", "InventoryHoldItemNights", "FolioEntries", "ReservationCreationRequests", "ReservationArrivalRequests", "Properties", "RoomTypes", "RatePlans", "AspNetUsers", "StaffAccounts" })
        {
            parts.Add(await ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text)), '') FROM "{table}" t"""));
        }

        return string.Join('|', parts);
    }

    /// <summary>An Active hold with no customer account (what an attempt's hold must be), 100 VND a night, one night, created at <see cref="PaymentNow"/>.</summary>
    private static async Task<InventoryHold> NewHoldAsync(TheBhaDbContext context, Guid propertyId)
    {
        var roomType = await context.RoomTypes.AsNoTracking().FirstAsync(type => type.PropertyId == propertyId);
        var ratePlan = await context.RatePlans.AsNoTracking().FirstAsync(plan => plan.PropertyId == propertyId);
        var hold = new InventoryHold(
            Guid.NewGuid(), propertyId, roomType.Id, 1, null, "Guest", "guest@example.com", "+84 900 000 000", new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 21), 1, 0, "VND", PaymentNow,
            Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '3'), Hex('d'), Hex('e'), [new NightlyCommitmentSnapshot(new DateOnly(2026, 12, 20), ratePlan.Id, 1_000m)]);
        context.InventoryHolds.Add(hold);
        await context.SaveChangesAsync();
        return hold;
    }

    private static async Task<PaymentAttempt> NewAttemptAsync(TheBhaDbContext context, InventoryHold hold, string key)
    {
        var attempt = new PaymentAttempt(Guid.NewGuid(), hold, PaymentOption.Deposit30, null, Hex('b'), Hex('5'), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))).ToLowerInvariant(), Hex('f'), "fake", $"ref-{key}", PaymentNow);
        context.PaymentAttempts.Add(attempt);
        await context.SaveChangesAsync();
        return attempt;
    }

    private static string Row(string table, Dictionary<string, string> defaults, params (string Column, string Sql)[] overrides)
    {
        var values = new Dictionary<string, string>(defaults);
        foreach (var (column, sql) in overrides) values[column] = sql;
        return $"""INSERT INTO "{table}" ({string.Join(',', values.Keys.Select(k => $"\"{k}\""))}) VALUES ({string.Join(',', values.Values)})""";
    }

    private static string Uid() => $"'{Guid.NewGuid()}'";
    private static string Txt(string value) => $"'{value}'";
    private const string At = "'2026-12-05 03:00:00+00'";

    private static string AttemptRow(Guid property, Guid hold, params (string, string)[] overrides) => Row("PaymentAttempts", new()
    {
        ["Id"] = Uid(), ["PropertyId"] = Txt(property.ToString()), ["HoldId"] = Txt(hold.ToString()), ["ReservationId"] = "NULL", ["CustomerAccountId"] = "NULL", ["GuestAccessTokenHash"] = Txt(Hex('b')),
        ["ScopeHash"] = Txt(Hex('5')), ["KeyHash"] = Txt(Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '6')), ["RequestFingerprint"] = Txt(Hex('f')), ["Option"] = "'Deposit30'", ["CurrencyCode"] = "'VND'",
        ["TotalAmount"] = "1000", ["PayableAmount"] = "300", ["RulesVersion"] = "1", ["Provider"] = "'fake'", ["ProviderReference"] = Txt($"r-{Guid.NewGuid():N}"), ["ProviderSessionRef"] = "NULL", ["Status"] = "'Initiated'",
        ["ObservedPaidTotal"] = "NULL", ["ObservedAtUtc"] = "NULL", ["ExpiresAtUtc"] = "'2026-12-05 03:15:00+00'", ["CreatedAtUtc"] = At, ["UpdatedAtUtc"] = At, ["Version"] = "0"
    }, overrides);

    private static string ChargeRow(params (string, string)[] overrides) => Row("PaymentTransactions", new()
    {
        ["Id"] = Uid(), ["Provider"] = "'fake'", ["ProviderReference"] = "'r-1'", ["Kind"] = "'Charge'", ["Amount"] = "1000", ["CurrencyCode"] = "'VND'", ["ProviderTransactionId"] = Txt($"t-{Guid.NewGuid():N}"),
        ["OriginalTransactionId"] = "NULL", ["OriginalKind"] = "NULL", ["ReviewReason"] = "NULL", ["VerifiedAtUtc"] = "NULL", ["AttemptId"] = "NULL", ["Disposition"] = "'Pending'", ["FolioEntryId"] = "NULL",
        ["RefundReservedTotal"] = "0", ["RefundedTotal"] = "0", ["RefundStatus"] = "NULL", ["RefundRequestKey"] = "NULL", ["RequestFingerprint"] = "NULL", ["CreatedAtUtc"] = At, ["UpdatedAtUtc"] = At, ["Version"] = "0"
    }, overrides);

    private static string RefundRow(Guid original, string originalKind = "Charge", params (string, string)[] overrides) => Row("PaymentTransactions", new()
    {
        ["Id"] = Uid(), ["Provider"] = "'fake'", ["ProviderReference"] = "'r-1'", ["Kind"] = "'Refund'", ["Amount"] = "400", ["CurrencyCode"] = "'VND'", ["ProviderTransactionId"] = "NULL",
        ["OriginalTransactionId"] = Txt(original.ToString()), ["OriginalKind"] = Txt(originalKind), ["ReviewReason"] = "NULL", ["VerifiedAtUtc"] = "NULL", ["AttemptId"] = "NULL", ["Disposition"] = "NULL", ["FolioEntryId"] = "NULL",
        ["RefundReservedTotal"] = "NULL", ["RefundedTotal"] = "NULL", ["RefundStatus"] = "'Requested'", ["RefundRequestKey"] = Txt($"k-{Guid.NewGuid():N}"), ["RequestFingerprint"] = Txt(Hex('a')), ["CreatedAtUtc"] = At, ["UpdatedAtUtc"] = At, ["Version"] = "0"
    }, overrides);

    private static string EventRow(params (string, string)[] overrides) => Row("PaymentProviderEvents", new()
    {
        ["Id"] = Uid(), ["Provider"] = "'fake'", ["ProviderEventId"] = Txt($"e-{Guid.NewGuid():N}"), ["ReceivedAtUtc"] = At, ["SignatureValid"] = "true", ["PayloadHash"] = Txt(Hex('c')), ["ProcessingStatus"] = "'Received'", ["AttemptId"] = "NULL"
    }, overrides);

    [Fact]
    public async Task Payments_Up_adds_only_three_empty_tables_and_every_other_catalog_line_row_and_index_is_as_it_was_and_today_s_model_agrees()
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(DecisionsMigration);
        output.WriteLine($"PostgreSQL {await ScalarAsync<string>("SHOW server_version")}; schema = real migration chain up to {DecisionsMigration}");
        var seed = await SeedAsync(CreateContext);
        var hold = await NewHoldAsync(context, seed.PropertyId);
        var rows = await ExistingTablesFingerprintAsync();
        var before = await CatalogItemsAsync();
        Assert.True(await ScalarAsync<long>("""SELECT count(*) FROM "Reservations" """) >= 4);
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name LIKE 'Payment%'"""));

        await Migrator(context).MigrateAsync(PaymentMigration);

        Assert.Equal(rows, await ExistingTablesFingerprintAsync()); // every existing row, byte for byte
        var after = await CatalogItemsAsync();
        Assert.Empty(before.Except(after)); // no existing column, constraint or index changed or went
        Assert.All(after.Except(before), line => Assert.Contains("Payment", line)); // everything new is about the three payment tables
        foreach (var table in PaymentTables)
        {
            Assert.Equal(0, await ScalarAsync<long>($"""SELECT count(*) FROM "{table}" """));
        }

        await context.Database.MigrateAsync();
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(hold.Id, await ScalarAsync<Guid>("""SELECT "Id" FROM "InventoryHolds" WHERE "Status" = 'Active' """));
    }

    [Fact]
    public async Task Payments_the_database_refuses_another_property_a_second_attempt_and_every_amount_the_server_did_not_decide()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var hold = await NewHoldAsync(context, seed.PropertyId);
        var other = await NewHoldAsync(context, seed.PropertyId);
        var p = seed.PropertyId;

        // A real attempt written through the domain type is accepted, and so is the same shape in SQL.
        var attempt = await NewAttemptAsync(context, hold, "first");
        Assert.Equal((1_000L, 300L, "Initiated"), (attempt.TotalAmount, attempt.PayableAmount, await ScalarAsync<string>($"""SELECT "Status" FROM "PaymentAttempts" WHERE "Id" = '{attempt.Id}'""")));
        Assert.Equal(("23505", "IX_PaymentAttempts_HoldId"), await RawAsync(_connectionString, AttemptRow(p, hold.Id))); // one hold, one attempt (H1)
        Assert.Equal(("23505", "IX_PaymentAttempts_ScopeHash_KeyHash"), await RawAsync(_connectionString, AttemptRow(p, other.Id, ("ScopeHash", Txt(attempt.ScopeHash)), ("KeyHash", Txt(attempt.KeyHash)))));
        Assert.Equal(("23505", "IX_PaymentAttempts_Provider_ProviderReference"), await RawAsync(_connectionString, AttemptRow(p, other.Id, ("ProviderReference", Txt(attempt.ProviderReference)))));
        Assert.Equal(("23503", "FK_PaymentAttempts_InventoryHolds_PropertyId_HoldId"), await RawAsync(_connectionString, AttemptRow(seed.OtherPropertyId, other.Id))); // another Property's scope for this hold
        Assert.Equal(("23503", "FK_PaymentAttempts_InventoryHolds_PropertyId_HoldId"), await RawAsync(_connectionString, AttemptRow(p, Guid.NewGuid())));
        Assert.Equal(("23503", "FK_PaymentAttempts_Reservations_PropertyId_ReservationId"), await RawAsync(_connectionString, AttemptRow(p, other.Id, ("Status", "'Confirmed'"), ("ReservationId", Txt(seed.OtherPropertyDirectId.ToString()))))); // another Property's reservation
        Assert.Null(await RawAsync(_connectionString, AttemptRow(p, other.Id, ("Status", "'Confirmed'"), ("ReservationId", Txt(seed.DirectId.ToString())))));
        var third = await NewHoldAsync(context, seed.PropertyId);
        Assert.Equal(("23505", "IX_PaymentAttempts_ReservationId"), await RawAsync(_connectionString, AttemptRow(p, third.Id, ("Status", "'Confirmed'"), ("ReservationId", Txt(seed.DirectId.ToString()))))); // one reservation, one attempt

        foreach (var (name, overrides) in new (string, (string, string)[])[]
        {
            ("CK_PaymentAttempts_Ids", [("Id", "'00000000-0000-0000-0000-000000000000'")]),
            ("CK_PaymentAttempts_Hashes", [("KeyHash", "'abc'")]),
            ("CK_PaymentAttempts_Ownership", [("GuestAccessTokenHash", "NULL")]), // no owner
            ("CK_PaymentAttempts_Ownership", [("CustomerAccountId", Uid())]), // two owners (the unknown account would also fail its FK; the check is named first)
            ("CK_PaymentAttempts_Option", [("Option", "'Half'")]),
            ("CK_PaymentAttempts_Status", [("Status", "'Paid'")]),
            ("CK_PaymentAttempts_Currency", [("CurrencyCode", "'USD'")]),
            ("CK_PaymentAttempts_Amounts", [("Option", "'Full'"), ("PayableAmount", "1001")]), // more than the total
            ("CK_PaymentAttempts_Amounts", [("PayableAmount", "0")]),
            ("CK_PaymentAttempts_Amounts", [("Option", "'Full'"), ("TotalAmount", "10000000000000000"), ("PayableAmount", "10000000000000000")]), // above the supported total
            ("CK_PaymentAttempts_Rules", [("PayableAmount", "301")]), // 30% of 1000 is 300
            ("CK_PaymentAttempts_Rules", [("PayableAmount", "299")]),
            ("CK_PaymentAttempts_Rules", [("Option", "'Full'"), ("PayableAmount", "999")]), // Full collects the whole total
            ("CK_PaymentAttempts_Rules", [("RulesVersion", "0")]),
            ("CK_PaymentAttempts_Rules", [("Option", "'Full'"), ("RulesVersion", "2"), ("PayableAmount", "300")]), // a later rule set is not accepted by this schema: Full with a collected amount that is not the total
            ("CK_PaymentAttempts_Rules", [("RulesVersion", "2")]), // not even with the Rule-set-1 amount: the version is locked to 1 until a migration says otherwise
            ("CK_PaymentAttempts_Reservation", [("Status", "'Confirmed'")]), // confirmed with no reservation
            ("CK_PaymentAttempts_Reservation", [("ReservationId", Txt(seed.UsdDirectId.ToString()))]), // a reservation on an attempt that is not confirmed
            ("CK_PaymentAttempts_Session", [("Status", "'AwaitingPayment'")]),
            ("CK_PaymentAttempts_Provider", [("Provider", "' '")]),
            ("CK_PaymentAttempts_Observed", [("ObservedPaidTotal", "500")]),
            ("CK_PaymentAttempts_Observed", [("ObservedPaidTotal", "0"), ("ObservedAtUtc", At)]),
            ("CK_PaymentAttempts_Times", [("ExpiresAtUtc", "'2026-12-05 03:30:00+00'")]), // not the fixed 15 minutes of D4
            ("CK_PaymentAttempts_Times", [("UpdatedAtUtc", "'2026-12-05 02:59:59+00'")]),
            ("CK_PaymentAttempts_Times", [("Version", "-1")])
        })
        {
            var refused = await RawAsync(_connectionString, AttemptRow(p, third.Id, overrides));
            Assert.Equal(("23514", name), refused);
        }

        var fourth = await NewHoldAsync(context, seed.PropertyId);
        Assert.Null(await RawAsync(_connectionString, AttemptRow(p, fourth.Id, ("Option", "'Full'"), ("PayableAmount", "1000")))); // the valid Full case still goes in (version 1, the whole total)
        Assert.Equal(3, await ScalarAsync<long>("""SELECT count(*) FROM "PaymentAttempts" """));
    }

    [Fact]
    public async Task Payments_the_database_refuses_a_charge_or_refund_of_the_wrong_shape_a_refund_of_a_refund_and_more_than_was_charged()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var hold = await NewHoldAsync(context, seed.PropertyId);
        var attempt = await NewAttemptAsync(context, hold, "txn");
        var entry = new FolioEntry(Guid.NewGuid(), seed.PropertyId, seed.DirectId, FolioEntryKind.Payment, 300m, "VND", "pay:fake:1", null, FolioActor.Gateway, null, PaymentNow, PaymentNow);
        var entry2 = new FolioEntry(Guid.NewGuid(), seed.PropertyId, seed.DirectId, FolioEntryKind.Payment, 300m, "VND", "pay:fake:2", null, FolioActor.Gateway, null, PaymentNow, PaymentNow);
        context.FolioEntries.AddRange(entry, entry2);
        await context.SaveChangesAsync();

        var charge = Guid.NewGuid();
        var chargeSql = ChargeRow(("Id", Txt(charge.ToString())), ("ProviderTransactionId", "'t-1'"));
        Assert.Null(await RawAsync(_connectionString, chargeSql));
        Assert.Equal(("23505", "IX_PaymentTransactions_Provider_ProviderTransactionId_Kind"), await RawAsync(_connectionString, ChargeRow(("ProviderTransactionId", "'t-1'")))); // one money amount, one Charge row
        Assert.Null(await RawAsync(_connectionString, ChargeRow(("Provider", "'other'"), ("ProviderTransactionId", "'t-1'")))); // another provider's id space
        Assert.Null(await RawAsync(_connectionString, RefundRow(charge, "Charge", ("ProviderTransactionId", "'t-1'")))); // the refund's own id is a separate space from the charge's (Kind is part of the key)
        Assert.Null(await RawAsync(_connectionString, RefundRow(charge, "Charge", ("RefundRequestKey", "'k-dup'"), ("Amount", "100"))));
        Assert.Equal(("23505", "IX_PaymentTransactions_RefundRequestKey"), await RawAsync(_connectionString, RefundRow(charge, "Charge", ("RefundRequestKey", "'k-dup'"))));
        Assert.Equal(("23503", "FK_PaymentTransactions_PaymentTransactions_OriginalTransaction~"), await RawAsync(_connectionString, RefundRow(Guid.NewGuid()))); // no such charge

        var refund = await ScalarAsync<Guid>("""SELECT "Id" FROM "PaymentTransactions" WHERE "RefundRequestKey" = 'k-dup' """);
        Assert.Equal(("23503", "FK_PaymentTransactions_PaymentTransactions_OriginalTransaction~"), await RawAsync(_connectionString, RefundRow(refund))); // a refund of a refund: the composite key finds no Charge with that id
        Assert.Equal(("23514", "CK_PaymentTransactions_RefundShape"), await RawAsync(_connectionString, RefundRow(refund, "Refund"))); // and OriginalKind cannot be anything but Charge

        var applied = new[] { ("Disposition", "'Applied'"), ("VerifiedAtUtc", At), ("FolioEntryId", Txt(entry.Id.ToString())), ("AttemptId", Txt(attempt.Id.ToString())) };
        Assert.Null(await RawAsync(_connectionString, ChargeRow(applied)));
        Assert.Equal(("23505", "IX_PaymentTransactions_FolioEntryId"), await RawAsync(_connectionString, ChargeRow(applied))); // one folio payment, one charge
        Assert.Equal(("23503", "FK_PaymentTransactions_FolioEntries_FolioEntryId"), await RawAsync(_connectionString, ChargeRow(("Disposition", "'Applied'"), ("VerifiedAtUtc", At), ("FolioEntryId", Uid()), ("AttemptId", Txt(attempt.Id.ToString())))));
        Assert.Equal(("23503", "FK_PaymentTransactions_PaymentAttempts_AttemptId"), await RawAsync(_connectionString, ChargeRow(("AttemptId", Uid()))));

        foreach (var (name, sql) in new (string, string)[]
        {
            ("CK_PaymentTransactions_Ids", ChargeRow(("Id", "'00000000-0000-0000-0000-000000000000'"))),
            ("CK_PaymentTransactions_Kind", ChargeRow(("Kind", "'Credit'"))),
            ("CK_PaymentTransactions_Currency", ChargeRow(("CurrencyCode", "'USD'"))),
            ("CK_PaymentTransactions_Amount", ChargeRow(("Amount", "0"), ("RefundReservedTotal", "0"))),
            ("CK_PaymentTransactions_Amount", ChargeRow(("Amount", "10000000000000000"))),
            ("CK_PaymentTransactions_Provider", ChargeRow(("Provider", "' '"))),
            ("CK_PaymentTransactions_Disposition", ChargeRow(("Disposition", "'Done'"))),
            ("CK_PaymentTransactions_RefundStatus", RefundRow(charge, "Charge", ("RefundStatus", "'Paid'"))),
            ("CK_PaymentTransactions_ReviewReasonSet", ChargeRow(("Disposition", "'UnderReview'"), ("VerifiedAtUtc", At), ("ReviewReason", "'Odd'"))),
            ("CK_PaymentTransactions_ChargeShape", ChargeRow(("ProviderTransactionId", "NULL"))), // a charge always has the gateway's id
            ("CK_PaymentTransactions_ChargeShape", ChargeRow(("Disposition", "NULL"))),
            ("CK_PaymentTransactions_ChargeShape", ChargeRow(("RefundStatus", "'Requested'"))), // refund columns on a charge
            ("CK_PaymentTransactions_ChargeShape", ChargeRow(("RefundRequestKey", "'x'"))),
            ("CK_PaymentTransactions_ChargeShape", ChargeRow(("OriginalTransactionId", Txt(charge.ToString())), ("OriginalKind", "'Charge'"))),
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("OriginalTransactionId", "NULL"), ("OriginalKind", "NULL"))), // a refund always points at a charge
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("OriginalKind", "NULL"))), // ... with OriginalKind = Charge set: a NULL kind would skip the composite foreign key (MATCH SIMPLE) and a NULL in the check is not a refusal
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("RefundRequestKey", "NULL"))),
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("RequestFingerprint", "NULL"))),
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("Disposition", "'Pending'"))), // charge columns on a refund
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("RefundedTotal", "0"), ("RefundReservedTotal", "0"))),
            ("CK_PaymentTransactions_RefundShape", RefundRow(charge, "Charge", ("AttemptId", Txt(attempt.Id.ToString())))),
            ("CK_PaymentTransactions_Fingerprint", RefundRow(charge, "Charge", ("RequestFingerprint", "'abc'"))),
            ("CK_PaymentTransactions_RefundTotals", ChargeRow(("RefundReservedTotal", "100"), ("RefundedTotal", "101"))), // refunded more than reserved
            ("CK_PaymentTransactions_RefundTotals", ChargeRow(("RefundReservedTotal", "1001"))), // reserved more than charged
            ("CK_PaymentTransactions_RefundTotals", ChargeRow(("RefundReservedTotal", "-1"), ("RefundedTotal", "-1"))),
            ("CK_PaymentTransactions_Applied", ChargeRow(("Disposition", "'Applied'"), ("VerifiedAtUtc", At), ("AttemptId", Txt(attempt.Id.ToString())))), // applied with no folio entry
            ("CK_PaymentTransactions_Applied", ChargeRow(("FolioEntryId", Txt(entry2.Id.ToString())), ("AttemptId", Txt(attempt.Id.ToString())))), // a folio entry on a charge that is not applied
            ("CK_PaymentTransactions_Applied", ChargeRow(("Disposition", "'Applied'"), ("VerifiedAtUtc", At), ("FolioEntryId", Txt(entry2.Id.ToString())))), // applied without an attempt
            ("CK_PaymentTransactions_Review", ChargeRow(("Disposition", "'UnderReview'"), ("VerifiedAtUtc", At))), // under review without a reason
            ("CK_PaymentTransactions_Review", ChargeRow(("ReviewReason", "'Mismatch'"))), // a reason without a review
            ("CK_PaymentTransactions_Review", ChargeRow(("Disposition", "'UnderReview'"), ("VerifiedAtUtc", At), ("ReviewReason", "'RefundMismatch'"))), // a refund-only reason on a charge
            ("CK_PaymentTransactions_Review", RefundRow(charge, "Charge", ("ReviewReason", "'RefundMismatch'"))), // only a submitted refund can be under review
            ("CK_PaymentTransactions_Review", RefundRow(charge, "Charge", ("ReviewReason", "'Mismatch'"), ("RefundStatus", "'Submitted'"))),
            ("CK_PaymentTransactions_Verified", ChargeRow(("Disposition", "'Applicable'"))),
            ("CK_PaymentTransactions_Verified", RefundRow(charge, "Charge", ("RefundStatus", "'Succeeded'"))),
            ("CK_PaymentTransactions_Times", ChargeRow(("UpdatedAtUtc", "'2026-12-05 02:00:00+00'")))
        })
        {
            Assert.Equal(("23514", name), await RawAsync(_connectionString, sql));
        }

        // Valid shapes in every disposition and refund status.
        Assert.Null(await RawAsync(_connectionString, ChargeRow(("Disposition", "'UnderReview'"), ("VerifiedAtUtc", At), ("ReviewReason", "'UnknownReference'"), ("RefundReservedTotal", "1000"), ("RefundedTotal", "400"))));
        Assert.Null(await RawAsync(_connectionString, ChargeRow(("Disposition", "'Failed'"))));
        Assert.Null(await RawAsync(_connectionString, RefundRow(charge, "Charge", ("RefundStatus", "'Submitted'"), ("ReviewReason", "'RefundMismatch'"))));
        Assert.Null(await RawAsync(_connectionString, RefundRow(charge, "Charge", ("RefundStatus", "'Succeeded'"), ("VerifiedAtUtc", At), ("ProviderTransactionId", "'refund-1'"))));
    }

    [Fact]
    public async Task Payments_the_database_refuses_an_unsigned_notification_being_processed_a_repeated_event_and_an_unknown_attempt()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var attempt = await NewAttemptAsync(context, await NewHoldAsync(context, seed.PropertyId), "event");

        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", "'e-1'"))));
        Assert.Equal(("23505", "IX_PaymentProviderEvents_Provider_ProviderEventId"), await RawAsync(_connectionString, EventRow(("ProviderEventId", "'e-1'"))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", "'e-1'"), ("Provider", "'other'"))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("SignatureValid", "false"), ("ProcessingStatus", "'Rejected'"))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProcessingStatus", "'Processed'"), ("AttemptId", Txt(attempt.Id.ToString())))));
        Assert.Equal(("23514", "CK_PaymentProviderEvents_Status"), await RawAsync(_connectionString, EventRow(("SignatureValid", "false"), ("ProcessingStatus", "'Processed'"))));
        Assert.Equal(("23514", "CK_PaymentProviderEvents_Status"), await RawAsync(_connectionString, EventRow(("ProcessingStatus", "'Done'"))));
        Assert.Equal(("23514", "CK_PaymentProviderEvents_Text"), await RawAsync(_connectionString, EventRow(("PayloadHash", "'raw body goes here'"))));
        Assert.Equal(("23514", "CK_PaymentProviderEvents_Ids"), await RawAsync(_connectionString, EventRow(("Id", "'00000000-0000-0000-0000-000000000000'"))));
        Assert.Equal(("23503", "FK_PaymentProviderEvents_PaymentAttempts_AttemptId"), await RawAsync(_connectionString, EventRow(("AttemptId", Uid()))));
    }

    [Theory]
    [InlineData("PaymentAttempts")]
    [InlineData("PaymentTransactions")]
    [InlineData("PaymentProviderEvents")]
    public async Task Payments_Down_is_refused_while_the_table_alone_holds_a_row_cannot_pass_an_open_writer_and_succeeds_on_the_empty_tables(string table)
    {
        await using var context = CreateContext();
        await Migrator(context).MigrateAsync(PaymentMigration); // this migration's own head: a later migration's Down would otherwise run (and commit) first
        var seed = await SeedAsync(CreateContext);
        var hold = await NewHoldAsync(context, seed.PropertyId);
        string RowSql() => table switch
        {
            "PaymentAttempts" => AttemptRow(seed.PropertyId, hold.Id),
            "PaymentTransactions" => ChargeRow(),
            _ => EventRow()
        };

        async Task<(string Schema, string Rows)> StateAsync() => (await CatalogAsync(), string.Join('|', await Task.WhenAll(PaymentTables.Select(name => ScalarAsync<string>($"""SELECT count(*) || ':' || coalesce(md5(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id")), '') FROM "{name}" t""")))));

        Assert.Null(await RawAsync(_connectionString, RowSql()));
        var before = await StateAsync();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(DecisionsMigration));
        Assert.Contains("Cannot downgrade AddOnlinePaymentFoundation", refused.MessageText);
        Assert.Equal(before, await StateAsync()); // schema and data untouched
        Assert.Contains(PaymentMigration, await context.Database.GetAppliedMigrationsAsync());

        // Only this table was filled, so the refusal came from its count; empty it (the test's own row), then a writer that has not committed makes Down fail at once, whatever the data says.
        Assert.Null(await RawAsync(_connectionString, $"""DELETE FROM "{table}" """));
        await using (var writer = new NpgsqlConnection(_connectionString))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(RowSql(), writer, transaction)) await command.ExecuteNonQueryAsync();
            var schema = await CatalogAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => Migrator(context).MigrateAsync(DecisionsMigration));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(schema, await CatalogAsync());
            await transaction.RollbackAsync();
        }

        // Empty now: Down succeeds, the tables are gone, every other row is as it is, and the chain goes forward again.
        var existing = await ExistingTablesFingerprintAsync();
        await Migrator(context).MigrateAsync(DecisionsMigration);
        Assert.DoesNotContain(PaymentMigration, await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0, await ScalarAsync<long>("""SELECT count(*) FROM information_schema.tables WHERE table_name LIKE 'Payment%'"""));
        Assert.Equal(existing, await ExistingTablesFingerprintAsync());
        await Migrator(context).MigrateAsync(PaymentMigration);
        Assert.Contains(PaymentMigration, await context.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task Payments_the_content_pack_export_still_runs_after_the_migration_counts_the_three_tables_as_transactional_and_writes_none_of_their_rows()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var seed = await SeedAsync(CreateContext);
        var hold = await NewHoldAsync(context, seed.PropertyId);
        var attempt = await NewAttemptAsync(context, hold, "pack");
        var marker = $"pack-{Guid.NewGuid():N}"; // a value that exists only in the synthetic payment rows
        Assert.Null(await RawAsync(_connectionString, ChargeRow(("AttemptId", Txt(attempt.Id.ToString())), ("ProviderTransactionId", Txt(marker)))));
        Assert.Null(await RawAsync(_connectionString, EventRow(("ProviderEventId", Txt(marker)), ("AttemptId", Txt(attempt.Id.ToString())))));
        foreach (var table in PaymentTables) Assert.Equal(1, await ScalarAsync<long>($"""SELECT count(*) FROM "{table}" """));

        var output = Path.Combine(Path.GetTempPath(), "bha-pack-payments-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.All(PaymentTables, table => Assert.Contains(table, ContentPackSpec.Transactional));
            var report = await ContentPackExporter.ExportAsync(_connectionString, new ContentPackExportOptions(output, _databaseName, [], null, null, null), CancellationToken.None);
            // The export did not stop at an unclassified table; the manifest lists each payment table as booking or operation data that was not exported (with its real row count), and not among the tables it wrote.
            Assert.True(report.Ok, string.Join("\n", report.Problems));
            using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "manifest.json")));
            var notExported = manifest.RootElement.GetProperty("NotExported").EnumerateArray().ToDictionary(note => note.GetProperty("Name").GetString()!, note => note.GetProperty("Rows").GetInt32());
            Assert.All(PaymentTables, table => Assert.Equal(1, notExported[table]));
            Assert.DoesNotContain(manifest.RootElement.GetProperty("Tables").EnumerateArray(), table => table.GetProperty("Name").GetString()!.StartsWith("Payment", StringComparison.Ordinal));
            // ... and none of their rows, nor the marker, is in any file of the pack.
            Assert.True(Directory.Exists(output));
            Assert.Empty(Directory.EnumerateFiles(output, "Payment*", SearchOption.AllDirectories));
            Assert.DoesNotContain(Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories), file => File.ReadAllText(file).Contains(marker, StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
        }
    }
}
