# SharedMeta Architecture & Decision Record

> Single source of truth for architectural decisions, chosen technologies, and their rationale.
> Maintained alongside the codebase. Check this document when evaluating consistency of new changes.

**Current version:** 0.57.0  
**Last updated:** 2026-12-25 (version history: 0.57.0; sections on 0.42–0.57 changes not yet written up)

---

## 1. Mission & Constraints

SharedMeta is a framework for **shared game meta-logic** between Client and Server with **deterministic replay**. Game logic is written once in C# and executes on both sides.

**Core constraints that drive all decisions:**

| Constraint | Impact |
|---|---|
| Unity 6 as primary client | Must target `netstandard2.1`, no server-only APIs in shared code |
| Deterministic replay | No `System.Random`, no `DateTime.Now`, no floating-point math in shared logic |
| Optimistic execution | Client runs logic before server confirms — requires identical algorithms |
| Multiple transports | Transport layer must be swappable without touching business logic |
| Multiple serializers | Serialization must be swappable; states travel as `byte[]` |
| Horizontal scaling | Server must support distributed entities (Orleans grains) |

---

## 2. Layer Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│  Meta Layer          (SharedMeta.Core, *.Shared projects)       │
│  Business logic, [MetaService] interfaces, [MetaServiceImpl]    │
│  Code generation for dispatchers, API clients, patch wrappers   │
└────────────────────────────────────────────────────────────────-─┘
                              ↕
┌─────────────────────────────────────────────────────────────────┐
│  Middleware Layer     (SharedMeta.Client, SharedMeta.Server)     │
│  MetaContext, execution modes, replay, change tracking          │
└─────────────────────────────────────────────────────────────────┘
                              ↕
┌─────────────────────────────────────────────────────────────────┐
│  Serialization Layer  (SharedMeta.Serialization.*)              │
│  IMetaSerializer / IPayload / IPayloadReader / IPayloadWriter   │
│  MemoryPack, MessagePack implementations                       │
└─────────────────────────────────────────────────────────────────┘
                              ↕
┌─────────────────────────────────────────────────────────────────┐
│  Transport Layer      (SharedMeta.Transport.*)                  │
│  IConnection (client), IMetaHub (contract), IBroadcastSender    │
│  SignalR, HTTP long-polling, InProcess (testing)                │
└─────────────────────────────────────────────────────────────────┘
                              ↕
