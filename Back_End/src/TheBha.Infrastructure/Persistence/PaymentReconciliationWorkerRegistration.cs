using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001 reconciliation worker host wiring: how a wait of the worker is made. Nothing registers it at runtime, so the worker waits with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>; a test host registers one to decide when a cycle starts.
/// It is NOT the inbox worker's <see cref="PaymentInboxRecoveryWorkerPause"/>: a host that runs both can pace them apart.
/// </summary>
public sealed record PaymentReconciliationWorkerPause(Func<TimeSpan, CancellationToken, Task> Wait);

/// <summary>
/// BHA-CHECKOUT-001 reconciliation worker host wiring (P1b). <see cref="AddPaymentReconciliationWorker"/> is the ONLY way to run <see cref="PaymentReconciliationWorker"/> in a host, and nothing but an isolated host test calls it: the composition root of the API
/// does not, there is no configuration key and a gateway being registered turns nothing on. Called more than once it still leaves one worker and one hosted registration. The worker also gets the right-to-run lease (RECON-SCHEDULER-EXCLUSIVITY: one non-pooled PostgreSQL session lock, asked for lazily by the worker, never by a host that did not opt in; settings a caller registered are kept).
/// Lifetimes: the worker, the cycle and its two phases are singletons that hold only the scope factory and the clock; each lookup and each page opens its own scope, and the reader, lookup, page runner and the whole money path under them are scoped (the one
/// <see cref="TimeProvider"/> of the host feeds every phase). Registrations a caller already made are kept (<c>TryAdd</c>), the inbox worker's are not touched, and the lookup timeout here is <see cref="LookupTimeout"/> (5 s, #233), never the inbox worker's.
/// When the host starts, before the first wait, the worker needs a registered <see cref="IPaymentGateway"/>, <see cref="IPaymentExpectedMerchants"/> and <see cref="IPaymentKnownMerchants"/>, or the start fails with the missing one named; the check only asks the
/// container whether each is registered (no gateway is created or called, no connection is opened, no scope exists yet).
/// </summary>
public static class PaymentReconciliationWorkerRegistration
{
    /// <summary>The per-lookup limit of the reconciliation worker (#233 A3).</summary>
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddPaymentReconciliationWorker(this IServiceCollection services)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(PaymentReconciliationWorker)))
        {
            return services;
        }

        services.TryAddScoped<IPaymentReconciliationCandidateReader, PaymentReconciliationCandidateReader>();
        services.TryAddScoped<IPaymentAttemptSnapshotReader, PaymentAttemptSnapshotReader>();
        services.TryAddScoped<IPaymentChargeStore, PaymentChargeStore>();
        services.TryAddScoped<IPaymentChargeTriageStore, PaymentChargeTriageStore>();
        services.TryAddScoped<IPaymentChargeSettlementStore, PaymentChargeSettlementStore>();
        services.TryAddScoped<PaymentChargeVerifier>();
        services.TryAddScoped<PaymentChargeCapture>();
        services.TryAddScoped<PaymentChargeProcessing>();
        services.TryAddScoped(provider => new PaymentReconciliationLookup(
            provider.GetRequiredService<IPaymentReconciliationCandidateReader>(), provider.GetServices<IPaymentGateway>(), provider.GetRequiredService<PaymentChargeProcessing>(), provider.GetRequiredService<TimeProvider>(), LookupTimeout));
        services.TryAddScoped<PaymentReconciliationPageRunner>();
        services.TryAddSingleton(provider => new PaymentReconciliationRetryFirstPhase(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new PaymentReconciliationScanCycle(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(provider => new PaymentReconciliationCycle(
            provider.GetRequiredService<PaymentReconciliationRetryFirstPhase>(), provider.GetRequiredService<PaymentReconciliationScanCycle>(), provider.GetRequiredService<TimeProvider>()));
        // The right to run cycles: one non-pooled session of its own, asked for lazily at the worker's first try. The connection string is read from the DbContext's configuration, never from a DbContext connection that is in use.
        services.TryAddSingleton(PaymentReconciliationSchedulerSettings.Default);
        services.TryAddSingleton<IPaymentReconciliationSchedulerLease>(provider => new PaymentReconciliationSchedulerLease(
            () =>
            {
                using var scope = provider.GetRequiredService<IServiceScopeFactory>().CreateScope();
                return scope.ServiceProvider.GetRequiredService<TheBhaDbContext>().Database.GetConnectionString() ?? throw new InvalidOperationException("The database connection string is not configured.");
            },
            provider.GetRequiredService<PaymentReconciliationSchedulerSettings>()));
        services.AddSingleton(provider =>
        {
            var registered = provider.GetRequiredService<IServiceProviderIsService>();
            foreach (var (type, name) in new[] { (typeof(IPaymentGateway), "IPaymentGateway"), (typeof(IPaymentExpectedMerchants), "IPaymentExpectedMerchants"), (typeof(IPaymentKnownMerchants), "IPaymentKnownMerchants") })
            {
                if (!registered.IsService(type))
                {
                    throw new InvalidOperationException($"The payment reconciliation worker needs a registered {name}.");
                }
            }

            return new PaymentReconciliationWorker(
                provider.GetRequiredService<PaymentReconciliationCycle>(), provider.GetRequiredService<ILogger<PaymentReconciliationWorker>>(), provider.GetService<PaymentReconciliationWorkerPause>()?.Wait, provider.GetRequiredService<IPaymentReconciliationSchedulerLease>());
        });
        services.AddHostedService(provider => provider.GetRequiredService<PaymentReconciliationWorker>());
        return services;
    }
}
