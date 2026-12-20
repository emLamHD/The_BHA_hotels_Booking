using System.Reflection;
using Microsoft.EntityFrameworkCore;
using TheBha.Application.Payments;
using TheBha.Domain.Payments;
using TheBha.Infrastructure.Payments.Vnpay;
using TheBha.Infrastructure.Persistence;

namespace TheBha.IntegrationTests;

/// <summary>
/// BHA-CHECKOUT-001-PR17A9-5: an inbox row carries WHERE it came from. The internal IPN intake writes the source in the same INSERT as the event id, digest, reference and Received status (the one dedicated write); every other writer leaves it null. The observer goes to QueryDR only for that source, and a legacy
/// row with the right provider, reference, hash and <c>ipn1:</c> id but no source is refused before any attempt is read or any HTTP is sent; the intake meeting the same key answers Conflict and changes nothing. PostgreSQL, the real checkout, callbacks and answers signed by code that takes nothing from the code
/// under test. The legacy row is written by the generic inbox writer, the one that exists for the POST webhook: no UPDATE and no source is set by hand. Every code, key, host and address is made up.
/// </summary>
public sealed partial class PaymentAttemptHttpTests
{
    [Fact]
    public async Task The_intake_stores_the_source_with_the_row_in_one_insert_replays_and_a_race_keep_it_the_generic_writer_leaves_it_null_and_triage_and_refused_callbacks_make_no_inbox_row_and_the_observer_reaches_QueryDR_for_that_source()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var raw = IpnRaw(chain, KeyA);
        var evidence = await AuthenticEvidenceAsync(raw);

        // Refused callbacks and the triage branch make no inbox row at all, so none with a source.
        Assert.Equal(VnpayIpnIntakeOutcome.NotAuthentic, await IntakeAsync(IpnRaw(chain, KeyA, tmnCode: MerchantB), T1));
        Assert.Equal(VnpayIpnIntakeOutcome.ObservationRecorded, await IntakeAsync(IpnRaw(chain, KeyB, tmnCode: MerchantB), T1));
        Assert.Equal(VnpayIpnIntakeOutcome.ObservationRecorded, await IntakeAsync(OrphanRaw(), T1));
        await AssertDestinationsAsync(2, 0, "refused and triage");

