using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Server.AspNetCore.Authentication;
using Rowles.LeanCorpus.Server.Abstractions.Community;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;

/// <summary>Registers the reusable LeanCorpus Community server components.</summary>
public static class LeanCorpusServerServiceCollectionExtensions
{
    /// <summary>Registers a process-wide meter without enabling collection.</summary>
    public static IServiceCollection AddLeanCorpusServerTelemetryMeter(this IServiceCollection services, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return services.Configure<ServerCoreOptions>(options =>
        {
            if (!options.AdditionalTelemetryMeterNames.Contains(name, StringComparer.Ordinal))
                options.AdditionalTelemetryMeterNames.Add(name);
        });
    }

    /// <summary>
    /// Registers the local Core services and Community policy defaults. <see cref="ServerCoreOptions"/> is configured
    /// through <c>IOptions</c> and validated when the host starts; the core opens asynchronously when the host starts
    /// and closes when it stops. Indexes open through the shared <see cref="ILeanCorpusIndexFactory"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the server options. Further configuration can use <c>Configure&lt;ServerCoreOptions&gt;</c>.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>Server services can be resolved only after the host has started.</remarks>
    public static IServiceCollection AddLeanCorpusServerCore(
        this IServiceCollection services,
        Action<ServerCoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        OptionsBuilder<ServerCoreOptions> options = services.AddOptions<ServerCoreOptions>();
        if (configure is not null)
            options.Configure(configure);
        options.ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ServerCoreOptions>, ServerCoreOptionsValidation>());
        services.TryAddSingleton(static provider => provider.GetRequiredService<IOptions<ServerCoreOptions>>().Value);
        services.AddLeanCorpus();

        services.TryAddSingleton<IOperationRouter, CommunityOperationRouter>();
        services.TryAddSingleton<IAuthorisationService, CommunityAuthorisationService>();
        services.TryAddSingleton<IEntitlementEvaluator, CommunityEntitlementEvaluator>();
        services.TryAddSingleton<IWriteAcknowledgementPolicy, CommunityWriteAcknowledgementPolicy>();
        services.TryAddSingleton<IIndexLifecycleInterceptor, CommunityIndexLifecycleInterceptor>();
        services.TryAddSingleton<IAuditPublisher, CommunityAuditPublisher>();
        services.TryAddSingleton<IConsistencyPolicy, CommunityConsistencyPolicy>();
        services.TryAddSingleton<IInspectionFilter, CommunityInspectionFilter>();
        services.TryAddSingleton<IAuthenticationProvider, CommunityAuthenticationProvider>();
        services.TryAddSingleton<ServerPortSet>(provider => new ServerPortSet(
            provider.GetRequiredService<IOperationRouter>(),
            provider.GetRequiredService<IAuthorisationService>(),
            provider.GetRequiredService<IEntitlementEvaluator>(),
            provider.GetRequiredService<IWriteAcknowledgementPolicy>(),
            provider.GetRequiredService<IIndexLifecycleInterceptor>(),
            provider.GetRequiredService<IAuditPublisher>(),
            provider.GetRequiredService<IConsistencyPolicy>(),
            provider.GetRequiredService<IInspectionFilter>(),
            provider.GetRequiredService<IAuthenticationProvider>()));

        services.TryAddSingleton<LeanCorpusServerCoreHost>();
        services.AddHostedService(static provider => provider.GetRequiredService<LeanCorpusServerCoreHost>());
        services.AddSingleton<LocalServerCore>(static provider => provider.GetRequiredService<LeanCorpusServerCoreHost>().Core);
        services.AddSingleton<IIndexService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IDocumentService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<ISearchService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IHealthService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IInspectionService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IIndexMaintenanceService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IScanService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IOperationService>(provider => provider.GetRequiredService<LocalServerCore>());
        services.AddSingleton<IDiagnosticsService>(provider => provider.GetRequiredService<LocalServerCore>());
        return services;
    }

    /// <summary>Registers ASP.NET Core transport integration without owning application composition.</summary>
    public static IServiceCollection AddLeanCorpusServerAspNetCore(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        // Register the transport adapter after Core's anonymous default. Hosts can
        // still replace it with their own provider by registering one afterwards.
        services.AddSingleton<IAuthenticationProvider, AspNetCoreAuthenticationProvider>();
        services.AddProblemDetails();
        // Binding failures reach this only when the host sets RouteHandlerOptions.ThrowOnBadRequest and uses the
        // exception handler middleware; otherwise ASP.NET Core answers them with an empty 400.
        services.AddExceptionHandler<RequestBindingExceptionHandler>();
        return services;
    }
}
