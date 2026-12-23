using System;
using System.Collections.Generic;
using SharedMeta.Core;
using SharedMeta.Core.Logging;
using SharedMeta.Core.Patch;
using SharedMeta.Core.Reactive;
using SharedMeta.Core.Transport;

namespace SharedMeta.Client
{
    /// <summary>A copy of an entity that a snapshot from the server (or a saved one) replaced.</summary>
    internal sealed class ReplacedEntity
    {
        public (string EntityId, string StateTypeName) Key { get; init; }

        /// <summary>The session had run the calls up to this request id when it took the snapshot.</summary>
        public long LastDispatchedRequestId { get; init; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCallCounter"/>.</summary>
        public long AppliedCallCounter { get; init; }

        /// <summary>See <see cref="SubscriptionResult.LastClientTimeTicks"/>.</summary>
        public long LastClientTimeTicks { get; init; }

        /// <summary>See <see cref="SubscriptionResult.AppliedCrossCalls"/>.</summary>
        public AppliedCrossCalls? CrossCalls { get; init; }

        /// <summary>Calls issued after this one (<see cref="PendingRequest.EnqueueSeq"/>) ran on the new copy already.</summary>
        public long InstalledAtSeq { get; set; }

        /// <summary>The game has the entity open, so there is a local copy to predict on.</summary>
        public bool IsOpen { get; set; }

        /// <summary>Optimistic calls to this entity that the snapshot does not contain.</summary>
        public HashSet<PendingRequest> Missing { get; } = new();

        /// <summary>
        /// Whether the snapshot contains the call, or with a <paramref name="path"/> the cross-entity
        /// call it made to this entity.
        /// </summary>
        /// <remarks>
        /// A session runs the calls of a client one by one, each to its end, so an entity that has seen
        /// a later call has everything of the earlier ones. The called entity is written last.
        /// </remarks>
        public bool Contains(PendingRequest call, string? path = null)
        {
            if (call.RequestId > 0 && call.RequestId <= LastDispatchedRequestId) return true;
            if (call.CallCounter == 0) return false;
            if (call.CallCounter <= AppliedCallCounter) return true;
            if (CrossCalls == null) return false;
            return call.CallCounter < CrossCalls.CallCounter || FindApplied(call, path) != null;
        }

        /// <summary>The cross-entity call of <paramref name="call"/> with the answer the server gave, if it came with the snapshot.</summary>
        public AppliedCrossCall? FindApplied(PendingRequest call, string? path)
        {
            if (CrossCalls == null || CrossCalls.CallCounter != call.CallCounter) return null;
            foreach (var applied in CrossCalls.Calls)
                if (applied.Path == path) return applied;
            return null;
        }
    }

    /// <summary>Runs one call locally, or only the cross-entity call the replay names. False: no API client knows the method.</summary>
    internal delegate bool RepredictCall(string entityId, string stateTypeName, ushort methodId,
        ReadOnlyMemory<byte> argsBytes, long serverTimeTicks, ICrossCallReplay? crossCalls);

    /// <summary>
    /// Brings the local copies back to "the server's state plus the calls it has not run yet" after
    /// some of them were replaced by snapshots.
    /// </summary>
    /// <remarks>
    /// A CrossOptimistic call changes several entities, and only some of them may have been replaced:
    /// the rest still have its effect. The server also writes the entities of one call one after
    /// another, so a snapshot can contain a part of a call. Every call is therefore examined entity by
    /// entity, in the order the calls were made, and runs only where its effect is missing. What it got
    /// from an entity where it does not run is taken from the record of its first prediction, or from
    /// the server's own answer when that came with the snapshot.
    /// <para>
    /// The new state can lead a call another way than before: it asks a kept copy for something else,
    /// or returns something else to one. Such a copy cannot be corrected here and is reported in
    /// <see cref="Stale"/>: it needs a snapshot of its own.
    /// </para>
    /// <para>
    /// An entity opened from its saved copy is rebuilt alone, from the records only, and does not change
    /// them: the saved copies of the entities can be from different moments, and the records were made
    /// when all of them were at hand. So the order in which the game opens them makes no difference.
    /// </para>
    /// </remarks>
    internal sealed class PredictionRebuild
    {
        private readonly Dictionary<(string EntityId, string StateTypeName), ReplacedEntity> _replaced = new();
        private readonly List<PendingRequest> _calls;
        private readonly HashSet<PendingRequest> _restamped;
        private readonly Func<(string EntityId, string StateTypeName), bool> _isOpen;
        private readonly Func<ushort, ushort?> _toClientMethodId;
        private readonly Action<PredictionRebuild> _finished;
        private readonly bool _fromSavedCopy;
        private RepredictCall _repredict = (_, _, _, _, _, _) => false;

