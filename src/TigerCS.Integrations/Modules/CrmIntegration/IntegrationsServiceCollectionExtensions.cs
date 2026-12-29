using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Integrations.Modules.CampaignTracking;
using TigerCS.Application.Modules.Collections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Application.Modules.Collections.Review;
using TigerCS.Application.Modules.CrmDocuments;
using TigerCS.Application.Modules.CrmDocuments.Abstractions;
using TigerCS.Application.Modules.CrmMessages.Abstractions;
using TigerCS.Application.Modules.CrmDocuments.Services;
using TigerCS.Application.Modules.CustomerVerification.CrmIntegration;
using TigerCS.Application.Modules.CustomerVerification.CustomerLookup;
using TigerCS.Application.Modules.CustomerVerification.PactIntegration;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Notifications.Abstractions;
using TigerCS.Application.Modules.Notifications.Services;
using TigerCS.Integrations.Modules.CollectionsIntegration;
using TigerCS.Integrations.Modules.EmailIntegration;
using TigerCS.Integrations.Modules.PactIntegration;
using TigerCS.Integrations.Modules.SmsIntegration;
using TigerCS.Integrations.Modules.TasleehIntegration;

namespace TigerCS.Integrations.Modules.CrmIntegration;

public static class IntegrationsServiceCollectionExtensions
{
    public static IServiceCollection AddTigerCsIntegrations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<CrmGatewayOptions>(configuration.GetSection(CrmGatewayOptions.SectionName));

        // SMS delivery for one-time codes (Sms:Provider: Disabled by default).
        services.AddTigerCsSms(configuration);

        // The Collections financial source. "Unavailable" (the default, and
        // the only value for real environments today) fails closed — no
        // financial source has been integrated. "Fixture" is sample data for
        // Development/Testing only; CollectionsSourceSafety refuses it
        // elsewhere at startup.
        services.Configure<CollectionsSourceOptions>(configuration.GetSection(CollectionsSourceOptions.SectionName));
        services.AddScoped<UnavailableCollectionsFinancialSource>();
        services.AddScoped<FixtureCollectionsFinancialSource>();
        services.AddScoped<ICollectionsFinancialSource>(sp =>
            sp.GetRequiredService<IOptions<CollectionsSourceOptions>>().Value.Provider switch
            {
                var p when string.Equals(p, "Fixture", StringComparison.OrdinalIgnoreCase) => sp.GetRequiredService<FixtureCollectionsFinancialSource>(),
                var p when string.Equals(p, "Unavailable", StringComparison.OrdinalIgnoreCase) => sp.GetRequiredService<UnavailableCollectionsFinancialSource>(),
                var p => throw new NotSupportedException($"CollectionsSource:Provider '{p}' is not supported. Use \"Unavailable\" (or \"Fixture\" in Development/Testing).")
            });

        // ICrmGateway (unit/contact lookup) and ICrmCustomerLookupGateway
        // (phone-based customer search, CustomerLookupAppService's only caller)
        // are deliberately separate interfaces (see ICrmCustomerLookupGateway's
        // remarks) but share one Crm:Provider switch and one instance per
        // provider:
        //   "Http" — the standard for Development, UAT and Production. Tiger
        //            CRM publishes no endpoint for these two ports yet, so it
        //            resolves UnimplementedCrmHttpGateway, which fails closed
        //            through each port's own outage contract and never serves
        //            fixture data (see its remarks). The real CRM HTTP
        //            integration, CrmBuyerHttpGateway, is a separate port
        //            (AddCrmBuyerLookupGateway) not governed by this switch.
        //   "Mock" — MockCrmGateway, one fixture data set behind both ports.
        //            The API test host pins it (TigerCsApiFactory);
        //            CrmGatewaySafety refuses it outside Development/Testing.
        services.AddScoped<MockCrmGateway>();
        services.AddScoped<UnimplementedCrmHttpGateway>();

