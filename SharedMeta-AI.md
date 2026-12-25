# SharedMeta Framework — AI Assistant Instructions

This file provides context for AI code assistants (Claude, Copilot, Cursor, etc.) working on projects that use the SharedMeta framework. For the complete reference, see `docs/GUIDE.md`.

## What is SharedMeta

SharedMeta is a framework for shared game meta-logic between Client and Server. Game logic is written once in C# and runs on both the server (Orleans grains) and the client (Unity/.NET) with optimistic execution, automatic replay, and desync detection.

## Architecture

```
Client (Unity/.NET)                           Server (.NET + Orleans)
┌──────────────────────┐                     ┌─────────────────────────────┐
│ Game Code            │                     │ MetaConnectionHandler       │
│   ↓                  │                     │   ↓                         │
│ API Client (gen)     │                     │ SessionManagerGrain         │
│   ↓                  │                     │   (per player)              │
│ MetaClient           │   SignalR/HTTP      │   ↓                         │
│   ↓                  │ ←──────────────────→│ EntityGrain<TState>         │
│ ClientDispatcher     │                     │   (per entity)              │
│   ↓                  │                     │   ↓                         │
│ IConnection          │                     │ MetaProviderBase<TState>    │
│ (SignalR/HTTP/       │                     │   ↓                         │
│  InProcess)          │                     │ Service Dispatcher (gen)    │
└──────────────────────┘                     │   ↓                         │
                                             │ Service Implementation      │
                                             │   (your game logic)         │
                                             └─────────────────────────────┘
```

**RPC call flow:**
1. Client calls `api.PlayCardAsync(card)` (generated API client)
2. Args serialized → `IConnection.RpcCallAsync()`
3. Server `SessionManagerGrain` routes to `EntityGrain`
4. `EntityGrain` increments sequence → `MetaProvider.HandleCallAsync()`
5. `MetaProvider` sets up context (Random, ServerRandom, Replay recording)
6. Generated dispatcher routes to `CardGameService.PlayCard(card)`
7. Result + replay payload returned up the chain
8. Client receives response, replays locally, returns result to game code

---

## Critical Rules

### 1. Serialization Attributes (REQUIRED)

All state and DTO classes need a **transport serializer** attribute (choose one based on project setup):

**With MemoryPack (use `VersionTolerant` for persisted state classes):**
```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class MyState : ISharedState
{
    [MemoryPackOrder(0)] public string Name { get; set; }
    [MemoryPackOrder(1)] public int Value { get; set; }
}
```

**With MessagePack:**
```csharp
[MessagePackObject]
public partial class MyState : ISharedState
{
    [Key(0)] public string Name { get; set; }
    [Key(1)] public int Value { get; set; }
}
```

**With both (for cross-serializer compatibility):**
```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class MyState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public string Name { get; set; }
    [Key(1), MemoryPackOrder(1)] public int Value { get; set; }
}
```

**Attribute roles:**
- `[MemoryPackable(GenerateType.VersionTolerant)]` — use on all persisted types. Stores field orders explicitly, allowing safe field addition/removal. Without `VersionTolerant`, adding fields breaks deserialization of old data.
- `[MemoryPackOrder(n)]` — MemoryPack field ordering. Required with `VersionTolerant`.
- `[Key(n)]` — MessagePack field ordering. MessagePack with integer keys is inherently version-tolerant.
- Transport (wire + replay) is driven by `IMetaSerializer` (MemoryPack/MessagePack), so the attributes above are mandatory. Server persistence is a **separate** channel that goes through whichever Orleans storage provider the host registers. Real providers (Azure Tables, Redis, ADO.NET, the bundled `FileGrainStorage` in its default Orleans mode) use the Orleans serializer and require `[GenerateSerializer]` on every type in persisted grain state plus `[Id(n)]` on each member — including your `ISharedState` and nested DTOs. The UPM package ships `Orleans.Stubs` with no-op `[GenerateSerializer]` / `[Id]` attributes so Unity compiles the same source.
- Orleans attributes are only optional when the server uses `FileGrainStorage` with `UseOrleansSerializer = false` (persistence then runs through `IMetaSerializer`).
- For non-persisted DTOs (transport-only), plain `[MemoryPackable]` without `VersionTolerant` is acceptable.

**Unity: the serializer attributes need a scripting define.** The UPM package stubs
`[MemoryPackable]` / `[MemoryPackOrder]` / `[GenerateType]` under `#if !HAS_MEMORYPACK`
(`Runtime/Shimz.cs`) and `[MessagePackObject]` / `[Key]` under `#if !HAS_MESSAGEPACK`
(`Runtime/Orleans.Stubs/Attributes.cs`), so a project with no serializer installed still compiles.
The asmdef `versionDefines` that switch the stubs off key on the **UPM ids** `com.cysharp.memorypack`
and `com.github.messagepack-csharp` — neither serializer is actually published as a UPM package, so
they normally arrive via **NuGetForUnity** as a DLL in `Assets/Packages/`, which registers no package
id and never fires the `versionDefine`. Set `HAS_MEMORYPACK` (or `HAS_MESSAGEPACK`) in Player
Settings → Scripting Define Symbols by hand.

Failure signature: `CS0433: The type 'MemoryPackableAttribute' exists in both 'MemoryPack.Core' and
'SharedMeta.Runtime'` — one per attribute usage, so hundreds to thousands at once — preceded by
`CS8785 MemoryPackGenerator ... 'Type MemoryPack.MemoryPackableAttribute is not found in
compilation'` and a collateral `CS8785 SharedMetaGenerator ... IndexOutOfRangeException`. One root
cause; do not diagnose the generator exceptions separately. The same missing define also silently
drops `SharedMeta.Serialization.MemoryPack` (it has `"defineConstraints": ["HAS_MEMORYPACK"]`), so
`MemoryPackMetaSerializer` disappears with only a `CS0246` to show for it.

**Logging is `Microsoft.Extensions.Logging.ILogger` (0.46.0+).** `MetaLog.SetLogger(ILogger)` on the
client, `Context.Log` / `Context.LogInfo(template, args)` inside meta methods. `IMetaLogger`,
`MetaLogLevel`, `NullMetaLogger`, `ConsoleMetaLogger` no longer exist — don't generate them. Unity
without the real package compiles against `Runtime/LoggingShim.cs` (`#if !HAS_MEL`, same signatures).
`HAS_MEL` behaves like `HAS_MEMORYPACK` (manual via NuGetForUnity). **`HAS_SIGNALR` needs `HAS_MEL`**
— the SignalR client brings the real M.E.L., and without the define every `ILogger` is `CS0433`.
In Unity scripts alias the name: `using ILogger = Microsoft.Extensions.Logging.ILogger;`
(`UnityEngine.ILogger` collides).

### 2. Classes Must Be Partial

All state classes, service implementations, and DTO types must be `partial` — the source generator extends them:

```csharp
public partial class GameState : ISharedState { ... }       // ✓
public partial class GameServiceImpl : IGameService { ... }  // ✓
public class GameState : ISharedState { ... }                // ✗ WRONG
```

### 3. Never Use System.Random

`System.Random` causes desyncs because client and server produce different sequences:

```csharp
// ✗ WRONG — causes desync
var rand = new Random();
int roll = rand.Next(6);

// ✓ CORRECT — deterministic across client and server
int roll = Context.Random!.Next(6);        // Optimistic random
int loot = Context.ServerRandom!.Next(100); // Server-only random
```

- `Context.Random` — identical algorithm (xoshiro128**) and seed on both sides
- `Context.ServerRandom` — generated on server, replayed on client via payload

**Independent streams per state — `[NamedRandom]`:** when several mechanics (combat, loot, map gen) must not share scroll position, declare each on the state:

```csharp
[SharedState]
[NamedRandom("Combat")]
[NamedRandom("Loot")]
public partial class GameState : ISharedState { ... }

// Generator emits typed property on every service Context partial:
int dmg  = CombatRandom.Next(100);
int item = LootRandom.Next(drops.Count);
```

Same semantics as `Context.Random` (shared deterministic stream, per-entity seed from `entityId + ":" + Name`, transported on subscribe). `Seed = "literal"` pins a fixed seed across all entities. Server reports per-index scroll deltas; client catches up on `ServerPatch` / broadcast replay. Storage is positional, without names: add new attributes at the end; in saved entities a reorder swaps the streams, an insert or removal above others shifts them.

**Seed is server-only and replay-safe to override.** The seed string is consumed locally by `MetaRandom.FromString` on the server and never sent over the wire — clients receive the post-seed `MetaRandom` internal state via `SubscribeResponse`. To make recreated entities (profile reset, recycled grain id) produce different streams, mix in entropy via `EntityGrainOptions.FreshRandomSeedFactory` (0.19.1+):

```csharp
services.Configure<EntityGrainOptions>(o =>
{
    o.FreshRandomSeedFactory = (entityId, streamName) =>
        $"{entityId}:{streamName}:{DateTime.UtcNow.Ticks:x}:{Random.Shared.NextInt64():x}";
});
```

Invoked only on first activation (no persisted bytes yet). `[NamedRandom(Seed = "literal")]` bypasses the factory by design.

### 4. Never Use DateTime.Now

Use `Context.ServerTimeTicks` (synchronized UTC ticks) instead:

```csharp
// ✗ WRONG — clock difference causes desync
var now = DateTime.UtcNow;

// ✓ CORRECT — synchronized with server
long now = Context.ServerTimeTicks;
```

### 5. Floating Point Is Not Deterministic

`float` and `double` arithmetic is **not portable** across platforms. Different results on x86 SSE vs ARM NEON, .NET RyuJIT vs Mono, different optimization levels.

**Safe in shared logic:** `int`, `long`, `decimal`, `Context.Random!.Next(int max)`

**NOT safe in shared logic (Optimistic/CrossOptimistic):**
- `float` / `double` arithmetic (`a * b + c`)
- `Math.Sin`, `Math.Sqrt`, `MathF.*`
- `Context.Random!.NextFloat()` in Optimistic mode (float division differs across platforms)

**Fix:** Use the `Fp` fixed-point type from [CoreGame.FixedPoint](https://github.com/CoreGameIO/SharedLibs/tree/main/FixedPoint) ([`CoreGame.FixedPoint`](https://www.nuget.org/packages/CoreGame.FixedPoint) NuGet / Unity UPM git URL: `https://github.com/CoreGameIO/SharedLibs.git#upm/fixedpoint`). `Fp` is a Q48.16 `long`-backed struct with full MemoryPack/MessagePack serialization — use it directly in `ISharedState` fields. See also `FpMath` for `Sqrt`, `Lerp`, `PowInt`, `Log2`. Alternatively, move the logic to `ExecutionMode.Server`.

---

## Execution Modes

### Optimistic (default)

Client executes immediately for instant UI feedback. Server executes authoritatively. Client replays server result for validation.

```
Client                          Server
  │                                │
  ├─ Execute locally ──────────►   │
  │  (result available)            │
  ├─ Send RPC ─────────────────►   │
  │                                ├─ Execute authoritatively
  │                                ├─ Record replay payload
  │  ◄──── Return result+replay ───┤
  ├─ Replay server result          │
  ├─ Check: local == server?       │
  │  If mismatch: desync callback  │
```

### Server

Client waits for server. Used when client cannot know the result (ServerRandom, hidden state).

```
Client                          Server
  │                                │
  ├─ Send RPC ─────────────────►   │
  │  (waiting...)                  ├─ Execute
  │                                ├─ Record ServerRandom values
  │  ◄──── Return result+replay ───┤
  ├─ Replay with recorded values   │
```

### LocalQuery (0.29.0+; replaces `Local`)

Read-only client-side compute over locally replicated state, no RPC. Method body returns a value computed from `State`; never executes on the server.

**Synchronous API by default (0.29.2+):** LocalQuery defaults to `Sync = SyncApi.OnlySync` — the generator emits only a synchronous `{Method}Sync(...)` on `{Service}ApiClient`, run over the local `State` snapshot in the calling frame (no `await`, no round-trip). An explicit `Sync` is honoured: `None` → only `{Method}Async`, `Generate` → both. The LocalQuery async wrapper completes synchronously (`Task.FromResult`, still no RPC) — it lets a caller `await {Method}Async(...)` and keep compiling if the method later switches to a server-backed mode. Impl must return a non-`Task` value.

**Contract (generator enforces what it can):**
- Must return a value (no `void` / bare `Task`).
- Must not mutate State — divergence between clients would be permanent (server never sees the write).
- Must not call cross-entity services — those round-trip the server.
- Must not consume `Context.Random` — would advance scroll position only on the calling client.
- Requires the entity to be subscribed at call time.

**vs `Query`:** `Query` is server-roundtrip read for entities the caller has NOT subscribed to (authoritative source on server). `LocalQuery` reads the already-replicated client snapshot without RPC.

Pre-0.29.0 `Local` allowed client-only writes which was a divergence anti-pattern. Removed. UI-state mutations belong in a ViewModel / POCO outside SharedMeta.

### CrossOptimistic

**Split-profile mode.** When a player's data is split across multiple `ISharedState` entities owned by the same player, `CrossOptimistic` lets the client execute methods that touch more than one of those states locally without waiting for a server round-trip.

```
Client                                    Server
  │                                          │
  ├─ Execute locally                         │
  │  ├─ Call other entity on local state     │
  │  ├─ Record cross-entity results          │
  ├─ Send RPC (isCrossOptimistic=true) ──►   │
  │                                          ├─ Execute on server
  │                                          ├─ Cross-entity grain call
  │  ◄──── Return with cross-entity info ────┤
  ├─ Compare local vs server results         │
```

**Invariant:** the cross-call target must be owned by the same player as the caller — no other client and no independent server-side mutator writes to it concurrently. Two framework behaviors depend on this:

- `EntityGrain.HandleCallFromEntityAsync` excludes the originating caller from `DistributeBroadcasts` when the outer call's `IsCrossOptimistic` flag is true. The cross-call's effect on the target is inlined in the outer call's replay payload, so a duplicate broadcast back to the caller would double-apply.
- `SessionManagerGrain` reserves the target's sequence number for the cross-call. If a concurrent third-party server-side write to the target slipped in between, the reserved number waits in the gap so the intermediate broadcast can drain through normally instead of being silently dropped as old/duplicate.

**Do not** use `CrossOptimistic` against shared multi-writer entities (clans, lobbies, markets, two-player trades). Those need `Server` mode — the caller relies on broadcasts to learn the target's state change, and the cross-call's broadcast suppression here would block that.

### ServerPatch

Server-only execution. Instead of replay payload, server sends a state diff patch. Client applies patch directly.

**0.43.0+:** the declared `[MetaMethod(Mode = ServerPatch | ServerReplace)]` is honoured by the server itself (generated `GetDeclaredExecutionMode`) — no runtime `IExecutionModeProvider` override needed. Under ServerPatch every subscriber receives the patch, not only the caller.

**Use case:** Hotfixing server logic when clients can't be updated.

**Patch-tracking copy (0.24.2+):** to produce a diff the server runs a generated `{Impl}_PatchTracked` copy of the service where `State` is rebound to the typed `{State}PatchWrapper` — so ordinary `State.X = …` writes track without manual `PatchState`. The copy is auto-generated (decoupled from `DeepDesync`) for any **force-patch-able** service: an `Optimistic`/`Server`/`CrossOptimistic`/`Notification` method (client-callable or `GenerateClientApi = false`) with `Version > MinCompatibleVersion`, or a `[MetaConfigStructureBoundary]` config, or any `ServerPatch` method. Generation is **per state, including siblings** — every service on a force-patch-able state gets the copy, and `ResolveSiblingByType` returns the sibling's copy under patch tracking, so a force-patched call fanning out to a sibling (`BuyEnergy → EnergyService.AddPurchasedEnergy`) tracks the sibling's mutations too. Opt out with `[MetaService(PatchTracking = false)]`: no copy, and force-patch clients are **rejected** at negotiation (method-level → `Rejected`) or subscribe (config-boundary → `FeatureRequirement`) instead of being served an empty patch. Mutate via `State`. What the copy cannot follow still compiles and travels whole, with a warning: a wrapper handed to code taking the raw type converts back (`[PatchFallback]`), the object is put into the patch whole, and SMPATCH002 marks the line — see *Granular Collection Patches → Helpers, raw objects and adapters*.

### ServerReplace

Server-only execution. Server sends the full serialized state. Client replaces state wholesale.

**Use case:** When state is fully regenerated (map generation, full reset) and full state is smaller than a patch diff. `OnStateRefreshed` event fires on client.

```csharp
[MetaMethod(Mode = ExecutionMode.ServerReplace)]
void GenerateMap(int seed);
```

### Query Calls (No Subscription)

Lightweight read-only RPC to any entity without subscribing. No state sync, broadcasts, replay, or persistence.

```csharp
[MetaMethod(Mode = ExecutionMode.Query)]
Task<PlayerBriefInfo> GetBriefInfo();

[MetaMethod(Mode = ExecutionMode.Query, OpenAccess = true)]  // bypasses EntityAccessPolicy
Task<PlayerBriefInfo> GetPublicInfo();
```

**Client:** Generated `{Service}QueryApi` class with `entityId` bound at creation:
```csharp
// Create once
var profileQuery = new ProfileServiceQueryApi(connection, serializer);
// Per-entity proxy
var api = profileQuery.EntityApi("player-123");
var info = await api.GetBriefInfoAsync();
```

**Server route:** `MetaConnectionHandler` → `EntityGrain.HandleQueryAsync` → the generated provider's `HandleQueryAsync` → `DispatchCall`. Only methods the server declares as `Query` are accepted; a Query sent as an ordinary RPC is refused.

- `Mode = ExecutionMode.Query` — callable without subscription, must return a value
- `OpenAccess = true` — skip EntityAccessPolicy check for public data
- Query methods are not generated in the regular ApiClient
- Cannot be overridden at runtime via `IExecutionModeProvider` — Query is structural, not routing
- Legacy `[MetaMethod(Query = true)]` bool is deprecated (`CS0618`); migrate to `Mode = ExecutionMode.Query`

### Signal Methods (Fire-and-Forget)

Sibling to Query but void return and no response on the wire. Used for heartbeat, telemetry, bridge-driven notifications.

```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Signal)]
    void NotifyHeartbeat(long clientTicks);
}
```

**Client:** generated `{Method}Signal(params)` — synchronous void, fires through `INetwork.SendSignalAsync`, returns immediately. No RequestId tracking, no auto-retry interaction, no connection-health impact.

```csharp
api.NotifyHeartbeatSignal(DateTime.UtcNow.Ticks);  // returns instantly
```

**Server route:** `MetaConnectionHandler.SignalCallAsync` → `[OneWay] EntityGrain.HandleSignalAsync` (only methods the server declares as `Signal`) → the generated provider → generated `{IService}SignalDispatcher.Dispatch` → impl method. Read-only: no sequence increment, no broadcasts, no persistence, no response. AccessPolicy is still enforced (same as regular methods). Errors are logged server-side and never propagated.

**`[ServerMetaService]` bridges** may be called from inside signal bodies — `ServerMetaContext.SignalMode` is flipped for the call, and Recorder's writes go into `NullPayloadWriter` (no replay payload is produced since there's nothing to replay).