        /// <param name="replaced">The replaced copies.</param>
        /// <param name="calls">Optimistic calls the server may not have run yet, in the order they were made.</param>
        /// <param name="restamped">Those of them that will now run at another time than they were predicted at.</param>
        /// <param name="isOpen">Whether the game has an entity open.</param>
        /// <param name="toClientMethodId">Translates a server method id; null when this client has no such method.</param>
        /// <param name="finished">Called at the end of <see cref="Run"/>.</param>
        /// <param name="fromSavedCopy">The only replaced copy comes from the disk, without a session.</param>
        public PredictionRebuild(
            IEnumerable<ReplacedEntity> replaced,
            List<PendingRequest> calls,
            HashSet<PendingRequest> restamped,
            Func<(string EntityId, string StateTypeName), bool> isOpen,
            Func<ushort, ushort?> toClientMethodId,
            Action<PredictionRebuild> finished,
            bool fromSavedCopy = false)
        {
            foreach (var entity in replaced) _replaced[entity.Key] = entity;
            _calls = calls;
            _restamped = restamped;
            _isOpen = isOpen;
            _toClientMethodId = toClientMethodId;
            _finished = finished;
            _fromSavedCopy = fromSavedCopy;
        }

        public IReadOnlyList<PendingRequest> Calls => _calls;

        /// <summary>Copies that now differ from what the server will have.</summary>
        public HashSet<(string EntityId, string StateTypeName)> Stale { get; } = new();

        /// <summary>
        /// Calls the server ran, or will run, differently than this client can tell, and where that was
        /// noticed. Another snapshot now would say the same, so it waits for the call's answer.
        /// </summary>
        public List<(PendingRequest Call, (string EntityId, string StateTypeName) Key)> UnclearUntilAnswered { get; } = new();

