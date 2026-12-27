using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TheBha.Application.Payments;
using TheBha.Domain.Common;
using TheBha.Domain.Payments;
using TheBha.Domain.Properties;
using TheBha.Infrastructure.Identity;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// PR17 P1 on PostgreSQL: the two internal refund steps. A request reserves part of the charge and writes its two rows in one transaction, once per key; an approval is one row by another person under an unrevoked grant and moves no money.
/// Grants and memberships are fixtures; nothing registers the store.
/// </summary>
[Collection(PostgreSqlCollection.Name)]
public sealed partial class RefundRequestStoreTests(PostgreSqlWebApplicationFactory factory) : PaymentAttemptCoreSupport(factory)
{
    private const long Paid = 1_500_000;
    private const long Part = 400_000;
    private static DateTimeOffset Now => FixedUtc.AddHours(1);

    private sealed record World(Guid ChargeId, Guid AttemptId, Guid Manager, Guid Approver, Guid GrantId);

    // ---------- create ----------

    [Fact]
    public async Task Create_writes_one_request_and_one_refund_row_reserves_once_and_a_replay_writes_nothing()
    {
        var world = await WorldAsync();
        var key = NewKey();
        var log = new LockLog();

        var created = await RequestAsync(world.ChargeId, world.Manager, key: key, reason: "  guest paid twice  ", interceptors: [log, new CommitLog(log)]);

        Assert.Equal(CreateRefundRequestStatus.Created, created.Status);
        var refundId = Assert.NotNull(created.RefundId);
        await using (var context = NewContext())
        {
            var refund = await context.PaymentTransactions.SingleAsync(row => row.Id == refundId);
            var request = await context.RefundRequests.SingleAsync();
            var charge = await context.PaymentTransactions.SingleAsync(row => row.Id == world.ChargeId);
            Assert.Equal((PaymentRefundStatus.Requested, Part, world.ChargeId), (refund.RefundStatus!.Value, refund.Amount, refund.OriginalTransactionId!.Value));
            Assert.Equal((refundId, world.ChargeId, PropertyId, Part, world.Manager, "guest paid twice", Now), (request.RefundId, request.ChargeId, request.PropertyId, request.Amount, request.RequesterStaffId, request.Reason, request.CreatedAtUtc));
            Assert.Equal(RefundRequest.Digest(world.ChargeId, PropertyId, Part, world.Manager, "guest paid twice"), request.ContentDigest);
            Assert.Equal(request.ContentDigest, refund.RequestFingerprint);
            Assert.Equal(Part, charge.RefundReservedTotal);
        }

        Assert.Equal(
            [
                "lock:" + BookingAdvisoryLockKeys.ForPaymentAttempt(world.AttemptId),
                "lock:" + BookingAdvisoryLockKeys.ForPaymentTransaction(FakeProvider, "txn_1"),
                "commit"
            ],
            log.Events);

        var after = await StateAsync();
        Assert.Equal(new(CreateRefundRequestStatus.Replayed, refundId), await RequestAsync(world.ChargeId, world.Manager, key: key, reason: "guest paid twice"));
        Assert.Equal(after, await StateAsync());
    }

    [Fact]
    public async Task A_replay_of_a_request_for_the_whole_charge_is_not_refused_on_its_own_reserve()
    {
        var world = await WorldAsync();
        var key = NewKey();
        var created = await RequestAsync(world.ChargeId, world.Manager, Paid, key);
        var after = await StateAsync();

        Assert.Equal(new(CreateRefundRequestStatus.Replayed, created.RefundId), await RequestAsync(world.ChargeId, world.Manager, Paid, key));
        Assert.Equal(after, await StateAsync());
    }

