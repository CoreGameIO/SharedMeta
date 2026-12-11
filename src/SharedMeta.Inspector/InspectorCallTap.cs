using System.Diagnostics;
using System.Text.Json.Nodes;
using Orleans.Runtime;
using SharedMeta.Core;
using SharedMeta.Core.Diagnostics;
using SharedMeta.Server.Core.Diagnostics;

namespace SharedMeta.Inspector;

/// <summary>
/// What a capture point hands to the encoder: identity and raw bytes, copied on the grain turn.
/// Decoding and JSON happen later on the background encoder.
/// </summary>
internal sealed class RawEvent
{
    public string Kind = "";
    public InspectorLevel Level;
    public string? CallId;
    public ulong SpanId;
    public ulong ParentSpanId;
    public string? StateType;
    public string? EntityId;
    public long Sequence;
    public int SubOrder;
    public DateTime StartedAtUtc;
    public long StartTimestamp;
    public double DurationMs;
    public ushort? MethodId;
    public string? Service;
    public string? Method;
    public string? CallKind;
    public string? CallerId;
    public string? CallerEntity;
    public string? TargetEntity;
    public string? TargetPlayer;
    public string? Result;
    public string? ErrorKind;
    public string? Error;
    public byte[]? Payload;
    public int PayloadSkipped;
    public byte[]? ResultBytes;
    public int ResultSkipped;
    public byte[]? StateBytes;
    public int StateSkipped;
    public JsonNode? ArgsJson;
    public int ArgsJsonBytes;
    public JsonNode? ResultJson;
    public int ResultJsonBytes;
    public int? FromVersion;
    public int? ToVersion;
    public string? SessionId;
    public string? ClientVersion;
    public string? Reason;
    // Failures: the exception is formatted on the encoder, not on the grain turn.
    public Exception? Exception;
    public ushort? FailedTriggerId;
    public string[]? CallChain;
    public int SuppressedBefore;
}

/// <summary>
/// The inspector's <see cref="IMetaCallTap"/>. Runs on the grain turn: decides, copies the bytes it
/// keeps, stamps causality, and queues. Everything else is the encoder's job.
/// </summary>
internal sealed class InspectorCallTap : IMetaCallTap, IMetaFailureTap, IServerServiceCallTap
{
    /// <summary>Orleans request-context key with the calling entity's key, set by the outgoing filter.</summary>
    internal const string CallerEntityKey = "sm.ie";

    private readonly InspectorRuntime _runtime;

    public InspectorCallTap(InspectorRuntime runtime) => _runtime = runtime;

    /// <summary>
    /// The dispatch in progress on this async flow, so the outgoing filter and server-service
    /// recorders can place what the entity sends/calls inside the operation (sequence, order, span).
    /// </summary>
    internal sealed class Frame(
        string entityKey, string stateType, string entityId, long sequence,
        InspectorLevel level, string? callerId, ulong spanId, string? callId,
        EntityState state, Frame? previous)
    {
        public readonly string EntityKey = entityKey;
        public readonly string StateType = stateType;
        public readonly string EntityId = entityId;
        public readonly long Sequence = sequence;
        public readonly InspectorLevel Level = level;
        public readonly string? CallerId = callerId;
        public readonly ulong SpanId = spanId;
        public readonly string? CallId = callId;
        public readonly EntityState State = state;
        public readonly Frame? Previous = previous;
        public volatile bool Ended;
    }

    private sealed class ServerServiceScope(RawEvent raw, MetaCallContext childContext, MetaCallContext? previousContext, ServerServiceScope? previous)
    {
        public readonly RawEvent Raw = raw;
        public readonly MetaCallContext ChildContext = childContext;
        public readonly MetaCallContext? PreviousContext = previousContext;
        public readonly ServerServiceScope? Previous = previous;
        public volatile bool Ended;
    }

    private static readonly AsyncLocal<Frame?> s_frame = new();
    private static readonly AsyncLocal<ServerServiceScope?> s_serverScope = new();