┌─────────────────────────────────────────────────────────────────┐
│  Server Backend Layer (SharedMeta.Server.Core, Orleans)          │
│  IMetaProvider, EntityGrain, SessionManagerGrain                │
│  Persistence, cross-entity calls, RPC ordering                  │
└─────────────────────────────────────────────────────────────────┘
```

**Why layers?** Each layer depends only on layers above it. Cross-layer communication is through interfaces. This makes it possible to swap transport (SignalR ↔ HTTP polling), serializer (MemoryPack ↔ MessagePack), or backend (Orleans ↔ something else) independently.

---

## 3. Technology Choices

### 3.1 Server Runtime: Microsoft Orleans 10.0

**Choice:** Orleans virtual actor (grain) model for entity management.

**Why:**
- Each game entity (player profile, game session, lobby) maps to a grain — natural fit for per-entity state isolation
- Single-threaded grain execution eliminates concurrency bugs in game logic
- Built-in persistence abstraction (IPersistentState) with pluggable storage providers
- Transparent location and lifecycle management — grains activate on demand, deactivate on idle
- Cross-entity calls via grain references (`IGrainFactory`) without manual service discovery
- Orleans handles distribution across silo cluster; game code doesn't know about deployment topology

**Key grains:**
- `EntityGrain<TState>` — generic wrapper around `IMetaProvider<TState>`, handles RPC, persistence, subscriptions
- `SessionManagerGrain` — per-player session, manages subscriptions and broadcast routing, optional RPC reordering
- `AuthGrain` / `AuthIndexGrain` — auth key → player ID mapping
- `LobbyGrain` — matchmaking queue per game mode

**Important:** transport serialization (`IMetaSerializer` — MemoryPack/MessagePack) and persistence (Orleans storage providers) are two independent serialization channels. Game state and DTOs need transport-serializer attributes for the wire and replay, **and** Orleans `[GenerateSerializer]` / `[Id(n)]` for persistence through any standard Orleans storage provider (Azure Tables, Redis, ADO.NET, or `FileGrainStorage` in its default Orleans mode). The Unity-side UPM package compiles via `Orleans.Stubs` (no-op `[GenerateSerializer]` / `[Id]` attributes), so the same `ISharedState` source builds on both sides.

### 3.2 Serialization: MemoryPack (primary) + MessagePack (alternative)

**Choice:** Dual serializer support via `IMetaSerializer` abstraction.

| | MemoryPack 1.21 | MessagePack 3.1 |
|---|---|---|
| Speed | Fastest (.NET), zero-copy | Fast, slightly slower |
| Unity support | Source-generated, netstandard2.1 | Source-generated, netstandard2.1 |
| Version tolerance | `GenerateType.VersionTolerant` + `[MemoryPackOrder(n)]` | Integer `[Key(n)]` (inherently tolerant) |
| SignalR protocol | JSON (default SignalR) | Native MessagePack protocol |
| Partial class requirement | Yes (source generator) | No |

**Why MemoryPack as default:**
- Highest serialization throughput in .NET benchmarks
- Source-generated: no runtime reflection, AOT-compatible
- `VersionTolerant` mode allows safe field addition/removal for persisted state

**Why keep MessagePack:**
- SignalR's native MessagePack protocol reduces wire overhead vs JSON
- Some teams already use MessagePack ecosystem
- Second serializer proves the abstraction layer works

**Payload format:** Length-prefixed multi-value sequences (`int32 length + bytes` per value). Both serializers use the same `IPayloadWriter` / `IPayloadReader` contract for recording non-deterministic values during replay.

**Wire-DTO shape (0.23.0+):** hot-path DTOs (`MetaOperation`, `RpcCall`, `SessionOp`, `EntityBroadcast`, etc.) carry payloads as `ReadOnlyMemory<byte>` rather than `byte[]`. MemoryPack wire-bytes are identical to the prior shape (`bin` family length-prefix + bytes); MessagePack adopts a custom formatter for ROM round-trip. JSON-based transports (HTTP polling on Unity via Newtonsoft) need a `RomByteJsonConverter` shim — System.Text.Json's built-in `ReadOnlyMemoryByteConverter` already serializes as base64 string, matching the wire. Persistence fields (`EntityGrainState.*Bytes`) stay `byte[]` (cold path).

**`IMetaSerializer.Pack<T>(T)` returns `ReadOnlyMemory<byte>`.** Stock codec wraps a fresh `byte[]`; the per-grain cached `IPayloadWriter` (§4.6) writes into a pool-rented buffer and returns a slice valid until the next `Reset`. Callers that need ownership do `.ToArray()` at the boundary (persistence, sites that outlive the current `Handle*Async` frame).

### 3.3 Transport: SignalR (primary) + HTTP Long-Polling (universal)

**Choice:** Two transport implementations behind `IConnection` interface.

| | SignalR (WebSocket) | HTTP Long-Polling |
|---|---|---|
| Latency | Low (persistent connection) | Higher (poll interval) |
| Ordering | FIFO guaranteed (single connection) | Not guaranteed on the wire (restored by the session) |
| Compatibility | Requires WebSocket support | Works everywhere (HTTP only) |
| Reconnection | Built-in with exponential backoff | Client-side with connectionId |
| Server | ASP.NET Core Hub | ASP.NET Core Minimal API endpoints |

**Why SignalR as primary:**
- WebSocket provides real-time bidirectional communication with minimal overhead
- ASP.NET Core SignalR handles connection management, reconnection, keepalive
- Hub pattern maps well to RPC + broadcast model

**Why HTTP polling:**
- Universal compatibility (environments without WebSocket support)
- Simpler infrastructure (no persistent connections, works behind restrictive firewalls/proxies)
- Demonstrates transport abstraction works in practice

**InProcess transport** (`SharedMeta.Debug`) exists for testing — no network, direct method calls.

**Two server→client channels.** `SessionResponse` (`IConnection.OnBatch`) is the sequenced stream: every response has a `SequenceNumber`, is kept in `PendingPackets` until acknowledged and is replayed on resume. `SessionNotice` (`IConnection.OnNotice`) carries messages about the session itself — request-ordering stalls, permission changes — with no sequence, no persistence and no replay; what still matters after a reconnect is reported again by `SessionConnect`. Keeping them apart means the sequenced envelope never carries optional side payloads, and no transport has to decide whether a response without operations is worth delivering. Every transport implements both: hub method `ReceiveNotice`, `PollResponse.Notices`, `ISessionObserver.OnNotice`, `IBroadcastSender.SendNotice`.

### 3.4 Code Generation: Roslyn Incremental Source Generator

**Choice:** Compile-time source generation over runtime reflection.

**Why:**
- No runtime delegate dictionaries or `Activator.CreateInstance` — direct method routing via `switch`
- AOT-compatible (critical for Unity IL2CPP and .NET NativeAOT)
- Compile-time validation: typos in service/method names are build errors, not runtime surprises
- Zero startup cost: no assembly scanning, no delegate registration
- Generated code is inspectable and debuggable

**What gets generated:**

| Source | Generated | Purpose |
|---|---|---|
| `[MetaService]` interface | `*Dispatcher.g.cs` | Server-side method routing, signals included. Per-case inline gates: `if (context.IsClientCall) throw …` for `GenerateClientApi=false` methods (0.20.1) |
| `[MetaService]` interface | `*ApiClient.g.cs` | Typed client API (async and sync, execution modes). Methods with `GenerateClientApi=false` are omitted; replay events stay so broadcasts from cross-entity invocations still apply (0.20.1) |
| `[MetaService]` interface (queries) | `*QueryApi.g.cs` | Query-only client (no subscription needed) |
| `[MetaService]` interface | `*ServiceExtensions.g.cs` | DI registration |
| `[MetaServiceImpl]` class | `*.Context.g.cs` | Consumer-specific context/state/config accessors, named-random properties, `Get{Iface}(entityId)` cross-entity accessors with self-detect for sibling-bypass (0.20.0) |
| `[MetaServiceImpl]` namespace × dep | `{Ns}_{Dep}_EntityCallerHelpers.g.cs` | Recorder/Replayer/LocalEntityCaller/SiblingCaller/EntityCaller for one cross-entity dependency, emitted once per `(namespace, dep)` pair (0.20.0) |
| `[MetaServiceImpl(DeepDesync=true)]` | `*_PatchTracked.g.cs` | Deep desync tracking copy |
| `ISharedState` class | `*Patch.g.cs` | Patch wrapper (records changes on the server) and patch applier (client) |
| `ISharedState` class | `*PatchSchema.g.cs` | Diagnostic field name mapping |
| `[Tracked]` fields | `ChangeTracking.g.cs` | Push-based reactive tracking |
| Assembly-level | `ServerMetaConfiguration.g.cs` | MetaProvider class (overrides `HandleQueryAsync`/`HandleSignalAsync` only when project has Query/Signal methods, 0.20.1), `[MetaInit]` migration walker, named-random descriptors |

**Method signatures:** every method has an FNV-1a 64-bit hash of its arguments and return type. The client's set is compared with the server's at connection time and each method gets a verdict: `Ok`, `ForceServerPatch` or `Rejected`. The connection itself is not refused.

### 3.5 Deterministic Random: xoshiro128**

**Choice:** Custom `MetaRandom` using xoshiro128** algorithm.

**Why xoshiro128\*\*:**
- Platform-independent: identical results on x86, ARM, Mono, CoreCLR
- Fast: 4 x uint32 state, minimal operations per sample
- Statistically strong: passes BigCrush, no observable bias
- Small state: serializable for persistence and wire transfer
- Integer sampling via multiply-shift (`(raw * max) >> 32`), no rejection loop: bias is at most `max / 2^32` — negligible for game-sized ranges. Kept deliberately: a rejection loop would change sequences and break `ScrollId == call count`, desyncing older clients and recorded replays

**Three random stream families:**
- `Context.Random` — optimistic random. Same seed on client and server, same algorithm → identical sequences. `ScrollId` tracks call count for desync detection
- `Context.ServerRandom` — server-only. Real random on server (recorded into replay payload), replayed from payload on client. Used for hidden state (loot drops, etc.)
- **Named random streams** (`[NamedRandom("Combat")]` etc., 0.11.0) — per-state independent deterministic streams so unrelated mechanics don't share scroll position. Generator emits a typed `{Name}Random` accessor on the impl's Context partial. Each stream has its own seed (default `entityId + ":" + Name`, override via `Seed = "literal"` to share across entities). Persisted as one packed positional `byte[]` (`EntityGrainState.NamedRandomsBytes`); per-index `long[] NamedRandomScrollDeltas` carried on `RpcResponse`/`EntityBroadcast` for desync detection and `Skip`-catchup on ServerPatch/ServerReplace. Reordering attributes reseeds the affected slots — positional storage, deliberate

**Fresh seed factory** (0.19.1): `EntityGrainOptions.FreshRandomSeedFactory` (and `LocalServer.FreshRandomSeedFactory`) injects non-deterministic entropy into fresh entity randoms — recreated entities reusing an id (profile reset → recycled `expedition-{playerId}-1`) produce different streams. Replay-safe: the seed is consumed locally; clients receive the post-seed `MetaRandom` state via the subscribe snapshot, never the seed string itself.

**Banned in shared code:** `System.Random` (platform-dependent implementation), `DateTime.Now`/`DateTime.UtcNow` (use `Context.ServerTimeTicks`).

### 3.6 Authentication: JWT + Platform Providers

**Choice:** HS256 JWT tokens with pluggable platform authentication.

**Components:**
- `AuthGrain` — maps auth key (device ID or `{platform}:{platformUserId}`) → PlayerId
- `JwtTokenService` — generates HS256 JWT with `sub` (PlayerId), `auth_type`, `jti` claims
- `IExternalAuthValidator` — pluggable interface for platform token verification

**Platform providers:**
- `SharedMeta.Auth.Google` — Google Play Games (server auth code → OAuth2 token exchange)
- `SharedMeta.Auth.Apple` — Sign in with Apple (JWT identity token → JWKS verification)
- `SharedMeta.Auth.Steam` — Steam (session ticket → Steam Web API validation)

**Why JWT:**
- Stateless verification on every request (no DB lookup per RPC)
- Standard ecosystem: ASP.NET Core `JwtBearer` middleware, SignalR query string support
- Claims carry player identity without additional lookups

**Account linking:** Players can link multiple auth keys (device + platform accounts) to one PlayerId. Safety: cannot unlink the last key.

### 3.7 Target Frameworks

| Project group | Targets | Rationale |
|---|---|---|
| Core/Client (shared) | `netstandard2.1; net8.0; net10.0; net11.0` | Unity requires netstandard2.1; modern .NET for server and .NET clients |
| Server projects | `net8.0; net10.0; net11.0` | LTS + latest .NET for Orleans and ASP.NET Core |
| Orleans.Stubs | `netstandard2.1` | Stub attributes so Unity compiles without real Orleans/MessagePack NuGet packages |
| Source Generator | `netstandard2.0` | Roslyn analyzer requirement |
| Unity projects | Unity 6000.0 (net4.7.1 legacy) | Unity's scripting runtime |

Every `net11.0` build compiles with `runtime-async=on` (`Directory.Build.props`): the JIT generates async state machines, fewer allocations per await.

### 3.8 Observability

**Current:** Serilog + OpenTelemetry stubs in `Directory.Packages.props`.

| Package | Version | Purpose |
|---|---|---|
| Serilog.AspNetCore | 10.0.0 | Structured logging on server |
| OpenTelemetry.Extensions.Hosting | 1.15.0 | Distributed tracing infrastructure |
| OpenTelemetry.Exporter.Console | 1.15.0 | Local development exporter |

---

## 4. Execution Model

### 4.1 Execution Modes

| Mode | Client behavior | Server behavior | Use case |
|---|---|---|---|
| **Optimistic** | Execute immediately, replay server result | Execute authoritatively, record non-deterministic values | UI-responsive actions (move, buy, play card) |
| **Server** | Wait for server response, then replay | Execute, record ServerRandom values | Hidden state (loot, matchmaking) |
| **LocalQuery** (0.29.0) | Read-only over local `State`, no RPC; never mutates | — (body never runs on server) | Derived reads for UI over a subscribed entity |
| **CrossOptimistic** | Execute on cached cross-entity state | Execute with real cross-entity calls | Split profile: several entities owned by the same player (not shared entities — other writers break its invariants) |
| **ServerPatch** | Apply state diff patch | Execute, generate PatchNode diff | Hotfixes, bypassing client logic bugs |
| **ServerReplace** | Replace full state from bytes | Execute, serialize full state | Map generation, full state reset |
| **Query** (0.12.0) | Receive response, no state sync | Read-only, no persistence/broadcast | Get player info, check entity state |
| **Signal** (0.12.0) | Fire-and-forget, no response | Execute void method, no replay/broadcast/persistence | Telemetry pings, low-priority hints |
| **Notification** (0.22.0) | — (entity → entity) | Source sends one-way and continues; target executes normally and broadcasts to its own subscribers | Fire-and-forget cross-entity events |

Pre-0.29.0 `Local` (client-only writes) was removed: the server never confirmed it, so clients diverged permanently.

### 4.2 Deterministic Replay Flow

```
Client                              Server
  │                                   │
  ├─ Execute optimistically ──────┐   │
  │  (local state mutated)        │   │
  │                               │   │
  ├─ Serialize args ──────────────┼──→├─ Deserialize, execute authoritatively
  │                               │   ├─ Record non-deterministic values
  │                               │   ├─ Return result + ReplayPayload   
  │←──────────────────────────────┼───┤
  ├─ Replay with server payload   │   │
  ├─ Compare result (desync check)│   │
  └───────────────────────────────┘   │
