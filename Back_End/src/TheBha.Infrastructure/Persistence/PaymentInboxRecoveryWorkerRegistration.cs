using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheBha.Application.Payments;

namespace TheBha.Infrastructure.Persistence;

/// <summary>
/// BHA-CHECKOUT-001 payment inbox worker host wiring: how a wait of the worker is made. Nothing registers it at runtime, so the worker waits with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>; a test host registers one to decide when a pass starts
/// (the constructor of <see cref="PaymentInboxRecoveryWorker"/> already takes the same delegate).
/// </summary>
public sealed record PaymentInboxRecoveryWorkerPause(Func<TimeSpan, CancellationToken, Task> Wait);

/// <summary>
/// BHA-CHECKOUT-001 payment inbox worker host wiring: <c>Booking:OnlinePayment:InboxWorker:Enabled</c> (default false, read from no other key) is the one switch that makes the API host run <see cref="PaymentInboxRecoveryWorker"/> over the inbox rows
/// that the webhook intake keeps. Off or missing: nothing below is registered (no worker, no processor, no store of this path) and no gateway is needed for it. On: the options are the section's other keys bound to
/// <see cref="PaymentInboxRecoveryWorkerOptions"/> (defaults when absent) and checked while the host is composed, so a bad value stops it before it listens; the SAME <see cref="PaymentInboxRecoveryWorkerOptions.LookupTimeout"/> is the per-lookup limit of the
/// <see cref="PaymentInboxRecovery"/> every scope builds. When the host starts, before the first wait, the worker needs a registered <see cref="IPaymentGateway"/>, <see cref="IPaymentExpectedMerchants"/> and <see cref="IPaymentKnownMerchants"/>, or the start
/// fails with the missing one named. The check only asks the container whether each is registered: no gateway is created or called, no database connection is opened, and no scope exists yet. No runtime implementation of the two merchant seams exists, so a host that
/// turns this on without a test registration cannot start; that is on purpose. The worker, its scopes, its cursor and its waits are not changed here.
/// </summary>
internal static class PaymentInboxRecoveryWorkerRegistration
{
    public const string SectionName = "Booking:OnlinePayment:InboxWorker";

    public static IServiceCollection AddPaymentInboxRecoveryWorkerIfEnabled(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue<bool>("Enabled"))
        {
            return services;
        }

        var options = section.Get<PaymentInboxRecoveryWorkerOptions>() ?? new PaymentInboxRecoveryWorkerOptions();
        try
        {
            options.Validate();
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidOperationException($"{SectionName}:{exception.ParamName} is out of range for the payment inbox worker.");
        }

        services.AddSingleton(options);
        services.AddScoped<IPaymentInboxReader, PaymentProviderEventStore>();
        services.AddScoped<IPaymentAttemptSnapshotReader, PaymentAttemptSnapshotReader>();
        services.AddScoped<IPaymentChargeStore, PaymentChargeStore>();
        services.AddScoped<IPaymentChargeTriageStore, PaymentChargeTriageStore>();
        services.AddScoped<IPaymentChargeSettlementStore, PaymentChargeSettlementStore>();
        services.AddScoped<PaymentChargeVerifier>();
        services.AddScoped<PaymentChargeCapture>();
        services.AddScoped<PaymentChargeProcessing>();
        services.AddScoped(provider => new PaymentInboxRecovery(provider.GetRequiredService<IPaymentInboxReader>(), provider.GetServices<IPaymentGateway>(), options.LookupTimeout));
        services.AddSingleton(provider =>
        {
            var registered = provider.GetRequiredService<IServiceProviderIsService>();
            foreach (var (type, name) in new[] { (typeof(IPaymentGateway), "IPaymentGateway"), (typeof(IPaymentExpectedMerchants), "IPaymentExpectedMerchants"), (typeof(IPaymentKnownMerchants), "IPaymentKnownMerchants") })
            {
                if (!registered.IsService(type))
                {
                    throw new InvalidOperationException($"{SectionName}:Enabled needs a registered {name}.");
                }
            }

            return new PaymentInboxRecoveryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(), options, provider.GetRequiredService<ILogger<PaymentInboxRecoveryWorker>>(), provider.GetService<PaymentInboxRecoveryWorkerPause>()?.Wait);
        });
        services.AddHostedService(provider => provider.GetRequiredService<PaymentInboxRecoveryWorker>());
        return services;
    }
}