    /// <summary>
    /// Innermost dispatch still running. Begin sets the frame on the caller's flow, but a call that
    /// completes asynchronously ends inside its own async method, whose restore of the AsyncLocal
    /// does not reach the caller — so ended frames are skipped, not trusted to be unset.
    /// </summary>
    internal static Frame? CurrentFrame
    {
        get
        {
            var f = s_frame.Value;
            while (f is { Ended: true }) f = f.Previous;
            return f;
        }
    }

    private static ServerServiceScope? CurrentServerScope
    {
        get
        {
            var curCtx = MetaCallContext.Current;
            var s = s_serverScope.Value;
            while (s != null && (s.Ended || !ReferenceEquals(s.ChildContext, curCtx)))
                s = s.Previous;
            return s;
        }
    }

    /// <summary>Per-entity bookkeeping kept in <see cref="IMetaCallTapTarget.TapState"/>.</summary>
    internal sealed class EntityState
    {
        public long Sequence = long.MinValue;
        public int SubOrder;
        public ulong RootSpanId;
        public string? RootCallId;
    }

    public bool IsEnabled => _runtime.Rules.IsActive;

    public bool ShouldCapture(MetaDispatchKind kind, ushort methodId, string entityId)
    {
        var rules = _runtime.Rules;
        if (!rules.IsActive) return false;
        // Player watches and watched calling entities are known only in Begin (which declines).
        return rules.HasPlayerWatches
               || (rules.HasEntityWatches && kind is MetaDispatchKind.CrossEntity or MetaDispatchKind.Query)
               || rules.EntityLevel(entityId) != InspectorLevel.Off
               || (kind == MetaDispatchKind.Init ? rules.AnyMethodLevel : rules.MethodLevel(methodId) != InspectorLevel.Off);
    }

    public object? Begin(in MetaTapCall call)
    {
        var rules = _runtime.Rules;
        var target = call.Target;
        var methodLevel = call.Kind == MetaDispatchKind.Init
            ? (rules.AnyMethodLevel ? rules.Settings.Level : InspectorLevel.Off)
            : rules.MethodLevel(call.MethodId);
        bool fromEntity = call.Kind is MetaDispatchKind.CrossEntity or MetaDispatchKind.Query;
        var callerEntity = fromEntity ? RequestContext.Get(CallerEntityKey) as string : null;
        var level = rules.Resolve(methodLevel, target.EntityId, call.CallerId, EntityIdOf(callerEntity));
        if (level == InspectorLevel.Off) return null;

        var es = target.TapState as EntityState;
        if (es == null) target.TapState = es = new EntityState();
        var sequence = target.CurrentEntitySequence;
        if (sequence != es.Sequence)
        {
            es.Sequence = sequence;
            Interlocked.Exchange(ref es.SubOrder, 0);
        }

        var context = call.CallContext;
        ulong spanId, parentSpanId;
        string? callId = context?.CallId;
        switch (call.Kind)
        {
            case MetaDispatchKind.Trigger:
            case MetaDispatchKind.Nested:
                // Runs inside the operation of the call that caused it: a child span of that call.
                spanId = NewSpanId();
                parentSpanId = es.RootSpanId;
                callId ??= es.RootCallId;
                break;
            case MetaDispatchKind.Init:
                spanId = NewSpanId();
                parentSpanId = context?.Trace.SpanId ?? 0;
                break;
            default:
                spanId = context?.Trace.IsValid == true ? context.Trace.SpanId : NewSpanId();
                parentSpanId = context?.ParentSpanId ?? 0;
                es.RootSpanId = spanId;
                es.RootCallId = callId;
                break;
        }

        var raw = new RawEvent
        {
            Kind = InspectorEventKinds.CallCompleted,
            Level = level,
            CallId = string.IsNullOrEmpty(callId) ? null : callId,
            SpanId = spanId,
            ParentSpanId = parentSpanId,
            StateType = target.StateTypeName,
            EntityId = target.EntityId,
            Sequence = sequence,
            SubOrder = Interlocked.Increment(ref es.SubOrder),
            StartedAtUtc = DateTime.UtcNow,
            StartTimestamp = Stopwatch.GetTimestamp(),
            MethodId = call.Kind == MetaDispatchKind.Init ? null : call.MethodId,
            CallKind = KindName(call.Kind),
            CallerId = call.CallerId,
            CallerEntity = callerEntity,
        };
        if (level >= InspectorLevel.Args && !call.Payload.IsEmpty)
            _runtime.CopyPayload(call.Payload.Span, out raw.Payload, out raw.PayloadSkipped);