```

**Non-deterministic values recorded for replay:**
- `Context.ServerRandom` calls (values)
- Cross-entity state reads (serialized state snapshots)
- Cross-entity call results (response bytes)
- `Context.ServerTimeTicks` (UTC ticks at call time)

### 4.3 RPC Ordering

**Problem:** HTTP polling and threadpool scheduling can deliver RPCs to grains out of submission order. Out-of-order execution causes phantom desyncs even when client logic is correct.

**Solution:** `SessionManagerGrain` always enforces monotonic `RequestId` ordering via `RpcOrderingBuffer<T>` — an allocation-free ring buffer that parks out-of-order calls and drains them when predecessors arrive. Every id takes its turn (refused and failed calls become error ops), and the same baseline keeps a resend from running twice.

**Session health:** a grain timer runs while a gap is open: `Stalled` / `TimeoutPending` / `Recovered` notices, and the session ends after `MaxStallDuration`. Client-side auto-retry (`ConnectionHealthOptions.RetryIntervalMs`) is the primary recovery mechanism for lost packets.

### 4.4 Client-Side Connection Health

**Problem:** Server-side stall detection (`StallNotification` / `ISessionHealthListener`) only catches out-of-order RPCs on the server. When the server is unreachable (network down, high latency), the client has no feedback mechanism.

**Solution:** `IConnectionHealthListener` monitors pending request age in `ClientDispatcher.ProcessPendingBroadcasts()` (runs every frame). Two configurable thresholds:

| Threshold | Default | Status | UI response |
|---|---|---|---|
| `SoftTimeoutMs` | 1000 ms | `Slow` | Lightweight spinner/indicator |
| `HardTimeoutMs` | 5000 ms | `Unresponsive` | "Connection issue" dialog |
| — | — | `Healthy` | Hide all overlays |

**Design decisions:**
- Separate interface from `ISessionHealthListener` — different trigger source (client-side timeout vs server-side stall), different data shape (elapsed ms + pending count vs stall info)
- Transition-only callbacks — listener is notified once per status change, not every frame
- Runs first in `ProcessPendingBroadcasts()` — before delivery, which may be held for a call's local replay, so health monitoring and auto-retry work even then
- Wired via `MetaClientOptions.ConnectionHealth` + `MetaClientOptions.ConnectionHealthOptions`

**Auto-retry:** When pending requests exceed `SoftTimeoutMs`, the client automatically resends all pending requests every `RetryIntervalMs` (default 2s). This is the primary packet loss recovery mechanism — fully client-side, independent of server stall notifications or transport type.

### 4.5 Debug Network Simulation

`DebugConnectionWrapper` wraps any `IConnection` to simulate network problems at the transport level:

| Setting | Effect |
|---|---|
| `MinLatencyMs` / `MaxLatencyMs` | Added delay before forwarding RPC to real connection |
| `PacketLossPercent` (0-100) | Behavior depends on `LossMode` (see below) |
| `LossMode` | `ConnectionDrop` (full disconnect, SignalR) or `RequestHang` (the request is never answered, HTTP polling) |
| `SimulateDisconnect()` | Closes the real connection and fires `OnDisconnected`; the client has to connect again |
| `SimulateTemporaryDisconnectAsync(ms)` | Real disconnect→reconnect cycle with configurable outage duration |
| `Enabled` | Master switch; when false, all calls pass through unmodified |

**Location:** `Runtime/Core/Transport/DebugConnectionWrapper.cs` (UPM package, available to all clients).

**Two packet loss modes:**
- `ConnectionDrop` — full disconnect, realistic for SignalR/WebSocket/TCP (all-or-nothing transport)
- `RequestHang` — the request is never answered, realistic for HTTP polling where each request is independent. The client notices the silence and sends it again

Settings are mutable at runtime, enabling live adjustment from debug UI (see Expedition Unity example).

### 4.6 Hot-Path Allocation Strategy (0.23.0+, simplified in 0.24.0)

Server-side RPC dispatch has two structural sources of per-call allocation: outgoing wire payloads (broadcast variants × N receivers) and intermediate serializations (dispatcher result, patch tree, state pack, triggers). Both are addressed without changing the user-visible call shape.

**Wire-DTO shape: `ReadOnlyMemory<byte>` (0.23.0 wire-breaking).** Every hot-path DTO byte field (`MetaOperation.{Payload,ResultBytes,ReplayPayload,PatchBytes,StateBytes}`, `EntityBroadcast.OpBytes`, `EntityCallResult.OpBytes`, `SessionOp.OpBytes`, `CrossEntityCallReturn.ResultBytes`, …) carries `ReadOnlyMemory<byte>` instead of `byte[]?` / `ImmutableArray<byte>`. ROM rides the wire without an extra copy at every Orleans hop; `Orleans.Concurrency.Immutable<T>` is applied at grain method boundaries that own the buffer (skip-copy on the in-silo hop).

**Cached `IPayloadWriter` per grain.** `ServerMetaContext` holds two reusable writers — one for the replay payload (the `MetaOperation` written during `Handle*Async`) and one for cross-entity args — and resets each between operations:

```csharp
public void BeginOperation()  => _writer.Reset();
public ReadOnlyMemory<byte> EndOperation() => _writer.Complete();
public IPayloadWriter AcquireWriter() { _crossEntityArgsWriter.Reset(); return _crossEntityArgsWriter; }
```

`IPayloadWriter.Complete()` returns `ReadOnlyMemory<byte>` over an `ArrayPool<byte>`-rented buffer; ROM is valid until the next `Reset` (pooled mode, used in-grain) or `Dispose` (transient mode, used by ad-hoc test code). `IMetaSerializer.Unpack<T>(ReadOnlySpan<byte>)` is the sync codec entry — saves one Span-accessor hop vs the ROM overload, ref-struct-clean.

**Primitive-return cache.** `DispatchResult.True/False/Int[0..31]/Void` are pre-populated at silo startup by `DispatchResultCacheInitializer` (auto-registered hosted service via `ConfigureMeta`). Generated dispatchers return these cached structs for primitive method returns, skipping `serializer.Pack(value)` + scratch write entirely. Codec-aware — the cache populates using whatever `IMetaSerializer` the host registered (MemoryPack / MessagePack bytes differ).

**`SessionManagerGrain`.** The per-entity bookkeeping (known sequence, held broadcasts and answers) lives in `SessionEntities`, the packets kept for a resend in `SentPackets`, the request order in `RpcOrderingBuffer<T>`. Small records are structs, operations are written straight into the outgoing list, and acknowledged packets are removed as one prefix.

**What this replaces.** 0.23.1 introduced `PooledPayloadRegistry` — a silo-scoped ref-counted byte-buffer pool with a 5-bit silo / 27-bit slot encoding (`PooledPayload.Ref`), a cluster-singleton coordinator grain handing out unique `SiloId`s on bootstrap, and ownership tokens threaded through `HandleCallResult`. It shipped opt-in (`PooledPayloadOptions.UsePoolPath` default false, `SHAREDMETA_ENABLE_POOL` env var) and was never engaged in measured stress runs — the cached-writer pattern above already amortises the `byte[]` allocation across calls without lifetime discipline at the consumer level. 0.24.0 removed the registry, the coordinator grain, the startup task, and the ownership tokens (~1500 LOC across 9 files). The ROM-shape wire DTOs survived; that was the load-bearing piece.

### 4.7 Wire Method Addressing — `ushort MethodId` (0.23.0 wire)

Pre-0.23 wire packets identified target method by `(ServiceName : string, MethodName : string, MethodVersion : int)` triple. Per-RPC string allocation, per-call hash table lookup, dispatcher's nested `switch (svc) { switch (method) { switch (version) } }`. 0.23.0 ripped the triple off the wire — `ushort MethodId` is the only method-addressing field on `RpcCall`, `RpcCallRequest`, `MetaOperation`, `NetworkBroadcast`, `SessionOp`, `QueryCallRequest`, `SignalCallRequest`.

**`GameMethodIds` const table.** The generator emits `public const ushort I{Service}_{Alias}_v{Version}` for every `[MetaMethod]` declaration in the shared assembly, ordered by FNV-1a hash of `(InterfaceFullName, Alias, Version)`. The same ordering on both sides means server's `MethodId` for `(I, A, V)` == client's `MethodId` — **as long as both sides build from the same shared assembly**. Client/server pairs from different protocol surfaces negotiate translation via the signature handshake (next paragraph).

**Cross-build translation.** `MetaServerSignature` and `MetaClientSignature` both carry `GlobalIndex` per method entry. During `SessionConnect` phase-2 (`RegisterClientSignature`), `MetaConnectionHandler` builds two maps: `clientToServer[clientId] = serverId` (rejected methods get `ushort.MaxValue` sentinel) and `serverToClient[serverId] = clientId` (shipped to the client as `ClientSignatureAnnotated.ServerToClient[]` since 0.24.0; was `ClientCapabilities.ServerToClientMethodIds` in 0.22.x/0.23.x). RPC dispatch translates on receive; broadcasts translate on send.

> **`GenerateClientApi = false` invariant** — methods marked server-only must STILL appear in `serverToClient` (so a `Notification`-mode broadcast can deliver to the client's local replay handler) even though they are absent from `clientToServer` (so a forged client RPC is rejected). Stripping the method from both directions — a regression discovered during the 0.23 wire-cleanup — silently dropped `OfferMembership` broadcasts on the client, producing `server=AlreadyIn / local=Ok` desyncs on the next Server-mode RPC. Fix: `ClientSignatureRegistry` populates `serverToClient[serverMethod.GlobalIndex] = clientIdx` unconditionally when the client knows the (Service, Alias, Version) tuple, regardless of `GenerateClientApi`.

**Hot-path benefits:**
- Wire bytes per RPC: ~30 bytes saved (no string allocation, just `ushort`).
- Dispatch: flat `switch (methodId)` jump table per `(Service, Alias, Version)` — JIT lowers to a computed branch on the `ushort`. No string interning, no nested switches.
- Force-patch refcounts (per-entity): `int[]` indexed by `MethodId` (sized to `MetaServerSignature.Methods.Count`) — single bounds check + array read. Replaces `Dictionary<(string,string,int),int>` (~200 B vs ~6 KB per entity at 100 methods).
- Provider hot path is name-free: `MetaProviderBase.HandleCallAsync` / `HandleQueryAsync` / `HandleSignalAsync` never call `ResolveMethodNames(call.MethodId)`. Migration policy (`ShouldSkipMigration` / `GetMethodMinStateVersion`), runtime mode lookup (`IExecutionModeProvider.GetMode`), signal dispatch (`DispatchSignal`), and error logging (`LogProviderCallError`) are all keyed by `ushort methodId`. Triggers stored as `DispatchResult.TriggersToExecute : List<ushort>` populated by the generator with `GameMethodIds.X` constants directly — no runtime alias-to-id lookup.

**Wire-breaking, not additive.** A 0.22.x client cannot dispatch against a 0.23.x server (it sends the legacy string triple which the server no longer reads; if it sends `MethodId=0` that only happens to address whatever method got globalIndex 0 in the server's canonical sort). Both sides must build 0.23+. The compat-negotiation handshake catches version skew explicitly via `ClientSignature.SignatureHash`; the `MetaConnectionHandler` rejects RPCs from clients that never registered with `"Cannot dispatch: client signature not negotiated. Call RegisterClientSignatureAsync first."`.

**Host wiring.** The generated `ConfigureMeta()` registers the server signature, the signature registry and `IMetaConnectionHandlerFactory`. `UseOrleans` shares the web host's service collection, so the hubs get the same instances. Do not build `MetaConnectionHandlerFactory` by hand: its optional arguments default to "feature off", and without the signature registry it refuses every RPC and subscribe.

---

## 5. State Patching System

### 5.1 PatchNode Tree

`PatchNode` is a hierarchical diff structure representing state changes. Each node can be:
- **Terminal** — carries serialized `Value` (full field replacement)
- **Branch** — has `Children` (partial nested changes)
- **Collection** — has `StructuralOps` (Add/Insert/RemoveAt/Set/Clear/FullReplace)

**Wire format (v0.9.0+):**
- `Kind`: `Field` | `ElementByIndex`
- `FieldId`: `long` (serialization key for fields, list index for elements)
- `Value`: `byte[]?` (terminal serialized value)
- `Children`: `List<PatchNode>?` (nested changes)
- `StructuralOps`: `List<PatchListOp>?` (collection mutations)

### 5.2 Element-Sub-Wrappable Lists (v0.9.0)

For `List<T>` where `T` has serialization-keyed properties, the generator produces per-element `PatchWrapper` instances. Mutations like `state.Heroes[5].Exp += 100` produce `Heroes/[5]/Exp` patches instead of full list snapshots.

**Index shifting:** When `Insert`/`RemoveAt` reshapes a list with pending element mutations, `PatchNode.ShiftElementChildren` adjusts affected indices automatically.

### 5.3 Deep Desync Detection (v0.7.0)

**Experimental** — the `_PatchTracked` copy is a rewrite of the service class against a wrapper-typed
`State`, and not every service body takes it cleanly. Opt in per service so one that doesn't can be
left out.

Optional field-level mutation tracking:
1. Generator produces `_PatchTracked` service copy where `State` routes through `PatchWrapper`
2. Server computes FNV-1a CRC of PatchNode tree after each call
3. Client compares local CRC
4. On mismatch: `PatchTextRenderer.DiffToJson` produces side-by-side JSON diagnostics

Needs both halves: `[MetaServiceImpl(DeepDesync = true)]` decides which services *can* report (it
emits the comparison into the generated client), `EntityGrainOptions.DeepDesyncMode` decides who the
analysis is switched *on* for — `Off` / `PerPlayer` / `Forced`. Neither one alone produces a report.

---

## 6. Client-Side Reactive Tracking

### 6.1 Push-Based Change Tracking

Fields marked with `[Tracked]` get generated property setters that record mutations:

```csharp
[Tracked] private int _gold;
// Generated: public int Gold { get => _gold; set { record change; _gold = value; } }
```

**Design:**
- `ChangeTracker` lives in `AsyncLocal` — one per async execution context
- `null` on server (zero overhead)
- Pooled instances via `_trackerPool`
- `ChangeNode` tree with parent references, old/new values
- `ChangeValue` discriminated union avoids boxing for primitives
- `FlushAndNotify()` walks tree and dispatches to subscribers

**Why not INotifyPropertyChanged?** Boxing overhead, no tree structure, no batching. The custom system is zero-alloc on server, batched on client, and carries full mutation path.

---

## 7. Static Configuration System

`[MetaConfig]` classes define read-only balance/design data:
- `IMetaConfigProvider<TConfig>` on server — versioned config storage. `GetConfigAsync(version)` (default method, 0.20.0) for historical / async branch resolution
- `IConfigVersionResolver` — A/B testing, gradual rollouts
- Config version pinned per entity on first activation
- Sent to client on subscribe, materialized by `IClientMetaConfigProvider<TConfig>` registered on the resolver (built-ins: `StaticConfigProvider`, `DownloadingConfigProvider`, `CompositeConfigProvider`; optional `IClientMetaConfigCache<TConfig>` for disk caching)
- Bound per service with `[ServiceConfig(typeof(T), "Name")]`; read through the generated `Name` accessor during all execution modes including `[MetaInit]`

### 7.1 Per-Client Config Branches via `[MetaConfigVersion]` (0.19.0)

Configs declare ranges that map *client app version → config branch*:

```csharp
[MetaConfig]
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]
public partial class ExpeditionConfig { ... }
```

Each connecting client's app version (sent via `IConnection.ClientVersion` /
`MetaTransportOptions.ClientVersion`) resolves to a `MetaConfigVersion` through the rules. The server's `IMetaConfigProvider<T>.GetConfigAsync(version)` returns the matching branch. Same entity grain serves multiple clients each with their own pinned branch — `MetaContext.Configs` swaps per call so `[MetaInit]` and method bodies see the right branch of every config.

### 7.2 State Schema Migration via `[MetaStateVersion]` (0.19.0)

State classes declare migration breakpoints:

```csharp
[MetaStateVersion(1, "1.0", typeof(GameConfig))]
[MetaStateVersion(2, "2.0", typeof(GameConfig))]
public partial class ProfileState { ... }
```

Generator emits a `RunInitAsync` walker: a fresh entity gets one `[MetaInit]` call targeting the capped schema; a persisted one gets one call per remaining step in ascending order. Configs are bound once by `MetaProviderBase.InitializeStateAsync` for the client driving init — steps never fetch threshold versions. What limits it:

- **Version cap:** the client version the entity runs under (`EntityGrain.ClientVersion.cs`: the owner's, the lowest one subscribed to a shared entity, or the server's current one) limits how far migration runs. The caller's own version does not.
- **Per method:** `[MinStateVersion(N)]` on a `[MetaMethod]` refuses the call below schema N. `[NoMigrate]` skips migration entirely and pins each gated config to its schema-floor branch (used for methods that work on any schema).

Migration is lazy: `MetaProviderBase.HandleCallAsync` runs `CheckAndRunLazyMigrationAsync` before dispatch when the persisted schema is below the call's effective cap.

**`[MetaInit]` two-arg form** (0.19.0): `Init(int currentVersion, int targetVersion)` lets a single init method branch on which step is firing. Legacy one-arg form still supported.

**Grain reactivation** (0.20.0 fix): `MetaProviderBase.SeedSchemaVersion(int)` is called by `EntityGrain.OnActivateAsync` from persisted `state.Version` so already-initialized entities skip re-init on reactivation.

---

## 8. Cross-Entity Communication

Three patterns for entity-to-entity interaction:

1. **Cross-entity calls** — declare the target as a dependency in `[MetaServiceImpl(..., typeof(ITargetService))]`; the generator injects a typed `GetITargetService(entityId)` accessor into the service partial that returns the correct proxy for each mode (Server grain call, CrossOptimistic `LocalEntityCaller`, client replayer). Call results are recorded into the replay payload. Server resolves to grain reference via `IEntityGrainResolver`. **Required:** every dep in `[MetaServiceImpl(..., typeof(IDep))]` must carry `[MetaService(StateType=typeof(...))]` on the dep interface — generator emits `#error` if missing (0.20.0)
2. **Cross-entity reads** — `Context.GetState<TState>(entityId)` returns read-only snapshot. Recorded for replay consistency. A cross-entity call to a `Mode = Query` method (0.45.0) goes through `IServerRecordContext.QueryEntityAsync` → `IEntityGrainBase.HandleQueryFromEntityAsync`: the target dispatches without sequence advance, broadcast or persistence, only query method ids are admitted, and the result is recorded like any cross-entity result (listed in `CrossEntityCalls` with sequence 0)
3. **Sibling-bypass** (0.20.0) — when the target service is hosted on the same `TState` (multi-`[MetaServiceImpl]` per state), the same `GetIDep(entityId)` accessor short-circuits self-targeted calls (`entityId == Context.EntityId`) into a typed in-process invocation through `MetaContext.SiblingServiceResolver`. No serialization, no grain RPC, no nested-call indirection. Fixes the gift-to-self deadlock where `EntityGrain` (non-reentrant) would await its own self-call. An explicit `Get{Iface}SiblingAsync()` accessor is also generated — async because it resolves the callee's typed `Config` through its own `IMetaConfigProvider<TConfig>` (multi-config siblings each see their own typed config). What's preserved across the sibling boundary: state, randoms, `PatchWrapper`, `ChangeTracker`, by-reference args. What isn't: `[Transformer]` Box/Unbox (serialization-boundary concern), implicit rollback on exception

