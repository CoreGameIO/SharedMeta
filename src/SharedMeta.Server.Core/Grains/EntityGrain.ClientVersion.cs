using Microsoft.Extensions.Logging;
using SharedMeta.Core;
using SharedMeta.Core.Packets;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Server.Core.Grains
{
    // Which client version the entity runs under: it decides the config branch and how far the state
    // migrates.
    //
    //   Global           the server's current version.
    //   Has an owner     the owner's version, or the server's current one once the owner's is retired.
    //   Anything else    the lowest allowed version of those subscribed; with nobody subscribed, the
    //                    version the entity last ran under. A Shared one does not go past the server's
    //                    current version.
    //
    // Versions are compared by Major.Minor: a patch is content and moves nobody.
    public partial class EntityGrain<TState>
    {
        private readonly ClientVersionPolicy? _clientVersionPolicy;

        // While somebody is subscribed the version stands still, and the configs are pinned with it. The
        // version is null for a client that named none on a server without a current version.
        private bool _sessionOpen;
        private string? _sessionVersion;
        private DateTime _sessionMovedUtc;

        // Those moved off by the last move who hold the entity, with their versions. They come back one by one and hold the
        // session until they do: the first one back would take it further, past the next.
        private readonly Dictionary<string, string?> _returning = new();

        // Whether the entity id is a player's id. Null until asked.
        private bool? _idIsPlayer;

        // The version of the client behind the running call, for the entities the call reaches. Null when
        // no client is: each of them finds its own.
        private string? _clientVersionOfCall;

        private bool _unresolvableVersionReported;

        // Who has not come back by then is not waited for any more. Set by tests only.
        internal static TimeSpan ReturnTime { get; set; } = TimeSpan.FromMinutes(1);

        // The version of the running call, kept as the entity's own only if the call changes something.
        private string? _versionToKeep;

        // The record of the subscribers and the version differs from the stored one.
        private bool _subscribersUnwritten;

        private string? CurrentVersion => _configVersionResolver?.CurrentClientVersion is { Length: > 0 } current ? current : null;

        private static bool IsNewerBranch(string? version, string? than)
            => MetaConfigVersion.TryParseLenient(version, out var a) && MetaConfigVersion.TryParseLenient(than, out var b)
               && (a.Major, a.Minor).CompareTo((b.Major, b.Minor)) > 0;

        private static string? Lower(string? a, string? b)
            => string.IsNullOrEmpty(a) ? b : IsNewerBranch(a, b) ? b : a;

        // A tester's build ahead of the release must not take a clan along. Whoever opens a private
        // entity is most likely its player.
        private string? VersionFor(MetaProviderBase<TState> provider, string? clientVersion)
            => provider.Scope == EntityScope.Shared || string.IsNullOrEmpty(clientVersion) ? Lower(clientVersion, CurrentVersion) : clientVersion;

        // ── A call ───────────────────────────────────────────────────────

        /// <param name="sessionMovedForCall">The open session was moved for this call, which runs in it though nobody is left there.</param>
        private ValueTask SupplyVersionAsync(RpcCall call, bool sessionMovedForCall = false)
        {
            var chosenByServerCode = (call.Options & ServerCallOptions.ExplicitVersion) != 0 && !string.IsNullOrEmpty(call.CallerClientVersion);
            _clientVersionOfCall = chosenByServerCode || string.IsNullOrEmpty(call.CallerClientVersion) ? null : call.CallerClientVersion;
            _versionToKeep = null;
            if (_activeProviderBase is not { } provider) return default;

            if (provider.Scope == EntityScope.Global)
            {
                provider.CallerKeepsItsVersion = true;
                provider.RunningClientVersion = CurrentVersion;
                return default;
            }

            if (!sessionMovedForCall) CloseSessionWhenEmpty();
            provider.CallerKeepsItsVersion = call.CallerId != null && _subscriberRefs.ContainsKey(call.CallerId);
            if (_sessionOpen)
            {
                provider.RunningClientVersion = _sessionVersion;
                return default;
            }
            return SupplyVersionWithoutSessionAsync(provider, call, chosenByServerCode);
        }

        private async ValueTask SupplyVersionWithoutSessionAsync(MetaProviderBase<TState> provider, RpcCall call, bool chosenByServerCode)
        {
            var owner = chosenByServerCode ? null : await FindOwnerAsync(provider, call.CallerId);
            var version = chosenByServerCode ? call.CallerClientVersion
                : owner == null ? await VersionOfEmptyEntityAsync(provider, _clientVersionOfCall)
                : await VersionOfOwnerAsync(provider, owner, call.CallerId == owner ? _clientVersionOfCall : null);

            // A method that came with a later schema: nobody is there to be shut out of an entity
            // without an owner. An owner is protected unless the call says otherwise.
            var mayGoFurther = AllowsForcedMigration(call) || (owner == null && !chosenByServerCode);
            if (mayGoFurther && CurrentVersion is { } current && version != current
                && provider.NeedsNewerSchema(call.MethodId, version) && !provider.NeedsNewerSchema(call.MethodId, current))
                version = current;

            provider.RunningClientVersion = version;

            if (owner != null || chosenByServerCode) return;
            var last = _subscribersState.State.RunningVersion;
            // Otherwise the next call would go back to the version left behind. A client has founded a clan:
            // until they open it, a call from a newer one must not take it out of their reach. An entity
            // only server code knows has nobody to wait for and follows the server.
            var remember = string.IsNullOrEmpty(last)
                ? provider.Scope == EntityScope.Shared && _clientVersionOfCall != null
                : IsNewerBranch(version, last);
            if (remember) _versionToKeep = version;
        }

        /// <summary>
        /// The running call has changed the entity. A refused call, or a look at an id nobody has created,
        /// does not come here and decides nothing for the next.
        /// </summary>
        private void KeepVersionOfCall()
        {
            if (_versionToKeep == null) return;
            _subscribersState.State.RunningVersion = _versionToKeep;
            _versionToKeep = null;
            _subscribersUnwritten = true;
        }

        /// <summary>What runs next is not on behalf of the previous caller.</summary>
        private void ForgetCall()
        {
            _clientVersionOfCall = null;
            _versionToKeep = null;
        }

        private static bool AllowsForcedMigration(RpcCall call) => (call.Options & ServerCallOptions.AllowForcedMigration) != 0;

        /// <summary>
        /// Server code asked for a method the open session cannot run, and allowed to migrate for it.
        /// Before the call takes its sequence number: moving the session takes one of its own. Returns true
        /// when it was moved.
        /// </summary>
        private async ValueTask<bool> MoveSessionIfForcedAsync(RpcCall call)
        {
            if (!AllowsForcedMigration(call) || !_sessionOpen || _activeProviderBase is not { } provider) return false;
            if (!provider.NeedsNewerSchema(call.MethodId) || CurrentVersion is not { } current || provider.NeedsNewerSchema(call.MethodId, current)) return false;
            ForgetCall();
            await MoveSessionAsync(provider, current, joiningPlayerId: null);
            return true;
        }

        // ── A subscriber ─────────────────────────────────────────────────

        /// <summary>
        /// Brings the entity to the version it has to run under with this player and pins the configs.
        /// Returns true when the state changed: a client holding the previous one needs a snapshot.
        /// Throws for a client that cannot read the state.
        /// </summary>
        private async Task<bool> AdmitAsync(string playerId, string? clientVersion)
        {
            // Before anything changes for a client that is not let in, and again for the migrated state.
            EnsureClientReadsState(playerId, clientVersion);
            ForgetCall();
            CloseSessionWhenEmpty();

            var changed = false;
            string? versionToOpen = null;
            if (_activeProviderBase is { } provider)
            {
                if (provider.Scope == EntityScope.Global)
                    changed = await InitOrMigrateAsync(provider, CurrentVersion ?? clientVersion);
                else if (_sessionOpen)
                    // A move that was not stored left the state ahead of the store.
                    changed = await MoveSessionForAsync(provider, playerId, clientVersion) || await FinishOwedWriteAsync();
                else
                {
                    var owner = await FindOwnerAsync(provider, playerId);
                    versionToOpen = owner != null ? await VersionOfOwnerAsync(provider, owner, playerId == owner ? clientVersion : null)
                        // Lower than the entity ran under before, when only an old client is here.
                        : await HoldsAsync(clientVersion) ? VersionFor(provider, clientVersion)
                        : await VersionOfEmptyEntityAsync(provider, clientVersion);
                    changed = await InitOrMigrateAsync(provider, versionToOpen);
                }
                EnsureClientReadsState(playerId, clientVersion);
            }

            await JoinConfigPinsAsync(playerId, clientVersion, versionToOpen);
            return changed;
        }

        // Only a schema step marked Breaking refuses older clients: the others can skip fields they do
        // not know.
        private void EnsureClientReadsState(string playerId, string? clientVersion)
        {
            if (_provider.IsClientConfigCompatible(clientVersion, out var requirement)) return;
            _logger.LogWarning(
                "[EntityGrain] Subscribe rejected (breaking schema): entity={EntityId} player={PlayerId} " +
                "client configs do not meet {Requirement} required by the current state schema.",
                _entityId, playerId, requirement);
            throw new IncompatibleFeatureException(new FeatureRequirement
            {
                FeatureKind = "State",
                Identifier = StateTypeName,
                MinRequiredVersion = requirement ?? "",
                Reason = "State schema introduced a structural change ([MetaStateVersion(..., Breaking = true)]). Update the client to use this entity.",
            });
        }

        private async Task<bool> InitOrMigrateAsync(MetaProviderBase<TState> provider, string? version)
        {
            provider.RunningClientVersion = version;
            if (!await provider.RunInitOrMigrateAsync(version, provider.ComputeSchemaCapForClient(version)))
            {
                // Perhaps migrated by an earlier subscribe that failed at the store: this client was
                // not told of it.
                return await FinishOwedWriteAsync();
            }

            PersistRandomBytes();
            await WriteEntityStateAsync();
            _logger.EntityStateInitialized(typeof(TState).Name, _entityId, _persistentState.State.Version);
            return true;
        }

        // ── The session ──────────────────────────────────────────────────

        private void OpenSession(MetaProviderBase<TState> provider, string? version)
        {
            try
            {
                provider.EstablishConfigPinsFromClientVersion(version);
            }
            catch
            {
                // One of several configs has no such version. The others must not stay pinned without a session.
                provider.ClearConfigPins();
                throw;
            }
            provider.RunningClientVersion = version;
            _sessionVersion = version;
            _sessionOpen = true;
        }

        private void CloseSession()
        {
            _activeProviderBase?.ClearConfigPins();
            _sessionVersion = null;
            _sessionOpen = false;
            _returning.Clear();
        }

        /// <summary>
        /// Resolves the configs of the open session again. Without a readable version the old pins stay:
        /// a session closed under its subscribers would let the next one open it under another version.
        /// </summary>
        private void RenewConfigPins(MetaProviderBase<TState> provider)
        {
            var pins = provider.CopyConfigPins();
            provider.ClearConfigPins();
            try
            {
                provider.EstablishConfigPinsFromClientVersion(_sessionVersion);
            }
            catch
            {
                provider.RestoreConfigPins(pins);
                throw;
            }
        }

        private bool WaitsForReturning => _returning.Count > 0 && DateTime.UtcNow - _sessionMovedUtc <= ReturnTime;

        /// <summary>The player will not come back as they are. Any other failure may pass.</summary>
        private static bool IsRefusal(Exception ex) => ex is IncompatibleFeatureException or EntityAccessDeniedException;

        private async Task StopWaitingForAsync(string playerId)
        {
            // It may be the last one that held the session for those who are back.
            if (_returning.Remove(playerId)) await RaiseSessionAfterLeavingAsync();
        }

        private void CloseSessionWhenEmpty()
        {
            if (_sessionOpen && Subscribers.Count == 0 && !WaitsForReturning) CloseSession();
        }

        /// <summary>
        /// A player joins an open session. The owner takes it to their own version; with no owner it goes
        /// up when nobody holds it down any more. Returns true when the subscribers were moved.
        /// </summary>
        private async Task<bool> MoveSessionForAsync(MetaProviderBase<TState> provider, string playerId, string? clientVersion)
        {
            var owner = await FindOwnerAsync(provider, playerId);
            if (owner == null) return await RaiseSessionAsync(provider, playerId, clientVersion);
            if (playerId != owner) return false;
            var version = await VersionOfOwnerAsync(provider, owner, clientVersion);
            return (IsNewerBranch(version, _sessionVersion) || IsNewerBranch(_sessionVersion, version))
                && await MoveSessionAsync(provider, version!, playerId);
        }

        /// <summary>
        /// Moves the session up to the lowest version among those who hold it. Who is on a retired
        /// version, or named none, holds nothing.
        /// </summary>
        /// <param name="joiningPlayerId">A player not registered yet, or registered with a previous client; null when somebody left.</param>
        private async Task<bool> RaiseSessionAsync(MetaProviderBase<TState> provider, string? joiningPlayerId, string? joiningVersion)
        {
            string? lowest = null;
            if (joiningPlayerId != null && await HoldsAsync(joiningVersion))
            {
                if (!IsNewerBranch(joiningVersion, _sessionVersion)) return false;
                lowest = joiningVersion;
            }
            foreach (var (playerId, version) in SessionMembers())
            {
                if (playerId == joiningPlayerId || !await HoldsAsync(version)) continue;
                // Mostly the first one ends it.
                if (!IsNewerBranch(version, _sessionVersion)) return false;
                lowest = Lower(version, lowest ?? version);
            }

            // Nobody holds it: it stays, unless it is on a retired version itself.
            if (lowest == null && (string.IsNullOrEmpty(_sessionVersion) || !await IsRetiredAsync(_sessionVersion))) return false;
            var target = VersionFor(provider, lowest);
            return IsNewerBranch(target, _sessionVersion) && await MoveSessionAsync(provider, target!, joiningPlayerId);
        }

        private List<(string PlayerId, string? ClientVersion)> SessionMembers()
        {
            var members = new List<(string, string?)>(Subscribers.Count + _returning.Count);
            foreach (var (playerId, subscriber) in Subscribers) members.Add((playerId, subscriber.ClientVersion));
            if (WaitsForReturning)
                foreach (var (playerId, version) in _returning) members.Add((playerId, version));
            return members;
        }

        private async ValueTask<bool> HoldsAsync(string? clientVersion)
            => !string.IsNullOrEmpty(clientVersion) && !await IsRetiredAsync(clientVersion);

        /// <summary>
        /// Changes the version under those subscribed. Their copies, pins and the checks they passed
        /// belong to the version left behind, so they are dropped and subscribe again: a client that
        /// cannot run the new one is refused there. Returns false when nothing they hold changed.
        /// </summary>
        private async Task<bool> MoveSessionAsync(MetaProviderBase<TState> provider, string version, string? joiningPlayerId)
        {
            var from = _sessionVersion;
            var holding = new List<(string PlayerId, string? ClientVersion)>();
            foreach (var (playerId, subscriber) in Subscribers)
                if (await HoldsAsync(subscriber.ClientVersion)) holding.Add((playerId, subscriber.ClientVersion));

            var pins = provider.CopyConfigPins();
            provider.ClearConfigPins();
            bool migrated;
            try
            {
                provider.EstablishConfigPinsFromClientVersion(version);
                await provider.WarmConfigCachesAsync(version);
                provider.RunningClientVersion = version;
                migrated = await provider.RunInitOrMigrateAsync(version, provider.ComputeSchemaCapForClient(version));
            }
            catch
            {
                provider.RestoreConfigPins(pins);
                throw;
            }

            _sessionVersion = version;
            _subscribersState.State.RunningVersion = version;
            _subscribersUnwritten = true;
            if (!migrated && provider.HasConfigPins(pins)) return false;

            _logger.LogInformation("[EntityGrain] {EntityId} moves from client version {From} to {To}, migrated: {Migrated}, {Count} subscriber(s) reload",
                _entityId, from, version, migrated, _subscriberRefs.Count);
            // Those nobody waits for any more must not hold the entity again.
            if (!WaitsForReturning) _returning.Clear();
            _sessionMovedUtc = DateTime.UtcNow;
            foreach (var (playerId, clientVersion) in holding) _returning[playerId] = clientVersion;
            await RevokeSubscribersAsync(provider, joiningPlayerId);
            return true;
        }

        /// <summary>
        /// Drops every subscription after the state or the configs changed outside any call, and stores
        /// the state. The sessions are told, except that of <paramref name="exceptPlayerId"/>, who is
        /// subscribing right now.
        /// </summary>
        private async Task RevokeSubscribersAsync(MetaProviderBase<TState> provider, string? exceptPlayerId)
        {
            // A new sequence number, so a session that knew the old one sees a gap on its next reclaim and
            // gets the new state instead of Continued.
            provider.SeedEntitySequence(++_persistentState.State.EntitySequenceNumber);

            var revoked = _subscriberRefs.ToList();
            foreach (var (playerId, _) in revoked) DropSubscriber(playerId);
            Subscribers.Clear();
            _subscribersUnwritten = true;

            try
            {
                PersistRandomBytes();
                await WriteEntityStateAsync();
            }
            finally
            {
                foreach (var (playerId, session) in revoked)
                {
                    if (playerId == exceptPlayerId) continue;
                    try
                    {
                        await session.NotifySubscriptionRevokedAsync(_entityId, StateTypeName);
                    }
                    catch (Exception ex)
                    {
                        // The session learns on its next call (CallerNotSubscribed) and reloads then.
                        _logger.LogWarning(ex, "[EntityGrain] Revoking {PlayerId}'s subscription to {EntityId} failed", playerId, _entityId);
                    }
                }
            }
        }

        /// <summary>Somebody left: perhaps nobody holds the version any more.</summary>
        private async Task RaiseSessionAfterLeavingAsync()
        {
            if (!_sessionOpen || Subscribers.Count == 0 || _activeProviderBase is not { } provider) return;
            try
            {
                if (await FindOwnerAsync(provider, participantId: null) != null) return;
                ForgetCall();
                await RaiseSessionAsync(provider, joiningPlayerId: null, joiningVersion: null);
            }
            catch (Exception ex)
            {
                // Not the business of the player who left. The next one who joins or leaves tries again.
                _logger.LogError(ex, "[EntityGrain] {EntityId} could not move on from client version {ClientVersion}", _entityId, _sessionVersion);
            }
        }

        // ── Whose entity, and at what version ────────────────────────────

        /// <summary>
        /// The player whose version the entity follows, or null when it has none: a shared entity, or a
        /// private one that does not tell.
        /// </summary>
        /// <param name="participantId">Who calls or subscribes, if a player does.</param>
        private async ValueTask<string?> FindOwnerAsync(MetaProviderBase<TState> provider, string? participantId)
        {
            if (provider.AccessPolicy is EntityAccessPolicy.OwnerOnly or EntityAccessPolicy.UserOwned) return _entityId;
            if (provider.Scope != EntityScope.Private) return null;
            if (provider.NamesOwner) return provider.GetOwnerPlayerId() is { Length: > 0 } named ? named : null;

            // Asked once per activation: most entities that are not a player's never become one, and a
            // player who comes later is recognized by the id.
            if (participantId == _entityId) _idIsPlayer = true;
            _idIsPlayer ??= await ReadPlayerVersionAsync(_entityId) != null;
            return _idIsPlayer.Value ? _entityId : null;
        }

        private Task<string?> ReadPlayerVersionAsync(string playerId)
            => GrainFactory.GetGrain<IPlayerVersionGrain>(playerId).GetMaxClientVersionAsync();

        /// <summary>
        /// The version the owner plays, as they connected last. Read each time: the owner may have updated
        /// since. A failure to read it fails the call, since a migration to another version cannot be undone.
        /// </summary>
        /// <param name="named">The version of the owner's own client when it is the one asking.</param>
        private async ValueTask<string?> VersionOfOwnerAsync(MetaProviderBase<TState> provider, string owner, string? named)
        {
            if (await HoldsAsync(named) && provider.IsClientConfigCompatible(named, out _)) return named;
            var recorded = await ReadPlayerVersionAsync(owner);
            return !string.IsNullOrEmpty(recorded) && await IsUsableAsync(provider, recorded) ? recorded : CurrentVersion ?? named ?? recorded;
        }

        private async ValueTask<string?> VersionOfEmptyEntityAsync(MetaProviderBase<TState> provider, string? clientVersion)
        {
            if (_subscribersState.State.RunningVersion is { Length: > 0 } last && await IsUsableAsync(provider, last)) return last;
            if (CurrentVersion is not { } current) return clientVersion;
            return VersionFor(provider, clientVersion) is { } version && version != current && await IsUsableAsync(provider, version) ? version : current;
        }

        private async ValueTask<bool> IsRetiredAsync(string clientVersion)
            => _clientVersionPolicy != null && await _clientVersionPolicy.IsRetiredAsync(clientVersion);

        /// <summary>
        /// Clients of the version are still let in and can read the entity. One that is not usable has
        /// nobody to protect, and its configs may be gone.
        /// </summary>
        private async ValueTask<bool> IsUsableAsync(MetaProviderBase<TState> provider, string version)
        {
            if (await IsRetiredAsync(version)) return false;
            try
            {
                if (!provider.IsClientConfigCompatible(version, out _)) return false;
                provider.ComputeSchemaCapForClient(version);
                await provider.WarmConfigCachesAsync(version);
                return true;
            }
            // How providers say that there is no such config. Any other failure (a store out of reach)
            // fails the call. So does a version this silo has not heard of yet, in the middle of a
            // rollout: the server's own one is older then.
            catch (InvalidOperationException ex) when (!IsNewerBranch(version, CurrentVersion))
            {
                // Asked again on every such call.
                if (!_unresolvableVersionReported)
                    _logger.LogWarning(ex, "[EntityGrain] {EntityId} belongs to client version {ClientVersion}, whose config cannot be resolved: running under the server's version", _entityId, version);
                _unresolvableVersionReported = true;
                return false;
            }
        }
    }
}