**Constraints (validated via `#error`):**
- Return type must be `void`
- Cannot combine with `Query`, explicit `Mode`, `Sync`, `SkipServerOnFalse`, `ForcePersist`
- A `void` body cannot await a cross-entity call, and nothing records or replays one — use `Mode = Server` for chained calls
- State mutations are a contract violation (like Query); compile-time check is planned but not yet enforced

**Transport shape:** InProcess dispatches directly to the grain; SignalR uses `HubConnection.SendAsync`; HttpPolling POSTs to `/meta-http/signal` and responds `202 Accepted` before execution completes.

### Calling a Service from Server Code — `{Service}ServerApi` — 0.35.0+

For server code that is not itself running inside a meta call: admin tooling, framework grains, background jobs. Generated per `[MetaService]` that declares a `StateType`.

```csharp
await grainFactory.GetServerApi<IProfileService>(playerId).AddResourcesAsync("gold", 500);
```

Routes through `IEntityGrainBase.HandleCallFromEntityAsync` — the same server-internal entry cross-entity calls use. The call is an ordinary dispatch: replay recording, broadcast to every subscriber, persistence, sequence advance. No subscriber is required; a cold entity activates, migrates and persists. `Mode = Notification` methods route to the `[OneWay]` entry instead and return a Task that completes on dispatch; one returning no value also gets a synchronous `void X(...)`.

Errors surface as `InvalidOperationException` — a server-originated call has no client response channel to carry them.

**Admin methods:** declare them like any other meta method and add `GenerateClientApi = false`. The server API includes them precisely because clients can't reach them:

```csharp
[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]
void AddResources(string resource, int amount);
```

Authorization is the caller's responsibility — reaching this class already means running inside the silo. Emitted into shared projects behind `#if SHAREDMETA_SERVER` and into server projects from referenced assemblies.

### Inheriting a Service Contract — `[MetaMethod]` on the Implementation — 0.35.0+

Method ids and client broadcast replay are built per compilation from method **declarations**, so a `[MetaService]` interface that merely inherits a contract from a referenced assembly would generate nothing. Put `[MetaMethod]` on the implementing class instead and the method joins the service surface normally:

```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileLobbyService : IMetaService, ILobbyListener { }    // empty

[MetaServiceImpl(typeof(IProfileLobbyService), typeof(ProfileState))]
public partial class ProfileLobbyService : IProfileLobbyService
{
    [MetaMethod(Mode = ExecutionMode.Notification)]
    public void OnMatchFound(MatchFoundEvent evt) { State.MatchId = evt.MatchId; }
}
```

The base interface still guarantees the signature: the class must implement the inherited member, so argument drift is a compile error, not a silent protocol break. Generated code calls through the interface-typed variable and the compiler resolves the inherited member.

### Notification Methods (Entity → Entity Fire-and-Forget) — 0.22.0+

Peer of Signal on the cross-entity axis — Signal is "client → entity, no wait", Notification is "entity → entity, no wait". Use when the caller doesn't need to block on the target's completion.

```csharp
[MetaService(StateType = typeof(ClanState))]
public interface IClanService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Notification)]
    Task AddPower(int delta);
}

[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(IClanService))]
public partial class ProfileService : IProfileService
{
    public Task GainPoints(int amount)
    {
        S.Score += amount;
        if (!string.IsNullOrEmpty(S.ClanId))
            GetIClanService(S.ClanId).AddPower(amount);  // synchronous, fire-and-forget
        return Task.CompletedTask;
    }
}
```

**Generator emit:** EntityCaller (and `{Service}ServerApi`) get two forms. `Task {Name}Async(args)` has the same shape as a Server method; its Task completes when the OneWay call is sent. `void {Name}(args)` (the declared name without `Async`) exists only for a Notification returning no value. Prefer it to `_ = XAsync(...)`: if the method leaves Notification, the synchronous form disappears and the call site stops compiling. A name clash with another generated caller is an `#error`. Recorder fires `_context.CallEntityOneWay(...)` without recording a result. Replayer is a no-op for this call site (server didn't record anything). For a same-entity target the body runs in place; a synchronous call to a `Task`/`ValueTask` body that has not completed by the time it returns throws `InvalidOperationException`.

**Server route:** caller-grain → `IEntityGrain.HandleCallFromEntityOneWayAsync` (marked Orleans `[OneWay]`) → `EntityGrain.HandleCallFromEntityAsync` internally → result discarded. Source grain doesn't await; target grain processes normally, broadcasts to its own subscribers, persists per impl method's `ForcePersist`.

**Constraints (validated via `#error`):**
- Return type must be `void`, `Task` or `ValueTask` — no `Task<T>` / `ValueTask<T>` (no value to return)
- Implicit `GenerateClientApi = false` — clients never originate Notifications. Enforced on both sides since 0.35.0: no client API is generated, the dispatcher rejects a client-originated call, and negotiation marks the method `Rejected` while still mapping server→client so broadcasts replay. (Before 0.35.0 only the client-side suppression happened — a forged packet reached the body.)
- Cannot be overridden at runtime — structural trait

**Caller-side effects you lose:**
- Errors in the target are logged server-side, never propagated to caller
- Caller cannot observe target's state after the call (no observable order)
- No transactional consistency (if target fails, caller's mutation still committed)

**Use when:** caller doesn't read target state after the call AND target's broadcasts independently reach its subscribers. Textbook fit: `ProfileService.GainPoints → ClanService.AddPower` — profile never reads clan state, clan broadcasts power change to clan subscribers independently. Removes one grain-to-grain await from the latency path.

**Performance impact (ClanWars stress, 1000+1000 simulators, single dev machine):** cold-path RPCs (Connect, ResolveProfile, CreateClan) p99 dropped 8–21× after flipping `AddPower` to `Notification`. High-volume RPCs gained +20% throughput at the same p99 wall under CPU saturation.

### Runtime Execution Mode Override

Override the `[MetaMethod]` default at runtime without recompilation. 0.23.0+ keyed by `ushort MethodId` from the generator-emitted `{RootNamespace}.Generated.GameMethodIds` const table — string-keyed overloads were removed:

```csharp
var modeProvider = client.ModeProvider as ExecutionModeProvider;

// Override specific method (string overloads + SetServiceMode + LoadManifest gone in 0.23.0)
modeProvider.SetMode(GameMethodIds.IProfileService_SetName_v0, ExecutionMode.Server);

// Reset to attribute defaults
modeProvider.Clear();
```

**Priority:** specific method override → attribute default.

---

## Shared State & Services

### State Definition

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]  // or [MessagePackObject], or both
public partial class GameState : ISharedState
{
    [MemoryPackOrder(0)] public int Score { get; set; }
    [MemoryPackOrder(1)] public List<Player> Players { get; set; } = new();
    [MemoryPackOrder(2)] public GamePhase Phase { get; set; }
}
```

### Service Interface

```csharp
[MetaService(StateType = typeof(GameState), AccessPolicy = EntityAccessPolicy.Open)]
public interface ICardGameService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    bool PlayCard(Card card);

    [MetaMethod(Mode = ExecutionMode.Server)]
    void DealCards();

    [MetaMethod(Mode = ExecutionMode.LocalQuery)]
    int CardsInHand();   // client-side read over State; client calls api.CardsInHandSync()
}
```

### Service Implementation

```csharp
[MetaServiceImpl(typeof(ICardGameService), typeof(GameState), typeof(IRandomService))]
public partial class CardGameServiceImpl : ICardGameService
{
    // Injected by source generator:
    // public MetaContext<GameState> Context { get; set; }
    // public GameState State => Context.State;
    // public string CallerId => Context.CallerId;
    // public IRandomService RandomService { get; set; }  // dependency

    public bool PlayCard(Card card)
    {
        if (!State.CurrentPlayer.Hand.Contains(card)) return false;
        State.CurrentPlayer.Hand.Remove(card);
        State.Table.Add(card);
        return true;
    }

    public void DealCards()
    {
        foreach (var player in State.Players)
        {
            for (int i = 0; i < 6; i++)
            {
                int idx = Context.ServerRandom!.Next(State.Deck.Count);
                player.Hand.Add(State.Deck[idx]);
                State.Deck.RemoveAt(idx);
            }
        }
    }

    public int CardsInHand() => State.CurrentPlayer.Hand.Count; // LocalQuery — client only
}
```

### State Initialization (`[MetaInit]`)

Use `[MetaInit]` on a method in your `[MetaServiceImpl]` class to initialize or migrate state. Two signatures supported (generator picks by parameter count):

```csharp
[MetaInit] public Task<int> Init(int version) { ... }                  // legacy
[MetaInit] public Task<int> Init(int version, int target) { ... }      // 0.19.0+
```

The two-arg form pairs with `[MetaStateVersion]` migration breakpoints — `target` is the schema version this step wants to reach:

```csharp
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState))]
public partial class ProfileServiceImpl : IProfileService
{
    [MetaInit]
    public Task<int> InitState(int version, int target)
    {
        if (version == 0) {                       // fresh entity: one call, build at target
            State.Energy   = Config.StartEnergy;
            State.Money    = Config.StartMoney;
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(target);
        }
        if (version < 2 && target >= 2) {         // persisted entity: 1→2 step
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(2);
        }
        return Task.FromResult(version);
    }
}
```

Fresh entity → one call, `target` = highest schema its client allows. Persisted entity → one call per remaining step. Returning less than `target` makes the remaining steps run too. All calls see the triggering client's configs — never a historical threshold branch.

**When `[MetaInit]` runs (changed in 0.19.0):**
- **Activation no longer drives migration.** First-time init and lazy migration are deferred to `SubscribeAsync` (subscriber-driven) or to the first RPC call (`HandleCallAsync` / `HandleQueryAsync`). Both paths cap migration to the connecting client's resolved config branch.
- For services with `[MetaInit]` but no `[MetaStateVersion]`, base init runs exactly once on first interaction.
- Returned version is saved to `EntityGrainState.Version`.
- Grain is **not** persisted after init alone — only when a player interacts (`_isDirty` guard).

**Available during `[MetaInit]`:**
- `Context.Random` / `Context.ServerRandom` — deterministic randomness
- `Config` / `[ServiceConfig]` accessors — resolved for the client that triggered init, same as its method calls (see [Per-Client Config Branches & State Migration](#per-client-config-branches--state-migration))
- `Context.Version` / `Context.ConfigVersions` — current schema and the config versions
- `State` — entity state to mutate

### Normalizing Loaded State (`IStateLoadedHook`)

`ISharedState` may implement `IStateLoadedHook.OnLoadedFromStorage()` to fill values missing in old records (a member added later deserializes as `null`):

```csharp
public bool OnLoadedFromStorage()
{
    if (Badges != null) return false;
    Badges = new List<string>();
    return true;   // persist on deactivation
}
```

- Server-only; `EntityGrain.OnActivateAsync` calls it once per activation, before provider init and `[MetaInit]`. Also runs on the default state of an entity with no record.
- Clients never deserialize state themselves (no client-side storage) — they get the normalized snapshot. A client-side counterpart is deliberately absent.
- `true` → grain marked dirty, persisted on deactivation (only if a record exists). No immediate write.
- Rules: idempotent, state-only (no Context/random/time/services), condition on absence not emptiness. Not for derived caches/indexes (stale after methods, ServerPatch, replay); not for versioned transforms (`[MetaInit]`).

### Static Game Configuration

Define read-only config data with `[MetaConfig]`:

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
public partial class GameConfig
{
    [Key(0), MemoryPackOrder(0)] public int MaxEnergy { get; set; } = 100;
    [Key(1), MemoryPackOrder(1)] public int StarterGold { get; set; } = 500;
}
```

Link to service with `[ServiceConfig]` on the interface — the name becomes the typed accessor:

```csharp
[MetaService(StateType = typeof(GameState))]
[ServiceConfig(typeof(GameConfig), "Config")]
public interface IGameService : IMetaService { ... }

// in the impl: Config.MaxEnergy — typed, no cast (also available during [MetaInit])
```