    [Fact]
    public async Task The_same_key_with_other_content_is_refused_and_writes_nothing()
    {
        var world = await WorldAsync();
        var otherManager = await StaffAsync(StaffRole.Manager);
        var otherCharge = await ChargeAsync(world.AttemptId, "txn_2");
        var key = NewKey();
        await RequestAsync(world.ChargeId, world.Manager, key: key);
        var before = await StateAsync();
        var conflict = new CreateRefundRequestResult(CreateRefundRequestStatus.KeyConflict);

        Assert.Equal(conflict, await RequestAsync(world.ChargeId, world.Manager, Part + 1, key));
        Assert.Equal(conflict, await RequestAsync(world.ChargeId, world.Manager, key: key, reason: "another reason"));
        Assert.Equal(conflict, await RequestAsync(world.ChargeId, otherManager, key: key));
        Assert.Equal(conflict, await RequestAsync(otherCharge, world.Manager, key: key));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task The_charge_cap_and_disposition_stay_the_domain_rule()
    {
        var world = await WorldAsync();
        var pending = await ChargeAsync(world.AttemptId, "txn_pending", underReview: false);
        var refused = new CreateRefundRequestResult(CreateRefundRequestStatus.NotRefundable);
        var before = await StateAsync();

        Assert.Equal(refused, await RequestAsync(world.ChargeId, world.Manager, Paid + 1));
        Assert.Equal(refused, await RequestAsync(world.ChargeId, world.Manager, 0));
        Assert.Equal(refused, await RequestAsync(pending, world.Manager));
        Assert.Equal(before, await StateAsync());

        Assert.Equal(CreateRefundRequestStatus.Created, (await RequestAsync(world.ChargeId, world.Manager, Paid - Part)).Status);
        Assert.Equal(refused, await RequestAsync(world.ChargeId, world.Manager, Part + 1));
        Assert.Equal(CreateRefundRequestStatus.Created, (await RequestAsync(world.ChargeId, world.Manager, Part)).Status);
        Assert.Equal(Paid, await ReserveAsync(world.ChargeId));
    }

    [Fact]
    public async Task Only_an_active_manager_of_the_charges_own_property_can_request()
    {
        var world = await WorldAsync();
        var other = await PropertyAsync();
        var frontDesk = await StaffAsync(StaffRole.FrontDesk);
        var elsewhere = await StaffAsync(StaffRole.Manager, other);
        var disabled = await StaffAsync(StaffRole.Manager);
        await DisableAsync(disabled);
        var unlinked = await ChargeAsync(null, "txn_unlinked");
        var before = await StateAsync();
        var forbidden = new CreateRefundRequestResult(CreateRefundRequestStatus.Forbidden);
        var notFound = new CreateRefundRequestResult(CreateRefundRequestStatus.NotFound);

        Assert.Equal(forbidden, await RequestAsync(world.ChargeId, frontDesk));
        Assert.Equal(forbidden, await RequestAsync(world.ChargeId, elsewhere));
        Assert.Equal(forbidden, await RequestAsync(world.ChargeId, disabled));
        Assert.Equal(notFound, await RequestAsync(world.ChargeId, elsewhere, property: other)); // their own route, a charge of another Property
        Assert.Equal(notFound, await RequestAsync(unlinked, world.Manager)); // no attempt, so no provable Property
        Assert.Equal(notFound, await RequestAsync(Guid.NewGuid(), world.Manager));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Two_concurrent_creates_with_one_key_make_one_request_and_reserve_once()
    {
        var world = await WorldAsync();
        var key = NewKey();

        var results = await QueuedOnAttemptAsync(world.AttemptId,
            () => RequestAsync(world.ChargeId, world.Manager, key: key),
            () => RequestAsync(world.ChargeId, world.Manager, key: key));

        Assert.Equal([CreateRefundRequestStatus.Created, CreateRefundRequestStatus.Replayed], results.Select(result => result.Status).Order());
        Assert.Equal(results[0].RefundId, results[1].RefundId);
        Assert.Equal((1L, 1L, Part), (await CountAsync("RefundRequests"), await RefundRowsAsync(), await ReserveAsync(world.ChargeId)));
    }

    [Fact]
    public async Task Two_concurrent_keys_that_together_exceed_the_charge_make_one_request_and_refuse_the_other_cleanly()
    {
        var world = await WorldAsync();

        var results = await QueuedOnAttemptAsync(world.AttemptId,
            () => RequestAsync(world.ChargeId, world.Manager, 1_000_000),
            () => RequestAsync(world.ChargeId, world.Manager, 1_000_000));

        Assert.Equal([CreateRefundRequestStatus.Created, CreateRefundRequestStatus.NotRefundable], results.Select(result => result.Status).Order());
        Assert.Equal((1L, 1L, 1_000_000L), (await CountAsync("RefundRequests"), await RefundRowsAsync(), await ReserveAsync(world.ChargeId)));
    }

    [Fact]
    public async Task One_key_raced_on_two_charges_is_stopped_by_the_unique_key_and_the_loser_keeps_no_reserve()
    {
        var world = await WorldAsync();
        var second = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(offset: 5), NewKey(), NewToken())).Attempt);
        Factory.Clock.UtcNow = Now;
        var otherCharge = await ChargeAsync(second.AttemptId, "txn_2", reference: second.ProviderReference);
        var key = NewKey();
        var barrier = new AfterKeyLookup(2); // both have found the key unused before either writes

