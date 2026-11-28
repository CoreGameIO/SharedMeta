using SharedMeta.Core;

namespace SharedMeta.Server.Core
{
    /// <summary>
    /// Policy point for server-side config version selection. Owns two related decisions:
    /// (a) which client app version to assume for server-internal callers that have no real
    ///     originating client (timers, background jobs, server-only services); and
    /// (b) which version of each config an entity adopts (A/B tests, staged rollouts).
    ///
    /// Register a single implementation in DI. Required when the project uses any
    /// <c>IMetaConfigProvider&lt;&gt;</c> or any state declared with
    /// <c>[EntityScope(EntityScope.Global)]</c>. Without registration, the framework throws
    /// at startup with a hint to register an implementation.
    /// </summary>
    public interface IConfigVersionResolver
    {
        /// <summary>
        /// The "current default" client app version (e.g. <c>"2.0.0"</c>) used by:
        /// <list type="bullet">
        /// <item>server-internal callers that have no real originating client</item>
        /// <item><see cref="EntityScope.Global"/> entities — every call on these entities
        ///       resolves config versions through this value (regardless of any incoming
        ///       <c>CallerClientVersion</c>)</item>
        /// </list>
        /// Must return a non-empty version string. Typically wired to the latest deployed
        /// client build via the host's release pipeline.
        /// </summary>
        string CurrentClientVersion { get; }

        /// <summary>
        /// Choose the version of one config for an entity of a <see cref="EntityScope.Private"/>
        /// or <see cref="EntityScope.Shared"/> state. Called whenever the entity resolves that
        /// config without a pin — the first subscriber's pin, and calls made while no pin is
        /// held. Never called for <see cref="EntityScope.Global"/> states: every observer of a
        /// Global entity must see the same branch.
        /// </summary>
        /// <param name="configTypeName">Full name of the <c>[MetaConfig]</c> type.</param>
        /// <param name="stateTypeName">Full name of the state type.</param>
        /// <param name="entityId">The entity ID.</param>
        /// <param name="defaultVersion">
        /// The version the client's app version maps to through the config class's
        /// <c>[MetaConfigVersion]</c> rules. Return it unchanged for the default behaviour, or
        /// another branch for A/B tests / staged rollouts. Must be deterministic per
        /// (config, state, entity, default): the result is cached per client version.
        /// </param>
        MetaConfigVersion ResolveVersion(string configTypeName, string stateTypeName, string entityId, MetaConfigVersion defaultVersion);
    }
}
