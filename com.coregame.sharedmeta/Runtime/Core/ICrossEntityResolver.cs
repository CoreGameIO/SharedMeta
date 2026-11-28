using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedMeta.Core
{
    /// <summary>
    /// Recorded result from a cross-entity call during CrossOptimistic local execution.
    /// Used for desync detection by comparing with server results.
    /// </summary>
    public class CrossEntityLocalResult
    {
        public string EntityId { get; set; } = "";
        /// <summary>Client method id — the server's op ids are translated to the client's before pairing.</summary>
        public ushort MethodId { get; set; }
        public string ServiceName { get; set; } = "";
        public string MethodName { get; set; } = "";
        /// <summary>
        /// Declared result type; null for a void method. The server packs results by declared type,
        /// so a null result of a non-void method still has bytes to compare.
        /// </summary>
        public System.Type? ResultType { get; set; }
        public object? Result { get; set; }
    }

    /// <summary>
    /// Provides lazy entity subscription and local state access
    /// for CrossOptimistic execution on the client.
    /// Also records cross-entity call results for desync detection.
    /// </summary>
    public interface ICrossEntityResolver
    {
        /// <summary>
        /// Check if entity is already subscribed (synchronous, no network).
        /// Called by generated LocalEntityCaller before accessing state.
        /// </summary>
        /// <param name="entityId">Entity ID.</param>
        /// <param name="stateTypeName">
        /// Full name of the target state type. entityId alone is not a unique key — the server
        /// addresses entities by (state type, entityId), so the same entityId string is a valid,
        /// independent identity across different state types (e.g. Inventory/Profile/Wallet all
        /// keyed by the same playerId under the UserOwned convention).
        /// </param>
        bool IsSubscribed(string entityId, string stateTypeName);

        /// <summary>
        /// Ensure entity is subscribed. No-op if already subscribed.
        /// Called by generated LocalEntityCaller before accessing state.
        /// </summary>
        Task EnsureSubscribedAsync(string entityId, string stateTypeName);

        /// <summary>
        /// Get the local state object for a subscribed entity.
        /// Throws if not subscribed.
        /// </summary>
        /// <param name="entityId">Entity ID.</param>
        /// <param name="stateTypeName">Full name of the target state type — see <see cref="IsSubscribed"/>.</param>
        object GetEntityState(string entityId, string stateTypeName);

        /// <summary>
        /// Overwrite the cached state reference for an entity. Called by generated
        /// ApiClient code in ServerReplace mode after <c>_state = Unpack(stateBytes)</c>,
        /// so that <see cref="GetEntityState"/> and <c>Client.GetState&lt;T&gt;()</c>
        /// observe the same fresh instance the ApiClient now holds. No-op if the entity
        /// is not subscribed.
        /// </summary>
        /// <param name="entityId">Entity ID.</param>
        /// <param name="stateTypeName">Full name of the target state type — see <see cref="IsSubscribed"/>.</param>
        /// <param name="newState">The new state instance.</param>
        void UpdateCachedState(string entityId, string stateTypeName, object newState);

        /// <summary>
        /// The <c>[ServiceConfig]</c> instances of a subscribed entity — one per config type
        /// declared by any service of its state, looked up by type. Null if the entity is not
        /// subscribed or has none. Used by generated LocalEntityCaller to give the cross-entity
        /// context the target's configs.
        /// </summary>
        /// <param name="entityId">Entity ID.</param>
        /// <param name="stateTypeName">Full name of the target state type — see <see cref="IsSubscribed"/>.</param>
        IReadOnlyList<object>? GetEntityConfigs(string entityId, string stateTypeName);

        /// <summary>
        /// Serializer for creating client MetaContext.
        /// </summary>
        IMetaSerializer Serializer { get; }

        /// <summary>
        /// Record a cross-entity call result for desync comparison.
        /// Called by generated LocalEntityCaller after executing a method.
        /// </summary>
        /// <param name="resultType">Declared result type, null for a void method.</param>
        void RecordCrossEntityResult(string entityId, ushort methodId, string serviceName, string methodName, System.Type? resultType, object? result);

        /// <summary>
        /// Take all recorded results (clears the internal list).
        /// Called by generated CrossOptimistic method after local execution.
        /// </summary>
        List<CrossEntityLocalResult> TakeRecordedResults();

        /// <summary>
        /// 0.20.0 client-side sibling resolution. Asks the registered <see cref="MetaServiceConfig.ClientSiblingFactory"/>
        /// for <paramref name="interfaceType"/> to produce a transient impl bound to
        /// <paramref name="metaContext"/>. Used during client-side replay/optimistic flows when
        /// user code calls <c>Get{Iface}SiblingAsync()</c> or <c>GetI{Iface}(self).Method(...)</c>
        /// — generated code wires <c>ctx.SiblingServiceResolver</c> to delegate here. Returns
        /// null if no service is registered for the interface (or the registered config predates
        /// 0.20.0 and didn't emit a sibling factory).
        /// </summary>
        object? ResolveSibling(System.Type interfaceType, object metaContext);
    }
}