        services.AddScoped<ICrmGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Http" => (ICrmGateway)sp.GetRequiredService<UnimplementedCrmHttpGateway>(),
                "Mock" => sp.GetRequiredService<MockCrmGateway>(),
                _ => throw new NotSupportedException(UnsupportedCrmProviderMessage(options.Provider))
            };
        });

        services.AddScoped<ICrmCustomerLookupGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Http" => (ICrmCustomerLookupGateway)sp.GetRequiredService<UnimplementedCrmHttpGateway>(),
                "Mock" => sp.GetRequiredService<MockCrmGateway>(),
                _ => throw new NotSupportedException(UnsupportedCrmProviderMessage(options.Provider))
            };
        });

        // Customer-facing unit/project facts CRM's buyer lookup does not carry.
        // "Http" calls CRM's GetUnitDetails route (CrmUnitDetailsHttpGateway; a CRM
        // that has not deployed the route answers 404 -> NotAvailable -> nulls),
        // "Mock" serves fixture data.
        services.AddScoped<MockCrmUnitDetailsGateway>();
        services.AddHttpClient<CrmUnitDetailsHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<ICrmUnitDetailsGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Http" => (ICrmUnitDetailsGateway)sp.GetRequiredService<CrmUnitDetailsHttpGateway>(),
                "Mock" => sp.GetRequiredService<MockCrmUnitDetailsGateway>(),
                _ => throw new NotSupportedException(UnsupportedCrmProviderMessage(options.Provider))
            };
        });

        // Customer documents (contract / reservation form / unit layout /
        // registration receipt) share the Crm:Provider switch: "Http" calls
        // Tiger CRM's TicketingSystem/GetCustomerDocuments with Crm:SecretKey;
        // "Mock" serves labelled fixtures (Development/Testing only).
        services.AddHttpClient<CrmDocumentHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(30);
        })
        // The CRM credential must never follow a redirect to another host.
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<MockCrmDocumentGateway>();
        services.AddScoped<ICrmDocumentGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Http" => (ICrmDocumentGateway)sp.GetRequiredService<CrmDocumentHttpGateway>(),
                "Mock" => sp.GetRequiredService<MockCrmDocumentGateway>(),
                _ => throw new NotSupportedException(UnsupportedCrmProviderMessage(options.Provider))
            };
        });
        services.AddScoped<IDocumentDeliveryChannelSender, EmailDocumentDeliveryChannelSender>();
        // Customer message history (Messages History tab): the same CRM host and credential, its own two routes.
        services.AddHttpClient<CrmCustomerMessageHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(30);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<MockCrmCustomerMessageGateway>();
        services.AddScoped<ICrmCustomerMessageGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Http" => (ICrmCustomerMessageGateway)sp.GetRequiredService<CrmCustomerMessageHttpGateway>(),
                "Mock" => sp.GetRequiredService<MockCrmCustomerMessageGateway>(),
                _ => throw new NotSupportedException(UnsupportedCrmProviderMessage(options.Provider))
            };
        });

        AddCrmBuyerLookupGateway(services);
        AddCrmUnitOwnersGateway(services);
        AddPactGateway(services, configuration);
        AddEdsmCollections(services, configuration);
        AddGenesysOutbound(services, configuration);
        AddCampaignTracking(services, configuration);
        AddTasleehGateway(services, configuration);
        AddEmailSender(services, configuration);

        return services;
    }

    private static string UnsupportedCrmProviderMessage(string? provider) =>
        $"Crm:Provider '{provider}' is not supported. Use \"Http\" — the standard for Development, UAT and " +
        "Production (the real CRM Buyer Lookup runs over HTTP; unit, contact and phone-search operations fail " +
        "closed until Tiger CRM publishes their endpoints) — or \"Mock\" (MockCrmGateway fixture data for the " +
        "automated test host; CrmGatewaySafety refuses it outside Development/Testing).";

    /// <summary>
    /// The CRM Buyer Lookup increment's own real HTTP integration — unlike
    /// <see cref="ICrmGateway"/>/<see cref="ICrmCustomerLookupGateway"/>
    /// above, there is no "Mock"/provider switch here: CRM's
    /// <c>GET /TicketingSystem/GetBuyerByPhone</c> endpoint has already been
    /// implemented and manually verified CRM-side, so <c>CrmBuyerHttpGateway</c>
    /// is always the real implementation.
    ///
    /// <para>
    /// Registered via <c>AddHttpClient&lt;TClient, TImplementation&gt;</c> —
    /// the idiomatic ASP.NET Core shape for a typed HttpClient (transient
    /// wrapper over a factory-pooled <see cref="HttpMessageHandler"/>);
    /// letting the factory own the client's lifetime is correct here even
    /// though the other CRM ports above are registered <c>Scoped</c>
    /// directly, since those hold no <see cref="HttpClient"/> at all yet.
    /// The base address is read from <see cref="CrmGatewayOptions.BaseUrl"/>
    /// lazily (per request), not at startup, so a missing/blank value never
    /// prevents the host from starting — <c>CrmBuyerHttpGateway</c> itself
    /// turns that into an <c>Unavailable</c> outcome on first use instead.
    /// </para>
    /// </summary>
    /// <summary>The bulk owner feed of Collections (<c>GET /TicketingSystem/GetUnitOwners</c>); a typed client like the buyer lookup, base address read lazily from <c>Crm:BaseUrl</c>.</summary>
    private static void AddCrmUnitOwnersGateway(IServiceCollection services)
    {
        services.AddHttpClient<TigerCS.Application.Modules.Collections.Abstractions.ICrmUnitOwnersGateway, CrmUnitOwnersHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl)) client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            client.Timeout = TimeSpan.FromSeconds(120);   // one page of a few thousand rows
        });
    }

    private static void AddCrmBuyerLookupGateway(IServiceCollection services)
    {
        services.AddHttpClient<ICrmBuyerLookupGateway, CrmBuyerHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CrmGatewayOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(15);
        });
    }

    /// <summary>
    /// PACT mobile-based customer/contract lookup — a provider switch like
    /// <c>Crm:Provider</c> above, but with a real implementation available:
    /// "Mock" (default — <see cref="MockPactGateway"/>, so dev/tests stay
    /// deterministic and offline) or "Http"
    /// (<see cref="PactCustomerHttpGateway"/>, PACT's real
    /// <c>v1/contracts/{mobile}</c>/<c>…/customer-type</c> endpoints).
    ///
    /// <para>
    /// The HTTP implementation follows <see cref="AddCrmBuyerLookupGateway"/>'s
    /// typed-HttpClient shape exactly: base address read lazily from
    /// <see cref="PactApiOptions.BaseUrl"/> (never at startup, so a missing/
    /// blank value never prevents the host from starting —
    /// <c>PactCustomerHttpGateway</c> turns that into an <c>Unavailable</c>
    /// outcome on first use instead), and the API key applied per request by
    /// the gateway itself, never baked into the client.
    /// </para>
    /// </summary>
    private static void AddPactGateway(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PactGatewayOptions>(configuration.GetSection(PactGatewayOptions.SectionName));
        services.Configure<PactApiOptions>(configuration.GetSection(PactApiOptions.SectionName));

        services.AddHttpClient<PactCustomerHttpGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<PactApiOptions>>().Value;
            // ResolveBaseAddress guarantees the trailing '/' — see its
            // remarks: without it a BaseUrl carrying a path prefix loses
            // that prefix to relative-URI resolution and every lookup
            // becomes a silent 404 -> "customer not found".
            if (options.ResolveBaseAddress() is { } baseAddress)
            {
                client.BaseAddress = baseAddress;
            }

            client.Timeout = TimeSpan.FromSeconds(15);
        });

        services.AddScoped<IPactCustomerLookupGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<PactGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Mock" => new MockPactGateway(),
                "Http" => sp.GetRequiredService<PactCustomerHttpGateway>(),
                _ => throw new NotSupportedException(
                    $"Pact:Provider '{options.Provider}' is not supported. Use 'Http' (the real PACT integration, " +
                    "PactCustomerHttpGateway — requires the PactApi section) or 'Mock' (MockPactGateway, " +
                    "fixture-backed; see its remarks — it must never be described as production-ready).")
            };
        });
    }

    /// <summary>
    /// EDSM's read-only Collections routes (payment-summary, payment-transactions 1-3,
    /// due-installments) on the same <c>PactApi</c> base URL and key as the PACT lookup
    /// (registered by <see cref="AddPactGateway"/>). "Unavailable" unless
    /// <c>CollectionsSource:EdsmProvider</c> says otherwise.
    /// </summary>
    private static void AddEdsmCollections(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<CollectionsEdsmOptions>(configuration.GetSection(CollectionsEdsmOptions.SectionName));
        services.AddHttpClient<EdsmCollectionsHttpGateway>((sp, client) =>
        {
            if (sp.GetRequiredService<IOptions<PactApiOptions>>().Value.ResolveBaseAddress() is { } baseAddress)
            {
                client.BaseAddress = baseAddress;
            }

            // EDSM allows each stored procedure 360 s (contract §1); TigerCS will not hold a page that long.
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<UnavailableEdsmCollectionsGateway>();
        services.AddScoped<FixtureEdsmCollectionsGateway>();
        services.AddScoped<IEdsmCollectionsGateway>(sp =>
            sp.GetRequiredService<IOptions<CollectionsEdsmOptions>>().Value.EdsmProvider switch
            {
                var p when string.Equals(p, "Pact", StringComparison.OrdinalIgnoreCase) => sp.GetRequiredService<EdsmCollectionsHttpGateway>(),
                var p when string.Equals(p, "Fixture", StringComparison.OrdinalIgnoreCase) => sp.GetRequiredService<FixtureEdsmCollectionsGateway>(),
                var p when string.Equals(p, "Unavailable", StringComparison.OrdinalIgnoreCase) => sp.GetRequiredService<UnavailableEdsmCollectionsGateway>(),
                var p => throw new NotSupportedException(
                    $"CollectionsSource:EdsmProvider '{p}' is not supported. Use \"Unavailable\", \"Pact\" (or \"Fixture\" in Development/Testing).")
            });
    }

    /// <summary>
    /// Genesys Cloud outbound contact upload. Credentials come from <c>Collections:GenesysOutbound:ClientId/ClientSecret</c>
    /// (user-secrets or environment, never a committed file). The token provider is a singleton so its cache is shared;
    /// the upload client is transient. Nothing is sent unless <c>Collections:GenesysOutbound:Enabled</c> is true.
    /// </summary>
    private static void AddGenesysOutbound(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GenesysOutboundOptions>(configuration.GetSection(GenesysOutboundOptions.SectionName));
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<GenesysOutboundOptions>>().Value);
        services.AddHttpClient("GenesysLogin", (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(sp.GetRequiredService<GenesysOutboundOptions>().RequestTimeoutSeconds, 5, 120)));
        services.AddSingleton<IGenesysTokenProvider>(sp => new GenesysTokenProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GenesysLogin"), sp.GetRequiredService<GenesysOutboundOptions>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GenesysTokenProvider>>()));
        services.AddHttpClient<IGenesysOutboundClient, GenesysOutboundHttpClient>((sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(sp.GetRequiredService<GenesysOutboundOptions>().RequestTimeoutSeconds, 5, 120)));
    }

    /// <summary>
    /// Campaign Tracking's read-only Genesys client, with its own credentials (<c>CampaignTracking:ClientId/ClientSecret</c>) and token cache, so it
    /// can use an OAuth client that holds view permissions only. Reads nothing unless <c>CampaignTracking:Enabled</c> is true.
    /// </summary>
    private static void AddCampaignTracking(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<CampaignTrackingOptions>(configuration.GetSection(CampaignTrackingOptions.SectionName));
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<CampaignTrackingOptions>>().Value);
        services.AddHttpClient("CampaignTrackingLogin", (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(sp.GetRequiredService<CampaignTrackingOptions>().RequestTimeoutSeconds, 5, 60)));
        services.AddHttpClient("CampaignTrackingApi", (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(sp.GetRequiredService<CampaignTrackingOptions>().RequestTimeoutSeconds, 5, 60)));
        services.AddSingleton<IGenesysCampaignReader>(sp =>
        {
            var options = sp.GetRequiredService<CampaignTrackingOptions>();
            var time = sp.GetService<TimeProvider>() ?? TimeProvider.System;
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var loggers = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
            var tokens = new GenesysTokenProvider(factory.CreateClient("CampaignTrackingLogin"),
                new GenesysOutboundOptions { LoginBaseUrl = options.LoginBaseUrl, ClientId = options.ClientId, ClientSecret = options.ClientSecret },
                time, Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<GenesysTokenProvider>(loggers));
            return new GenesysCampaignReader(factory.CreateClient("CampaignTrackingApi"), tokens, options, time,
                Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<GenesysCampaignReader>(loggers));
        });
    }

    /// <summary>Business-rule change: Tasleeh phone-based customer search — same provider-switch shape as the CRM gateway above.</summary>
    private static void AddTasleehGateway(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TasleehGatewayOptions>(configuration.GetSection(TasleehGatewayOptions.SectionName));

        services.AddScoped<ITasleehGateway>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TasleehGatewayOptions>>().Value;
            return options.Provider switch
            {
                "Mock" => new MockTasleehGateway(),
                // No approved Tasleeh contract exists yet. "Unavailable" reports Tasleeh as an unreachable source (the
                // customer-search result shows it as Failed) instead of serving the Mock's fixture customer.
                "Unavailable" => new UnavailableTasleehGateway(),
                _ => throw new NotSupportedException(
                    $"Tasleeh:Provider '{options.Provider}' is not supported. Only 'Mock' and 'Unavailable' are implemented at this " +
                    "pilot phase — no real Tasleeh endpoint details were available to build against. See " +
                    "MockTasleehGateway's own remarks: it must never be described as production-ready, and a " +
                    "real ITasleehGateway implementation is required before any other provider value can be used.")
            };
        });
    }

    /// <summary>
    /// The email-provider boundary (ADR-0013's delivery leg / Module-Design.md's
    /// <c>IEmailGateway</c> external adapter contract). Same shape as the CRM
    /// gateway above, deliberately: provider selection is one configuration
    /// key and one switch in the composition root, so no business code ever
    /// learns which provider is in use.
    ///
    /// <para>
    /// <b>Singleton, unlike the CRM gateway.</b> <see cref="RecordingEmailSender"/>
    /// accumulates what it recorded, which is only useful if every scope
    /// shares one instance. A future real adapter that needs per-request
    /// state should be registered scoped instead — the interface does not
    /// care.
    /// </para>
    /// </summary>
    /// <summary>
    /// The customer email pipeline's outer edge: the <c>EmailNotifications</c>
    /// section, the provider adapter behind <see cref="IEmailSender"/>, and
    /// the <see cref="ICustomerEmailSender"/> façade the Outbox handlers call.
    ///   "Smtp"      — <see cref="SmtpEmailSender"/>, the Microsoft 365 SMTP
    ///                 account; the standard for UAT and Production.
    ///   "Recording" — <see cref="RecordingEmailSender"/>, in-memory; the
    ///                 automated test host and local development only
    ///                 (<see cref="EmailSenderSafety"/> refuses it elsewhere
    ///                 when delivery is enabled).
    /// </summary>
    private static void AddEmailSender(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EmailNotificationOptions>(configuration.GetSection(EmailNotificationOptions.SectionName));

        services.AddSingleton(sp =>
            sp.GetRequiredService<IOptions<EmailNotificationOptions>>().Value.ToPolicy());

        services.AddSingleton<ISmtpTransport, SmtpClientTransport>();
        services.AddSingleton<SmtpEmailSender>();
        services.AddSingleton<RecordingEmailSender>();
        services.AddCustomerNotificationMode(configuration);

        // Every IEmailSender consumer receives the provider wrapped in the customer-delivery guard, so
        // CustomerNotifications:IsTestMode is applied at the final boundary no matter which flow or background job sends.
        services.AddSingleton<IEmailSender>(sp =>
            new CustomerDeliveryGuardEmailSender(
                CreateProvider(sp),
                sp.GetRequiredService<CustomerNotificationModePolicy>(),
                sp.GetRequiredService<ILogger<CustomerDeliveryGuardEmailSender>>(),
                sp.GetService<TigerCS.Application.Modules.Notifications.Abstractions.IReadOnlyRecipientDirectory>()));

        services.AddSingleton<ICustomerEmailSender, CustomerEmailSender>();
    }

    private static IEmailSender CreateProvider(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<EmailNotificationOptions>>().Value;
        if (options.IsSmtp)
        {
            return sp.GetRequiredService<SmtpEmailSender>();
        }

        if (options.IsRecording)
        {
            return sp.GetRequiredService<RecordingEmailSender>();
        }

        throw new NotSupportedException(
            $"EmailNotifications:Provider '{options.Provider}' is not supported. Use \"Smtp\" (the Microsoft 365 "
            + "SMTP account — the standard for UAT and Production) or \"Recording\" (the in-memory adapter for the "
            + "automated test host and local development; never delivers anything).");
    }
}