`[ServiceConfig]` is the only way to bind a config — `[MetaService(ConfigType = ...)]`, `DefaultConfig`, `[MetaConfig(Default = true)]` and `Context.Config` were removed in 0.50.0. See [Multiple Configs](#multiple-configs-serviceconfig).

Server provides config via `IMetaConfigProvider<TConfig>`:
- `GetConfig(MetaConfigVersion version)` — return config for a specific version (called repeatedly; cache it). An async-backed provider may serve only already-materialized versions here and throw on a miss
- `GetConfigAsync(MetaConfigVersion version)` — async materialization; the framework calls it before every dispatch (RPC and query), so per-call config never depends on a sync fetch
- `PublishGeneration` — bump on publish/unpublish; active entities drop their cached config and re-materialize on the next call
- `ResolveLatestMatching(int major, int minor[, int minPatch])` — latest published patch of a branch, for a `[MetaConfigVersion]` rule whose config patch is `*` or `N+`
- `TryResolveLatestBelow(MetaConfigVersion bound, out version)` — optional; newest published version below a bound, for `[NoMigrate]` floor configs
- `GetDownloadUrl(MetaConfigVersion version)` — optional URL for client download

> **0.28.0**: `services.ConfigureConfigs(o => { o.UseBootstrapper<ConfigBootstrapper>(); o.Strategy = ConfigSeedStrategy.LoadIfNew; });`. `IConfigBootstrapper` methods are typed generic (`GetVersionAsync<TConfig>` / `GetBytesAsync<TConfig>`), dispatched per `[MetaConfig]` by the generator-emitted `GeneratedConfigCatalog : IConfigCatalog`. Wizard emits a project-side `ConfigBootstrapper.cs` with one typed `if (typeof(TConfig) == typeof(GameConfig))` branch per template config. Built-in `DirectoryConfigBootstrapper` (read-only `{root}/{Type.Name}/{M.m.p}.bin` scan) stays for image-baked delivery. Project pre-bootstrap work (YAML compile etc.) registers as its own `IHostedService` before `ConfigureConfigs`. `IConfigByteSource.Configs` + `ConfigTypeEntry` + `DefaultInstanceConfigBootstrapper` + `UseDefaultInstances` were removed — catalog replaces them. `IConfigRegistry` + `IConfigAdminGrain` ship typed `<TConfig>` extensions for compile-time-safe call sites; wire protocol stays string-based. Admin tools call `IConfigAdminGrain` directly from a connected Orleans client — operations: `ListConfigsAsync` / `GetConfigAsync` / `DownloadAsync` / `UploadAsync` / `UnpublishAsync` + client-version control (`Get` / `Set{Current,Min,Max}ClientVersionAsync`). `ClientVersionOptions` (`appsettings.json "ClientVersion"` section: `Current`/`Min`/`Max`/`Server`) seeds `ICurrentClientVersionGrain` + `MetaTransportOptions`; the auto-registered `DefaultClientVersionService` (`IConfigVersionResolver` + `IHostedService`) tracks runtime grain overrides via 30-s poll for cross-silo propagation.

> Config versions are resolved **per call**, never persisted with the entity (`EntityGrainState.ConfigVersion` was removed; `Id(6)` is a tombstone): a Private/Shared entity with a live session runs every call under the runtime **pin** its first subscriber set; a Global entity under `IConfigVersionResolver.CurrentClientVersion`; anything else under the caller's version (a server-originated call: the owner's, else `CurrentClientVersion`). Broadcasts and replies carry `ExecutedConfigVersions`, and replays run under them. `IConfigVersionResolver.ResolveVersion` adds per-entity A/B on top. See [Per-Client Config Branches & State Migration](#per-client-config-branches--state-migration) and the `EntityScope` table.

Client access: `client.GetEntityConfig<GameConfig>(entityId)` — returns resolved config after subscribing.

#### Client config provider — required setup (0.17.0+)

The client materializes config via an `IClientMetaConfigProvider<TConfig>` registered on the resolver. **Every config type a service declares via `[ServiceConfig]` needs a registered provider.** A subscribe through a service declaring an unregistered type throws `InvalidOperationException`; a type only a sibling service of the state declares is skipped with a warning, and resolving that sibling throws. The generator never auto-registers a client provider.

Unity shortcut for (B) below — `UnityConfigDownloader` + `FileConfigCache` under `Application.persistentDataPath` (asmdef `SharedMeta.Client.Config`):

```csharp
client.UnityRegisterDownloadingConfigProvider<GameConfig>();
```

On .NET clients: `client.RegisterDownloadingConfigProvider<GameConfig>(downloader)`.

> **Critical mental model.** The server reports the `MetaConfigVersion` it pinned for the entity; the client provider then materialises that version. `StaticConfigProvider` **ignores the requested version and always returns the instance passed at construction** — it does NOT consult the server. Picking (A) freezes the client to build-time values; server-side config changes do NOT reach a (A)-only client without a new build. For live-ops, use (B) or (C).
>
> | Provider | Server can push a new config without rebuilding the client? | Offline / first-launch | Best for |
> |---|---|---|---|
> | `StaticConfigProvider` | **No** — version arg ignored, bundled instance always returned. | Always uses the bundled instance. | LocalBackend, single-player, bundled snapshot, tests. |
> | `DownloadingConfigProvider` | **Yes** — fetches bytes for the pinned version, optional disk cache. | Throws if no network and no cache hit. | Live-ops, balance-driven games, content-team-driven config. |
> | `CompositeConfigProvider(downloading, static)` | **Yes** on the primary path; falls back to bundled when primary throws. | Bundled snapshot when offline. | Shipping clients — default recommendation. |

Three built-in providers cover all flows:

```csharp
// (A) Preloaded instance — LocalBackend, single-player, bundled snapshot
client.Resolver.RegisterConfigProvider<GameConfig>(
    new StaticConfigProvider<GameConfig>(loadedConfig));

// (B) Server-pushed bytes — real-server live ops, with optional disk cache
client.Resolver.RegisterConfigProvider<GameConfig>(new DownloadingConfigProvider<GameConfig>(
    urlResolver: client.ConfigDownloadUrlResolver,      // keyed by config type, not state type
    downloader:  UnityConfigDownloader.DownloadAsync,   // Unity-friendly UnityWebRequest
    serializer:  client.Serializer,
    cache:       new FileConfigCache<GameConfig>(cacheDir, client.Serializer)));

// (C) Composite — try server, fall back to bundled when offline
client.Resolver.RegisterConfigProvider<GameConfig>(new CompositeConfigProvider<GameConfig>(
    primary:  new DownloadingConfigProvider<GameConfig>(/* ...as in (B)... */),
    fallback: new StaticConfigProvider<GameConfig>(bundledSnapshot)));
```

Providers are looked up at subscribe time — order relative to `client.Resolver.RegisterAllServices()` doesn't matter. One provider per `TConfig` type covers all services that share that config.

#### Server-side download endpoint (0.26.2+)

`DownloadingConfigProvider` on the client asks the server for a URL per version via `GetConfigDownloadUrl`; the host must answer **and** serve bytes at that URL. Two paired helpers in `SharedMeta.Server` (from `CoreGame.SharedMeta.Server.Core`, so they work with any transport — SignalR or HttpPolling) drop ~25 lines of boilerplate:

```csharp
// ASP.NET DI — NOT inside siloBuilder.ConfigureServices(...)
builder.Services.AddMetaConfigPublicUrl(publicBaseUrl, routePrefix: "/meta/config");
app.MapMetaConfigDownload();   // non-generic — recommended; serves every [MetaConfig]
```

`AddMetaConfigPublicUrl` registers an `IConfigDownloadUrlResolver` that emits `{publicBaseUrl}{routePrefix}/{configType}/{major}.{minor}.{patch}`. The non-generic `MapMetaConfigDownload()` uses the generator-emitted `IConfigByteSource` (auto-routing `configType` → right `IMetaConfigProvider<TConfig>`), so adding a new `[MetaConfig]` type later requires zero endpoint changes — just `AddSharedMetaConfigProvider<NewConfig>()` on `builder.Services`.

**Generic overload** `MapMetaConfigDownload<TConfig>(routePrefix)` is kept for single-config dedicated routes; multiple generic calls require distinct route prefixes to avoid collisions. Prefer the non-generic form for typical multi-config setups.

**DI.** `MetaHub` and the minimal endpoints resolve from the host provider. With `builder.Host.UseOrleans(...)` the silo and ASP.NET share one `IServiceCollection`, so a provider registered once (in `ConfigureMeta(...)` or `builder.Services`) is visible to both; only a silo in a separate host needs its own registrations.

**0.26.2 unblocks host-overrides for free.** Generator-emitted `GeneratedConfigDownloadUrlResolver` is now registered with `TryAddSingleton`, so a host-side `AddSingleton<IConfigDownloadUrlResolver>(...)` wins without `RemoveAll`/ordering tricks. Pre-0.26.2 hosts that customized the resolver had to `services.RemoveAll<IConfigDownloadUrlResolver>()` first.

Register `StaticConfigProvider<T>(new T())` explicitly only when `new TConfig()` produces gameplay-correct values; for typical configs (item registries, balance numbers, level data) use a downloading or composite provider.

### Multiple Configs (`[ServiceConfig]`)

A service can declare N configs, each independently versioned/published (own
`IMetaConfigProvider<TConfig>` / `IClientMetaConfigProvider<TConfig>`, own `[MetaConfigVersion]`
rules) — all symmetric, no privileged "primary". Unlike multi-config siblings
(`Get{Iface}SiblingAsync()`) or `[StatelessMetaService]`'s Path 1, these resolve
**synchronously in every execution mode**, including `Optimistic`/`CrossOptimistic` where the
client also executes the method body predictively. A service can declare zero, one, or many.

```csharp
[MetaService(StateType = typeof(ShopState))]
[ServiceConfig(typeof(ShopConfig), "Shop")]
[ServiceConfig(typeof(BalanceConfig), "Balance")]
[ServiceConfig(typeof(SeasonConfig), "Season")]
public interface IShopService : IMetaService { ... }

public partial class ShopServiceImpl : IShopService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    public void Buy(int itemId)
    {
        var cost = Shop.BaseCost * Balance.BaseCost * Season.Multiplier;   // generated named accessors
        // ...
    }
}
```

Generator emits one named typed accessor per entry, `protected {TConfig} {Name}`, resolved by
type (`Context.GetServiceConfig<TConfig>()`) — reordering the attributes is safe.

**One pool per entity.** An entity's configs are the union of the `[ServiceConfig]` types of
every service on its state: `Context.Configs` on the server; on the client, one
`EntityConfigSet` per subscribed entity, materialized at subscribe and shared by all its API
clients and foreign-service replays (a client holding only one service's API replays a
sibling's broadcast under the sibling's config).

**Wire shape:** config versions travel as `List<ConfigVersionEntry>` = `(TypeKey, Version)`,
`TypeKey` = FNV-1a 64 over the runtime `Type.FullName` (`ConfigTypeKey.Of`). Lookups are by key;
order carries no meaning; unknown types are ignored. Covers `MetaOperation.ExecutedConfigVersions`,
the `CallResponse<T>` family, `SubscribeResponse` / `SessionConnectResponse`'s `ConfigVersions`.

**Per config type, uniformly:**
- **Pins** — `GetCachedServiceConfigsForClient`/`GetCachedServiceConfigVersionsForClient`
  check `TryGetConfigPin` first (set by the generated `EstablishConfigPinsFromClientVersion`).
- **Version hook** — unpinned Private/Shared resolution and pin establishment pass the client's
  branch through `IConfigVersionResolver.ResolveVersion(configTypeName, stateTypeName, entityId, defaultVersion)`.
- **`[EntityScope(Global)]` substitution** — every config resolves under
  `IConfigVersionResolver.CurrentClientVersion`; the hook is not called.
- **`[MetaStateVersion(N, "M.m", typeof(TConfig))]`** — type required (`#error` otherwise); may name a
  gate-only config no service binds (its provider is still registered/catalogued).
  `GetSchemaFloorServiceConfigsForClient` (+ `WarmSchemaFloorConfigsAsync`) feed `[NoMigrate]` calls;
  `IsClientConfigCompatible(callerClientVersion, out requirement)` / `ComputeSchemaCapForClient`
  fold every declared type into the AND-gate; a rejection carries
  `FeatureRequirement.MinRequiredVersion = "{ConfigType} >= {M.m}"`.
- **`[MetaConfigStructureBoundary]`** — `ServerMethodEntry.ConfigTypeFullNames` + per-type pinned
  (`ResolveEffectiveServiceConfigVersions`) vs client-natural (`ResolveClientServiceConfigVersions`)
  versions; only services binding the triggered config are force-patched.
- **Replay under executed versions** — `EntityConfigSet.ForExecuted(entries)`: the instance at the
  executed version. On arrival, `ClientDispatcher.ExecutedConfigsPrefetch`
  (→ `MetaServiceResolver.PrefetchExecutedConfigs` → `EntityConfigSet.Prefetch`) starts missing
  downloads, and `OrderedDispatcher` holds delivery at that response until they finish. Only a failed
  download falls back to the session instance (logged).
- **Refreshed subscriptions** re-materialize the pool in place.
- **Cross-entity propagation** — `ICrossEntityResolver.PrepareTargetContext` feeds the generated
  `LocalEntityCaller`'s `CrossOptimisticMetaContext` (configs, randoms, siblings).
- **Multi-config sibling resolution** — the generated accessor has a settable backing field;
  `Get{Iface}SiblingAsync()` resolves each sibling's own declared entries independently and pins
  them to that instance's field, without touching the caller's shared `Context`.

### Per-Client Config Branches & State Migration

> **Added in 0.19.0**: route each connecting client to its own config branch and migrate entity state schema gradually as live config advances. Without this, a 1.x client connecting after the server published 2.0 either gets locked out or sees a state shape it can't reason about.

**Three attributes drive the system. Use them together.**

#### `[MetaConfigVersion]` — client → config routing (on the config class)

```csharp
[MetaConfig]
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]   // 1.x clients → 1.x configs
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]   // 2.x clients → 2.x configs
public partial class GameConfig { … }
```

**Pattern grammar** (`Major.Minor.Patch`):
- `N` — exact (Client and Config)
- `N+` — Client: N or higher. Config, patch only: the latest published patch, at least N
- `x` — Client: any. Config: the client's value in that position (`1.x.*` → `1.x.*` routes 1.5.0 → 1.5 and 1.6.2 → 1.6 with one rule)
- `*` — Client: any. Config, patch only: the latest published patch
- omitted component — Client: any (`"1.2"` = `"1.2.*"`); Config: 0 (`"1.2"` = `"1.2.0"`)

The most specific Client pattern wins, compared position by position from Major (literal > range, higher minimum first > any); declaration order does not matter. A duplicate Client pattern or a malformed component is a build error (`SMCFG001` / `SMCFG002`) and throws at runtime. "Latest published patch" goes through `IMetaConfigProvider.ResolveLatestMatching(major, minor, minPatch)`.

#### `[MetaStateVersion]` — schema migration breakpoints (on the state class)

```csharp
[SharedState]
[MetaStateVersion(2, "2.0", typeof(GameConfig))]   // schema 2 needs GameConfig >= 2.0
[MetaStateVersion(3, "3.0", typeof(GameConfig))]   // schema 3 needs GameConfig >= 3.0
public partial class ProfileState : ISharedState { … }
```

Multiple `[MetaStateVersion(N, ...)]` with the same `N` form an **AND gate** (e.g. schema 3 needs `GameConfig >= 3.1` AND `SeasonConfig >= 1.4`).

A fresh entity gets one `[MetaInit]` call targeting the highest schema its client allows; a persisted entity gets one call per unprocessed step in order. Thresholds gate which schema a client may reach — every call runs under the triggering client's configs, not the threshold version.

#### `[NoMigrate]` and `[MinStateVersion(N)]` — per-method control

```csharp
[MetaMethod(Mode = ExecutionMode.Server)]
[NoMigrate]
void DepositGift(GiftItem item);              // skip lazy migration; gated configs at the schema floor

[MetaMethod(Mode = ExecutionMode.Server)]
[MinStateVersion(2)]
void UseSeasonalAbility(int abilityId);       // never runs below schema 2
```

- **`[NoMigrate]`** — method skips lazy migration entirely; each config a `[MetaStateVersion]` gate names runs at the highest branch not requiring migration past the entity's schema (the caller's own if it is below the next threshold, else the newest published below it via `TryResolveLatestBelow`, else the latest patch of the current threshold branch); other configs at the caller's usual version. Use for methods that work on any schema. An ordinary gift does not need it: a call of another player never migrates an entity past its owner's version. Method body must be schema-tolerant.
- **`[MinStateVersion(N)]`** — the method never runs below schema N. If the version the entity runs under does not reach N, the call is refused (`MetaStateVersionException`) and nothing changes; a shared entity with nobody subscribed migrates to the server's current version instead. Admin code: `GetServerApi<IService>(id, allowForcedMigration: true)` migrates anyway.

#### When migration runs

| Entry point | Cap source |
|---|---|
| Subscribe, reclaim, RPC, query, server call | `ComputeSchemaCapForClient(version the entity runs under)` — see "Which client version an entity runs under" |
| `OnActivateAsync` | **not driven by activation** — only loads persisted state |
| `IEntityGrain.ForceMigrateToFloorAsync(floor, evenWithSubscribers)` | admin: migrates under the floor version's configs; skipped with live subscribers unless forced (then their subscriptions and pins are revoked, `ISessionManagerReference.NotifySubscriptionRevokedAsync` → `SubscriptionLostNotice`, and each client re-subscribes through the full checks) |

A 1.x client subscribing to a fresh entity gets schema 1 (base init only). When its owner updates to 2.x it migrates to schema 2; nobody else migrates it before. Calls to other entities carry the originating client's version, but the target uses it only when it has none of its own.

For steps declared `[MetaStateVersion(..., Breaking = true)]`, the per-entity `IsClientConfigCompatible` gate rejects subscribes from clients whose resolved config branch can't satisfy the entity's persisted schema (`IncompatibleFeatureException`, `FeatureKind = "State"`). Non-breaking steps let old clients in. `[MetaStateVersion]` with no `[MetaInit]` on any service of the state is a build error.

#### `MaxClientVersion` + downgrade tracking

`MetaTransportOptions.MaxClientVersion` bounds the supported client range. `IPlayerVersionGrain` records the highest version a player has connected with — subsequent connects with a lower major or minor version are rejected (a lower patch is not).

```csharp
builder.Services.AddSingleton(new MetaTransportOptions
{
    ServerVersion    = "2.0.0",
    MinClientVersion = "1.1.0",
    MaxClientVersion = "2.0.*",
    RequireAuthentication = true,
});
```

### Entity Scope (`[EntityScope]`) — 0.21.0+

Declares the sharing model of an entity on its state class. The framework derives subscribe rules, runtime config-version pinning, and dispatch behaviour from this single attribute. Default (no attribute) = `Private`.

```csharp
[SharedState]
[EntityScope(EntityScope.Private)]   // default — owner only
public partial class PlayerProfile : ISharedState { … }

[SharedState]
[EntityScope(EntityScope.Shared)]    // clan, chat, PvP match, party, raid
public partial class Clan : ISharedState { … }

[SharedState]
[EntityScope(EntityScope.Global)]    // leaderboard, world event
public partial class Leaderboard : ISharedState { … }
```

| Scope | Subscribers | Config-version pin | Per-call config | Optimistic / CrossOptimistic |
|---|---|---|---|---|
| `Private` | The owner, and whoever the access policy lets in | The owner's version, whoever subscribes first; dropped when the last subscriber leaves or on deactivation | From pin | Safe |
| `Shared` | Any number (a joiner below a `[MetaConfigStructureBoundary]` the pin is past is force-patched) | The lowest allowed version among the subscribers, at most the server's current one | From pin | Safe |
| `Global` | Open subscribe gated on `IsClientConfigCompatible` | **Never pinned** — resolved fresh from `IConfigVersionResolver.CurrentClientVersion` on every call (with configs, throws if not configured) | Always under `CurrentClientVersion`-resolved version | **Not safe** for config-reading bodies — use `Server` / `ServerPatch` / `ServerReplace` / `Query` / `Signal` / `LocalQuery`. Build error `SHMETA_OPT_GLOBAL` on `Optimistic`/`CrossOptimistic` (incl. default mode) when the service declares a config; opt out per method with `[MetaMethod(AllowOptimisticOnGlobal = true)]` |

`Global` does not wait for clients: a `Breaking` step shuts out everybody who has not updated as soon as the server moves. Clans and chats belong to `Shared`.

#### Which client version an entity runs under

Decides the config branch and how far the state migrates (irreversible). The entity decides, not the caller:

- **Entity with an owner** — the owner's client version (`IPlayerVersionGrain` when they are not the caller); the server's current one when it is retired or the owner never connected. Visitors, gifts, queries and server code never migrate it further. The owner joining with a new version moves the open session.
- **`Shared`** — while somebody is subscribed, the lowest allowed version among them; moves up at once when nobody holds it any more. With nobody there, a call runs under the version it last ran under, or the server's current one when that is retired. Never past the server's current version.
- **`Global`** — the server's current version.

Retired = below the minimum client version, which the silos have to know (`IVersionPolicyGrain`). Current = `IConfigVersionResolver.CurrentClientVersion`. Only major and minor count.

Owner: the entity id for `OwnerOnly` / `UserOwned`. A `Private` state with ids of its own names the owner in one service implementation:

```csharp
public string? GetOwnerPlayerId() => State.OwnerId;   // null or "" = no owner yet
```

When an open session moves, its subscribers are dropped and subscribe again on their own; a client that cannot read the new state gets `IncompatibleFeatureException` ("update the client").

**Admin force-migrate (0.21.0+):** drop support for an old config branch by sweeping entity IDs (from your player DB / storage) and calling `entityGrain.ForceMigrateToFloorAsync("3.0.0")` on each. Runs the full `[MetaStateVersion]` migration ladder up to the floor's required schema, every step under the floor version's configs, and persists; returns `ForceMigrateOutcome`. An entity with live subscribers is skipped (`SkippedActiveSubscribers`) — retry later, or pass `evenWithSubscribers: true` when the old schema must not stay live (an exploit): their subscriptions are then revoked, and each client re-subscribes — getting the migrated state with the new schema's configs, or a refusal when a `Breaking` step excludes its version.

### `IConfigVersionResolver` (0.21.0+)

Required in DI by a state with configs that is `[EntityScope(EntityScope.Global)]`, or that the server itself calls when no client version is known (no pin, no known owner); a state without configs, its own or of a `[StatelessMetaService]` it uses, needs none:

```csharp
public class MyResolver : IConfigVersionResolver
{
    public string CurrentClientVersion => "2.0.0";   // default for server-internal callers + Global entities
    // Per config type, Private/Shared only (never Global); must be deterministic per entity.
    public MetaConfigVersion ResolveVersion(string configTypeName, string stateTypeName, string entityId, MetaConfigVersion defaultVersion)
        => defaultVersion;                            // override for A/B tests / staged rollouts
}
services.AddSingleton<IConfigVersionResolver>(new MyResolver());
```

### Context Properties

Inside `[MetaServiceImpl]` classes, the source generator injects:

```csharp
public MetaContext<TState> Context { get; set; }  // Full context
public TState State => Context.State;              // Shortcut to state
public string CallerId => Context.CallerId;        // Who called this method
// Per [ServiceConfig(typeof(GameConfig), "Config")] on the interface:
protected GameConfig Config { get; }
```

Available via Context:
- `Context.Random` — optimistic deterministic random (xoshiro128**)
- `Context.ServerRandom` — server-only random (null on client in Optimistic mode)
- `Context.ServerTimeTicks` — synchronized UTC ticks; in client UI code (countdowns) read `MetaClient.ServerTimeTicks`
- `Context.IsServer` — true while the server runs the method, false on the client
- `Context.EntityId` — current entity ID
- `Context.Configs` / `Context.ConfigVersions` — every config of the state and its resolved version; read them through the generated `[ServiceConfig]` accessors (`Context.GetServiceConfig<TConfig>()`)
- `Context.Version` — current state schema version (during a migration step, the source version of the step) — 0.19.0+
- `Context.CallerClientVersion` — originating client app version; propagated across cross-entity boundaries — 0.19.0+

### Async Rules

- Service interface methods can be `void`, return a value, or return `Task`/`Task<T>` for CrossOptimistic
- Service implementations are synchronous (modify state directly)
- Server-side provider methods (`HandleCallAsync`) are always async

---

## Cross-Entity Calls

Declare the target service as a dependency in `[MetaServiceImpl]` — the source generator
injects a typed `GetI{Service}(entityId)` method into the service's partial class. **This
is the only supported way to call another entity from a meta method.**

```csharp
[MetaServiceImpl(typeof(IExpeditionService), typeof(ExpeditionState), typeof(IProfileService))]
public partial class ExpeditionService : IExpeditionService
{
    // Generator injects: GetIProfileService(string entityId) into this partial class.

    public async Task<MoveResult> Move(int dx, int dy)
    {
        var profile = GetIProfileService(State.ProfileEntityId!);
        bool spent = await profile.SpendEnergyAsync(Config.MoveCost);
        if (!spent) return MoveResult.NoEnergy;
        // ...
    }
}
```

**On server:** `MetaProviderBase.EntityCallHandler` resolves target grain, calls `HandleCallFromEntityAsync`. Target entity executes, broadcasts to ITS subscribers, returns result.

**Query targets are read-only:** calling a `[MetaMethod(Mode = ExecutionMode.Query)]` method through `GetI{Service}(id)` routes to `HandleQueryFromEntityAsync` instead — the target does not advance its sequence, broadcast or persist. The result is recorded into the caller's replay as usual. No client access policy or `[RequirePermission]` check (server-internal call); whatever the query returns reaches every subscriber of the caller. Prefer this over `Context.GetState<T>` when a projection is enough — `GetState` records the whole target state into the caller's replay.

**Cycles:** entity grains run one call at a time, so A → B → A cannot complete. Cross-entity calls carry `RpcCall.CallChain` and a call into an entity waiting up the chain throws `CrossEntityCycleException` at once. The chain also passes through server code: a generated `ServerApi` called from inside an entity call (e.g. from a `[ServerMetaService]`) carries the running call's chain (`CrossEntityCallScope`) and refuses a call back into a waiting entity, including its own.

