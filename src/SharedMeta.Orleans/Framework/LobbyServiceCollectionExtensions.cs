using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using SharedMeta.Core.Framework;

namespace SharedMeta.Orleans.Framework
{
    public static class LobbyServiceCollectionExtensions
    {
        /// <summary>
        /// Registers <see cref="ILobbyRequester"/> backed by the reference <c>LobbyGrain</c> (one per
        /// game mode). Services declare <c>typeof(ILobbyRequester)</c> in their
        /// <c>[MetaServiceImpl]</c> and get it as <c>LobbyRequester</c>.
        /// </summary>
        public static IServiceCollection AddSharedMetaLobby(this IServiceCollection services)
        {
            services.TryAddTransient<ILobbyRequester>(sp => new OrleansLobbyRequester(sp.GetRequiredService<IGrainFactory>()));
            return services;
        }
    }
}
