using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedMeta.Client
{
    /// <summary>
    /// Game-level callback invoked when the server refuses to resume the session. Game code
    /// decides how the new session begins.
    /// <para>
    /// Typical causes: the server that held the session went down, or an answer or a change the
    /// session had to deliver was lost with a server; the session was ended because its calls
    /// stopped arriving in order. Pending calls that cannot be sent again safely have failed with
    /// <see cref="SessionLostException"/> before this handler is called, see
    /// <see cref="PendingOnSessionLost"/>.
    /// </para>
    /// <para>
    /// Register via <c>MetaClientOptions.SessionRecoveryHandler</c>. If left null,
    /// <see cref="DefaultSessionRecoveryHandler"/> is used.
    /// </para>
    /// </summary>
    public interface IMetaSessionRecoveryHandler
    {
        /// <summary>
        /// Called when the previous session cannot go on. Returns the action the dispatcher should
        /// take next. <see cref="SessionLostInfo.FailureReason"/> tells whether the server still has
        /// the session.
        /// </summary>
        Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info);
    }

    /// <summary>
    /// 0.24.0+ Action the dispatcher takes after <c>OnSessionLostAsync</c> returns.
    /// </summary>
    public enum SessionRecoveryAction
    {
        /// <summary>
        /// A new session, in which every open entity is subscribed again and its state replaced.
        /// API clients stay. What changed meanwhile is seen only in the new states: change tracking
        /// and method callbacks do not fire for it, so the game has to redraw everything on
        /// <c>OnStateRefreshed</c>.
        /// </summary>
        Reconnect = 0,

        /// <summary>
        /// The game starts over: the transport is disconnected and connected again, every
        /// subscription and API client is dropped (<c>MetaClient.ConnectionInvalidated</c> per
        /// entity), and a new session starts, which first sends the calls kept by
        /// <see cref="PendingOnSessionLost"/>. Nothing is re-subscribed — the game re-acquires its
        /// services (a <c>MetaRef&lt;T&gt;</c> re-resolves on its next use);
        /// <c>OnConnectionStatusChanged(Connected, "Session restarted")</c> is the signal.
        /// <para>
        /// Without a network the client ends in <c>WaitingForNetwork</c> when
        /// <see cref="MetaClientOptions.Offline"/> says so, and the same signal comes once it is back.
        /// Until then entities can be opened from their saved checkpoints.
        /// </para>
        /// </summary>
        Restart = 1,

        /// <summary>
        /// Dispatcher tears down the transport and stops automatic recovery. Game shows
        /// a "session lost" UI; further reconnect attempts are user-initiated via
        /// <c>MetaClient.ConnectAsync()</c>, which subscribes the entities that are still open again.
        /// </summary>
        Disconnect = 2,
    }

    /// <summary>
    /// What happens to calls still pending when the session is lost.
    /// </summary>
    public enum PendingOnSessionLost
    {
        /// <summary>Every pending call fails with <see cref="SessionLostException"/>.</summary>
        Fail = 0,

        /// <summary>
        /// Pending <c>[MetaMethod(Idempotent = true)]</c> calls are resent in the new session, in the
        /// order they were made; the entity applies each at most once. They are also predicted again on
        /// the state the new session brings, except those it already contains. Other calls fail as with
        /// <see cref="Fail"/>, unless <see cref="OfflineQueueOptions.HoldUnsentCallsAcrossSessionLoss"/>
        /// keeps those that were never sent. Everything fails on
        /// <see cref="SessionRecoveryAction.Disconnect"/> or against a server that does not support
        /// idempotent calls.
        /// </summary>
        ResendIdempotent = 1,
    }

    /// <summary>
    /// 0.24.0+ Context passed to <see cref="IMetaSessionRecoveryHandler.OnSessionLostAsync"/>.
    /// </summary>
    public sealed class SessionLostInfo
    {
        /// <summary>The sessionId the client was trying to resume.</summary>
        public System.Guid OldSessionId { get; init; }

        /// <summary>
        /// Ids of the entities open before the loss.
        /// </summary>
        public IReadOnlyList<string> KnownEntityIds { get; init; } = System.Array.Empty<string>();

        /// <summary>
        /// <see cref="Core.Transport.SessionConnectFailureReason.SessionUnknown"/>: the session is gone.
        /// <see cref="Core.Transport.SessionConnectFailureReason.SubscriptionReclaimFailed"/>: the server
        /// has the session but could not reach an entity of it.
        /// </summary>
        public Core.Transport.SessionConnectFailureReason FailureReason { get; init; }

        /// <summary>Server-supplied reason string (typically diagnostic, may be null).</summary>
        public string? Reason { get; init; }
    }

    /// <summary>
    /// Starts over (<see cref="SessionRecoveryAction.Restart"/>) when the session is gone: nobody knows
    /// what the game missed with it. A session the server still has continues with
    /// <see cref="SessionRecoveryAction.Reconnect"/>.
    /// </summary>
    public sealed class DefaultSessionRecoveryHandler : IMetaSessionRecoveryHandler
    {
        public Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info)
            => Task.FromResult(ActionFor(info));

        internal static SessionRecoveryAction ActionFor(SessionLostInfo info)
            => info.FailureReason == Core.Transport.SessionConnectFailureReason.SubscriptionReclaimFailed
                ? SessionRecoveryAction.Reconnect
                : SessionRecoveryAction.Restart;
    }

    /// <summary>
    /// Thrown by failed pending RPCs at the moment the dispatcher detects session loss.
    /// Catch on the game side if you want explicit retry / drop logic per call site. Derives
    /// from <see cref="System.InvalidOperationException"/>, what these calls threw before.
    /// </summary>
    public sealed class SessionLostException : System.InvalidOperationException
    {
        public SessionLostException(string message) : base(message) { }
    }
}