        var results = await Task.WhenAll(
            Task.Run(() => RequestAsync(world.ChargeId, world.Manager, key: key, interceptors: [barrier])),
            Task.Run(() => RequestAsync(otherCharge, world.Manager, key: key, interceptors: [barrier])));

        Assert.Equal(2, barrier.Arrived); // so the refusal below came from the unique index, not from the lookup
        Assert.Equal([CreateRefundRequestStatus.Created, CreateRefundRequestStatus.KeyConflict], results.Select(result => result.Status).Order());
        Assert.Equal((1L, 1L), (await CountAsync("RefundRequests"), await RefundRowsAsync()));
        var reserves = new[] { await ReserveAsync(world.ChargeId), await ReserveAsync(otherCharge) };
        Assert.Equal([0L, Part], reserves.Order());
    }

    [Fact]
    public async Task A_failure_after_the_refund_row_and_reserve_are_written_leaves_nothing()
    {
        var world = await WorldAsync();
        var before = await StateAsync();
        // Fails the second insert from inside the transaction, and reports what it could already see there.
        await ExecuteAsync(
            """
            CREATE FUNCTION p1_test_fail() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'p1-test refunds=% reserve=%', (SELECT count(*) FROM "PaymentTransactions" WHERE "Kind" = 'Refund'), (SELECT sum("RefundReservedTotal") FROM "PaymentTransactions");
            END $$;
            CREATE CONSTRAINT TRIGGER p1_test_fail AFTER INSERT ON "RefundRequests" DEFERRABLE INITIALLY IMMEDIATE FOR EACH ROW EXECUTE FUNCTION p1_test_fail();
            """);
        await using var context = NewContext();
        var store = new RefundRequestStore(context, Factory.Clock);
        var command = new CreateRefundRequest(PropertyId, world.ChargeId, world.Manager, NewKey(), Part, "partial");
        try
        {
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => store.CreateRefundRequestAsync(command, CancellationToken.None));
            Assert.Contains($"p1-test refunds=1 reserve={Part}", failure.InnerException!.Message, StringComparison.Ordinal);
            Assert.Empty(context.ChangeTracker.Entries());
            Assert.Equal(before, await StateAsync());
        }
        finally
        {
            await ExecuteAsync("""DROP TRIGGER p1_test_fail ON "RefundRequests"; DROP FUNCTION p1_test_fail();""");
        }

        // The same context and key afterwards: nothing stale was left behind.
        Assert.Equal(CreateRefundRequestStatus.Created, (await store.CreateRefundRequestAsync(command, CancellationToken.None)).Status);
        Assert.Equal(Part, await ReserveAsync(world.ChargeId));
    }

    // ---------- approve ----------

    [Fact]
    public async Task Approve_records_one_decision_with_its_digest_and_changes_no_money()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var second = await ApproverAsync();
        var before = await StateAsync();
        Factory.Clock.UtcNow = Now.AddMinutes(10);

        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(refundId, world.Approver));

        await using (var context = NewContext())
        {
            var approval = await context.RefundApprovals.SingleAsync();
            var request = await context.RefundRequests.SingleAsync();
            Assert.Equal((refundId, PropertyId, world.Manager, world.Approver, world.GrantId, "checked the statement", Now.AddMinutes(10)),
                (approval.RefundId, approval.PropertyId, approval.RequesterStaffId, approval.ApproverStaffId, approval.GrantId, approval.Basis, approval.ApprovedAtUtc));
            Assert.Equal(request.ContentDigest, approval.ContentDigest);
        }

        Assert.Equal(before with { Approvals = 1 }, await StateAsync()); // only the approval: payment rows, requests and folio untouched
        var approved = await StateAsync();
        Assert.Equal(ApproveRefundRequestStatus.AlreadyApproved, await ApproveAsync(refundId, world.Approver));
        Assert.Equal(ApproveRefundRequestStatus.AlreadyApproved, await ApproveAsync(refundId, second));
        Assert.Equal(approved, await StateAsync());
    }

    [Fact]
    public async Task The_requester_cannot_approve_not_in_the_store_and_not_by_raw_insert()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var grant = await GrantAsync(world.Manager);
        var before = await StateAsync();

        Assert.Equal(ApproveRefundRequestStatus.SelfApproval, await ApproveAsync(refundId, world.Manager));
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(RawApproval(world.Manager, grant)));
        Assert.Equal("CK_RefundApprovals_Approver", refused.ConstraintName);
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Approve_needs_an_unrevoked_approve_grant_of_an_active_account_at_the_requests_property()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var other = await PropertyAsync();
        var none = await StaffAsync(StaffRole.Manager); // no role implies a grant
        var executeOnly = await StaffAsync();
        await GrantAsync(executeOnly, action: "Execute");
        var elsewhere = await StaffAsync();
        var elsewhereGrant = await GrantAsync(elsewhere, other);
        var revoked = await StaffAsync();
        await RevokeAsync(await GrantAsync(revoked));
        var disabled = await ApproverAsync();
        await DisableAsync(disabled);
        var before = await StateAsync();

        foreach (var staff in new[] { none, executeOnly, elsewhere, revoked, disabled })
        {
            Assert.Equal(ApproveRefundRequestStatus.Forbidden, await ApproveAsync(refundId, staff));
        }

        Assert.Equal(ApproveRefundRequestStatus.NotFound, await ApproveAsync(refundId, elsewhere, other));
        Assert.Equal(ApproveRefundRequestStatus.NotFound, await ApproveAsync(Guid.NewGuid(), world.Approver));
        // The database refuses a grant of another Staff, Property or action even without the store.
        foreach (var (approver, grant) in new[] { (none, world.GrantId), (elsewhere, elsewhereGrant) })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(RawApproval(approver, grant)));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
        }

        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task A_later_revocation_keeps_the_approval_and_stops_the_next_one()
    {
        var world = await WorldAsync();
        var first = await RequestedAsync(world);
        var second = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(first, world.Approver));

        await RevokeAsync(world.GrantId);

        Assert.Equal(ApproveRefundRequestStatus.Forbidden, await ApproveAsync(second, world.Approver));
        Assert.Equal(1L, await CountAsync("RefundApprovals"));
    }

    [Fact]
    public async Task Two_concurrent_approvers_leave_exactly_one_approval()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var second = await ApproverAsync();

        var results = await QueuedOnAttemptAsync(world.AttemptId, () => ApproveAsync(refundId, world.Approver), () => ApproveAsync(refundId, second));

        Assert.Equal([ApproveRefundRequestStatus.Approved, ApproveRefundRequestStatus.AlreadyApproved], results.Order());
        Assert.Equal(1L, await CountAsync("RefundApprovals"));
    }

    [Fact]
    public async Task A_revocation_committed_while_approve_waits_for_its_locks_is_seen()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(world.AttemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({key})");

        var approving = Task.Run(() => ApproveAsync(refundId, world.Approver)); // past the first check, waiting for the attempt
        await WaitForLockWaitAsync(key);
        await RevokeAsync(world.GrantId);
        await holder.RollbackAsync();

        Assert.Equal(ApproveRefundRequestStatus.Forbidden, await approving);
        Assert.Equal(0L, await CountAsync("RefundApprovals"));
    }

    [Fact]
    public async Task A_revocation_that_comes_after_the_grant_check_waits_until_the_approval_has_committed()
    {
        var world = await WorldAsync();
        var refundId = await RequestedAsync(world);
        var revoke = new RevokeDuringInsert(Factory.ConnectionString, world.GrantId);

        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(refundId, world.Approver, interceptors: [revoke]));

        await revoke.Revoking!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(revoke.WasWaiting);
        Assert.Equal(1L, await CountAsync("RefundApprovals"));
        Assert.Equal(1L, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "StaffRefundGrants" WHERE "RevokedAtUtc" IS NOT NULL"""));
    }

    [Fact]
    public async Task Approve_refuses_a_request_that_moved_on_or_whose_content_drifted_and_the_evidence_rows_cannot_change()
    {
        var world = await WorldAsync();
        var drifted = await RequestedAsync(world);
        var cancelled = await RequestedAsync(world);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "Amount" = {Part - 1} WHERE "Id" = '{drifted}' """);
        await ExecuteAsync($"""UPDATE "PaymentTransactions" SET "RefundStatus" = 'Cancelled' WHERE "Id" = '{cancelled}' """);

        Assert.Equal(ApproveRefundRequestStatus.ContentMismatch, await ApproveAsync(drifted, world.Approver));
        Assert.Equal(ApproveRefundRequestStatus.NotRequested, await ApproveAsync(cancelled, world.Approver));
        Assert.Equal(0L, await CountAsync("RefundApprovals"));

        var approved = await RequestedAsync(world);
        Assert.Equal(ApproveRefundRequestStatus.Approved, await ApproveAsync(approved, world.Approver));
        var before = await StateAsync();
        foreach (var sql in new[]
                 {
                     """UPDATE "RefundRequests" SET "Reason" = 'rewritten' """, """DELETE FROM "RefundRequests" """,
                     """UPDATE "RefundApprovals" SET "Basis" = 'rewritten' """, """DELETE FROM "RefundApprovals" """,
                     """DELETE FROM "StaffRefundGrants" """, """UPDATE "StaffRefundGrants" SET "Action" = 'Execute' """
                 })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }

        // A request row for a refund that is not at that Property is refused at insert.
        var other = await PropertyAsync();
        var bare = Guid.NewGuid();
        var binding = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            $"""
            INSERT INTO "RefundRequests" ("RefundId", "RefundKind", "ChargeId", "ChargeKind", "PropertyId", "Amount", "CurrencyCode", "Reason", "RequesterStaffId", "ContentDigest", "CreatedAtUtc")
            SELECT '{bare}', 'Refund', "ChargeId", 'Charge', '{other}', "Amount", "CurrencyCode", "Reason", "RequesterStaffId", "ContentDigest", "CreatedAtUtc" FROM "RefundRequests" WHERE "RefundId" = '{approved}'
            """));
        Assert.Contains("thebha_refund_request_binding_violation", binding.MessageText, StringComparison.Ordinal);
        Assert.Equal(before, await StateAsync());
    }

    // ---------- malformed commands ----------

    [Theory]
    [InlineData("Create.PropertyId")]
    [InlineData("Create.ChargeId")]
    [InlineData("Create.RequesterStaffId")]
    [InlineData("Approve.PropertyId")]
    [InlineData("Approve.RefundId")]
    [InlineData("Approve.ApproverStaffId")]
    public async Task An_empty_required_id_is_refused_before_any_database_use(string field)
    {
        var world = await WorldAsync();
        var create = new CreateRefundRequest(PropertyId, world.ChargeId, world.Manager, NewKey(), Part, "duplicate payment");
        var approve = new ApproveRefundRequest(PropertyId, field.StartsWith("Approve", StringComparison.Ordinal) ? await RequestedAsync(world) : Guid.NewGuid(), world.Approver, "checked the statement");
        Func<RefundRequestStore, Task> malformed = field switch
        {
            "Create.PropertyId" => store => store.CreateRefundRequestAsync(create with { PropertyId = Guid.Empty }, CancellationToken.None),
            "Create.ChargeId" => store => store.CreateRefundRequestAsync(create with { ChargeId = Guid.Empty }, CancellationToken.None),
            "Create.RequesterStaffId" => store => store.CreateRefundRequestAsync(create with { RequesterStaffId = Guid.Empty }, CancellationToken.None),
            "Approve.PropertyId" => store => store.ApproveRefundRequestAsync(approve with { PropertyId = Guid.Empty }, CancellationToken.None),
            "Approve.RefundId" => store => store.ApproveRefundRequestAsync(approve with { RefundId = Guid.Empty }, CancellationToken.None),
            "Approve.ApproverStaffId" => store => store.ApproveRefundRequestAsync(approve with { ApproverStaffId = Guid.Empty }, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var refusedUse = new DatabaseUse();
        await using (var context = NewContext(refusedUse))
        {
            var refused = await Assert.ThrowsAsync<DomainException>(() => malformed(new RefundRequestStore(context, Factory.Clock)));
            Assert.Equal($"{field[(field.IndexOf('.') + 1)..]} is required.", refused.Message);
        }

        Assert.Equal(0, refusedUse.Count);

        // The control: the unaltered command succeeds, and the same observer does see its database use.
        var validUse = new DatabaseUse();
        if (field.StartsWith("Create", StringComparison.Ordinal))
        {
            await using var context = NewContext(validUse);
            Assert.Equal(CreateRefundRequestStatus.Created, (await new RefundRequestStore(context, Factory.Clock).CreateRefundRequestAsync(create, CancellationToken.None)).Status);
        }
        else
        {
            await using var context = NewContext(validUse);
            Assert.Equal(ApproveRefundRequestStatus.Approved, await new RefundRequestStore(context, Factory.Clock).ApproveRefundRequestAsync(approve, CancellationToken.None));
        }

        Assert.True(validUse.Count > 0);
    }

    // ---------- neither ----------

    [Fact]
    public void The_digest_changes_with_every_field_and_ignores_only_surrounding_space()
    {
        var charge = Guid.NewGuid();
        var property = Guid.NewGuid();
        var staff = Guid.NewGuid();
        var digest = RefundRequest.Digest(charge, property, Part, staff, "reason");

        Assert.Equal(digest, RefundRequest.Digest(charge, property, Part, staff, " reason "));
        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.DoesNotContain(digest, new[]
        {
            RefundRequest.Digest(Guid.NewGuid(), property, Part, staff, "reason"), RefundRequest.Digest(charge, Guid.NewGuid(), Part, staff, "reason"),
            RefundRequest.Digest(charge, property, Part + 1, staff, "reason"), RefundRequest.Digest(charge, property, Part, Guid.NewGuid(), "reason"),
            RefundRequest.Digest(charge, property, Part, staff, "Reason")
        });
    }

    [Fact]
    public void Nothing_registers_the_store()
    {
        using var host = Host();
        using var scope = host.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IRefundRequestStore>());
        Assert.Null(scope.ServiceProvider.GetService<RefundRequestStore>());
    }

    // ---------- fixtures ----------

    /// <summary>One attempt, its matching Charge held for review, a Manager of the Property and another person holding its Approve grant.</summary>
    private async Task<World> WorldAsync()
    {
        await SeedAsync();
        var attempt = Assert.IsType<PaymentAttemptView>((await CreateAsync(Req(), NewKey(), NewToken())).Attempt);
        Factory.Clock.UtcNow = Now;
        var charge = await ChargeAsync(attempt.AttemptId, "txn_1", reference: attempt.ProviderReference);
        var manager = await StaffAsync(StaffRole.Manager);
        var approver = await StaffAsync();
        return new World(charge, attempt.AttemptId, manager, approver, await GrantAsync(approver));
    }

    private async Task<Guid> ChargeAsync(Guid? attemptId, string transactionId, bool underReview = true, string reference = "bha_ref")
    {
        await using var context = NewContext();
        var charge = PaymentTransaction.NewCharge(Guid.NewGuid(), FakeProvider, reference, transactionId, Paid, "VND", attemptId, Now);
        if (underReview)
        {
            charge.MarkUnderReview(PaymentReviewReason.NoStockLate, Now);
        }

        context.PaymentTransactions.Add(charge);
        await context.SaveChangesAsync();
        return charge.Id;
    }

    private async Task<Guid> StaffAsync(string? role = null, Guid? property = null)
    {
        await using var context = NewContext();
        var id = Guid.NewGuid();
        var email = $"refund-{id:N}@example.com";
        context.StaffAccounts.Add(new StaffAccount
        {
            Id = id,
            Email = email,
            UserName = email,
            NormalizedEmail = email.ToUpperInvariant(),
            NormalizedUserName = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            CreatedAtUtc = Now
        });
        if (role is not null)
        {
            context.StaffPropertyMemberships.Add(new StaffPropertyMembership { StaffAccountId = id, PropertyId = property ?? PropertyId, Role = role, CreatedAtUtc = Now });
        }

        await context.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> GrantAsync(Guid staff, Guid? property = null, string action = "Approve")
    {
        await using var context = NewContext();
        var grant = new StaffRefundGrant { Id = Guid.NewGuid(), StaffAccountId = staff, PropertyId = property ?? PropertyId, Action = action, GrantedAtUtc = Now };
        context.StaffRefundGrants.Add(grant);
        await context.SaveChangesAsync();
        return grant.Id;
    }

    private async Task<Guid> ApproverAsync()
    {
        var staff = await StaffAsync();
        await GrantAsync(staff);
        return staff;
    }

    private async Task<Guid> PropertyAsync()
    {
        await using var context = NewContext();
        var property = new Property(Guid.NewGuid(), "Other", $"other-{Guid.NewGuid():N}", null, "1 Street", "Da Nang", "Vietnam", "Asia/Ho_Chi_Minh", new TimeOnly(14, 0), new TimeOnly(12, 0), true, Now);
        context.Add(property);
        await context.SaveChangesAsync();
        return property.Id;
    }

    private Task RevokeAsync(Guid grantId) => ExecuteAsync($"""UPDATE "StaffRefundGrants" SET "RevokedAtUtc" = "GrantedAtUtc" WHERE "Id" = '{grantId}' """);

    private Task DisableAsync(Guid staff) => ExecuteAsync($"""UPDATE "StaffAccounts" SET "IsActive" = FALSE, "DisabledAtUtc" = now() WHERE "Id" = '{staff}' """);

    private async Task<CreateRefundRequestResult> RequestAsync(
        Guid charge, Guid requester, long amount = Part, string? key = null, string reason = "duplicate payment", Guid? property = null, IInterceptor[]? interceptors = null)
    {
        await using var context = NewContext(interceptors ?? []);
        return await new RefundRequestStore(context, Factory.Clock).CreateRefundRequestAsync(
            new CreateRefundRequest(property ?? PropertyId, charge, requester, key ?? NewKey(), amount, reason), CancellationToken.None);
    }

    private async Task<Guid> RequestedAsync(World world) => (await RequestAsync(world.ChargeId, world.Manager, 100_000)).RefundId!.Value;

    private async Task<ApproveRefundRequestStatus> ApproveAsync(Guid refundId, Guid approver, Guid? property = null, IInterceptor[]? interceptors = null)
    {
        await using var context = NewContext(interceptors ?? []);
        return await new RefundRequestStore(context, Factory.Clock).ApproveRefundRequestAsync(
            new ApproveRefundRequest(property ?? PropertyId, refundId, approver, "checked the statement"), CancellationToken.None);
    }

    private sealed record State(string Payments, long Requests, long Approvals, long Folio);

    private async Task<State> StateAsync() => new(
        await ScalarAsync<string>("""SELECT coalesce(string_agg(to_jsonb(t)::text, '|' ORDER BY "Id"), '') AS "Value" FROM "PaymentTransactions" t"""),
        await CountAsync("RefundRequests"), await CountAsync("RefundApprovals"), await CountAsync("FolioEntries"));

    private Task<long> ReserveAsync(Guid charge) => ScalarAsync<long>($"""SELECT "RefundReservedTotal" AS "Value" FROM "PaymentTransactions" WHERE "Id" = '{charge}' """);

    private Task<long> RefundRowsAsync() => ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentTransactions" WHERE "Kind" = 'Refund' """);

    private static string RawApproval(Guid approver, Guid grant) =>
        $"""
        INSERT INTO "RefundApprovals" ("RefundId", "PropertyId", "RequesterStaffId", "ContentDigest", "ApproverStaffId", "GrantId", "GrantAction", "Basis", "ApprovedAtUtc")
        SELECT "RefundId", "PropertyId", "RequesterStaffId", "ContentDigest", '{approver}', '{grant}', 'Approve', 'raw', now() FROM "RefundRequests"
        """;

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Starts both calls while the attempt's lock is held elsewhere, lets both queue on it, then releases it.</summary>
    private async Task<T[]> QueuedOnAttemptAsync<T>(Guid attemptId, Func<Task<T>> first, Func<Task<T>> second)
    {
        var key = BookingAdvisoryLockKeys.ForPaymentAttempt(attemptId);
        await using var connection = new NpgsqlConnection(Factory.ConnectionString);
        await connection.OpenAsync();
        await using var holder = await connection.BeginTransactionAsync();
        await RunAsync(connection, $"SELECT pg_advisory_xact_lock({key})");
        var calls = new[] { Task.Run(first), Task.Run(second) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var waiting = $"""SELECT count(*) AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND classid::bigint = {(uint)(key >> 32)} AND objid::bigint = {(uint)key} AND objsubid = 1 AND NOT granted""";
        while (await ScalarAsync<long>(waiting) < 2)
        {
            await Task.Delay(50, timeout.Token);
        }

        await holder.RollbackAsync();
        return await Task.WhenAll(calls);
    }

    /// <summary>Counts every connection opening, transaction start and command of the context it is added to.</summary>
    private sealed class DatabaseUse : DbCommandInterceptor, IDbConnectionInterceptor, IDbTransactionInterceptor
    {
        private int _count;

        public int Count => _count;

        private T Seen<T>(T value)
        {
            Interlocked.Increment(ref _count);
            return value;
        }

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(Seen(result));

        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default) => ValueTask.FromResult(Seen(result));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) => ValueTask.FromResult(Seen(result));

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => ValueTask.FromResult(Seen(result));

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) => ValueTask.FromResult(Seen(result));
    }

    private sealed class LockLog : DbCommandInterceptor
    {
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)) Events.Add("lock:" + command.Parameters[0].Value);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class CommitLog(LockLog log) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            log.Events.Add("commit");
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    /// <summary>Holds each caller right after its lookup of the request key until <paramref name="callers"/> have done it.</summary>
    private sealed class AfterKeyLookup(int callers, string column = "RefundRequestKey") : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public int Arrived => _arrived;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains($"\"{column}\" = ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrived) == callers) _all.SetResult();
                await _all.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>With the row written but not committed, revokes the grant on another connection and records whether that revocation had to wait.</summary>
    private sealed class RevokeDuringInsert(string connectionString, Guid grantId, string table = "RefundApprovals") : DbCommandInterceptor
    {
        public Task? Revoking { get; private set; }
        public bool WasWaiting { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains($"INSERT INTO \"{table}\"", StringComparison.Ordinal))
            {
                Revoking = Task.Run(async () =>
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await RunAsync(connection, $"UPDATE \"StaffRefundGrants\" SET \"RevokedAtUtc\" = \"GrantedAtUtc\" WHERE \"Id\" = '{grantId}'");
                });
                await using var watch = new NpgsqlConnection(connectionString);
                await watch.OpenAsync(cancellationToken);
                await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'UPDATE \"StaffRefundGrants\"%'", watch);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!Revoking.IsCompleted && (long)(await count.ExecuteScalarAsync(timeout.Token))! == 0)
                {
                    await Task.Delay(50, timeout.Token);
                }

                WasWaiting = !Revoking.IsCompleted;
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }
}