        // The matched callback: one Received row, source set, read back from a new scope.
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(raw, T1));
        var row = Assert.Single(await InboxAsync());
        Assert.Equal((PaymentProviderEventSource.VnpayAuthenticatedIpn, PaymentEventProcessingStatus.Received, T1), (row.Source, row.ProcessingStatus, row.ReceivedAtUtc));
        Assert.Equal(1, await ScalarAsync<long>("""SELECT count(*) AS "Value" FROM "PaymentProviderEvents" WHERE "Source" = 'VnpayAuthenticatedIpn' """)); // stored by its name
        var held = await InboxRowsAsync();
        var others = await IntakeOtherTablesAsync();

        // Replay: a duplicate that does not write the source or the time again. The generic writer meeting the same key sees only a duplicate and does not touch the source either.
        var reordered = VnpayIpnBoundSupport.Raw(VnpayIpnBoundSupport.Fields(MerchantA, chain.TxnRef, chain.PayAmount).AsEnumerable().Reverse(), KeyA).Replace("Pay+booking+test", "Pay%20booking%20test", StringComparison.Ordinal);
        Assert.Equal(VnpayIpnIntakeOutcome.InboxDuplicate, await IntakeAsync(reordered, T2));
        await using (var context = NewContext())
        {
            var existing = await new PaymentProviderEventStore(context).TryRecordReceivedAsync(IpnProvider, evidence.ProviderEventId, evidence.ProviderReference, evidence.PayloadHash, T2, CancellationToken.None);
            Assert.Equal((evidence.PayloadHash, evidence.ProviderReference), (existing!.PayloadHash, existing.ProviderReference));
        }

        Assert.Equal(held, await InboxRowsAsync());

        // A race: two requests held at the INSERT, one row, with the source.
        await ResetInboxAsync();
        var barrier = new BothAtInsert(2, "PaymentProviderEvents");
        var pair = await Task.WhenAll(IntakeAsync(raw, T1, interceptors: barrier), IntakeAsync(raw, T1, interceptors: barrier));
        Assert.Equal([VnpayIpnIntakeOutcome.InboxReceived, VnpayIpnIntakeOutcome.InboxDuplicate], pair.Order());
        row = Assert.Single(await InboxAsync());
        Assert.Equal((PaymentProviderEventSource.VnpayAuthenticatedIpn, T1), (row.Source, row.ReceivedAtUtc));

        // The generic writer (the POST webhook's) writes a row with no source, whatever its event id looks like.
        await ResetInboxAsync();
        await using (var context = NewContext())
        {
            Assert.Null(await new PaymentProviderEventStore(context).TryRecordReceivedAsync(IpnProvider, evidence.ProviderEventId, evidence.ProviderReference, evidence.PayloadHash, T1, CancellationToken.None));
        }

        Assert.Null(Assert.Single(await InboxAsync()).Source);

        // The dedicated write takes only evidence that matched an attempt's merchant (the authenticator is the only maker of evidence): another relation, or none, is refused before anything is written.
        await ResetInboxAsync();
        var orphan = await AuthenticEvidenceAsync(OrphanRaw());
        Assert.Equal(VnpayIpnRelation.NoAttempt, orphan.Relation);
        await using (var context = NewContext())
        {
            var store = new PaymentProviderEventStore(context);
            await Assert.ThrowsAsync<ArgumentException>(() => store.TryRecordAuthenticatedIpnAsync(IpnProvider, orphan, T1, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentNullException>(() => store.TryRecordAuthenticatedIpnAsync(IpnProvider, null!, T1, CancellationToken.None));
        }

        await AssertDestinationsAsync(2, 0, "refused writes");

        // The observer reaches QueryDR for a row with the source, with nothing written.
        Assert.Equal(VnpayIpnIntakeOutcome.InboxReceived, await IntakeAsync(raw, T1));
        var written = Assert.Single(await InboxAsync());
        var heldAfter = await InboxRowsAsync();
        var handler = BoundAnswering(chain, KeyA);
        var observed = await ObserveAsync(written.Id, BoundMerchants(), handler, chain);
        Assert.Equal((VnpayInboxObservationStage.Observed, VnpayQueryDrOutcomeKind.PaymentReported, 1), (observed.Stage, observed.Outcome!.Kind, handler.Calls));
        Assert.Equal(heldAfter, await InboxRowsAsync()); // still Received, same source, content and xmin
        Assert.Equal(others, await IntakeOtherTablesAsync());
        Assert.Equal(PaymentEventProcessingStatus.Received, Assert.Single(await InboxAsync()).ProcessingStatus);
    }

    [Fact]
    public async Task A_legacy_row_with_the_right_provider_reference_hash_and_event_id_but_no_source_is_refused_by_the_observer_before_any_attempt_is_read_and_the_intake_meeting_its_key_answers_Conflict_and_changes_nothing()
    {
        await SeedAsync();
        Factory.Clock.UtcNow = FixedUtc;
        using var bound = BoundHost(new PropertyMerchantFixture(MerchantA));
        var chain = await BoundChainAsync(bound, FixedUtc.AddMinutes(12), offset: 9);
        var raw = IpnRaw(chain, KeyA);
        var evidence = await AuthenticEvidenceAsync(raw);
        var others = await IntakeOtherTablesAsync();

        // The row an older writer could have made for the same callback: the key, hash, reference, status and provider of what the intake would write, written by the generic store, so with no source.
        await using (var context = NewContext())
        {
            Assert.Null(await new PaymentProviderEventStore(context).TryRecordReceivedAsync(IpnProvider, evidence.ProviderEventId, evidence.ProviderReference, evidence.PayloadHash, T1, CancellationToken.None));
        }

        var legacy = Assert.Single(await InboxAsync());
        Assert.Equal((IpnProvider, evidence.ProviderEventId, evidence.PayloadHash, chain.Reference, PaymentEventProcessingStatus.Received, true, null), (legacy.Provider, legacy.ProviderEventId, legacy.PayloadHash, legacy.ProviderReference, legacy.ProcessingStatus, legacy.SignatureValid, legacy.Source));
        var held = await InboxRowsAsync();

        // The observer: refused for its source, before the attempt table and before HTTP, although every other check passes.
        var spy = new VnpayIpnBoundSupport.CountingReader((_, _) => new PaymentAttemptQuerySession(long.Parse(chain.PayAmount) / 100, chain.PayDate, MerchantA));
        var handler = BoundAnswering(chain, KeyA);
        var refused = await ObserveAsync(legacy.Id, BoundMerchants(), handler, chain, sessions: spy);
        Assert.Equal((VnpayInboxObservationStage.RowRefused, VnpayInboxRowRefusal.SourceNotAuthenticatedIpn, null, 0, 0), (refused.Stage, refused.RowRefusal, refused.Lookup, spy.Asked.Count, handler.Calls));

        // The intake meeting the same key: Conflict. It does not give the old row a source, even though hash and reference match, and it writes nothing.
        Assert.Equal(VnpayIpnIntakeOutcome.InboxConflict, await IntakeAsync(raw, T2));
        var after = Assert.Single(await InboxAsync());
        Assert.Equal((legacy.Id, null, T1), (after.Id, after.Source, after.ReceivedAtUtc));
        Assert.Equal(held, await InboxRowsAsync()); // source, content, time and xmin
        await AssertDestinationsAsync(0, 1, "legacy conflict");

        // And the observer still refuses it afterwards.
        var again = await ObserveAsync(legacy.Id, BoundMerchants(), handler, chain, sessions: spy);
        Assert.Equal((VnpayInboxRowRefusal.SourceNotAuthenticatedIpn, 0, 0), (again.RowRefusal, spy.Asked.Count, handler.Calls));
        Assert.Equal(others, await IntakeOtherTablesAsync());
    }

    [Fact]
    public void Only_the_dedicated_write_sets_the_source_and_the_generic_port_has_no_parameter_for_it()
    {
        var generic = typeof(IPaymentProviderEventStore).GetMethod(nameof(IPaymentProviderEventStore.TryRecordReceivedAsync))!;
        Assert.DoesNotContain(generic.GetParameters(), parameter => parameter.ParameterType == typeof(PaymentProviderEventSource) || parameter.ParameterType == typeof(PaymentProviderEventSource?));
        Assert.Equal(["VnpayAuthenticatedIpn"], Enum.GetNames<PaymentProviderEventSource>());
        var setters = typeof(PaymentProviderEvent).GetProperty(nameof(PaymentProviderEvent.Source))!.SetMethod!;
        Assert.True(setters.IsPrivate); // nothing outside the entity changes it after the INSERT
        // The entity's whole public surface: no constructor, method or setter takes a source, so a row built through it always has Source null.
        var surface = typeof(PaymentProviderEvent).GetConstructors().Cast<MethodBase>().Concat(typeof(PaymentProviderEvent).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.DoesNotContain(surface.SelectMany(method => method.GetParameters()), parameter => parameter.ParameterType == typeof(PaymentProviderEventSource) || parameter.ParameterType == typeof(PaymentProviderEventSource?));
        Assert.Null(new PaymentProviderEvent(Guid.NewGuid(), IpnProvider, "ipn1:" + new string('a', 64), true, new string('a', 64), T1, "bha_" + new string('0', 32)).Source);
        Assert.DoesNotContain(typeof(PaymentProviderEvent).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), method => !method.IsSpecialName && method.Name.Contains("Source", StringComparison.Ordinal));
        Assert.Equal(["TryRecordAuthenticatedIpnAsync"], typeof(IPaymentAuthenticatedIpnInbox).GetMethods().Select(method => method.Name).ToArray());
        Assert.Equal([typeof(string), typeof(VnpayIpnAuthenticEvidence), typeof(DateTimeOffset), typeof(CancellationToken)], typeof(IPaymentAuthenticatedIpnInbox).GetMethod("TryRecordAuthenticatedIpnAsync")!.GetParameters().Select(parameter => parameter.ParameterType).ToArray()); // evidence, never a source
    }
}