**CrossOptimistic mode:** Client executes on locally cached cross-entity state, server executes with real grain calls. Broadcast suppression prevents duplicate notifications to the caller. With `Idempotent = true` every called entity keeps its answers to the player's latest such call with its state, so the whole call can be repeated after a lost answer and still changes each entity once (0.56.0).

### 8.1 Client-Reachability Boundary — `[MetaMethod(GenerateClientApi = false)]` (0.20.1)

Methods declared with `GenerateClientApi = false` are reserved for sibling/cross-entity invocation only. Two complementary enforcement points:

- **Client-side codegen suppression:** `SimplifiedApiClientGenerator` omits the public callable from `*ApiClient.g.cs`. User code on the client cannot accidentally call the method. Broadcast handlers stay so subscribed clients still receive state changes when other entities invoke the method cross-entity, and a method opting into `[MetaMethod(ReplayEvents = ...)]` still gets its `On{Method}_Replaying` / `On{Method}_Replayed` events — the callable is suppressed, the broadcast is not
- **Server-side dispatcher gate:** the generated service `Dispatcher` emits `if (context.IsClientCall) throw new MetaNotClientCallableException(…)` inside the affected method's case. A modified client crafting a raw `RpcCallRequest` directly via the transport is rejected before any user code runs

`MetaContext.IsClientCall` (default `true`) is set by `MetaProviderBase`:
- `HandleCallAsync(call, isClientOriginated)` propagates the parameter — `EntityGrain.HandleCallAsync` passes `true` (client RPC), `EntityGrain.HandleCallFromEntityAsync` passes `false` (cross-entity)
- `HandleQueryAsync` / `HandleSignalAsync` set it to `true` — those entry points only carry client traffic; `HandleQueryFromEntityAsync` (cross-entity Query) sets it to `false`
- Sibling-bypass dispatches the typed in-process `{Iface}SiblingCaller` and never enters a dispatcher switch, so `IsClientCall` is irrelevant to that path