        /// <summary>False when every pending call is in all the copies, with the same answers.</summary>
        public bool HasWork
        {
            get
            {
                foreach (var call in _calls)
                {
                    if (_replaced.TryGetValue((call.EntityId, call.StateTypeName), out var entity)
                        && entity.IsOpen && entity.Missing.Contains(call)) return true;
                    if (call.CrossCalls == null) continue;
                    foreach (var record in call.CrossCalls)
                    {
                        if (IsMissingFrom(record, call)) return true;
                        if (IsRunByServer(record, call, out var target)
                            && target.FindApplied(call, record.Path) is { } applied && !IsSameAnswer(applied, record)) return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Runs game code and raises state events at the end: the caller holds no lock.
        /// </summary>
        public void Run(RepredictCall? repredict)
        {
            if (repredict != null) _repredict = repredict;
            StateEvents.Hold(RunCalls);
        }

        private void RunCalls()
        {
            foreach (var call in _calls)
            {
                var key = (call.EntityId, call.StateTypeName);
                bool runBody = _replaced.TryGetValue(key, out var entity) && entity.IsOpen && entity.Missing.Contains(call);
                if (!call.IsCrossOptimistic)
                {
                    if (runBody) RunCall(key, call.MethodId, call.Payload, call, replay: null);
                    continue;
                }
                if (_fromSavedCopy)
                {
                    RunOnSavedCopy(call, runBody);
                    continue;
                }

                var results = new List<CrossEntityLocalResult>();
                if (!runBody || !RunBody(call, results))
                {
                    if (call.CrossCalls == null) continue;
                    bool changed = false;
                    foreach (var record in TopRecords(call))
                        changed |= Visit(call, record, key, results, visited: null);
                    if (!changed) continue;
                }
                call.CrossCalls = results;
            }
            _finished(this);
        }

        private void RunOnSavedCopy(PendingRequest call, bool runBody)
        {
            if (runBody)
            {
                RunCall((call.EntityId, call.StateTypeName), call.MethodId, call.Payload, call, new Replay(this, call, path: null, new List<CrossEntityLocalResult>()));
                return;
            }
            if (call.CrossCalls == null) return;
            foreach (var record in call.CrossCalls)
                if (IsMissingFrom(record, call))
                    RunCall((record.EntityId, record.StateTypeName), record.MethodId, record.ArgsBytes, call,
                        new Replay(this, call, record.Path, new List<CrossEntityLocalResult>()));
        }

        private bool RunBody(PendingRequest call, List<CrossEntityLocalResult> results)
        {
            var replay = new Replay(this, call, path: null, results);
            if (RunCall((call.EntityId, call.StateTypeName), call.MethodId, call.Payload, call, replay) == Outcome.NotHandled)
                return false;
            if (call.CrossCalls != null) MarkAbandoned(call, call.CrossCalls, replay);
            return true;
        }

        /// <summary>
        /// Runs the recorded cross-entity call, or the calls it made in turn, where the effect is
        /// missing. True when the records changed.
        /// </summary>
        private bool Visit(PendingRequest call, CrossEntityLocalResult record, (string EntityId, string StateTypeName) caller,
            List<CrossEntityLocalResult> results, HashSet<string>? visited)
        {
            visited?.Add(record.Path);
            var key = (record.EntityId, record.StateTypeName);
            if (IsRunByServer(record, call, out var entity))
            {
                var applied = entity.FindApplied(call, record.Path);
                if (applied == null || IsSameAnswer(applied, record))
                {
                    KeepBelow(call, record.Path, asPredicted: true, results, visited);
                    results.Add(record);
                    return false;
                }
                // The calling entity's copy was computed from the old answer.
                call.WasRepredicted = true;
                if (HasPrediction(caller, call)) Stale.Add(caller);
                KeepBelow(call, record.Path, asPredicted: false, results, visited);
                results.Add(WithAnswer(record, record.ArgsBytes, applied.ResultBytes));
                return true;
            }
            if (IsMissingFrom(record, call) && RunRecorded(call, record, caller, results))
            {
                if (visited != null)
                    foreach (var nested in Below(call, record.Path)) visited.Add(nested.Path);
                return true;
            }

            bool changed = false;
            foreach (var nested in ChildrenOf(call, record.Path))
                changed |= Visit(call, nested, key, results, visited);
            results.Add(record);
            return changed;
        }

        /// <summary>
        /// The calls made in turn by one the server ran: it ran them too, and wrote them before that one,
        /// so nothing has to run even where a snapshot does not show them. A kept copy has them as
        /// predicted, which is right only when the server went the same way.
        /// </summary>
        private void KeepBelow(PendingRequest call, string path, bool asPredicted, List<CrossEntityLocalResult> results, HashSet<string>? visited)
        {
            foreach (var nested in Below(call, path))
            {
                visited?.Add(nested.Path);
                var key = (nested.EntityId, nested.StateTypeName);
                if (asPredicted) results.Add(nested);
                else if (HasPrediction(key, call)) Stale.Add(key);
            }
        }

        private bool IsSameAnswer(AppliedCrossCall applied, CrossEntityLocalResult record)
            => IsSameCall(applied, record.MethodId, record.ArgsBytes) && applied.ResultBytes.AsSpan().SequenceEqual(record.ResultBytes);

        private bool IsSameCall(AppliedCrossCall applied, ushort methodId, byte[] argsBytes)
            => _toClientMethodId(applied.MethodId) == methodId && applied.ArgsCrc == PatchCrc.Compute(argsBytes);

        private static CrossEntityLocalResult WithAnswer(CrossEntityLocalResult record, byte[] argsBytes, byte[] resultBytes) => new()
        {
            Path = record.Path,
            EntityId = record.EntityId,
            StateTypeName = record.StateTypeName,
            MethodId = record.MethodId,
            ServiceName = record.ServiceName,
            MethodName = record.MethodName,
            ResultType = record.ResultType,
            ArgsBytes = argsBytes,
            ResultBytes = resultBytes,
        };

        private bool RunRecorded(PendingRequest call, CrossEntityLocalResult record, (string EntityId, string StateTypeName) caller,
            List<CrossEntityLocalResult> results)
        {
            var key = (record.EntityId, record.StateTypeName);
            var replay = new Replay(this, call, record.Path, new List<CrossEntityLocalResult>());
            if (RunCall(key, record.MethodId, record.ArgsBytes, call, replay) == Outcome.NotHandled)
            {
                // The server leaves this client out of the broadcast of its own call, so nothing else
                // would bring the effect.
                UnclearUntilAnswered.Add((call, key));
                return false;
            }
            call.WasRepredicted = true;
            // What the caller asks for depends on its state, which is not here.
            if (!_isOpen(caller)) UnclearUntilAnswered.Add((call, key));
            results.AddRange(replay.Results);
            MarkAbandoned(call, Below(call, record.Path), replay);

            // The calling entity's copy was computed from the old answer.
            var rerun = Find(replay.Results, record.Path);
            if ((rerun == null || !rerun.ResultBytes.AsSpan().SequenceEqual(record.ResultBytes)) && HasPrediction(caller, call))
                Stale.Add(caller);
            return true;
        }

        private enum Outcome { Done, Failed, NotHandled }

        private Outcome RunCall((string EntityId, string StateTypeName) key, ushort methodId, ReadOnlyMemory<byte> args,
            PendingRequest call, Replay? replay)
        {
            var outerContext = MetaContextAccessor.Current;
            try
            {
                if (_repredict(key.EntityId, key.StateTypeName, methodId, args, call.ServerTimeTicks, replay))
                    return Outcome.Done;
                MetaLog.Warning($"[ClientDispatcher] No API client of {key.EntityId} ({key.StateTypeName}) re-predicted methodId={methodId}; its effect appears when the server's next state arrives");
                return Outcome.NotHandled;
            }
            catch (Exception ex)
            {
                MetaLog.Error($"[ClientDispatcher] Re-predicting methodId={methodId} on {key.EntityId} threw: {ex.Message}", ex);
                return Outcome.Failed;
            }
            finally
            {
                MetaContextAccessor.Current = outerContext;
            }
        }

        // The call went another way than at first: a copy that was kept has the effect of a
        // cross-entity call it does not make any more.
        private void MarkAbandoned(PendingRequest call, IEnumerable<CrossEntityLocalResult> records, Replay replay)
        {
            foreach (var record in records)
            {
                if (replay.Visited.Contains(record.Path)) continue;
                var key = (record.EntityId, record.StateTypeName);
                if (HasPrediction(key, call)) Stale.Add(key);
            }
        }

        // The copy contains the call as this client predicted it, not as the server ran it.
        private bool HasPrediction((string EntityId, string StateTypeName) key, PendingRequest call)
            => _replaced.TryGetValue(key, out var entity) ? call.EnqueueSeq > entity.InstalledAtSeq : _isOpen(key);

        private bool IsRunByServer(CrossEntityLocalResult record, PendingRequest call, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReplacedEntity? entity)
            => _replaced.TryGetValue((record.EntityId, record.StateTypeName), out entity)
               && call.EnqueueSeq <= entity.InstalledAtSeq
               && entity.Contains(call, record.Path);

        private bool IsMissingFrom(CrossEntityLocalResult record, PendingRequest call)
            => _replaced.TryGetValue((record.EntityId, record.StateTypeName), out var entity)
               && entity.IsOpen
               && call.EnqueueSeq <= entity.InstalledAtSeq
               && !entity.Contains(call, record.Path);

        private static CrossEntityLocalResult? Find(IReadOnlyList<CrossEntityLocalResult>? records, string path)
        {
            if (records == null) return null;
            foreach (var record in records)
                if (record.Path == path) return record;
            return null;
        }

        private static List<CrossEntityLocalResult> TopRecords(PendingRequest call) => ChildrenOf(call, path: null);

        // A nested call whose caller has no record (it failed after making the call) counts as made by
        // the nearest one above that has.
        private static List<CrossEntityLocalResult> ChildrenOf(PendingRequest call, string? path)
        {
            var children = new List<CrossEntityLocalResult>();
            foreach (var record in call.CrossCalls!)
            {
                var parent = record.Path;
                do
                {
                    var dot = parent.LastIndexOf('.');
                    parent = dot < 0 ? null : parent.Substring(0, dot);
                }
                while (parent != null && Find(call.CrossCalls, parent) == null);
                if (parent == path) children.Add(record);
            }
            return children;
        }

        private static List<CrossEntityLocalResult> Below(PendingRequest call, string path)
        {
            var below = new List<CrossEntityLocalResult>();
            foreach (var record in call.CrossCalls!)
                if (record.Path.StartsWith(path + ".", StringComparison.Ordinal)) below.Add(record);
            return below;
        }

        private sealed class Replay : ICrossCallReplay
        {
            private readonly PredictionRebuild _rebuild;
            private readonly PendingRequest _call;

            public Replay(PredictionRebuild rebuild, PendingRequest call, string? path, List<CrossEntityLocalResult> results)
            {
                _rebuild = rebuild;
                _call = call;
                Path = path;
                Results = results;
            }

            public string? Path { get; }
            public List<CrossEntityLocalResult> Results { get; }
            /// <summary>Recorded calls that this run made too, or that were taken care of with one it made.</summary>
            public HashSet<string> Visited { get; } = new();

            private (string EntityId, string StateTypeName) CallerOf(string path)
            {
                var dot = path.LastIndexOf('.');
                var caller = dot < 0 ? null : Find(_call.CrossCalls, path.Substring(0, dot));
                return caller == null ? (_call.EntityId, _call.StateTypeName) : (caller.EntityId, caller.StateTypeName);
            }

            public bool TryGetResult(string path, string entityId, string stateTypeName, ushort methodId,
                byte[] argsBytes, out ReadOnlyMemory<byte> resultBytes)
            {
                resultBytes = default;
                var key = (entityId, stateTypeName);
                var sameMethod = Find(_call.CrossCalls, path);
                if (sameMethod != null && (sameMethod.EntityId != entityId || sameMethod.StateTypeName != stateTypeName
                                           || sameMethod.MethodId != methodId))
                    sameMethod = null;
                if (_rebuild._fromSavedCopy)
                {
                    // Not run even when the target is open: its copy is built from the records too.
                    if (sameMethod != null) resultBytes = sameMethod.ResultBytes;
                    return true;
                }
                var record = sameMethod != null && sameMethod.ArgsBytes.AsSpan().SequenceEqual(argsBytes) ? sameMethod : null;

                if (_rebuild._replaced.TryGetValue(key, out var entity) && _call.EnqueueSeq <= entity.InstalledAtSeq
                    && (entity.IsOpen || entity.Contains(_call, path)))
                {
                    if (!entity.Contains(_call, path)) return false;
                    var applied = entity.FindApplied(_call, path);
                    if (applied != null && !_rebuild.IsSameCall(applied, methodId, argsBytes)) applied = null;
                    if (applied == null && record == null)
                    {
                        _rebuild.UnclearUntilAnswered.Add((_call, key));
                        if (!entity.IsOpen) _rebuild.UnclearUntilAnswered.Add((_call, CallerOf(path)));
                        return false;
                    }
                    if (record == null)
                    {
                        record = new CrossEntityLocalResult { Path = path, EntityId = entityId, StateTypeName = stateTypeName, MethodId = methodId };
                    }
                    else
                    {
                        Visited.Add(path);
                        _rebuild.KeepBelow(_call, path, applied == null || _rebuild.IsSameAnswer(applied, record), Results, Visited);
                    }
                    record = WithAnswer(record, argsBytes, applied != null ? applied.ResultBytes : record.ResultBytes);
                    Results.Add(record);
                    resultBytes = record.ResultBytes;
                    return true;
                }

                if (!_rebuild._isOpen(key))
                {
                    // Nothing to run it on, or to check the old answer against.
                    _rebuild.UnclearUntilAnswered.Add((_call, CallerOf(path)));
                    _rebuild.UnclearUntilAnswered.Add((_call, key));
                    if (record == null && sameMethod != null) record = WithAnswer(sameMethod, argsBytes, sameMethod.ResultBytes);
                    if (record == null) return false;
                }
                else if (record == null)
                {
                    // Runs on a copy that has the effect of what the call did at first, if anything.
                    _rebuild.Stale.Add(key);
                    return false;
                }
                if (_rebuild._restamped.Contains(_call)) _rebuild.Stale.Add(key);
                Visited.Add(path);
                foreach (var nested in ChildrenOf(_call, path))
                    _rebuild.Visit(_call, nested, key, Results, Visited);
                Results.Add(record);
                resultBytes = record.ResultBytes;
                return true;
            }
        }
    }
}
