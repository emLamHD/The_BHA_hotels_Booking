using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// PR17 cancellation P1 on PostgreSQL: a request nothing has been started for is withdrawn, rejected or cancelled once, its reserve released once and one outcome row written; request and approval stay as they were.
/// Nothing begins or dispatches a refund yet: every <c>Submitted</c> row here is a fixture standing in for that future step.
/// </summary>
public sealed partial class RefundRequestStoreTests
{
    private const string CancelCode = "GUEST_REQUEST";
    private const string Note = "guest kept the stay";

    [Theory]
    [InlineData(RefundCancellationAction.Withdraw, false)]
    [InlineData(RefundCancellationAction.Reject, false)]
    [InlineData(RefundCancellationAction.Cancel, false)] // by the person who approved it
    [InlineData(RefundCancellationAction.Cancel, true)] // by another holder of the grant
    public async Task Each_action_closes_one_request_releases_only_its_amount_once_and_keeps_request_and_approval(RefundCancellationAction action, bool otherHolder)
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        await RequestAsync(world.ChargeId, world.Manager); // a second open request: its reserve must stay
        var actor = action == RefundCancellationAction.Withdraw ? world.Manager : world.Approver;
        if (action == RefundCancellationAction.Cancel)
        {
            Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(refundId, world.Approver));
            actor = otherHolder ? await ApproverAsync() : world.Approver;
        }

        var requestAndApproval = await RequestAndApprovalAsync();
        var folio = await CountAsync("FolioEntries");
        var key = NewKey();
        var log = new LockLog();
        Factory.Clock.UtcNow = Now.AddMinutes(20);

        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(refundId, actor, action, key, note: $"  {Note}  ", interceptors: [log, new CommitLog(log)]));

        await using (var context = NewContext())
        {
            var outcome = await context.RefundCancellations.SingleAsync();
            var request = await context.RefundRequests.SingleAsync(row => row.RefundId == refundId);
            var refund = await context.PaymentTransactions.SingleAsync(row => row.Id == refundId);
            var charge = await context.PaymentTransactions.SingleAsync(row => row.Id == world.ChargeId);
            Guid? grant = action == RefundCancellationAction.Withdraw ? null : await context.StaffRefundGrants.Where(row => row.StaffAccountId == actor).Select(row => row.Id).SingleAsync();
            Assert.Equal((refundId, world.ChargeId, PropertyId, world.Manager, request.ContentDigest), (outcome.RefundId, outcome.ChargeId, outcome.PropertyId, outcome.RequesterStaffId, outcome.ContentDigest));
            Assert.Equal((action, actor, grant, key, CancelCode, Note, Now.AddMinutes(20)), (outcome.Action, outcome.ActorStaffId, outcome.GrantId, outcome.CancellationKey, outcome.ReasonCode, outcome.Note, outcome.CancelledAtUtc));
            Assert.Equal((PaymentRefundStatus.Cancelled, Part, PaymentDisposition.UnderReview), (refund.RefundStatus!.Value, charge.RefundReservedTotal!.Value, charge.Disposition!.Value));
        }

        Assert.Equal(requestAndApproval, await RequestAndApprovalAsync());
        Assert.Equal(folio, await CountAsync("FolioEntries"));
        Assert.Equal(
            [
                "lock:" + BookingAdvisoryLockKeys.ForPaymentAttempt(world.AttemptId),
                "lock:" + BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1"),
                "commit"
            ],
            log.Events);

        var after = await EverythingAsync();
        Assert.Equal(CancelRefundRequestStatus.Replayed, await CancelAsync(refundId, actor, action, key));
        Assert.Equal(after, await EverythingAsync());
    }

    [Fact]
    public async Task A_key_sent_with_anything_else_is_a_conflict_and_a_new_key_cannot_release_again()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var other = await RequestedAsync(world);
        var second = await ApproverAsync();
        var managerGrant = await GrantAsync(world.Manager);
        var key = NewKey();
        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key));
        var after = await EverythingAsync();

        Task<CancelRefundRequestStatus> Send(Guid? refund = null, Guid? actor = null, RefundCancellationAction action = RefundCancellationAction.Reject, string code = CancelCode, string note = Note) =>
            CancelAsync(refund ?? refundId, actor ?? world.Approver, action, key, code, note);

        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(refund: other));
        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(actor: second));
        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(action: RefundCancellationAction.Cancel));
        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(actor: world.Manager, action: RefundCancellationAction.Withdraw));
        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(code: "OTHER"));
        Assert.Equal(CancelRefundRequestStatus.KeyConflict, await Send(note: "another note"));
        Assert.Equal(CancelRefundRequestStatus.AlreadyCancelled, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(CancelRefundRequestStatus.AlreadyCancelled, await CancelAsync(refundId, second, RefundCancellationAction.Cancel));
        Assert.Equal(after, await EverythingAsync());

        // A replay needs the right again: without it nothing is said about what was stored.
        await RevokeAsync(world.GrantId);
        await RevokeAsync(managerGrant);
        Assert.Equal(CancelRefundRequestStatus.Forbidden, await Send());
        Assert.Equal(after, await EverythingAsync());
    }

    [Fact]
    public async Task Only_the_right_person_in_the_right_state_at_the_right_property_closes_a_request()
    {
        var world = await WorldAsync();
        var open = await RequestedAsync(world);
        var approved = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(approved, world.Approver));
        var other = await PropertyAsync();
        var manager = await StaffAsync(StaffRole.Manager); // a role implies no grant, and it is not the requester
        var executeOnly = await StaffAsync();
        await GrantAsync(executeOnly, action: "Execute");
        var elsewhere = await StaffAsync(StaffRole.Manager, other);
        await GrantAsync(elsewhere, other);
        var revoked = await StaffAsync();
        await RevokeAsync(await GrantAsync(revoked));
        var disabled = await ApproverAsync();
        await DisableAsync(disabled);
        var before = await EverythingAsync();

        foreach (var staff in new[] { manager, executeOnly, elsewhere, revoked, disabled })
        {
            Assert.Equal(CancelRefundRequestStatus.Forbidden, await CancelAsync(open, staff, RefundCancellationAction.Reject));
            Assert.Equal(CancelRefundRequestStatus.Forbidden, await CancelAsync(approved, staff, RefundCancellationAction.Cancel));
            Assert.Equal(CancelRefundRequestStatus.Forbidden, await CancelAsync(open, staff, RefundCancellationAction.Withdraw));
        }

        Assert.Equal(CancelRefundRequestStatus.NotFound, await CancelAsync(open, elsewhere, RefundCancellationAction.Reject, property: other));
        Assert.Equal(CancelRefundRequestStatus.NotFound, await CancelAsync(Guid.NewGuid(), world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(CancelRefundRequestStatus.Forbidden, await CancelAsync(open, world.Approver, RefundCancellationAction.Withdraw)); // not their request
        Assert.Equal(CancelRefundRequestStatus.AlreadyApproved, await CancelAsync(approved, world.Manager, RefundCancellationAction.Withdraw));
        Assert.Equal(CancelRefundRequestStatus.AlreadyApproved, await CancelAsync(approved, world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(CancelRefundRequestStatus.NotApproved, await CancelAsync(open, world.Approver, RefundCancellationAction.Cancel));

        // The requester, even holding the grant, neither rejects nor cancels their own request.
        await GrantAsync(world.Manager);
        Assert.Equal(CancelRefundRequestStatus.SelfDisposition, await CancelAsync(open, world.Manager, RefundCancellationAction.Reject));
        Assert.Equal(CancelRefundRequestStatus.SelfDisposition, await CancelAsync(approved, world.Manager, RefundCancellationAction.Cancel));

        // Withdrawal needs the request authority as it is now, not as it was.
        await ExecuteAsync($"""UPDATE "StaffPropertyMemberships" SET "Role" = 'FrontDesk' WHERE "StaffAccountId" = '{world.Manager}' """);
        Assert.Equal(CancelRefundRequestStatus.Forbidden, await CancelAsync(open, world.Manager, RefundCancellationAction.Withdraw));
        Assert.Equal(before, await EverythingAsync());
    }

    [Fact]
    public async Task A_malformed_cancellation_is_refused_before_any_database_use()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var valid = new CancelRefundRequest(PropertyId, refundId, world.Approver, RefundCancellationAction.Reject, NewKey(), "A" + new string('_', 39), new string('n', 500));
        var malformed = new[]
        {
            valid with { PropertyId = Guid.Empty }, valid with { RefundId = Guid.Empty }, valid with { ActorStaffId = Guid.Empty }, valid with { Action = (RefundCancellationAction)3 },
            valid with { CancellationKey = "" }, valid with { CancellationKey = null! }, valid with { CancellationKey = Guid.Empty.ToString("D") }, valid with { CancellationKey = valid.CancellationKey.ToUpperInvariant() },
            valid with { CancellationKey = valid.CancellationKey.Replace("-", "", StringComparison.Ordinal) },
            valid with { ReasonCode = "" }, valid with { ReasonCode = null! }, valid with { ReasonCode = "guest" }, valid with { ReasonCode = "1GUEST" }, valid with { ReasonCode = "_GUEST" }, valid with { ReasonCode = "GUEST REQUEST" },
            valid with { ReasonCode = " GUEST" }, valid with { ReasonCode = "GUEST\n" }, valid with { ReasonCode = "A" + new string('_', 40) }, valid with { ReasonCode = "HOÀN" },
            valid with { Note = "" }, valid with { Note = "   " }, valid with { Note = null! }, valid with { Note = new string('n', 501) }
        };

        var refusedUse = new DatabaseUse();
        await using (var context = NewContext(refusedUse))
        {
            var store = new RefundRequestStore(context, Factory.Clock);
            foreach (var command in malformed)
            {
                await Assert.ThrowsAsync<DomainException>(() => store.CancelRefundRequestAsync(command, CancellationToken.None));
            }
        }

        Assert.Equal(0, refusedUse.Count);

        // The control: the longest allowed code and note succeed, and the same observer does see that database use.
        var validUse = new DatabaseUse();
        await using var accepted = NewContext(validUse);
        Assert.Equal(CancelRefundRequestStatus.Cancelled, await new RefundRequestStore(accepted, Factory.Clock).CancelRefundRequestAsync(valid with { Note = $" {valid.Note} " }, CancellationToken.None));
        Assert.True(validUse.Count > 0);
    }

    [Theory]
    [InlineData("Submitted without a provider refund id")]
    [InlineData("Submitted with a provider refund id")]
    [InlineData("Requested with a provider refund id")]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    public async Task A_refund_that_is_not_Requested_without_a_provider_id_keeps_its_reserve_and_approval(string state)
    {
        var world = await WorldAsync();
        var open = await RequestedAsync(world);
        var approved = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(approved, world.Approver));
        foreach (var refundId in new[] { open, approved })
        {
            await ChangeRefundAsync(refundId, (refund, charge) =>
            {
                if (state.Contains("provider refund id", StringComparison.Ordinal) && !state.Contains("without", StringComparison.Ordinal)) refund.AssignProviderTransactionId($"refund_{refund.Id:N}", Now);
                if (state.StartsWith("Submitted", StringComparison.Ordinal) || state == "Succeeded") refund.MarkSubmitted(Now);
                if (state == "Succeeded") refund.MarkSucceeded(charge, Now);
                if (state == "Failed") refund.MarkFailed(charge, Now);
            });
        }

        var before = await EverythingAsync();

        Assert.Equal(CancelRefundRequestStatus.NotCancellable, await CancelAsync(open, world.Manager, RefundCancellationAction.Withdraw));
        Assert.Equal(CancelRefundRequestStatus.NotCancellable, await CancelAsync(open, world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(CancelRefundRequestStatus.NotCancellable, await CancelAsync(approved, world.Approver, RefundCancellationAction.Cancel));
        Assert.Equal(before, await EverythingAsync());
    }

    [Fact]
    public async Task The_row_version_is_not_an_eligibility_rule()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "Version" = 7 WHERE "Id" = '{refundId}' """);
        var key = NewKey();

        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key));
        Assert.Equal(CancelRefundRequestStatus.Replayed, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key));
        Assert.Equal(0L, await ReserveAsync(world.ChargeId));
    }

    [Fact]
    public async Task A_start_committed_under_the_same_locks_refuses_the_waiting_cancellation_and_a_cancelled_request_cannot_start()
    {
        // Stand-in for the future Begin: no such step exists. It holds Attempt then Charge and moves the row to Submitted.
        var world = await WorldAsync();
        var started = await RequestedAsync(world);
        var closed = await RequestedAsync(world);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(world.AttemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var begin = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({key})");
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1")})");

        var cancelling = Task.Run(() => CancelAsync(started, world.Approver, RefundCancellationAction.Reject));
        await WaitForLockWaitAsync(key);
        await RunAsync(connection, $"UPDATE \"PaymentTransactions\" SET \"RefundStatus\" = 'Submitted', \"Version\" = \"Version\" + 1 WHERE \"Id\" = '{started}'");
        await begin.CommitAsync();

        Assert.Equal(CancelRefundRequestStatus.NotCancellable, await cancelling);
        Assert.Equal((0L, 200_000L), (await CountAsync("RefundCancellations"), await ReserveAsync(world.ChargeId)));

        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(closed, world.Approver, RefundCancellationAction.Reject));
        await Assert.ThrowsAsync<DomainException>(() => ChangeRefundAsync(closed, (refund, _) => refund.MarkSubmitted(Now)));
    }

    [Fact]
    public async Task A_drifted_refund_or_reserve_writes_nothing()
    {
        var world = await WorldAsync();
        var drifted = await RequestedAsync(world);
        var sound = await RequestedAsync(world);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "Amount" = {Part - 1} WHERE "Id" = '{drifted}' """);
        var before = await EverythingAsync();
        Assert.Equal(CancelRefundRequestStatus.ContentMismatch, await CancelAsync(drifted, world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(before, await EverythingAsync());

        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "RefundReservedTotal" = "RefundReservedTotal" + 1 WHERE "Id" = '{world.ChargeId}' """);
        before = await EverythingAsync();
        Assert.Equal(CancelRefundRequestStatus.ReserveMismatch, await CancelAsync(sound, world.Approver, RefundCancellationAction.Reject));
        Assert.Equal(before, await EverythingAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_concurrent_cancellations_release_the_reserve_once(bool sameCommand)
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        await RequestAsync(world.ChargeId, world.Manager);
        var key = NewKey();
        var second = sameCommand ? world.Approver : await ApproverAsync();

        var results = await QueuedOnAttemptAsync(world.AttemptId,
            () => CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key),
            () => CancelAsync(refundId, second, RefundCancellationAction.Reject, sameCommand ? key : null));

        Assert.Equal([CancelRefundRequestStatus.Cancelled, sameCommand ? CancelRefundRequestStatus.Replayed : CancelRefundRequestStatus.AlreadyCancelled], results.Order());
        Assert.Equal((1L, Part), (await CountAsync("RefundCancellations"), await ReserveAsync(world.ChargeId)));
    }

    [Fact]
    public async Task One_cancellation_key_raced_on_two_charges_closes_one_and_leaves_the_other_reserved()
    {
        var world = await WorldAsync();
        var second = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 5), NewKey(), NewToken())).Attempt);
        Factory.Clock.UtcNow = Now;
        var otherCharge = await ChargeAsync(second.AttemptId, "txn_2", reference: second.ProviderReference);
        var first = await RequestedAsync(world);
        var other = (await RequestAsync(otherCharge, world.Manager, 100_000)).RefundId!.Value;
        var key = NewKey();
        var barrier = new AfterKeyLookup(2, "CancellationKey"); // both have found the key unused before either writes

        var results = await Task.WhenAll(
            Task.Run(() => CancelAsync(first, world.Approver, RefundCancellationAction.Reject, key, interceptors: [barrier])),
            Task.Run(() => CancelAsync(other, world.Approver, RefundCancellationAction.Reject, key, interceptors: [barrier])));

        Assert.Equal(2, barrier.Arrived); // so the refusal below came from the unique index, not from the lookup
        Assert.Equal([CancelRefundRequestStatus.Cancelled, CancelRefundRequestStatus.KeyConflict], results.Order());
        Assert.Equal(1L, await CountAsync("RefundCancellations"));
        var reserves = new[] { await ReserveAsync(world.ChargeId), await ReserveAsync(otherCharge) };
        Assert.Equal([0L, 100_000L], reserves.Order());
        Assert.Equal(1L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "RefundStatus" = 'Requested' """));
    }

    [Theory]
    [InlineData(RefundCancellationAction.Reject, true, CancelRefundRequestStatus.AlreadyApproved, ApproveRefundRequestStatus.Approved, 1L, 0L)]
    [InlineData(RefundCancellationAction.Reject, false, CancelRefundRequestStatus.Cancelled, ApproveRefundRequestStatus.NotRequested, 0L, 1L)]
    [InlineData(RefundCancellationAction.Cancel, true, CancelRefundRequestStatus.Cancelled, ApproveRefundRequestStatus.Approved, 1L, 1L)]
    [InlineData(RefundCancellationAction.Cancel, false, CancelRefundRequestStatus.NotApproved, ApproveRefundRequestStatus.Approved, 1L, 0L)]
    public async Task Approve_and_a_rejection_or_cancellation_serialize_in_either_order(
        RefundCancellationAction action, bool approveFirst, CancelRefundRequestStatus closing, ApproveRefundRequestStatus approving, long approvals, long outcomes)
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var second = await ApproverAsync();
        Func<Task<ApproveRefundRequestStatus>> approve = () => ApproveAsync(refundId, world.Approver);
        Func<Task<CancelRefundRequestStatus>> close = () => CancelAsync(refundId, second, action);

        ApproveRefundRequestStatus approved;
        CancelRefundRequestStatus closed;
        if (approveFirst)
        {
            (approved, closed) = await InOrderAsync(world.AttemptId, approve, close);
        }
        else
        {
            (closed, approved) = await InOrderAsync(world.AttemptId, close, approve);
        }

        Assert.Equal((approving, closing), (approved, closed));
        Assert.Equal((approvals, outcomes), (await CountAsync("RefundApprovals"), await CountAsync("RefundCancellations")));
        Assert.Equal(outcomes == 0 ? 100_000L : 0L, await ReserveAsync(world.ChargeId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_and_cancel_serialize_in_either_order(bool cancelFirst)
    {
        var world = await WorldAsync();
        var refundId = (await RequestAsync(world.ChargeId, world.Manager, Paid)).RefundId!.Value; // nothing left to reserve
        Func<Task<CancelRefundRequestStatus>> cancel = () => CancelAsync(refundId, world.Manager, RefundCancellationAction.Withdraw);
        Func<Task<CreateRefundRequestResult>> create = () => RequestAsync(world.ChargeId, world.Manager);

        if (cancelFirst)
        {
            var (cancelled, created) = await InOrderAsync(world.AttemptId, cancel, create);
            Assert.Equal((CancelRefundRequestStatus.Cancelled, CreateRefundRequestStatus.Created), (cancelled, created.Status));
            Assert.Equal(Part, await ReserveAsync(world.ChargeId));
        }
        else
        {
            var (created, cancelled) = await InOrderAsync(world.AttemptId, create, cancel);
            Assert.Equal((CreateRefundRequestStatus.NotRefundable, CancelRefundRequestStatus.Cancelled), (created.Status, cancelled));
            Assert.Equal(0L, await ReserveAsync(world.ChargeId));
        }
    }

    [Fact]
    public async Task After_cancellation_the_old_create_key_replays_without_reserving_and_a_new_request_needs_its_own_approval()
    {
        var world = await WorldAsync();
        var oldKey = NewKey();
        var old = (await RequestAsync(world.ChargeId, world.Manager, key: oldKey)).RefundId!.Value;
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(old, world.Approver));
        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(old, world.Approver, RefundCancellationAction.Cancel));
        var after = await EverythingAsync();

        Assert.Equal(new(CreateRefundRequestStatus.Replayed, old), await RequestAsync(world.ChargeId, world.Manager, key: oldKey));
        Assert.Equal(after, await EverythingAsync());

        var fresh = await RequestAsync(world.ChargeId, world.Manager); // identical content, new key
        Assert.Equal(CreateRefundRequestStatus.Created, fresh.Status);
        Assert.NotEqual(old, fresh.RefundId);
        Assert.Equal(Part, await ReserveAsync(world.ChargeId));
        Assert.Equal(CancelRefundRequestStatus.NotApproved, await CancelAsync(fresh.RefundId!.Value, world.Approver, RefundCancellationAction.Cancel));
        Assert.Equal(1L, await CountAsync("RefundApprovals"));
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(fresh.RefundId.Value, world.Approver));
    }

    [Theory]
    [InlineData(RefundCancellationAction.Reject)]
    [InlineData(RefundCancellationAction.Withdraw)]
    public async Task A_right_lost_while_a_cancellation_waits_for_its_locks_is_seen(RefundCancellationAction action)
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(world.AttemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({key})");

        var cancelling = Task.Run(() => CancelAsync(refundId, action == RefundCancellationAction.Withdraw ? world.Manager : world.Approver, action)); // past the first check
        await WaitForLockWaitAsync(key);
        if (action == RefundCancellationAction.Withdraw)
        {
            await ExecuteAsync($"""UPDATE "StaffPropertyMemberships" SET "Role" = 'FrontDesk' WHERE "StaffAccountId" = '{world.Manager}' """);
        }
        else
        {
            await RevokeAsync(world.GrantId);
        }

        await holder.RollbackAsync();

        Assert.Equal(CancelRefundRequestStatus.Forbidden, await cancelling);
        Assert.Equal((0L, 100_000L), (await CountAsync("RefundCancellations"), await ReserveAsync(world.ChargeId)));
    }

    [Fact]
    public async Task A_revocation_that_comes_after_the_grant_check_waits_until_the_cancellation_has_committed()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var revoke = new RevokeDuringInsert(Factory.ConnectionString, world.GrantId, "RefundCancellations");

        Assert.Equal(CancelRefundRequestStatus.Cancelled, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, interceptors: [revoke]));

        await revoke.Revoking!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(revoke.WasWaiting);
        Assert.Equal(1L, await CountAsync("RefundCancellations"));
    }

    [Fact]
    public async Task A_failure_after_the_payment_rows_are_written_leaves_nothing()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(refundId, world.Approver));
        var before = await EverythingAsync();
        // Fails the outcome insert from inside the transaction, and reports what it could already see there.
        await ExecuteAsync(
            """
            CREATE FUNCTION p1_test_fail() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'p1-test status=% reserve=%', (SELECT "RefundStatus" FROM "PaymentTransactions" WHERE "Kind" = 'Refund'), (SELECT sum("RefundReservedTotal") FROM "PaymentTransactions");
            END $$;
            CREATE TRIGGER p1_test_fail AFTER INSERT ON "RefundCancellations" FOR EACH ROW EXECUTE FUNCTION p1_test_fail();
            """);
        await using var context = NewContext();
        var store = new RefundRequestStore(context, Factory.Clock);
        var command = new CancelRefundRequest(PropertyId, refundId, world.Approver, RefundCancellationAction.Cancel, NewKey(), CancelCode, Note);
        try
        {
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => store.CancelRefundRequestAsync(command, CancellationToken.None));
            Assert.Contains("p1-test status=Cancelled reserve=0", failure.InnerException!.Message, StringComparison.Ordinal);
            Assert.Empty(context.ChangeTracker.Entries());
            Assert.Equal(before, await EverythingAsync());
        }
        finally
        {
            await ExecuteAsync("""DROP TRIGGER p1_test_fail ON "RefundCancellations"; DROP FUNCTION p1_test_fail();""");
        }

        // The same context and command afterwards: nothing stale was left behind.
        Assert.Equal(CancelRefundRequestStatus.Cancelled, await store.CancelRefundRequestAsync(command, CancellationToken.None));
        Assert.Equal(0L, await ReserveAsync(world.ChargeId));
    }

    [Theory]
    [InlineData(true, CancelRefundRequestStatus.Replayed)]
    [InlineData(false, CancelRefundRequestStatus.Cancelled)]
    public async Task An_unknown_commit_is_read_back_by_sending_the_identical_command(bool committed, CancelRefundRequestStatus readback)
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        await RequestAsync(world.ChargeId, world.Manager);
        var key = NewKey();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key, interceptors: [new FailCommit(committed)]));
        Assert.Contains("p1-test commit", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal((committed ? 1L : 0L, committed ? Part : Part + 100_000), (await CountAsync("RefundCancellations"), await ReserveAsync(world.ChargeId)));

        Assert.Equal(readback, await CancelAsync(refundId, world.Approver, RefundCancellationAction.Reject, key));
        Assert.Equal((1L, Part), (await CountAsync("RefundCancellations"), await ReserveAsync(world.ChargeId)));
    }

    [Fact]
    public async Task The_database_refuses_an_outcome_that_does_not_match_its_request_and_never_changes_one()
    {
        var world = await WorldAsync();
        var approved = await RequestedAsync(world);
        var open = await RequestedAsync(world);
        var live = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(approved, world.Approver));
        var managerGrant = await GrantAsync(world.Manager);
        var second = await ApproverAsync();
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "RefundStatus" = 'Cancelled' WHERE "Id" IN ('{approved}', '{open}') """);
        var (approver, grant, requester) = (world.Approver, $"'{world.GrantId}'", world.Manager);

        // What the trigger refuses: the wrong action for the approval state, a row that is not Cancelled, another Charge.
        foreach (var sql in new[]
                 {
                     RawOutcome(approved, "Reject", approver, grant), RawOutcome(approved, "Withdraw", requester, "NULL", "NULL"),
                     RawOutcome(open, "Cancel", approver, grant), RawOutcome(live, "Reject", approver, grant), RawOutcome(open, "Reject", approver, grant, charge: $"'{Guid.NewGuid()}'")
                 })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Contains("thebha_refund_cancellation_violation", refused.MessageText, StringComparison.Ordinal);
        }

        foreach (var (sql, constraint) in new[]
                 {
                     (RawOutcome(open, "Reject", requester, $"'{managerGrant}'"), "CK_RefundCancellations_Actor"),
                     (RawOutcome(open, "Withdraw", approver, "NULL", "NULL"), "CK_RefundCancellations_Actor"),
                     (RawOutcome(open, "Reject", approver, "NULL", "NULL"), "CK_RefundCancellations_Grant"),
                     (RawOutcome(open, "Reject", approver, grant, "NULL"), "CK_RefundCancellations_Grant"),
                     (RawOutcome(open, "Reject", approver, grant, "'Execute'"), "CK_RefundCancellations_Grant"),
                     (RawOutcome(open, "Withdraw", requester, $"'{managerGrant}'"), "CK_RefundCancellations_Grant"),
                     (RawOutcome(open, "Reject", approver, grant, code: "guest"), "CK_RefundCancellations_ReasonCode"),
                     (RawOutcome(open, "Reject", approver, grant, code: "GUEST\n"), "CK_RefundCancellations_ReasonCode"),
                     (RawOutcome(open, "Reject", approver, grant, note: "  "), "CK_RefundCancellations_Note"),
                     (RawOutcome(open, "Reject", second, grant), "FK_RefundCancellations_StaffRefundGrants_GrantId_ActorStaffId_~")
                 })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Equal(constraint, refused.ConstraintName);
        }

        Assert.Equal(0L, await CountAsync("RefundCancellations"));
        await ExecuteAsync(RawOutcome(approved, "Cancel", approver, grant)); // the controls: matching rows are accepted
        await ExecuteAsync(RawOutcome(open, "Withdraw", requester, "NULL", "NULL"));
        var twice = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(RawOutcome(open, "Reject", approver, grant)));
        Assert.Equal("PK_RefundCancellations", twice.ConstraintName);
        var stored = await EverythingAsync();
        foreach (var sql in new[] { """UPDATE "RefundCancellations" SET "Note" = 'rewritten' """, """DELETE FROM "RefundCancellations" """ })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Contains("thebha_refund_append_only", refused.MessageText, StringComparison.Ordinal);
        }

        Assert.Equal(stored, await EverythingAsync());
    }

    // ---------- fixtures ----------

    private async Task<CancelRefundRequestStatus> CancelAsync(
        Guid refundId, Guid actor, RefundCancellationAction action, string? key = null, string code = CancelCode, string note = Note, Guid? property = null, IInterceptor[]? interceptors = null)
    {
        await using var context = NewContext(interceptors ?? []);
        return await new RefundRequestStore(context, Factory.Clock).CancelRefundRequestAsync(
            new CancelRefundRequest(property ?? PropertyId, refundId, actor, action, key ?? NewKey(), code, note), CancellationToken.None);
    }

    private async Task ChangeRefundAsync(Guid refundId, Action<PaymentTransaction, PaymentTransaction> change)
    {
        await using var context = NewContext();
        var refund = await context.PaymentTransactions.SingleAsync(row => row.Id == refundId);
        var charge = await context.PaymentTransactions.SingleAsync(row => row.Id == refund.OriginalTransactionId);
        change(refund, charge);
        await context.SaveChangesAsync();
    }

    private Task<string> RequestAndApprovalAsync() => ScalarAsync<string>(
        """
        SELECT (SELECT coalesce(string_agg(to_jsonb(r)::text, '|' ORDER BY "RefundId"), '') FROM "RefundRequests" r) || '#' ||
               (SELECT coalesce(string_agg(to_jsonb(a)::text, '|' ORDER BY "RefundId"), '') FROM "RefundApprovals" a) AS "Value"
        """);

    private async Task<(State, string, string)> EverythingAsync() => (await StateAsync(), await RequestAndApprovalAsync(),
        await ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(c)::text, '|' ORDER BY "RefundId"), '') AS "Value" FROM "RefundCancellations" c"""));

    private static string RawOutcome(
        Guid refundId, string action, Guid actor, string grant, string grantAction = "'Approve'", string code = "RAW", string note = "raw", string charge = "\"ChargeId\"") =>
        $"""
        INSERT INTO "RefundCancellations" ("RefundId", "ChargeId", "PropertyId", "RequesterStaffId", "ContentDigest", "Action", "ActorStaffId", "GrantId", "GrantAction", "CancellationKey", "ReasonCode", "Note", "CancelledAtUtc")
        SELECT "RefundId", {charge}, "PropertyId", "RequesterStaffId", "ContentDigest", '{action}', '{actor}', {grant}, {grantAction}, '{Guid.NewGuid()}', '{code}', '{note}', now() FROM "RefundRequests" WHERE "RefundId" = '{refundId}'
        """;

    /// <summary>Starts the first call while the attempt's lock is held elsewhere, then the second once the first is queued: PostgreSQL grants the lock in that order.</summary>
    private async Task<(TFirst, TSecond)> InOrderAsync<TFirst, TSecond>(Guid attemptId, Func<Task<TFirst>> first, Func<Task<TSecond>> second)
    {
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({key})");
        var firstCall = Task.Run(first);
        await WaitForLockWaitAsync(key);
        var secondCall = Task.Run(second);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var waiting = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(waiting) < 2)
        {
            await Task.Delay(50, timeout.Token);
        }

        await holder.RollbackAsync();
        return (await firstCall, await secondCall);
    }

    /// <summary>Fails the commit, either before it reaches the database or after it has succeeded there: the caller sees the same kind of failure.</summary>
    private sealed class FailCommit(bool afterCommit) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            afterCommit ? base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken) : throw new TimeoutException("p1-test commit not sent");

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            afterCommit ? throw new TimeoutException("p1-test commit sent, answer lost") : base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }
}
