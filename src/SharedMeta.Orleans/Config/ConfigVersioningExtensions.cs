using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Config;

namespace SharedMeta.Orleans.Config
{
    /// <summary>
    /// DI helpers for the 0.21.0 versioned config subsystem.
    ///
    /// <para>Wiring example on the silo host:</para>
    /// <code>
    /// siloBuilder.ConfigureServices(services =>
    /// {
    ///     services.AddSharedMetaConfigVersioning();
    ///     services.AddSharedMetaConfigProvider&lt;ExpeditionConfig&gt;();
    ///     services.AddSharedMetaConfigProvider&lt;ProfileConfig&gt;();
    /// });
    /// </code>
    ///
    /// <para>Initialization (subscribe to the directory grain, load the published versions) is
    /// required and is not done lazily: the bootstrap hosted service registered by
    /// <c>ConfigureConfigs</c> runs it, or
    /// call <see cref="WarmUpConfigProvidersAsync"/> at startup. Until then the provider knows no
    /// published versions — <c>GetConfigAsync</c> still reads the registry for an exact version,
    /// but every "latest patch" resolution fails and publishes are not observed.</para>
    /// </summary>
    public static class ConfigVersioningExtensions
    {
        /// <summary>
        /// Register the registry façade — one DI singleton per silo, stateless, delegates
        /// to per-(type, version) and per-type grains. Idempotent; safe to call from
        /// multiple wiring entry points.
        /// </summary>
        public static IServiceCollection AddSharedMetaConfigVersioning(this IServiceCollection services)
        {
            services.TryAddSingleton<IConfigRegistry, GrainConfigRegistry>();
            return services;
        }

        /// <summary>
        /// Register a <see cref="BroadcastingConfigProvider{TConfig}"/> for the given config
        /// type and expose it both as the concrete type (for direct access) and as
        /// <see cref="IMetaConfigProvider{TConfig}"/> (for the framework's auto-discovery path).
        /// </summary>
        public static IServiceCollection AddSharedMetaConfigProvider<TConfig>(this IServiceCollection services)
            where TConfig : class
        {
            services.AddSingleton<BroadcastingConfigProvider<TConfig>>();
            // TryAdd so an explicit host-side IMetaConfigProvider<TConfig> wins — this runs from the
            // generated ConfigureMeta *after* the host's configureServices callback, so a plain
            // AddSingleton here would shadow a user-supplied provider. Mirrors the IConfigDownloadUrlResolver
            // / IConfigByteSource registrations, which TryAdd for the same reason. The BroadcastingConfigProvider
            // (registry-backed) is therefore the default only when the host didn't register its own.
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                .TryAddSingleton<IMetaConfigProvider<TConfig>>(services,
                    sp => sp.GetRequiredService<BroadcastingConfigProvider<TConfig>>());
            return services;
        }

        /// <summary>
        /// Subscribe every registered <see cref="BroadcastingConfigProvider{TConfig}"/> to its
        /// directory grain and pull the initial known-versions snapshot. Call once during
        /// silo startup — for example from <c>IHostedService.StartAsync</c> or an
        /// <c>ISiloLifecycleParticipant</c> hook — before the silo begins serving traffic.
        /// Not needed with <c>ConfigureConfigs</c>, whose bootstrap hosted service warms every
        /// catalogued provider.
        /// </summary>
        public static async Task WarmUpConfigProvidersAsync(this System.IServiceProvider serviceProvider, params System.Type[] configTypes)
        {
            foreach (var configType in configTypes)
            {
                // Resolve as BroadcastingConfigProvider<TConfig> via reflection — we have only
                // the open type at compile time. The DI container has the closed registration
                // from AddSharedMetaConfigProvider<TConfig>.
                var closed = typeof(BroadcastingConfigProvider<>).MakeGenericType(configType);
                var instance = serviceProvider.GetService(closed);
                if (instance == null) continue; // not registered — nothing to warm up
                var initMethod = closed.GetMethod(nameof(BroadcastingConfigProvider<object>.InitializeAsync))!;
                await (Task)initMethod.Invoke(instance, new object?[] { default(System.Threading.CancellationToken) })!;
            }
        }
    }
}