        var frame = new Frame(
            MetaInspectorEvent.MakeEntityKey(target.StateTypeName, target.EntityId),
            target.StateTypeName,
            target.EntityId,
            sequence,
            level,
            call.CallerId,
            spanId,
            raw.CallId,
            es,
            CurrentFrame);
        s_frame.Value = frame;
        return new Scope(raw, target, frame);
    }

    private sealed class Scope(RawEvent raw, IMetaCallTapTarget target, Frame frame)
    {
        public readonly RawEvent Raw = raw;
        public readonly IMetaCallTapTarget Target = target;
        public readonly Frame Frame = frame;
    }

    private static void Leave(Scope s)
    {
        s.Frame.Ended = true;
        s_frame.Value = s.Frame.Previous;
    }

    public void EndCall(object scope, ReadOnlyMemory<byte> resultBytes, Exception? error)
    {
        var s = (Scope)scope;
        Leave(s);
        var raw = s.Raw;
        Finish(raw, error);
        // A refused root call gives its operation number back to the next call; Begin saw the
        // number before the refusal.
        if (error is MetaPermissionDeniedException or MetaNotClientCallableException
            && raw.CallKind is "rpc" or "cross_entity" && raw.Sequence > 0)
        {
            raw.Sequence--;
            s.Frame.State.Sequence = long.MinValue;
        }
        if (raw.Level >= InspectorLevel.ArgsResult && error == null && !resultBytes.IsEmpty)
            _runtime.CopyPayload(resultBytes.Span, out raw.ResultBytes, out raw.ResultSkipped);
        CaptureState(s, raw);
        _runtime.Enqueue(raw);
    }

    public void EndSignal(object scope, Exception? error)
    {
        var s = (Scope)scope;
        Leave(s);
        Finish(s.Raw, error);
        CaptureState(s, s.Raw);
        _runtime.Enqueue(s.Raw);
    }

    public void EndInit(object scope, int fromVersion, int toVersion, Exception? error)
    {
        var s = (Scope)scope;
        Leave(s);
        // The init check runs on every call; only a run that moved the schema (or failed) is news.
        if (error == null && fromVersion == toVersion) return;
        Finish(s.Raw, error);
        s.Raw.FromVersion = fromVersion;
        s.Raw.ToVersion = toVersion;
        CaptureState(s, s.Raw);
        _runtime.Enqueue(s.Raw);
    }

    // ── [ServerMetaService] recorder calls ─────────────────────────────────────

    object? IServerServiceCallTap.Begin(string serviceName, string methodName, out bool captureArgs)
    {
        captureArgs = false;
        if (!_runtime.Rules.IsActive) return null;
        var frame = CurrentFrame;
        if (frame == null) return null;

        try
        {
            var activeServer = CurrentServerScope;
            var parentSpanId = activeServer != null ? activeServer.Raw.SpanId : frame.SpanId;
            var callId = activeServer != null ? activeServer.Raw.CallId : frame.CallId;
            var spanId = NewSpanId();

            var prevCtx = MetaCallContext.Current;
            MetaCallContext childCtx;
            if (prevCtx != null && prevCtx.Trace.IsValid)
            {
                childCtx = prevCtx.With(
                    trace: prevCtx.Trace.WithSpan(spanId),
                    service: serviceName,
                    method: methodName,
                    parentSpanId: parentSpanId);
                callId ??= childCtx.CallId;
            }
            else
            {
                var trace = MetaTraceContext.CreateRandom().WithSpan(spanId);
                childCtx = new MetaCallContext(
                    trace,
                    op: "server_service",
                    playerId: frame.CallerId,
                    entityId: frame.EntityId,
                    stateType: frame.StateType,
                    service: serviceName,
                    method: methodName,
                    parentSpanId: parentSpanId);
                callId ??= childCtx.CallId;
            }

            var raw = new RawEvent
            {
                Kind = InspectorEventKinds.CallCompleted,
                Level = frame.Level,
                CallId = string.IsNullOrEmpty(callId) ? null : callId,
                SpanId = spanId,
                ParentSpanId = parentSpanId,
                StateType = frame.StateType,
                EntityId = frame.EntityId,
                Sequence = frame.Sequence,
                SubOrder = Interlocked.Increment(ref frame.State.SubOrder),
                StartedAtUtc = DateTime.UtcNow,
                StartTimestamp = Stopwatch.GetTimestamp(),
                Service = serviceName,
                Method = methodName,
                CallKind = "server_service",
                CallerId = frame.CallerId,
            };

            var scope = new ServerServiceScope(raw, childCtx, prevCtx, activeServer);
            s_serverScope.Value = scope;
            MetaCallContext.Current = childCtx;
            captureArgs = frame.Level >= InspectorLevel.Args;
            return scope;
        }
        catch
        {
            captureArgs = false;
            return null;
        }
    }

