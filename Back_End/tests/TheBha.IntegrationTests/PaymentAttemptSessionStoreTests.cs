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
        return await new PaymentAttemptStore(context, Factory.Clock, Open()).RecordSessionAsync(id, reference, CancellationToken.None);
    }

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
        var result = await store.RecordSessionAsync(created.Attempt.AttemptId, FirstRef, CancellationToken.None);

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
