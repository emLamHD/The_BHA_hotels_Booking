using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR15C2, Tx C1 (<see cref="IPaymentAttemptStore.RecordSessionAsync"/>) on PostgreSQL, below the HTTP layer: the reference is kept once, the attempt lock serializes it, the row and the clock are read after that lock,
/// and an attempt that has moved on keeps its status. Observable signals (a lock held by a second connection and <c>pg_locks</c>), no sleeps.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed class PaymentAttemptSessionStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const string FirstRef = "fsess_first";

    private async Task<Guid> NewAttemptAsync() => (await CreateAsync(Req(), NewKey(), NewToken())).Attempt!.AttemptId;

    private async Task<PaymentSessionRecordResult> RecordAsync(Guid id, string reference)
    {
        await using var context = NewContext();
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(id, reference, null, CancellationToken.None);
    }

    private async Task<PaymentSessionRecordResult> RecordLinkAsync(Guid id, string reference, StoredCheckoutLink? link)
    {
        await using var context = NewContext();
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(id, reference, link, CancellationToken.None);
    }

    private static readonly StoredCheckoutLink FirstLink = new("https://pay.fake.test/pay?txn=1&created=20250102030405", "20250102030405");

    private Task<string> ColumnAsync(string column) => ScalarAsync<string>($"""SELECT coalesce("{column}"::text, '') AS "Value" FROM "PaymentAttempts" """);

    [Fact]
    public async Task Tx_C1_keeps_the_reference_once_moves_Initiated_to_AwaitingPayment_and_the_same_reference_again_changes_nothing()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();

        var first = await RecordAsync(id, FirstRef);

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.AwaitingPayment, FirstRef), (first.Status, first.Attempt!.Status, first.Attempt.ProviderSessionRef));
        Assert.Equal(("AwaitingPayment", FirstRef), (await ColumnAsync("Status"), await ColumnAsync("ProviderSessionRef")));
        var written = await WrittenAsync();

        var again = await RecordAsync(id, FirstRef);
        var other = await RecordAsync(id, "fsess_other");

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentSessionRecordStatus.ReferenceConflict), (again.Status, other.Status));
        Assert.Equal(FirstRef, other.Attempt!.ProviderSessionRef); // the stored one is kept and reported
        Assert.Equal((written, FirstRef, "AwaitingPayment"), (await WrittenAsync(), await ColumnAsync("ProviderSessionRef"), await ColumnAsync("Status"))); // neither call wrote anything
        Assert.Equal(PaymentSessionRecordStatus.NotFound, (await RecordAsync(Guid.NewGuid(), FirstRef)).Status);
    }

    [Fact]
    public async Task Tx_C1_writes_the_reference_the_link_and_the_date_together_the_first_commit_wins_and_no_later_offer_changes_any_part_of_it()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();

        var first = await RecordLinkAsync(id, FirstRef, FirstLink);

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.AwaitingPayment, FirstLink), (first.Status, first.Attempt!.Status, first.Attempt.StoredLink));
        Assert.Equal((FirstLink.Url, FirstLink.TransactionDate, FirstRef), (await ColumnAsync("CheckoutUrl"), await ColumnAsync("CheckoutTransactionDate"), await ColumnAsync("ProviderSessionRef")));
        var written = await WrittenAsync();

        var same = await RecordLinkAsync(id, FirstRef, FirstLink);
        Assert.Equal((PaymentSessionRecordStatus.Recorded, FirstLink), (same.Status, same.Attempt!.StoredLink));
        foreach (var (reference, link) in new (string, StoredCheckoutLink?)[]
                 {
                     (FirstRef, FirstLink with { Url = FirstLink.Url + "&x=1" }), // the same reference with another link
                     (FirstRef, FirstLink with { TransactionDate = "20260708091011" }), // or another date
                     ("fsess_other", FirstLink), // another reference with the same pair
                     ("fsess_other", new StoredCheckoutLink("https://pay.fake.test/pay?txn=2", "20260708091011")), // a whole other session
                     (FirstRef, null) // the same reference without any link
                 })
        {
            var refused = await RecordLinkAsync(id, reference, link);
            Assert.Equal((PaymentSessionRecordStatus.ReferenceConflict, FirstRef, FirstLink), (refused.Status, refused.Attempt!.ProviderSessionRef, refused.Attempt.StoredLink)); // the stored session is reported
        }

        Assert.Equal((written, FirstLink.Url, FirstLink.TransactionDate, FirstRef), (await WrittenAsync(), await ColumnAsync("CheckoutUrl"), await ColumnAsync("CheckoutTransactionDate"), await ColumnAsync("ProviderSessionRef")));
    }

    [Fact]
    public async Task Tx_C1_does_not_give_a_row_that_holds_only_a_reference_a_link_later()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();
        await RecordLinkAsync(id, FirstRef, null);

        var late = await RecordLinkAsync(id, FirstRef, FirstLink);

        Assert.Equal((PaymentSessionRecordStatus.ReferenceConflict, null), (late.Status, late.Attempt!.StoredLink));
        Assert.Equal(("", ""), (await ColumnAsync("CheckoutUrl"), await ColumnAsync("CheckoutTransactionDate")));
    }

    [Fact]
    public async Task Tx_C1_keeps_the_stored_link_of_a_late_answer_that_expires_the_attempt_and_the_database_refuses_half_a_pair_or_a_pair_without_a_reference()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();
        try
        {
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15);
            var late = await RecordLinkAsync(id, FirstRef, FirstLink);
            Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.Expired, FirstLink), (late.Status, late.Attempt!.Status, late.Attempt.StoredLink));
        }
        finally
        {
            Factory.Clock.UtcNow = FixedUtc;
        }

        foreach (var set in new[]
                 {
                     "\"CheckoutUrl\" = NULL", "\"CheckoutTransactionDate\" = NULL", // half a pair, either half
                     "\"CheckoutTransactionDate\" = '2025010203040a'", "\"CheckoutTransactionDate\" = '20251302030405'", "\"CheckoutTransactionDate\" = '20250102250405'", // not a date
                     "\"CheckoutUrl\" = '  '", "\"ProviderSessionRef\" = NULL" // blank, or a pair without a reference
                 })
        {
            var failure = await Assert.ThrowsAnyAsync<PostgresException>(() => ExecuteAsync($"""UPDATE "PaymentAttempts" SET {set} """));
            Assert.Equal("23514", failure.SqlState); // check_violation
        }

        Assert.Equal((FirstLink.Url, FirstLink.TransactionDate), (await ColumnAsync("CheckoutUrl"), await ColumnAsync("CheckoutTransactionDate")));
    }

    [Fact]
    public async Task Tx_C1_waits_on_the_attempt_lock_and_reads_the_row_and_the_clock_after_it_so_a_late_answer_expires_the_attempt_without_touching_the_hold()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(id);
        await using var holder = new NpgsqlConnection(Factory.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({key})", holder, transaction))
        {
            await take.ExecuteNonQueryAsync();
        }

        try
        {
            var running = RecordAsync(id, FirstRef);
            await WaitForLockWaitAsync(key); // the step is parked on exactly the attempt's lock, before any read
            Factory.Clock.UtcNow = FixedUtc.AddMinutes(15); // the attempt's own expiry passes while it waits
            await transaction.CommitAsync();

            var result = await running;

            Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.Expired, FirstRef), (result.Status, result.Attempt!.Status, result.Attempt.ProviderSessionRef));
            Assert.Equal(("Expired", FirstRef, "Active"), (await ColumnAsync("Status"), await ColumnAsync("ProviderSessionRef"), await ScalarAsync<string>("""SELECT "Status" AS "Value" FROM "InventoryHolds" """)));
        }
        finally
        {
            Factory.Clock.UtcNow = FixedUtc;
        }
    }

    [Fact]
    public async Task Tx_C1_does_not_trust_the_copy_its_own_context_still_tracks_from_Tx_A()
    {
        await SeedAsync();
        await using var context = NewContext();
        var store = new PaymentAttemptStore(context, Factory.Clock, Open());
        var created = await new PaymentAttemptCreation(Guest, store).CreateAsync(NewKey(), NewToken(), Req(), CancellationToken.None);
        Assert.Equal(PaymentAttemptStatus.Initiated, created.Attempt!.Status);

        // Another request moves the row on after Tx A and before Tx C1, while this context still holds the Initiated copy it wrote.
        await ExecuteAsync("""UPDATE "PaymentAttempts" SET "Status" = 'Failed' """);
        var result = await store.RecordSessionAsync(created.Attempt.AttemptId, FirstRef, null, CancellationToken.None);

        Assert.Equal((PaymentSessionRecordStatus.Recorded, PaymentAttemptStatus.Failed), (result.Status, result.Attempt!.Status));
        Assert.Equal(("Failed", FirstRef), (await ColumnAsync("Status"), await ColumnAsync("ProviderSessionRef")));
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    [InlineData("NeedsReview")]
    public async Task Tx_C1_keeps_an_attempt_that_moved_on_in_its_status_and_still_keeps_the_reference(string status)
    {
        await SeedAsync();
        var id = await NewAttemptAsync();
        await ExecuteAsync($"""UPDATE "PaymentAttempts" SET "Status" = '{status}' """);

        var result = await RecordAsync(id, FirstRef);

        Assert.Equal((PaymentSessionRecordStatus.Recorded, status), (result.Status, result.Attempt!.Status.ToString()));
        Assert.Equal((status, FirstRef), (await ColumnAsync("Status"), await ColumnAsync("ProviderSessionRef")));
    }

    [Fact]
    public async Task Tx_C1_takes_the_attempt_lock_and_no_other_and_releases_it()
    {
        await SeedAsync();
        var id = await NewAttemptAsync();
        var seen = new List<long>();
        await using var watcher = new NpgsqlConnection(Factory.ConnectionString);
        await watcher.OpenAsync();
        await using var holder = new NpgsqlConnection(Factory.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({BookingAdvisoryLockKeys.ForPaymentAttempt(id)})", holder, transaction))
        {
            await take.ExecuteNonQueryAsync();
        }

        var running = RecordAsync(id, FirstRef);
        await WaitForLockWaitAsync(BookingAdvisoryLockKeys.ForPaymentAttempt(id));
        await using (var count = new NpgsqlCommand("""SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND NOT granted""", watcher))
        {
            seen.Add((long)(await count.ExecuteScalarAsync())!);
        }

        await transaction.CommitAsync();
        await running;

        Assert.Equal([1L], seen); // the one waiter waits on the one attempt key
        Assert.Equal(0L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) """));
    }
}