    void IServerServiceCallTap.SetArgs(object scope, KeyValuePair<string, object?>[] args)
    {
        if (scope is not ServerServiceScope s || s.Raw.Level < InspectorLevel.Args || args.Length == 0)
            return;
        try
        {
            var obj = new JsonObject();
            foreach (var kv in args)
            {
                obj[kv.Key] = _runtime.Json.IsRedacted(kv.Key)
                    ? JsonValue.Create("***")
                    : _runtime.Json.ToNode(kv.Value);
            }
            var size = EstimateJsonBytes(obj);
            if (size > _runtime.Options.MaxPayloadBytes)
            {
                s.Raw.ArgsJson = new JsonObject { ["_skipped_bytes"] = size };
                s.Raw.ArgsJsonBytes = 32;
            }
            else
            {
                s.Raw.ArgsJson = obj;
                s.Raw.ArgsJsonBytes = size;
            }
        }
        catch
        {
            // Never fail a game call because of diagnostic serialization.
        }
    }

    void IServerServiceCallTap.End(object scope, object? result, bool hasResult, Exception? error)
    {
        if (scope is not ServerServiceScope s) return;
        s.Ended = true;
        s_serverScope.Value = s.Previous;
        MetaCallContext.Current = s.PreviousContext;
        try
        {
            Finish(s.Raw, error);
            if (hasResult && error == null && s.Raw.Level >= InspectorLevel.ArgsResult)
            {
                var node = _runtime.Json.ToNode(result);
                if (node != null)
                {
                    var size = EstimateJsonBytes(node);
                    if (size > _runtime.Options.MaxPayloadBytes)
                    {
                        s.Raw.ResultJson = new JsonObject { ["_skipped_bytes"] = size };
                        s.Raw.ResultJsonBytes = 32;
                    }
                    else
                    {
                        s.Raw.ResultJson = node;
                        s.Raw.ResultJsonBytes = size;
                    }
                }
            }
            _runtime.Enqueue(s.Raw);
        }
        catch
        {
            // Never fail a game call because of diagnostic capture.
        }
    }

    private static int EstimateJsonBytes(JsonNode node)
        => System.Text.Encoding.UTF8.GetByteCount(node.ToJsonString());

    private static void Finish(RawEvent raw, Exception? error)
    {
        raw.DurationMs = Stopwatch.GetElapsedTime(raw.StartTimestamp).TotalMilliseconds;
        if (error == null)
        {
            raw.Result = "success";
            return;
        }
        raw.Result = "error";
        raw.ErrorKind = error.GetType().Name;
        raw.Error = error.Message;
    }

    // Packed on the grain turn, so the snapshot is exactly the state at the end of the dispatch.
    private void CaptureState(Scope s, RawEvent raw)
    {
        if (raw.Level < InspectorLevel.Full || raw.CallKind == "query") return;
        var bytes = s.Target.GetStateBytes();
        if (bytes.Length <= _runtime.Options.MaxStateSnapshotBytes) raw.StateBytes = bytes;
        else raw.StateSkipped = bytes.Length;
    }

    // ── failures ───────────────────────────────────────────────────────────────