**On client (CrossOptimistic):** Uses `CrossOptimisticMetaContext<TState>` for local execution on cached target state — with the target's `EntityId`, configs, optimistic / named randoms and siblings, the caller's `CallerId`. Target containers raise `OnMutated` after the local execution (the server leaves the caller out of the targets' broadcasts). Results are collected per call in `MetaContext.CrossEntityResults`.

**Broadcast Suppression:** When Entity A calls Entity B, SessionManager prevents duplicate broadcasts for players subscribed to both.

> **Do not use `Context.GetEntityApi<T>(id)`.** That method no longer exists on `MetaContext` (removed in 0.12.4). Cross-entity access goes strictly through declared dependencies and the generated `GetI{Service}` accessor — the typed name makes the dependency explicit in `[MetaServiceImpl]`, which is required for the generator to wire up real/replay/cross-optimistic routing.

### Sibling-Service Calls (0.20.0)

A "sibling" is another `[MetaServiceImpl]` hosted on the same `TState` — both impls live in the same entity grain. Sibling calls dispatch in-process (typed C# call, no serialization, no grain RPC). Both implicit and explicit getters are available; the implicit one fixes the gift-to-self deadlock that pre-0.20.0 versions had.

```csharp
// Implicit — same getter as cross-entity, but with self-detect
public async Task SendGift(string targetEntityId, int itemId) {
    // Self-id → in-process sibling call. Other id → real cross-grain RPC. Same code.
    await GetIInventoryService(targetEntityId).GrantItemAsync(itemId);
}

// Explicit — typed sibling on this entity, returns the original interface
public async Task ApplyDailyBonus() {
    var inv = await GetIInventoryServiceSiblingAsync();  // resolves typed Config async
    inv.GrantItem("daily_bonus", 1);
}
```

**Preserved across sibling boundary:** state, randoms, `PatchWrapper`, `ChangeTracker`, by-reference args.
**Not preserved:** `[Transformer]` Box/Unbox (serialization-boundary concern, skipped on in-process call), implicit rollback on exception (sibling shares outer's mutation pipeline).
**Multi-config siblings:** different `[MetaConfig]` types on the same state are supported via `Get{Iface}SiblingAsync()`. The async getter resolves each service's `[ServiceConfig]` entries through their own `IMetaConfigProvider<TConfig>`. Direct dispatch works too: every config of the state is in `Context.Configs`.
**Required:** every dep declared in `[MetaServiceImpl(..., typeof(IDep))]` MUST carry `[MetaService(StateType = typeof(...))]` on the dep interface — generator emits `#error` if missing.
**Hiding sibling-only / cross-entity-only methods from clients:** add `[MetaMethod(..., GenerateClientApi = false)]`. 0.20.0 enforces this server-side: forged client RPCs (modified clients crafting packets that bypass the un-generated API) are rejected at `EntityGrain.HandleCallAsync` / `HandleQueryAsync` / `HandleSignalAsync` (the generated dispatcher throws `MetaNotClientCallableException`). `HandleCallFromEntityAsync` (cross-entity) and sibling-bypass paths are server-internal and remain available.

### Read-Only State Access

Read another entity's state without calling a method on it:

```csharp
var otherState = await Context.GetState<ShardState>("shard_north");
if (otherState != null)
{
    var borderTiles = otherState.SouthBorder;
}
```

- System method on `MetaContext` — no dependency injection needed
- Server: calls `[AlwaysInterleave]` grain method (deadlock-safe), records bytes for replay
- Client: reads pre-recorded bytes from replay payload (deterministic)
- Returns `null` if entity type is unknown
- Not supported in `CrossOptimistic` mode

---

## Server-Only Services (`[ServerMetaService]`)

Bridge to the server-only world: non-deterministic sources (RNG, wall clock, external HTTP), Orleans grain-to-grain calls (lobby, matchmaker, map allocator). **Not** an entity — no `[SharedState]`, no subscribe, no wire API, no dispatcher. The server executes the real call, the Recorder writes the return value into the replay payload, the client-side Replayer reads it back during replay instead of re-executing.

### Pattern (mandatory shape)

```csharp
// Shared — interface
[ServerMetaService]
public interface IMapManager
{
    Task<string> RequestMap(MapRequest request);
}

// Server project — plain POCO, NO [MetaServiceImpl]
public class MapManager : IMapManager
{
    private readonly IGrainFactory _grainFactory;
    public MapManager(IGrainFactory gf) => _grainFactory = gf;
    public Task<string> RequestMap(MapRequest r) =>
        _grainFactory.GetGrain<IMapAllocatorGrain>(0).AllocateAsync(r);
}

// Server DI
services.AddTransient<IMapManager, MapManager>();

// Consumer — declare as dependency
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(IMapManager))]
public partial class ProfileService : IProfileService
{
    public async Task<string> JoinMap(JoinMapRequest r)
    {
        var mapId = await MapManager.RequestMap(new MapRequest { ... });   // generated property on the impl
        State.CurrentMapId = mapId;
        return mapId;
    }
}
```

Generic methods (with `where` constraints) and `in`/`ref`/`out`/`ref struct` parameters are supported on `[ServerMetaService]` interfaces. When `SharedMeta.Inspector` is attached, `{Iface}Recorder` automatically reports calls through `IServerRecordContext.ServerServiceTap` (`callKind: "server_service"`) and propagates `MetaCallContext` / `TraceParent` into downstream `{Service}ServerApi` calls; when capture is off, the fast path allocates nothing.

### `[ServerMetaService]` vs `[MetaService]` — when to pick which

| Question                                | `[MetaService]` | `[ServerMetaService]` |
|-----------------------------------------|-----------------|-----------------------|
| Has its own `[SharedState]`?            | Yes             | No                    |
| Client can subscribe / receive broadcasts? | Yes          | No                    |
| Client-callable over the wire?          | Yes             | No                    |
| Impl class has `[MetaServiceImpl]`?     | Yes (required)  | No (plain class)      |
| How is it consumed from a meta method?  | Declared as dependency in `[MetaServiceImpl(..., typeof(IT))]`; used as `GetIT(entityId)` | Declared as dependency in `[MetaServiceImpl(..., typeof(IBridge))]`; used as the generated property `Bridge` |
| Generated code                          | `{Iface}Dispatcher.g.cs` + `{Iface}ApiClient.g.cs` | `{Iface}Recorder.g.cs` + `{Iface}Replayer.g.cs` |

### Anti-pattern — DO NOT DO THIS

```csharp
// ❌ Category error — the generator emits a #error naming the class
[ServerMetaService]
public interface IMapManager { ... }

[MetaServiceImpl(typeof(IMapManager), typeof(MapManagerState))]  // wrong
public class MapManager : IMapManager { ... }
```

`[ServerMetaService]` says "no state, no dispatcher, bridge only". `[MetaServiceImpl(..., stateType)]` says "state-ful entity service". Pick one:
- **Bridge**: drop `[MetaServiceImpl]`, make impl a plain class, persist real state in Orleans grains
- **Entity**: drop `[ServerMetaService]`, switch interface to `[MetaService(StateType = ..., AccessPolicy = ...)]` (mind that clients can then call it directly — choose access policy)

### Checklist for `[ServerMetaService]`

- [ ] Return value is authoritative on the server
- [ ] No client subscribe / broadcast needed
- [ ] No `[SharedState]` representing this service's data
- [ ] Impl is a plain POCO in server DI
- [ ] All callers use `Mode = Server` (Recorder output is only populated on server execution)

Call-order contract: replay is positional. Callers must make the same sequence of bridge calls on both sides — generally automatic for deterministic method bodies, but avoid non-deterministic branching (e.g. `DateTime.Now`) before bridge calls.

---

## Stateless Meta Services (`[StatelessMetaService]`) — 0.33.0+

A service with **no entity, no state** whose resolution requires only materializing a linked `[MetaConfig]` — e.g. a pricing/formula service backed by a balance config. Different from `[ServerMetaService]`: a stateless service IS client-callable (via two paths below), just never entity-bound.

### Pattern

```csharp
[MetaConfig]
public class ShopConfig { public int BaseCost { get; set; } = 42; }

[StatelessMetaService(typeof(ShopConfig))]
public interface IPricingService
{
    int ComputeCost(int quantity);
}

// Impl gets ONLY a typed Config property — no Context, no Random, no ServerTimeTicks,
// no dependencies. Pure function of (Config, method args) by design.
[StatelessMetaServiceImpl(typeof(IPricingService))]
public partial class PricingService : IPricingService
{
    public int ComputeCost(int quantity) => Config.BaseCost * quantity;
}
```

### Path 1 — resolve from inside any `[MetaServiceImpl]` (sibling-like)

> **Does not work in the usual project layout yet.** The accessor is compiled into the shared
> assembly, which cannot reference the server packages, and throws `NotSupportedException` in every
> mode. It has a real body only when the shared assembly itself references `SharedMeta.Server.Core`
> and defines `SHAREDMETA_SERVER`, and then only for `ServerPatch` / `ServerReplace`: a client replays
> the body of a `Server` method and has no config to give it.

Declare the config on the calling service instead and create the implementation yourself. This works in
every mode, and the config follows the entity's version like any other:

```csharp
[MetaService(StateType = typeof(ShopState))]
[ServiceConfig(typeof(ShopConfig), "Shop")]
public interface IShopService : IMetaService { ... }

public partial class ShopServiceImpl : IShopService
{
    public void Buy(int itemId, int qty)
    {
        int cost = new PricingService { Config = Shop }.ComputeCost(qty);
        // ...
    }
}
```

With such a shared assembly, declare the service as a dependency; the generator emits `GetIPricingServiceAsync()`:

```csharp
[MetaServiceImpl(typeof(IShopService), typeof(ShopState), typeof(IPricingService))]
public partial class ShopServiceImpl : IShopService
{
    [MetaMethod(Mode = ExecutionMode.ServerPatch)]
    public async Task Buy(int itemId, int qty)
    {
        var pricing = await GetIPricingServiceAsync();  // resolves Config only, no entity involved
        int cost = pricing.ComputeCost(qty);
        // ...
    }
}
```

### Path 2 — resolve directly from `MetaClient`, no entity subscribe

```csharp
IPricingService pricing = await client.GetIPricingServiceAsync();
int cost = pricing.ComputeCost(qty);
```

No entity to pin a `MetaConfigVersion` from, so this path resolves the version via a lightweight non-entity RPC (`IConnection.ResolveStatelessConfigVersionAsync`, mirrors `GetConfigDownloadUrlAsync`), then materializes it through the registered `IClientMetaConfigProvider<TConfig>` (same Static/Downloading/Composite providers as everything else). Requires the host to opt in server-side:

```csharp
// ASP.NET DI — pairs with app.MapMetaConfigDownload() / AddMetaConfigPublicUrl
builder.Services.AddGeneratedStatelessConfigVersionSource();
```

All bundled transports implement it (0.56.0+; before, only .NET HTTP polling did). `InProcessServer` takes the source as its `configVersionSource` constructor argument. Custom transports: derive from `MetaHubConnection` (offer the server's methods as an `IMetaHub`) or, for HTTP polling, from `LongPollingConnection` (implement `SendAsync`); one that implements `IConnection` directly throws `NotSupportedException` until it adds the method.

### Checklist for `[StatelessMetaService]`

- [ ] No `[SharedState]`, no entity, no subscribe
- [ ] Impl class is `partial` and carries `[StatelessMetaServiceImpl(typeof(IThing))]`
- [ ] Interface carries `[StatelessMetaService(typeof(TConfig))]` — ConfigType is required
- [ ] Inside a `[MetaServiceImpl]`: the config is declared with `[ServiceConfig]` and the implementation created with it (see Path 1)
- [ ] For Path 2, host called `services.AddGeneratedStatelessConfigVersionSource()` and registered an `IClientMetaConfigProvider<TConfig>` client-side

---

## Triggers & Subscribers

### Triggers

Auto-execute a method after another method completes, if a condition is true:

```csharp
[MetaService(StateType = typeof(GameState))]
public interface ICardGameService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    void Defend(Card card);

    [Trigger(On = "Defend", Condition = "ShouldAutoEndAttack")]
    void OnDefendComplete();
}

public partial class CardGameServiceImpl : ICardGameService
{
    public void Defend(Card card) { /* ... */ }

    public bool ShouldAutoEndAttack() => State.AllPlayersDefended;

    public void OnDefendComplete()
    {
        State.Phase = GamePhase.NextTurn;
    }
}
```

Triggers execute server-side as nested operations within the parent call.

### Framework Contracts (Lobby / Matchmaking)

`ILobbyListener` is an ordinary interface — nothing about it is special-cased by the
dispatcher. Wire it up in two places:

```csharp
// 1. Inherit on the service interface — dispatch and the generated APIs are typed on this.
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService, ILobbyListener { }

// 2. [MetaMethod] on the implementation. The declarations live in the framework assembly and
//    carry no syntax here, so the attribute has to sit on the impl — that is what assigns a
//    method id, emits the dispatcher case and enables client-side replay.
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState))]
public partial class ProfileService : IProfileService
{
    [MetaMethod(Alias = "OnMatchFound", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    public void OnMatchFound(MatchFoundEvent e) => State.CurrentGameId = e.MatchId;
}
```

`GenerateClientApi = false` makes them server-originated only — no client API, and the dispatcher
rejects a client packet carrying their id.

`ILobbyListener` carries `[MetaServiceContract]`, so the generator emits the awaitable mirror
`ILobbyListenerServerApi` into the contract's assembly — that is how `LobbyGrain` calls a
service it cannot name:

```csharp
// entity id is an argument, so one injected instance serves every target
public LobbyGrain(ILogger<LobbyGrain> logger, ILobbyListenerServerApi? players = null) { ... }
await _players.OnMatchFoundAsync(entityId, evt);
```

The implementation is generated into the assembly of the service that inherits the contract and
registered in DI (declare it nullable — a game need not use it). Delivery is a normal dispatch
(state, broadcast, persistence, replay) and works on a cold entity — an offline player finds the
result waiting on next subscribe.

### Client Method Subscriptions

Subscribe to specific methods being replayed from broadcasts through the generated API client
(the method declares `ReplayEvents = ReplayEvents.After`):

```csharp
profileApi.OnMatchFound_Replayed += e => Console.WriteLine($"Match found: {e.MatchId}");
```

**Typed replay events** — `[MetaMethod(ReplayEvents = ...)]` puts the hook on the generated
API client with the method's own argument types; it is the only replay subscription
(`OnMethodReplayed` was removed). Opt-in per method (default `None`): each declared
event costs a delegate field, and on a large service almost none are subscribed.

```csharp
[MetaMethod(ReplayEvents = ReplayEvents.Both)]      // None | Before | After | Both
void Buy(int itemId);

shop.OnBuy_Replaying += id => _before = state.Coins;   // pre-change state
shop.OnBuy_Replayed  += id => Tween(_before, state.Coins);
```

- `Before` → `On{Method}_Replaying`, `After` → `On{Method}_Replayed`. A method already starting
  with `On` keeps its name (`OnMatchFound_Replayed`). Signature: `Action` / `Action<T>` /
  `Action<(T1, T2)>` by parameter count.
- Both fire on **every** broadcast of the method, `ServerPatch` / `ServerReplace` included, where
  no local body ran. `Before` is raised from `INetwork.OnBroadcastPre`, ahead of every
  state-application path, so pre-change state holds in all modes.
- `GenerateClientApi = false` methods still get events. `Query` / `LocalQuery` / `Signal` never
  do — they cannot reach the replay path.
- Observation only, never shared logic — a handler cannot desync. A throwing `_Replaying` handler
  is logged, not propagated.
- **Breaking in 0.41.0:** `_Replayed` used to be generated for every method, and `[Subscribe]`
  (never wired to anything) is deleted. Annotate the method to restore a subscription.

---

---

## Permissions (`[RequirePermission]`)

Account-level entitlements gating a method — cheats, admin, support. **Not** in-game roles (clan
leader, party host): those live in entity state and are checked in the body, where both sides evaluate
them identically and replay reproduces them.

```csharp
[assembly: DeclaredPermissions("Cheat", "Admin", "Support")]   // optional; validates names at build

[MetaMethod(Mode = ExecutionMode.Server)]
[RequirePermission("Cheat")]                 // on an interface = every method it declares
void GrantGold(int amount);

[RequirePermission("Admin", "Support")]      // any one of them admits the call
void ResetProgress();
```

**Server (authoritative):** generated provider override checks before args are deserialized and
before the body — a refused call mutated nothing. The caller's set is resolved at SessionConnect and
stamped by the handler onto every `RpcCall.CallerPermissions` (server-set, like `CallerId` — a forged
packet cannot grant itself anything), so the gate is a string comparison with no store read. A grant
or revocation mid-session is pushed and refreshes both the connection's stamped set and the client's;
a lost push leaves that session on its old rights until it reconnects (logged as an error).
Cross-entity / server-originated calls are not gated (no player, already trusted). A denied `Signal`
is logged and dropped.

**Store:** `IPlayerEntitlements` (server DI) — `GetAsync` / `GrantAsync` / `RevokeAsync` / `SetAsync`,
grain-backed default registered by `ConfigureMeta`; register your own before it to substitute. There
is no API for shared game logic to grant — by design, or `Cheat` would be reachable through any bug
in any service.

**Client:** set arrives on connect as `client.Dispatcher.Permissions`; generated methods refuse
locally with `MetaPermissionDeniedException` when it is known and holds none of the names (unknown =
pass through, server decides). `Dispatcher.PermissionsChanged` fires when the server pushes a change
mid-session — refresh gated UI there.

**Composes with `EntityAccessPolicy`:** that gates subscription by membership, this gates a method by
entitlement. Different questions.

## Push-Based Change Tracking

Push-based change tracking for UI binding. Client-only — `ChangeTracker` is null on server (zero overhead).

**Tracked fields** — add `[Tracked]` to private backing fields:
```csharp
[MemoryPackable]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0), MemoryPackInclude, Tracked] private int _gold;
    [Key(1), MemoryPackOrder(1), MemoryPackInclude, Tracked] private int _health = 100;
}
// Generator creates: public int Gold { get; set; } with tracking setter
// No formatter registration needed — backing field serializes directly as T
// MessagePack: use [MessagePackObject(true)] (AllowPrivate) when class has [Tracked] fields
```

Generated: `TrackingProperty` enum, `TrackedGameState` static subscription class, partial class with tracking properties.

**Subscribing to changes:**
```csharp
TrackedGameState.Register();  // once at startup
TrackedGameState.OnChanged += args =>
{
    var leaf = args.FindLeaf((int)TrackingProperty.GameState_Health);
    if (leaf != null) healthBar.value = leaf.Value.NewValue.IntValue;
};
```

**How it works:** `ChangeTracker.Activate()` → generated property setters call `RecordFieldChange` → `FlushAndNotify()` walks tree, notifies subscribers, returns pooled list. Changes stored as `ChangeNode` structs in pooled flat list (tree via `FirstChildIndex` / `NextSiblingIndex` links, so interleaved roots stay separate). A field written several times in one call has one leaf: `OldValue` before the call, `NewValue` after the last write. The tracker is detached before subscribers run (restoring an outer tracker), a throwing subscriber is logged and the others still run. `ChangeValue` avoids boxing for int/long/float/double/bool/string.

**OnStateMutated event:** Generated API clients fire `OnStateMutated` after every state mutation (Optimistic / CrossOptimistic / Server / ServerPatch / ServerReplace local execution, incoming broadcasts including foreign-service ones, subscriber events, reconnect). Sourced from `EntityStateContainer.OnMutated` since 0.14.0 — fires on every API client subscribed to the entity in lock-step. Use as a push-based "state changed" signal: `api.OnStateMutated += () => UpdateUI(api.State);`. For polling, see `MutationCount`. Optimistic / CrossOptimistic calls raise `[Tracked]` events and `OnStateMutated` (once per call) after the body and triggers have run and the call is sent, so a handler may call the service again without changing the order on the server (guard against endless recursion). A throwing handler is logged and does not fail the call.

**MutationCount property (0.13.1+, redesigned 0.14.0):** Generated API clients expose `int MutationCount` — local counter bumped on every state-mutating op (Optimistic, CrossOptimistic, Server, ServerPatch, ServerReplace, broadcast, subscriber-event broadcast, reconnect). **Shared per entity since 0.14.0** — every API client on the same entity returns the same value, sourced from `EntityStateContainer<TState>.MutationCount`. Polling: `if (api.MutationCount != lastSeen) { lastSeen = api.MutationCount; Invalidate(); }`. For polling without an ApiClient: `resolver.GetStateContainer<TState>(entityId)`.

**Multi-service-on-entity (0.14.0+):** Multiple `[MetaService]` interfaces can target the same `ISharedState`. All API clients on an entity share one `EntityStateContainer<TState>` — `apiInventory.State` and `apiShop.State` are the same instance, even after `ServerReplace` swaps the wholesale state. Foreign-service broadcasts (a method on a different service that targets the same state) update local state via the entity-level handler in `MetaServiceResolver` for ALL execution modes via three paths: **`ServerReplace`** → wholesale `IEntityStateContainer.ReplaceObject(newState)`; **`ServerPatch`** → `MetaServiceConfig.PatchApplier` wrapped in an active `ChangeTracker` so `[Tracked]` setters notify; **`Optimistic`/`Server`/`CrossOptimistic`** → `MetaServiceConfig.EntityReplayDispatcher` spins up the foreign service's impl class, sets up `ClientMetaContext` with replay context, activates `ChangeTracker`, runs the method, `FlushAndNotify`s. All paths bump `MutationCount` and fire `OnStateMutated`; ServerPatch and replay also fire `Tracked{State}.OnChanged`. **No matching ApiClient required on the receiver.** Caveat: methods that make cross-entity calls inside still need the matching service subscribed locally — entity-level dispatch doesn't chase cross-entity records.

**Service error handling:** Generated API clients catch exceptions during shared method execution at the framework level. On exception: (1) log via `MetaLog.Error`, (2) set `HasError = true` / `ErrorException`, (3) fire `OnServiceError` event, (4) re-throw. Subsequent calls throw `ServiceErrorStateException` until `ClearError()` or reconnect. Subscribe: `api.OnServiceError += (svc, ex) => Debug.LogError(ex);`

**Method throws on the server (0.43.0+):** an exception in meta code is a defect, not a rejection path — refuse with a return value (`SkipServerOnFalse`, result type). No rollback: the entity's resulting state (partial mutation included) and absolute random positions go to every subscriber under the call's sequence number via `INetwork.OnStateResync` (the caller gets it before its exception, replacing an Optimistic prediction). The failed call writes nothing to storage — the store keeps the pre-call state until the next successful call. Framework refusals (`MetaPermissionDeniedException`, `MetaNotClientCallableException`) change nothing, send nothing and consume no sequence number. Cost: each failure ships full state to all subscribers — don't let client input make a method throw (validate ids, return a result).

---

## Argument Transformers

Transform complex game objects into simple serializable types for RPC:

```csharp
// Simple transformer
[Transformer]
public class Vector3Transformer : IArgumentTransformer<Vector3, int[]>
{
    public int[] Box(Vector3 v) => new[] { v.X, v.Y, v.Z };
    public Vector3 Unbox(int[] a) => new Vector3(a[0], a[1], a[2]);
}

// State-aware transformer
[Transformer]
public class PlayerTransformer : IStateArgumentTransformer<Player, int, GameState>
{
    public int Box(Player player, GameState state) => player.Id;
    public Player Unbox(int id, GameState state) =>
        state.Players.FirstOrDefault(p => p.Id == id);
}

// Config-aware transformer — the config must be declared via [ServiceConfig] on every service
// whose method takes ItemDefinition (build error otherwise). Also IStateConfigArgumentTransformer.
[Transformer]
public class ItemDefTransformer : IConfigArgumentTransformer<ItemDefinition, string, ItemCatalog>
{
    public string Box(ItemDefinition item, ItemCatalog catalog) => item.Id;
    public ItemDefinition Unbox(string id, ItemCatalog catalog) => catalog.Items[id];
}
```

Server-originated calls box with the config of the meta call they run in: a cross-entity hop needs
the calling service to declare the config too; `GetServerApi` outside a meta call throws.

Usage in methods:
```csharp
// Auto — Vector3Transformer is discovered from the compilation
[MetaMethod]
void Step(Vector3 delta);

[MetaMethod]
void Move([Transform(typeof(Vector3Transformer))] Vector3 position);

[MetaMethod]
void RawMove([SkipTransform] Vector3 position); // No transformation
```

No registration call — the generator discovers `[Transformer]` classes at compile time and both
ends of the wire derive the same decision from the same compilation. A transformer must be visible
to the assembly declaring the `[MetaService]` interface, be a non-generic class with a public
parameterless constructor, and not carry `NoAutoRegister` or `UseResolver`.

A transformed argument travels as its boxed type in exactly one wire member. Before running the
method locally the client substitutes `Unbox(Box(arg))`, so the body sees the same object the
server will see — for a state-aware transformer, the one resolved out of local state. `LocalQuery`
and sibling-bypass never serialize, so transformers do not run there.

---

## Matchmaking (Lobby)

`LobbyGrain` is a singleton grain (per game mode) that manages matchmaking queues.

```csharp
// Server: services.AddSharedMetaLobby();
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(ILobbyRequester))]
public partial class ProfileService : IProfileService
{
    public async Task RequestMatch(int playerCount)
        => State.Searching = await LobbyRequester.RequestMatchAsync(
            new MatchRequest { GameMode = "duel", PlayerCount = playerCount, MaxWaitSeconds = 60 });
}
```

Reference `LobbyGrain`: arrival order per player count (closest `SkillRating` when given), `MaxWaitSeconds` → `OnMatchCancelled(Timeout)`, `OnMatchmakingUpdate` to the group; callbacks run after the request returns, never back into the caller; in-memory queue (kept active while anyone waits).

**Flow:**
1. Player calls `RequestMatch` → profile entity calls `LobbyGrain.RequestMatchAsync()`
2. `LobbyGrain` adds player to queue, checks for enough players
3. When match forms: awaits `_players.OnMatchFoundAsync(entityId, evt)` per player
4. That dispatches `OnMatchFound` on the profile entity, updating state with match info
5. All subscribers receive the match notification as a broadcast

**Client-side notification:**
```csharp
// OnMatchFound declares ReplayEvents = ReplayEvents.After
profileApi.OnMatchFound_Replayed += e => Console.WriteLine($"Match found! ID: {e.MatchId}");

await profileApi.RequestMatchAsync(2);
```

---

## Authentication & Access

### Entity Access Policy

```csharp
[MetaService(StateType = typeof(GameState), AccessPolicy = EntityAccessPolicy.Authorized)]
public interface IGameService : IMetaService { ... }
```

| Policy | Server Behavior | Client API |
|--------|----------------|------------|
| `Open` | Anyone can subscribe | `client.Get{ServiceName}Async(entityId)` |
| `OwnerOnly` | Only if entityId == playerId | `client.Get{ServiceName}Async(entityId)` |
| `UserOwned` | Only if entityId == playerId | `client.Get{ServiceName}Async()` (uses `PlayerId`) |
| `Authorized` | Custom `IsAuthorized(playerId)` on service impl | `client.Get{ServiceName}Async(entityId)` |

**UserOwned** generates no-arg convenience (`Get{ServiceName}Async()`, auto PlayerId); Open/Authorized/OwnerOnly generate the entityId-arg form (`Get{ServiceName}Async(entityId)`). Generic `GetServiceAsync<TApiClient>(entityId)` always works.

**`TryGetService` (0.29.3+) — synchronous, allocation-free hot-path accessor.** `GetServiceAsync` allocates a `Task` per call even when already subscribed. For frame-critical reads use `bool TryGetService<TApiClient>(entityId, out api)` (on resolver / `MetaClient`) — returns the cached client when the entity is subscribed AND the client was already created by a prior `GetServiceAsync`, else false (no subscribe, no throw, no alloc; hot path = lock + 2 dict lookups). Generated typed convenience mirrors `Get{Service}Async`: `TryGet{Service}(out api)` (UserOwned) / `TryGet{Service}(entityId, out api)` (others). Combine with a synchronous `LocalQuery` read (`{Method}Sync()`) for a zero-alloc per-frame path.

**`MetaRef<T>` (0.40.0+) — the handle to store; never cache an ApiClient.** `DisconnectAsync` and the supersede session restart (`ClearAllConnections`) dispose every ApiClient under the connection and drop it; nothing re-subscribes automatically, so a field or DI singleton holding the instance points at a disposed object. `MetaRef<T>` holds the key `(TApiClient, entityId)` and re-resolves per access — `Current` / `TryGet(out api)` are the alloc-free `TryGetService` path, `GetAsync()` is a `ValueTask<T>` that completes synchronously once subscribed. Build via `client.PlayerRef<TApi>()` (follows `PlayerId` across relogin) or `client.Ref<TApi>(entityId)`. Generated per-assembly `MetaRefs` container: one property per service — `MetaRef<T>` for UserOwned, `MetaRefFactory<T>` for the rest (`.For(entityId)` when the id arrives; allocates a handle per call, so hold it). **State on a loop:** `GetState<T>` throws when not subscribed — use `client.TryGetState<T>(entityId, out var s)` / `resolver.TryGetState` in anything polling per tick or per frame (an ECS barrier, a UI binding). A handle carries the client, not the state: `MetaRef<TApi>` does not know the entity's `TState`, so state access goes through the client. Host creates the client inside an async connect / replaces it on re-bootstrap → `new MetaRefs(() => svc.Client)`; the container registers before the client exists, handles report a miss until it does and follow the current one after. DI, preferred: `refs.Accept(IMetaRefVisitor)` — visits every service with its API client type as a real generic argument (`Visit<TApi>(MetaRef<TApi>)` / `Visit<TApi>(MetaRefFactory<TApi>)`), so a container binder is two methods with no `Type` and no `object`. Fallback for containers that only resolve lazily by type: `refs.TryGet(Type, out object)` (declines unknown/null instead of throwing) and `refs.All`. Handles are pre-built and type-indexed, so no `MakeGenericType` — AOT-safe. Composition root names no service, and adding one needs no registration change. `client.ConnectionInvalidated += (entityId, stateType) => …` fires after a connection is dropped and its clients disposed (not on `Dispose()`), also when the server refuses the entity for good or cannot load it after repeated attempts; that's where re-subscribe belongs, but do not re-subscribe in a tight loop.

**Stale-client failures are loud (0.40.0+).** Every mutating call on an API client whose entity was disconnected throws `ObjectDisposedException` (service + method + entity) — `Server`/`ServerPatch`/`ServerReplace`/`Optimistic`/`CrossOptimistic`/`Signal`. The guard is at method entry, not at the send: Optimistic mutates local state first, so a later check would leave an undeliverable mutation applied; it refuses with local state untouched. Still permitted: `LocalQuery` reads and properties (`HasError`, `ClearError`, `MutationCount`) — teardown/recovery code needs them, so a read-only stale client still returns data frozen at the disconnect with no error. Separately, a send that fails for other reasons (transport dropped) is logged via `OptimisticSend.ReportIfFailed` — Optimistic has already returned, so logging is the only channel. Root cause fixed alongside: `DispatcherNetworkAdapter` never implemented `IDisposable` while `EntityConnection.Dispose` gates on `Network is IDisposable`, so adapter cleanup had never run — leaking a dispatcher broadcast subscription + `OnDisconnected` handler per disconnected entity.

**Concurrent resolves are single-flight (0.45.1+).** Concurrent `GetServiceAsync` / `MetaRef<T>.GetAsync()` / cross-entity `EnsureSubscribedAsync` for one `(entityId, StateType)` share one subscribe; API clients are always built over the cached connection, and same-type callers get the same instance. `DisconnectAsync` / `ClearAllConnections` during an in-flight subscribe fail every waiter with `OperationCanceledException` immediately and nothing is cached; a failed subscribe is not cached (next resolve retries). Pre-0.45.1 the loser of the race cached an API client over its own disposed network — every call threw the stale-client `ObjectDisposedException` and re-resolving returned it again.

**UserOwned service** — entityId is always the player's own ID:
```csharp
// Generated convenience method (no entityId needed):
var profileApi = await client.GetProfileServiceAsync();
var profileState = client.GetProfileState();

// Hot path (already subscribed): no Task allocation
if (client.TryGetProfileService(out var p))
    var n = p.CardsInHandSync();   // sync LocalQuery → zero-alloc
```

**Authorized / Open / OwnerOnly service** — requires explicit entityId:
```csharp
// Must provide entityId explicitly:
var expApi = await client.GetServiceAsync<ExpeditionServiceApiClient>(expeditionEntityId);
var expState = client.GetState<ExpeditionState>(expeditionEntityId);
```

**Authorized services** must implement `IsAuthorized` in the impl of exactly one service of the state (a base class counts); none or several fail the server build:
```csharp
public bool IsAuthorized(string playerId)
{
    return State.OwnerPlayerId == playerId;
}
```

### JWT Auth

```csharp
// Server
builder.Services.AddMetaAuth(options =>
{
    options.SecretKey = "your-32-char-minimum-secret-key!!";
});
builder.Services.AddSingleton(new MetaTransportOptions { RequireAuthentication = true });
app.MapMetaAuth("/meta/auth");

// Client (cross-platform — works on Unity and .NET). One client per backend; the provider is
// fixed at construction (.NET may omit it → HttpMetaAuthProvider).
var auth = new MetaAuthClient($"{serverUrl}/meta/auth", new UnityMetaAuthProvider());
var login = await auth.LoginAsync(deviceId: "unique-device-id");
var connection = new SignalRConnection($"{serverUrl}/meta", accessToken: login.Token);
var client = new MetaClient(connection, serializer, new MetaClientOptions { PlayerId = login.PlayerId });

// With token caching (reuse token across sessions)
// Unity; pass deviceId so multi-instance / random-deviceId dev builds get isolated token slots.
// Implement ITokenStorage for other platforms.
ITokenStorage storage = new PlayerPrefsTokenStorage(deviceId);
var login = await auth.EnsureAuthenticatedAsync(deviceId, storage);
MetaAuthClient.ClearToken(storage); // logout

// Reset device binding (0.10.1+) — force-unlinks deviceId from current player.
// Next login creates a new player profile. Works even when device is the only auth key.
await auth.ResetDeviceAsync(deviceId, accessToken, storage);
```

**Unity**: pass `new UnityMetaAuthProvider()` (UnityWebRequest) to the `MetaAuthClient` — no auto-registration; `SharedMeta.Runtime` can't reference the engine-dependent asmdef holding it. Unity-dependent code (`PlayerPrefsTokenStorage`, `UnityMetaAuthProvider`) is in `SharedMeta.Auth.Client` asmdef (`noEngineReferences: false`).

### Refresh tokens (0.30.0+)

Login returns a long-lived **refresh token** with the short access JWT. Server stores active sessions in a per-player `IRefreshTokenGrain` (SHA-256-hashed; key = PlayerId). Each `/refresh` **rotates** the token; replaying a used one trips **reuse detection** and revokes the whole session family. `MetaAuthOptions`: `AccessTokenLifetime` (30 min) + `RefreshTokenLifetime` (30 days); `TokenLifetime` is an `[Obsolete]` alias.

- Endpoints: `POST /refresh { refreshToken }` → new access + rotated refresh (401 on invalid/expired/reuse); `POST /logout { refreshToken }`. `reset-device`/`unlink` revoke that credential's sessions.
- `EnsureAuthenticatedAsync` auto-refreshes (rotating) when access expired + refresh valid, else full login. `auth.RefreshAsync(refreshToken)` for explicit refresh. `CachedToken.RefreshValid`; storage persists the refresh token.
- Mid-session: `MetaTokenManager` hands out a valid token via `GetTokenAsync()` (single-flight on-demand refresh) + `RefreshNowAsync()` (reactive) + `StartAutoRefresh()` (proactive). Pass `tokens.GetTokenAsync` to any transport as an access-token provider so reconnect picks up a fresh token automatically:

```csharp
var tokens = new MetaTokenManager(auth, deviceId, storage);
var connection = new SignalRConnection($"{serverUrl}/meta", tokens.GetTokenAsync);            // provider ctor
// HTTP: new HttpPollingConnectionOptions { ServerUrl = ..., AccessTokenProvider = tokens.GetTokenAsync }
```

Custom `IMetaAuthProvider` must implement `RefreshAsync`; custom `ITokenStorage`/`MetaLoginResult` gained refresh fields. Fixed-string `accessToken` ctors/options remain for back-compat.

**Reconnect auth recovery (0.37.2+):** auth rejection at `SessionConnect` is now structural — the SignalR hub returns `SessionConnectResponse { Success = false, FailureReason = AuthenticationRequired }` instead of throwing `HubException("Authentication is required")` (breaking for anyone catching the exception by message); HTTP polling keeps 401 and ships the same body; since 0.37.3 all three polling clients (`HttpPollingConnection`, `BestHttpPollingConnection`, `UnityHttpConnection`) parse a 401 on `/session-connect` instead of throwing, and synthesize the same answer via `SessionConnectResponse.AuthenticationRequired(...)` when the body is empty (an ASP.NET `.RequireAuthorization()` middleware 401 carries none). Every other status still throws. `ClientDispatcher.ReconnectAsync` handles it: re-acquire via `AuthRecoveryHandler` (set by `MetaClient` from `AccessTokenSource` / `OnConnectAuthFailedAsync`), re-dial the transport — mandatory, SignalR resolves its token during the handshake, not per invocation — then retry the handshake once. Before 0.37.2 the 0.30.1 recovery was wired only to `MetaClient.ConnectAsync`, and the reconnect path (driven by a transport event, bypassing `MetaClient`) dead-ended at `ConnectionStatus.Failed` — the classic trigger being an app resumed from background with an expired token. Requires a provider-based connection (`tokens.GetTokenAsync`); a fixed token string is re-sent verbatim forever. `IdentityUnknown` is deliberately **not** retried (a new token means a different PlayerId, which a live session can't adopt) → `Failed`, game restarts its login flow. `AuthFailureHeuristic.LooksLikeAuthFailure` (`SharedMeta.Core.Auth`) is the message-based fallback for pre-0.37.2 servers and client-side 401 throws.

**Rejected-token recovery (0.30.1+):** a cached, not-yet-expired token can still be rejected by the server (e.g. JWT signing key changed) → `ConnectAsync` throws `Authentication is required`. Set `MetaClientOptions.AccessTokenSource = tokens` (a `MetaTokenManager`, which implements `IAccessTokenSource`) and the client **auto-recovers** — invalidates the token and retries the connect once on auth-type failures. Requires a provider-based connection (`tokens.GetTokenAsync`), not a fixed token. Override the policy with `MetaClientOptions.OnConnectAuthFailedAsync`; the underlying primitive is `MetaTokenManager.Invalidate()`.

**Custom auth providers (0.9.3+)**: implement `IMetaAuthProvider` and pass it to a `MetaAuthClient` to replace the HTTP auth flow entirely. Used by `SharedMeta.Backend.Local`'s `LocalMetaAuthProvider` to derive deterministic PlayerIds without any network call, so `EnsureAuthenticatedAsync` works identically in local and remote modes.

**Per-client auth provider (0.38.0, breaking):** the static `MetaAuth` class, `MetaAuth.Provider`, the six legacy `Func` hooks and `UnityMetaAuth.Register()` are **removed**. `MetaAuthClient(authUrl, provider)` holds both, fixed at construction; `MetaTokenManager` takes that client instead of a URL string, and its custom-login delegate receives the client (`login: (client, ct) => client.LoginWithPlatformAsync(...)`). `UnityMetaAuth` → `UnityMetaAuthProvider`, constructed explicitly. Rationale: the provider selects *which backend answers*, which is per-connection state; as a mutable static, whichever backend installed last served every later login/refresh — including ones aimed elsewhere, answered in-process with no network call while the log still showed the remote URL.

**Backend switching (0.38.0+):** one `MetaAuthClient` per backend, and one `ITokenStorage` scope per backend (`new PlayerPrefsTokenStorage("local:" + deviceId)` vs. `new PlayerPrefsTokenStorage(deviceId)`). Sharing a storage slot lets a local provider's placeholder credential overwrite the remote JWT, after which every handshake presents an unparsable Bearer and the server can only answer `AuthenticationRequired`. Two diagnostics: `MetaAuthClient`'s login/refresh debug lines name the provider that served the call, and `MetaTokenManager` warns once per credential when the token it adopts is not JWS-compact (`header.payload.signature`). Warning only — opaque tokens are legal for custom backends; the token value is never logged.

**Enforcing auth:** `MetaTransportOptions.RequireAuthentication = true` rejects anonymous connections at SessionConnect. Additionally, you can add `[Authorize]` on a hub subclass or `.RequireAuthorization()` on endpoint mapping for middleware-level protection.

**Identity validation (0.37.1+):** a JWT is stateless, so wiping the auth store leaves valid tokens in client hands — the transport trusts `sub` and entity grains lazily create empty state for a PlayerId that can never be logged into again. `AddMetaAuth` registers an `IPlayerIdentityValidator` (`SharedMeta.Server.Core.Transport`) backed by `IAuthIndexGrain.HasKeysAsync()`; `SessionConnect` consults it before touching any grain and rejects with `SessionConnectFailureReason.IdentityUnknown` + an `"Authentication rejected: ..."` message, On cold connect the client throws `MetaSessionConnectException` (`SharedMeta.Client`, derives from `InvalidOperationException`) with `FailureReason == IdentityUnknown`; the built-in `AccessTokenSource` retry skips it (new login = new PlayerId, client built for the old one). Caller: `MetaAuthClient.ClearToken(storage)` → dispose `MetaClient` → full login → new connection + client → connect. The wizard's Unity `MetaGameClient` does this in its `ConnectClientAsync` retry. Gate requires all of: a validator in DI (`TryAdd` — a host registration before `AddMetaAuth` wins), `RequireAuthentication = true` (otherwise PlayerId is client-supplied, not claim-derived), and `MetaTransportOptions.ValidatePlayerIdentity` (default `true`; set `false` for service accounts / externally minted tokens). Custom validators must already answer true for a just-created player — `AuthGrain.LoginAsync` writes the index entry before the token is minted.

**Client version enforcement (0.13.0+):** `MetaTransportOptions.MinClientVersion` and `MaxClientVersion` (`"1.3.5"`, `"1.3.*"`, `"1.*"`) bound the accepted clients at connect time; `ServerVersion` is only reported and rejects nobody. Both bounds can be overridden cluster-wide at runtime via `IVersionPolicyGrain` (Orleans grain singleton, key `"global"`) — cached per silo with a 60-second TTL. Clients pass `Application.version` via `SignalRConnection(url, token, clientVersion: Application.version)` or `HttpPollingConnectionOptions.ClientVersion`. On rejection, the `SessionConnectResponse` carries `ServerVersion`, `MinClientVersion` and `MaxClientVersion` so the client can surface an actionable upgrade prompt.

---

## Persistence

### Persistence Policy

```csharp
services.Configure<EntityGrainOptions>(o =>
{
    o.PersistencePolicy = PersistencePolicy.RequestsOrTime(10, 5.0);
});
```

| Policy | Factory Method | Behavior |
|--------|---------------|----------|
| `EveryCall` | `PersistencePolicy.EveryCall()` | Save after every RPC (default, safest) |
| `EveryNRequests` | `PersistencePolicy.EveryNRequests(10)` | Save every N requests |
| `EveryNMinutes` | `PersistencePolicy.EveryNMinutes(5.0)` | Save when M minutes passed |
| `RequestsOrTime` | `PersistencePolicy.RequestsOrTime(10, 5.0)` | N requests OR M minutes |
| `OnDeactivationOnly` | `PersistencePolicy.OnDeactivationOnly()` | Max performance, risk of data loss |

A call whose method threw is never persisted (see *Method throws on the server*).

### Subscriber Store (0.43.0+)

Subscribers live in their own record, not in the entity state, under grain storage `EntitySubscriptionStorage.ProviderName` (`"SharedMetaSubscriptions"`, falls back to `"Default"`). Subscribe / unsubscribe / reconnect write only that record; an entity deactivated with players subscribed restores them on the next activation. Small and write-heavy — register a fast store:

```csharp
siloBuilder.AddRedisGrainStorage(EntitySubscriptionStorage.ProviderName, o => { /* ... */ });
```

If the store loses a record, the player's next call repairs it; if they missed operations meanwhile, that call fails and the client reloads the entity (`SessionNotice.SubscriptionLost`).

Session resume records (`SessionManagerGrain`) use `SessionStorage.ProviderName` (`"SharedMetaSessions"`, falls back to `"Default"`). Disposable — losing one means a full reconnect — so in-memory storage is fine. Incompatible format changes move the record to a new `SessionStorage.StateName`; old records are ignored.

### ForcePersist

Mark critical methods that must always persist state:

```csharp
[MetaMethod(ForcePersist = true, Mode = ExecutionMode.Server)]
bool ProcessPurchase(string itemId, int price);
```

Use for: purchases, currency operations, inventory changes.

### Mid-Method Persistence (Context.SaveStateAsync)

Force-persist state at an explicit point during method execution:

```csharp
await Context.SaveStateAsync();
```

- **Server**: persists state + random bytes to Orleans storage immediately
- **Client**: no-op (`Task.CompletedTask`)
- Use for pseudo-transactional cross-entity patterns: mutate state → `SaveStateAsync()` → send ACK to another entity
- Unlike `ForcePersist` (saves after method returns), `SaveStateAsync` checkpoints at the call site

---

## Code Generation

The SharedMeta source generator (`CoreGame.SharedMeta.Generator`) produces:

| Input | Generated Output |
|-------|-----------------|
| `[MetaService]` interface | `*Dispatcher.g.cs` — server-side method routing |
| `[MetaService]` interface | `*ApiClient.g.cs` — typed client API: async methods, and synchronous ones for `Sync` / `LocalQuery` (no Query members) |
| `[MetaService]` interface | `*QueryApi.g.cs` — `Mode = Query` calls without subscription |
| `[MetaService]` interface | `*ServerApi.g.cs` — typed server-side API for calling the service from server code |
| `[MetaService]` interface | `*ServiceExtensions.g.cs` — DI registration helpers, foreign-service replay |
| All `[MetaService]` in assembly | `GameServiceDiscovery.g.cs` (`GameMethodIds`, signatures), `MetaClientExtensions.g.cs` (`RegisterAllServices`, `MetaRefs`) |
| `[MetaServiceImpl]` class | `*.Context.g.cs` — Context/State/dependency injection; `*_EntityCallerHelpers.g.cs` for cross-entity dependencies |
| `ISharedState` class (directly or via base class) | `{State}Patch.g.cs` — `{State}PatchWrapper` (change tracking for ServerPatch; nested-object fields have get+set via implicit operator; collections have get+set for reassignment; a null collection reads as null, as on the raw state) and `{State}PatchApplier`; `{State}PatchSchema.g.cs` for desync rendering |
| `[ServerMetaService]` interface | `*Recorder.g.cs` / `*Replayer.g.cs` |
| `[Tracked]` field | `ChangeTracking.g.cs` |
| All `[MetaServiceImpl]` in assembly | `ServerMetaConfiguration.g.cs` — MetaProvider + service registration |
| Server project referencing `[assembly: MetaCallTapProvider]` (`SharedMeta.Inspector`) | `MetaMethodDescriptors.g.cs` (`GeneratedMetaMethodDescriptors`: method table + wire-type arg/result codecs) and `IMetaCallTap` wrappers around `DispatchCall` / `DispatchSignal` / init. Absent marker → output unchanged (0.49.0+) |

**Do not write** dispatcher, API client, or context injection code manually — it's all generated.

**Impl class:** any name and namespace, in the same assembly as its interface — generators locate it through `[MetaServiceImpl(typeof(IService), …)]`.

**Several service assemblies in one process** (server hosting two shared assemblies, client using both, shared referencing shared): give each its own `[assembly: MetaMethodIdRange(start)]` — method ids are compile-time constants per assembly. One service assembly needs nothing (range starts at 0). Each assembly keeps its interfaces in its own namespaces. The server registers `MetaServerSignature.Merge(...)`; clients merge through `ClientSignatureDefault.Add`. Ranges may move between releases: the handshake matches methods by (service, alias, version).

**Build diagnostics:** `SHMETA_OPT_GLOBAL` (Optimistic / CrossOptimistic, including a missing `Mode`, on a Global service with a config), `SHMETA_DSC_MODE` (`DeepStateCheck` outside Optimistic), `SHMETA_ID_RANGE` (two service assemblies' method-id ranges overlap) and `SHMETA_ID_OVERFLOW` (range past 0xFFFE), `SHMETA_SERVICE_NS` (two service assemblies share an interface namespace) are errors; `SHMETA_IMPL_IN_SERVER` (a service implementation in the server project itself, which the server does not host) is a warning; other misconfigurations surface as `#error` in the generated file. `[MetaMethod]` arguments are read through the compiler, so `using static SharedMeta.Core.ExecutionMode;` and named constants are fine.

### Method Signature Validation

The generator produces FNV-1a 64-bit hashes of every method's canonical signature. The client's list of them is compared at connection time (first by one SHA-256 based hash of the whole list). The connection is not refused: each method gets a verdict, `Ok`, `ForceServerPatch` (the server sends a diff instead of a replay) or `Rejected` (the call throws `IncompatibleFeatureException`).

**What makes a method `Rejected`:** Changing parameter types/order, return type, renaming without Alias, adding/removing parameters.

**What does NOT:** Adding new methods, changing Mode, Version, ForcePersist.

### Method Version

For gradual rollout when supporting old and new clients:
```csharp
[MetaMethod(Mode = ExecutionMode.Optimistic, Version = 0)]
bool PlayCard(Card card);

[MetaMethod(Mode = ExecutionMode.Optimistic, Version = 1, Alias = "PlayCard")]
bool PlayCardV2(Card card, bool autoDefend);
```

**Changing a body, same arguments:** replace the body, raise `Version`, do NOT keep the old version declared. An old client falls back to the new version (same `ArgHash`, `>= MinCompatibleVersion`) with `ForceServerPatch`: the server runs the new body and sends it a diff. Needed for every replayed body — `Optimistic` / `Server` / `CrossOptimistic` / `Notification` / `GenerateClientApi = false` (for the last two only broadcasts are patched; the client still cannot call them). Not needed for `ServerPatch` / `ServerReplace` / `Query` / `Signal`. Requires patch tracking (default). A `CrossOptimistic` caller of a re-versioned cross-entity method needs its own `Version` raised too.

---

## Attribute Reference

| Attribute | Target | Description |
|-----------|--------|-------------|
| `[MetaService]` | Interface | Marks shared service for code generation |
| `[MetaMethod]` | Method | Configures execution mode, alias, versioning |
| `[MetaServiceImpl]` | Class | Marks service implementation for context injection |
| `[MetaInit]` | Method | State initialization/migration on the first subscribe or call |
| `[MetaConfig]` | Class | Marks a class as static game configuration |
| `[ServiceConfig(typeof(TConfig), "Name")]` | Interface | Independently-versioned config, repeatable, all symmetric (no privileged "primary") — resolves synchronously in every execution mode; the only way to bind a config. (0.33.0+) |
| `[Tracked]` | Field | Push-based change tracking — generates property with tracking setter |
| `[Trigger]` | Method | Auto-execute after condition on another method |
| `[RequirePermission]` | Method / Interface | Account-level entitlement required to call (server-enforced, any-of) |
| `[DeclaredPermissions]` | Assembly | Permission names this game recognizes; validates `[RequirePermission]` |
| `[ServerMetaService]` | Interface | Server-only service (generates replayer) |
| `[StatelessMetaService]` | Interface | No-entity service resolving only a linked `[MetaConfig]` |
| `[StatelessMetaServiceImpl]` | Class | Impl for `[StatelessMetaService]` — injects only a typed `Config` property |
| `[Transformer]` | Class | Declare argument transformer (discovered at compile time) |
| `[Transform]` | Parameter | Explicit transformer for parameter |
| `[SkipTransform]` | Parameter | Disable auto-transformation |
| `[MetaMethod(ReplayEvents = ...)]` | Method | Client-side UI events around an incoming broadcast: `On{Method}_Replaying` / `On{Method}_Replayed`. Opt-in; default `None`. |
| `[MetaMethod(Metrics = ...)]` / `[MetaService(Metrics = ...)]` | Method / Interface | Own metric series for the method (`MetaMetrics.On` / `Off`); others fold into `method="_other"`. Host `MetaTelemetryOptions` decides the default. Not in any signature hash. (0.47.0+) |
| `[MetaSerializer]` | Assembly | Serializer type configuration |
| `[MemoryPackable]` | Class | MemoryPack transport serialization |
| `[MessagePackObject]` | Class | MessagePack transport serialization |
| `[MemoryPackOrder(n)]` | Property | MemoryPack field ordering for version tolerance |
| `[Key(n)]` | Property | MessagePack field ordering for version tolerance |

### MetaMethod Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | ExecutionMode | Optimistic | Execution strategy |
| `Alias` | string | method name | RPC method identifier |
| `Version` | int | 0 | Method version for gradual rollout |
| `GenerateClientApi` | bool | true | Generate API client method. When `false`: client API not generated **and** the server gates direct client RPCs (forged packet → "not callable from clients"). Cross-entity and sibling calls still work because they don't traverse the client-RPC boundary. |
| `SkipServerOnFalse` | bool | false | Skip server call if local returns false/default |
| `ForcePersist` | bool | false | Always persist state after execution |
| `Idempotent` | bool | service's | (0.51.0+) Entity applies each call at most once, even when resent after a lost session. Optimistic / CrossOptimistic only (`SHMETA_IDEMPOTENT_MODE`) |

### MetaService Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `StateType` | Type | required | State class type |
| `AccessPolicy` | EntityAccessPolicy | Open | Subscribe access control |
| `PatchTracking` | bool | true | (0.24.2+) Allow the auto-generated `{Impl}_PatchTracked` copy for force-patch. `false` = opt out: no copy, force-patch clients rejected at negotiation/subscribe instead of served an empty patch. Set false only when the body can't be copy-compatible. See *ServerPatch → Patch-tracking copy* |
| `Metrics` | MetaMetrics | Default | (0.47.0+) Default per-method metric series for the service's methods; `[MetaMethod(Metrics)]` wins |
| `Idempotent` | bool | false | (0.51.0+) Service-wide default for `[MetaMethod(Idempotent)]`; applies to Optimistic and CrossOptimistic methods |

---

## NuGet Package Map

| Package | Purpose |
|---------|---------|
| `CoreGame.SharedMeta.Core` | Core interfaces, attributes, MetaContext, random |
| `CoreGame.SharedMeta.Client` | MetaClient, ClientDispatcher, message buffer |
| `CoreGame.SharedMeta.Generator` | Roslyn source generator (analyzer) |
| `CoreGame.SharedMeta.Server` | ServerMetaContext, cross-entity calls |
| `CoreGame.SharedMeta.Server.Core` | EntityGrain, MetaProviderBase, storage |
| `CoreGame.SharedMeta.Orleans` | Orleans integration (LobbyGrain) |
| `CoreGame.SharedMeta.Transport.SignalR` | SignalR WebSocket — **server-side `MetaHub`** (needs ASP.NET / Server.Core) |
| `CoreGame.SharedMeta.Transport.SignalR.Client` | SignalR WebSocket — **client `SignalRConnection`** for .NET / Godot / console (no server deps; Unity uses the UPM SignalRConnection instead) |
| `CoreGame.SharedMeta.Transport.SignalR.MessagePack` | Optional MessagePack protocol extension for SignalR |
| `CoreGame.SharedMeta.Transport.HttpPolling` | HTTP long-polling — server endpoints (brings the client along) |
| `CoreGame.SharedMeta.Transport.HttpPolling.Client` | HTTP long-polling — client only (.NET, Godot) |
| `CoreGame.SharedMeta.Serialization.MemoryPack` | MemoryPack serializer |
| `CoreGame.SharedMeta.Serialization.MessagePack` | MessagePack serializer |
| `CoreGame.SharedMeta.Auth` | JWT authentication |
| `CoreGame.SharedMeta.Debug` | InProcess transport for testing |
| `CoreGame.SharedMeta.Inspector` | *(preview)* Server call capture + event store; referencing it turns on call-tap codegen |
| `CoreGame.SharedMeta.Inspector.Mcp` | *(preview)* MCP endpoint + embedded web viewer |
| `CoreGame.SharedMeta.Inspector.Nats` | *(preview)* Multi-silo events, history and shared settings over NATS JetStream |
| `CoreGame.SharedMeta.Inspector.Service` | *(preview)* `sharedmeta-inspector` dotnet tool — standalone viewer + MCP over NATS |

---

## Common Patterns

### Adding a Method to an Existing Service

1. Add to the `[MetaService]` interface with `[MetaMethod(Mode = ...)]`
2. Implement in the `[MetaServiceImpl]` class
3. If new argument/return types — add serializer attribute (`[MemoryPackable]`/`[MessagePackObject]`) with `[MemoryPackOrder(n)]`/`[Key(n)]` on properties
4. Build — the generator updates dispatchers and API clients automatically

### Adding a New Service

1. Create state class with `[MemoryPackable(GenerateType.VersionTolerant)]`/`[MessagePackObject]`, `ISharedState`, all properties have `[MemoryPackOrder(n)]`/`[Key(n)]`
2. Create interface with `[MetaService(StateType = typeof(TState))]` extending `IMetaService`
3. Create implementation with `[MetaServiceImpl(typeof(IService), typeof(TState))]` (must be `partial`)
4. Register on server: `services.ConfigureMeta(svc => svc.AddTransient<IMyService, MyServiceImpl>());`
5. Build — generator creates dispatcher, API client, context injection, and updates ServerMetaConfiguration

### Adding New Fields (Version Tolerance)

```csharp
// MemoryPack example (for MessagePack, replace MemoryPackOrder with Key):
// Existing fields — DO NOT change their ordering
[MemoryPackOrder(0)] public string Name { get; set; }
[MemoryPackOrder(1)] public int Value { get; set; }

// New field — use the next sequential number
[MemoryPackOrder(2)] public string? NewField { get; set; }
```

Rules:
- Never reuse or change existing `[MemoryPackOrder(n)]` / `[Key(n)]` values
- Always append new fields with the next ID
- Use nullable types or default values for new fields (old data won't have them)

### Server Setup Pattern

```csharp
var builder = WebApplication.CreateBuilder(args);

var serializer = new MemoryPackMetaSerializer();
builder.Services.AddSingleton<IMetaSerializer>(serializer);

builder.Host.UseOrleans(siloBuilder =>
{
    siloBuilder
        .UseLocalhostClustering()
        .AddFileGrainStorage("Default", o =>
        {
            o.RootDirectory = "./data";
            // Saves states through IMetaSerializer. The default, the Orleans serializer, needs
            // [GenerateSerializer] and [Id(n)] on every state.
            o.UseOrleansSerializer = false;
        })
        .ConfigureServices(services =>
        {
            services.ConfigureMeta(svc =>
            {
                svc.AddTransient<IMyService, MyServiceImpl>();
            });
        });
});

builder.Services.AddSignalR().AddMetaMessagePackProtocol();

var app = builder.Build();
app.MapHub<MetaHub>("/meta");
app.MapMetaHttpPolling("/meta-http");  // optional: HTTP polling
app.Run();
```

### Client Setup Pattern

```csharp
var connection = new SignalRConnection(serverUrl);
var serializer = new MemoryPackMetaSerializer();
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PlayerId = playerId,
    Diagnostics = new MyDesyncDiagnostics()   // your IDesyncDiagnostics; optional
});

client.Resolver.RegisterAllServices();  // Generated

await client.ConnectAsync();

// --- Accessing services ---

// UserOwned services (AccessPolicy = EntityAccessPolicy.UserOwned):
// Generated convenience methods — no entityId needed (auto uses client.PlayerId)
var profileApi = await client.GetProfileServiceAsync();
var profileState = client.GetProfileState();

// All other services (Authorized, Open, OwnerOnly):
// Must provide entityId explicitly
var gameApi = await client.GetGameServiceAsync(gameEntityId);
var gameState = client.GetState<GameState>(gameEntityId);

// Main loop (required for game engines)
while (true)
{
    client.Dispatcher.ProcessPendingBroadcasts();
    await Task.Delay(33);
}
```

**Unity:** Call `dispatcher.ProcessPendingBroadcasts()` from `MonoBehaviour.Update()` — never process broadcasts from a transport thread.

**Delivery rules:** frame mode (default) applies other clients' broadcasts only in `ProcessPendingBroadcasts()` (returns the count applied); a reply to the client's own call is applied on arrival together with the broadcasts sequenced before it, so `await` never needs the loop. Bots / console tools without a loop: `MetaClientOptions.ImmediateMode = true`. After a Server / ServerPatch / ServerReplace reply nothing later is applied until the caller has replayed it. Broadcast handlers are synchronous events and must not block on RPCs (`.Wait()` / `.Result` hangs) — continue with `await`.

**Session loss:** pending RPCs fail with `SessionLostException` (an `InvalidOperationException`), including calls issued while `IMetaSessionRecoveryHandler` runs — issue new calls after `Connected`; a new session numbers RPCs from 1, a Resume continues; default action (0.56.0+): `Restart` when the session is gone (transport re-dialled, API clients dropped, kept calls sent first, nothing re-subscribed — open entities again on `Connected "Session restarted"`), `Reconnect` when only an entity refused (`SessionLostInfo.FailureReason`). A replaced state (`Reconnect`, `Refreshed`, failed call) raises no `Tracked` / `On{Method}_Replayed` events — redraw everything on `OnStateRefreshed`. Listen-only clients acknowledge received packets on their own (every 64 packets / 5 s).

### Testing Pattern

```csharp
// In-process testing (no network). host = Host.CreateDefaultBuilder().UseOrleans(silo => silo
//     .UseLocalhostClustering().AddMemoryGrainStorage("Default").ConfigureServices(s => {
//         s.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer()); s.ConfigureMeta(); })).Build(), started
var server = new InProcessServer(host.Services.GetRequiredService<IMetaConnectionHandlerFactory>());
await using var client = new MetaClient(server.CreateConnection(), new MemoryPackMetaSerializer(), new MetaClientOptions
{
    PlayerId = "player1",
    ClientSignature = MyGame.Shared.GameServiceDiscoveryBase.ClientSignature,
    ImmediateMode = true,           // no game loop in a test
    Diagnostics = diagnostics,      // your IDesyncDiagnostics; assert it was not called
});
client.Resolver.RegisterAllServices();
await client.ConnectAsync();

var api = await client.Resolver.GetServiceAsync<MyServiceApiClient>(entityId);
await api.DoSomethingAsync(args);
Assert.Equal(expected, client.Resolver.GetState<MyState>(entityId).Value);
```

### Mux Transport (Stress Tests, 0.22.0+)

`SharedMeta.Debug.Mux` — debug-only transport where N logical client sessions share one physical SignalR socket. Map `app.MapMetaMuxHub("/meta-mux")` on the server (alongside `/meta`); on the client build a pool of `MuxChannel` instances and call `channel.CreateConnection(tag)` per simulator. Each `MuxConnection` implements `IConnection`, so the rest of the MetaClient stack is unchanged.

Use when you want 1000+ simulated players from one client process without burning a WebSocket per simulator. See `examples/ClanWars/ClanWars.Client.Common/StressTestRunner.cs` for a runner pattern with channel-pool construction and round-robin tag assignment, and [docs/GUIDE.md § Mux Transport](../docs/GUIDE.md#mux-transport--high-fanout-stress-tests-0220) for the full API + trade-offs.

### Observability (0.23.0+)

SharedMeta exposes two static `Meter` + `ActivitySource` pairs — server-side `"SharedMeta"` (in `SharedMeta.Server.Core.Telemetry.SharedMetaMeters`) and client-side `"SharedMeta.Client"` (in `SharedMeta.Client.Telemetry.SharedMetaClientMeters`). Hosts subscribe via OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(b => b
        .AddMeter(SharedMetaMeters.MeterName)         // "SharedMeta"
        .AddRuntimeInstrumentation()
        .AddPrometheusExporter())
    .WithTracing(t => t
        .AddSource(SharedMetaActivities.SourceName)); // also "SharedMeta"
app.MapPrometheusScrapingEndpoint();
```

No OpenTelemetry NuGet dependency in framework packages — meters use only built-in `System.Diagnostics.Metrics`. When no listener is attached, every `Counter.Add` / `Histogram.Record` is a volatile-flag check, no allocation.

Server-side instrumentation covers: `session.connect.duration`, `session.active`, `session.terminated.count{reason}`, `entity.subscribe.duration`, `entity.rpc.duration` (service, method, mode, result, error_kind), `entity.rpc.request_bytes` / `response_bytes`, `entity.query.duration`, `entity.signal.count`, `server.rpc.total_duration` (service, method, result), `cross_entity.call.duration` (kind = `normal | notification`), `broadcast.*`, `persistence.write.duration`, `compat.force_patch.applied`, `compat.method_rejected.count`, `desync.detected`, `rpc.out_of_order.*`, `grain.*`, opt-in `transport.requests` / `transport.request.duration` / `auth.requests`.

### Call context and log correlation (0.47.0+)

Every call has a **call id = W3C trace id**. The generated API client opens `MetaCallScope` before local execution; the id travels as `TraceParent` on Rpc/Query/Signal/DesyncReport requests; the server carries it in `RpcCall.TraceParent` (handler → SessionManagerGrain → EntityGrain → cross-entity; subscribe uses Orleans `RequestContext`). Each server hop opens an `ILogger` scope with `CallId`, `SpanId`, `PlayerId`, `EntityId`, `StateType`, `Service`, `Method`, `ClientRequestId`, `Op` — `Context.Log` inside service code inherits it. Service code reads the identity via `Context.Call` (e.g. to tag business/analytics events). Never feed `Context.Call` into state or deterministic logic — it differs between client and server runs only in span id, but it is not part of the replay contract.

```csharp
services.AddSharedMetaTelemetry(o =>          // web host AND silo container
{
    o.MethodMetrics = MethodMetricsMode.All;   // Off | Annotated (default) | All
    o.IncludeMethods.Add("IShopService.*");    // patterns override attributes; Exclude wins
    o.TransportMetrics = true;                 // hub/endpoint metrics, startup-only
    o.AnalyticsLog = false;                    // SharedMeta.Analytics log category
});
builder.Services.AddSignalR().AddMetaSignalRTelemetry();   // MetaHub filter (+ AddMetaMuxTelemetry)

[MetaMethod(Mode = ExecutionMode.Server, Metrics = MetaMetrics.On)]  // own series under Annotated
Task Buy(int itemId);
```

Per-method rules: a method without its own series is recorded as `method="_other"` of its service (totals stay complete); unresolvable ids and client-supplied names become `_unknown`. `Metrics`/`Mode` never enter signature hashes.

Hooks for analytics: `IMetaServerObserver` (server DI: `OnCallCompleted`, `OnSessionStarted`, `OnSessionEnded(MetaSessionEndReason)`), `IMetaClientCallObserver` (`MetaClientOptions.Telemetry.CallObserver`, works on Unity without DiagnosticSource; `MetaCallInfo.Mode` is the mode the call ran in, after runtime overrides — `MetaCallModes` names, same as the server `mode` tag; pass `metaClient.CallObserver` to hand-built `{Service}QueryApi`). Hand-built `MetaConnectionHandlerFactory` must pass `telemetry: sp.GetService<SharedMetaTelemetry>()`. Unity: client meters compile with `SHAREDMETA_CLIENT_TELEMETRY` (versionDefine on the DiagnosticSource UPM package; define it manually under NuGetForUnity).

Reference wire-up: `examples/ClanWars/ClanWars.Server/Program.cs` (Prometheus exporter on `/metrics`). Full catalog: [docs/GUIDE.md § Observability](../docs/GUIDE.md#observability-0230).

### Client metrics reporting (0.53.0+)

Field latency and connect problems as clients see them, as fleet-wide percentiles. Each `MetaClient` counts samples into fixed buckets and posts the delta since its last accepted report (default every 60 s) to an HTTP endpoint; the server adds buckets of all clients and exports Prometheus histograms. Undelivered data is carried into the next report (up to `MaxUnsentAge`).

```csharp
// Server (web host DI)
builder.Services.AddMetaClientMetrics(o => o.Allow(GameClientMetrics.Fps));
app.MapMetaClientMetrics();                                  // POST /meta/client-metrics
// OpenTelemetry: .AddMeter(MeterClientMetricsSink.MeterName) // "SharedMeta.ClientReported"

// Client
options.Telemetry.Reporting = new ClientMetricsReportingOptions
{
    Url = "https://host/meta/client-metrics",
    Platform = Application.platform.ToString(),
    Uploader = new UnityClientMetricsUploader(),             // .NET: omit (HttpClient)
};
client.Metrics!.Histogram(GameClientMetrics.Fps).Record(fps, scene);
await client.Metrics.FlushAsync();                           // on pause / quit

// Shared code: the declaration is the server's allowlist
public static readonly ClientMetricDefinition Fps = new("game.fps", ClientMetricKind.Histogram,
    ClientMetricBuckets.Fps, ClientMetricTag.Free("scene", maxValues: 16)) { SegmentByClient = true };
```

- Built-ins (`SharedMetaClientMetricDefinitions`): `sharedmeta.client.call.duration` (RPC / Query, per method), `.signal.count`, `.call.errors`, `.connect.duration`, `.connection.transition`, `.desync`, `.broadcast.queue_delay`.
- Server-side folding: service / method through the server's method table (`MetaTelemetryOptions.MethodMetrics`, + `mode`); other tags by `OneOf` / `Free(maxValues)` → `_other`; `platform` closed set; `client_version` → major.minor, `MaxClientVersions` per host. `SegmentByClient` adds platform / version; `sharedmeta.client.op.duration{op,result,platform,client_version}` is derived from call duration.
- Histograms take non-negative samples; bounds ≥ 0, ≤ 32. Changing bounds drops older clients' series until they update.
- Rate limit per player (burst 3, 1 / 30 s); anonymous reports opt-in (`AllowAnonymous`), per IP, only `AllowAnonymous` metrics. 202 / 400 / 401 / 413 / 429; the client retries 401, 429 and 5xx.
- WebGL: `AutoFlush = false` and call `client.Metrics.Tick()` every frame.
- Raw data with player id: register `IClientMetricsSink`; `UseMeterSink = false` disables the meter export. Client data is statistics only — never gameplay or billing.

### Inspector, MCP & TimeMachine (0.49.0+, preview)

Server-only module; shared code is untouched. Captures calls (args, results, state after the call), triggers/nested as child spans (`MetaCallContext.ParentSpanId`), cross-entity `call_sent`, broadcasts, client replies, sessions — and serves them over MCP and a web viewer.

```csharp
builder.Services.AddSharedMetaInspector(o => { o.AllowInvoke = isDev; o.InvokeMethods.Add("*"); });
builder.Services.AddSharedMetaInspectorMcp();
builder.Services.AddSharedMetaInspectorNats(o => o.Url = natsUrl);   // optional, multi-silo
app.MapSharedMetaInspectorMcp("/mcp");
app.MapSharedMetaInspectorUi("/inspector", "/mcp");
```

- Capture is `Off` until a watch/level is set: `Off` → `Ids` → `Args` → `ArgsResult` → `Full`; global, per method (`"ISvc.Method"`, `"ISvc.*"`), per entity/player watch; runtime-changeable via `watch_entity` / `watch_player` / `set_capture_config`. Security fields (`AllowInvoke`, `InvokeMethods`, `RedactMembers`, `ApiKey`, `LocalhostOnly`) are code/config only.
- Debugging a running server through MCP: `inspector_status` → `watch_entity(entityId, level: Full)` → reproduce → `entity_timeline` / `get_call(callId)` / `entity_state_at(seq)` / `entity_graph`; `get_entity_state` reads live state; `invoke_method` only with `AllowInvoke`. Arguments are in **wire types** (a `[Transformer]` parameter shows its wire value).
- Not captured: sibling calls (`Get{I}SiblingAsync`, plain C# call) and server-originated calls refused before dispatch.
- Standalone `sharedmeta-inspector` (NATS) has no live state or invoke.
- An `IMetaServerObserver` that also implements `IMetaCallObservationGate` (`ObservesCalls`) stops the transport building `MetaCallInfo` while it is false.

Full reference: [docs/INSPECTOR.md](../docs/INSPECTOR.md).

---

## Desync Diagnostics

### Common Desync Causes

1. **Using `System.Random`** instead of `Context.Random` — different seeds
2. **Using `DateTime.Now`** instead of `Context.ServerTimeTicks` — clock difference
3. **Dictionary / HashSet iteration order** — the order is the history of inserts and removals, not the content, and it is **not replicated** (snapshots and per-entry patches rebuild it differently). Iterate in a defined order (`OrderBy(k => k)`) or keep a list. The analyzer reports loops over state dictionaries / sets in client-run code (Optimistic, Server, CrossOptimistic and what they call): SMORDER001 for `First` / `ElementAt` / `Take` / `ToList` / `MinBy` / float `Sum`… without `OrderBy`, SMORDER002 for `foreach`. A loop whose result does not depend on the order (count, integer sum, removal by key, lookup of a unique key) says so with `.Unordered()` — `foreach (var p in State.Players.Values.Unordered())`, no allocation; SMORDER003 then flags a random draw, float accumulation or list append inside it. Method arguments and configs are not reported (deserialized identically on both sides).
4. **Floating point operations** — platform-dependent precision (use int/long/fixed-point)
5. **LINQ with unordered collections** — `FirstOrDefault` on HashSet
6. **Async methods in broadcast replay** — must complete synchronously

### IDesyncDiagnostics

```csharp
public interface IDesyncDiagnostics
{
    void OnResultMismatch<T>(string serviceName, string methodName,
        T serverResult, T localResult);
    void OnRandomDesync(string serviceName, string methodName,
        long serverDelta, long localDelta);
    void OnPatchDesync(string serviceName, string methodName,
        uint serverCrc, uint localCrc);  // deep desync (0.7.0+)
    void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes);
    // CrossOptimistic: a nested cross-entity call returned a different value locally
    void OnCrossEntityResultMismatch(string serviceName, string methodName, string targetEntityId,
        ushort serverMethodId, byte[] serverResultBytes, byte[] localResultBytes) { }
    Task<StateComparisonResult> CompareFullStateAsync(string entityId);
}
```

### Desync Message Values

`DesyncException.Message` and the `[Desync]` log line print member values, not type names —
the generator emits a `MetaDescribe` formatter per result type into `DesyncFormatters.g.cs`
(compile-time, so IL2CPP stripping cannot break it). Types overriding `ToString()` (records
included) keep their own rendering; nesting stops at 3 levels, collections at 8 elements.

```
server=SellCargoResult { Gold = 10, Item = "ore", Line = CargoLine { Quantity = 5 }, Ids = [1, 2, 3] }
```

Shorten project-wide (nested types → `<TypeName>`, collections → `[N items]`):

```csharp
[assembly: SharedMetaDiagnosticsOptions(DesyncValues = DesyncValueDetail.Short)]
```

### Deep Desync Activation

**Experimental.** A diagnostic to switch on while investigating, not something to ship enabled. The
`_PatchTracked` copy is a rewrite of the service class against a wrapper-typed `State`: some bodies
don't compile against it, and some compile but record a patch the server didn't, which reports a
desync in the diagnostics rather than in the game. Opt in per service, verify that service, iterate.

Two independent halves, both required — neither alone produces a report:

```csharp
// Build: which services CAN report (emits the _PatchTracked copy + the client-side comparison)
[MetaServiceImpl(typeof(IPartyService), typeof(PartyState), DeepDesync = true)]

// Runtime: who it is switched ON for
services.Configure<EntityGrainOptions>(o => o.DeepDesyncMode = DeepDesyncMode.Forced);
```

`DeepDesyncMode`: `Off` (nobody; a client request is refused, not merged — the kill switch),
`PerPlayer` (default — only players flagged on `DesyncReportGrain`, written by `SetDeepDesyncAsync`
or admin tooling, read once at SessionConnect), `Forced` (everyone on the silo).

A flag change applies **immediately**, mid-session included, and is stored so it survives reconnects.
Safe under in-flight calls: a CRC is compared only when both ends produced one for the same call, so
a call that already started built no tree and is not examined. `SetDeepDesyncAsync` returns false
when the silo can't honour the request (`Off`, or `Forced` asked to switch off) rather than
accepting and ignoring it. With the analysis off the client runs the plain service and builds no
patch tree, so
a build carrying the attribute costs nothing while nobody is looking. Both sides log at startup: the
silo lists services able to report, the client logs the session verdict plus its own coverage.

Broadcasts carry a CRC whenever the server already built a patch tree (also true for `ServerPatch`
and fan-out), and an analysed client verifies its **replay** against it — that's how a divergence
from another player's call becomes visible. `StateBytes` / `PatchBytes` broadcasts are not checked:
the client computes nothing there, it applies what the server sent.

---

## Granular Collection Patches (0.9.0+)

When a service has a `{Impl}_PatchTracked` copy (via `[MetaServiceImpl(DeepDesync = true)]` **or**, since 0.24.2, because it's force-patch-able — see *ServerPatch → Patch-tracking copy*), collections use a fine-grained patch representation instead of dumping the whole collection on every mutation: lists as ops, dictionaries per entry, hash sets per item, arrays per element. The rules for helpers, raw objects and adapters below apply to both.

### List of sub-wrappable elements

If `T` in `List<T>` has its own `[MemoryPackOrder]` properties (i.e. it's "sub-wrappable"), the generator emits a specialized `{Element}PatchableList` nested inside the parent `{State}PatchWrapper`. The indexer hands out `{Element}PatchWrapper` bound to a per-element subtree node:

```csharp
[MemoryPackable]
public partial class Hero
{
    [MemoryPackOrder(0)] public int Id { get; set; }
    [MemoryPackOrder(1)] public int Exp { get; set; }
    [MemoryPackOrder(2)] public List<Item> Equipment { get; set; } = new();
}

[MemoryPackable]
public partial class PartyState : ISharedState
{
    [MemoryPackOrder(0)] public List<Hero> Heroes { get; set; } = new();
}

[MetaServiceImpl(typeof(IPartyService), typeof(PartyState), DeepDesync = true)]
public partial class PartyService : IPartyService
{
    private PartyState state => State;

    public void AwardExp(int heroIndex, int amount)
    {
        // hero is HeroPatchWrapper in the _PatchTracked copy.
        // The += writes a Field child terminal at Heroes/[heroIndex]/Exp.
        // Other heroes are NOT touched in the patch.
        state.Heroes[heroIndex].Exp += amount;
    }

    public void EquipItem(int heroIndex, Item item)
    {
        // Two-level nesting: outer indexer creates an element subtree at
        // Heroes/[heroIndex], inner Equipment.Add records a structural Insert op
        // on Heroes/[heroIndex]/Equipment. The rest of the party is untouched.
        state.Heroes[heroIndex].Equipment.Add(item);
    }
}
```

### Helpers, raw objects and adapters

In the `_PatchTracked` copy state values are wrappers; the original code keeps raw types. Everything compiles; what the copy cannot follow travels whole and is reported:

- **The service's own methods** are retyped in the copy (signatures, typed locals): `Hero? FindById(int id)` returns `HeroPatchWrapper` there. Use `var` for locals.
- **Static helpers in `partial` classes** get a generated wrapper overload: pass-through when the helper only reads its arguments, a tracked copy of its body when it writes. Copies are trial-compiled; one that fails is dropped and its callers fall back as below.
- **Anything else receiving a raw state object** (a helper in a non-`partial` class, another assembly, a store into a raw field) gets it through the wrapper's `[PatchFallback]` conversion: the object is marked whole and final, and **SMPATCH002** reports the line with the fix — make the class `partial`, add a wrapper overload, declare the member on the `partial` wrapper, or `[PatchWhole]` on the parameter / method to accept whole and silence it.
- Arguments only read are passed raw and unmarked (`PatchRead.Raw`).

```csharp
public static partial class HeroRules            // partial → tracked overload generated
{
    public static void Award(Hero hero, int exp) => hero.Exp += exp;
}

public void AwardExpById(int heroId, int amount)
{
    var hero = state.Heroes.FirstOrDefault(h => h.Id == heroId);   // HeroPatchWrapper in the copy
    if (hero != null) HeroRules.Award(hero, amount);                // patch: Heroes/[i]/Exp only
}
```

**Opaque member types** (serialized member with a non-public setter, a ref indexer, an API of its own — e.g. an `EnumArray`) cannot be wrapped: they are terminals, travel whole when written, and get **SMPATCH001**. Fix with an adapter:

```csharp
[PatchAdapter(typeof(BagPatchAdapter<,>))]   // foreign type: [assembly: PatchAdapter(typeof(Bag<,>), typeof(BagPatchAdapter<,>))]
public sealed partial class Bag<TKey, TValue> where TKey : struct, Enum { /* private setter, ref indexer */ }

public sealed partial class BagPatchAdapter<TKey, TValue> : PatchAdapter<Bag<TKey, TValue>>
    where TKey : struct, Enum
{
    public TValue this[TKey key]
    {
        get => Raw[key];
        set { Raw[key] = value; MarkChanged(); }   // member travels whole, serialized once at the end of the call
    }
}
```

The generator completes the adapter (constructor, conversions). `MarkWholeAndGetRaw()` hands out the raw object for code the adapter does not cover.

**SMPATCH003** (patched states only): a collection of collections, abstract / interface elements or members, a struct holding a mutable reference, `Queue` / `Stack` / `SortedDictionary`, a `[Tracked]` field of a collection or class type — in-place changes there are invisible; assign a new value instead.

### Structural ops

`Add` / `Insert(idx, ...)` / `RemoveAt(idx)` / `Remove(item)` / `Clear()` and indexer assignment all record individual `PatchListOp` entries on the collection node's `StructuralOps` list. Phase 2 supports:

| Method | Op kind | Notes |
|--------|---------|-------|
| `Add(item)` | `Insert` | Index = `Count - 1` after the add |
| `Insert(idx, item)` | `Insert` | Sender shifts existing element children's indices forward |
| `RemoveAt(idx)` | `RemoveAt` | Sender drops element child at `idx` and shifts higher indices down |
| `Remove(item)` | `RemoveAt` | Resolved to index via `IndexOf` |
| `list[i] = value` | `Set` | Drops in-place mutations for that index (element wholesale replaced) |
| `Clear()` | `Clear` | Drops all element children and prior structural ops |
| `Sort` / `Reverse` / `AddRange` / `RemoveAll` / etc. | `FullReplace` | Falls back to packing the whole list |
| `state.Heroes = newList` | `FullReplace` | Wholesale field reassignment records a `FullReplace` op (clears prior ops/element children on the node first) |

All applied in submission order on the receiver via `CollectionPatchApplier.Apply<T>(...)`.

**Invariant:** list-typed patch nodes never carry a terminal `Value`. Wholesale replacement is just another op in the `StructuralOps` stream, which means **assign-then-mutate in the same call is supported**:

```csharp
state.Cells = new List<byte>(totalCells);   // FullReplace op (empty list)
for (int i = 0; i < totalCells; i++)
    state.Cells.Add(0);                      // chained Insert ops
state.Cells[5] = wallValue;                  // chained Set op
```

The receiver applies `FullReplace` → `Insert` × N → `Set` in order, so the final list matches the sender.

### Mixed structural + element mutations

```csharp
public void MixedShift(int firstIdxToRemove, int targetHeroId, int expDelta)
{
    var target = FindById(targetHeroId);          // service helper `Hero? FindById(int)`, retyped in the copy
    if (target != null) target.Exp += expDelta;   // element subtree at current index
    state.Heroes.RemoveAt(firstIdxToRemove);       // shifts target's element child down
}
```

`RemoveAt` automatically calls `ShiftElementChildren` on the collection node, so the element subtree for `target` ends up at the correct post-removal index. The receiver applies the structural op first, then the element subtree at the now-canonical index.

### Scalar lists also benefit

`PatchableList<T>` (for `List<int>`, `List<byte>`, `List<string>`, etc.) also uses op-based recording in 0.9.0. A single `state.Cells[5] = newValue` writes one `Set` op instead of dumping the entire array — important for things like `List<byte> Cells` map data in Expedition.

### Dictionaries, sets and arrays

| Collection / operation | Patch |
|---|---|
| `State.Players[id].Gold += 5` (value has a wrapper) | entry `{id}` with `Gold` only (`PatchChildKind.EntryByKey`, key in `PatchNode.Key`) |
| `dict[id] = v`, `Add`, `TryAdd` | entry `{id}` with the value as it is at the end of the call |
| `dict.Remove(id)` | `EntryRemoved` for `{id}` |
| `dict.Clear()` | a `Clear` op, then the entries set afterwards |
| `HashSet.Add` / `Remove` | that item (as an entry key / `EntryRemoved`); `Clear` an op; bulk ops (`UnionWith`, `RemoveWhere`…) the whole set |
| `arr[i] = x` | element `i`; with a wrapped element type, writes into it ship the written fields under `[i]` |
| raw access (`Inner`, SMPATCH002), `SetDirty()`, reassigning the field | the whole collection, packed in key order |

With a sub-wrappable `V` / `T` the indexer, `TryGetValue`, `Values` and enumeration hand out `{Element}PatchWrapper`. Nodes are created by writes, not reads: iterating `Values` and reading fields adds nothing. Values are serialized once, when the patch is finalized (`PatchNode.Prune`). The patch tree travels in its own format (`PatchCodec`), the same for MemoryPack and MessagePack projects — never serialize `PatchNode` with `IMetaSerializer`.

**Iteration order is not replicated.** After per-entry patches the client has the same entries, not necessarily the same order. Desync tooling compares content: patch entries are sorted by key, whole dictionaries / sets are packed in key order, and `DeepStateCheck` uses the generated `{State}CanonicalHash` (dictionaries and sets hashed as unordered). A member type the hash cannot walk is hashed through its bytes; if it visibly holds a dictionary or set, **SMHASH001** — implement `ICanonicalHashable`. Logic that depends on the order is a bug: see *Common Desync Causes*, item 3 (SMORDER001–003, `.Unordered()`).

---

## Session Health & RPC Ordering

### Server-side RPC Ordering

RPC calls of a session always reach entity grains in `RequestId` order (the order the client ran them optimistically), whatever the transport does on the way (HTTP polling, parallel resends, `Task.Run` pipelines). `SessionManagerGrain` parks out-of-order calls in a fixed-capacity ring buffer and drains them when their predecessor arrives; the inline call and the drained ones come back in one `SessionResponse`. Every id takes its turn: refused calls (`ISessionManager.RejectRequestAsync` from the handler), calls to unsubscribed entities and failed calls become error ops and the next ids still run. An unreachable session answers `SessionErrorKind.Retryable` and the client resends. A resend never runs twice: cached response, or an error op once the cache is gone. Queries and signals bypass the session and go straight to the entity grain.

```csharp
services.Configure<SessionManagerOptions>(o =>
{
    o.StashCapacity = 256;               // default
    o.SoftStallNotifyTimeout = TimeSpan.FromMilliseconds(500);
    o.HardStallNotifyTimeout = TimeSpan.FromSeconds(10);
    o.MaxStallDuration = TimeSpan.FromMinutes(5);   // then the session ends (Stall)
    o.StallTickInterval = TimeSpan.FromSeconds(1);
});
```

### Stall Notifications

When an ordering gap stays open beyond `SoftStallNotifyTimeout`, the server pushes a `StallNotification` to the client through the existing observer channel. The client routes it to `ISessionHealthListener`:

```csharp
public interface ISessionHealthListener
{
    void OnSessionStalled(StallNotification notification);    // Stalled or TimeoutPending
    void OnSessionRecovered(StallNotification notification);  // gap closed
}

new MetaClient(connection, serializer, new MetaClientOptions
{
    SessionHealth = new MyStallUiListener(),  // shows "syncing…" / prompt
});
```

Stages:
1. **`StallStage.Stalled`** — first notification (after `SoftStallNotifyTimeout`). UI shows a low-key indicator.
2. **`StallStage.TimeoutPending`** — second notification (after `HardStallNotifyTimeout`). UI may prompt the user.
3. **`StallStage.Recovered`** — gap closed; hide UI.

After `MaxStallDuration` the server **ends the session** and the client starts over by itself — the missing predecessor was lost for good, and going on risks a desync. Stash overflow (more than `StashCapacity` simultaneously parked requests) also terminates immediately.

> **Note:** a grain timer sends the notifications (`StallTickInterval`), so a client that has stopped sending is told as well.

### Client-Side Connection Health (0.10.0+)

`IConnectionHealthListener` monitors pending RPC age on the client. Works even when server is unreachable.

```csharp
new MetaClient(connection, serializer, new MetaClientOptions
{
    ConnectionHealth = myHealthListener,       // IConnectionHealthListener
    ConnectionHealthOptions = new()            // SoftTimeoutMs=1000, HardTimeoutMs=5000, RetryIntervalMs=2000
});
```

- **Auto-retry**: client resends all pending requests every `RetryIntervalMs` when oldest exceeds `SoftTimeoutMs`. Primary packet-loss recovery — no server dependency.
- **`ResumeSessionAsync()`**: restore session without restart (same `sessionId`, missed packet recovery).
- **`DebugConnectionWrapper`**: wraps `IConnection` for latency/loss/disconnect simulation. `PacketLossMode.ConnectionDrop` (SignalR) vs `RequestHang` (HTTP polling). `SimulateTemporaryDisconnectAsync(ms)` for metro-style testing.
- **`DiagnosticsLog`**: `Action<string>` on `ClientDispatcher` for file-based request lifecycle tracing (SEND/RECV/CONFIRMED/AUTO_RETRY/RESEND).

### Idempotent Calls Across a Lost Session (0.51.0+)

A session is lost when its silo goes down or the server lost an answer the client waits for. By default calls pending at that moment fail with `SessionLostException`. Opt in to keep them:

```csharp
[MetaService(StateType = typeof(RoomState), Idempotent = true)]   // every Optimistic and CrossOptimistic method
public interface IRoomService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)] void ApplyPlayerActions(PlayerActions actions);
    [MetaMethod(Mode = ExecutionMode.Optimistic, Idempotent = false)] void Cosmetic(int id); // opt out
}

new MetaClient(connection, serializer, new MetaClientOptions
{
    PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent,
});
```

- Each idempotent call carries a key (client process id + counter). The entity stores the highest applied key per player **in its own state record**, so a repeat is answered as already applied without running it, even after a hard kill.
- The kept calls are sent in order in the new session before new calls, after `Reconnect` (re-predicted on the new states) and after `Restart`. Non-idempotent calls still fail.
- `CrossOptimistic` (0.56.0+): exactly once on every entity the call changes; such calls are always written, whatever the persistence policy. The server repeats an idempotent call that got no answer (`SessionManagerOptions.UnansweredCallTimeout`, `EntityGrainOptions.UnansweredCrossCallTimeout`).
- Optimistic and CrossOptimistic only: a repeat returns no result. Marks live `EntityGrainOptions.IdempotencyMarkRetention` (2 h), at most `IdempotencyMaxCallers` (256) players per entity.
- Independently of idempotency, pending Optimistic calls are re-predicted on any `Refreshed` snapshot (Resume after a gap, subscription reload) instead of being erased; re-predicted calls skip desync checks.
- All wire fields are optional: with an old server or a transport without the `clientInstanceId` overload the feature is simply off.

### Offline Play (0.56.0+, opt-in)

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions   // create on the main thread
{
    PlayerId = playerId,
    ClientAppVersion = "1.2.0",
    Offline = new OfflineQueueOptions                       // null = online only
    {
        Storage = new FileOfflineStorage(OfflineStoragePath.GetDefaultDirectory()), // omit = in memory only
        SyncListener = myOfflineUi,                         // IOfflineSyncListener
    }
});

var boot = await client.StartOfflineFirstAsync();           // or ConnectOrStartOfflineAsync(timeout)
if (boot == OfflineConnectResult.NoOfflineCache || boot == OfflineConnectResult.RequiresOnlineDrainForUpgrade)
    await client.ConnectAsync();                            // nothing to play offline yet
```

- **What works offline:** `Optimistic` and `CrossOptimistic` calls run locally and are queued. `Server` calls wait for the network; cancel unsent ones with `using (client.WithCallCancellation(ct))`. Everything is sent in the original order.
- **Mark offline methods `Idempotent = true`.** Only idempotent calls go to the journal on disk and survive an app restart, a lost session after they were sent, or a repeat.
- **Status:** `ConnectionStatus.WaitingForNetwork` once reconnect attempts run out; the client probes every `NetworkWaitProbeIntervalMs`. Call `TryReconnectNowAsync()` on app focus. `ConnectAsync()` can return in this status: check `IsSessionConnected`. `Connected` is raised for every opened session, the first included; only the detail `"Session restarted"` means the entities have to be opened again.
- **Save on pause / quit:** `await client.SaveOfflineCheckpointsAsync()`, online too.
- **Saved by default:** `EntityScope.Private` states only. A `Shared` / `Global` type needs `CheckpointStateTypes` and `MaxWalAge` below the server's `IdempotencyMarkRetention`. A `CrossOptimistic` call is saved only if every entity it changes may be.
- **The server must allow it:** `services.Configure<EntityGrainOptions>(o => o.OfflineReplayWindow = TimeSpan.FromHours(24))` on every silo. Zero (the default) = off: nothing is saved, and a client that starts a session drops its unsent offline progress for good (`IOfflineSyncListener.OnOfflineProgressRefused`). Never turn it off in a live game without asking.
- **Time:** with the window set, idempotent `Optimistic` / `CrossOptimistic` calls run at the time the player made them, on every scope. Other calls sent more than 30 s late run at the current time. Guard elapsed time with `Math.Max(0, ...)`: server events and other players may have written a later time.
- **After an app upgrade** `ConnectAsync()` first sends the old build's journal. On `OfflineWalDrainException` with `ServerResponded` ask the player, then `DiscardOfflineProgressAsync()` and connect again; never discard silently.
- `OfflineStoragePath` is Unity only (asmdef `SharedMeta.Client.Config`); elsewhere pass any directory of your own. `FileOfflineStorage` is not supported on WebGL.

---

## Pitfalls to Avoid

1. **Missing `partial`** — source generator cannot extend the class, build fails
2. **Missing `[MemoryPackOrder(n)]`/`[Key(n)]`** — serializer uses source declaration order, reordering or inserting fields breaks deserialization
3. **Using `System.Random`** — guaranteed desync between client and server
4. **Forgetting serializer attribute on nested types** (`[MemoryPackable]`/`[MessagePackObject]` + `[MemoryPackOrder]`/`[Key]`) — serialization exception at runtime
5. **Calling async I/O in service methods** — services run synchronously inside the state mutation
6. **Modifying state outside service methods** — bypasses replay tracking, causes desync
7. **Reusing `[MemoryPackOrder(n)]`/`[Key(n)]` after removing fields** — safe to skip numbers, but never reuse old values for new fields
8. **Using `float`/`double` in Optimistic logic** — platform-dependent, causes desync
9. **Using `DateTime.Now`** — clock difference between client and server
10. **Dictionary / HashSet iteration in client-run logic** — the order is not replicated; use `OrderBy`, or `.Unordered()` when the result does not depend on it (SMORDER001–003)
11. **Ignoring SMPATCH001 / SMPATCH002 / SMPATCH003** — the patch is still correct but ships whole objects (001/002) or misses in-place changes (003); apply the fix the warning names

---

## Generated-Code Marker (`[GeneratedFromMetaMethod]`, 0.16.0+)

Every method emitted as a mirror of a `[MetaMethod]` is stamped with `[GeneratedFromMetaMethod(typeof(IFoo), "Bar")]`. Appears on `*ApiClient.{Name}Async/Sync/Signal`, `*EntityQueryApi.{Name}Async`, the `{I}EntityCaller` cross-entity proxy interface, and its `*EntityRecorder` / `*EntityReplayer` / `*LocalEntityCaller` runtime implementations. Carries `(Type ServiceInterface, string MethodName)` — a `typeof()` reference so it survives interface rename. Runtime-inert; consumed only by tooling such as the [Rider plugin in `SharedLibs/RiderPlugin`](https://github.com/CoreGameIO/SharedLibs/tree/main/RiderPlugin), which uses it to bridge Find Usages and Go to Declaration between the user-authored `[MetaMethod]` and every generated counterpart.