`HandleCallFromEntityAsync` carries an explicit invariant: it is reachable only via Orleans cluster networking, never from the client transport surface. The trust boundary is the public method on the *calling* entity, which authorized the originating client through its own `EntityAccessPolicy`.

---

## 9. Packaging & Distribution

### 9.1 Unity (UPM Package)

`com.coregame.sharedmeta/` is a Unity Package Manager package:
- `Runtime/Core/` — shared interfaces and types (netstandard2.1)
- `Runtime/Client/` — MetaClient, ClientDispatcher
- `Runtime/Serialization/` — MemoryPack and MessagePack serializers
- `Runtime/Transport/` — SignalR and HTTP polling client connections
- `Runtime/Auth/` — UnityMetaAuthProvider, PlayerPrefsTokenStorage
- `Runtime/Analyzers/` — pre-built `SharedMeta.Generator.dll` (Roslyn analyzer)
- `Runtime/Orleans.Stubs/` — stub attributes (`[GenerateSerializer]`, `[Id]`, `[MessagePackObject]`, `[Key]`) so Unity compiles without server NuGet packages

### 9.2 .NET (NuGet Packages)

22 NuGet packages in `src/`, organized by layer:
- `SharedMeta.Core`, `SharedMeta.Client` — shared + client
- `SharedMeta.Server.Core`, `SharedMeta.Server` — server
- `SharedMeta.Orleans` — Orleans-specific grains (Lobby, etc.)
- `SharedMeta.Transport.SignalR[.Client|.MessagePack]` — SignalR
- `SharedMeta.Transport.HttpPolling[.Client]` — HTTP polling
- `SharedMeta.Serialization.MemoryPack`, `.MessagePack` — serializers
- `SharedMeta.Auth[.Google|.Apple|.Steam]` — authentication
- `SharedMeta.Generator` — source generator (analyzer)
- `SharedMeta.Debug` — InProcess transport for testing
- `SharedMeta.Inspector[.Mcp|.Nats|.Service]` — call capture, MCP endpoint + web viewer, NATS broker, standalone `sharedmeta-inspector` tool (preview)