    /// <summary>
    /// A failure that took an operation number (a call that ran and failed): after the operation's
    /// own dispatches and before its broadcast and reply — the outcome of the work it interrupted.
    /// </summary>
    internal const int FailureSubOrder = int.MaxValue - 2;

    public bool CapturesFailures => _runtime.Rules.FailureLevel != InspectorLevel.Off;

    public void OnFailure(in MetaTapFailure failure)
    {
        var level = _runtime.Rules.FailureLevel;
        if (level == InspectorLevel.Off) return;
        var fallbackKind = failure.Rejected ? "Refused" : "Error";
        var errorType = failure.Exception?.GetType().FullName ?? fallbackKind;
        if (!_runtime.FailureBudget.TryTake(failure.MethodId, errorType, out var suppressedBefore)) return;

        // A refusal, a query and a signal take no operation number: their sequence is the last
        // applied operation's, which they came after, so they go after its broadcast and reply too.
        bool ownsOperation = !failure.Rejected && failure.Kind is MetaDispatchKind.Rpc or MetaDispatchKind.CrossEntity;

        var target = failure.Target;
        var context = failure.CallContext;
        var chain = failure.CallChain;
        var raw = new RawEvent
        {
            Kind = InspectorEventKinds.CallFailed,
            Level = level,
            CallId = string.IsNullOrEmpty(context?.CallId) ? null : context!.CallId,
            SpanId = context?.Trace.IsValid == true ? context.Trace.SpanId : NewSpanId(),
            ParentSpanId = context?.ParentSpanId ?? 0,
            StateType = target.StateTypeName,
            EntityId = target.EntityId,
            Sequence = target.CurrentEntitySequence,
            SubOrder = ownsOperation ? FailureSubOrder : InspectorRuntime.ReplySubOrder,
            StartedAtUtc = DateTime.UtcNow,
            MethodId = failure.MethodId,
            CallKind = KindName(failure.Kind),
            CallerId = failure.CallerId,
            CallerEntity = chain is { Length: >= 2 } ? ChainEntityKey(chain[chain.Length - 2]) : null,
            Result = failure.Rejected ? "rejected" : "error",
            ErrorKind = failure.Exception?.GetType().Name ?? fallbackKind,
            Error = failure.Error,
            Exception = failure.Exception,
            FailedTriggerId = failure.FailedTriggerId,
            CallChain = chain,
            SuppressedBefore = suppressedBefore,
        };
        if (level >= InspectorLevel.Args && !failure.Payload.IsEmpty)
            _runtime.CopyPayload(failure.Payload.Span, out raw.Payload, out raw.PayloadSkipped);
        // Packed now: the state as the failure left it, which is also what the subscribers get.
        if (level >= InspectorLevel.Full)
        {
            var bytes = target.GetStateBytes();
            if (bytes.Length <= _runtime.Options.MaxStateSnapshotBytes) raw.StateBytes = bytes;
            else raw.StateSkipped = bytes.Length;
        }
        _runtime.Enqueue(raw);
    }

    /// <summary>Entity key of a call-chain entry (<c>StateTypeFullName|entityId</c>).</summary>
    internal static string ChainEntityKey(string chainKey)
    {
        var bar = chainKey.IndexOf('|');
        return bar < 0 ? chainKey : MetaInspectorEvent.MakeEntityKey(chainKey.Substring(0, bar), chainKey.Substring(bar + 1));
    }

    internal static string KindName(MetaDispatchKind kind) => kind switch
    {
        MetaDispatchKind.Rpc => "rpc",
        MetaDispatchKind.CrossEntity => "cross_entity",
        MetaDispatchKind.Trigger => "trigger",
        MetaDispatchKind.Nested => "nested",
        MetaDispatchKind.Query => "query",
        MetaDispatchKind.Signal => "signal",
        MetaDispatchKind.Init => "init",
        _ => kind.ToString().ToLowerInvariant(),
    };

    internal static string? EntityIdOf(string? entityKey)
    {
        if (entityKey == null) return null;
        var i = entityKey.IndexOf(':');
        return i < 0 ? entityKey : entityKey.Substring(i + 1);
    }

    private static ulong NewSpanId() => MetaTraceContext.CreateRandom().SpanId;
}