**Client-only NuGet packages** (`*.Client`) have no server dependencies — no Orleans, no ASP.NET `FrameworkReference`. Safe for Godot/.NET desktop clients.

### 9.3 Centralized Version Management

`Directory.Packages.props` at repo root manages all NuGet package versions. `Directory.Build.props` sets shared project properties. This prevents version drift between the projects.

### 9.4 Local Backend Plugin (`com.coregame.sharedmeta.backend.local`)

Separate UPM package + NuGet pair (`Plugins/SharedMeta.Backend.Local/`) that re-implements the server entity pipeline without Orleans for demo / single-player builds:

- `LocalServer` — manages `LocalEntity<TState>` instances in-process, mirrors `SessionManagerGrain` broadcast queueing for cross-entity calls
- `LocalEntity<TState>` — simplified `MetaProviderBase`-equivalent. Supports `[MetaInit]` walker with `[MetaStateVersion]` migration, `[NamedRandom]` streams, ServerPatch/ServerReplace, sibling-bypass (0.6.0 of the plugin / SharedMeta 0.20.0), `MetaContext.IsClientCall` gating for `GenerateClientApi=false` (SharedMeta 0.20.1)
- `LocalConnection` — `IConnection` shim that routes RPC/Subscribe through `LocalServer` instead of network transport
- `ILocalBackend` — pluggable persistence (`InMemoryLocalBackend`, `FileLocalBackend`); same shape as Orleans `IPersistentState` for the local pipeline
- Plugin source generator (`SharedMeta.Backend.Local.Generator`) — discovers `[MetaServiceImpl]` classes in scope and emits `LocalServerExtensions.RegisterAllEntityTypes()` wiring dispatchers, init handlers, and the per-state sibling factory. Reuses the upstream `[MetaService]` / `[MetaServiceImpl]` attributes — no separate model

The same business code runs on Orleans server and local backend without modification. Validates the `IMetaProvider`/`MetaContext` abstractions are implementation-agnostic.

---

## 10. Testing Infrastructure

| Project | Purpose |
|---|---|
| `SharedMeta.Test.Meta1` | Test service/state definitions for generator |
| `SharedMeta.Test.Server` | Server host with generated configuration |
| `SharedMeta.IntegrationTests` | Full client→server integration via InProcess transport |
| `SharedMeta.PatchFuzzTests` | Patch roundtrip suite (no Orleans, no network) |
| `SharedMeta.Generator.Tests` | Generator output and diagnostics |
| `SharedMeta.GenericSerializerTests` | Generic services and states over both serializers |

**InProcess transport** (`SharedMeta.Debug`): `InProcessServer` + `InProcessConnection` enable full integration testing without network. Orleans `TestCluster` provides real grain lifecycle.

---

## 11. Design Principles & Rules

### Do

- Write game logic once, in shared projects
- Use `[MetaService]` interfaces + `[MetaServiceImpl]` classes for all game logic
- Use `Context.Random` / `Context.ServerRandom` for randomness
- Use `Context.ServerTimeTicks` for time
- Use `GenerateType.VersionTolerant` on all persisted state classes
- Mark all state/DTO classes as `partial`
- Add `[MemoryPackOrder(n)]` and/or `[Key(n)]` on every serialized property
- Add `[IgnoreMember]` on computed properties (MessagePack requirement)
- Prefer generated switch dispatchers over delegate dictionaries
- Keep layers separated — transport shouldn't know about Orleans, serialization shouldn't know about transport

### Don't

- Use `System.Random` in shared logic (platform-dependent)
- Use `DateTime.Now` / `DateTime.UtcNow` in shared logic (non-deterministic)
- Use `float` / `double` arithmetic in shared logic (non-deterministic across platforms: x86 SSE vs ARM NEON, RyuJIT vs Mono). Use `int`, `long`, `decimal`, or `Fp` fixed-point type
- Add `Polyfills.cs` to individual .csproj files (already included via shared project)
- Skip Orleans `[GenerateSerializer]` / `[Id(n)]` on `ISharedState` / DTOs if the server uses any production Orleans storage provider — only `FileGrainStorage` in `UseOrleansSerializer = false` mode tolerates their absence
- Use runtime reflection or `Activator.CreateInstance` for service dispatch

---

## 12. Version History of Architectural Changes

| Version | Architectural change |
|---|---|
| 0.57.0 | **An entity decides which client version it runs under.** The version used to come from whoever called or subscribed first, so a gift or a visit from a newer build migrated the entity of a player who had not updated. Now an entity with an owner follows the version the owner connected with last (`IPlayerVersionGrain`, or the owner's own client when it is the one asking); a `Shared` one takes the lowest allowed version among its subscribers and moves up as soon as nobody holds it; a `Global` one follows the server. A retired version gives way to the server's current one. While somebody is subscribed the version stands still, together with the config pins; a move drops the subscriptions, and the clients subscribe again through the full checks. **Client channels are enforced by the server's declaration:** a Query, Signal or RPC packet reaches only methods declared for that channel, checked in the connection handler and again in the entity. **State events after the send:** the events of an optimistic call are raised once its request is on the way, so a call made in a handler cannot overtake it. **Writes are owed until they succeed:** `EntityWriteSchedule` keeps what an entity still has to store; other grains take a failed change back. **Breaking** (`[MinStateVersion]` refuses instead of running on an old schema) |
| 0.56.0 | **Offline play.** The client's pending queue becomes durable: unsent calls outlive the session, and idempotent ones are journaled on disk (`IOfflineStorage`, CRC-framed WAL plus one checkpoint per entity), so a cold start rebuilds the state from checkpoint + journal without a server. Exactly-once rests on the entity's own record, not on the session: marks for a player's 8 latest client instances, non-expiring on Private entities. **CrossOptimistic is exactly-once per entity:** each called entity stores its answers to the player's latest such call with its state, so a repeat continues where the first run stopped; these calls are always written. No distributed transaction: if the repeats run out, entities already changed stay changed. The client rebuilds linked entities together, re-running only the parts a snapshot lacks (`AppliedCrossCalls`). **Historical time:** one server setting (`OfflineReplayWindow`) allows offline play; every idempotent call then runs at the time it was made, limited by the window and by the player's previous call to the entity. The client gets the setting with each session and drops unsent offline progress when it is off. **A lost session starts the game over:** the server ends a session as soon as it lost something the client cannot get back, and the client's default is `Restart`, because a new state does not say what was missed on the way to it. A failed state write is not a loss: only the entities are reloaded. **Breaking** (default recovery action) |
| 0.55.2 | **`[ServerMetaService]` call tap & trace propagation.** Added `IServerServiceCallTap` (`SharedMeta.Core.Diagnostics`) and default property `IServerRecordContext.ServerServiceTap` (null when idle, zero-alloc fast path). Generated `{Service}Recorder` wrappers keep awaitable entry points non-`async` (preserving faulted-Task semantics for synchronous exceptions, supporting `in`/`ref`/`out`/`ref struct` and generic methods with constraints, and keeping traced locals out of fast-path async state machines). Generated `{Service}ServerApi` now forwards `MetaCallContext.Current?.Trace.ToTraceParent()`, so entity calls made from inside a `[ServerMetaService]` nest under the bridge's `server_service` span in `Inspector` timelines and `CallTree`. |
| 0.54.0 | **Version fallback covers server-originated methods.** A method clients cannot call (`Notification`, `GenerateClientApi = false`) is still replayed by every subscriber, so a changed body diverges on old clients the same way a client-called one does. Negotiation now falls back for it like for any method: the server→client id is mapped and the method is `ForceServerPatch`, while the client→server entry stays empty so a call from the client is still refused. The entity grain reads force-patched methods from the server→client map, which covers both directions. Patch-tracking copy generation and config-boundary force-patch count these methods too. |
| 0.53.0 | **Client metrics reporting.** Percentiles cannot be averaged, so clients do not compute them: each `MetaClient` counts samples into fixed buckets shared with the server (`ClientMetricBuckets`) and posts the delta since its last accepted report over plain HTTP (`POST /meta/client-metrics`, serialized by `IMetaSerializer`, not the game hub — it must work when connecting fails). The server adds the buckets of all clients and exports Prometheus classic histograms as cumulative observable counters, so `histogram_quantile` gives fleet-wide p50/p90/p99. Client data never becomes a label unchecked: a metric must be declared (`ClientMetricDefinition`, the allowlist), service / method fold through the server's own method table like server metrics, other tag values are capped, platform is a closed set, version is cut to major.minor, counts and sums are checked against the buckets. Raw data goes to `IClientMetricsSink`. Client calls now carry the execution mode they ran in (`MetaCallModes`, shared with server tags). |
| 0.52.0 | **Synchronous Notification callers.** A `Mode = Notification` method returning no value gets `void X(...)` next to `Task XAsync(...)` on every cross-entity caller and on `{Service}ServerApi`. A fire-and-forget call site needs no discarded Task, and stops compiling if the method leaves Notification instead of silently becoming an unawaited request/response call. A same-entity call to an async body that has not completed throws; failed OneWay sends are logged by the source grain. |
| 0.51.0 | **Idempotent Optimistic calls.** An opted-in call carries a key (per-process client instance id + monotonic counter); the entity grain keeps, per player, the highest applied counter in its own state record (`EntityGrainState.AppliedCallMarks`, written with the state) and answers a repeat with `AlreadyApplied` instead of executing it. The session record is not involved, so the check survives a hard kill of the process. With `PendingOnSessionLost = ResendIdempotent` the client keeps such calls across a lost session, renumbers them in the new session and sends them after the resubscribe snapshot. **Re-prediction:** pending Optimistic calls the session had not dispatched are re-run locally on top of a `Refreshed` snapshot instead of being erased by it. All new wire fields are optional; idempotency is on only when both sides send them. |
| 0.50.1 | **RPC numbering is per session.** A new session (`StartNew`, any session-loss recovery) restarts client request ids at 1, matching the server's ordering buffer; calls still pending then fail with `SessionLostException` instead of being resent into a session that has no subscriptions yet. Inspector failure journal: failed calls are captured whatever the capture rules, via `IMetaFailureTap`. |
| 0.50.0 | **Audit release, lockstep deploy.** **One config model:** `[ServiceConfig]` only. Versions travel as `ConfigVersionEntry` keyed by type. Each grain keeps two caches per config type — the version per client version, and the instance per version — and pins take precedence. The client keeps one config pool per entity and waits for an executed version it lacks before delivering the response. **Sessions:** RPC ordering is always on; session-bound `ISessionManager` calls; verified SHA-256 client signatures; an entity can revoke a subscription (`NotifySubscriptionRevokedAsync`). **Client dispatch:** real frame mode, a replay hold per reply, a single drainer, snapshot-first Resume. **ServerPatch:** dictionary entries by key, set items and array elements, lazy nodes, own wire format `PatchCodec`. Project-level support covers what wrappers cannot: `[PatchAdapter]`, helper copies, whole-object fallback with SMPATCH002. **Iteration order is not part of the contract:** canonical patch order, `{State}CanonicalHash`, SMORDER analyzer. **Several service assemblies per process** (`[MetaMethodIdRange]`, signature merge) |
| 0.49.0 | **Inspector call tap (preview module)** — a server project referencing an assembly with `[assembly: MetaCallTapProvider]` gets `IMetaCallTap` wrappers around the provider's non-async `DispatchCall` / `DispatchSignal` / init (async tail only on a real suspend) and `GeneratedMetaMethodDescriptors` with wire-type codecs; without the marker the generated code is unchanged. `MetaCallContext.ParentSpanId` rebuilds call trees; `IMetaCallObservationGate` keeps an idle observer from costing a `MetaCallInfo` per call. Capture is copied raw in the grain turn and encoded to JSON on a background worker; multi-silo goes through a broker contract (`IMetaEventSource` / `IMetaEventHistory` / `IInspectorControlChannel`), first implementation NATS JetStream + KV |
| 0.48.0 | **Init under the triggering client's configs** — `MetaProviderBase.InitializeStateAsync` binds `Config` / `Configs` for the driving client before `[MetaInit]` (all init paths). Fresh entities get one call at the client's capped schema; persisted ones climb steps. `[MetaStateVersion]` thresholds gate reachability only — no historical config fetches. **Behaviour-breaking** |
| 0.47.0 | **Call identity and opt-in observability** — W3C trace id per call (client `MetaCallScope` → `TraceParent` on requests and `RpcCall`), `ILogger` scope on every server hop, `MetaTelemetryOptions` (per-method series, hub/endpoint metrics, log scopes, analytics log), `IMetaServerObserver` / `IMetaClientCallObserver`. The trace travels inside `RpcCall`, not Orleans `RequestContext` (too costly on the hot path). **Breaking** |
| 0.46.0 | **`ILogger` is the only logging abstraction** — `IMetaLogger` and its implementations removed; `MetaLog.SetLogger(ILogger)`, `MetaContext.Log : ILogger`, structured templates on the server (`EntityLogger` prefixes the entity id). UPM ships a signature-exact M.E.L. shim under `#if !HAS_MEL`. Config download helpers (`AddMetaConfigPublicUrl`, `MapMetaConfigDownload`) move to `Server.Core`, transport-agnostic. Grain-touching shutdown work runs before the silo stops. **Breaking** |
| 0.45.0 | **Read-only cross-entity Query calls** — `GetI{Service}(id)` calls to `Mode = Query` methods route to `HandleQueryFromEntityAsync` on the target (no sequence advance, broadcast or persistence). New `IServerRecordContext.QueryEntityAsync` / `IMetaProvider.HandleQueryFromEntityAsync` with full-call fallback defaults; non-breaking |
| 0.43.0 | **Subscriber store** — subscribers move out of `EntityGrainState` into their own record (`EntitySubscriptionStorage.ProviderName`), survive idle deactivation, lost records repaired on the player's next call (`SessionNotice.SubscriptionLost`). **State-type ids** negotiated like method ids; broadcast handlers routed per (entityId, state type). **Declared server modes** — `GetDeclaredExecutionMode` makes the server honour `ServerPatch` / `ServerReplace` without a runtime override; ServerPatch patches go to every subscriber. **Failure resync** — a method that throws on the server ships the resulting state + absolute random positions to every subscriber under its sequence number (`MetaOperation.OptimisticRandomBytes/NamedRandomsBytes`, `INetwork.OnStateResync`), writes nothing; refusals hand the number back. No rollback by design. **Config-aware transformers** (`IConfigArgumentTransformer`, `IStateConfigArgumentTransformer`) with a generator error when the service lacks the config; reflective transformer registry and `GetExternal` / `Observe` removed. `SessionResponse.ErrorKind` replaces message matching. **Wire-breaking** |
| 0.24.0 | **Signature handshake redesign** — `ClientCapabilities` / `MethodSignatures` removed; server ships `ClientSignatureAnnotated` (verdict + id-translation array, O(1) gate, < 100 B steady-state connect). Client-side `IServerAnnotationCache` (in-memory + Unity PlayerPrefs) keyed by `clientHash`, invalidated when `serverHash` shifts. **Client-owned subscriptions** — server no longer persists subscription list; client claims its set on Resume, entity grain verdicts `Continued` / `Refreshed` / `Failed` per claim (`EntityGrain.ReclaimSubscriptionAsync`). `Reclaim` truth source is `EntitySequenceNumber`; missing `Subscribers` entry is repaired in place. **Session recovery** — explicit `SessionConnectMode.{Resume,StartNew}`, `IMetaSessionRecoveryHandler` game-level callback on `SessionUnknown`, unified `TriggerRecovery` (transport-reconnect + server-pushed). Persisted RPC-ordering baseline (`LastDispatchedRequestId` + client-reported `LastCompletedRequestId`) eliminates infinite retry loops after silo restart. **Allocation rework** — `PooledPayloadRegistry` (0.23.1 opt-in, never engaged) removed (~1500 LOC); replaced by cached `IPayloadWriter` per grain over `ArrayPool<byte>` scratch (`IServerRecordContext.AcquireWriter()`); `Immutable<ROM>` kept only at Orleans grain boundaries; `SessionManagerGrain` hot-path wrappers flipped class → struct; `_pendingPackets` aliased to persisted state. Client `_lastKnownEntitySeq` advances on every `CrossEntityOperations[i]`, not just the outer entity. **Wire-breaking**: `SessionConnectRequest`/`SessionConnectResponse` field additions + removal of `ResubscribedEntities` and `MethodSignatures`/`SignatureMismatches` |
| 0.23.0 | **Hot-path allocation overhaul** (§4.6) — `PooledPayloadRegistry` (silo-scoped ref-counted slot pool, DI options, default OFF), `GrainScopedSerializer` over per-grain `ScratchBufferPool` (intermediate ROM<byte> slices), `DispatchResult` primitive-return cache (`True`/`False`/`Int[0..31]`/`Void`). **Wire-breaking**: hot-path DTO byte fields → `ReadOnlyMemory<byte>` (`MetaOperation`, `RpcCall`, `SessionOp`, `EntityBroadcast.OpBytes` was `ImmutableArray<byte>`, …). **`ushort MethodId` end-to-end** (§4.7) — `GameMethodIds` const table, flat `switch (methodId)` dispatcher, force-patch refcounts `int[]`-indexed. Cluster-singleton `IPooledPayloadRegistryCoordinator` grain assigns unique SiloIds. `IMetaSerializer.Pack<T>(T)` now returns `ReadOnlyMemory<byte>`. Removed: static `PooledPayloadRegistry.EnableHistory`/`UsePoolPath`, `MetaSerializerExtensions.PackResultMaybePooled`, `IPayloadPool`, `MetaContext.PooledPayloadPool`, `DispatchResult.OwnedResult` |
| 0.22.0 | Compatibility negotiation pipeline (two-phase signature handshake — phase-1 hash check, phase-2 registration). `[MetaStateVersion(Breaking)]`, `[MetaConfigStructureBoundary]`, per-subscriber broadcast tailoring (replay vs patch by capability), `EntityAugmentedCapabilities` overlay. `ExecutionMode.Notification` (entity → entity fire-and-forget via Orleans `[OneWay]`). `SharedMeta.Debug.Mux` transport (N logical sessions per physical SignalR socket for stress tests). `PlayerVersionGrain` moved into `SharedMeta.Server.Core` |
| 0.20.1 | `[MetaMethod(GenerateClientApi=false)]` actually enforced — client API suppression + server dispatcher gate via new `MetaContext.IsClientCall`. `IMetaProvider` slimmed: `IsQueryMethod`/`IsSignalMethod`/`IsOpenAccessQuery` removed from interface, validation inlined in generator-emitted Handle*Async overrides. `HandleCallAsync` gains `bool isClientOriginated` |
| 0.20.0 | Sibling-bypass for multi-service-on-same-state (typed in-process call, fixes gift-to-self deadlock); `Get{Iface}SiblingAsync()` + multi-config siblings; `[MetaInit]` reactivation re-run fix (`SeedSchemaVersion`); user-code `Context` is instance property (AsyncLocal kept as ambient primitive); generator hygiene — entity-caller helpers per `(namespace, dep)` instead of per consumer; `[MetaService(StateType)]` required for cross-entity deps |
| 0.19.0 / 0.19.1 | Per-client config branches via `[MetaConfigVersion]`; state schema migration via `[MetaStateVersion]` + per-client cap; `[MetaInit]` two-arg form + `Context.Version`/`Context.ConfigVersion`; per-method `[NoMigrate]` / `[MinStateVersion(N)]`; `MaxClientVersion` + per-PlayerId downgrade tracking; `EntityGrainOptions.FreshRandomSeedFactory` |
| 0.18.0 | `IMetaResultComparer<T>` for structural result comparison in desync detection |
| 0.17.0 | Fail-loud config (missing provider throws at first subscribe instead of silently using defaults); `SkipServerOnFalse` actually shortcuts the round-trip |
| 0.16.0 | Rider navigation plugin (`[MetaMethod]` ↔ generated dispatcher / ApiClient / EntityCaller jumps) |
| 0.14.0 | `EntityStateContainer` + `EntityReplayDispatcher` — foreign-service broadcasts always reach state, mutation count surfaced on ApiClient |
| 0.13.0 / 0.13.1 | `MutationCount` on ApiClients (poll-friendly mutation observer), `ClientVersionPolicy` encapsulation |
| 0.12.0 | Signal and Query execution modes (`[MetaMethod(Mode = ExecutionMode.Signal | Query)]`) — fire-and-forget and read-only entry points with separate dispatchers |
| 0.11.0 | Named random states (`[NamedRandom]`), special Sync API generation (synchronous mirror) |
| 0.10.0 | Client-side connection health + auto-retry, `DebugConnectionWrapper`, lazy server stall diagnostics |
| 0.9.0 | Granular list patches: element-sub-wrappable lists, `PatchListOp`, wire format break |
| 0.8.0 | Server-side RPC reordering gate, session health stall notifications |
| 0.7.0 | Deep desync detection: PatchTracked generation, FNV-1a CRC comparison |
| 0.6.0 | Platform authentication providers (Google, Apple, Steam), account linking |
| 0.5.0 | HTTP long-polling transport, static config system |
| 0.4.0 | Push-based `[Tracked]` change tracking, reactive state generation |
| 0.3.0 | JWT authentication, `AuthGrain` |
| 0.2.0 | ServerPatch/ServerReplace execution modes, PatchNode system |
| 0.1.0 | Core framework: Optimistic/Server/Local modes, MetaContext, code generation |

---

## 13. Open Architectural Boundaries

These areas have explicit extension points for future evolution:

- **Transport:** `IConnection` interface — new transports (gRPC, WebTransport, UDP) plug in without touching game logic
- **Serialization:** `IMetaSerializer` interface — new serializers plug in without touching transport or game logic. The `IPayloadWriter` lifecycle (Pack into a pool-rented buffer, return ROM, `Reset` between uses) keeps the decorator boundary cheap (§4.6)
- **Server backend:** `IMetaProvider<TState>` interface — already proven by the `SharedMeta.Backend.Local` plugin (in-process re-implementation without Orleans, see §9.4). Future backends (different actor framework, monolith, single-process simulation) can plug in without touching shared business logic
- **Auth:** `IExternalAuthValidator` — new platform providers (Epic, Discord, etc.) are isolated packages
- **Config:** `IMetaConfigProvider<TConfig>` + `IConfigVersionResolver` — A/B testing, remote config, CDN delivery
- **Persistence:** Orleans `IPersistentState` — pluggable storage (Azure Table, Redis, PostgreSQL, etc.)
