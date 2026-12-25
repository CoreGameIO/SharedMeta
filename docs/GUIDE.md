# SharedMeta Framework Guide

Complete technical reference for the SharedMeta framework. Covers all subsystems, configuration options, and patterns.

> This document serves both as a developer guide and as context for AI code assistants working with the codebase.

## Table of Contents

0. [Quick Start (5 Minutes)](#0-quick-start-5-minutes)
1. [Architecture Overview](#1-architecture-overview)
2. [Shared State & Services](#2-shared-state--services)
3. [Static Game Configuration](#3-static-game-configuration)
4. [Execution Modes & Replay](#4-execution-modes--replay)
5. [Deterministic Random](#5-deterministic-random)
6. [Cross-Entity Calls](#6-cross-entity-calls)
6.5. [Server-Only Services (Bridges)](#65-server-only-services-bridges)
6.6. [Stateless Meta Services](#66-stateless-meta-services)
7. [Triggers & Subscribers](#7-triggers--subscribers)
8. [Push-Based Change Tracking](#8-push-based-change-tracking)
9. [Argument Transformers](#9-argument-transformers)
10. [Transport Configuration](#10-transport-configuration)
11. [Serialization](#11-serialization)
12. [Session Management](#12-session-management)
13. [Authentication](#13-authentication)
14. [Persistence Configuration](#14-persistence-configuration)
15. [Orleans Backend](#15-orleans-backend)
16. [Server Setup](#16-server-setup)
17. [Client Setup](#17-client-setup)
18. [Matchmaking (Lobby)](#18-matchmaking-lobby)
19. [Desync Diagnostics & Common Pitfalls](#19-desync-diagnostics--common-pitfalls)
20. [Code Generation Reference](#20-code-generation-reference)
21. [Attribute Reference](#21-attribute-reference)
22. [Testing](#22-testing)
23. [Capability Overview](#23-capability-overview)
24. [Tutorial: Building Your First Service](#24-tutorial-building-your-first-service)
25. [Example: Expedition (Cross-Entity Economy)](#25-example-expedition-cross-entity-economy)
26. [Architecture Decisions](#26-architecture-decisions)

---

## 0. Quick Start (5 Minutes)

A minimal "Hello World" service in 5 steps — from zero to a working client-server call.

### Step 1: Define State

```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public int Counter { get; set; }
}
```

### Step 2: Define Service Interface

```csharp
[MetaService(StateType = typeof(GameState))]
public interface IGameService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    int Increment(int amount);
}
```

### Step 3: Implement

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    // State is auto-injected by the source generator
    public int Increment(int amount)
    {
        State.Counter += amount;
        return State.Counter;
    }
}
```

Build the project — the source generator produces `GameServiceDispatcher`, `GameServiceApiClient`, and DI extensions automatically.

### Step 4: Server (Program.cs)

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();
    silo.AddFileGrainStorage("Default", o =>
    {
        o.RootDirectory = "./data";
        // Saves states through IMetaSerializer. The default, the Orleans serializer, needs
        // [GenerateSerializer] and [Id(n)] on every state.
        o.UseOrleansSerializer = false;
    });
    silo.ConfigureServices(services =>
    {
        services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());
        services.ConfigureMeta(); // Generated: registers providers and factories
    });
});
builder.Services.AddSignalR();
var app = builder.Build();
app.MapHub<MetaHub>("/meta");
app.Run();
```

### Step 5: Client

```csharp
var client = new MetaClient(
    new SignalRConnection("http://localhost:5000/meta"),
    new MemoryPackMetaSerializer()
);
client.Resolver.RegisterAllServices(); // Generated
await client.ConnectAsync();

var api = await client.GetGameServiceAsync("game-1"); // Generated extension; "game-1" is the entity id
var result = await api.IncrementAsync(5);     // Executes locally + sends to server
Console.WriteLine($"Counter: {result}");      // Counter: 5
```

**Unity?** Use **Tools > SharedMeta > Project Wizard** — it generates all of the above in one click. See [Tutorial](#24-tutorial-building-your-first-service) for a detailed walkthrough.

---

## 1. Architecture Overview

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

**Data flow for an RPC call:**

1. Client calls `api.AttackAsync(card)` (generated API client)
2. Args serialized, sent via `IConnection.RpcCallAsync()`
3. Server `SessionManagerGrain` routes to `EntityGrain`
4. `EntityGrain` increments sequence, calls `MetaProvider.HandleCallAsync()`
5. `MetaProvider` sets up context (Random, ServerRandom, Replay recording)
6. Generated dispatcher routes to `CardGameService.Attack(card)`
7. Result + replay payload returned up the chain
8. `EntityGrain` broadcasts to other subscribers, returns result to caller's `SessionManager`
9. `SessionManager` bundles broadcasts with RPC response, assigns session sequence number
10. Client receives response, replays locally, returns result to game code

---

## 2. Shared State & Services

### State Definition

State classes implement `ISharedState` and need a transport serializer attribute:

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]  // or [MessagePackObject], or both
public partial class GameState : ISharedState
{
    [MemoryPackOrder(0)] public int Score { get; set; }
    [MemoryPackOrder(1)] public List<Player> Players { get; set; } = new();
    [MemoryPackOrder(2)] public GamePhase Phase { get; set; }
}
```

`[MemoryPackOrder(n)]` (or `[Key(n)]` for MessagePack) provides version tolerance — you can add new fields without breaking existing persisted state. `GenerateType.VersionTolerant` ensures MemoryPack stores field orders explicitly, allowing safe addition/removal of fields in persisted data.

**Persistence vs transport serialization.** The transport serializer (`IMetaSerializer` — MemoryPack or MessagePack) carries state over the wire and into replay payloads. On the server, persisted grain state passes through whatever **Orleans storage provider** you registered (Azure Tables, Redis, ADO.NET, the bundled `FileGrainStorage` in its default Orleans mode, etc.) — those providers use the **Orleans serializer**, which requires `[GenerateSerializer]` + `[Id(n)]` on every type that ends up in persisted grain state, including your `ISharedState` and the DTOs nested inside it. The Unity package ships `Orleans.Stubs` with no-op `[GenerateSerializer]` / `[Id]` attributes, so client-side code compiles without referencing the real Orleans NuGets.

If you only ever use `FileGrainStorage` with `UseOrleansSerializer = false`, you can skip the Orleans attributes — persistence will then go through `IMetaSerializer` and only the MemoryPack/MessagePack attributes matter. For any production-grade storage provider, add the Orleans attributes.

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
    int CardsInHand();   // client-side read over State, no RPC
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
    // public IRandomService RandomService { get; set; }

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

Use `[MetaInit]` on a method in your `[MetaServiceImpl]` class to initialize or migrate state. Two signatures are supported — the generator detects the parameter count and emits the matching call shape:

```csharp
// Legacy single-arg form
[MetaInit] public Task<int> Init(int version) { ... }

// Two-arg form (0.19.0+) — also receives the target schema for this step
[MetaInit] public Task<int> Init(int version, int target) { ... }
```

The two-arg form pairs naturally with `[MetaStateVersion]` migration breakpoints (see [Per-Client Config Branches & State Migration](#per-client-config-branches--state-migration)) — `target` is the schema version the framework wants to reach in this call.

**Fresh vs persisted entities.** A fresh entity (`version == 0`) gets **one** call with `target` = the highest schema its client allows — build the current shape directly and return `target`. A persisted entity gets one call per remaining schema, in ascending order. Every call — fresh or migration — sees the configs of the client that triggered it, never a historical branch:

```csharp
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState))]
public partial class ProfileServiceImpl : IProfileService
{
    [MetaInit]
    public Task<int> InitState(int version, int target)
    {
        if (version == 0)
        {
            // Fresh entity — create directly at `target` with the current balance.
            State.Energy   = Config.StartEnergy;
            State.Money    = Config.StartMoney;
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(target);
        }
        if (version < 2 && target >= 2)
        {
            // 1→2 migration of a persisted entity.
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(2);
        }
        return Task.FromResult(version);
    }
}
```

If init returns less than `target` (e.g. the one-arg ladder style `if (version < 1) { …; return 1; }`), the framework continues with the per-step calls — so a migration step must then also be correct for a just-created entity.

**When `[MetaInit]` runs (changed in 0.19.0):**
- **Activation no longer drives migration.** `OnActivateAsync` only loads persisted state.
- First-time init and lazy migration run from `SubscribeAsync` (when a client subscribes) and from `HandleCallAsync` / `HandleQueryAsync` (when a method is dispatched). Both paths migrate as far as [the client version the entity runs under](#which-client-version-an-entity-runs-under) goes.
- For services with `[MetaInit]` but no `[MetaStateVersion]`, the generator emits a minimal lazy-init path that runs `Init` exactly once on first interaction.
- Returned version is saved to `EntityGrainState.Version`.
- Persistence only happens when a player interacts with the entity (the `_isDirty` flag is not set by init alone) — this prevents creating persistent state for grains that were activated but never used.

**Signatures:** `Task<int> MethodName(int version)` or `Task<int> MethodName(int version, int target)`. Returns the new version.

**Available during `[MetaInit]`:**
- `Context.Random` and `Context.ServerRandom` — available for deterministic initialization (e.g., map generation)
- `Config` / `[ServiceConfig]` accessors — resolved for the client version the entity runs under, exactly as the methods see them. Never a historical transition branch.
- `Context.Version` — current schema version (the source version of this step).
- `Context.ConfigVersions` — the versions matching those configs.
- `State` — the entity state to initialize/migrate

**Note:** `[MetaInit]` is a server-only step. Random values used during init are not replayed on the client — the client receives the already-initialized state snapshot.

### Normalizing Loaded State (`IStateLoadedHook`)

For values missing in old records — typically a member added after records were written, which deserializes as `null` — implement `IStateLoadedHook` on the state instead of bumping a schema version:

```csharp
public partial class ProfileState : ISharedState, IStateLoadedHook
{
    [Key(5), MemoryPackOrder(5)] public List<string> Badges { get; set; } = new();

    public bool OnLoadedFromStorage()
    {
        if (Badges != null) return false;
        Badges = new List<string>();
        return true;   // changed — persist on deactivation
    }
}
```

- Runs on the server once per entity activation, right after the state is read from storage and **before** `[MetaInit]` / migrations, so they see the normalized state. Also runs on the default state of an entity that has no record yet.
- Server-only. Clients never deserialize state on their own — every snapshot comes from the server — so they always receive the normalized values.
- Return `true` when anything changed: the entity is persisted on deactivation even without calls (no immediate write; never for an entity without a record). Stored records converge, and the normalization can later be removed.
- Must be idempotent and use only the state itself — no `Context`, random, time or services. Condition on **absence** (`??=`), not emptiness: `if (Items.Count == 0)` also fires after gameplay legitimately emptied the collection.
- Not for derived caches or indexes over state: methods, ServerPatch appliers and replay mutate the state afterwards without rebuilding them. Not for versioned data transforms — those belong in `[MetaInit]`.

---

## 3. Static Game Configuration

Static game configuration allows defining balance parameters, level data, and other read-only data separately from entity state. Config is provided by the server and available in service methods through the accessor named by the service's `[ServiceConfig]` declaration.

### Defining a Config Type

Mark a class with `[MetaConfig]`:

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
public partial class GameConfig
{
    [Key(0), MemoryPackOrder(0)] public int MaxEnergy { get; set; } = 100;
    [Key(1), MemoryPackOrder(1)] public int EnergyRegenMinutes { get; set; } = 5;
    [Key(2), MemoryPackOrder(2)] public int StarterGold { get; set; } = 500;
}
```

### Linking Config to a Service

Declare it on the interface with `[ServiceConfig]`; the name becomes the generated accessor:

```csharp
[MetaService(StateType = typeof(GameState))]
[ServiceConfig(typeof(GameConfig), "Config")]
public interface IGameService : IMetaService { ... }
```

`[ServiceConfig]` is the only way to bind a config (the former `[MetaService(ConfigType = …)]`, `DefaultConfig`, `[MetaConfig(Default = true)]` and `Context.Config` were removed in 0.50.0). A service can declare several configs — see [Multiple Configs](#multiple-configs-serviceconfig).

### Accessing Config in Service Code

The source generator injects a typed property named after the `[ServiceConfig]` entry:

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    // Auto-injected by generator:
    //   protected GameConfig Config { get; }   // from [ServiceConfig(typeof(GameConfig), "Config")]

    public bool RegenerateEnergy()
    {
        if (State.Energy >= Config.MaxEnergy) return false;
        State.Energy = Math.Min(State.Energy + 1, Config.MaxEnergy);
        return true;
    }
}
```

Config is also available during `[MetaInit]`:

```csharp
[MetaInit]
public Task<int> InitState(int version)
{
    if (version < 1)
    {
        State.Gold = Config.StarterGold;
        return Task.FromResult(1);
    }
    return Task.FromResult(version);
}
```

### Config Versioning (`MetaConfigVersion`)

Config uses a three-part version: `Major.Minor.Patch` (extended from `Major.Minor` in 0.19.0).

- **Major** = schema version. Changes when config structure changes (requires client update).
- **Minor** = data version. Changes when config values change (same schema).
- **Patch** = hotfix version. A `[MetaConfigVersion]` rule whose config patch is `*` or `N+` resolves to the latest published patch of the branch (`IMetaConfigProvider.ResolveLatestMatching`).

```csharp
public partial struct MetaConfigVersion : IComparable<MetaConfigVersion>, IEquatable<MetaConfigVersion>
{
    public int Major { get; set; }
    public int Minor { get; set; }
    public int Patch { get; set; }
}
```

`MetaConfigVersion.Parse("1.2.3")` is lenient (an unreadable patch reads as 0, failure returns `default`) — right for client app versions; `TryParse` is strict (`M.m` or `M.m.p` of digits) — right for versions to publish or fetch. Comparison operators (`<`, `<=`, `>`, `>=`, `==`) compare component-wise. `default(MetaConfigVersion) == (0, 0, 0)`.

### Server-Side Config Provider

Implement `IMetaConfigProvider<TConfig>` and register in DI:

```csharp
public class GameConfigProvider : IMetaConfigProvider<GameConfig>
{
    // 0.21.0+: no CurrentVersion. The provider serves bytes for any requested
    // version; "which version applies" is decided per-call by the framework from
    // the caller's client app version (or, for [EntityScope(Global)] entities,
    // from IConfigVersionResolver.CurrentClientVersion). For Orleans-backed,
    // hot-reloadable storage use BroadcastingConfigProvider<TConfig> + IConfigRegistry
    // (services.AddSharedMetaConfigVersioning()).

    public GameConfig GetConfig(MetaConfigVersion version)
    {
        // Return config for the requested version (load from files / DB / etc.)
        return new GameConfig();
    }

    public string? GetDownloadUrl(MetaConfigVersion version)
    {
        // Return URL for client to download this config version.
        // Return null if config is bundled with the client.
        return $"https://example.com/config/{version.Major}/{version.Minor}";
    }
}

// In server setup:
builder.Services.AddSingleton<IMetaConfigProvider<GameConfig>>(new GameConfigProvider());

// Also register inside Orleans ConfigureServices:
services.ConfigureMeta(svc =>
{
    svc.AddSingleton<IMetaConfigProvider<GameConfig>>(configProvider);
});
```

### Per-Call Config Resolution

Every call resolves each `[ServiceConfig]` version before dispatch; which version depends on the entity's [`EntityScope`](#entity-scope-entityscope):

- **Private / Shared with somebody subscribed** — the version the session is **pinned** to (runtime-only, dropped when the last subscriber leaves). Every call runs under it, whoever makes it.
- **Global** — `IConfigVersionResolver.CurrentClientVersion`'s branch, for everyone.
- **Private / Shared with nobody subscribed** — the entity's own version, not the caller's: the owner's, or the one a shared entity last ran under. See [Which client version an entity runs under](#which-client-version-an-entity-runs-under).

Flow on each call:

1. The version is resolved as above; a client version maps to a config version through the `[MetaConfigVersion]` rules on the config class (and the per-entity A/B hook, below). **Cached per grain** by client version — pin-free, so a pin set or cleared later never leaves a stale entry.
2. `resolved version → TConfig instance` is materialized through `IMetaConfigProvider<TConfig>.GetConfigAsync(version)` before dispatch (RPCs and queries, client- and server-originated). **Cached per grain by version**; the method body then reads it synchronously.
3. `MetaContext.Configs` holds that instance (and every other config of the state) for the duration of the call, and the response / broadcast carries the versions as `ExecutedConfigVersions`.
4. The per-grain caches invalidate when the provider's `PublishGeneration` moves (runtime publish / unpublish); the next call re-materializes via step 2, so an active entity picks up a publish without failing a call.

An async-backed provider (registry, DB, blob storage) only needs `GetConfigAsync` to fetch; its sync `GetConfig` may serve already-materialized versions and throw on a miss. `BroadcastingConfigProvider` replaces a republished version's cached instance before announcing it, so its sync reads (`[NoMigrate]` floor configs, migration steps, the HTTP config endpoint) never miss either.

`EntityGrainState.ConfigVersion` was **removed in 0.19.0** — `Id(6)` is reserved as a tombstone in the serialization contract so existing persisted data deserializes cleanly. Pins are runtime-only; nothing about the config version is persisted with the entity.

### Config-Dependent Mutations on Shared Entities

Broadcast-replay-based modes (`Optimistic`, `CrossOptimistic`, `Server`) **replay the method on other subscribers**, under the configs the call executed under on the server (`ExecutedConfigVersions`, fetched through the client's config provider). Two things to know:

- When a response names a version the subscriber has not materialized, its delivery and everything sequenced after it wait until the config downloads. Only a version whose download fails replays under the session's configs, with an error logged. A config provider must therefore not fetch through the same session.
- The subscriber's **code** must be able to run the body against that config. A client whose code predates a structural change is force-patched through `[MetaConfigStructureBoundary]` (see [Per-Client Config Branches](#per-client-config-branches--state-migration)).

**Rules of thumb** for a method that mutates state using `Config.X`:

- **Owned entities (`UserOwned`, `OwnerOnly`)** — single subscriber = caller. No broadcast divergence possible. `Optimistic` with `Config.X` is safe and idiomatic.

- **Shared entities (`Open`, `Authorized` with multiple subscribers)** — choose one of:
  1. **`ExecutionMode.ServerPatch` / `ServerReplace`** — server computes, broadcasts state diff (or full snapshot) instead of replay payload. Other subscribers apply the diff bytewise; their config is irrelevant. **Recommended for any shared mutation that uses `Config.X` in a formula.**
  2. **`[MetaStateVersion(..., Breaking = true)]` schema gate** — declare that schema N requires config ≥ X. Once the entity is at schema N, `IsClientConfigCompatible` rejects subscribers on lower configs (only for `Breaking = true` steps; a non-breaking step lets them in). All remaining subscribers are on the same branch, replay is consistent.
  3. **Config-stable formulas** — if the method's mutation doesn't depend on `Config` (e.g. `Move` just changes coordinates), no special mode is needed.

Methods that read `Config.X` but don't mutate state (queries, cosmetic reactions) are always safe across branches — different subscribers just get different views, no divergence.

### Config Version Resolver (A/B Tests, Gradual Rollouts)

`IConfigVersionResolver` is the per-server policy point for config-version selection. It owns two decisions: (a) the default *client app version* used by server-internal callers and `[EntityScope(Global)]` entities, and (b) which version of each config an entity adopts. Required by a state with configs that is `[EntityScope(EntityScope.Global)]`, or that the server itself calls when no client version is known (no pin, no known owner); a state without configs, its own or of a `[StatelessMetaService]` it uses, needs none.

```csharp
public class AbTestConfigResolver : IConfigVersionResolver
{
    // The framework substitutes this for the calling client version on server-internal
    // calls (timers, background jobs, server-only services) and on [EntityScope(Global)]
    // entities. Typically wired to the host's latest deployed client build.
    public string CurrentClientVersion => "2.0.0";

    public MetaConfigVersion ResolveVersion(
        string configTypeName, string stateTypeName, string entityId, MetaConfigVersion defaultVersion)
    {
        // `defaultVersion` is the client's branch per the config class's [MetaConfigVersion]
        // rules. Must be deterministic per entity — the result is cached per client version.
        if (configTypeName == typeof(BalanceConfig).FullName && StableHash(entityId) % 10 == 0)
            return new MetaConfigVersion(defaultVersion.Major, defaultVersion.Minor + 1);

        return defaultVersion;
    }
}

services.AddSingleton<IConfigVersionResolver>(new AbTestConfigResolver());
```

`ResolveVersion` runs for `Private` / `Shared` entities whenever a config resolves without a pin: when the pin is set, and on calls made while no pin is held. It is never called for `[EntityScope(Global)]` entities — every observer of a Global entity must see the same branch. The client follows: it materializes each config at the version the server shipped on subscribe.

### Multiple Configs (`[ServiceConfig]`)

A service can declare N configs, each independently versioned/published (own
`IMetaConfigProvider<TConfig>` / `IClientMetaConfigProvider<TConfig>`, own `[MetaConfigVersion]`
rules) — all symmetric, no privileged "primary". Unlike multi-config siblings
(`Get{Iface}SiblingAsync()`, see [Cross-Entity Calls](#6-cross-entity-calls)) or
`[StatelessMetaService]`'s sibling-style resolution, these resolve **synchronously in every
execution mode**, including `Optimistic`/`CrossOptimistic` where the client also executes the
method body predictively.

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

A service can declare zero, one, or many `[ServiceConfig]` entries — there's no minimum, and no
entry is treated as "the" config. The generator emits one named typed accessor per entry,
resolved **by type** (`Context.GetServiceConfig<TConfig>()`), so reordering the attributes is safe.

**One pool per entity.** The configs of an entity are the union of the `[ServiceConfig]` types of
every service on its state. On the server, `Context.Configs` holds all of them; on the client,
the subscribe materializes all of them once per entity, shared by every API client on it. A
client holding only `IShopService`'s API still replays a broadcast of a sibling service under that
sibling's own config. A config type with no registered client provider is skipped with a
warning; resolving a service that declares it then fails with the registration recipe.

**Wire shape:** config versions travel as `List<ConfigVersionEntry>` — `(TypeKey, Version)`, where
`TypeKey` is FNV-1a 64 over the config type's runtime `FullName` (`ConfigTypeKey.Of`). Receivers
look versions up by key; list order carries no meaning, and a type the receiver does not know is
ignored. This covers `MetaOperation.ExecutedConfigVersions`, the `CallResponse<T>` family, and
`SubscribeResponse` / `SessionConnectResponse`'s `ConfigVersions`.

**Per config type, uniformly:**
- **Pins** — `Private`/`Shared`-scope entities pin each config while somebody is subscribed
  (`EstablishConfigPinsFromClientVersion`); a later joiner sees the pinned branch, not their own
  resolved version. The pins are runtime-only, keyed by `typeof(TConfig).FullName`.
- **`[EntityScope(Global)]` substitution** — every config resolves under
  `IConfigVersionResolver.CurrentClientVersion` on a Global entity, so all observers see the
  same branch regardless of who's calling.
- **`[MetaStateVersion(N, "M.m", typeof(TConfig))]`** — the type is required. It may be a config
  no service binds (a gate-only config); `ConfigureMeta()` still registers and catalogues its
  provider. `[NoMigrate]` runs each gated config at the highest branch not requiring migration
  past the entity's schema (fetched asynchronously before the call), and the Breaking-schema compat
  gate rejects old clients with
  `FeatureRequirement.MinRequiredVersion = "{ConfigType} >= {M.m}"`.
- **`[MetaConfigStructureBoundary]`** — evaluated against the pinned and client-natural versions
  of the config that declares it; force-patches only the services binding that config.
- **Replay under the executed versions** — the server ships the versions a call ran under; the
  client replays (`Server` responses, `ServerPatch`/`ServerReplace` fallbacks, broadcasts and
  trigger ops) under configs at those versions. Delivery of a response that names a version not
  materialized yet waits for its download; a failed download replays under the session config.
- **Refreshed subscriptions** — a resumed subscription that comes back at other versions
  re-materializes the pool before its snapshot is installed and before the missed packets replay
  (delivery is held meanwhile).
- **Cross-entity / `CrossOptimistic` propagation** — `GetICounterService(otherEntityId)`-style
  calls give the target entity's context its configs (`ICrossEntityResolver.PrepareTargetContext`).
- **Sibling configs** — `Get{Iface}SiblingAsync()` hands back the sibling bound to the caller's
  `Context`; `Context.Configs` holds every `[ServiceConfig]` of the state, already resolved for the
  call, so the sibling reads its own configs under the same pin / Global / `[NoMigrate]` rules.

### Per-Client Config Branches & State Migration

> **Added in 0.19.0**: a complete system for routing connecting clients to the correct config branch and migrating entity state schema as the live config advances — without locking older clients out of fresh entities.

The problem this solves: you ship config 2.0 with a new feature and publish it, but a chunk of your players are still on the 1.x build. Without per-client branching, they either see broken state (the new feature's fields are zeroed) or get migrated to a schema they can't reason about. With per-client branches, 1.x clients keep getting `Config@1.x` and `state.Version=1`, while 2.x clients see `Config@2.0` and `state.Version=2` — same entity grain, different views per call.

#### `[MetaConfigVersion]` — client → config routing

Declare on the config class which client app version maps to which config version (`[MetaConfigVersion("1.x.*", "1.x.*")]` and the named-property form are equivalent):

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]   // 1.x clients → 1.x configs (latest patch)
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]   // 2.x clients → 2.x configs
public partial class GameConfig { … }
```

**Pattern grammar** — up to three components, `Major.Minor.Patch`:

| Component | `Client` pattern | `Config` pattern |
|---|---|---|
| `N` | exactly N | exactly N |
| `N+` | N or higher | patch only: the latest published patch, at least N |
| `x` | any value | the client's value in that position (`Client="1.x.*", Config="1.x.*"` routes 1.5.0 → 1.5 and 1.6.2 → 1.6 with one rule) |
| `*` | any value | patch only: the latest published patch |
| omitted | any value (`"1.2"` = `"1.2.*"`) | 0 (`"1.2"` = `"1.2.0"`) |

When several rules match, the most specific `Client` pattern wins, compared position by position from Major: a literal beats a range, a range beats "any", and of two ranges the higher minimum wins. Declaration order does not matter. Two rules with the same `Client` pattern, or a malformed component, are errors — reported at build time (`SMCFG001` / `SMCFG002`) and thrown when the rules are first read.

"Latest published patch" goes through `IMetaConfigProvider<T>.ResolveLatestMatching(major, minor, minPatch)` (e.g. `1.6.*` → `1.6.17` if that's the latest published 1.6 patch).

#### Per-call resolution flow

See [Per-Call Config Resolution](#per-call-config-resolution): the pin (or Global's server version) first, else the `[MetaConfigVersion]` branch of the version the entity runs under; both per-grain caches invalidate when a provider's `PublishGeneration` moves (runtime publish via your live-ops dashboard).

`RpcCall.CallerClientVersion` carries the client's version through the wire, and calls to other entities pass it on: an entity that has no version of its own yet (a fresh Expedition opened from a 1.x Profile) starts under it. `MetaContext.CallerClientVersion` is the version of the caller's client when that client is subscribed (its code sees the same value there), otherwise the version the entity runs under.

#### `[MetaStateVersion]` — schema migration breakpoints

Declare on a state class that schema N requires config ≥ X:

```csharp
[SharedState]
[MemoryPackable(GenerateType.VersionTolerant)]
[MetaStateVersion(2, "2.0", typeof(GameConfig))]   // schema 2 requires GameConfig >= 2.0
[MetaStateVersion(3, "3.0", typeof(GameConfig))]   // schema 3 requires GameConfig >= 3.0
public partial class ProfileState : ISharedState { … }
```

Multiple attributes with the same `StateVersion` form an **AND gate** — useful when two configs gate the same schema bump:

```csharp
[MetaStateVersion(3, "3.1", typeof(GameConfig))]   // schema 3 needs BOTH:
[MetaStateVersion(3, "1.4", typeof(SeasonConfig))] //   GameConfig >= 3.1 AND SeasonConfig >= 1.4
```

A fresh entity gets one `[MetaInit]` call targeting the highest schema its client allows. A persisted entity that skipped intermediate versions gets one call per unprocessed step in ascending order. Thresholds only gate *which* schema a client may reach — every call runs under the triggering client's own configs, not the threshold version, so retired config branches are never fetched.

#### Client-aware migration cap

Migration is driven by the [version the entity runs under](#which-client-version-an-entity-runs-under), never by the newest published config. Subscribes, calls, queries and signals all cap the target at `ComputeSchemaCapForClient(that version)`; signals do not migrate.

So a 1.x client subscribing to a fresh entity gets schema 1 (base init only), even when 2.0 is published. When the player updates to 2.x, their own entity migrates to schema 2. Nobody else migrates it before that.

#### `IsClientConfigCompatible` — per-entity gate

The framework also generates a per-entity gate on Subscribe:

> If the entity is already at schema N and schema N was declared `Breaking = true`, reject any client whose resolved config branch can't satisfy schema N's threshold.

Example: a 2.x client connected first and migrated the profile to a breaking schema 2; a 1.x client trying to subscribe to *that* profile is rejected with `IncompatibleFeatureException` (`FeatureRequirement.MinRequiredVersion = "{ConfigType} >= {M.m}"`). A non-breaking step lets old clients in — version-tolerant deserialization skips the fields they don't know. The check uses the same threshold table as `[MetaStateVersion]`.

#### `[NoMigrate]` and `[MinStateVersion(N)]` — per-method controls

Two attributes on `[MetaMethod]`s give you fine-grained migration control:

```csharp
[MetaMethod(Mode = ExecutionMode.Server)]
[NoMigrate]
void DepositGift(GiftItem item);

[MetaMethod(Mode = ExecutionMode.Server)]
[MinStateVersion(2)]
void UseSeasonalAbility(int abilityId);
```

- **`[NoMigrate]`** — the method skips lazy migration entirely and pins each config named by a `[MetaStateVersion]` gate to its **schema-floor branch** (the highest config branch that does not require migration past the entity's current persisted schema). Use for a method that has to work on any schema without migrating, even when the entity runs under the server's version. An ordinary gift does not need it: a call from another player does not migrate the profile past its owner's version. The method body is responsible for being schema-tolerant.
- **`[MinStateVersion(N)]`** — the method never runs below schema N. Put it on a method that came with a schema step. The entity migrates as for any call; if N is still not reached (another player who has not updated, a shared entity with an old client online), the call is refused with `MetaStateVersionException` and nothing changes. A shared entity with nobody subscribed migrates to the server's current version instead. For administrative code that must not wait for the player: `GetServerApi<IService>(entityId, allowForcedMigration: true)`.

#### Server-side responsibilities

An `IMetaConfigProvider<TConfig>` (or the ready-made `BroadcastingConfigProvider<TConfig>`) serves:

```csharp
public class GameConfigProvider : IMetaConfigProvider<GameConfig>
{
    // A specific version. Every call, migration step and download resolves to one.
    // Cache or memoize — the same version is asked for repeatedly.
    public GameConfig GetConfig(MetaConfigVersion version) => …;

    // Optional: the latest published patch of a branch (at least minPatch) — for `*` / `N+`
    // in a rule's config patch. The default treats every branch as a single .0 patch.
    public MetaConfigVersion ResolveLatestMatching(int major, int minor) => …;

    // Optional: the newest published version below a bound, for [NoMigrate] floor configs.
    // The default returns false; the floor then falls back to the threshold branch.
    public bool TryResolveLatestBelow(MetaConfigVersion bound, out MetaConfigVersion version) { … }

    // Optional. Used by DownloadingConfigProvider on the client (Unity) to fetch the
    // version-specific config bytes from your CDN.
    public string? GetDownloadUrl(MetaConfigVersion version) => …;
}
```

#### `MaxClientVersion` and downgrade tracking

`MetaTransportOptions.MaxClientVersion` lets the server explicitly bound the supported client range:

```csharp
builder.Services.AddSingleton(new MetaTransportOptions
{
    ServerVersion    = "2.0.0",
    MinClientVersion = "1.1.0",
    MaxClientVersion = "2.0.*",   // accept any 2.0.x, reject 2.1+
    RequireAuthentication = true,
});
```

`ClientVersionPolicy.Validate` uses inclusive Min/Max bounds rigorously (the old `clientMajor == serverMajor` check is gone), so you can publish hotfixes outside the server's own version range without surprise rejections.

`IPlayerVersionGrain` records the highest client version a player has ever connected with. Subsequent connects from a lower major or minor version are rejected; a lower patch is accepted — so a player can't quietly roll back their app to dodge a forced migration, and one who has updated on one device is asked to update on the others. The same record tells which version the entities of an offline player run under.

### Entity Scope (`[EntityScope]`)

> **Added in 0.21.0**: declare the sharing model of an entity on its state class. The framework derives subscribe rules, runtime config-version pinning, and dispatch behaviour from this single attribute.

```csharp
[SharedState]
[EntityScope(EntityScope.Private)]   // implicit default — can be omitted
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
| `Private` | The owner; others only where the [access policy](#entity-access-policy) lets them in (a friend visiting a farm). | The owner's version, whoever subscribes first; dropped when the last subscriber leaves or the grain deactivates. | From pin — every caller (owner, visitor, gift, server code) sees the same config. | Safe. |
| `Shared` | Any number. A joiner whose code is below a `[MetaConfigStructureBoundary]` the pin is past gets the bound services force-patched. | The lowest allowed version among the subscribers, at most the server's current one. | From pin. | Safe with caveat: observers on other branches replay under the executed configs — see [Config-Dependent Mutations on Shared Entities](#config-dependent-mutations-on-shared-entities). |
| `Global` | Open subscribe gated on `IsClientConfigCompatible`. | **Never pinned** — every call resolves freshly from `IConfigVersionResolver.CurrentClientVersion`. The provider throws if the state has configs and the resolver isn't configured. | Always under `CurrentClientVersion`-resolved version, regardless of the caller's own version. | **Unsafe for config-reading bodies** — build error `SHMETA_OPT_GLOBAL` when the service declares a config (see below). |

`Global` does not wait for anybody: when the server moves to a release with a `Breaking` step, clients that have not updated lose the entity at once. A clan or a chat that should wait for its members has to be `Shared`.

#### Which client version an entity runs under

The version decides the config branch and how far the state migrates. A migration cannot be undone, so the entity decides, not whoever happens to call it.

| Entity | Situation | It runs under |
|---|---|---|
| Has an owner | the owner opens or calls it | the version of their client |
| | a visitor, a gift, a `Query`, server code | the version the owner connected with last |
| | that version is retired, or the owner never connected | the server's current version |
| | the owner comes back updated while visitors are there | the owner's new version; the visitors reload |
| `Shared` | clients of several versions are subscribed | the lowest of them that is still allowed |
| | the last client on that version leaves, or a newer one joins and nobody holds it | the next lowest, or the server's current one when only retired clients are left; everybody subscribed reloads |
| | nobody is there, a call arrives | the version it last ran under, or the server's current one if that is retired |
| | nobody is there, a client opens it | the client's version, if it is still allowed |
| | a client's call created it, nobody has opened it yet | that client's version, so that they can open it |
| | only server code has ever called it | the server's current version |
| | a client is newer than the server's current version | the server's current version |
| `Global` | always | the server's current version |

*Retired* means below the minimum client version ([Client Version Enforcement](#client-version-enforcement)); *the server's current version* is `IConfigVersionResolver.CurrentClientVersion`. Only major and minor count: a patch moves nobody.

**The owner** of an `OwnerOnly` or `UserOwned` entity is the player with the same id. For another `Private` entity name them in the service implementation, on exactly one service of the state:

```csharp
public string? GetOwnerPlayerId() => State.OwnerId;
```

A method of that name in another shape (`static`, returning a `Task`, hidden behind an interface) fails the server build; a `private` one is not seen and does not count. Without the method the entity id is taken for the owner if a player with that id has ever connected; otherwise the entity follows the rules of a shared one, except for the limit at the server's current version. `null` or an empty string: no owner yet.

**What the players see.** A reload is a new subscription with a fresh snapshot. A client that cannot read the new state (a `Breaking` step) gets `IncompatibleFeatureException` when it subscribes again, or opens the entity later: show "update the game to open the clan". After a move the entity waits up to a minute for everybody to come back before it moves further.

**Server code:**

- `GetServerApi<IService>(entityId, "2.0.0")` runs the call under that version, whatever the entity's own is. With somebody subscribed the pin wins.
- `GetServerApi<IService>(entityId, allowForcedMigration: true)` lets a `[MinStateVersion(N)]` method migrate an entity whose players have not updated. After a `Breaking` step they are shut out of it until they update.
- In a server call `Context.CallerClientVersion` is the version the entity runs under. On calls to other entities each of them finds its own.

**Good to know:**

- Raising the minimum version does not disconnect anybody. Players who are online stay, but no longer hold an entity on their version: a shared one moves with the next join or leave, their own when they open it again. After a `Breaking` step they are asked to update there.
- Silos have to know the minimum version. Set it through `IVersionPolicyGrain` (or `IConfigAdminGrain`); one that is set only in the `MetaTransportOptions` of a separate gateway is not seen by them.
- The version a shared entity last ran under is kept in the [subscriber record](#subscriber-store).
- A config provider reports a missing version with an `InvalidOperationException`; the entity then runs under the server's version. Any other failure fails the call, and so does a version newer than this silo's current one, in the middle of a rolling deploy: such a call can be repeated.

**Why `Optimistic` is unsafe on `[EntityScope(Global)]`:** the server normalizes to `CurrentClientVersion` for dispatch, so a client on a different config version runs its local-first optimistic pass under a different config branch than the server — a method that reads config desyncs. Use `Server` / `ServerPatch` / `ServerReplace` / `Query` / `Signal` / `LocalQuery` on Global entities.

When the service declares a config (`[ServiceConfig]`), the generator fails the build on every `Optimistic` / `CrossOptimistic` method of it with **`SHMETA_OPT_GLOBAL`** — including methods with no `Mode`, since `Optimistic` is the `[MetaMethod]` default. A body that does not read config (or reads only values identical across every live config version) can opt out explicitly:

```csharp
[MetaMethod(AllowOptimisticOnGlobal = true)]   // body never reads Config
void Wave();
```

`#pragma warning disable SHMETA_OPT_GLOBAL` around the declaration works too. Services without a declared config are not checked — a body reaching another service's config through `Context.GetServiceConfig<T>()` is outside what the generator sees.

### Server-Side Config Download Endpoint (0.26.2+)

When the client's `DownloadingConfigProvider<TConfig>` fetches bytes, it asks the server "what URL do I hit for this version?" via the SignalR call `GetConfigDownloadUrl`. The host has to (a) answer that question with an `IConfigDownloadUrlResolver` and (b) actually serve the bytes at the URL it advertised. Two paired helpers (in the `SharedMeta.Server` namespace, shipped from `CoreGame.SharedMeta.Server.Core` — available with any transport) eliminate the boilerplate:

```csharp
// (1) Register the URL resolver. Builds URLs in the form
//     {publicBaseUrl}{routePrefix}/{configType}/{major}.{minor}.{patch}
builder.Services.AddMetaConfigPublicUrl(
    publicBaseUrl: builder.Configuration["Server:PublicBaseUrl"]!,   // e.g. "https://api.example.com"
    routePrefix:   "/meta/config");                                   // default

// (2) Map the matching HTTP endpoint. Non-generic overload uses generator-emitted
//     IConfigByteSource — auto-routes by configType to the right IMetaConfigProvider<T>,
//     so every [MetaConfig] declared in the assembly is served from a single endpoint.
app.MapMetaConfigDownload();   // recommended for multi-config / future-proof setups
```

Both calls accept the same `routePrefix` — keep them in sync. The endpoint responds to `GET {routePrefix}/{configType}/{version}`; the non-generic overload picks the right config type per request based on `configType`.

**Single-config dedicated-route variant** — if you want one config served from its own unique route (e.g. to gate behind separate auth):

```csharp
app.MapMetaConfigDownload<SessionConfig>("/meta/config/session");   // route prefix must differ per TConfig
app.MapMetaConfigDownload<BalanceConfig>("/meta/config/balance");
```

The generic form binds one TConfig per route. Use the non-generic overload (default) for the typical case where one endpoint covers everything.

> **DI.** Both helpers resolve from the host's service provider (`MetaHub` needs `IConfigDownloadUrlResolver`; the minimal endpoint needs `IMetaConfigProvider<TConfig>` and `IMetaSerializer`). With `builder.Host.UseOrleans(...)` (Orleans 7+) the silo and ASP.NET share one `IServiceCollection`, so a registration made in `siloBuilder.ConfigureServices(...)` or `ConfigureMeta(...)` is visible to the endpoints too — register each provider once. Only a silo hosted in a separate process/host needs its own registrations.

Prior to 0.26.2 the framework registered the generated `GeneratedConfigDownloadUrlResolver` with `AddSingleton` — it won over any host registration unless you used `RemoveAll<IConfigDownloadUrlResolver>` first. As of 0.26.2 it uses `TryAddSingleton`; a host-side `AddSingleton<IConfigDownloadUrlResolver>(...)` (whether via `AddMetaConfigPublicUrl` or a custom class) wins automatically.

### Client-Side Config Flow (0.15.0+)

1. Client subscribes to entity → server includes `ConfigVersions` (one keyed entry per config type of the state) in the response.
2. Resolver looks up the `IClientMetaConfigProvider<TConfig>` registered for each `[ServiceConfig]` type of every service on the state.
3. Each provider materializes its config at the version the server shipped — caching, downloading, fallback are all internal to the provider.
4. The instances form the entity's config pool, shared by every API client on the entity (the generated `{Name}` accessors, `client.GetEntityConfig<TConfig>(entityId)`).

#### Registering a provider (required for every `[ServiceConfig]` type)

The generator never auto-registers a client provider — register one per config type before subscribing. A subscribe through a service that declares an unregistered type throws `InvalidOperationException` with the recipe; a type only a sibling service declares is skipped with a warning, and resolving that sibling throws. Unity shortcut for (B): `client.UnityRegisterDownloadingConfigProvider<GameConfig>()`; .NET: `client.RegisterDownloadingConfigProvider<GameConfig>(downloader)`.

Order relative to `RegisterAllServices()` doesn't matter — providers are looked up at subscribe time.

> **Pick by who owns the config values, not by what looks simplest.** The choice fixes how live-ops updates reach the client — not just bootstrap convenience.
>
> | Provider | Server can push a new config without rebuilding the client? | Offline / first-launch behaviour | Best for |
> |---|---|---|---|
> | `StaticConfigProvider` | **No** — `GetConfigAsync(version)` ignores the version argument and always returns the instance passed at construction. The server reports the version it pinned for the entity, but this provider hands back the bundled object regardless. | Always uses the bundled instance. | Bundled snapshot, LocalBackend, single-player, tests. |
> | `DownloadingConfigProvider` | **Yes** — fetches bytes for the version the server pinned, deserialises, optionally caches to disk. | Throws on first launch with no network and no cache hit. | Live-ops servers, balance-driven games, anything where a content team ships config without app updates. |
> | `CompositeConfigProvider(downloading, static)` | **Yes** for the primary path; falls back to the bundled snapshot when the primary throws. | Bundled snapshot when offline / pre-cache. | Real shipping clients — the default recommendation when both server delivery and offline robustness matter. |

```csharp
// (A) Preloaded instance — LocalBackend / single-player / bundled ScriptableObject.
//     Same instance can be passed to LocalServer.RegisterConfig<TState>(...) on the
//     server side; one object lives on both sides, no serialization, version is ignored.
resolver.RegisterConfigProvider<GameConfig>(
    new StaticConfigProvider<GameConfig>(loadedConfig));
resolver.RegisterAllServices();
```

```csharp
// (B) Server-pushed bytes with on-disk caching — real-server live ops.
using var http = new HttpClient();
resolver.RegisterConfigProvider<GameConfig>(new DownloadingConfigProvider<GameConfig>(
    urlResolver: client.ConfigDownloadUrlResolver,      // keyed by config type, not state type
    downloader:  url => http.GetByteArrayAsync(url),
    serializer:  client.Serializer,
    cache:       new FileConfigCache<GameConfig>("./config-cache", client.Serializer)));
resolver.RegisterAllServices();
```

```csharp
// (C) Composite — try server, fall back to bundled snapshot when offline.
resolver.RegisterConfigProvider<GameConfig>(new CompositeConfigProvider<GameConfig>(
    primary:  new DownloadingConfigProvider<GameConfig>(/* ...as in (B)... */),
    fallback: new StaticConfigProvider<GameConfig>(bundledSnapshot),
    onPrimaryFailed: ex => MetaLog.Warning($"[Config] download failed, using bundled: {ex.Message}")));
resolver.RegisterAllServices();
```

In Unity, replace `http.GetByteArrayAsync` with `UnityConfigDownloader.DownloadAsync` for IL2CPP/WebGL compatibility.

#### When `StaticConfigProvider<T>(new T())` is appropriate

Only when `new TConfig()` is genuinely a usable fallback — e.g. configs whose default-constructed values match the gameplay defaults the design assumes when nothing is loaded. For most game configs (item registries, balance numbers, level data), the default ctor produces zeroed nonsense — use a downloading or composite provider.

### Accessing Config from Client Code

After subscribing to an entity, retrieve its resolved config:

```csharp
var config = client.GetEntityConfig<GameConfig>(entityId);
// Returns null if entity not connected or no config configured
```

### Server-side config seeding (`ConfigureConfigs`)

On the silo, `ConfigureConfigs` wires the versioned config registry and a cold-start bootstrap. You supply an `IConfigBootstrapper` (two typed methods: `GetVersionAsync<TConfig>` / `GetBytesAsync<TConfig>`) and a `ConfigSeedStrategy` that decides when the loader's bytes get published:

```csharp
services.ConfigureConfigs(o =>
{
    o.UseBootstrapper<ConfigBootstrapper>();      // project-emitted typed dispatcher
    o.Strategy = ConfigSeedStrategy.LoadIfHashDiff;
});
```

| Strategy | Publishes when |
|---|---|
| `LoadIfEmpty` | The registry has no version for the type yet (seed once, then admin owns it). |
| `LoadIfNew` (default) | The loader's exact version isn't already in the registry. |
| `LoadAlways` | Every start — `PublishIfChanged` makes same-content a no-op, drift overwrites. Dev only: it is the one path that changes a published version's bytes, and published versions are served `Cache-Control: immutable`. Every other path (admin `UploadAsync`, the other strategies) refuses drift with `ConfigContentDriftException` unless `failOnDrift: false` is passed. |
| `LoadIfHashDiff` | Content changed. The loader reports a stable `Major.Minor` branch (reported patch ignored; `null` → the latest branch in the registry); if the bytes differ from that branch's **latest patch**, they publish as `Major.Minor.(latestPatch+1)`. Identical content is a no-op. Structural `Major`/`Minor` bumps stay explicit. |

Use `LoadIfHashDiff` when config content is baked/derived and you want a content edit to auto-produce a new patch on the same branch without a manual bump — e.g. an image-baked or generated config where the `Major.Minor` line is stable across a release.

**Holding a branch against the seed.** An admin who uploads a config version by hand (via `IConfigAdminGrain.UploadAsync`) can pin its `Major.Minor` branch so the cold-start seed leaves it alone — otherwise the next restart would overwrite (`LoadAlways`) or auto-patch-bump over it (`LoadIfHashDiff`):

```csharp
await adminGrain.SetBranchHoldAsync("MyGame.GameConfig", "1.2", held: true, changedBy: "ops");
```

While held, the bootstrap skips that branch entirely (other branches still seed normally); `ConfigBranchInfo.Held` reflects the state in the admin overview. Release with `held: false` to let the seed manage the branch again.

---

## 4. Execution Modes & Replay

### Optimistic Mode (default)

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

Optimistic random (`Context.Random`) uses xoshiro128** with identical seed — both sides produce same sequence. `RandomScrollDelta` tracks call count for desync detection.

### Server Mode

Client waits for server. Used when client cannot know the result (ServerRandom, hidden state).

```
Client                          Server
  │                                │
  ├─ Send RPC ─────────────────►   │
  │  (waiting...)                  ├─ Execute
  │                                ├─ Record ServerRandom values
  │  ◄──── Return result+replay ───┤
  ├─ Replay with recorded values   │
  ├─ Return result to game code    │
```

`Context.ServerRandom` on server uses `MetaRandomRecorder` that writes each value to the replay payload. On client, `MetaRandomReplayer` reads those values back sequentially.

### LocalQuery Mode (0.29.0+; replaces `Local`)

Read-only client-side compute over locally replicated state, no RPC. Method body returns a value computed from `State`; never executes on the server.

**Synchronous API by default (0.29.2+):** LocalQuery defaults to `Sync = SyncApi.OnlySync`, so the generator emits a single synchronous `{Method}Sync(...)` on `{Service}ApiClient` — the impl runs over the local `State` snapshot in the calling frame, no `await`, no round-trip, which is exactly what a local read wants. An explicit `Sync` is honoured: `None` emits only `{Method}Async`, `Generate` emits both. The LocalQuery async wrapper completes synchronously (`Task.FromResult`, still no RPC); it exists for forward-compat — a call site that already `await`s `{Method}Async` keeps compiling if the method later switches to a server-backed mode. The impl must return a non-`Task` value.

```csharp
[MetaMethod(Mode = ExecutionMode.LocalQuery)]
int CardsInHand();                              // interface; default → sync only
// client:
int n = api.CardsInHandSync();                  // synchronous, reads local State, no RPC

[MetaMethod(Mode = ExecutionMode.LocalQuery, Sync = SyncApi.Generate)]
int CardsInHand();                              // → both CardsInHandSync() and CardsInHandAsync()
```

**Contract:** must return a value (no `void` / bare `Task`); must not mutate State; must not call cross-entity services; must not consume `Context.Random`; requires the entity to be subscribed at call time.

**vs `Query`:** `Query` is server-roundtrip for entities NOT subscribed; `LocalQuery` is local-snapshot read for subscribed entities. Pick `LocalQuery` for cheap method-level computations over your own / any subscribed entity's state; `Query` when authoritative source must be the server.

Pre-0.29.0 `Local` allowed client-only writes (divergence anti-pattern — server never confirms; clients diverge forever). Removed in 0.29.0. UI-state mutations belong in a ViewModel / POCO outside SharedMeta.

#### `TryGetService` — allocation-free access on the hot path (0.29.3+)

`GetServiceAsync` is the right call for the first access (it subscribes + creates the client), but on an already-subscribed entity it still allocates a `Task<TApiClient>` per call. For a frame-critical read path, use the synchronous accessor instead:

```csharp
// generic form
if (client.TryGetService<PlayerProfileServiceApiClient>(client.PlayerId, out var api))
    return api.GetProfileSummarySync();   // sync LocalQuery read → zero allocation end-to-end

// generated typed convenience (mirrors Get{Service}Async):
//   UserOwned:                bool TryGet{Service}(out api)           // auto client.PlayerId
//   Open/Authorized/OwnerOnly bool TryGet{Service}(string entityId, out api)
if (client.TryGetPlayerProfileService(out var profile))
    return profile.GetProfileSummarySync();
```

`TryGetService` returns `false` (no throw, no subscribe) when the entity isn't subscribed yet or that client type hasn't been created — fall back to `GetServiceAsync` for the first call. The hot path is a lock plus two dictionary lookups and allocates nothing; combined with a synchronous `LocalQuery` read the whole access is zero-alloc (an `async UniTask`/`async` method that never suspends isn't boxed either).

#### `MetaRef<T>` — a handle you can keep (0.40.0+)

An API client is **not** safe to store for the lifetime of the process. A `DisconnectAsync`, or a session restart (a lost session, another device logged in), disposes every API client under the connection and drops it from the resolver. A field — or a DI singleton — holding that instance is then pointing at a disposed object whose broadcast subscription is already torn off. Nothing re-subscribes on its own.

`MetaRef<T>` is the handle to hold instead. It stores the lookup key, never the client, and re-resolves on every access:

```csharp
// UserOwned: follows client.PlayerId, so it survives a relogin too
MetaRef<PlayerProfileServiceApiClient> profile = client.PlayerRef<PlayerProfileServiceApiClient>();

// explicit entity
MetaRef<ClanServiceApiClient> clan = client.Ref<ClanServiceApiClient>(clanId);

await profile.GetAsync();          // subscribes on first use; sync + alloc-free afterwards
profile.Current?.DoThingSync();    // null when not subscribed / connection was dropped
if (profile.TryGet(out var api))   // allocation-free, same cost as TryGetService
    api.DoThingSync();
```

`GetAsync()` returns a `ValueTask<T>` that completes synchronously without allocating once the entity is subscribed, so it is fine to call per frame rather than caching the result.

**Generated container.** Each assembly gets a `MetaRefs` class with one property per service — a ready handle for `UserOwned` services, a `MetaRefFactory<T>` for the rest (their entity id isn't known at startup):

```csharp
var refs = new MyGame.Shared.Client.MetaRefs(client);

refs.PlayerProfileService.Current?.DoThingSync();   // MetaRef<T>, bound to PlayerId
var clan = refs.ClanService.For(clanId);            // MetaRefFactory<T> → hold the result
```

`For(entityId)` allocates a small handle per call by design — resolve it once when the id arrives and hold it; don't call it inside a per-frame loop.

**Wiring it into a DI container.** Prefer `Accept` — it hands every service to a visitor with its API client type as a real generic argument, so nothing goes through `Type` or `object`:

```csharp
sealed class MetaRefBinder : IMetaRefVisitor
{
    private readonly SimpleContainer _container;
    public MetaRefBinder(SimpleContainer container) => _container = container;

    public void Visit<TApiClient>(MetaRef<TApiClient> handle) where TApiClient : class
        => _container.BindInstance(handle);

    public void Visit<TApiClient>(MetaRefFactory<TApiClient> factory) where TApiClient : class
        => _container.BindInstance(factory);
}

new MetaRefs(client).Accept(new MetaRefBinder(container));
```

If the host creates its `MetaClient` inside an async connect — so the composition root runs before it exists — or replaces it on a re-bootstrap, pass an accessor instead of the instance. A container built from it can be registered up front, reports a miss while there is no client, and follows whichever one is current afterwards:

```csharp
new MetaRefs(() => _metaClientService.Client).Accept(new MetaRefBinder(container));
```

Two methods, no service named, and a service added later is bound without touching the composition root. Consumers then take `MetaRef<TApiClient>` / `MetaRefFactory<TApiClient>` as constructor parameters:

```csharp
public ShopViewModel(MetaRef<ShopServiceApiClient> shop, MetaRefFactory<ClanServiceApiClient> clans)

public int PriceOf(int itemId) => _shop.Current?.GetPriceSync(itemId) ?? 0;
```

If the container can't bind instances up front and must resolve lazily through a hook, `TryGet` answers a constructor-parameter type instead. That path returns `object` because `GetInstance` is declared to — the handles are pre-built and indexed by type, so there is still no `MakeGenericType` and nothing for IL2CPP to fail on:

```csharp
public override object GetInstance(Type service, string key = null)
    => _refs.TryGet(service, out var handle) ? handle : base.GetInstance(service, key);
```

`TryGet` declines types it doesn't know (and null) rather than throwing — a container asks about everything it is wired for. `All` exposes the same handles as a type-keyed dictionary. Whichever path you use, nothing a container hands out can go stale.

**Reading state on a loop.** `GetState<TState>` throws when the entity isn't subscribed, which is the wrong shape for anything that polls — an ECS barrier comparing a version each tick, a UI binding refreshing per frame. The connection can disappear between two reads, so use the non-throwing form and treat a miss as "nothing to do":

```csharp
// an ECS barrier, per tick
if (!client.TryGetState<MapState>(mapId, out var map))
    return;                       // not subscribed right now — skip, don't throw
```

Guarding with a separate liveness check instead either duplicates the lookup or races it, and a handle carries the *client*, not the state: `MetaRef<TApiClient>` doesn't know the entity's `TState`.

**Knowing when a connection died.** Handles repair themselves, but the game still has to re-subscribe and usually wants to show that an entity is unavailable meanwhile:

```csharp
client.ConnectionInvalidated += (entityId, stateType) => { /* re-subscribe, show spinner */ };
```

Raised after the connection was dropped and its clients disposed — by either `DisconnectAsync` overload or a session restart, and also when the server refuses the entity for good or could not load it after repeated attempts. Handlers run outside the resolver's lock and may call back into it. Disposing the client itself does not raise it.

**What a stale client does now.** Using an API client captured before the teardown is no longer silent:

- **Every mutating call throws** `ObjectDisposedException` naming the service, method and entity — `Server`, `ServerPatch`, `ServerReplace`, `Optimistic`, `CrossOptimistic`, `Signal` alike. The check runs *before* the method body, which matters for `Optimistic`: it applies locally and sends afterwards, so a guard placed at the send would leave the client holding a mutation it could never deliver. It refuses instead, and local state is untouched.
- **`LocalQuery` reads and properties keep working** — `HasError`, `ClearError`, `MutationCount`, `{Method}Sync()` over local state. Teardown and recovery code needs them, and failing a read would take down UI that is only displaying data. The consequence is that a client used *only* for local reads still returns data frozen at the moment of the disconnect, with no error. Hold a `MetaRef<T>` if that matters.
- **A send that fails for any other reason** — transport dropped, server gone mid-call — is logged with its service and method. Optimistic returns before the send completes, so there is no caller left to throw at; the log line means this client is holding a mutation the server never received.

This replaces the old behaviour, where a captured client kept sending successfully and silently stopped receiving, freezing its state mirror while every call reported success.

**Concurrent resolves.** Any number of `GetServiceAsync` / `MetaRef<T>.GetAsync()` calls for one entity may run at once — e.g. a handler of your own "connected" event and UI init both reaching for the same clan chat. They share a single subscribe, and every caller asking for the same API client type gets the same instance. If the entity is disconnected (`DisconnectAsync` or a session restart) while that subscribe is still in flight, every waiting resolve fails at once with `OperationCanceledException` and nothing is cached; resolve again when you need the entity back. A failed subscribe isn't cached either — the next resolve retries.

### CrossOptimistic Mode

Optimistic execution across **multiple states owned by the same player** — the split-profile pattern. When one player's data has grown large enough to be split across several `ISharedState` entities (e.g. `ProfileState` + `InventoryState` + `QuestState`, all keyed by the player's id), `CrossOptimistic` lets the client execute methods that touch more than one of those states locally without waiting for a round-trip.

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
  │  Mismatch: desync callback               │
```

**Intended use:** split-profile mechanics. The cross-call target must be an entity that **the caller owns** — i.e. no other client and no server-side process writes to it independently of this caller. The framework relies on this invariant in two places:

1. **Broadcast suppression** — when `IsCrossOptimistic` is set on the outer call, the target's `HandleCallFromEntityAsync` excludes the originating caller from `DistributeBroadcasts` (the effect is already inlined in the outer call's replay payload; a duplicate broadcast would double-apply on the caller's client). Other subscribers of the target — typically none in the split-profile case — still receive the broadcast.
2. **Sequence-slot reservation** — `SessionManagerGrain` reserves the target entity's sequence number for the cross-call. If a concurrent third-party writer (server-side timer, background job, admin tool) increments the target between our last-known sequence and the cross-call's sequence, the reserved number waits in the gap so the intermediate broadcast(s) can be delivered without being mis-classified as "old/duplicate". This guards the split-profile pattern even when a server-side scheduler also writes to one of the player's split states.

**Do not** use `CrossOptimistic` against entities that are concurrently mutated by other clients (clan-level state, lobby, market, two-player trade). Those need `Server` mode so the caller's client learns the target's state change through the normal broadcast path.

**Offline play and lost sessions (0.56.0+).** Mark the method `Idempotent = true` (or the whole service) and the call survives a lost session and, with offline storage, a restart of the app. The server changes every entity of the call exactly once, and the client predicts all of them again together when one is replaced. Without the mark, a call that was already sent is dropped when the session is lost. See [Idempotent Calls](#idempotent-calls-and-pending-calls-across-a-lost-session).

- Open the entities that a call changes before the network can go away. One that is not open is not predicted.
- A `Notification` sent from such a call is not predicted. The caller gets its broadcast like any other subscriber.
- Triggers of a called entity run on the client together with the call.

### Runtime Execution Mode Override

The execution mode defined in `[MetaMethod(Mode = ...)]` is the default. You can override it at runtime using `IExecutionModeProvider` — without recompilation or redeployment.

**Override a specific method** (0.23.0+ — keyed by `ushort MethodId` from the generator-emitted `GameMethodIds` const table):
```csharp
var modeProvider = client.ModeProvider as ExecutionModeProvider;

// Force "SetName" to always go through the server
modeProvider.SetMode(GameMethodIds.IProfileService_SetName_v0, ExecutionMode.Server);

// Note: ExecutionMode.LocalQuery (0.29.0+) is a structural trait of read-only methods,
// not a runtime routing override. The mode provider can swap Optimistic ↔ Server / ServerPatch
// but cannot retarget a write to LocalQuery (would lose the server confirm).
```

**Reset overrides:**
```csharp
modeProvider.Clear();  // Revert to [MetaMethod] defaults
```

**Priority order:**
1. Specific method override via `SetMode(GameMethodIds.X, mode)`
2. Attribute default (`[MetaMethod(Mode = ...)]`)

> **0.23.0 breaking change** — the previous `SetMode(string serviceName, string methodName, mode)` / `SetServiceMode(string, mode)` / `LoadManifest(json)` overloads were removed when the wire-level method addressing switched to `ushort MethodId`. To configure overrides from a JSON manifest in your own code, resolve `"IService.Method"` → `GameMethodIds.X` constant at config-load time (the constants are public `const ushort` fields, accessible via reflection on the `{RootNamespace}.Generated.GameMethodIds` type) and feed the result into `SetMode(ushort, mode)`.

**Use cases:**
- Force `Server` mode during tournaments for maximum authority
- Switch a method to `Optimistic` where latency matters more than authority
- A/B testing different execution strategies without code changes
- Debugging desyncs by switching suspected methods to `Server` mode

Generated API client code calls `_modeProvider.GetMode(GameMethodIds.X, defaultMode)` before every RPC to determine the execution path. The lookup is a single dictionary read on a `ushort` — no string allocation per call.

### ServerPatch Mode

Method executes **only on the server**. Instead of sending a replay payload, the server generates a **state diff patch** (tree of changed fields) that the client applies directly — bypassing local method execution entirely.

```
Client                          Server
  │                                │
  ├─ Send RPC ─────────────────►   │
  │  (waiting...)                  ├─ Execute with PatchNode tracking
  │                                ├─ Prune unchanged fields
  │  ◄──── Return result+patch ────┤
  ├─ Apply PatchBytes to state     │
  ├─ Return result to game code    │
```

**Use case:** Hotfixing server logic when clients can't be updated. The server runs corrected code, generates a state diff, and clients apply it without executing their buggy version.

**Server decides:** A method declared `Mode = ExecutionMode.ServerPatch` runs as ServerPatch on the server; the server's own `IExecutionModeProvider` (injected via DI) can switch any method to or from it at runtime. The client reacts to the presence of `PatchBytes` in the response. Every subscriber receives the patch, not a body replay — unless the call changed nothing, in which case the broadcast falls back to replay.

#### PatchState Wrapper

Service implementations access state through `PatchState` — a generated typed wrapper that transparently tracks changes:

```csharp
public void Attack(Card card)
{
    var s = PatchState;                // generated typed accessor
    s.Phase = GamePhase.Attacking;     // value type → tracked automatically
    s.Table.Add(new TablePair { AttackCard = card }); // auto-tracked via PatchableList
}
```

`PatchState` is always available in service code. When the server is NOT in ServerPatch mode, it creates a non-tracking wrapper (null PatchNode) — mutations go through to `State` but no patch tree is built. This means methods can be pre-prepared for patching before it's needed.

##### Auto-generated patch-tracking copy (0.24.2+)

You usually **don't** need to write `PatchState` by hand. When a service is **force-patch-able**, the generator emits a `{Impl}_PatchTracked` copy of the impl where `State` is rebound to the wrapper — so ordinary `State.X = …` writes (and `private TState s => State;` aliases) track transparently. The server dispatcher routes to the copy whenever patch tracking is active (`MetaContext.PatchWrapper != null`): force-patch, `ServerPatch` mode, or deep desync.

A service is force-patch-able when it declares an `Optimistic` / `Server` / `CrossOptimistic` / `Notification` method (including `GenerateClientApi = false`) with `Version > MinCompatibleVersion`, or its bound config carries `[MetaConfigStructureBoundary]`, or any `ServerPatch` method (regardless of `GenerateClientApi`). (All those modes run a divergent local or broadcast-replay body on subscribed clients; `Query` / `Signal` / `LocalQuery` / `ServerReplace` don't, so a config boundary alone doesn't make a service of only those modes force-patch-able.)

- **Per-state, including siblings.** The copy is emitted for *every* service on a force-patch-able state, because a force-patched call fans out across sibling services on the same state (e.g. `ProfileService.BuyEnergy` → `EnergyService.AddPurchasedEnergy` via `GetIEnergyServiceSiblingAsync`). `ResolveSiblingByType` hands out the sibling's copy under patch tracking, so the sibling's mutations to the shared state land in the diff instead of bypassing the wrapper.
- **Opt out** with `[MetaService(PatchTracking = false)]` when a body can't be expressed in the copy-compatible style (see the wrapper-typed-helper rule under *Deep Desync*). Opting out generates no copy and **rejects** force-patch clients at negotiation (method-level → `Rejected`; config-boundary → subscribe rejected with a `FeatureRequirement`) rather than shipping an empty patch. Opt-out does not suppress the copy when a *sibling* on the same state forces tracking — the copy is still needed to track that service; opt-out only governs the per-method negotiation verdict.
- **What the copy cannot follow travels whole, with a warning.** Mutate via `State` (or a `State` alias). A wrapper handed to code that takes the raw type — a helper in a non-`partial` class, a method of another assembly, a raw field — converts back to the raw object: that object goes into the patch whole (correct, larger), and **SMPATCH002** marks the line with the fix (see *Deep Desync → helpers and raw objects*).

**Property types:**
- **Value types** (int, bool, enum, string): get/set with automatic tracking
- **Nested state objects** (types whose properties carry `[Id(n)]`, `[Key(n)]` or `[MemoryPackOrder(n)]`): sub-wrappers with recursive tracking. Both get and set are supported — `state.Profile = new Profile { ... }` assigns via the implicit operator; assign-then-mutate in the same call works (`state.Profile = new Profile { Level = 1 }; state.Profile.Level += 5`)
- **Collections**: `PatchableList<T>`, `PatchableDictionary<K,V>`, `PatchableHashSet<T>`, `PatchableArray<T>` — record each mutation at the finest grain they support (list ops, dictionary entries, set items, array elements; see *Collections* below)
- **`SetDirty()`**: Available on all wrappers for explicit marking (e.g., after mutating via `Raw`)

#### Patch Tree Structure

The patch identifies fields by the number in `[Id(n)]`, `[Key(n)]` or `[MemoryPackOrder(n)]`, the first of these the property has:

```
PatchNode (root, FieldId=-1)
├── PatchNode (FieldId=8, Value=serialized Phase) ← terminal: full value
├── PatchNode (FieldId=0, Value=serialized Deck) ← terminal: full collection
└── PatchNode (FieldId=16, Children=[...])       ← non-terminal: partial changes in nested object
    └── PatchNode (FieldId=2, Value=serialized Name)
```

Terminal nodes contain the serialized value. Non-terminal nodes have children representing partial changes. After execution, the tree is pruned to remove unchanged branches.

#### Deployment Workflow

1. Write methods with `PatchState` in advance for risky operations (or rely on the generated `_PatchTracked` copy, below).
2. When a bug is found: fix server code; the server force-patches the affected methods for clients still running the old body (`MethodStatus` in the signature annotation — version bump past `MinCompatibleVersion`, or a `[MetaConfigStructureBoundary]`), so those clients receive patches instead of replaying.
3. After the client update is deployed, the force-patch stops applying to it on its own.

#### Collections

- `List<T>`: granular — insert / remove / set / clear travel as structural ops; with an element type that has its own wrapper, writes into an element travel as that element's subtree.
- `Dictionary<K, V>`: per entry — see "Dictionaries travel per entry" below. When `V` has its own wrapper (a class with `[Id]` / `[Key]` / `[MemoryPackOrder]` members), the indexer, `TryGetValue`, `Values` and enumeration hand out wrappers, so `PatchState.ById[id].Hp -= 10` ships `{id}.Hp`; a method that only reads elements leaves it out.
- `HashSet<T>`: per item — `Add` / `Remove` ship that item (as an entry key), `Clear` a clear op; bulk operations (`UnionWith`, `RemoveWhere`…) ship the whole set.
- `T[]`: per element — `arr[i] = x` ships element `i`; with a wrapped element type, a write into an element ships the written fields under its index.
- Nodes are created by writes, not reads: iterating `State.Npcs.Values` and reading fields adds nothing to the patch.
- `Inner` gives the raw collection — writes through it, or through a raw element reference kept from it, are not tracked.
- A wrapper obtained before its field was assigned a new value (`var d = State.Dict; State.Dict = new(); d[k] = v;`) writes into the old object; those writes stay out of the patch.
- Members inherited from a base class are tracked like the type's own.
- In-place changes the wrappers cannot see are reported for patched states: SMPATCH001 (opaque type — add `[PatchAdapter]`), SMPATCH003 (a collection of collections, abstract / interface elements, a struct holding a mutable reference, a `[Tracked]` field of a collection or class type — assign a new value instead).
- The patch tree travels in its own compact format (`PatchCodec`), the same for MemoryPack and MessagePack projects; values and keys inside it are packed by the project's serializer.

### ServerReplace Mode

Method executes **only on the server**. Instead of sending a replay payload or a patch, the server serializes the **entire state** and sends it to the client, which replaces its state wholesale.

```
Client                          Server
  │                                │
  ├─ Send RPC ─────────────────►   │
  │  (waiting...)                  ├─ Execute method
  │                                ├─ Execute triggers (if any)
  │                                ├─ Serialize full state
  │  ◄──── Return result+state ────┤
  ├─ Replace _state entirely       │
  ├─ Fire OnStateRefreshed         │
  ├─ Return result to game code    │
```

**Use case:** When the method fully regenerates state (e.g., generating a game map, resetting game board), sending the full state is more efficient than computing a patch diff that enumerates every new field.

**Declaration:**
```csharp
[MetaMethod(Mode = ExecutionMode.ServerReplace)]
void GenerateMap(int seed);

[MetaMethod(Mode = ExecutionMode.ServerReplace)]
int ReplaceReset(int newValue);
```

**Key differences from ServerPatch:**
- **ServerPatch** sends a diff of changed fields — efficient for small mutations on large state
- **ServerReplace** sends the full state — efficient when state is fully regenerated (patch would be larger than full state)
- Both are server-only: client never executes the method locally
- Both support `IExecutionModeProvider` for runtime switching

**Client-side:** The generated API client checks for `StateBytes` in the response. If present, it deserializes and replaces `_state` entirely, fires `OnStateRefreshed` and `OnStateMutated`. Broadcasts to other subscribers also carry `StateBytes` for the same wholesale replacement.

**Fallback:** If `StateBytes` is not present in the response (e.g., mode was switched at runtime), the client falls back to normal replay.

### Query Calls (No Subscription)

Lightweight read-only RPC to any entity without subscribing. Use for getting brief info about other players, checking entity state in lobbies, etc.

```
Client                          Server
  │                                │
  ├─ QueryCall(entityId) ──────►   │
  │  (waiting...)                  ├─ EntityGrain.HandleQueryAsync
  │                                ├─ DispatchCall (read-only)
  │  ◄──── QueryCallResponse ─────┤
  ├─ Deserialize result            │
```

**No** state sync, broadcasts, replay, persistence, or sequence numbers.

**Declaration:**
```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService
{
    [MetaMethod(Mode = ExecutionMode.Query)]
    Task<PlayerBriefInfo> GetBriefInfo();

    [MetaMethod(Mode = ExecutionMode.Query, OpenAccess = true)]  // bypasses EntityAccessPolicy
    Task<PlayerBriefInfo> GetPublicInfo();

    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    void SetName(string name);
}
```

- `Mode = ExecutionMode.Query` — method can be called without subscribing, strictly read-only
- `OpenAccess = true` — skip EntityAccessPolicy check (for public data readable by anyone)
- Query methods **must** return a value (void not allowed)
- Query methods are **not** generated in the regular `ApiClient` — they appear in the separate `QueryApi`
- **Note:** the legacy `[MetaMethod(Query = true)]` bool flag is still accepted but deprecated (`CS0618`); migrate to `Mode = ExecutionMode.Query`

**Client usage:**
```csharp
// Generated: ProfileServiceQueryApi
// Create once
var profileQuery = new ProfileServiceQueryApi(connection, serializer);

// Per-entity proxy
var api = profileQuery.EntityApi("player-123");
var info = await api.GetBriefInfoAsync();
var pub = await api.GetPublicInfoAsync();
```

**Server routing:** `MetaConnectionHandler` → `EntityGrain.HandleQueryAsync` → the generated provider's `HandleQueryAsync` → `DispatchCall`. No session grain, subscription, broadcast or sequence number.

**Access control:** Only methods the **server** declares as `Query` can be called this way, whatever the client sends; a Query sent as an ordinary RPC is refused too. What such a method does is up to the game: the generator reports the obvious writes in a Query body at compile time (`#error` on assignments to `State`, collection mutators, randoms), but at run time nothing stops the body from changing the state. By default, query calls respect the entity's `EntityAccessPolicy`. Use `OpenAccess = true` to bypass this for public read-only data.

### Signal Methods (Fire-and-Forget)

Sibling to Query. Like Query, runs read-only on the server without sequence/broadcast/replay machinery. Unlike Query, it returns **void** and the client does **not** wait for a result — neither a successful response nor a failure reason ever lands back on the client.

**Use cases:** heartbeat, telemetry pings, notification events that trigger a server-side side-effect (HTTP, matchmaker, push gateway) without mutating entity state.

```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Signal)]
    void NotifyHeartbeat(long clientTicks);

    [MetaMethod(Mode = ExecutionMode.Signal)]
    void RecordTelemetry(string eventName, string payload);
}
```

Generated client API is synchronous `void`:

```csharp
api.NotifyHeartbeatSignal(DateTime.UtcNow.Ticks);   // returns immediately
api.RecordTelemetrySignal("purchase", jsonBlob);     // same
```

**Contract:**
- Return type must be `void` (compile-time `#error` otherwise)
- Cannot combine with `Query`, explicit `Mode`, `Sync`, `SkipServerOnFalse`, `ForcePersist`
- Method body must not mutate state — same rule as Query (enforcement is runtime contract today; a compile-time walker is planned)
- A `void` body cannot await a cross-entity call, and nothing records or replays one — use `Mode = Server` if you need to chain into another entity
- `[ServerMetaService]` bridges **can** be called — the `ServerMetaContext` is flipped to `SignalMode`, which redirects Recorder writes to `NullPayloadWriter` (zero-alloc). Real side-effects (HTTP, Orleans grain hops) run; recording is silently discarded since there is no replay payload consumer

**Server routing:** `MetaConnectionHandler.SignalCallAsync` → `[OneWay] EntityGrain.HandleSignalAsync` → the generated provider's `HandleSignalAsync` → generated `{IService}SignalDispatcher.Dispatch`. Orleans treats the grain invocation as one-way — the connection handler does not wait for an ACK from the entity grain. Only methods the server declares as `Signal` are accepted.

**Access control:** Standard `EntityAccessPolicy` check is enforced (`UserOwned` / `OwnerOnly` / `Authorized` / `Open`). There is **no** `OpenAccess`-equivalent escape hatch — if you need public signals, use the Query path instead.

**Transport specifics:**
| Transport | Signal mechanism |
|-----------|------------------|
| InProcess | Direct grain invocation, no serialization beyond normal message handling |
| SignalR | `HubConnection.SendAsync(nameof(SignalCall), request)` — not `InvokeAsync`; no wire-level ACK |
| HttpPolling | `POST /meta-http/signal` → server returns `202 Accepted` **before** the signal body executes; handler runs in the background task scheduler |

**Error handling:** server-side exceptions are caught in `MetaProviderBase.HandleSignalAsync` and logged via `Logger.ProviderCallError`. They never reach the client. If you need confirmation of delivery, don't use Signal — use a regular method or a Query.

### Calling a Service from Server Code — `{Service}ServerApi` — 0.35.0+

Server code that is not itself running inside a meta call — admin tooling, framework grains, background jobs — has no `MetaContext` and therefore no cross-entity accessor. `{Service}ServerApi` is the entry point for that case, generated for every `[MetaService]` that declares a `StateType`:

```csharp
await grainFactory.GetServerApi<IProfileService>(playerId).AddResourcesAsync("gold", 500);
```

Optional arguments: a client version to run the call under, and `allowForcedMigration` for a method that needs a newer schema than the players have reached. See [Which client version an entity runs under](#which-client-version-an-entity-runs-under).

It routes through `IEntityGrainBase.HandleCallFromEntityAsync`, the same server-internal entry cross-entity calls use, so the call is an ordinary dispatch — replay recording, broadcast to every subscriber, persistence and sequence advance all happen, and a connected player sees the effect immediately. The entity needs no active subscriber: a cold entity activates, runs its migration ladder and persists.

`Mode = Notification` methods route to the `[OneWay]` grain entry instead; the returned Task completes on dispatch, not on the target's completion. A Notification returning no value also gets a synchronous `void X(...)` that drops that Task (await `XAsync` to observe a failed send). Errors of other modes surface as `InvalidOperationException` rather than being swallowed — a server-originated call has no client response channel to carry them.

**Declaring an admin method.** Nothing special is required — it is an ordinary meta method that clients cannot call:

```csharp
[MetaService(StateType = typeof(ProfileState), AccessPolicy = EntityAccessPolicy.UserOwned)]
public interface IProfileService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]
    void AddResources(string resource, int amount);
}
```

The server API deliberately includes `GenerateClientApi = false` methods — that combination is the point: a surface reachable only from inside the silo. Authorization is the caller's responsibility; there is no per-method access policy on this path, because reaching the class already means running as the server.

**Where it is emitted.** Shared projects get it behind `#if SHAREDMETA_SERVER` (so Unity and client builds, which have no Orleans, skip it). Server projects generate their own copy from referenced assemblies — without that pass the API would exist in no compiled assembly, since shared projects do not define the symbol.

**Hosting the admin surface.** For a web admin panel, put a thin ASP.NET endpoint in the silo host and call the server API from there; authorization uses the usual ASP.NET mechanisms. An external .NET tool can also connect as an Orleans client and call it directly, at the cost of referencing the game's shared assembly and `SharedMeta.Server.Core`.

### Inheriting a Service Contract — `[MetaMethod]` on the Implementation — 0.35.0+

Method ids and the client's broadcast-replay switch are built per compilation from method **declarations**. A `[MetaService]` interface that only inherits its contract from a referenced assembly has no declarations of its own, so it would generate nothing at all. Declare the contract's `[MetaMethod]` on the implementing class instead:

```csharp
// referenced package
public interface ILobbyRequester
{
    void OnMatchFound(MatchFoundEvent evt);
}

// game
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileLobbyService : IMetaService, ILobbyRequester { }   // empty

[MetaServiceImpl(typeof(IProfileLobbyService), typeof(ProfileState))]
public partial class ProfileLobbyService : IProfileLobbyService
{
    [MetaMethod(Mode = ExecutionMode.Notification)]
    public void OnMatchFound(MatchFoundEvent evt) { State.MatchId = evt.MatchId; }
}
```

The method then gets an id, a dispatcher case and a client replay case exactly like an interface-declared one. The base interface still supplies the signature guarantee — the class must implement the inherited member, so an argument-shape drift is a compile error rather than a silent protocol break. Generated code calls through the interface-typed variable, and the compiler resolves the inherited member.

### Notification Methods (Entity → Entity Fire-and-Forget) — 0.22.0+

Peer of Signal on the cross-entity axis. **Signal** is "client → entity, no wait"; **Notification** is "entity → entity, no wait". Use when one entity needs to inform another about a state change without blocking on the round-trip.

```csharp
[MetaService(StateType = typeof(ClanState))]
public interface IClanService : IMetaService
{
    // ProfileService.GainPoints fires this and continues without awaiting.
    [MetaMethod(Mode = ExecutionMode.Notification)]
    void AddPower(int delta);
}

[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(IClanService))]
public partial class ProfileService : IProfileService
{
    public void GainPoints(int amount)
    {
        S.Score += amount;
        if (!string.IsNullOrEmpty(S.ClanId))
            GetIClanService(S.ClanId).AddPower(amount);  // synchronous, fire-and-forget
    }
}
```

**Two call forms.** The cross-entity caller of a Notification has:
- `Task AddPowerAsync(int)` — the same shape as a `Server` method. The Task completes when the `[OneWay]` call has been sent, not when the target ran it. An `await` call site survives switching the method between `Server` and `Notification`.
- `void AddPower(int)` — only for a Notification returning no value (`void`, `Task`, `ValueTask`). Use it from code that does not otherwise await. If the method leaves Notification, the synchronous form disappears and every such call site stops compiling. A discarded `_ = AddPowerAsync(...)` would instead keep compiling and turn into an unawaited request/response call, which breaks the caller's replay recording.

`{Service}ServerApi` has the same pair. The synchronous name is the declared name without an `Async` suffix (`Task NotifyAsync()` → `Notify()`). If it collides with another generated caller with the same parameters, generation fails with an `#error` asking for a rename (keep the wire name with `Alias`).

**Same-entity target.** When the target is this very entity, the call runs in place inside the outer call (no OneWay hop). A synchronous call to a `Task`/`ValueTask` body that has not finished by the time it returns throws `InvalidOperationException`: nothing awaits it, and its continuation would mutate state after the outer call has already broadcast and persisted. Await `XAsync` in that case, or keep the body synchronous.

**What changes vs `Mode = Server` cross-entity call:**
| | `Server` cross-entity (await) | `Notification` |
|---|---|---|
| Caller waits for target | Yes | No |
| Result observable to caller | Yes | No (target's return is discarded) |
| Recorded in caller's replay payload | Yes | No (client replay skips this call entirely) |
| Target broadcasts to its subscribers | Yes | Yes (independent of caller) |
| Errors in target | Propagate to caller as `InvalidOperationException` | Logged on the target only — never reach the caller |
| Caller can read target state after this call | Yes | **No** — there's no observable order |

**Contract:**
- Return type must be `void`, `Task` or `ValueTask` — no `Task<T>` / `ValueTask<T>` (there is no return value)
- `GenerateClientApi = false` is implicit — clients never originate Notifications. Enforced on both sides since 0.35.0: no client API is generated, the dispatcher rejects a client-originated call, and negotiation marks the method `Rejected` while still mapping server→client so broadcasts replay normally. Subscribers replay the body, so a changed body needs a `Version` bump like any replayed method (§20 *Changing a body without changing its arguments*). Before 0.35.0 only the client-side suppression happened, so a forged packet carrying the method id reached the body.
- Cannot combine with `Sync`, `SkipServerOnFalse`, `ForcePersist`
- Cannot be overridden at runtime — structural trait
**Server routing:** caller-grain dispatches via `IEntityGrain.HandleCallFromEntityOneWayAsync` (marked Orleans `[OneWay]`). Source grain does not wait for the target; a failed send is logged by the source grain. The target grain processes the call body normally (state mutates, broadcasts to its own subscribers, persists if `ForcePersist` was set on the impl method) but the `EntityCallResult` is discarded. No `CrossEntityOperationInfo` is recorded into the caller's replay payload, so client-side replay reads nothing for this call site.

**When to use Notification:**
- Caller doesn't read the target's state after the call (clan-power delta from profile is a textbook fit: profile never reads clan state)
- Target's broadcasts independently reach its own subscribers (clan-state broadcasts to clan subscribers — caller doesn't need to act as the bridge)
- The caller-target sync round-trip dominates the latency budget (visible in p99 of high-volume cross-entity paths)

**When NOT to use Notification:**
- You need transactional consistency (e.g. "transfer money A→B" — must observe success of debit before commit)
- Caller reads target state immediately after the call
- A failure in the target must roll back the caller's mutation
- The result value drives caller logic

**Performance:** removes one grain-to-grain `await` from the latency path. In the ClanWars stress test (1000 + 1000 simulated players, 120s, single dev machine), flipping `AddPower` to `Notification` produced:
- Cold-path operations (`Connect`, `ResolveProfile`, `CreateClan`) — p99 dropped 8–21× (clan grain no longer holds the caller while activating)
- High-volume RPCs (`GainPoints`, `ApplyToClan`) — throughput +20% at the same p99 wall under CPU saturation

---

## 5. Deterministic Random

> **Need non-integer math?** `float`/`double` are not deterministic across platforms and will cause desyncs in Optimistic/CrossOptimistic methods. Use [CoreGame.FixedPoint](https://github.com/CoreGameIO/SharedLibs/tree/main/FixedPoint) (`Fp` type, Q48.16 backed by `long`) — see [Fixed-Point Arithmetic](#fixed-point-arithmetic) below.

### Two Random Systems

| | `Context.Random` (Optimistic) | `Context.ServerRandom` (Server) |
|---|---|---|
| Algorithm | xoshiro128** | xoshiro128** |
| Seed sync | Transmitted on subscribe | Independent on server |
| Client execution | Real generation | Replays recorded values |
| Server execution | Real generation | Real generation + recording |
| Desync detection | ScrollId delta comparison | N/A (replayed) |
| Persistence | `OptimisticRandomBytes` | `ServerRandomBytes` |
| Use case | Game mechanics both sides see | Loot, server secrets |

### API

```csharp
int value = Context.Random!.Next(100);          // [0, 100)
int ranged = Context.Random!.Next(10, 20);      // [10, 20)
float f = Context.Random!.NextFloat();           // [0.0, 1.0)

int secret = Context.ServerRandom!.Next(1000);   // Server generates, client replays
```

### Seeding

Fresh entity randoms (server, optimistic, `[NamedRandom]` slots) are seeded from a string passed to `MetaRandom.FromString` (FNV-1a hash). Default: `"{entityId}:{streamName}"`. **Once the random advances and the entity persists, the seed is never consulted again** — `EntityGrainState.{Server,Optimistic,NamedRandoms}Bytes` carry the full internal state (s0/s1/s2/s3 + ScrollId), and that's what the client receives via `SubscribeResponse`.

**The seed is server-side-only.** It is never serialized, never sent over the wire, and never reconstructed by the client. Clients reconstruct `MetaRandom` from the persisted bytes, so optimistic execution and replay see the same advanced state the server has — without knowing how the stream started.

**Override seeding to inject entropy.** When you recreate an entity with the same id (profile reset → recycled expedition counter, regenerated game grain) the deterministic seed string produces the same stream. Two ways to inject non-deterministic entropy:

```csharp
// (A) Per-host: option-driven, no provider subclassing.
services.Configure<EntityGrainOptions>(o =>
{
    o.FreshRandomSeedFactory = (entityId, streamName) =>
        $"{entityId}:{streamName}:{DateTime.UtcNow.Ticks:x}:{Random.Shared.NextInt64():x}";
});
```

```csharp
// (B) Per-provider: subclass MetaProviderBase and override directly.
protected override string CreateFreshRandomSeed(string streamName)
    => $"{Context.EntityId}:{streamName}:{DateTime.UtcNow.Ticks:x}";
```

The factory and override are invoked **only when no persisted bytes exist** for that stream — once a stream is in motion, the factory is irrelevant. `[NamedRandom(Seed = "literal")]` continues to bypass both paths (the attribute exists specifically to pin a stream to a fixed seed across all entities).

### Named Random Streams

`Context.Random` is a single shared stream. When different game mechanics (combat, loot drops, map generation) share it, advancing one advances the stream seen by the others — which makes changes to one system subtly alter outputs in unrelated ones. Declare independent streams on the state with `[NamedRandom]`:

```csharp
[SharedState]
[NamedRandom("Combat")]
[NamedRandom("Loot")]
[NamedRandom("MapGen", Seed = "map-v2")]  // explicit seed literal — fixed across entities
public partial class GameState : ISharedState { ... }
```

Each attribute generates a typed accessor on the service `Context` partial:

```csharp
int dmg  = CombatRandom.Next(100);      // independent from Loot and MapGen
int item = LootRandom.Next(drops.Count);
float h  = MapGenRandom.NextFloat();
```

Semantics mirror `Context.Random` — identical algorithm and seed on server and client, so Optimistic methods see the same values on both sides. Server-only (`ServerRandom`-style) scope is not yet supported.

**Seed derivation:** default is `entityId + ":" + Name` (FNV-1a). Pass `Seed = "literal"` on the attribute to pin the stream to a fixed seed regardless of entity.

**Persistence:** all named randoms pack into one positional `byte[]` blob (`EntityGrainState.NamedRandomsBytes`, Id 7). Order = attribute declaration order on the state class. Names are not stored, so **add new streams at the end**: in entities already saved, a reorder swaps the streams, and an attribute inserted or removed above others shifts them all (a stream pinned with `Seed` continues another stream's sequence). Client and server stay in agreement either way, because both take the stored bytes.

**Desync detection:** server emits a per-index `long[] NamedRandomScrollDeltas` with every operation (answer or broadcast) (null when nothing advanced). Client compares its local deltas and fires `IDesyncDiagnostics.OnRandomDesync` with method name suffixed `[NamedRandom:{i}]`. On `ServerPatch` / `ServerReplace` / broadcast catch-up, the client calls `Skip(delta)` per-index to stay in sync.

**Transport:** `SubscribeResponse`, `ConnectResponse`, `ResubscribedEntityInfo` carry `NamedRandomsBytes` on initial snapshot and re-subscribe after transport reconnect.

**When not to use:** if you only have one logical random stream, `Context.Random` is simpler — no attributes, no per-stream naming. Named streams earn their keep when mechanics must be decoupled.

---

## 6. Cross-Entity Calls

### How It Works

1. Declare the target service as a dependency in `[MetaServiceImpl]`. The source generator
   injects a typed `GetI{Service}(entityId)` accessor into the consumer's partial class:

   ```csharp
   [MetaServiceImpl(typeof(IExpeditionService), typeof(ExpeditionState), typeof(IProfileService))]
   public partial class ExpeditionService : IExpeditionService
   {
       // Generator injects: GetIProfileService(string entityId) into this partial class.

       public async Task<MoveResult> Move(int dx, int dy)
       {
           var profile = GetIProfileService(State.ProfileEntityId!);
           bool spent = await profile.SpendEnergyAsync(Config.MoveCost);
           // ...
       }
   }
   ```

   > **Do not use `Context.GetEntityApi<T>(id)`** — removed in 0.12.4. The typed
   > `GetI{Service}` method is the only supported entry point; the dependency entry in
   > `[MetaServiceImpl(..., typeof(IService))]` is what tells the generator to emit it
   > and to wire the server/replay/cross-optimistic routing.

2. On server: `MetaProviderBase.EntityCallHandler` resolves target grain, calls `HandleCallFromEntityAsync`

3. Target entity executes, broadcasts to ITS subscribers, returns result

4. A `CrossEntityOperationInfo` is recorded, with the target's id and sequence number and the result

5. `SessionManager` uses this to suppress duplicate broadcasts (it advances the sequence number it knows for the target entity)

### Sibling-Service Calls (0.20.0)

A "sibling" is another `[MetaServiceImpl]` hosted on the same `TState` as the caller — both impls live in the same `EntityGrain`. 0.20.0 makes sibling calls cheap (typed in-process, no serialization, no grain RPC) while keeping the existing cross-entity API intact.

#### Implicit — `GetI{Service}(entityId)` self-detect

The existing cross-entity getter gains a runtime self-detect: when `entityId == Context.EntityId` and the requested service is hosted on this grain's `TState`, the accessor returns a generated `{Service}SiblingCaller` that wraps the cached sibling impl. Each method forwards directly to the impl with typed args — no `CallEntityAsync`, no payload bytes.

```csharp
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState),
    typeof(IInventoryService))]                 // declare InventoryService dep
public partial class ProfileService : IProfileService
{
    public async Task SendGift(string targetEntityId, int itemId)
    {
        // Works whether targetEntityId is self, a friend, or anyone else.
        // Self-id → sibling-bypass (no RPC). Different id → real cross-entity grain hop.
        await GetIInventoryService(targetEntityId).GrantItemAsync(itemId);
    }
}
```

This fixes the "gift-to-self deadlock": pre-0.20.0, calling `GetIInventoryService(self).GrantItem(...)` deadlocked because Orleans grain RPC into a non-reentrant grain stalls awaiting itself.

A call back into an entity further up the chain (A → B → A) cannot run either: A is waiting for B. Each cross-entity call carries its chain (`RpcCall.CallChain`), and such a call throws `CrossEntityCycleException` at once instead of blocking both entities until the grain call timeout. Restructure so the inner entity returns data instead of calling back, or use `Notification` for the callback.

The chain also survives server code: a `[ServerMetaService]` awaited by a meta method that calls an entity through a generated `ServerApi` passes the running call's chain on (`CrossEntityCallScope`), so A → server code → B → A, and server code calling back into its own entity, fail the same way. Outside an entity call — admin tools, framework grains, background jobs — `ServerApi` carries no chain. Work a call starts without awaiting no longer counts as waiting once that call has ended.

#### Explicit — `Get{Iface}SiblingAsync()`

For each entity-service dep whose `[MetaService(StateType=...)]` matches this impl's `TState`, the generator emits an async sibling accessor returning the **original** interface:

```csharp
public async Task ApplyDailyBonus()
{
    var inv = await GetIInventoryServiceSiblingAsync();
    inv.GrantItem("daily_bonus", 1);  // sync method on original interface
    State.LastBonusUtc = Context.ServerTimeTicks;
}
```

The `await` resolves the callee's `[ServiceConfig]` entries through their own `IMetaConfigProvider<TConfig>.GetConfigAsync` (server). Multi-config siblings (different `[MetaConfig]` types on the same state) each see their own typed config branch independently of the calling service's configs.

Use the implicit `GetI{Iface}(entityId)` accessor when the target id is dynamic (potentially self); use `Get{Iface}SiblingAsync()` when the intent is "this entity's own sibling".

#### Multi-config siblings — different `[MetaConfig]` types on one entity

Each service on the same state declares its **own** config types. This is useful when one entity has multiple independent config domains that release on different schedules — say, an inventory balance config maintained by economy designers vs. a quest text config owned by writers. Every config of the state is in the entity's pool, so a service's accessors resolve whether it is dispatched directly or through `Get{Iface}SiblingAsync()`.

```csharp
// Two separate config classes — different release cadence, different owners
[MetaConfig]
public class ProfileConfig
{
    public int StartingEnergy { get; set; } = 100;
}

[MetaConfig]
public class InventoryBalanceConfig
{
    public Dictionary<string, int> ItemPrices { get; set; } = new();
    public int MaxStackSize { get; set; } = 99;
}

// Service #1 — uses ProfileConfig
[MetaService(StateType = typeof(ProfileState))]
[ServiceConfig(typeof(ProfileConfig), "Config")]
public interface IProfileService : IMetaService { ... }

// Service #2 — same state, its own config
[MetaService(StateType = typeof(ProfileState))]
[ServiceConfig(typeof(InventoryBalanceConfig), "Config")]
public interface IInventoryService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)]
    int Buy(string itemId, int qty);
}

[MetaServiceImpl(typeof(IInventoryService), typeof(ProfileState))]
public partial class InventoryService : IInventoryService
{
    public int Buy(string itemId, int qty)
    {
        // Generator emits typed Config getter for InventoryBalanceConfig — independent of
        // ProfileConfig that the sibling ProfileService uses.
        var price = Config.ItemPrices[itemId] * qty;
        State.Coins -= price;
        return price;
    }
}

// Both services on ProfileState, calling each other as siblings
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState),
    typeof(IInventoryService))]    // declare InventoryService dep
public partial class ProfileService : IProfileService
{
    public async Task<int> BuyDailyBundle()
    {
        var inv = await GetIInventoryServiceSiblingAsync();   // ← reads InventoryBalanceConfig from the call's pool
        var spent = inv.Buy("daily_bundle", 1);                // ← uses InventoryBalanceConfig.ItemPrices
        State.LastDailyBundleUtc = Context.ServerTimeTicks;    // ← reads ProfileConfig.StartingEnergy elsewhere
        return State.Coins;
    }
}
```

Both `IMetaConfigProvider<ProfileConfig>` and `IMetaConfigProvider<InventoryBalanceConfig>` must be registered with DI on the server. Each can have its own `[MetaConfigVersion]` rules, version stream, and download URL — they evolve independently.

On both sides the sibling reads its accessors from the shared `Context.Configs`, which holds every config of the state, resolved for the call (pin, Global, `[NoMigrate]` floor alike) — so `Optimistic` / `CrossOptimistic` outer modes work as long as a client provider is registered for each type.

#### What's preserved across the boundary

Sibling-bypass is a **typed in-process call** — semantically equivalent to invoking a private helper method on the impl. Specifically:

- **State** — same `Context.State` instance.
- **Random streams** — same `Context.Random` / `Context.ServerRandom` / named-randoms (advances are recorded once into the outer's replay payload).
- **Patch / change tracking** — same `Context.PatchWrapper` and `ChangeTracker`. `ServerPatch` / `ServerReplace` / `Optimistic` / `CrossOptimistic` modes ship one patch per outer call regardless of how many siblings were invoked.
- **By-reference args** — typed C# call, no serialization. Mutations the sibling makes to passed-in objects are visible to the caller.

#### What's not preserved (by design)

- **`[Transformer]` Box/Unbox** — transformers run on serialization boundaries (the generated argument packing and unpacking). Sibling-bypass skips both, so transformers don't fire. If your method depends on a transformer, the dep can't be a sibling — has to be a real cross-entity dep (different `TState`).
- **Implicit rollback on exception** — sibling-bypass shares the outer's mutation pipeline. If a sibling throws after a partial mutation, the partial state IS observable to the outer. User code that needs rollback should snapshot state before the sibling call and restore on catch.
#### Runtime safety-net

For dynamic paths that bypass the typed accessor (e.g. raw `Context.CallEntityAsync(...)` with a self-id), `EntityGrain.EntityCallHandler` also checks self-targeting and routes through `MetaProviderBase.HandleNestedCallAsync(...)` — runs `DispatchCall` as a sub-operation under the outer `MetaContext`. New `ServerMetaContext.PushNestedOperation` / `PopNestedOperation` helpers swap the inner replay-buffer and `CrossEntityCalls` list so the outer's recording state survives.

#### Required: dep `StateType`

Every entity-service dep declared in `[MetaServiceImpl(typeof(I), typeof(TState), typeof(IDep), ...)]` must carry `[MetaService(StateType = typeof(DepTState))]` on the dep interface. Without this, the framework can't decide whether sibling-bypass is type-safe and the generator emits `#error` in the consumer's compilation.

### Client-Side Cross-Entity (CrossOptimistic)

Client uses `CrossOptimisticMetaContext<TState>` for local execution on cached target state. The target's context matches what its grain uses on the server: its own `EntityId`, the caller's `CallerId` and time, the target's configs, optimistic and named randoms (advanced locally exactly as the grain advances them) and sibling resolution. Results are recorded per call (`MetaContext.CrossEntityResults`) and compared against server results for desync detection. Once the local execution finishes, each target's state container raises `OnMutated` — the server leaves the caller out of the targets' broadcasts.

### Broadcast Suppression

When Entity A calls Entity B, players subscribed to both A and B would see Entity B's operation twice (once in A's RPC response, once as B's broadcast). SessionManager prevents this by advancing the sequence number it knows for Entity B when processing Entity A's cross-entity call.

### Read-Only Method Calls (Query Targets)

A cross-entity call to a `[MetaMethod(Mode = ExecutionMode.Query)]` method is a read: the target runs it without advancing its sequence, broadcasting to its subscribers or persisting. The call site is the same `GetI{Service}(id)` accessor:

```csharp
[MetaService(StateType = typeof(ClanState))]
public interface IClanService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Query)]
    int GetMemberCount();
}

// In a service that declares IClanService as a dependency:
int members = await GetIClanService(State.ClanId).GetMemberCountAsync();
```

**How it works:**
- **Server:** the generated `EntityRecorder` calls `IServerRecordContext.QueryEntityAsync` → target grain `HandleQueryFromEntityAsync`. Only query method ids are accepted there. The result is recorded into the caller's replay payload, same as any cross-entity result.
- **Client:** replay reads the recorded result; CrossOptimistic executes the query locally on the cached target state, as for any cross-entity call.
- **Access:** like every cross-entity call, no client access policy or `[RequirePermission]` check runs on the target. What the query returns is recorded into the **caller's** replay and reaches every subscriber of the caller — return only what those subscribers may see.

Prefer a Query method over `Context.GetState<T>` when a projection is enough: `GetState` records the whole target state into the caller's replay. Reads still queue behind the target's other calls (the grain is single-threaded) — for a value read on every call, have the target push it to the reader via `Notification` instead.

### Read-Only State Access (Context.GetState)

Read another entity's state without calling a method on it. Available as a system method on `MetaContext` — no explicit dependency injection required.

```csharp
// Read a neighbor shard's state (returns null if entity doesn't exist)
var neighborState = await Context.GetState<ShardState>("shard_north");
if (neighborState != null)
{
    // Use neighbor data for map generation, validation, etc.
    var borderTiles = neighborState.SouthBorder;
}
```

**How it works:**
- **Server:** Calls target grain via `[AlwaysInterleave]` method (read-only, no sequence increment, no broadcasts). Records state bytes to replay payload.
- **Client (replay):** Reads pre-recorded bytes from replay payload — deterministic, no network call.
- **`[AlwaysInterleave]`:** Prevents deadlocks when two entities read each other's state simultaneously, and lets A → B → `GetState(A)` answer while A waits (the reader sees A's state at that await). Reading your own entity needs no grain hop.
- **Result is nullable:** Returns `null` when the target entity type is unknown or nobody created the entity (no stored record, no changes) — not a default-constructed state.

**Use cases:**
- Map generation split into shards where each shard reads neighbors
- Validation against another entity's state before mutation
- Aggregation of data from multiple entities

**Limitations:**
- Not supported in `CrossOptimistic` mode (throws `NotSupportedException`)
- Read-only — you get a deserialized copy, mutations don't affect the target entity
- Each call is a grain-to-grain hop on the server — for high-frequency reads, consider caching

---

## 6.5. Server-Only Services (Bridges)

`[ServerMetaService]` marks an interface as a **bridge to the server-only world** —
non-deterministic sources (RNG, wall clock, external HTTP), Orleans grain-to-grain
calls (lobby, matchmaker, map allocator), or any side-effect that the client cannot
legitimately re-execute.

A bridge service is **not** an entity. It has no `[SharedState]`, no subscribers, no
access policy, no RPC dispatcher. Clients never talk to it over the wire. It only
ever runs on the server; the framework captures each call's return value into the
replay payload and the client **reads back** that value from the payload during replay
instead of executing anything. This is the same mechanism that backs `Context.ServerRandom`
(§5), but generalised to any interface you define.

### When to use it

Reach for `[ServerMetaService]` when the answer to a call is **authoritative on the
server** and cannot be reproduced deterministically on the client:

- Random sources with server-held seed (`IRandomService`)
- Orleans grain calls leaving the entity boundary (`ILobbyRequester`, `IMapManager`, `IMatchmakerRequester`)
- External HTTP / gRPC calls (payment gateway, leaderboard service, push-notification gateway)
- Any "give me an id / ticket / allocation" pattern where the source of truth lives outside the entity

Reach for `[MetaService]` instead when the logic **is** deterministic and tied to a
state the client can replay (the full client-side optimistic or patch replay path).

### `[ServerMetaService]` vs `[MetaService]`

| Aspect                    | `[MetaService]`                         | `[ServerMetaService]`                           |
|---------------------------|-----------------------------------------|-------------------------------------------------|
| Has `[SharedState]`?      | Yes (required)                          | No                                              |
| Entity subscribe?         | Yes (`AccessPolicy`, broadcasts)        | No                                              |
| Client-callable over wire?| Yes (generated `{Name}ApiClient`)       | No (no wire API is generated)                   |
| Impl class attribute      | `[MetaServiceImpl(iface, stateType)]`   | **No attribute** — plain class, DI-registered   |
| Client-side behaviour     | Deterministic re-execution / patch apply| **Replayer reads recorded return value**        |
| Server-side behaviour     | Dispatcher → impl                       | DI-resolved impl (optionally wrapped by Recorder)|
| Dispatcher generated      | `{Iface}Dispatcher.g.cs`                | None                                            |
| Recorder/Replayer generated| None                                   | `{Iface}Recorder.g.cs` + `{Iface}Replayer.g.cs` |
| Consumed from meta method | Declared as dependency in `[MetaServiceImpl(..., typeof(IT))]`; used as `GetIT(entityId)` | Declared as dependency in `[MetaServiceImpl]` |

### Pattern (teaching example — `IMapManager`)

Imagine `PlayerProfileService.JoinMap(...)` that must allocate a map slot on the
server side. Map allocation state lives in an Orleans grain (`IMapAllocatorGrain`),
not in a `[SharedState]` — the client doesn't need to replay allocation logic, it
only needs to know the resulting `mapId`.

**Shared layer — interface:**

```csharp
[ServerMetaService]
public interface IMapManager
{
    Task<string> RequestMap(MapRequest request);
    Task ReleaseMap(string mapId);
}
```

Task-returning methods are typical — bridge work is usually async (grain hops, HTTP).

**Server-only project — plain POCO implementation, NO `[MetaServiceImpl]`:**

```csharp
public class MapManager : IMapManager
{
    private readonly IGrainFactory _grainFactory;

    public MapManager(IGrainFactory grainFactory) => _grainFactory = grainFactory;

    public Task<string> RequestMap(MapRequest request)
        => _grainFactory.GetGrain<IMapAllocatorGrain>(0).AllocateAsync(request);

    public Task ReleaseMap(string mapId)
        => _grainFactory.GetGrain<IMapAllocatorGrain>(0).ReleaseAsync(mapId);
}
```

**Server DI registration:**

```csharp
// Program.cs
services.AddTransient<IMapManager, MapManager>();
// or AddSingleton if the impl is itself stateless
```

**Consumption from a meta service — declare as dependency:**

```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IPlayerProfileService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)]
    Task<string> JoinMap(JoinMapRequest request);
}

// IMapManager listed as a dependency — the generator adds a MapManager property to the impl
[MetaServiceImpl(typeof(IPlayerProfileService), typeof(ProfileState), typeof(IMapManager))]
public partial class PlayerProfileService : IPlayerProfileService
{
    public async Task<string> JoinMap(JoinMapRequest request)
    {
        var mapId = await MapManager.RequestMap(new MapRequest { ... });
        State.CurrentMapId = mapId;     // state mutation goes into [SharedState]
        return mapId;
    }
}
```

The `MapManager` property is produced by the generated `*.Context.g.cs`
partial (and the same accessor in the `_PatchTracked` copy). On server it points at your real impl (wrapped by the generated `Recorder`);
on client it points at the generated `Replayer` that feeds the pre-recorded return
value back from the replay payload. The same `JoinMap` method body runs on both
sides with no `#if SERVER` branching.

### How Recorder / Replayer work (user's view)

For every method on a `[ServerMetaService]` interface the generator produces two wrappers:

- **`{Iface}Recorder`** — activated on the server for each `Mode = Server` meta-method
  invocation. It calls the real impl, serialises the return value with the active
  `IMetaSerializer`, and appends it to the call's replay payload. Methods returning
  `Task` (no result) write a zero-byte marker so the Replayer keeps its stream in order.
  Supports generic methods (with `where` constraints) and `in`/`ref`/`out`/`ref struct`
  parameters. When `IServerRecordContext.ServerServiceTap` is attached (e.g. by
  `SharedMeta.Inspector`), each call is also recorded as a `server_service` child span
  with decoded args/results and trace propagation into downstream `{Service}ServerApi`
  entity calls; when idle, the fast path adds zero allocations.
- **`{Iface}Replayer`** — activated on the client during replay. Each call reads the
  next slot from the replay payload, deserialises the return value, and hands it
  back. Parameters are **ignored** — the value was decided on the server.

Because replay is strictly positional, **call order on the server must match call
order on the client-side replay**. Normally this is automatic (the client re-runs
the same deterministic method body), but watch out for:

- Branching on `DateTime.Now` or other non-deterministic globals before a bridge call
- Client-side code that skips calls due to a local-only short-circuit
- Adding a new bridge call without a version bump in persisted replay payloads

`Context.ServerRandom` uses this exact plumbing — it's just a specialised
`[ServerMetaService]` with its own recorder/replayer optimised for numeric output.

### Anti-pattern (the one that bites LLM agents)

Do **not** combine `[ServerMetaService]` with `[MetaServiceImpl]`, and do **not**
give a bridge service its own `[SharedState]`:

```csharp
// ❌ BROKEN — this is not a valid combination
[ServerMetaService]
public interface IMapManager { ... }

[MetaServiceImpl(typeof(IMapManager), typeof(MapManagerState))]  // ← wrong
public class MapManager : IMapManager { ... }
```

This configuration is a category error: `[ServerMetaService]` declares the service
has no shared state and no wire dispatcher, while `[MetaServiceImpl(..., stateType)]`
declares it is a state-ful entity service. The source generator detects this exact
combination and emits a `#error` in the generated `ServerMetaConfiguration.g.cs`
naming the class — if you see that diagnostic, pick one of two fixes:

- **Keep it as a bridge** (the normal case): drop `[MetaServiceImpl]` from the class,
  make the impl a plain class, register it in server DI, and reference `IMapManager`
  as a dependency in the consumer's `[MetaServiceImpl(..., typeof(IMapManager))]`.
  Any persistent server state lives in Orleans grains.
- **Turn it into a real entity service**: drop `[ServerMetaService]` from the
  interface, replace it with `[MetaService(StateType = typeof(MapManagerState), AccessPolicy = …)]`,
  and accept that clients will be able to subscribe and call it directly (pick the
  access policy accordingly).

### Checklist — is `[ServerMetaService]` the right choice?

- [ ] The return value is authoritative on the server (random, grain state, external API)
- [ ] The client does not need to subscribe to this service or receive broadcasts from it
- [ ] There is no `[SharedState]` that represents the service's data on the client
- [ ] The impl class is a plain POCO registered in server DI
- [ ] All `Mode = Server` meta methods that call it can tolerate replaying the recorded return value on the client

If all five are true — `[ServerMetaService]` fits. If any fail, use `[MetaService]`.

---

## 6.6. Stateless Meta Services

`[StatelessMetaService]` marks a service with **no entity, no state** — resolution requires only
materializing a linked `[MetaConfig]`. Different from `[ServerMetaService]`: a stateless service
IS client-callable (two paths below); it's just never entity-bound. Use it for pricing/formula
services, item-registry lookups, or any business logic that only needs config, not per-player
state.

```csharp
[MetaConfig]
public class ShopConfig { public int BaseCost { get; set; } = 42; }

[StatelessMetaService(typeof(ShopConfig))]
public interface IPricingService
{
    int ComputeCost(int quantity);
}

// Impl gets ONLY a typed Config property — no Context, no Random, no ServerTimeTicks, no
// dependencies. Pure function of (Config, method args) by design.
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

With such a shared assembly, declare the service as a dependency and the generator emits
`GetIPricingServiceAsync()`:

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

The config version follows the caller's client version; a server-originated call, or any call on an
`[EntityScope(Global)]` entity, uses `IConfigVersionResolver.CurrentClientVersion`.

### Path 2 — resolve directly from `MetaClient`, no entity subscribe

```csharp
IPricingService pricing = await client.GetIPricingServiceAsync();
int cost = pricing.ComputeCost(qty);
```

No entity means no pinned `MetaConfigVersion` to read — this path resolves the version via a
lightweight non-entity RPC (mirrors `GetConfigDownloadUrlAsync`), then materializes it through the
registered `IClientMetaConfigProvider<TConfig>` (same Static/Downloading/Composite providers as
everywhere else). Requires an explicit host opt-in:

```csharp
// ASP.NET DI — pairs with app.MapMetaConfigDownload() / AddMetaConfigPublicUrl
builder.Services.AddGeneratedStatelessConfigVersionSource();
```

All bundled transports implement the version-resolve RPC. `InProcessServer` takes the source as the
`configVersionSource` constructor argument. A custom transport derived from `MetaHubConnection` has
it too; one that implements `IConnection` directly throws `NotSupportedException` until it does.

### Checklist — `[StatelessMetaService]`

- [ ] No `[SharedState]`, no entity, no subscribe
- [ ] Impl class is `partial`, carries `[StatelessMetaServiceImpl(typeof(IThing))]`
- [ ] Interface carries `[StatelessMetaService(typeof(TConfig))]` — ConfigType is required
- [ ] Inside a `[MetaServiceImpl]`: the config is declared with `[ServiceConfig]` and the implementation created with it (see Path 1)
- [ ] For Path 2, host called `services.AddGeneratedStatelessConfigVersionSource()` and registered an `IClientMetaConfigProvider<TConfig>` client-side

---

## 7. Triggers & Subscribers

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

Triggers execute server-side as nested operations within the parent call. The trigger's result is included in `TriggerOperations` of the response.

On clients, triggers follow their method: an Optimistic / CrossOptimistic caller runs them locally right after the body (all conditions first, then the triggers in order — as the server does); broadcast recipients replay them, or apply their patches when the method reached them as a patch; after a ServerReplace the replaced state already contains them.

### Framework Contracts (Lobby / Matchmaking)

A framework contract like `ILobbyListener` is an ordinary interface — nothing about it is
special-cased by the dispatcher. Wire it up in two places:

```csharp
// 1. Inherit it on the service interface: dispatch and the generated APIs are typed on this.
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService, ILobbyListener { }

// 2. Put [MetaMethod] on the implementation. The declarations live in the framework assembly
//    and carry no syntax in your compilation, so the attribute has to go here - that is what
//    assigns a method id, emits the dispatcher case and enables client-side replay.
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState))]
public partial class ProfileService : IProfileService
{
    [MetaMethod(Alias = "OnMatchFound", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    public void OnMatchFound(MatchFoundEvent e)
    {
        State.IsSearching = false;
        State.CurrentGameId = e.MatchId;
    }
    // ... OnMatchCancelled, OnMatchmakingUpdate
}
```

`GenerateClientApi = false` keeps them server-originated: clients get no API, and the dispatcher
rejects a client packet carrying their id. `Server` rather than `Notification` so the caller can
await delivery and see a failure - `Notification` dispatches `[OneWay]` and has nothing to wait on.

### Calling a service through its contract

`ILobbyListener` carries `[MetaServiceContract]`, so the generator emits an awaitable mirror
**into the contract's own assembly**:

```csharp
public interface ILobbyListenerServerApi
{
    Task OnMatchFoundAsync(string entityId, MatchFoundEvent @event);
    // ...
}
```

That placement is the point: `LobbyGrain` lives in the framework and cannot name `IProfileService`,
but it can name the contract. The entity id is an argument rather than a binding, so one instance
serves every target — inject it and keep it:

```csharp
public LobbyGrain(ILogger<LobbyGrain> logger, ILobbyListenerServerApi? players = null) { ... }

await _players.OnMatchFoundAsync(entityId, evt);
```

The implementation is generated into the assembly of whichever service inherits the contract and
registered in DI. Declare it nullable: a host may register a framework component whose contract the
game does not use.

Delivery is a normal dispatch - state mutates, subscribers get a broadcast, the entity persists,
clients replay the method body - and it works on a cold entity, so an offline player still has the
result waiting when they next subscribe.

Declare your own contract the same way: put `[MetaServiceContract]` on an interface in an assembly
both sides can see, inherit it on a `[MetaService]`, and the mirror plus the binding are generated.

### Client Method Subscriptions

Subscribe to specific methods being replayed from broadcasts through the generated API client's
events; the method declares `[MetaMethod(ReplayEvents = ReplayEvents.After)]` (see Replay Events):

```csharp
profileApi.OnMatchFound_Replayed += e => Console.WriteLine($"Match found: {e.MatchId}");
```

---

## 8. Push-Based Change Tracking

Push-based change tracking for client-side UI binding. Zero server overhead — `ChangeTracker` is `null` on server. Changes are recorded as a tree of struct nodes in a pooled list, batched and flushed after method completes.

### Architecture

```
MetaMethod executes on CLIENT
  │  ChangeTracker.Current is set (AsyncLocal)
  │
  │  state.Health = 100
  │    → generated setter writes value + ChangeTracker.Current?.RecordFieldChange(...)
  │
MetaMethod ends → ChangeTracker.FlushAndNotify()
  │  → walk tree, notify type-level subscribers, return pool

SERVER: ChangeTracker.Current == null → zero overhead
```

### Marking fields with [Tracked]

Add `[Tracked]` to private backing fields. The generator produces public properties with tracking setters:

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0), MemoryPackInclude, Tracked] private int _gold;
    [Key(1), MemoryPackOrder(1), MemoryPackInclude, Tracked] private int _health = 100;
    [Key(2), MemoryPackOrder(2)] public List<Character> Characters { get; set; } = new();
}
```

Rules:
- Field must be **private** with underscore prefix (e.g. `_gold`)
- Field must have a serialization attribute (`[Key(n)]` or `[MemoryPackOrder(n)]`)
- Add `[MemoryPackInclude]` for MemoryPack (required for private fields)
- **MessagePack**: use `[MessagePackObject(true)]` (AllowPrivate) on the state class — required because `[Tracked]` fields are private
- Generator creates public property: `_gold` → `public int Gold { get; set; }` with tracking setter
- No formatter registration needed — the backing field is serialized directly as `T`

### Generated code

The generator produces (in a single `ChangeTracking.g.cs`):

**1. Unified `TrackingProperty` enum** — one enum for all `[Tracked]` types:
```csharp
public enum TrackingProperty
{
    GameState_Gold = 0,
    GameState_Health = 1,
}
```

**2. Partial class with tracking properties:**
```csharp
public partial class GameState
{
    public const int TrackedTypeId = 0;

    [MemoryPackIgnore, IgnoreMember]
    public int Gold
    {
        get => _gold;
        set
        {
            if (EqualityComparer<int>.Default.Equals(_gold, value)) return;
            var _tracker = ChangeTracker.Current;
            if (_tracker != null)
                _tracker.RecordFieldChange(this, TrackedTypeId,
                    (int)TrackingProperty.GameState_Gold,
                    ChangeValue.From(_gold), ChangeValue.From(value));
            _gold = value;
        }
    }
}
```

**3. Static subscription classes:**
```csharp
public static class TrackedGameState
{
    public static event Action<ChangeTreeArgs>? OnChanged;
    public static void Register();
    public static void Unregister();
}
```

### Subscribing to changes

```csharp
// Register once at startup
TrackedGameState.Register();

// Subscribe to type-level changes
TrackedGameState.OnChanged += args =>
{
    var leaf = args.FindLeaf((int)TrackingProperty.GameState_Health);
    if (leaf != null)
        healthBar.value = leaf.Value.NewValue.IntValue;
};
```

### Change tree structure

Changes are stored as `ChangeNode` structs in a pooled flat list, forming a tree via child indices:

| Field | Description |
|-------|-------------|
| `Field` | `TrackingProperty` enum value |
| `CollectionIndex` | -1 or index in collection |
| `OldValue` / `NewValue` | `ChangeValue` (no boxing for int/long/float/double/bool/string) |
| `FirstChildIndex` / `NextSiblingIndex` | Links to the children, in the same list (-1 = none) |
| `ChildCount` | Number of children (0 = leaf) |

### Core runtime types

| Type | Purpose |
|------|---------|
| `ChangeTracker` | AsyncLocal change buffer. `Activate()` / `FlushAndNotify()` / `Discard()`. |
| `ChangeNode` | Struct node in pooled list (tree via indices). |
| `ChangeValue` | Discriminated union — no boxing for common types. |
| `ChangeTreeArgs` | Passed to subscribers. `HasChange(field)`, `FindLeaf(field)`. |
| `ListPool<T>` | Pool for `List<T>` (rent/return with Clear). |
| `ObjectPool<T>` | Pool for wrapper view classes. |

### OnStateMutated event

Generated API clients fire `OnStateMutated` after every state mutation — local Optimistic / CrossOptimistic / Server / ServerPatch / ServerReplace execution, incoming broadcasts (including foreign-service ones — see *Multi-service-on-entity* below), subscriber events, and reconnect refresh. Sourced from `EntityStateContainer.OnMutated` since 0.14.0, so every API client subscribed to the same entity fires in lock-step. Use it as a general-purpose "state changed" signal when you don't need per-field granularity:

```csharp
var api = await client.GetServiceAsync<GameServiceApiClient>(entityId);
api.OnStateMutated += () => UpdateUI(api.State);
```

This fires alongside `Tracked{State}.OnChanged`. Order is preserved everywhere a setter actually runs: `Tracked` first, `OnStateMutated` after. The one exception is `ServerReplace` wholesale-replace at entity level — the container is replaced with a fresh deserialized instance (no setters called), so only `OnStateMutated` fires.

An Optimistic or CrossOptimistic call raises its events after it has run together with its triggers and has been sent, and `OnStateMutated` once per call. A handler may therefore call the service again: the server receives the calls in the order they ran on the client. Such a call raises the event again, so guard against endless recursion. A handler that throws is logged and does not fail the call.

### MutationCount (0.13.1+, redesigned in 0.14.0)

Each generated API client exposes `int MutationCount` — a local counter bumped on every state-mutating operation. **Shared per entity since 0.14.0:** every API client subscribed to the same entity returns the same value, and the counter increments exactly once per mutation regardless of how many ApiClients are subscribed. Backed by `EntityStateContainer<TState>.MutationCount` on the resolver side.

Use it as a cheap polling signal — "did anything modify this entity since I last looked?":

```csharp
int lastSeen = api.MutationCount;
// ... game loop ...
if (api.MutationCount != lastSeen)
{
    lastSeen = api.MutationCount;
    InvalidateCache();
}
```

For polling without an ApiClient (e.g. UI views that only need to know "something changed"), use `MetaServiceResolver.GetStateContainer<TState>(entityId)` to access the same container directly, then poll `container.MutationCount` or subscribe to `container.OnMutated`.

Counter is local to the client process: not synchronized across clients, not persisted, not coordinated with the network sequence number.

### Multi-service-on-entity (0.14.0+) — shared state container

Multiple `[MetaService]` interfaces can target the same `ISharedState` (e.g. `IInventoryService` + `IShopService` both annotated `[MetaService(StateType = typeof(PlayerState))]`). Since 0.14.0:

- **One container per entity, regardless of how many services live on it.** `MetaServiceResolver` creates a single `EntityStateContainer<TState>` when the entity is first subscribed and hands the same container to every API client created against that entity. `apiInventory.State` and `apiShop.State` always return the same instance, even after `ServerReplace` swaps the wholesale state object.
- **Foreign-service broadcasts update local state — for ALL execution modes.** When the server broadcasts a mutation from `ISocialService.SendGift`, a client that holds only `ProfileServiceApiClient` still receives the broadcast and applies it locally. The entity-level handler chooses one of three paths automatically based on what the broadcast carries:
  - **`ServerReplace` (`StateBytes`)** — handler deserializes a fresh state object and replaces the container's reference via `IEntityStateContainer.ReplaceObject`. Wholesale swap; no setter calls happen on the old instance, so only `OnStateMutated` fires (`Tracked{State}.OnChanged` has nothing to fire).
  - **`ServerPatch` (`PatchBytes`)** — handler activates `ChangeTracker`, calls `MetaServiceConfig.PatchApplier` (which mutates the existing state through `[Tracked]` field setters), then `tracker.FlushAndNotify()`. `Tracked{State}.OnChanged` fires for every touched field, then `OnStateMutated` fires.
  - **`Optimistic` / `Server` / `CrossOptimistic` (no state-data)** — handler invokes `MetaServiceConfig.EntityReplayDispatcher`. The dispatcher spins up the foreign service's impl class on the fly, sets up `ClientMetaContext` with the replay context, activates `ChangeTracker`, runs the method against the shared state, and `FlushAndNotify`s. `Tracked` events then `OnStateMutated`, same order as a per-method ApiClient call.

  In all three cases `MutationCount` bumps and `OnStateMutated` fires on every API client subscribed to the entity, regardless of which (or how many) services they hold.

```csharp
// Two services on the same state.
[MetaService(StateType = typeof(PlayerState))]
public interface IProfileService : IMetaService { ... }

[MetaService(StateType = typeof(PlayerState))]
public interface ISocialService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)]
    void ReceiveGift(string fromPlayerId, int amount);
}

// Client side — only IProfileService is subscribed.
var profile = await client.GetServiceAsync<ProfileServiceApiClient>(playerId);
profile.OnStateMutated += () => RefreshProfileView(profile.State);

// Another player calls ISocialService.ReceiveGift on this player's profile entity
// (cross-entity from sender). Server broadcasts to the receiver. Receiver's
// MetaServiceResolver finds ISocialService in its config registry, instantiates
// SocialService impl, replays ReceiveGift against the shared container.
// State.Money increments, [Tracked] subscribers fire, OnStateMutated fires.
```

**What's required for foreign-service replay to work:**
- The foreign service's impl class is referenced from the client assembly (lives in shared code) and has a parameterless constructor.
- The foreign service is registered in the resolver via `RegisterAllServices()` so `MetaServiceConfig.EntityReplayDispatcher` is reachable. (The generator emits this for every `[MetaService]` in the assembly, so the typical `client.Resolver.RegisterAllServices()` call covers it.)
- Methods that make cross-entity calls (`GetI{Service}(otherEntityId)`) inside the foreign service body still need the matching service subscribed locally — entity-level dispatch can't recursively chase cross-entity records. For pure local-state mutations the entity dispatcher is enough.

### Service Error Handling

Generated API clients catch exceptions during shared method execution (optimistic, server replay, broadcast replay) at the framework level. When a service method throws:

1. **Logged** via `MetaLog.Error` with service and method name
2. **Error state set** — `HasError` becomes `true`, `ErrorException` holds the exception
3. **Event fired** — `OnServiceError?.Invoke(serviceName, exception)`
4. **Re-thrown** — the original exception propagates to the caller

Once in error state, all subsequent method calls throw `ServiceErrorStateException` until the error is cleared.

```csharp
var api = await client.GetServiceAsync<GameServiceApiClient>(entityId);

// Subscribe to error events
api.OnServiceError += (service, ex) =>
{
    Debug.LogError($"Service error in {service}: {ex.Message}");
    ShowErrorDialog(ex);
};

try
{
    await api.MoveAsync(dx, dy);
}
catch (Exception ex)
{
    // Exception is already logged by the framework — no silent failures
    // api.HasError is now true
}

// Option 1: Clear error manually
api.ClearError();
await api.MoveAsync(0, 0); // works again

// Option 2: Error auto-clears on reconnect (RefreshState)
```

**Key properties and methods:**

| Member | Description |
|--------|-------------|
| `HasError` | `true` if the service is in error state |
| `ErrorException` | The exception that caused the error state, or `null` |
| `OnServiceError` | `Action<string, Exception>` — fires on error with (serviceName, exception) |
| `ClearError()` | Clear error state, allowing further method calls |

**Design rationale:** Game code that catches and swallows exceptions (e.g., `catch { return MoveResult.Blocked; }`) can silently hide bugs. Framework-level error handling ensures exceptions are always logged and the service enters a visible error state, making issues immediately diagnosable.

### When a Method Throws on the Server

An exception in meta code is a defect, not a way to reject a call — return a value
(`SkipServerOnFalse`, a result type) to refuse. The framework does not roll back; it keeps every
subscriber consistent with the server and the entity working:

- The entity's resulting state, including whatever the method changed before throwing and the
  random positions it consumed, goes to every subscriber under the call's sequence number. Clients
  install it in place of their own (an Optimistic caller's prediction included). No method replays
  and no replay event fires.
- The caller receives the exception as usual, with the server's state already installed.
- The failed call writes nothing to storage: the store keeps the state from before the call until
  the next successful call persists as usual. With `PersistencePolicy.EveryCall`, that is the
  restorable state if the one after the failure turns out broken.
- Framework refusals (a missing `[RequirePermission]`, a client calling a
  `GenerateClientApi = false` method — `MetaNotClientCallableException`) run no code. They change
  nothing and send nothing.
- On the client the state arrives through `INetwork.OnStateResync`, not `OnBroadcast`. A custom
  `INetwork` compiles without it (no-op default) but then never resyncs.

**Cost:** each failed call ships the full state to every subscriber. A method that a client can
make throw at will (for example a lookup of a client-supplied id that is not there) lets one player
flood a shared entity's subscribers. Validate arguments and return a result instead of throwing.

---

## 9. Argument Transformers

Transform complex game objects into simple serializable types for RPC arguments.

### Simple Transformer

```csharp
[Transformer]
public class Vector3Transformer : IArgumentTransformer<Vector3, int[]>
{
    public int[] Box(Vector3 v) => new[] { v.X, v.Y, v.Z };
    public Vector3 Unbox(int[] a) => new Vector3(a[0], a[1], a[2]);
}
```

### State-Aware Transformer

```csharp
[Transformer]
public class PlayerTransformer : IStateArgumentTransformer<Player, int, GameState>
{
    public int Box(Player player, GameState state) => player.Id;
    public Player Unbox(int id, GameState state) =>
        state.Players.FirstOrDefault(p => p.Id == id);
}
```

### Config-Aware Transformer

Sends a stable key and rebuilds the definition from a `[ServiceConfig]` config on each side:

```csharp
[Transformer]
public class ItemDefTransformer : IConfigArgumentTransformer<ItemDefinition, string, ItemCatalog>
{
    public string Box(ItemDefinition item, ItemCatalog catalog) => item.Id;
    public ItemDefinition Unbox(string id, ItemCatalog catalog) => catalog.Items[id];
}
```

`IStateConfigArgumentTransformer<TComplex, TSimple, TState, TConfig>` receives both the state and
the config (e.g. an owned instance from state joined with its definition from config).

- Every service whose meta method takes the transformed type must declare the config with
  `[ServiceConfig(typeof(ItemCatalog), "...")]`; otherwise the build fails with an error naming the
  method and the config.
- The client uses the entity's resolved configs (its config provider must be registered), the
  server uses the call's resolved configs.
- Server-originated calls (`GetServerApi`, cross-entity hops) box with the config of the meta call
  they run in. A cross-entity hop works when the calling service declares the config too;
  `GetServerApi` from code outside a meta call throws, naming the transformer and the config.
- Paths that cannot have what a transformer needs fail to **compile where they are called**
  (`[Obsolete(error)]` on the generated method): the client query proxy (`…QueryApi`) for a
  parameter needing state or config — mark it `[SkipTransform]`, or read it over a subscription with
  `Mode = ExecutionMode.LocalQuery` — and a
  cross-entity call or a `GetServerApi` call for a parameter with a state-aware transformer, which
  would box against another entity's state (or none).
- A state-aware transformer must belong to the service's own state; a transformer for another
  state, an unusable class named in `[Transform]`, or one for another parameter type is a build error.
- Each side resolves its own config, so keep the wire value stable across config versions (an id,
  not a list index).

### Discovery

No registration call. The generator finds `[Transformer]` classes in the compilation and applies
one to every meta-method parameter whose type it boxes — client, server dispatcher, query proxy,
broadcast replay and server-originated calls all derive the decision from the same compilation, so
both ends of every wire agree by construction.

For a transformer to be discovered it must be visible to the assembly declaring the `[MetaService]`
interface, be a non-generic class with a public parameterless constructor, and not carry
`[Transformer(NoAutoRegister = true)]` or the obsolete `[Transformer(UseResolver = true)]` (such a
transformer is never applied). If two discoverable
transformers claim the same complex type, the first by ordinal type name wins — name the one you
mean with `[Transform]` instead of relying on that.

### Usage in Methods

A parameter whose type has a discovered transformer is boxed and unboxed automatically. Override
per parameter:

```csharp
[MetaMethod]
void Move([Transform(typeof(Vector3Transformer))] Vector3 position);

[MetaMethod]
void RawMove([SkipTransform] Vector3 position); // No transformation
```

### What crosses the wire

A transformed argument travels as its boxed type and occupies exactly one wire member, same as any
other argument — the framing is unchanged, so transformers cost nothing in the MemoryPack fast path.

Each argument is boxed **once**, before anything runs, against the state as it is at that moment —
the state the server unboxes it against. The client then runs the method on `Unbox` of that same
value and sends the boxed value, so both sides execute against the same object even if the body
removes what the argument refers to; a transformer that is not a perfect identity would otherwise
desync on its first call. Consequence: your method body sees the *unboxed* object, not the instance
the caller passed. For a state-aware transformer that means the object resolved out of local state.

Replays unbox under the configs the call executed under (`ExecutedConfigVersions`). A broadcast
that ships the result (ServerPatch / ServerReplace) unboxes only for the `On…_Replayed` event; if
that fails — an old client that does not know an id the new config introduced — the event is
skipped, the state is still applied.

`LocalQuery` and sibling-bypass calls never serialize, so transformers do not run on them.

---

## 11. Transport Configuration

Transport is split into **server** and **client** packages. Server packages host the endpoints/hub only; client-only packages have no server dependencies (no Orleans, no ASP.NET FrameworkReference) and work with Godot, console apps, and other .NET clients.

| Package | Type | Dependencies |
|---------|------|-------------|
| `SharedMeta.Transport.SignalR` | Server only (`MetaHub`) | Orleans, Server.Core, ASP.NET |
| `SharedMeta.Transport.SignalR.Client` | Client only (`SignalRConnection`) | Core, SignalR.Client (JSON protocol by default) |
| `SharedMeta.Transport.SignalR.MessagePack` | Protocol extension | Serialization.MessagePack, SignalR.Protocols.MessagePack |
| `SharedMeta.Transport.HttpPolling` | Server + client | Orleans, Server.Core, ASP.NET |
| `SharedMeta.Transport.HttpPolling.Client` | Client only | Core only (uses System.Net.Http.HttpClient) |

**Unity (BestHTTP) — included in UPM package:**

| Transport | Location | Protocol |
|-----------|----------|----------|
| `BestHttpSignalRConnection` | `Runtime/Transport/BestHttpSignalR/` | SignalR via BestHTTP (WebSocket, all platforms incl. WebGL) |
| `BestHttpPollingConnection` | `Runtime/Transport/BestHttp/` | HTTP long-polling via BestHTTP |

BestHTTP transports require the [Best HTTP](https://assetstore.unity.com/packages/tools/network/best-http-2-155981) Unity asset. They are compiled conditionally via assembly definition `defineConstraints` — no compilation errors if BestHTTP is not installed.

### SignalR (WebSocket)

**Server:**
```csharp
builder.Services.AddSignalR().AddMetaMessagePackProtocol();
app.MapHub<MetaHub>("/meta");
```

**Client (JSON protocol — default, no extra packages):** reference `CoreGame.SharedMeta.Transport.SignalR.Client` (.NET / Godot / console; Unity gets `SignalRConnection` from the UPM package).
```csharp
var connection = new SignalRConnection(
    serverUrl: "https://localhost:5001/meta",
    accessToken: jwtToken  // optional
);
```

**Client (MessagePack protocol — add `SharedMeta.Transport.SignalR.MessagePack`):**
```csharp
GeneratedMetaMessagePackConfiguration.Configure();  // auto-generated at startup
var connection = new SignalRConnection(
    serverUrl: "https://localhost:5001/meta",
    accessToken: jwtToken,
    configureBuilder: builder => builder.AddMetaMessagePackProtocol()
);
```

**Keep-alive.** Either side ends a connection it has heard nothing from for 30 seconds, and both ping every 15 seconds by default. Do not raise `KeepAliveInterval` above the timeout of the other side: idle players are then disconnected again and again. To sit at a breakpoint without losing the connection, raise the timeout of the *other* side: `ClientTimeoutInterval` in the server's `AddSignalR` options for a stopped client. For a stopped server, `SignalRConnection` already waits 30 minutes in Debug builds and in the Unity editor.

The server supports both JSON and MessagePack protocols simultaneously (SignalR auto-negotiation). JSON clients work with MessagePack servers without configuration.

Features:
- Real-time bidirectional (WebSocket)
- Auto-reconnect with exponential backoff: [0s, 2s, 5s, 10s, 30s]
- JSON protocol by default (zero extra dependencies), optional MessagePack (compact binary, raw byte[])

### HTTP Long-Polling

**Server:**
```csharp
app.MapMetaHttpPolling("/meta-http");
```

**Client (.NET — `SharedMeta.Transport.HttpPolling.Client`):**
```csharp
var connection = new HttpPollingConnection(new HttpPollingConnectionOptions
{
    ServerUrl = "https://localhost:5001/meta-http",
    PollTimeout = TimeSpan.FromSeconds(35),    // > server hold time (30s)
    RequestTimeout = TimeSpan.FromSeconds(30),
    MaxRetryDelay = TimeSpan.FromSeconds(30),
    InitialRetryDelay = TimeSpan.FromSeconds(1),
    AccessToken = jwtToken  // optional
});
```

A second argument, an `HttpClient` of your own (proxy, certificates, a test server), sends every request, the polls too. It is not disposed with the connection; keep its `Timeout` above `PollTimeout`.

**Client (Unity — `UnityHttpConnection`):**
```csharp
var connection = new UnityHttpConnection(new UnityHttpConnectionOptions
{
    ServerUrl = "https://localhost:5001/meta-http",
    AccessToken = jwtToken
});
```

Endpoints:
| Method | Path | Description |
|--------|------|-------------|
| POST | `/session-connect` | Connect/resume session |
| POST | `/register-client-signature` | Send the client's method signature when the server does not know its hash |
| POST | `/subscribe` | Subscribe to entity |
| POST | `/unsubscribe` | Unsubscribe |
| POST | `/rpc` | Execute RPC call |
| POST | `/query` | Query call |
| POST | `/signal` | Signal call |
| POST | `/ack` | Acknowledge received packets |
| POST | `/poll?session={id}` | Long-poll for broadcasts (30s hold); `session` is optional, polls that name a replaced session get no messages |
| POST | `/config-url` | Download address of a config version |
| POST | `/config-version-resolve` | Config version for a client without an entity |
| POST | `/desync-report` | Desync report |
| POST | `/debug-options` | Debug options of the connection |
| POST | `/graceful-disconnect` | Clean disconnect |
| POST | `/disconnect` | Transport disconnect |

Connection identified by `X-Connection-Id` header. Server-side inactivity timeout: 2 minutes.

### BestHTTP SignalR (Unity — all platforms incl. WebGL)

Requires the BestHTTP Unity asset. Uses `BestHTTP.SignalRCore.HubConnection` internally; wraps IFuture-based API with `TaskCompletionSource` for async/await compatibility.

**JSON protocol (default):**
```csharp
var connection = new BestHttpSignalRConnection(
    serverUrl: "https://localhost:5001/meta",
    accessToken: jwtToken  // optional
);
```

**MessagePack protocol:**

Requires scripting define `BESTHTTP_SIGNALR_CORE_ENABLE_MESSAGEPACK_CSHARP` and MessagePack NuGet. Set `MessagePackSerializer.DefaultOptions` before connecting:
```csharp
MessagePackSerializer.DefaultOptions = MetaMessagePackOptions.Instance;

var connection = new BestHttpSignalRConnection(new BestHttpSignalRConnectionOptions
{
    ServerUrl = "https://localhost:5001/meta",
    AccessToken = jwtToken,
    Protocol = new MessagePackCSharpProtocol()
});
```

**LitJson type registrations:** The static constructor of `BestHttpSignalRConnection` registers custom importers/exporters for `Guid` (string) and `byte[]` (base64) in LitJson, ensuring compatibility with server-side `System.Text.Json`.

### BestHTTP HTTP Polling (Unity)

```csharp
var connection = new BestHttpPollingConnection(new BestHttpPollingConnectionOptions
{
    ServerUrl = "https://localhost:5001/meta-http",
    AccessToken = jwtToken  // optional
});
```

### InProcess (Testing)

```csharp
var server = new InProcessServer(handlerFactory);   // IMetaConnectionHandlerFactory from DI
var connection = server.CreateConnection();

// Failure simulation
server.FailureSettings.BroadcastLossProbability = 0.1;  // 10% packet loss
server.FailureSettings.DisconnectProbability = 0.05;    // 5% chance to lose the connection, per request and per broadcast
```

### Custom transports

Derive from `MetaHubConnection` and offer the server's methods as an `IMetaHub`; the base class makes the calls, reads the answers and holds the events, so a new wire field needs no change in the transport. For another HTTP client over the polling endpoints derive from `LongPollingConnection` and implement `SendAsync`: the poll loop, reconnect events and session changes are in the base.

---

## 10. Serialization

### IMetaSerializer Interface

```csharp
public interface IMetaSerializer
{
    // Single-value: returns ROM<byte> (0.23.0+). Stock codec wraps a fresh byte[];
    // GrainScopedSerializer writes into per-grain scratch and returns a slice (ephemeral —
    // valid until the next Handle*Async entry resets the pool). Use .ToArray() at the
    // boundary where ownership matters (persistence, cross-grain hop without a pooled payload).
    ReadOnlyMemory<byte> Pack<T>(T value);
    void Pack<T>(T value, IBufferWriter<byte> writer);                    // zero-alloc writer overload
    T Unpack<T>(byte[] bytes);
    T Unpack<T>(ReadOnlyMemory<byte> bytes);

    ReadOnlyMemory<byte> Pack(Type type, object value);
    object Unpack(Type type, byte[] bytes);
    T Clone<T>(T value);

    IPayloadWriter CreateWriter();
    IPayloadReader CreateReader(byte[] bytes);
    IPayloadReader CreateReader(ReadOnlyMemory<byte> bytes);
    byte[] SerializeRpcCall(RpcCall call);
    RpcCall DeserializeRpcCall(byte[] bytes);
}
```

> **Wire-DTO shape (0.23.0+).** Hot-path packets carry payloads as `ReadOnlyMemory<byte>` instead of `byte[]?` — `MetaOperation`, `RpcCall`, `SessionOp`, `EntityBroadcast.OpBytes`, etc. MemoryPack wire-bytes are identical to the prior shape (`bin` length-prefix + bytes); MessagePack uses a custom formatter for ROM round-trip. JSON-based clients on Newtonsoft.Json (Unity HTTP polling) need `RomByteJsonConverter` registered in `JsonSettings.Converters` — System.Text.Json's built-in converter already uses base64 strings matching the wire. Persistence fields (`EntityGrainState.*Bytes`) stay `byte[]`.

### MemoryPack (default)

```csharp
var serializer = new MemoryPackMetaSerializer();
```

- Requires `[MemoryPackable]` on all transported types
- Source-generated (fastest on .NET)

### MessagePack (alternative)

```csharp
var serializer = new MessagePackMetaSerializer();
```

- Requires `[MessagePackObject]` + `[Key(n)]` on all transported types
- Drop-in replacement for MemoryPack
- Works with arbitrary types without registration

### Serialization Pattern

State and DTO classes need a transport serializer attribute with explicit field ordering for version tolerance:

**MemoryPack (use `VersionTolerant` for persisted state classes):**
```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class MyState : ISharedState
{
    [MemoryPackOrder(0)] public string Name { get; set; }
    [MemoryPackOrder(1)] public int Value { get; set; }
}
```

**MessagePack:**
```csharp
[MessagePackObject]
public partial class MyState : ISharedState
{
    [Key(0)] public string Name { get; set; }
    [Key(1)] public int Value { get; set; }
}
```

**Both (cross-serializer compatibility):**
```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class MyState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public string Name { get; set; }
    [Key(1), MemoryPackOrder(1)] public int Value { get; set; }
}
```

**For server persistence through Orleans storage providers, also add `[GenerateSerializer]` + `[Id(n)]`:**
```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
public partial class MyState : ISharedState
{
    [Key(0), MemoryPackOrder(0), Id(0)] public string Name { get; set; }
    [Key(1), MemoryPackOrder(1), Id(1)] public int Value { get; set; }
}
```

Real Orleans storage providers (Azure Tables, Redis, ADO.NET, and the bundled `FileGrainStorage` in its default Orleans mode) drive persistence through the **Orleans serializer**, which requires `[GenerateSerializer]` + `[Id(n)]` on every type in the persisted graph — including your `ISharedState` and nested DTOs. The transport serializer (`IMetaSerializer` — MemoryPack/MessagePack) still owns wire payloads and replay, so the MemoryPack/MessagePack attributes are not redundant. Unity-side compilation works thanks to `Orleans.Stubs` (no-op attributes shipped with the UPM package).

If you opt `FileGrainStorage` into MemoryPack/MessagePack mode (`UseOrleansSerializer = false`), the Orleans attributes are not strictly required — but adding them costs nothing and lets you switch storage providers later without touching state classes.

### Unity: `HAS_MEMORYPACK` / `HAS_MESSAGEPACK` are usually manual

So the same state source compiles in a Unity project that has no serializer installed at all, the UPM package ships **stub attributes**: `[MemoryPackable]`, `[MemoryPackOrder]`, `GenerateType` under `#if !HAS_MEMORYPACK` (`Runtime/Shimz.cs`), and `[MessagePackObject]` / `[Key]` under `#if !HAS_MESSAGEPACK` (`Runtime/Orleans.Stubs/Attributes.cs`). The stubs step aside when the define is present.

The asmdef `versionDefines` meant to set those defines key on the **UPM package ids** `com.cysharp.memorypack` and `com.github.messagepack-csharp`. Neither serializer is published as a UPM package, so in practice both arrive through **NuGetForUnity** — a DLL under `Assets/Packages/`, which registers no package id. The `versionDefine` never fires and the stubs stay live alongside the real attributes.

**Set the define by hand:** Project Settings → Player → Other Settings → Scripting Define Symbols → `HAS_MEMORYPACK`. Reference setup: `examples/Unity/Expedition/Client/ProjectSettings/ProjectSettings.asset` (`Standalone: HAS_MEMORYPACK;HAS_SIGNALR;HAS_NEWTONSOFT_JSON;HAS_MEL`).

Two failures follow from omitting it, one loud and one silent.

**Loud** — one `CS0433` per attribute usage in the project, so a mid-sized state layer emits over a thousand at once:

```
error CS0433: The type 'MemoryPackableAttribute' exists in both
  'MemoryPack.Core, Version=1.22.0.0' and 'SharedMeta.Runtime'
```

Two warnings above the wall name the cause more usefully than the wall does:

```
warning CS8785: Generator 'MemoryPackGenerator' failed to generate source ...
  'Type MemoryPack.MemoryPackableAttribute is not found in compilation.'
warning CS8785: Generator 'SharedMetaGenerator' failed to generate source ...
  IndexOutOfRangeException
```

The MemoryPack generator has not lost its own attribute — it found two and cannot choose. The `SharedMetaGenerator` exception is collateral from the same ambiguity, not a second bug.

**Silent** — `SharedMeta.Serialization.MemoryPack.asmdef` carries `"defineConstraints": ["HAS_MEMORYPACK"]`, so without the define that assembly is skipped rather than failed. `MemoryPackMetaSerializer` does not exist, and the only evidence is a `CS0246` on a type you know you installed.

`HAS_SIGNALR` has no `versionDefine` at all and is always manual. `HAS_BESTHTTP` (`com.tivadar.besthttp`) and `HAS_NEWTONSOFT_JSON` (`com.unity.nuget.newtonsoft-json`) do resolve automatically, since those genuinely are UPM packages.

### Unity: logging and `HAS_MEL`

Framework and meta-method logging go through `Microsoft.Extensions.Logging.ILogger`: `MetaLog.SetLogger(ILogger)` on the client, `Context.Log` inside meta methods (on the server, the grain's `ILogger` prefixed with the entity id). The NuGet `SharedMeta.Core` references `Microsoft.Extensions.Logging.Abstractions`. The UPM package does not; under `#if !HAS_MEL` it ships `Runtime/LoggingShim.cs` — `ILogger`, `LogLevel`, `EventId`, `NullLogger` and the `Log*` extensions, every member with the real signature and nothing beyond it, so code written against the shim compiles unchanged against the real package.

`HAS_MEL` follows the same rules as `HAS_MEMORYPACK`: the `versionDefine` keys on `org.nuget.microsoft.extensions.logging.abstractions` (UnityNuGet registry); through NuGetForUnity it is manual. The SignalR client depends on the real package, so **`HAS_SIGNALR` without `HAS_MEL` is a `CS0433` on `ILogger`**.

`UnityEngine.ILogger` also exists — a Unity logger implementation aliases the name: `using ILogger = Microsoft.Extensions.Logging.ILogger;`. `MetaLog.*` messages are already rendered strings and reach the logger as plain state with an identity formatter, never as a message template, so braces in them (desync dumps) print as-is. `Context.LogInfo(template, args)` and the `Log*` extensions do use message templates.

### Version Tolerance Rules

- **MemoryPack**: Use `[MemoryPackable(GenerateType.VersionTolerant)]` on all persisted types (state classes, grain state wrappers). This stores field orders explicitly in the binary format, allowing safe addition/removal of fields. Without `VersionTolerant`, MemoryPack serializes as a fixed-length array — adding fields breaks deserialization of old data.
- `[MemoryPackOrder(n)]` — required with `VersionTolerant`. Defines the field identity in the binary format.
- `[Key(n)]` — MessagePack field ordering. MessagePack with integer keys is inherently version-tolerant: unknown keys are skipped (forward compatible), missing keys get defaults (backward compatible).
- For non-persisted DTOs (transport-only), plain `[MemoryPackable]` without `VersionTolerant` is acceptable since both client and server are always updated together.

### Adding New Fields (Version Tolerance)

When adding a new field to a persisted class:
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
- Always append new fields with the next number
- Use nullable types or default values for new fields (old data won't have them)

---

## 12. Session Management

### Architecture

One `SessionManagerGrain` per player. Manages:
- Active session (`SessionId`, `SequenceNumber`)
- Broadcast ordering (per-entity sequence tracking)
- Missed packet buffer for reconnection (`PendingPackets`, max 1000 packets)
- RPC response batching with broadcasts
- Persisted RPC-ordering baseline (`LastDispatchedRequestId`) — survives silo restart

Subscriptions are **client-owned** since 0.24.0 — the server no longer persists a parallel subscription list. The client claims its set on every `Resume`, the entity grain verifies each claim. The grain's own `Subscribers` dict is a soft cache rebuilt from claims, not the authoritative store.

### Session Lifecycle

Two explicit connect modes from 0.24.0 — `SessionConnectMode.Resume` (rehydrate the existing session) vs `SessionConnectMode.StartNew` (allocate a fresh session, supersede any existing). No silent fallback between them.

```
1. New connection (or explicit StartNew)
   Client → SessionConnect(playerId, Mode=StartNew)
   Server → Fresh SessionId, empty subscription set, supersedes any prior session

2. Resume (same SessionId)
   Client → SessionConnect(playerId, Mode=Resume, sessionId, lastAcknowledgedSequence,
                           lastCompletedRequestId, ClaimedSubscriptions=[...])
   Server → Returns missed packets (sequence > lastAcknowledged)
          → Per-claim verdict for every entity the client says it was subscribed to (see below)
          → Mismatch on SessionId ⇒ SessionUnknown failure (no silent re-start)

3. Session supersede (a fresh StartNew from the same player)
   New Client → SessionConnect(playerId, Mode=StartNew)
   Server → Notifies old observer: "Session superseded"
          → Unsubscribes old session from all entities
   Old Client → OnSessionSuperseded fires

4. The server lost a part of a live session (a silo went down, …)
   Server → Ends the session and asks the client to connect again
   Client → Resume → SessionUnknown → IMetaSessionRecoveryHandler (default: start over)
```

### Client-Owned Subscriptions and Reclaim Verdicts (0.24.0+)

The client tracks its own subscription set (entity id + state type + last known entity sequence). On every `Resume`, that set ships in `SessionConnectRequest.ClaimedSubscriptions`. The server forwards each claim to the entity grain (`EntityGrain.ReclaimSubscriptionAsync`) and returns a per-claim verdict in `SessionConnectResponse.Subscriptions`:

| Verdict | When | What the response carries |
|---|---|---|
| `Continued` | Sequence matches; signature hash unchanged. The grain may need to repair its `Subscribers` entry (after silo restart) — done in place, no state ship. | No state bytes; client keeps its local view. |
| `Refreshed` | Sequence gap, or signature hash changed (schema migration). | Full snapshot — state bytes, optimistic + named-random scrolls, config version. Client deserializes and fires `StateRefresher` hooks. |
| `Failed` | Access denied, schema incompatible, unknown state type, or grain exception. | Failure reason. Any single `Failed` aborts the whole Resume with `SessionConnectFailureReason.SubscriptionReclaimFailed` — the client routes through `IMetaSessionRecoveryHandler`. |

**Truth source for Continued is `EntitySequenceNumber` alone.** If the server's `state.Subscribers` lost the player's entry (e.g. silo crash without graceful deactivate) but the sequence number still matches, the cheap path repairs the entry in place — it does **not** force-push a Refreshed snapshot. Without this guarantee, a client that applied offline RPCs during a server outage would have its locally-applied state overwritten by the pre-outage snapshot on reconnect.

**Client apply order on Resume:** verdicts first (each `Refreshed` snapshot installed), then the missed packets, then the resent RPCs. A broadcast whose entity sequence is at or below the last snapshot installed for its grain (subscribe, `Refreshed`, re-subscribe) is already inside that snapshot and is dropped; later ones land on top of it.

**Client-side cross-entity tracking.** The client advances the known sequence number of every entity the call changed, not just of the outer one. Without this, a cross-entity call from entity A into entity B leaves B's client-side seq stale; the next Reclaim of B would report a gap and the server would force-push a Refreshed snapshot.

### `IMetaSessionRecoveryHandler` — When a Session Is Lost

A dropped connection is not a lost session: the client resumes it, and nothing is missed. The session is lost when the server refuses the `Resume`. The game decides what happens then:

```csharp
public interface IMetaSessionRecoveryHandler
{
    // SessionLostInfo: FailureReason, KnownEntityIds, OldSessionId, Reason (text for logs)
    Task<SessionRecoveryAction> OnSessionLostAsync(SessionLostInfo info);
}

public enum SessionRecoveryAction { Reconnect, Restart, Disconnect }

var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    SessionRecoveryHandler = new MyRecoveryUi(),  // omit it for the default action below
});
```

| `info.FailureReason` | What happened | Default action |
|---|---|---|
| `SessionUnknown` | The session is gone. Its silo went down, or it moved to another silo; an entity's answer was lost with its silo; an entity forgot the player, who missed changes; calls stopped arriving in order (`MaxStallDuration`, `StashCapacity`). | `Restart` |
| `SubscriptionReclaimFailed` | The session is there, but an entity could not take the player back (a `Failed` verdict above). | `Reconnect` |

| Action | What the client does |
|---|---|
| `Restart` | Starts over. The transport is disconnected and connected again, every subscription and API client is dropped (`ConnectionInvalidated` for each entity), a new session starts and first sends the kept calls. Then `OnConnectionStatusChanged(Connected, "Session restarted")` tells the game to open its entities again. |
| `Reconnect` | Opens a new session, subscribes the open entities again and replaces their states. API clients stay. The kept calls are predicted on the new states and sent. |
| `Disconnect` | Closes the transport and fails the waiting calls; the ones saved in `Offline.Storage` stay there. The game decides what is next, e.g. shows a logout prompt. API clients stay: a later `ConnectAsync` opens a new session and subscribes the open entities again. |

**Why `Restart`** (the default was `Reconnect` before 0.56.0). A new state does not say what was missed on the way to it. `Tracked{State}.OnChanged` and `On{Method}_Replayed` do not fire for a replaced state, and code that awaits a lost answer never gets it. Return `Reconnect` from your handler only if the UI is drawn from the state alone and redrawn in full on `OnStateRefreshed`.

**What the game does on `Restart`.** Open the game in one method and call it after the first connect and after every restart:

```csharp
client.ConnectionInvalidated += (entityId, stateType) => ForgetApiClients(entityId);
client.OnConnectionStatusChanged += (status, detail) =>
{
    if (status == ConnectionStatus.Connected && detail == "Session restarted")
        _openGame = true;
};

void Update()
{
    client.Dispatcher.ProcessPendingBroadcasts();
    if (!_openGame) return;
    _openGame = false;
    _ = OpenGameAsync();   // the same code as after the first ConnectAsync
}
```

- Both events can come from a transport thread, so only set a flag in them. `ExpeditionGameManager` of the Unity example shows the whole pattern.
- Code that polls states between the two events must use `TryGetState`: `GetState` throws for an entity that is not open. A `MetaRef<T>` opens its entity again on the next use.
- A call that is not kept fails with `SessionLostException` (an `InvalidOperationException`), also one made while the handler runs. Which calls are kept is described in the next section.
- Opening an entity at the moment the session is lost throws, with `OperationCanceledException` if a restart dropped it. Open it again after `Connected`.
- With `MetaClientOptions.Offline` a kept call waits for an entity that cannot be loaded yet. With `ResendIdempotent` alone it fails, and its caller is told.
- Do not help a running recovery: `ConnectAsync` and `ResumeSessionAsync` wait for it and keep the session it opened, `RestartSessionAsync` ends it first. All three throw `TimeoutException` if it is still running after 30 s.
- `ConnectAsync` throws an `IOException` when the server ends the first session while it is being opened. Connect again.
- Without a network the client waits in `WaitingForNetwork` (with `MetaClientOptions.Offline`) and reports `"Session restarted"` once it is back. Until then entities open from their checkpoints, if `Offline.Storage` is set.

**A state can also be replaced without a restart**: by a `Refreshed` verdict on `Resume`, by a call that failed on the server, by a reload after a lost subscription and by `Reconnect`. Neither tracked fields nor method callbacks fire for it. Handle `OnStateRefreshed` of the API client and redraw everything that shows this entity. When several entities are replaced together, the events come after all of them are in place, so a handler may read the others.

A new session numbers RPCs from 1 again, as the server's ordering buffer expects; a `Resume` continues the old numbering.

A single `TriggerRecovery` entry point handles both transport-reconnect (SignalR `Reconnected`) and server-pushed `RequireSessionReconnect` notifications. `Interlocked` debounce prevents concurrent `ConnectSessionAsync` calls racing inside SignalR's connection lock.

### Idempotent Calls and Pending Calls Across a Lost Session

Calls that are waiting for an answer when the session is lost fail with `SessionLostException`: the server cannot tell which of them an entity already applied.

Mark calls that must survive this as idempotent:

```csharp
[MetaService(StateType = typeof(RoomState), Idempotent = true)]   // every Optimistic and CrossOptimistic method
public interface IRoomService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)] void ApplyPlayerActions(PlayerActions actions);
    [MetaMethod(Mode = ExecutionMode.Optimistic, Idempotent = false)] void Cosmetic(int id); // opt out
}

var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PendingOnSessionLost = PendingOnSessionLost.ResendIdempotent,
});
```

- Each idempotent call carries a key (client process id + counter) that survives resends and sessions. The entity keeps, per player, the highest key it applied — **in the same storage write as the call's effect** — and answers a repeat as already applied without running it. Under `PersistencePolicy.EveryCall` this is exactly-once; under lazier policies the mark and the effect are lost together, so a resend re-applies correctly.
- With `ResendIdempotent` the kept calls go out in the new session before any new call, after `Reconnect` and after `Restart`. On `Reconnect` they are also predicted again on the new states, except those the states already contain. Other calls fail, unless they were never sent and `Offline.HoldUnsentCallsAcrossSessionLoss` is on. On `Disconnect`, or against a server without support, everything fails.
- Allowed on `Optimistic` and, since 0.56.0, on `CrossOptimistic` methods (`SHMETA_IDEMPOTENT_MODE` for other modes): a repeat returns no result, which only a caller that already holds its local one does not need.
- **`CrossOptimistic`: exactly once on every entity.** Each called entity keeps its answers to the player's latest such call together with its state, so a repeat continues where the first run stopped. These calls are always written, whatever the persistence policy. Only a `Notification` sent from such a call can arrive twice after a crash.
- **The server repeats an idempotent call that got no answer** (lost silo, failed write) instead of failing it. The player's later calls wait behind it, and the client sees the usual stall notices:

| Option | Default | What it limits |
|---|---|---|
| `SessionManagerOptions.UnansweredCallTimeout` | 1 min | The session calls the entity again. Afterwards the call fails. Keep it below `MaxStallDuration`. |
| `EntityGrainOptions.UnansweredCrossCallTimeout` | 12 s | An entity calls another one again inside a call. It handles nothing else meanwhile. Afterwards the call fails, and the entities it already changed stay changed. Keep it well below the Orleans response timeout (30 s); `TimeSpan.Zero` turns the repeats off. |

- Marks are kept `EntityGrainOptions.IdempotencyMarkRetention` (2 h), for at most `IdempotencyMaxCallers` (256) players per entity and the 8 most recent client instances (app launches, devices) of each; a client that held its queue longer can see a call applied twice.
- A `Refreshed` snapshot on a live session (Resume after a sequence gap, or a reload after a lost subscription) also erases local predictions: calls the session had not dispatched are re-predicted on it, idempotent or not. Re-predicted calls skip their desync checks.

### Offline Optimistic Queue & Historical Replay (`MetaClientOptions.Offline`, `OfflineReplayWindow`)

Games that want players to keep making `Optimistic` and `CrossOptimistic` moves while offline and naturally stop on `Server` barriers (e.g. end-of-level reward claim) allow it on the server:

```csharp
services.Configure<EntityGrainOptions>(o => o.OfflineReplayWindow = TimeSpan.FromHours(24)); // on every silo
```

and opt in on the client with `MetaClientOptions.Offline`:

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    Offline = new OfflineQueueOptions
    {
        CountOptimisticInBlockingHealth = false, // Optimistic calls don't trigger Unresponsive dialogs
        HoldUnsentCallsAcrossSessionLoss = true, // Holds unsent Server barriers + activates ResendIdempotent
        WaitForNetworkOnExhaustedReconnect = true, // Sleep in WaitingForNetwork and probe periodically
        NetworkWaitProbeIntervalMs = 15_000,
        MaxQueuedCalls = 2000,
        SyncListener = myOfflineUiListener,
    }
});
```

- **Create `MetaClient` on the main thread.** Replaced states are installed, and their events raised, in the `SynchronizationContext` it was created in. Without one (a console program, `ImmediateMode`) a state can be replaced from the transport's thread while a call runs, and the call's prediction is lost until the next snapshot.
- While disconnected, auto-retries pause on the dead transport and unsent calls are queued locally without throwing into a closed socket. Calling `client.TryReconnectNowAsync()` (e.g. on app focus or reachability change) triggers an immediate reconnect probe.
- Unsent `Server` barriers can be cancelled via `IClientDispatcher.SendAsync(..., ct)` or `using (client.WithCallCancellation(ct))` provided neither that call nor any later call in the session's `RequestId` stream has started transmission. Cancellation and `RejectWhenQueueFull` are intentionally ignored for `Optimistic` and `CrossOptimistic` calls (whose bodies already executed locally) so local state never silently diverges from the server; `MaxQueuedCalls` still notifies `OnQueueLimitReached`.
- **The server decides whether the game can be played offline.** The client gets `OfflineReplayWindow` with every session. While it is zero (the default, and any server before 0.56), nothing is saved on the device, unsent calls end with the session (unless the game itself sets `PendingOnSessionLost.ResendIdempotent`), and `HoldUnsentCallsAcrossSessionLoss` and `Storage` have no effect; waiting for the network keeps working.
- **Turning it off is final for unsent progress.** A client that starts a new session and learns that offline play is off deletes its journal and checkpoints, also those of a previous app build, calls `IOfflineSyncListener.OnOfflineProgressRefused(callCount)` if calls were lost, and goes on from the server's state. The same happens when the setting is forgotten in a deployment or the server is rolled back below 0.56. Set it on every silo; a host that only serves connections does not need it.
- **Late calls keep their time.** With the window set, an `Optimistic` or `CrossOptimistic` call with `Idempotent = true` runs at the time the player made it, on entities of every scope: building started at `10:05`, collected at `10:20`, connected again at `10:30`. It does not matter whether the player was offline for hours or in a tunnel for 40 seconds.
  - All other calls, and all calls while the window is zero, are bounded by `MaxClientTimeSkew` (30 s): an older one runs at the server's current time, and a method that reads `Context.ServerTimeTicks` then gives another result than the client showed.
  - The server checks the time twice: against the window in `MetaConnectionHandler` (not later than now + `MaxClientTimeSkew`; a call older than the window runs at the window start, so the calls after it keep their own time), and in `EntityGrain` against the player's previous call to the entity (`LastClientTimeTicks`, with a 2 s tolerance for clock sync). An earlier call moves up to that time, with a warning.
  - The time comes from the client. A modified client can claim to have played while it did not, back to its previous call or the window start; an honest offline player looks the same. Make a method `Server` where that matters.
  - On `Shared` and `Global` entities the previous call is known only for players whose idempotent calls the entity remembers, and marks are kept at least for the window plus an hour (`IdempotencyMarkRetention` if that is longer).
  - **Two devices:** if Device B plays online at `10:25` while Device A is offline, Device B advances the player's `LastClientTimeTicks` watermark to `10:25`. When Device A reconnects and replays calls stamped `10:05–10:20`, the server clamps them forward to `10:25` (the minimal shift). Device A gets the watermark with the snapshot and re-predicts the calls at the same time, so its view matches; a timer it showed as finished offline can be running again.
  - **Server calls in the queue** run at the current time, and so do the calls queued behind them on that entity.
  - **Negative time deltas after soft conflicts:** `LastClientTimeTicks` tracks only client-originated calls of that player — server-originated notifications or cross-entity calls (e.g. a server gift delivered at `10:15`) do not advance it. When the player later replays an offline call stamped `10:05`, `Context.ServerTimeTicks` inside the method body can be **smaller** than a timestamp written by that `10:15` server event, or, on a shared entity, by another player. Guard elapsed-time calculations in idempotent methods against negative deltas (e.g. `Math.Max(0, Context.ServerTimeTicks - state.LastEventTicks)`).

#### Persistent Offline WAL & Cold Offline Start (`FileOfflineStorage`, `StartOfflineFirstAsync`)

To let players kill/restart the app while offline and keep playing from local checkpoints + an append-only WAL (e.g. Tycoon / base-builder offline play), attach an `IOfflineStorage` to `OfflineQueueOptions.Storage`:

```csharp
var storage = new FileOfflineStorage(OfflineStoragePath.GetDefaultDirectory());

var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PlayerId = tokens.PlayerId, // falls back to storage.TryGetLastPlayerId() when offline
    ClientAppVersion = "1.2.0",
    Offline = new OfflineQueueOptions
    {
        Storage = storage,
        VersionMismatchPolicy = WalVersionMismatchPolicy.DrainWithOldSignature,
        SyncListener = myOfflineUiListener,
    }
});

// Recommended: instant cold offline boot from local checkpoints while reconnecting in the background
var boot = await client.StartOfflineFirstAsync();
if (boot == OfflineConnectResult.NoOfflineCache || boot == OfflineConnectResult.RequiresOnlineDrainForUpgrade)
{
    // First launch (no cache yet) or binary upgraded with unsynced WAL -> connect online once
    await client.ConnectAsync();
}

// Or bounded online-first boot with automatic offline fallback (default 8 s timeout):
// var boot = await client.ConnectOrStartOfflineAsync(TimeSpan.FromSeconds(8));
```

- **Going offline is silent:** `ConnectOrStartOfflineAsync` does not ask the player. To offer a choice, show it when the result is `Offline`; the client keeps reconnecting in the background, so "wait" means waiting for `ConnectionStatus.Connected`. After `NoOfflineCache` or `RequiresOnlineDrainForUpgrade` there is nothing to play offline: call `ConnectAsync()`, which first waits for the timed-out attempt to end (30 s at most).
- **`ConnectAsync()` can return without a session:** if the WAL holds unsent calls and the server reports a transient failure while re-subscribing their entities (e.g. a grain or its storage is temporarily down), `ConnectAsync()` completes without an exception, with `IsSessionConnected == false` and status `WaitingForNetwork` (when `WaitForNetworkOnExhaustedReconnect` is on; otherwise it throws `OfflineWalDrainException`, an `IOException`). The WAL stays on disk and is sent on the next reconnect. Check `client.IsSessionConnected` after `ConnectAsync()` instead of assuming the client is online.

- **The server has to allow it:** server 0.56+ with `EntityGrainOptions.OfflineReplayWindow` set. Otherwise nothing is saved, and what is on the device is deleted (see above).
- **`EntityScope.Private` by default:** when `CheckpointStateTypes` is `null` (default), **only `EntityScope.Private`** entities are written to WAL and saved as checkpoints; `Shared` and `Global` entities stay in-memory only. Opting a `Shared` or `Global` state type into `CheckpointStateTypes` additionally requires setting `OfflineQueueOptions.MaxWalAge` strictly below the server's `IdempotencyMarkRetention` (default 2 h) to prevent duplicate execution.
- **`CrossOptimistic` calls** are saved with the changes they made to other entities. After a restart each entity is rebuilt from its own checkpoint and these records, whichever is opened first. The call is saved only if every entity it changes may be: one `Shared` / `Global` target without the settings above keeps the whole call in memory only, and the checkpoints of its entities wait until it is answered.
- **Pause / quit hook:** call `await client.SaveOfflineCheckpointsAsync()` in `OnApplicationPause(true)` and `OnApplicationQuit()` — **both online and offline** — so local checkpoints stay fresh (not only from rare subscribe snapshots) and buffered WAL frames are `fsync`ed (runs synchronously on the calling thread so OS suspension waits for persistence). `FlushOfflineStorageAsync()` only `fsync`s the journal, without new checkpoints. Checkpointing skips any entity that has pending unjournaled mutations (non-idempotent `Optimistic` or `CrossOptimistic` calls) and logs a warning.
- **Write performance & ephemeral `ClientInstanceId`:** idempotent `Optimistic` and `CrossOptimistic` calls append CRC32-framed entries to an open `wal.bin` via plain `write()` (survives OS/OOM kills without blocking the game loop on `fsync`). Entries that could not be written (disk full) stay in memory and are written before the next one. The ephemeral `header.bin` carrying `ClientInstanceId` is written buffered once per process and deleted on explicit pause / flush / dispose once all WAL entries settle (never churned on the 30 s background timer). `OfflineStoragePath.GetDefaultDirectory()` (in Unity: asmdef `SharedMeta.Client.Config`) stores files outside cloud backups (`iOS` `SetNoBackupFlag`, `Android` `Context.getNoBackupFilesDir()` via `AndroidJavaObject`, desktop `LocalApplicationData`).
- **Process lock:** `FileOfflineStorage` takes an exclusive lock on `storage.lock` (`FileShare.None`). If another process holds the directory (e.g. Unity Editor + standalone build), `IsAvailable` degrades safely to `false` (in-memory-only mode) with a warning instead of sharing one `ClientInstanceId` (note: advisory file locking on some Unix/macOS Unity Mono builds may not block sibling processes).
- **Reconnecting by hand:** `ConnectAsync()` and `TryReconnectNowAsync()` are both safe in `WaitingForNetwork` (a "retry" button): the queue is kept and sent in order, also after an attempt that failed because of the network or a server error. `ConnectAsync()` then either returns with `IsWaitingForNetwork == true`, or throws the network error if the transport could not connect. When the server refuses the session, it throws `MetaSessionConnectException` with the `FailureReason`, and the wait is over. `RestartSessionAsync()` drops all connections but still sends the calls saved in `Storage`, while the tasks of the queued calls fail.
- **Saved calls that cannot be read** (the file is locked or damaged on the disk level): starting and connecting throw an `IOException` instead of continuing without them. Try again, or let the player give them up with `DiscardOfflineProgressAsync()`. A cut-off end of the file is not an error: everything before it is used.
- **Your own `IOfflineStorage`:** a method that could not save or delete throws, and `SaveHeader` / `RewriteWalEntries` replace everything or nothing. The client keeps what failed and writes it again; the storage does not have to.
- **WebGL:** `FileOfflineStorage` is not supported on WebGL (synchronous file writes do not persist across page reloads without `FS.syncfs`); `OfflineStoragePath.GetDefaultDirectory()` throws `PlatformNotSupportedException` on WebGL.
- **Non-expiring `Private` idempotency marks:** by default `EntityGrainOptions.PrivateIdempotencyMarkRetention` is `null` (marks on `EntityScope.Private` entities do not expire by age, preventing duplicate replay after multi-day offline sessions). Configure `OfflineQueueOptions.MaxWalAge` if you want the client to drop stale WAL entries locally (also before an upgrade drain) and notify `IOfflineSyncListener.OnWalExpired`.
- **Clock rewind while offline:** if the device clock is turned backward between or during offline sessions, `ClientDispatcher.ServerTimeTicks` freezes at the highest persisted WAL timestamp until the real clock catches up, preserving monotonicity.
- **App upgrades with unsynced WAL:** under `WalVersionMismatchPolicy.DrainWithOldSignature` (default), an online `ConnectAsync()` automatically runs `OfflineWalDrainer` under the persisted old `(ClientAppVersion, MetaClientSignature, ClientInstanceId)` to flush raw WAL bytes before connecting under the new version (falling back to `Discard` + `OnWalDiscardedVersionMismatch` if the server refuses the old build with `SessionConnectFailureReason.ClientRejected`; on any other failure the WAL stays, see below). Offline launches under a new build return `OfflineConnectResult.RequiresOnlineDrainForUpgrade` while preserving the WAL.
- **When saved progress cannot be sent after an upgrade:** a server error is retried within the same `ConnectAsync()` (`OfflineQueueOptions.DrainAttempts`, default 3; a lost connection is not retried). Then `ConnectAsync()` throws `OfflineWalDrainException` (`ServerResponded`, `UnconfirmedCalls`) and the progress stays on disk. Only the player should give it up:

```csharp
try { await client.ConnectAsync(); }
catch (OfflineWalDrainException ex) when (ex.ServerResponded)
{
    if (!await AskPlayerToContinueWithout(ex.UnconfirmedCalls)) return; // keep it, try again later
    await client.DiscardOfflineProgressAsync(); // cannot be undone; OnWalEntryDropped for each call
    await client.ConnectAsync();
}
```

  `DiscardOfflineProgressAsync()` ends the session and drops every entity connection, so get the services again afterwards. It works for the current build's queue too.

### RPC Ordering Baseline Persistence (0.24.0+)

After silo restart, the grain rehydrates the persisted `RpcOrderingBuffer.LastDispatchedRequestId` from `SessionManagerGrainState`. Without this baseline, the buffer would reset to 0 and the client's re-sent RequestIds would be misclassified `OutOfOrder` against a stale baseline, stashed forever, producing infinite client retry loops.

The client additionally reports `SessionConnectRequest.LastCompletedRequestId` on Resume — the server advances its baseline to `max(persisted, clientReported)`, handling the case where the server lost cached responses (eviction or crash before persistence flush) but the client did receive them. Wire-additive; old clients send 0 (no-op).

Stale + cache-miss returns an error op keyed to the original `RequestId` instead of silent re-execution — at-most-once semantics for non-idempotent operations whose prior responses the client already ack'd.

### Broadcast Ordering

Each entity has an independent sequence counter (`EntitySequenceNumber`). The `SessionManager` keeps the last number it delivered for each entity and holds out-of-order broadcasts:

```
Entity broadcasts arrive:    seq=5 (in order) → buffer
                             seq=7 (gap!)     → hold
                             seq=6 (fills gap) → buffer, drain held seq=7

All buffered broadcasts flushed as ONE SessionResponse with ONE session sequence number.
```

### RPC Response Bundling

During an active RPC, all arriving broadcasts are queued. When the RPC completes:
- **Fast path** (no entity sequence gap): RPC result + queued broadcasts in one response
- **Deferred path** (gap detected): Only queued broadcasts returned; RPC result deferred until gap fills

This ensures the client replays operations in the exact order they were applied on the server.

### Piggybacked Acknowledgments

Every `RpcCallRequest` includes `LastAcknowledgedSequence`, avoiding a separate ack roundtrip. The server drops the acknowledged packets it kept for a resend.

### Server-Side RPC Ordering

RPC calls of a session always reach entity grains in `RequestId` order — the order the client already ran them in optimistically. Some transports reorder calls on the way (**HTTP polling, parallel resends after a reconnect, custom UDP, anything with intermediate `Task.Run`**); without ordering, `Add(10)` then `Add(20)` could run on the server as `Add(20)` → `Add(10)` and desync. The ordering baseline also refuses to run a request twice (a resend whose cached response is gone gets an error op, not a second execution).

`SessionManagerGrain` keeps a fixed-capacity ring buffer (`RpcOrderingBuffer<T>`) keyed by the monotonic `RequestId` `ClientDispatcher` assigns. Options:

```csharp
services.Configure<SessionManagerOptions>(o =>
{
    o.StashCapacity = 256;               // bounded buffer
    o.SoftStallNotifyTimeout = TimeSpan.FromMilliseconds(500);
    o.HardStallNotifyTimeout = TimeSpan.FromSeconds(10);
    o.MaxStallDuration = TimeSpan.FromMinutes(5);
    o.StallTickInterval = TimeSpan.FromSeconds(1);
    o.DuplicateStashLogLevel = StashDuplicateLogLevel.Debug;
});
```

Flow:
1. Each incoming `SendToEntityAsync` is classified as `Stale` (already dispatched) / `NextExpected` (process inline) / `OutOfOrder` (park in stash).
2. Out-of-order calls return an empty ack response immediately — TCS on the client stays pending.
3. When the missing predecessor arrives, the gate processes it inline, then drains every consecutive stash entry in the same grain method invocation.
4. All results — the in-line call + drained stash — are bundled into **one** `SessionResponse` with one sequence number. The client's existing `RequestId` matching dispatches them to the right pending TCS.
5. Every id takes its turn whatever its outcome: a refused call (unknown method, rejected by the signature — refused by the transport handler via `ISessionManager.RejectRequestAsync`), a call to an entity the session does not follow, or a failed entity call becomes an error op for that id and the following ids still run. When the handler cannot reach the session at all, the response carries `SessionErrorKind.Retryable` and the client keeps the call for its auto-retry.

The grain stays single-threaded; ordering is restored before any state mutation runs. Queries and signals do not take part — they go from the transport handler straight to the entity grain.

### Stall Notifications and `ISessionHealthListener` (0.8.0+)

When an ordering gap stays open beyond `SoftStallNotifyTimeout`, the server pushes a `StallNotification` to the client as a `SessionNotice` (`notice.Stall`) — the unsequenced session channel, separate from `SessionResponse` broadcasts. Stages:

| Stage | When | Typical UI |
|-------|------|-----------|
| `StallStage.Stalled` | gap open ≥ `SoftStallNotifyTimeout` (default 500 ms) | low-key "syncing…" indicator |
| `StallStage.TimeoutPending` | gap open ≥ `HardStallNotifyTimeout` (default 10 s) | "Connection issue. Wait or reconnect?" prompt |
| `StallStage.Recovered` | gap closed | hide stall UI |

A timer (`StallTickInterval`) drives the stages, so a client that stopped sending is still told. Each stage is sent once per gap; a drain that closes one gap while a later id is still missing starts a new one. A gap open for `MaxStallDuration` (default 5 min) ends the session (`MetaSessionEndReason.Stall`), and the client starts over (see [When a Session Is Lost](#imetasessionrecoveryhandler--when-a-session-is-lost)).

Client wires it through `MetaClientOptions.SessionHealth`:

```csharp
public interface ISessionHealthListener
{
    void OnSessionStalled(StallNotification notification);    // Stalled or TimeoutPending
    void OnSessionRecovered(StallNotification notification);
}

new MetaClient(connection, serializer, new MetaClientOptions
{
    SessionHealth = new MyStallUiListener(),
});
```

Stall notifications arrive as a `SessionNotice` (`IConnection.OnNotice`), outside the ordered response stream — they never touch the broadcast buffer or pending requests.

After `MaxStallDuration` (default 5 minutes) the server **terminates the session** via `ISessionObserver.OnSessionTerminated` with a `"RPC ordering stall exceeded …"` reason. Stash overflow (more than `StashCapacity` simultaneously parked requests) terminates immediately. In both cases the client starts over by itself, as after any lost session: the missing predecessor was lost for good, and going on without it risks a desync. Client-side auto-retry (below) is the primary recovery mechanism; the notices only drive UI.

### Client-Side Connection Health Monitoring (0.10.0+)

`IConnectionHealthListener` monitors pending RPC request age on the client side. Independent of server stall detection — works even when the server is completely unreachable.

```csharp
public interface IConnectionHealthListener
{
    void OnConnectionHealthChanged(ConnectionHealthStatus status, long oldestPendingMs, int pendingCount);
}
// Status: Healthy → Slow (spinner) → Unresponsive (modal dialog)
```

Configuration via `ConnectionHealthOptions`:

| Option | Default | Description |
|--------|---------|-------------|
| `SoftTimeoutMs` | 1000 | Show spinner |
| `HardTimeoutMs` | 5000 | Show "connection issue" dialog |
| `RetryIntervalMs` | 2000 | Auto-resend pending requests every N ms; 0 turns it off |

The options apply without a listener too: they control the automatic resend.

Wire it through `MetaClientOptions`:

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    ConnectionHealth = new MyConnectionHealthUI(),
    ConnectionHealthOptions = new ConnectionHealthOptions
    {
        SoftTimeoutMs = 1000,
        HardTimeoutMs = 5000,
        RetryIntervalMs = 2000,
    }
});
```

**Auto-retry** is the primary recovery mechanism for lost packets. When pending requests exceed `SoftTimeoutMs`, the client automatically resends all pending requests every `RetryIntervalMs`. This is fully client-side — no server dependency, works with any transport.

**Session resume:** When showing a "reconnect" dialog, call `MetaClient.ResumeSessionAsync()` to restore the current session (same `sessionId`, missed packet recovery) without restarting. Falls back to `RestartSessionAsync()` if resume fails.

### Debug Network Simulation (0.10.0+)

`DebugConnectionWrapper` wraps any `IConnection` to simulate network problems:

```csharp
var settings = new DebugConnectionSettings
{
    MinLatencyMs = 200,
    MaxLatencyMs = 500,
    PacketLossPercent = 10,
    LossMode = PacketLossMode.RequestHang, // for HTTP polling
    Enabled = true,
};
IConnection connection = new DebugConnectionWrapper(realConnection, settings);
```

| `PacketLossMode` | Behavior | Transport |
|-------------------|----------|-----------|
| `ConnectionDrop` | The real connection is closed: the server ends its side, the client gets `OnDisconnected` and has to connect again | SignalR, WebSocket, TCP |
| `RequestHang` | The request is never answered | HTTP polling |

Debug methods:
- `SimulateDisconnect()` — a drop as above, until the client connects again
- `SimulateTemporaryDisconnectAsync(3000)` — real disconnect→reconnect with 3s outage, server saves/restores subscriptions

Settings are mutable at runtime for live debug UI adjustment. See the Expedition Unity example for a complete debug panel implementation.

### Diagnostics Log (0.10.0+)

File-based request lifecycle tracing for debugging connection issues:

```csharp
if (client.Dispatcher is ClientDispatcher cd)
{
    var writer = new StreamWriter("connection_diag.log", append: false) { AutoFlush = true };
    cd.DiagnosticsLog = msg => writer.WriteLine(msg);
}
```

Output format:
```
[HH:mm:ss.fff] SEND reqId=5 methodId=12 entity=expedition-xxx
[HH:mm:ss.fff] TRANSPORT_ERROR reqId=5 HttpRequestException: ... (kept pending)
[HH:mm:ss.fff] AUTO_RETRY 3 pending, oldest=2005ms, ids=[5,6,7]
[HH:mm:ss.fff] RESEND_ALL count=3 ids=[5,6,7]
[HH:mm:ss.fff] CONFIRMED reqId=5 methodId=12
```

---

## 13. Authentication

### JWT Configuration

**Server:**
```csharp
builder.Services.AddMetaAuth(options =>
{
    options.SecretKey = "your-secret-key-minimum-32-characters";
    options.Issuer = "SharedMeta";
    options.Audience = "SharedMeta";
    options.AccessTokenLifetime  = TimeSpan.FromMinutes(30); // short — paired with refresh (0.30.0+)
    options.RefreshTokenLifetime = TimeSpan.FromDays(30);    // absolute session expiry
});
app.MapMetaAuth("/meta/auth");
```

> `TokenLifetime` is an `[Obsolete]` alias of `AccessTokenLifetime` since 0.30.0 — its default dropped from 7 days to 30 minutes because access tokens are now short-lived and renewed via refresh (see **Refresh Tokens** below).

### Login Endpoint

```
POST /meta/auth/login
Body: { "deviceId": "unique-device-id" }
Response: { "token": "jwt...", "playerId": "9f2c…", "isNewPlayer": true,
            "expiresAt": "...", "refreshToken": "9f2c….family.secret", "refreshExpiresAt": "..." }
```

### Device-Based Auth Flow

1. `AuthGrain` (keyed by DeviceId) maps DeviceId → PlayerId
2. First login: generates PlayerId (32 random hex characters)
3. Subsequent logins: returns existing PlayerId
4. JWT token contains `sub` (PlayerId), `auth_type` ("device"), `jti` (unique ID)

A `deviceId` of the form `<platform>:…` is refused with 400: platform accounts are stored under such keys, and only `/login-platform` may use them. This applies to `google`, `apple`, `steam` and the `Platform` of every registered validator, in any letter case, so keep a custom validator registered for as long as its accounts exist. Any other colon is allowed.

### Refresh Tokens (0.30.0+)

Login (device or platform) now returns a long-lived **refresh token** alongside the short-lived access JWT. When the access token expires, exchange the refresh token for a new one instead of re-running the full login.

**Server model.** Active refresh sessions live in a per-player `IRefreshTokenGrain` (key = PlayerId). The token is `{playerId}.{familyId}.{secret}`; only a **SHA-256 hash** is stored, so a leak of grain state never yields a usable token. Each refresh **rotates** the secret — the presented token becomes invalid. Presenting an already-rotated token is treated as theft: the whole session **family is revoked** (reuse detection). Family expiry is absolute (rotation doesn't extend it). `reset-device` and `unlink` revoke that credential's sessions.

```
POST /meta/auth/refresh   Body: { "refreshToken": "..." }
  → 200 { token, playerId, expiresAt, refreshToken (rotated), refreshExpiresAt }   on success
  → 401                                                                            on invalid / expired / reuse
POST /meta/auth/logout    Body: { "refreshToken": "..." }   → revokes that session (idempotent)
```

**Client — at connect/reconnect.** `EnsureAuthenticatedAsync` does it for you: a still-valid access token is reused; an expired access token with a valid refresh token is silently refreshed (rotating); otherwise it falls back to a full login. The refresh token is persisted by `ITokenStorage` (`CachedToken.RefreshValid`).

```csharp
var auth = new MetaAuthClient(authUrl, new UnityMetaAuthProvider());   // one per backend
// Refresh is automatic.
var login = await auth.EnsureAuthenticatedAsync(deviceId, tokenStorage);
// Or refresh explicitly:
var refreshed = await auth.RefreshAsync(cached.RefreshToken);
```

**Client — mid-session (`MetaTokenManager`).** For long sessions that outlive the access-token TTL, drive the connection from a token manager instead of a fixed string. It hands out a currently-valid token (refreshing on demand, **single-flight**), and every transport accepts it as an **access-token provider** so a reconnect picks up a fresh token automatically — no rebuilding the connection.

```csharp
var tokens = new MetaTokenManager(auth, deviceId, tokenStorage);
tokens.StartAutoRefresh();                                   // optional proactive renewal before expiry

// SignalR: provider ctor (invoked on every (re)connect)
var connection = new SignalRConnection(serverUrl, tokens.GetTokenAsync);
// HTTP polling: provider on the options (resolved fresh per request)
var http = new HttpPollingConnection(new HttpPollingConnectionOptions {
    ServerUrl = serverUrl, AccessTokenProvider = tokens.GetTokenAsync });

await tokens.RefreshNowAsync();  // reactive: force a refresh (e.g. from a session-lost handler)
```

The fixed-string `accessToken` ctors/options remain for back-compat. `GetTokenAsync`'s fast path returns the cached token with no network call, so per-request/per-reconnect resolution is cheap.

**Recovering from a server-rejected token (0.30.1+).** A cached access token that hasn't locally expired can still be rejected by the server — most commonly when the JWT signing key changed, so the token now fails signature validation and `ConnectAsync` throws `Authentication is required`. The client can't tell from the token alone (it only checks expiry). Set `MetaClientOptions.AccessTokenSource` and recovery is **automatic** — on an auth-type connect failure the client invalidates the token and retries the connect once:

```csharp
var tokens = new MetaTokenManager(auth, deviceId, storage);
var connection = new SignalRConnection(url, tokens.GetTokenAsync);              // provider, not a fixed string
var client = new MetaClient(connection, serializer,
    new MetaClientOptions { AccessTokenSource = tokens });                      // ← enables auto-recovery
```

This works only with a **provider**-based connection (`tokens.GetTokenAsync`); a fixed-token connection still holds the old value on retry. To override the default policy use `MetaClientOptions.OnConnectAuthFailedAsync` (return `true` to retry once). Without a token manager, recover manually: `MetaAuthClient.ClearToken(storage)` then re-login + rebuild the connection.

### Platform Authentication (0.6.0+)

In addition to device-based login, the framework ships pluggable validators for platform identity providers. Each is a separate NuGet package; you register them via DI and the existing `/meta/auth/login-platform` endpoint dispatches to the right validator by `platform` name.

| Package | Platform | Token type |
|---------|----------|-----------|
| `CoreGame.SharedMeta.Auth.Google` | Google Play Games | server auth code → OAuth2 token exchange |
| `CoreGame.SharedMeta.Auth.Apple` | Sign in with Apple | JWT identity token → JWKS verification |
| `CoreGame.SharedMeta.Auth.Steam` | Steam | session ticket → Steam Web API validation |

Custom validators implement `IExternalAuthValidator` (`ValidateAsync(token)` → returns stable `platformUserId` + display data).

```csharp
builder.Services.AddMetaAuth(...);
builder.Services.AddMetaAuthGoogle(o =>
{
    o.ClientId = "...apps.googleusercontent.com";   // OAuth2 *Web* client id (not Android/iOS)
    o.ClientSecret = "...";                          // server-side only — never ship to clients
});
```

**Server-side validation (what the client sends is verified).** For Google, the client sends a one-time **server auth code** as `platformToken`; `GoogleAuthValidator` exchanges it with Google's OAuth2 token endpoint using the `ClientSecret`, receives a signed `id_token`, and extracts the stable `sub`. The code can't be forged (the exchange requires the secret) and is single-use. Apple validates the identity-token JWT against Apple's JWKS; Steam validates the session ticket via the Steam Web API.

**Login endpoint:**
```
POST /meta/auth/login-platform
Body: { "platform": "google", "platformToken": "<server auth code>" }
Response: { "token": "jwt...", "playerId": "9f2c…", "isNewPlayer": false,
           "expiresAt": "...", "refreshToken": "...", "refreshExpiresAt": "..." }
```

The flow is the same as device login but the auth key is `{platform}:{platformUserId}` instead of the raw device id, so the same player can have multiple keys (e.g. one device id + one Google account) all mapped to the same `PlayerId`.

**Client (Unity, Google Play) — end to end.** The Google Play Games SDK is game-side (the framework doesn't depend on it). Get a fresh server auth code from GPGS and feed it to the token manager's login strategy, so platform sign-in participates in the full token lifecycle (refresh + recovery):

```csharp
// Game-side: obtain a fresh GPGS server auth code (Google Play Games plugin v2).
Task<string> GetGoogleServerAuthCodeAsync() {
    var tcs = new TaskCompletionSource<string>();
    // OPEN_ID: without it Google may return no id_token, and the server refuses the login.
    PlayGamesPlatform.Instance.RequestServerSideAccess(true, new List<AuthScope> { AuthScope.OPEN_ID }, r => tcs.SetResult(r.GetAuthCode()));
    return tcs.Task;
}

var auth = new MetaAuthClient($"{serverUrl}/meta/auth", new UnityMetaAuthProvider());
var tokens = new MetaTokenManager(
    auth, tokenStorage,
    login: async (client, ct) =>
    {
        var code = await GetGoogleServerAuthCodeAsync();           // fresh, single-use
        return await client.LoginWithPlatformAsync("google", code, cancellation: ct);
    });

await tokens.GetTokenAsync();                                       // first login (learns PlayerId)
var connection = new SignalRConnection($"{serverUrl}/meta", tokens.GetTokenAsync);
var client = new MetaClient(connection, serializer, new MetaClientOptions { AccessTokenSource = tokens });
```

The framework's refresh token then renews the session without re-hitting Google; the `login` delegate runs only for a full re-login (first sign-in, or after the refresh token is gone). Linking a Google account to an existing device player is the **Account Linking** flow below.

### Account Linking

After a player is authenticated via one method, additional auth keys can be linked to the same `PlayerId`:

```
POST /meta/auth/link [Authorize]
Body: { "platform": "google", "platformToken": "..." }
Response: { "success": true }

POST /meta/auth/unlink [Authorize]
Body: { "authKey": "dev-abc" }
Response: { "success": true }

GET /meta/auth/keys [Authorize]
Response: [ "dev-abc", "google:1234567" ]

POST /meta/auth/reset-device [Authorize]
Body: { "deviceId": "dev-abc" }
Response: { "success": true }
```

Safety:
- Cannot unlink the **last** auth key via `/unlink` (would orphan the account).
- Linking fails if the platform is already bound to a different `PlayerId` (conflict detection).
- All link/unlink endpoints require an `[Authorize]` JWT — only the player themselves can modify their key list.

### Resetting Device Binding (0.10.1+)

Sometimes a player wants to start a fresh profile while keeping the same device — for example, a "Reset progress" or "Switch account" debug/settings command. `/unlink` cannot do this when the device is the player's only auth key (the "last key" safety check rejects it).

`POST /meta/auth/reset-device` is an authorized endpoint that **force-unlinks** the given `deviceId` from the current player, with no "last key" check. After the call, the next login with that `deviceId` creates a new player profile.

**Client (any platform):**
```csharp
await auth.ResetDeviceAsync(
    deviceId,                  // typically SystemInfo.deviceUniqueIdentifier
    accessToken,               // current JWT
    tokenStorage);             // optional — cached token is cleared on success

// next login creates a brand-new player
var login = await auth.EnsureAuthenticatedAsync(deviceId, tokenStorage);
```

The server-side primitives are `IAuthGrain.UnlinkAsync(playerId)` and, when the player is not known, `ForceUnlinkAsync()`. Neither checks for the last key; both revoke the refresh sessions opened with the key. Use them directly from server code if you need to wipe a binding outside the HTTP flow.

### Transport Integration

- **SignalR**: Token via query string `?access_token=jwt_token`
- **HTTP Polling**: Token via `Authorization: Bearer jwt_token` header
- Server extracts PlayerId from JWT claims (`sub` or `ClaimTypes.NameIdentifier`), overrides request PlayerId
- Pass a fixed token (`accessToken` ctor / `AccessToken` option) **or** an access-token provider (`Func<Task<string?>>` ctor / `AccessTokenProvider` option, 0.30.0+) — the provider is resolved on each (re)connect (SignalR) or per request (HTTP), so a refreshed token is picked up without rebuilding the connection. See **Refresh Tokens** above.

### Enforcing Authentication

By default, unauthenticated clients can connect with any PlayerId. To require authentication:

**Option 1: `MetaTransportOptions` (recommended — enforced inside the framework for both transports):**
```csharp
builder.Services.AddSingleton(new MetaTransportOptions { RequireAuthentication = true });
```

**Option 2: ASP.NET `[Authorize]` attribute (additional layer — rejects unauthenticated at middleware level):**
```csharp
// On a custom hub subclass:
[Authorize]
public class MyHub : MetaHub { }

// Or at endpoint mapping:
app.MapHub<MetaHub>("/meta").RequireAuthorization();
app.MapMetaHttpPolling("/meta").RequireAuthorization();
```

Both options can be combined for defense-in-depth. `MetaTransportOptions.RequireAuthentication` is the safety net inside the framework — it works regardless of whether middleware is configured correctly.

### Identity Validation (0.37.1+)

A JWT is stateless — a signature, an expiry, a `sub` claim. Nothing in it ties back to a live account, so if the auth store is wiped (fresh environment, dropped volume, deleted account) every token already in client hands keeps authenticating until it expires. Without a check, the transport trusts `sub`, `SessionConnect` succeeds, and the entity grains lazily create empty state under a PlayerId nobody can ever log in as again: an orphan profile with no auth record behind it.

`AddMetaAuth` registers an `IPlayerIdentityValidator` that answers from the auth index (a player exists while at least one auth key is linked to it). `SessionConnect` consults it before touching any grain and rejects an unknown identity with `SessionConnectFailureReason.IdentityUnknown`:

```csharp
builder.Services.AddMetaAuth(o => { o.SecretKey = "..."; });   // registers the validator
builder.Services.AddSingleton(new MetaTransportOptions
{
    RequireAuthentication = true,      // required — the gate needs a claim-derived PlayerId
    ValidatePlayerIdentity = true,     // default
});
```

On a cold connect the client throws `MetaSessionConnectException` (an `InvalidOperationException`) whose `FailureReason` is `IdentityUnknown`. Retrying with the same token loops forever, and the built-in `AccessTokenSource` policy deliberately skips it: a fresh login yields a new PlayerId, while the `MetaClient` and a token-string connection were built for the old one. The caller clears the cached token, logs in again and rebuilds both:

```csharp
try { await ConnectClientAsync(auth, deviceId, tokenStorage); }   // login + connection + MetaClient + ConnectAsync
catch (MetaSessionConnectException ex) when (ex.FailureReason == SessionConnectFailureReason.IdentityUnknown)
{
    MetaAuthClient.ClearToken(tokenStorage);
    Client?.Dispose();
    await ConnectClientAsync(auth, deviceId, tokenStorage);       // full login → new player
}
```

The wizard-generated Unity `MetaGameClient` follows this pattern.

Gate conditions, all required:

| Condition | Why |
|---|---|
| An `IPlayerIdentityValidator` in DI | No implementation = no check. Hosts without `SharedMeta.Auth` supply their own or opt out by omission. |
| `RequireAuthentication = true` | Without it the PlayerId is client-supplied rather than claim-derived — there is no auth store to check it against. |
| `ValidatePlayerIdentity = true` (default) | Set to `false` when authenticated connections may legitimately carry identities the auth store doesn't hold: service accounts, bots, externally minted tokens. |

Custom identity sources implement the interface directly and register before `AddMetaAuth` (which uses `TryAdd`):

```csharp
public class MyIdentityValidator(IMyAccountStore store) : IPlayerIdentityValidator
{
    public Task<bool> ExistsAsync(string playerId) => store.AccountExistsAsync(playerId);
}
builder.Services.AddSingleton<IPlayerIdentityValidator, MyIdentityValidator>();
```

`ExistsAsync` must already return true for a player created moments ago by a login — an implementation lagging behind account creation would reject the very client it just issued a token to. The bundled one is safe here because `AuthGrain.LoginAsync` writes the index entry before the endpoint mints the token.

### Token Expiry and Reconnect Recovery (0.37.2+)

Access tokens are short-lived (default 30 minutes). The case that bites is an app resumed from the background: the process was frozen, the token expired, the transport re-dials, and — because the hub endpoint accepts unauthenticated connections unless you add `.RequireAuthorization()` — the connection is established anonymously and the handshake is rejected with `SessionConnectFailureReason.AuthenticationRequired`.

Two things must be in place for this to heal by itself.

**1. A provider-based connection, not a fixed token.** A fixed `accessToken` is captured once and re-sent verbatim on every reconnect, dead forever after it expires. A provider is resolved on each (re)connect:

```csharp
var auth = new MetaAuthClient(authUrl, new UnityMetaAuthProvider());
var tokens = new MetaTokenManager(auth, deviceId, tokenStorage);      // refreshes via refresh token
var connection = new SignalRConnection(url, tokens.GetTokenAsync);    // provider, not a string
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    AccessTokenSource = tokens,   // enables the built-in invalidate + retry-once policy
});
tokens.StartAutoRefresh();        // proactive renewal while the app is in the foreground
```

`MetaTokenManager` is single-flight and refreshes through the refresh token, so the **PlayerId does not change** and the session — with every subscription keyed to it — survives.

**2. `AccessTokenSource` on `MetaClientOptions`.** This installs the recovery policy on both the cold connect and the background reconnect. On rejection the client invalidates the token source, re-dials the transport (required: SignalR resolves the token during its handshake, so a new token cannot reach the server on the existing connection), and retries the handshake once. Override the policy with `OnConnectAuthFailedAsync`.

Without a handler the reconnect reports `ConnectionStatus.Failed` and logs a warning naming the missing configuration — it never loops.

On mobile, also refresh on resume: the process is frozen in the background, so the auto-refresh loop does not tick and the token is almost always stale at that moment. Call `await tokens.GetTokenAsync()` from `OnApplicationPause(false)` before the transport tries.

The two auth rejections are deliberately different:

| Reason | Meaning | Client action |
|---|---|---|
| `AuthenticationRequired` | Credential missing/expired/refused. Account is fine. | Re-acquire (refresh keeps the PlayerId), retry once. Automatic. |
| `IdentityUnknown` | Account no longer exists. | Full re-login — the new PlayerId cannot be adopted by a live session, so the game restarts its boot/login flow. Never retried automatically. |

### Client-Side Authentication

Use `MetaAuthClient` — one instance per backend, holding the auth URL and the `IMetaAuthProvider` that carries the calls (Unity: `UnityMetaAuthProvider` over `UnityWebRequest`; other .NET targets default to `HttpMetaAuthProvider` over `HttpClient`):

```csharp
var auth = new MetaAuthClient($"{serverUrl}/meta/auth", new UnityMetaAuthProvider());

// Simple login (always makes a network call)
var login = await auth.LoginAsync(deviceId);
var connection = new SignalRConnection($"{serverUrl}/meta", accessToken: login.Token);
var client = new MetaClient(connection, serializer, new MetaClientOptions { PlayerId = login.PlayerId });
```

**Token caching** — reuse tokens across sessions with `ITokenStorage`:

```csharp
// Unity: use PlayerPrefsTokenStorage. Pass the deviceId so dev builds running multiple
// instances on one device (or with random/rotating deviceIds) each get their own token slot —
// without scoping, a fresh deviceId picks up a JWT cached for a previous PlayerId.
ITokenStorage storage = new PlayerPrefsTokenStorage(deviceId);

// Login or reuse cached token (skips network call if token is still valid)
var login = await auth.EnsureAuthenticatedAsync(deviceId, storage);

// Logout
MetaAuthClient.ClearToken(storage);
```

`CachedToken.IsValid` checks expiry with a 5-minute safety margin.

**Custom storage**: Implement `ITokenStorage` for platform-specific storage (e.g., `SecureStorage`, file-based, `PlayerPrefs`). The interface has three methods: `Load()`, `Save(CachedToken)`, `Clear()`.

> **Migration from `MetaClient.LoginAsync`**: `MetaClient.LoginAsync` is still available on .NET but `MetaAuthClient.LoginAsync` is preferred — it works on all platforms and supports cancellation tokens.

### Client Version Enforcement

The server can reject clients whose version is incompatible before they establish a session.

**Compatibility rules** (checked on every `SessionConnect`):

| Condition | Result |
|---|---|
| Client did not send a version | Allowed through (backward compat) |
| `clientVersion < MinClientVersion` | Rejected — client too old |
| `clientVersion > MaxClientVersion` | Rejected — client too new for this server |
| Otherwise | Accepted |

**Server static config** (`appsettings`-level, set at startup):

```csharp
builder.Services.AddSingleton(new MetaTransportOptions
{
    RequireAuthentication = true,
    ServerVersion    = "1.3.0",   // this silo's version — sent to every client
    MinClientVersion = "1.2.0",   // oldest client version accepted
    MaxClientVersion = "1.*",     // newest: "1.3.5", any patch "1.3.*", or a whole major "1.*"
});
```

`ServerVersion` alone rejects nobody. To turn away clients of another major version, set the bounds. A bound that is not a version is logged as a warning and ignored; one that can be read in part (`"2.3.o"`) is logged with the version it is taken for.

**Client** — pass the game's version string when creating the connection:

```csharp
// Unity
var connection = new SignalRConnection(serverUrl, accessToken, clientVersion: Application.version);

// .NET
var connection = new SignalRConnection(serverUrl, accessToken, clientVersion: "1.3.0");

// HTTP polling (.NET)
var connection = new HttpPollingConnection(new HttpPollingConnectionOptions
{
    ServerUrl = serverUrl,
    ClientVersion = "1.3.0"
});
```

When the connection is rejected, `MetaClient.ConnectAsync()` throws `InvalidOperationException` with the server's error message. Handle it to show an upgrade prompt:

```csharp
try
{
    await client.ConnectAsync();
}
catch (InvalidOperationException ex)
{
    Debug.LogError($"[Meta] Connection refused: {ex.Message}");
    // Show "Please update your game" UI, redirect to store, etc.
}
```

**Runtime update without restart** — both bounds live on `IVersionPolicyGrain`, a persisted Orleans singleton (key `"global"`) shared across the whole cluster. Push from any process — a dedicated admin service, an in-process `MapPost`, etc. — and every silo's `ClientVersionPolicy` picks the new value up within its 60-second TTL window:

```csharp
app.MapPost("/admin/min-client-version", async (string? version, IGrainFactory grains) =>
{
    await grains.GetGrain<IVersionPolicyGrain>("global").SetMinClientVersionAsync(version);
    return Results.Ok();
});
```

Pass `null` or an empty string to clear the override and fall back to `MetaTransportOptions.MinClientVersion`. Text that is not a version is refused with `ArgumentException`. `SetMaxClientVersionAsync` does the same for the maximum.

**How the gate works on connect** — `MetaConnectionHandler` calls `ClientVersionPolicy.ValidateAsync(request.ClientVersion)` once per `SessionConnect`. The policy refreshes its grain cache when stale, runs the major/minor/patch comparison, and returns a `ClientVersionValidationResult { ServerVersion, MinClientVersion, MaxClientVersion, Error }`. Non-null `Error` ⇒ the handler rejects the session and sends the versions back so the client can show an actionable upgrade prompt.

Precedence (highest → lowest), for each bound: grain override → `MetaTransportOptions`.

**Unity architecture**: Auth code is split into two assemblies due to `noEngineReferences`:

| Assembly | `noEngineReferences` | Contents |
|---|---|---|
| `SharedMeta.Runtime` | `true` | `MetaAuthClient`, `ITokenStorage`, `CachedToken`, `MetaLoginResult` |
| `SharedMeta.Auth.Client` | `false` | `UnityMetaAuthProvider`, `PlayerPrefsTokenStorage` |

A Unity client names its provider explicitly: `new MetaAuthClient(authUrl, new UnityMetaAuthProvider())`. There is no auto-registration — `SharedMeta.Runtime` cannot reference the engine-dependent assembly that holds the provider, and any "resolve the default for me" mechanism across that boundary needs a process-wide slot, which is exactly what 0.38.0 removed.

**Custom auth providers (0.9.3+)**: `MetaAuthClient` accepts any `IMetaAuthProvider` — a local backend (`SharedMeta.Backend.Local`'s `LocalMetaAuthProvider`), Firebase, PlayFab, or your own — chosen at construction and fixed for the life of the client.

#### Switching backends in one process (0.38.0+)

An app that can run against an in-process local backend *and* a remote server has to keep the two credential paths apart. Two rules:

1. **One `MetaAuthClient` per backend.** The provider belongs to the client, so a local one can no longer answer a remote call — this used to be a process-wide setting, and whichever backend installed last served everything, including logins aimed elsewhere.
2. **Scope the token storage per backend.** `new PlayerPrefsTokenStorage("local:" + deviceId)` for local, `new PlayerPrefsTokenStorage(deviceId)` for remote. Sharing one slot lets a local provider's placeholder token overwrite the real JWT; every subsequent handshake then presents a Bearer the server cannot parse and answers `AuthenticationRequired`.

Two diagnostics surface a violation early:

- `MetaAuthClient`'s login/refresh debug lines name the provider that served the call — `... (via LocalMetaAuthProvider)` vs `... (via UnityMetaAuthProvider)`.
- `MetaTokenManager` logs a warning once per credential when the token it adopts is not in JWS compact form (`header.payload.signature`). Warning only: opaque tokens are legitimate for custom auth backends. The token value is never logged — only its length and segment count.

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

The generator adds typed shortcuts to `MetaClient`:
- **UserOwned**, for the player's own entity (`client.PlayerId`): `Get{ServiceName}Async()`, `TryGet{ServiceName}(out api)`, `Get{StateName}()`
- **Other policies**: `Get{ServiceName}Async(entityId)`, `TryGet{ServiceName}(entityId, out api)`

**Authorized** services must implement `IsAuthorized` in the service implementation, on exactly one of the services of the state (it may come from a base class). None or several different ones fail the build of the server project:
```csharp
public bool IsAuthorized(string playerId)
{
    return State.OwnerPlayerId == playerId;
}
```

An entity that belongs to one player but has an id of its own should also declare `public string? GetOwnerPlayerId()`: it decides [whose client version the entity follows](#which-client-version-an-entity-runs-under), not who may subscribe.

---

## 14. Persistence Configuration

### FileGrainStorage

File-based Orleans grain persistence for development and small deployments. Serializes with the Orleans serializer by default (`UseOrleansSerializer = true`, state needs `[GenerateSerializer]`); `UseOrleansSerializer = false` uses `IMetaSerializer` (MemoryPack / MessagePack attributes).

```csharp
siloBuilder.AddFileGrainStorage("Default", o => o.RootDirectory = "./data");
```

File layout: `{RootDirectory}/s-{encoded stateName}/g-{encoded grainId}.bin`. Names keep `[a-z0-9_-]` and turn everything else — upper case included — into `%XX`, so grain ids differing only in case stay separate on Windows / macOS; overlong names end in a hash (`FileGrainStorage.EncodeName`).

Features:
- Atomic writes (temp file + move)
- ETag in a file header (random per write): a write over a record never read, over a changed record, or after a delete fails with `InconsistentStateException`; clear checks it too
- Fixed set of striped locks

**Migrating from before 0.50.0.** The layout and file format changed; old files are not read (the provider logs one warning naming the first old file it meets). For development data delete the `RootDirectory`. To keep records, run the old and new provider side by side once: read each grain's state through the old build's provider, write it through the new one (the new path is `s-EncodeName(stateName)/g-EncodeName(grainId.ToString()).bin`).

### Persistence Policy

Configure how often `EntityGrain` persists state:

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
| `EveryNMinutes` | `PersistencePolicy.EveryNMinutes(5.0)` | Save when M minutes passed (checked per request, not by timer) |
| `RequestsOrTime` | `PersistencePolicy.RequestsOrTime(10, 5.0)` | N requests OR M minutes, whichever first |
| `OnDeactivationOnly` | `PersistencePolicy.OnDeactivationOnly()` | Max performance, risk of data loss on crash |

**Always persisted regardless of policy:**
- Subscribe/unsubscribe/reconnect — to the subscriber store (below), not the entity state
- Grain deactivation
- Methods marked with `[MetaMethod(ForcePersist = true)]`

**Never persisted:** a call whose method threw. The store keeps the state from before it until the
next successful call writes as usual — see [When a Method Throws on the Server](#when-a-method-throws-on-the-server).

### Subscriber Store

Who is subscribed to an entity is kept in its own record, apart from the entity state, under the
grain storage name `EntitySubscriptionStorage.ProviderName` (`"SharedMetaSubscriptions"`). Every
subscribe, unsubscribe and reconnect writes it; the entity state is not rewritten for them. When an
entity deactivates with players subscribed (idle collection, rebalancing), the next activation
restores them from this record — broadcasts keep reaching them without a re-subscribe.

The record is small and written often, so a fast store fits it. Register one under that name:

```csharp
siloBuilder.AddRedisGrainStorage(EntitySubscriptionStorage.ProviderName, o => { /* ... */ });
```

Without a registration it falls back to the `"Default"` provider.

Session resume records (`SessionManagerGrain`) work the same way under
`SessionStorage.ProviderName` (`"SharedMetaSessions"`), also falling back to `"Default"`. They are
disposable — without one the client gets `SessionUnknown` and reconnects in full — so an in-memory
provider or a store that can be wiped fits them:

```csharp
siloBuilder.AddMemoryGrainStorage(SessionStorage.ProviderName);
```

When the record's format changes incompatibly, the framework moves it to a new state name
(`SessionStorage.StateName`), so old records are ignored instead of failing activation.

The subscriber record is recoverable data. If the store loses it (a flushed Redis), the next call from each
affected player is detected with one dictionary lookup and repaired:

- the player missed nothing meanwhile — re-registered silently, the call succeeds;
- operations happened that the player never received — the session ends and the client starts over (§12). The
  server **did** apply the call; an idempotent one is confirmed in the new session, another one fails.

A player who only watches the entity and never calls it is not detected: after such a loss they
stop receiving broadcasts until their next call or reconnect.

The record also keeps the app version of the subscriber who left last, for
[calls the server makes](#entity-scope-entityscope) while nobody is there. Lost with the record, it is known again
after the player's next visit; until then such calls run under the server's current version. Use a
durable store if you act on entities of offline players and support several client versions.

`EntityGrainOptions.SubscriberTtl` prunes entries left behind by a crash. Graceful deactivation
stamps every subscriber as active, so an entity idle long enough to be collected does not drop its
live subscribers.

### ForcePersist

Mark critical methods that must always persist state, regardless of the configured policy:

```csharp
[MetaMethod(ForcePersist = true, Mode = ExecutionMode.Server)]
bool ProcessPurchase(string itemId, int price);

[MetaMethod] // Normal method — follows policy
void UpdateNickname(string name);
```

`ForcePersist` is propagated through the full pipeline: source generator reads the attribute → emits `ForcePersist = true` in `DispatchResult` → `MetaProviderBase` copies to `HandleCallResult` → `EntityGrain` calls `WriteStateAsync()` immediately.

Use for: purchases, currency operations, inventory changes, and any operation where data loss on crash is unacceptable.

### Mid-Method Persistence (Context.SaveStateAsync)

`ForcePersist` saves state **after** the method returns. When you need a checkpoint **during** execution — e.g., before sending an acknowledgement to another entity — use `Context.SaveStateAsync()`:

```csharp
// IRoomService must be declared as a dependency on this impl:
//   [MetaServiceImpl(typeof(IPlayerService), typeof(PlayerState), typeof(IRoomService))]
[MetaMethod(Mode = ExecutionMode.Server)]
async Task<ResolveResult> ResolveSessionResources(string blockUid)
{
    // 1. Query room for actual resources
    var roomApi = GetIRoomService(roomId);
    var resources = await roomApi.GetResources(Context.CallerId, blockUid);

    // 2. Apply to own state
    State.ApplyResources(resources);
    State.RemoveResourceBlock(blockUid);

    // 3. Persist NOW — before sending ACK
    await Context.SaveStateAsync();

    // 4. Safe to acknowledge — if crash happens here, player state is already saved
    await roomApi.AcknowledgeBlock(Context.CallerId, blockUid);

    return new ResolveResult { Success = true };
}
```

**Behavior by environment:**

| Environment | Behavior |
|-------------|----------|
| Server | Persists state + random bytes to Orleans storage immediately, resets persistence tracking |
| Client | No-op (`Task.CompletedTask`) — method continues without side effects |

**When to use:**
- Pseudo-transactional cross-entity resource transfers (lock → save → ack)
- Long-running server methods where intermediate state must survive a crash
- Any point where you need a durable checkpoint before an irreversible external action

**ForcePersist vs SaveStateAsync:**

| | `[MetaMethod(ForcePersist = true)]` | `Context.SaveStateAsync()` |
|---|---|---|
| When | After method returns | Explicit call site during execution |
| Granularity | Whole method | Any point within a method |
| Declaration | Attribute on interface | Code in service implementation |
| Use case | "This method must always save" | "Save here, then continue" |

---

## 15. Orleans Backend

### Why Orleans

Orleans is a virtual actor framework. Each entity is an Orleans grain — a single-threaded, location-transparent actor with persistence.

**Key benefits:**
- **Single-threaded entities**: No locks, no race conditions in game logic
- **Location transparency**: Grains can be on any silo in the cluster
- **Automatic lifecycle**: Grains activate on first call, deactivate on inactivity
- **Built-in persistence**: `IPersistentState<T>` with pluggable storage
- **Scalability**: Add silos to scale horizontally; grains distribute automatically
- **Streaming**: Orleans Streams for pub/sub (used for broadcasts)

### Grain Architecture

```
SessionManagerGrain (per player)
  │  Manages sessions, subscriptions, broadcast ordering
  │
  ├──→ EntityGrain<GameState> (per game entity)
  │      │  State persistence, subscriber management
  │      │  Calls MetaProvider for business logic
  │      │
  │      └──→ EntityGrain<ProfileState> (cross-entity call)
  │
  ├──→ LobbyGrain (per game mode, singleton)
  │      │  Matchmaking queue, match formation
  │      │  Notifies entities via the generated contract server API
  │
  └──→ AuthGrain (per device)
         │  Device → PlayerId mapping
```

### Scalability Model

- **Single silo (dev)**: `UseLocalhostClustering()` — everything on one machine
- **Multi-silo (prod)**: Use ADO.NET/Azure/Consul clustering — grains auto-distribute
- **Entity isolation**: Each entity grain is independent; 100K+ concurrent entities per silo
- **Session isolation**: Each player's session is independent
- **No shared mutable state**: All state owned by individual grains

### Clustering Example (Production)

```csharp
siloBuilder
    .UseAdoNetClustering(options =>
    {
        options.ConnectionString = "...";
        options.Invariant = "Npgsql";
    })
    .AddAdoNetGrainStorage("Default", options =>
    {
        options.ConnectionString = "...";
        options.Invariant = "Npgsql";
    });
```

---

## 16. Server Setup

### Minimal Server

```csharp
var builder = WebApplication.CreateBuilder(args);

// Serializer
var serializer = new MemoryPackMetaSerializer();
builder.Services.AddSingleton<IMetaSerializer>(serializer);


// Orleans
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
                // Register server-only services
                svc.AddTransient<IRandomService, RandomServiceImpl>();
            });
        });
});

// Transport: SignalR
builder.Services.AddSignalR().AddMetaMessagePackProtocol();

// The connection handler factory is registered by the generated ConfigureMeta() with the server
// signature and signature registry wired in — don't register your own; one without them refuses
// every RPC and subscribe.

var app = builder.Build();

// Map endpoints
app.MapHub<MetaHub>("/meta");
app.MapMetaHttpPolling("/meta-http");  // optional: HTTP polling

app.Run();
```

### With Authentication

```csharp
builder.Services.AddMetaAuth(options =>
{
    options.SecretKey = "your-32-char-minimum-secret-key!!";
});

// After app.Build():
app.UseAuthentication();
app.UseAuthorization();
app.MapMetaAuth("/meta/auth");
app.MapHub<MetaHub>("/meta");
```

### With Logging

```csharp
builder.Host.UseSerilog((ctx, config) => config
    .WriteTo.Console()
    .WriteTo.File("logs/server-.log", rollingInterval: RollingInterval.Day));
```

---

## 17. Client Setup

### NuGet Packages for .NET Clients (Godot, Console, etc.)

```xml
<ItemGroup>
  <PackageReference Include="CoreGame.SharedMeta.Core" Version="0.57.0" />
  <PackageReference Include="CoreGame.SharedMeta.Client" Version="0.57.0" />
  <PackageReference Include="CoreGame.SharedMeta.Serialization.MemoryPack" Version="0.57.0" />
  <PackageReference Include="CoreGame.SharedMeta.Transport.SignalR.Client" Version="0.57.0" />
  <PackageReference Include="CoreGame.SharedMeta.Generator" Version="0.57.0"
                    PrivateAssets="all" OutputItemType="analyzer" />
  <!-- Optional: MessagePack protocol for SignalR (better performance) -->
  <!-- <PackageReference Include="CoreGame.SharedMeta.Transport.SignalR.MessagePack" Version="0.57.0" /> -->
</ItemGroup>
```

### Unity Client (BestHTTP)

For Unity projects, transports are included in the UPM package (`com.coregame.sharedmeta`). Use the **SharedMeta Project Wizard** (Tools > SharedMeta > Project Wizard) to generate client code with the correct transport configuration.

Available Unity transports:
- **BestHTTP SignalR** — WebSocket-based, works on all platforms including WebGL. Requires BestHTTP asset.
- **BestHTTP HTTP Polling** — HTTP long-polling via BestHTTP. Universal compatibility.
- **SignalR (Microsoft)** — Standard .NET SignalR client. Requires `HAS_SIGNALR` scripting define and SignalR DLLs.
- **HTTP (UnityWebRequest)** — Uses `UnityHttpConnection` with Newtonsoft.Json. Requires `com.unity.nuget.newtonsoft-json`.

### Basic Client (.NET)

```csharp
// Transport (JSON protocol by default)
var connection = new SignalRConnection("https://localhost:5001/meta");

// Serializer (must match server)
var serializer = new MemoryPackMetaSerializer();

// Client
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PlayerId = "player-123",
    Diagnostics = new MyDesyncDiagnostics()   // your IDesyncDiagnostics; optional
});

// Register services (generated method)
client.Resolver.RegisterAllServices();

// Connect
await client.ConnectAsync();
```

### With Authentication

```csharp
var login = await MetaClient.LoginAsync(
    $"{serverUrl}/meta/auth",
    deviceId: "unique-device-id"
);

var connection = new SignalRConnection(
    $"{serverUrl}/meta",
    accessToken: login.Token
);

var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PlayerId = login.PlayerId
});
```

### Connection Event Handling

```csharp
client.Dispatcher.OnConnectionStatusChanged += (status, detail) =>
{
    switch (status)
    {
        case ConnectionStatus.Connected:
            Console.WriteLine("Connected");
            break;
        case ConnectionStatus.Reconnecting:
            Console.WriteLine("Connection lost, reconnecting...");
            break;
        case ConnectionStatus.Reconnected:
            Console.WriteLine("Reconnected, restoring session...");
            break;
        case ConnectionStatus.Failed:
            Console.WriteLine($"Connection failed: {detail}");
            break;
        case ConnectionStatus.WaitingForNetwork:
            Console.WriteLine("No network, will keep trying...");
            break;
        case ConnectionStatus.Disconnected:
            Console.WriteLine("Disconnected");
            break;
    }
};

client.OnSessionSuperseded += reason =>
{
    Console.WriteLine($"Session taken over: {reason}");
    // Option: await client.RestartSessionAsync();
};
```

- `Connected` comes with every session the client opens, the first one included. The detail `"Session restarted"` marks the one after which the game has to open its entities again.
- Handlers may run on a transport thread. An exception in one is logged; the other handlers and the reconnect go on.

A client that was taken over stays disconnected, also when its network drops and returns, until the game calls `RestartSessionAsync`. That takes the player back from the other device, so ask the player first.

### Using Services

```csharp
// --- UserOwned services (AccessPolicy = EntityAccessPolicy.UserOwned) ---
// Generated convenience methods — no entityId needed (auto uses client.PlayerId)
var profileApi = await client.GetProfileServiceAsync();
var profileState = client.GetProfileState();

// --- All other services (Authorized, Open, OwnerOnly) ---
// Must provide entityId explicitly
var gameApi = await client.GetServiceAsync<CardGameServiceApiClient>("game-entity-1");
var gameState = client.GetState<GameState>("game-entity-1");

// Call methods
bool success = await gameApi.PlayCardAsync(selectedCard);

// React to another player's call (PlayCard declares ReplayEvents = ReplayEvents.After)
gameApi.OnPlayCard_Replayed += card => Console.WriteLine("Another player played a card");
```

### Replay Events — Typed UI Hooks (0.41.0+)

The generated API client can expose typed events around an incoming broadcast, so a
view reacts to what another player did with the method's own argument types. They are
**opt-in per method** — a delegate field per method per direction is real weight on a
large service, and most are never subscribed:

```csharp
// Interface
[MetaMethod(ReplayEvents = ReplayEvents.Both)]
void Buy(int itemId);

// Client
shop.OnBuy_Replaying += itemId => _coinsBefore = state.Coins;   // pre-change state
shop.OnBuy_Replayed  += itemId => TweenCoins(_coinsBefore, state.Coins);
```

| Value | Event | Fires |
|-------|-------|-------|
| `ReplayEvents.None` (default) | — | no events generated |
| `Before` | `On{Method}_Replaying` | before the broadcast reaches local state |
| `After` | `On{Method}_Replayed` | after the broadcast has been applied |
| `Both` | both | subscribe to the pair to read a before/after delta |

Event naming: a method already starting with `On` keeps its name (`OnMatchFound` →
`OnMatchFound_Replayed`), otherwise `On` is prefixed (`Buy` → `OnBuy_Replayed`).
The signature follows the parameters — `Action` for none, `Action<T>` for one,
`Action<(T1, T2)>` for several.

**Semantics:**

- Both events fire on **every** broadcast of the method, including `ServerPatch` /
  `ServerReplace` where no local body ran — from the UI's side the method happened on
  the entity either way.
- "Before" is raised from `INetwork.OnBroadcastPre`, ahead of every state-application
  path, so pre-change state holds in all modes. Raising it from the API client's own
  dispatch would have read post-change state under patch/replace.
- `GenerateClientApi = false` methods still get their events — the callable is
  suppressed, the broadcast is not.
- `Query`, `LocalQuery` and `Signal` methods never generate events; they cannot reach
  the replay path. The annotation is ignored there.
- These are observation points only, never part of shared logic — a handler cannot
  cause a desync. A throwing `_Replaying` handler is logged, not propagated, so a
  broken UI handler does not abort broadcast delivery.

These events are the only replay subscription — the untyped `Resolver.OnMethodReplayed`
was removed.

> **Migration from `[Subscribe]` / implicit `_Replayed`:** `[Subscribe]` is deleted (it
> never had a consumer) and `On{Method}_Replayed` used to be generated for every method.
> A subscription now stops compiling until the method declares
> `ReplayEvents = ReplayEvents.After` (or `Both`); the error names the method.

### Frame-Based Processing (Required for Game Engines)

By default, `ImmediateMode` is `false` — broadcasts are queued and must be
processed explicitly from the game loop:

```csharp
// Unity MonoBehaviour.Update():
void Update()
{
    dispatcher.ProcessPendingBroadcasts();
}

// .NET game loop:
while (running)
{
    if (client.Dispatcher.ProcessPendingBroadcasts() > 0)
        Render(); // the return value is the number of server responses applied
}
```

For console apps, bots or tests without a game loop:
```csharp
new MetaClientOptions { ImmediateMode = true } // or dispatcher.ImmediateMode = true
```

What waits for the frame and what does not:

| | Frame mode (default) | `ImmediateMode = true` |
|---|---|---|
| Broadcast from another client | next `ProcessPendingBroadcasts()` | on arrival |
| Reply to this client's call | on arrival, with every broadcast sequenced before it | on arrival |
| Anything sequenced after a Server / ServerPatch / ServerReplace reply | after the caller has replayed that reply | same |
| Resending unanswered calls, `ConnectionHealthListener`, offline sync progress | checked in `ProcessPendingBroadcasts()` | checked by a timer, called on a pool thread |

Awaiting a call therefore never depends on the game loop. The last row keeps server order
when the caller's replay runs later than the reply arrives — e.g. its continuation is posted
to Unity's main thread while another thread delivered the reply.

**Why**: Broadcast handlers execute service methods that modify state.
If processed from a transport thread, this races with the game thread
calling API methods on the same state. Always process on the same thread
that calls API methods.

**Handlers must not block.** `On{Method}_Replayed`, `OnStateMutated` and `Tracked*.OnChanged`
are synchronous events raised while the dispatcher delivers; a handler that waits on an RPC
(`.Wait()`, `.Result`, `.GetAwaiter().GetResult()`) waits for a reply only that same delivery
can hand over, and hangs. Start the follow-up call and continue with `await`
(`_ = FollowUpAsync();`). A delivery stuck for more than 5 s is logged as an error.

---

## 18. Matchmaking (Lobby)

### Lobby Pattern

`LobbyGrain` is a singleton grain (per game mode) that manages matchmaking queues.

```csharp
// Server: services.AddSharedMetaLobby();   (inside ConfigureMeta's service registration)

// Declare the dependency; the generator injects it as LobbyRequester.
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(ILobbyRequester))]
public partial class ProfileService : IProfileService
{
    public async Task RequestMatch(int playerCount)
    {
        var accepted = await LobbyRequester.RequestMatchAsync(new MatchRequest
        {
            GameMode = "duel",
            PlayerCount = playerCount,   // 2..LobbyGrain.MaxPlayersPerMatch
            SkillRating = State.Rating,  // optional
            MaxWaitSeconds = 60,         // 0 = no limit
        });
        State.Searching = accepted;
    }
}
```

### LobbyGrain Flow (reference implementation)

1. Player calls `RequestMatch` → their profile entity calls `LobbyGrain.RequestMatchAsync()`.
2. The lobby queues the player in arrival order, grouped by player count; a group that reaches its count forms a match at once (with ratings: the oldest waiting player plus the closest-rated others).
3. After the request returns, every matched player gets `OnMatchFound`; players still waiting in the group get `OnMatchmakingUpdate`. Callbacks never run inside the request — the requesting entity is waiting on the lobby.
4. `MaxWaitSeconds` elapsed → removed with `OnMatchCancelled(Timeout)`. `CancelMatchAsync` answers the caller directly (no callback into it).
5. Each callback is a server-mode call on the player's entity, so its subscribers receive it as a broadcast.

The queue is in memory; the grain stays active while anyone waits, so only a silo failure loses it (the game re-requests). Write your own lobby grain if the queue must survive that.

### Client-Side Match Notification

```csharp
// Subscribe to match found event (OnMatchFound declares ReplayEvents = ReplayEvents.After)
profileApi.OnMatchFound_Replayed += e =>
{
    Console.WriteLine($"Match found! ID: {e.MatchId}");
    // Join the match entity
};

// Request match via profile service
await profileApi.RequestMatchAsync(2);
```

---

---

### Permissions — `[RequirePermission]` (0.42.0+)

Account-level entitlements gating a method. For test and moderation surfaces: cheats, admin tools,
support overrides.

```csharp
// Optional, but a typo becomes a build error once declared
[assembly: DeclaredPermissions("Cheat", "Admin", "Support")]

public interface ICheatService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)]
    [RequirePermission("Cheat")]
    void GrantGold(int amount);

    [MetaMethod(Mode = ExecutionMode.Server)]
    [RequirePermission("Admin", "Support")]     // any one of them admits the call
    void ResetProgress();
}
```

On an interface the requirement covers every method it declares; a method's own attribute replaces
the interface's rather than adding to it.

**Granting and revoking (server only):**

```csharp
// Admin tooling, a background job, a console command — anything already inside the trust boundary
var entitlements = serviceProvider.GetRequiredService<IPlayerEntitlements>();
await entitlements.GrantAsync(playerId, new[] { "Cheat" });
await entitlements.RevokeAsync(playerId, new[] { "Cheat" });
var held = await entitlements.GetAsync(playerId);
```

The default implementation stores one set per player in a grain and is registered by the generated
`ConfigureMeta`, so this works with no wiring. A game with its own account system registers its own
`IPlayerEntitlements` before that call and the framework uses it instead.

Always write through `IPlayerEntitlements`, never the storage grain directly: the service is what
pushes the change into a live session. A write that skips it applies only from the player's next
connect.

**Shared game logic cannot grant anything.** There is deliberately no `Context` API for it: a
permission game code could write would put `Cheat` behind any bug in any service.

**How enforcement works:**

- The authoritative check is the generated provider override on the server. It runs before arguments
  are deserialized and before the service body, so a refused call cannot have mutated state.
- The caller's set is resolved once when the session connects and stamped by the transport handler
  onto every call, so a gated method costs a string comparison — no read of the store, no grain hop.
  The handler overwrites whatever a packet claimed, so a modified client cannot grant itself anything.
- A reconnect that brings other permissions raises `Dispatcher.PermissionsChanged` as well.
- A grant or revocation while the player is connected is pushed to that session: it refreshes the
  connection's stamped set (the next call is judged by the new rights) and the client's copy behind it.
  If that push is lost, the session keeps its previous rights until it reconnects, and the failure is
  logged as an error — the trade accepted for not reading the store on every gated call.
- Cross-entity and server-originated calls are not gated: they carry no player, and they are already
  inside the trust boundary.
- A `Signal` denial is logged and dropped — fire-and-forget has no channel to report it on.

**On the client:**

- The set arrives with the connection and is exposed as `client.Dispatcher.Permissions` — use it to
  hide a cheat panel or an admin button.
- Generated methods refuse locally with `MetaPermissionDeniedException` when the set is known and
  holds none of the required names, saving a round trip. An unknown set (a host that wired no store)
  passes through and lets the server answer.
- A grant or revocation while the player is connected is pushed: `Dispatcher.PermissionsChanged`
  fires with the new set, which is the signal to refresh gated UI.

**Not for in-game roles.** Clan leader, party host, guild officer are properties of a (player,
entity) pair: they live in that entity's state, change as a result of game logic, and are already
synced and replayed. Check them in the method body against the state:

```csharp
public OperationResult KickMember(string playerId)
{
    if (Context.CallerId != State.LeaderId) return OperationResult.NoPermission;
    ...
}
```

A permission is an account-level fact with a different source of truth, a different lifetime, and a
write path players must never reach. Use `EntityAccessPolicy.Authorized` to gate *subscription* by
membership; it and `[RequirePermission]` answer different questions and compose.


## 19. Desync Diagnostics & Common Pitfalls

### IDesyncDiagnostics Interface

```csharp
public interface IDesyncDiagnostics
{
    void OnResultMismatch<T>(string serviceName, string methodName,
        T serverResult, T localResult);
    void OnRandomDesync(string serviceName, string methodName,
        long serverDelta, long localDelta);
    // Patch-level desync (deep desync, 0.7.0+)
    void OnPatchDesync(string serviceName, string methodName,
        uint serverCrc, uint localCrc);
    // Every nested cross-entity result the server recorded (CrossOptimistic), for logging
    void OnCrossEntityResult(string entityId, ushort methodId, byte[]? resultBytes);
    // A nested cross-entity call returned a different value locally than on the server
    void OnCrossEntityResultMismatch(string serviceName, string methodName, string targetEntityId,
        ushort serverMethodId, byte[] serverResultBytes, byte[] localResultBytes) { }
    Task<StateComparisonResult> CompareFullStateAsync(string entityId);
}
```

There are four independent desync detection layers, each fires its own callback:

| Layer | When it fires | What it catches |
|-------|---------------|-----------------|
| **Result** | `OnResultMismatch` — return value bytes differ | Different return values from local vs server execution |
| **Random** | `OnRandomDesync` — scroll delta differs (method name `"[NamedRandom:{i}]"` suffix for named streams) | Mismatched number of `Context.Random` or `[NamedRandom]` calls |
| **Patch** (deep desync) | `OnPatchDesync` — patch CRC differs | State mutations differ even when return values match |
| **Cross-entity** (CrossOptimistic) | `OnCrossEntityResultMismatch` — serialized nested result differs | A nested call (`Wallet.TrySpend`) decided differently locally, so the outer method ran on divergent input |

Result-level catches the easy cases. Patch-level catches "the method returned `true` on both sides but wrote different values to the state" — for example, `state.Money = rng.Next(100)` with `System.Random`. See [Deep Desync Detection](#deep-desync-detection-070) below.

### Desync Message Values

The `[Desync]` log line and `DesyncException.Message` print both result values. For a DTO that
does not override `ToString()`, `object.ToString()` yields the type name — so the message named
the same type twice and said nothing about what diverged:

```
Desync in IShopService.SellCargo: server=Game.Meta.SellCargoResult, local=Game.Meta.SellCargoResult
```

The generator therefore emits a `MetaDescribe` formatter per result type (and, recursively, per
nested type) into `DesyncFormatters.g.cs`, and the desync paths call it:

```
Desync in IShopService.SellCargo: server=SellCargoResult { Gold = 10, Item = "ore", Line = CargoLine { Quantity = 5, Sku = "SKU-7" }, Ids = [1, 2, 3] }, local=SellCargoResult { Gold = 8, ... }
```

Resolved at compile time rather than by reflection — IL2CPP strips member reflection, which is
exactly where these logs matter most. Types that override `ToString()` (records included) keep
their own rendering; nesting stops at 3 levels and collections at 8 elements.

Trim the output project-wide:

```csharp
// Assembly.cs / AssemblyInfo.cs of the meta assembly
[assembly: SharedMetaDiagnosticsOptions(DesyncValues = DesyncValueDetail.Short)]
```

| `DesyncValues` | Members | Nested types | Collections |
|----------------|---------|--------------|-------------|
| `Full` (default) | all public | recursed, 3 levels | first 8 elements |
| `Short` | all public | `<TypeName>` | `[N items]` |

The values are also available programmatically — `DesyncException.ServerResult` / `.LocalResult`
hold the objects, and the full byte forms of both sides go to the server in the desync report.

### Deep Desync Detection (0.7.0+)

> **Experimental.** Treat it as a diagnostic you switch on while investigating, not as a feature you
> ship on. The `_PatchTracked` copy is a rewritten version of your service class, and not every
> service body survives that rewrite: some fail to compile against the wrapper-typed `State`, and
> some compile but record a patch that doesn't match what the server recorded, which surfaces as a
> desync report about your diagnostics rather than about your game. Enable it per service, verify
> that service's build and its reports, and expect to iterate. This is precisely why the attribute is
> per service rather than a global switch — a service that doesn't take the rewrite cleanly can be
> left out without disturbing the rest of the build.

Field-level state mutation tracking via PatchNode CRC comparison. Opt-in per service:

```csharp
[MetaServiceImpl(typeof(IExpeditionService), typeof(ExpeditionState), DeepDesync = true)]
public partial class ExpeditionService : IExpeditionService { … }
```

The generator produces a `_PatchTracked` copy of the service class where every `State.X = …` write routes through a generated `{State}PatchWrapper`, recording the field id and serialized value into a `PatchNode` tree. Server computes FNV-1a CRC of the serialized tree after each call; client does the same for its local execution; the CRCs are compared in the existing `OnResult/OnRandom` validation pipeline. Mismatch fires `OnPatchDesync`.

> **0.24.2+:** the `_PatchTracked` copy is no longer DeepDesync-exclusive. It is also auto-generated (per state, including siblings) for **force-patch-able** services so force-patch produces a real diff — see *ServerPatch Mode → Auto-generated patch-tracking copy*. `DeepDesync = true` still forces the copy (for CRC detection) even when the service isn't force-patch-able. The rules for helpers, raw objects and adapters below apply to both.

**Runtime activation** is a separate, server-owned decision:

```csharp
// Server: who gets the analysis (default PerPlayer)
services.Configure<EntityGrainOptions>(o => o.DeepDesyncMode = DeepDesyncMode.Forced);

// Client: ask to be analysed — only meaningful under PerPlayer, and the server must permit the
// debug API via MetaTransportOptions.AllowDebugApi
await client.SetDeepDesyncAsync(true);
```

| Mode | Who is analysed |
|---|---|
| `Off` | Nobody. A client request is refused, not merged — this is the kill switch. |
| `PerPlayer` (default) | Only players flagged on the server. The flag lives on `DesyncReportGrain`, is written by `SetDeepDesyncAsync` or by admin tooling, and is read once when the session connects. |
| `Forced` | Every client on the silo. |

**Both halves are required.** The attribute decides which services *can* report — it emits the
PatchTracked copy, the `PatchSchema`, and the client-side CRC comparison. The mode decides who the
analysis is switched *on* for. A service without the attribute stays silent in every mode, because
its generated client has no comparison to run; and a build full of attributes reports nothing under
`Off`. Both sides say which is which at startup: the silo logs the services able to report, the
client logs the session verdict plus the coverage of its own build.

Switching a player's flag takes effect **immediately**, including mid-session, and is also stored so
it survives their reconnects. It is safe under in-flight calls because a CRC is only ever compared
when both ends produced one for the same call: a call that already started built no patch tree on
the client and is simply not examined, whatever arrives for it. Calls starting after the switch are
tracked on both ends.

`SetDeepDesyncAsync` returns false when the silo cannot honour the request — `Off`, or `Forced`
asked to switch off — rather than accepting and ignoring it.

With the analysis off the client runs the plain service and builds no patch tree at all, so shipping
a build with `DeepDesync = true` costs nothing while nobody is looking.

**Broadcasts.** A broadcast carries a CRC whenever the server happened to build a patch tree for the
call that produced it — which also happens for `ServerPatch` and for fan-out, so hashing it is
nearly free. An analysed client verifies its **replay** of that broadcast against it, which is how a
divergence introduced by another player's call becomes visible. Broadcasts that arrive as
`StateBytes` (ServerReplace) or `PatchBytes` (ServerPatch) are not checked: the client computes
nothing there, it applies what the server sent. A broadcast can also arrive with no CRC at all — the
originating call simply never built a tree — and is then replayed unverified.

**`PatchableList<T>`, `PatchableDictionary<K,V>`, `PatchableHashSet<T>`** wrap base collections and auto-record mutations into the same patch tree — use them for collection fields if you want fine-grained tracking. They have full API parity with the base collections + implicit conversion from them.

### Server-Side Desync Reporting (0.7.0+)

When a desync is detected on the client, the framework can ship the full evidence to the server for centralized logging and analysis. Opt-in:

```csharp
builder.Services.AddSingleton(new MetaTransportOptions
{
    DesyncReportingEnabled = true,             // default: false
    DesyncReportPatchCacheSize = 16,           // per-connection patch ring
    DesyncLogLevel = DesyncLogLevel.Warning,   // None | Warning | Information | Debug
});
```

Behavior:
- **Server side** caches the most recent server-computed `PatchNode` per `(entityId, service, method)` per connection (small bounded ring).
- **Client side** detects a CRC mismatch (or result/random mismatch) → fires `OnPatchDesync`/`OnResultMismatch`/`OnRandomDesync` locally → fire-and-forget `SendDesyncReportAsync(...)` to the server with `MismatchKind` flags (`Patch | Result | Random`) and the relevant payload (patch bytes / result bytes / random delta).
- **Server** receives the report, looks up the cached server patch, runs `PatchNodeDiffer.Compare`, formats the divergence as JSON via `PatchTextRenderer.DiffToJson` (using the per-state `IPatchSchema`), stores a `DeepDesyncReport` in `DesyncReportGrain` (per-player, bounded ring of 50), and logs at the configured level.

Result and random mismatches don't need any server cache — both values are sent inside the request itself.

### Patch Schema and JSON Renderer

`{State}PatchSchema.g.cs` is generated alongside every `{State}Patch.g.cs`. It maps field ids (`[Id(n)]`, `[Key(n)]` or `[MemoryPackOrder(n)]`) to property names and decoder types. `PatchTextRenderer.ToJson` visualizes a single patch and `PatchTextRenderer.DiffToJson` produces a side-by-side `{ "server": ..., "client": ... }` JSON of two diverged patches:

```
PATCH:
{
  "Cells": {
    "server": [0, 0, 1, 0, 0, 2, 0, ...],
    "client": [0, 0, 1, 0, 0, 0, 0, ...]
  },
  "TreasuresCollected": { "server": 5, "client": 4 }
}
```

`IPatchSchemaRegistry` is registered automatically by `ConfigureMeta()`. Schemas are only consulted when a desync report is being formatted — **zero overhead** in normal RPC flow.

### Granular Collection Patches (0.9.0+)

When a service has `[MetaServiceImpl(DeepDesync = true)]`, list-typed state fields use a fine-grained patch representation instead of dumping the whole list on every mutation. This dramatically reduces patch sizes for the common case of mutating one element of a large collection.

**Element-sub-wrappable lists.** If `T` in `List<T>` has numbered properties of its own, the generator emits a specialized `{Element}PatchableList` nested inside the parent `{State}PatchWrapper`. Its indexer hands out `{Element}PatchWrapper` bound to a per-element subtree node:

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class Hero
{
    [MemoryPackOrder(0)] public int Id { get; set; }
    [MemoryPackOrder(1)] public int Exp { get; set; }
    [MemoryPackOrder(2)] public List<Item> Equipment { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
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
        // Patch contains only Heroes/[heroIndex]/Exp — other heroes are NOT touched.
        state.Heroes[heroIndex].Exp += amount;
    }

    public void EquipItem(int heroIndex, Item item)
    {
        // Two-level nesting works end-to-end. Patch contains an element subtree at
        // Heroes/[heroIndex] with an Equipment collection node carrying one Insert op.
        state.Heroes[heroIndex].Equipment.Add(item);
    }
}
```

**Helpers and raw objects.** In the `_PatchTracked` copy, state values are wrappers; the original code keeps raw types and still compiles:
- Methods of the service itself are retyped in the copy (signatures, typed locals), so a private helper `Hero? FindById(int id)` returns a `HeroPatchWrapper` there. Use `var` for locals.
- A **static helper in a `partial` class** gets a generated wrapper overload: a pass-through when it only reads its arguments, a tracked copy of its body when it writes. Overload resolution picks it in tracked code.
- Anything else that receives a raw state object — a helper in a non-`partial` class, a method of another assembly, a store into a raw field — gets it through the wrapper's conversion to the raw type. That object is **marked whole and final** (it travels whole, serialized at the end of the call), and **SMPATCH002** reports the line with the fix: make the class `partial`, add a wrapper overload, declare the member on the `partial` wrapper, or mark the parameter `[PatchWhole]` to accept whole and silence the warning.
- Arguments a helper only reads are passed raw and unmarked (`PatchRead.Raw`), so lookups cost nothing.

```csharp
public static partial class HeroRules           // partial → tracked overload generated
{
    public static void Award(Hero hero, int exp) => hero.Exp += exp;
}

public void AwardExpById(int heroId, int amount)
{
    var hero = state.Heroes.FirstOrDefault(h => h.Id == heroId);   // HeroPatchWrapper in the copy
    if (hero != null) HeroRules.Award(hero, amount);                // tracked: Heroes/[i]/Exp only
}
```

**Opaque types and `[PatchAdapter]`.** A member type the generator cannot wrap — a serialized member with a non-public setter, a ref indexer, an API of its own — is a terminal: it travels whole when written, and SMPATCH001 reports it. An adapter makes its writes visible:

```csharp
[PatchAdapter(typeof(BagPatchAdapter<,>))]          // or [assembly: PatchAdapter(typeof(Bag<,>), typeof(BagPatchAdapter<,>))]
public sealed partial class Bag<TKey, TValue> where TKey : struct, Enum   // [MemoryPackable], constructors omitted
{
    [MemoryPackOrder(0)] public TValue[] Values { get; private set; }
    public ref TValue this[TKey key] => ref Values[Convert.ToInt32(key)];
}

public sealed partial class BagPatchAdapter<TKey, TValue> : PatchAdapter<Bag<TKey, TValue>>
    where TKey : struct, Enum
{
    public TValue this[TKey key]
    {
        get => Raw[key];
        set { Raw[key] = value; MarkChanged(); }     // the member travels whole, once, at the end of the call
    }
}
```

The generator completes the adapter's constructor and conversions; services write `State.Cargo[res] += 5` unchanged.

**Structural ops.** `Add` / `Insert` / `RemoveAt` / `Remove` / `Clear` and indexer assignment record individual `PatchListOp` entries on the collection node's `StructuralOps` list:

| Method | Op kind | Notes |
|--------|---------|-------|
| `Add(item)` | `Insert` | Index = `Count - 1` after the add |
| `Insert(idx, item)` | `Insert` | Sender shifts existing element children's indices forward |
| `RemoveAt(idx)` | `RemoveAt` | Sender drops element child at `idx` and shifts higher indices down |
| `Remove(item)` | `RemoveAt` | Resolved to index via `IndexOf` |
| `list[i] = value` | `Set` | Drops in-place mutations for that index (element wholesale replaced) |
| `Clear()` | `Clear` | Drops all element children and prior structural ops |
| `Sort` / `Reverse` / `AddRange` / `RemoveAll` | `FullReplace` | Falls back to packing the whole list |
| `state.Heroes = newList` | `FullReplace` | Wholesale field reassignment is also recorded as a `FullReplace` op (clears any prior ops/element children on the node first) |

All applied in submission order on the receiver via `CollectionPatchApplier.Apply<T>(...)`.

**Invariant:** list-typed patch nodes never carry a terminal `Value` — wholesale replacement is just another op in the `StructuralOps` stream. This means **assign-then-mutate in the same call works**:

```csharp
public void RegenerateMap()
{
    state.Cells = new List<byte>(totalCells);   // FullReplace op (packed empty list)
    for (int i = 0; i < totalCells; i++)
        state.Cells.Add(0);                      // chained Insert ops
    state.Cells[5] = wallValue;                  // chained Set op
}
```

The receiver applies all ops in submission order — `FullReplace` → `Insert` × N → `Set` — so client and server converge to identical lists. Earlier versions wrote a terminal `Value` on the setter and silently dropped subsequent structural ops; that's no longer possible.

**Mixed structural + element mutations** in the same call work correctly: when `RemoveAt` shifts indices, the sender automatically calls `ShiftElementChildren` on the collection node so any pending element subtree mutations end up at the correct post-removal indices.

**Scalar lists also benefit.** `PatchableList<T>` for `List<int>`, `List<byte>`, `List<string>`, etc. uses op-based recording in 0.9.0. A single `state.Cells[5] = newValue` writes one `Set` op instead of dumping the entire array — important for things like `List<byte> Cells` map data.

**Dictionaries travel per entry.** A `Dictionary<K, V>` field records changes under the entry's key (`PatchChildKind.EntryByKey`, key serialized in `PatchNode.Key`):

| Operation | Patch |
|-----------|-------|
| `state.Players[id].Gold += 5` (value has a patch wrapper) | `{id}` entry with the `Gold` field only |
| `state.Players[id] = p`, `Add`, `TryAdd` | `{id}` entry with the value as it is at the end of the call |
| `Remove(id)` | `{id}` entry, `EntryRemoved` |
| `Clear()` | a `Clear` op on the dictionary, then the entries set afterwards |
| raw `Dictionary` access (SMPATCH002), `SetDirty()`, reassigning the field | the whole dictionary, packed in key order |

Entries read but not written stay out of the patch. **Iteration order is not replicated**: the client ends up with the same entries, not the same order (an added key may take a removed key's slot on one side only). Shared logic must not depend on it (see Common Desync Causes, item 3). Desync tooling compares content: entries in a patch are sorted by key, a dictionary or hash set shipped whole is packed in key order, and `DeepStateCheck` compares the generated `{State}CanonicalHash`, which hashes dictionaries and hash sets as unordered sets. A type the hash cannot walk (non-public serialized members) is hashed through its serialized bytes; if those contain a dictionary or set, SMHASH001 asks it to implement `ICanonicalHashable`.

### Common Desync Causes

1. **Using `System.Random`** instead of `Context.Random` — different seeds
2. **Using `DateTime.Now`** instead of `Context.ServerTimeTicks` — clock difference
3. **Dictionary / HashSet iteration order** — the order is the history of inserts and removals, not the content: a server dictionary that had removals and the client's copy rebuilt from a snapshot or patch enumerate the same entries differently. Per-entry ServerPatch dictionaries diverge in order the same way. Logic that iterates them (first match, accumulation with side effects, a random draw per element, float sums) diverges. `DeepStateCheck` and deep desync compare content and do not flag order alone; logic that depends on order is still a bug. Iterate in a defined order (`OrderBy(k => k)`), or keep a list.
   The analyzer checks client-run code — Optimistic, Server (the client replays the body), CrossOptimistic, and the methods they call — for loops and queries over dictionaries / hash sets that come from state (method arguments and configs are deserialized identically on both sides and are not reported): SMORDER001 for `First` / `ElementAt` / `Take` / `ToList` / `MinBy` / floating-point `Sum`… without an `OrderBy`, SMORDER002 for a `foreach`. A loop whose result does not depend on the order (a count, an integer sum, removal by key, a lookup of a unique key) states it with `.Unordered()` (`foreach (var p in State.Players.Values.Unordered())`, no allocation); SMORDER003 then checks its body for what does depend on the order — a random draw, a floating-point accumulation, appending to a list.
4. **Floating point operations** — platform-dependent precision (see below)
5. **LINQ with unordered collections** — `FirstOrDefault` on HashSet
6. **Async methods in broadcast replay** — must complete synchronously. If a method returns `Task`, the framework logs an error if the Task is not immediately completed. Check for network calls or async subscribe in the replay path.

### Floating Point Is Not Deterministic

`float` and `double` arithmetic is **not portable** across platforms. The same expression can produce different results on:
- Server (.NET on Linux x64) vs Client (Unity IL2CPP on ARM64/iOS)
- Different CPU architectures (x86 SSE vs ARM NEON)
- Different JIT compilers (.NET RyuJIT vs Mono)
- Even different optimization levels on the same platform

**This means any `float`/`double` computation in shared logic (Optimistic/CrossOptimistic methods) can cause desyncs.**

What is safe:
- `int`, `long`, `decimal` — deterministic everywhere
- `Context.Random!.Next(int max)` — returns `int`, fully deterministic
- Storing `float` values received from `Context.ServerRandom` (Server mode replay — value is recorded, not recomputed)

What is **not** safe in shared logic:
- `float` / `double` arithmetic (`a * b + c`)
- `Math.Sin`, `Math.Sqrt`, `MathF.*` — implementation-defined precision
- `Context.Random!.NextFloat()` in Optimistic mode — the `float` division can produce different results
- Any `float` comparison (`a == b`, `a < b`) after arithmetic

### Fixed-Point Arithmetic

For deterministic math in shared logic, use a **fixed-point** library. Fixed-point types represent numbers as scaled integers — all operations reduce to integer arithmetic, which is deterministic on all platforms.

**Recommended: [CoreGame.FixedPoint](https://github.com/CoreGameIO/SharedLibs/tree/main/FixedPoint)**

`Fp` is a 64-bit fixed-point type (Q48.16 format) backed by `long`. It provides operators (`+`, `-`, `*`, `/`, `%`, comparisons), implicit conversion from `int`, and built-in serialization support for both MemoryPack and MessagePack — no raw-value workarounds needed.

| Platform | Install |
|----------|---------|
| .NET (server / Godot) | [`dotnet add package CoreGame.FixedPoint`](https://www.nuget.org/packages/CoreGame.FixedPoint) |
| Unity | UPM → Add by git URL: `https://github.com/CoreGameIO/SharedLibs.git#upm/fixedpoint` |

```csharp
using CoreGame.FixedPoint;

Fp speed = Fp.Half;                        // 0.5
Fp distance = 10 * speed;                  // 5.0, deterministic
bool hit = distance < Fp.FromInt(6);       // true, deterministic

// Conversions
Fp value = Fp.FromInt(42);
int rounded = value.RoundToInt();
Fp precise = Fp.FromDecimal(3.14m);        // exact at compile-time

// Math (all deterministic, integer-only under the hood)
Fp root  = FpMath.Sqrt(x * x + y * y);
Fp blend = FpMath.LerpClamped(a, b, t);
Fp power = FpMath.PowInt(base, 3);
Fp log   = FpMath.Log2(value);
```

**Integration with SharedMeta state:**
```csharp
// Fp is directly serializable — use it in state as-is
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class UnitState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public Fp PositionX { get; set; }
    [Key(1), MemoryPackOrder(1)] public Fp PositionY { get; set; }
    [Key(2), MemoryPackOrder(2)] public Fp Speed { get; set; }
}

// In service — arithmetic just works
public void Move(Fp dx, Fp dy)
{
    State.PositionX += dx * State.Speed;
    State.PositionY += dy * State.Speed;
}
```

**Alternatives:**
- **[FixedPointSharp](https://github.com/sschoener/FixedPointSharp)** — `fp` type (16.16 format, 32-bit), smaller range, includes trig functions
- **[FixedMath.Net](https://github.com/asik/FixedMath.Net)** — `Fix64` type (32.32 format), wider range
- **Manual scaling** — use `long` with a fixed scale factor (e.g., `× 1000`) for simple cases

**Rule of thumb:** If a value participates in Optimistic or CrossOptimistic logic and requires non-integer math, use fixed-point. Server-only logic (`ExecutionMode.Server`) can use `float` safely since only the server computes it.

### Common Pitfalls

Beyond desyncs, these are frequent mistakes when working with SharedMeta services:

**1. Static mutable state in service implementations**

Orleans grains are long-lived objects. A `static` field in your service class persists across all calls on that silo node, leaks between entities, and behaves differently across clustered nodes:

```csharp
// BAD — shared across all entities on this silo, invisible to other silos
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    static int _globalCounter = 0; // shared between all players on this node!

    public void DoSomething()
    {
        _globalCounter++; // different value on different Orleans nodes
    }
}
```

Use `State` properties for per-entity data. For truly global data, use an Orleans grain or `[MetaConfig]`.

**2. Non-deterministic collection iteration**

`Dictionary<TKey, TValue>` and `HashSet<T>` do not guarantee iteration order. If iteration order affects the result, the client and server may diverge:

```csharp
// BAD — iteration order may differ between client and server
var firstItem = state.Inventory.First(); // Dictionary<string, int>

// GOOD — sort or use a deterministic collection
var firstItem = state.Inventory.OrderBy(kv => kv.Key).First();
```

Use `List<T>`, `PatchableList<T>`, or sort before iterating.

**3. Captured closures and lambdas in shared logic**

Avoid LINQ closures that capture local variables in Optimistic methods — compiler-generated closure classes may have different memory layouts, and any `float` arithmetic inside them is non-deterministic:

```csharp
// Risky in Optimistic mode — closure captures 'threshold'
float threshold = CalculateThreshold(); // float!
var items = state.Items.Where(i => i.Value > threshold).ToList();
```

**4. DateTime.Now / DateTime.UtcNow in shared logic**

Client and server clocks differ. Use `Context.ServerTimeTicks` instead:

```csharp
// BAD — different on client and server
var elapsed = DateTime.UtcNow - state.LastActionTime;

// GOOD — synchronized server time
var elapsed = Context.ServerTimeTicks - state.LastActionTicks;
```

Client UI (countdowns, progress bars) reads the same clock from `MetaClient.ServerTimeTicks`.

**5. Forgetting `partial` on state and implementation classes**

Both MemoryPack and the SharedMeta source generator require `partial`. If you forget it, you'll get cryptic compilation errors about missing generated members:

```csharp
// BAD — won't compile (MemoryPack and SharedMeta generators need partial)
[MemoryPackable(GenerateType.VersionTolerant)] public class GameState : ISharedState { }

// GOOD
[MemoryPackable(GenerateType.VersionTolerant)] public partial class GameState : ISharedState { }
```

---

## 20. Code Generation Reference

The source generator (`SharedMeta.Generator`) scans assemblies for attributes and generates the files below. Per-type file names are prefixed with the type's namespace (`MyGame.Shared.IShopDispatcher.g.cs`), so same-named types in different namespaces never collide.

| Input | Output | Description |
|-------|--------|-------------|
| `[MetaService]` interface | `I{Svc}Dispatcher.g.cs` | Server-side method routing (switch on `GameMethodIds`), plus `I{Svc}SignalDispatcher` when the service has Signal methods |
| `[MetaService]` interface | `{Svc}ApiClient.g.cs` | Typed client: `{Method}Async` per mode, `{Method}Sync`, `{Method}Signal`, replay events. Query methods have no member here |
| `[MetaService]` interface | `{Svc}QueryApi.g.cs` | `{Svc}QueryApi` / `{Svc}EntityQueryApi` for `Mode = Query` methods (no subscription) |
| `[MetaService]` interface | `{Svc}ServerApi.g.cs` | `grainFactory.GetServerApi<I{Svc}>(entityId)` — call meta methods from server code (excludes Query / LocalQuery / Signal) |
| `[MetaService]` interface | `{Svc}ServiceExtensions.g.cs` | `MetaServiceConfig` registration, method-id set, foreign-service replay dispatcher |
| `[MetaService]` set (per assembly) | `GameServiceDiscovery.g.cs` | `GameMethodIds`, `ClientSignature`, `ServerSignature` |
| `[MetaService]` set (per assembly) | `MetaClientExtensions.g.cs` | `RegisterAllServices()`, `Get{Svc}Async()`, `TryGet{Svc}()`, `MetaRefs` |
| `[MetaServiceContract]` interface | `I{Contract}ServerApi.g.cs` | Awaitable mirror for calling a service through its contract |
| `[MetaServiceImpl]` class | `{Impl}.Context.g.cs` | Context injection: `State`, `{Name}` configs, `{Name}Random`, dependency accessors |
| `[MetaServiceImpl]` with dependencies | `{Ns}_{Dep}_EntityCallerHelpers.g.cs` | `I{Dep}EntityCaller` + Recorder / Replayer / LocalEntityCaller / SiblingCaller for cross-entity calls |
| `[MetaServiceImpl]` on a patch-tracked state | `{Impl}_PatchTracked.g.cs` | Copy of the impl whose `State` is the patch wrapper (ServerPatch, force-patch, deep desync) |
| `[MetaServiceImpl]` with Query / LocalQuery methods | `{Impl}.ReadOnlyChecks.g.cs` | `#error` per read-only contract violation (only emitted when there is one) |
| `[MetaServiceImpl]` for a `[ServerMetaService]` interface | `{Impl}.DeclarationError.g.cs` | `#error`: the two attributes exclude each other |
| `[ServerMetaService]` interface | `{Svc}Recorder.g.cs`, `{Svc}Replayer.g.cs` | Server records bridge results, client replays them |
| `[StatelessMetaService]` + impl | `{Impl}.Context.g.cs`, `I{Svc}StatelessClientExtensions.g.cs`, `GeneratedStatelessConfigVersionSource.g.cs` | Typed `Config`, `client.Get{Svc}Async()`, server-side version source |
| `ISharedState` class (directly or via a base class) | `{State}Patch.g.cs`, `{State}PatchSchema.g.cs` | `{State}PatchWrapper` / `{State}PatchApplier` for ServerPatch and deep desync; schema for desync rendering |
| `[Tracked]` field | `ChangeTracking.g.cs` | Tracked properties, `TrackingProperty` enum, `Tracked{Type}` subscriptions (client-only) |
| Server project referencing a shared assembly | `ServerMetaConfiguration.g.cs`, `{Svc}ServerApi.g.cs` | `Generated{State}MetaProvider`, `ConfigureMeta()`, config sources and catalog |
| Compilation (per assembly) | `DesyncFormatters.g.cs` | `MetaDescribe` overloads so desync messages print member values |
| Compilation with MessagePack resolvers | `GeneratedMetaMessagePackConfiguration.g.cs` | Composite resolver over every referenced generated resolver |
| Server project referencing `[assembly: MetaCallTapProvider]` (e.g. `SharedMeta.Inspector`) | `MetaMethodDescriptors.g.cs` + call-tap wrappers in `ServerMetaConfiguration.g.cs` | `GeneratedMetaMethodDescriptors` (method table, argument/result codecs on wire types) and `DispatchCall` / `DispatchSignal` / init wrapped in `IMetaCallTap`. Without the marker the output is byte-for-byte unchanged |

**Build diagnostics.** Misconfigurations that the generator can see fail the build rather than the first call. The `SHMETA_*` ids are proper diagnostics (suppressible with `#pragma`); the rest arrive as `#error` (CS1029) inside the generated file that names the problem:

| Id | Raised when |
|----|-------------|
| `SHMETA_OPT_GLOBAL` | `Optimistic` / `CrossOptimistic` method (including no `Mode`) on an `[EntityScope(Global)]` service that declares a config — opt out with `AllowOptimisticOnGlobal = true` |
| `SHMETA_DSC_MODE` | `DeepStateCheck` on a method whose effective mode is not `Optimistic` |
| `SHMETA_IDEMPOTENT_MODE` | `Idempotent = true` on a method that is not `Optimistic` or `CrossOptimistic` |
| `SHMETA_IMPL_IN_SERVER` (warning) | `[MetaServiceImpl]` / `[StatelessMetaServiceImpl]` in the server project itself: the server hosts the services of the assemblies it references, so it would be missing at run time |
| `#error` | read-only contract violations, misdeclared `[Tracked]` fields, `Sync` on non-Optimistic methods, `SkipServerOnFalse` on void / non-Optimistic methods, value-returning Notification, LocalQuery returning a `Task`, missing transformer configs, an `Authorized` state with no `IsAuthorized` or with several, and similar |

### Dispatcher Pattern (generated)

```csharp
// Generated switch-based routing (no reflection). Methods are addressed by a ushort id
// from the generated GameMethodIds table — no service/method name strings on the wire.
protected override ValueTask<DispatchResult> DispatchCall(ushort methodId, ReadOnlyMemory<byte> payload)
{
    return methodId switch
    {
        GameMethodIds.ICardGameService_PlayCard_v0 => ICardGameServiceDispatcher.Dispatch(GetCardGameService(), methodId, payload, Context.Serializer),
        GameMethodIds.IProfileService_SetName_v0   => IProfileServiceDispatcher.Dispatch(GetProfileService(), methodId, payload, Context.Serializer),
        // ...one case per (service, method alias, version)
        _ => throw new InvalidOperationException($"Unknown method id: {methodId}")
    };
}
```

### Signature Negotiation (0.22.0+, redesigned in 0.24.0)

The generator emits a `MetaClientSignature` constant containing every `[MetaMethod]` the client knows about. On `SessionConnect` the client sends just its `ClientSignatureHash` (8 bytes). The server side:

1. Looks up the hash in its silo-local cache. **Known + same `ServerSignatureHash` as client's cached entry** → ships back a `ClientSignatureAnnotated` (verdict + id-translation array) directly on the SessionConnect response. **Unknown OR server redeployed** → returns `NeedsSignatureRegistration = true`, prompting the client to follow up with `RegisterClientSignatureRequest` carrying the full signature; server computes the annotation, persists the signature, returns the annotation on the phase-2 response. Phase 2 is accepted only on the connection whose SessionConnect succeeded, with its own `SessionId`. The server recomputes `MetaClientSignature.ComputeHash()` (SHA-256 of the canonical content, first 8 bytes) and refuses a signature whose hash does not follow from its content, repeats a method id, or exceeds the size limits — the registry is cluster-wide and keyed by hash, so otherwise the first registrant of a build's hash would decide its method table for everyone.
2. The annotation lives on the silo-local cache for the lifetime of the silo; the underlying signature is persisted in `IClientSignatureGrain` keyed by hash and survives silo restarts.

**Client wiring is automatic (0.24.0+).** The generator publishes the assembly's `GameServiceDiscoveryBase.ClientSignature` into `ClientSignatureDefault.Value` — from the generated `RegisterAllServices()` (primary path, works on Unity) and, on net5+, additionally from a module initializer. The client resolves that default at connect time when `MetaClientOptions.ClientSignature` is left null — so a normal client needs **no** manual wiring (just call `RegisterAllServices()` before connecting, as usual). Set `MetaClientOptions.ClientSignature` explicitly only to pin one signature when several signature-bearing assemblies are loaded (last writer otherwise wins). To force legacy opt-out (Hash=0, no negotiation) set `MetaClientOptions.DisableClientSignatureNegotiation = true` — but note 0.24.0 servers reject Hash=0 on RPC dispatch, so opt-out only works against a pre-0.24 server.

**`ClientSignatureAnnotated` wire shape:**
```csharp
public partial class ClientSignatureAnnotated
{
    public ulong ClientSignatureHash;
    public ulong ServerSignatureHash;
    public ushort[] ServerToClient;        // index = serverMethodId, value = clientMethodId
    public MethodStatus[] Statuses;        // index = clientMethodId
}

public enum MethodStatus : byte { Ok, ForceServerPatch, Rejected }
```

**Client-side cache** — `IServerAnnotationCache` (in-memory default; Unity `PlayerPrefsServerAnnotationCache` for persistence across app launches). Cache key = `clientHash`; invalidation when the `ServerSignatureHash` returned on a fresh connect diverges from the cached entry's stored hash.

**What goes into the signature hashes:**
- `MetaClientSignature.SignatureHash` = the first 8 bytes of SHA-256 over the sorted `{ServiceName}.{MethodAlias}@{Version}#{ArgHash}` entries and the state types. The server computes it again from what the client registers.
- `MetaServerSignature.SignatureHash` = FNV-1a over the same entries, plus per-method server-only fields (`MinCompatibleVersion`, `GenerateClientApi`, `ConfigTypeFullNames`, `PatchTrackingAvailable`) and `[MetaConfigStructureBoundary]` declarations.

**What the per-method `Statuses[clientId]` verdict can be:**
- `Ok` (default) — the client's `Version` exactly matches a version the server still declares; call proceeds normally on the wire.
- `ForceServerPatch` — the client's `Version` isn't declared on the server but falls back to a higher arg-compatible body at/above `MinCompatibleVersion`, **and the service can produce a patch** (`PatchTrackingAvailable`); the client's local body would diverge, so it downgrades to ServerPatch (server runs the authoritative body, ships a diff). Self-clears once the client ships at the declared version. For a fallback that is `GenerateClientApi = false` / `Notification` only the broadcast direction applies: the client gets patches instead of replaying, and a call from it is still refused.
- `Rejected` — method missing on the server, an exact version flagged `GenerateClientApi = false` (its broadcasts still map and replay), no arg-compatible body (`ArgHash` mismatch), the client's `Version` is below the fallback entry's `MinCompatibleVersion`, **or** the fallback would force ServerPatch but the service opted out of patch tracking (`[MetaService(PatchTracking = false)]` → `PatchTrackingAvailable = false`, no copy, can't ship a diff). Client gate throws `IncompatibleFeatureException` locally without going to the wire. (Config-boundary force-patch on a patch-tracking-disabled service rejects at *subscribe* instead — `EntityGrain` throws `IncompatibleFeatureException` with a `FeatureRequirement` before any state mutation.)

**Tracing the handshake:** both sides log INFO entries at every phase transition. Run client + server with logging enabled to verify they understand each other:
```
# server-side
Handshake[playerX] phase-1 HIT: clientHash=0x..., serverHash=0x..., annotation: 47 methods (0 rejected, 0 force-patch)
Handshake[playerX] phase-1 MISS: clientHash=0x... unknown, serverHash=0x...; needs phase-2 registration
Handshake[playerX] phase-2 REGISTER: clientHash=0x... (47 methods) -> serverHash=0x..., annotation: 0 rejected, 0 force-patch, 3 server-only

# client-side
[ClientDispatcher] Handshake phase-1 HIT: clientHash=0x..., serverHash=0x..., annotation: ...
[ClientDispatcher] Handshake phase-1 MISS: ...; sending phase-2 RegisterClientSignature
[ClientDispatcher] Handshake phase-2 REGISTERED: clientHash=0x... (47 methods) -> serverHash=0x..., annotation: ...
```

### Method Version (`MetaMethod.Version`)

The `Version` property on `[MetaMethod]` is part of the method's identity: each `(alias, version)` pair gets its own `GameMethodIds` entry, and the call carries only that `ushort MethodId`. Use it for gradual rollout when you need to support old and new clients simultaneously:

```csharp
[MetaMethod(Mode = ExecutionMode.Optimistic, Version = 0)]
bool PlayCard(Card card);

// New version with additional parameter
[MetaMethod(Mode = ExecutionMode.Optimistic, Version = 1, Alias = "PlayCard")]
bool PlayCardV2(Card card, bool autoDefend);
```

Each version is a separate dispatcher case, so the server routes an old client's id to the old body. Combined with signature negotiation, this allows controlled API evolution:

1. **Signature negotiation** catches accidental breaking changes at connection time
2. **Method versions** enable intentional coexistence of old and new method signatures

#### Changing a body without changing its arguments

To fix or change what a method does while old clients stay connected, replace the body and raise `Version`; do **not** keep the old version declared:

```csharp
// was: [MetaMethod(Mode = ExecutionMode.Server)]   (Version 0)
[MetaMethod(Mode = ExecutionMode.Server, Version = 1)]
int ClaimReward(string rewardId);   // same arguments, new body
```

A client still at version 0 finds no exact match, falls back to version 1 (same `ArgHash`, at/above `MinCompatibleVersion`) and gets `ForceServerPatch`: the server runs the new body and sends that client a diff instead of a replay. Keeping version 0 declared would give the old client `Ok`, and it would replay its old body.

| Mode | Raise `Version` when the body changes? |
|---|---|
| `Optimistic` / `Server` / `CrossOptimistic` | Yes — the client runs the body locally or replays it |
| `Notification`, any mode with `GenerateClientApi = false` | Yes — subscribers replay its broadcasts; an old client gets patches, and still cannot call it |
| `ServerPatch` / `ServerReplace` | No — clients only apply the diff / snapshot |
| `Query` / `Signal` | No — nothing is replayed |

- Arguments must stay the same; a different `ArgHash` rejects the old client. To change arguments, declare a new version next to the old one (example above).
- The service needs patch tracking (the default); with `[MetaService(PatchTracking = false)]` the old client is rejected instead.
- `MinCompatibleVersion = N` on the new version rejects clients below `N` instead of patching them.
- Code naming the id (`GameMethodIds.IFoo_ClaimReward_v0`, e.g. in `SetMode`) must move to `_v1`.
- When a `CrossOptimistic` method A calls a versioned method B on another entity, raise A's `Version` too: an old client runs B's old body inside A, and the caller is excluded from B's broadcast. With A force-patched, the client sends A as a plain call and receives B's patch.
- A change of config structure, not of code, is covered by `[MetaConfigStructureBoundary]` on the config instead.

### Several Service Assemblies (`[MetaMethodIdRange]`)

Method ids are compile-time constants inside each assembly that declares `[MetaService]` interfaces. A process that loads two such assemblies (a server hosting `Auth.Shared` and `Gameplay.Shared`, a client using both, or a shared assembly that references another) needs them to number methods in disjoint ranges:

```csharp
// Gameplay.Shared/AssemblyInfo.cs — Auth.Shared keeps the default range from 0
[assembly: SharedMeta.Core.MetaMethodIdRange(1000)]
```

- Without the attribute an assembly numbers from 0, so a single service assembly needs nothing.
- Any build that sees two overlapping ranges fails with `SHMETA_ID_RANGE`; a range running past `0xFFFE` fails with `SHMETA_ID_OVERFLOW`. Each service assembly records its range in a generated `[assembly: MetaServiceAssembly(...)]`, which is what referencing builds check.
- Each service assembly needs its own interface namespaces: `GameMethodIds`, `GameServiceDiscoveryBase` and the client aggregates are generated per interface namespace, so two assemblies declaring `[MetaService]` interfaces in the same namespace fail with `SHMETA_SERVICE_NS`.
- A service in one assembly may bind a state declared in another (`Gameplay.Shared` adding a service over `Auth.Shared`'s state); each method keeps its own assembly's id.
- The server registers `MetaServerSignature.Merge(...)` over every referenced service assembly; on the client each assembly adds its signature to `ClientSignatureDefault` and the default is their merge (`MetaClientSignature.Merge` for an explicit `MetaClientOptions.ClientSignature`).
- Ranges may move or grow between releases. The handshake matches client and server methods by `(service, alias, version)`, never by number; the start is folded into the signature hashes, so a moved range re-registers once.
- Server-side tables indexed by method id are sized by `MetaServerSignature.MethodIdCapacity` (highest id + 1), not `Methods.Count`.

### `[GeneratedFromMetaMethod]` — IDE-tool linkback (0.16.0+)

Every method emitted as a mirror of a `[MetaMethod]` is stamped with `[GeneratedFromMetaMethod(typeof(IFoo), "Bar")]`. The attribute appears on:

* `*ApiClient.{Name}Async` / `{Name}Sync` / `{Name}Signal`
* `*EntityQueryApi.{Name}Async`
* `{Service}ServerApi.{Name}Async`
* `{I}EntityCaller.{Name}Async` (the cross-entity caller interface)
* `{Service}EntityRecorder.{Name}Async`, `{Service}EntityReplayer.{Name}Async`, `{Service}LocalEntityCaller.{Name}Async`, `{Service}SiblingCaller.{Name}Async` (its runtime implementations)
* the synchronous `{Name}` of a Notification on all of the cross-entity surfaces above and on `{Service}ServerApi`

It captures `(ServiceInterface : Type, MethodName : string)` — a `typeof()` reference rather than a string FQN, so it follows refactor-rename of the interface type.

```csharp
[global::SharedMeta.Core.GeneratedFromMetaMethod(typeof(global::CardGame.Shared.ICardGameService), "RegisterPlayer")]
public Task RegisterPlayerAsync(string playerName, string profileEntityId) { ... }
```

**Tooling that consumes this attribute:**

* **Rider plugin** at [`SharedLibs/RiderPlugin`](https://github.com/CoreGameIO/SharedLibs/tree/main/RiderPlugin) — extends Find Usages and Go to Declaration so a single action covers the user-authored `[MetaMethod]` and every generated counterpart. See the project README for install instructions.

The runtime ignores the attribute. It is purely a marker for downstream tooling.

---

## 21. Attribute Reference

| Attribute | Target | Description |
|-----------|--------|-------------|
| `[MetaService]` | Interface | Marks shared service for code generation |
| `[MetaMethod]` | Method | Configures execution mode, alias, versioning (see properties below). Read through the compiler, so `using static SharedMeta.Core.ExecutionMode;` and named constants work |
| `[MetaServiceImpl(typeof(IService), typeof(TState), params Type[] deps)]` | Class | Marks service implementation for context injection; `deps` declares cross-entity / sibling / bridge / stateless dependencies. `DeepDesync = true` forces the patch-tracked copy. The class may have any name and namespace, but must be in the same assembly as its interface (client code for the interface is generated there) |
| `[MetaServiceContract]` | Interface | Contract a service may inherit; generates `I{Contract}ServerApi` so server code can call any implementing service through it. Inherited contract methods get `[MetaMethod]` on the impl class |
| `[EntityScope(EntityScope.X)]` | Class (state) | `Private` (default), `Shared` or `Global` — governs config pinning and who may join (§3) |
| `[NamedRandom("Name")]` | Class (state) | Independent deterministic random stream, exposed as `{Name}Random` (§5). `Seed = "..."` pins a fixed seed |
| `[MetaConfigStructureBoundary("M.m", Reason = ...)]` | Class (config) | Clients whose resolved config is below `M.m` are forced to ServerPatch for services bound to this config |
| `[MetaInit]` | Method | State initialization/migration. One- or two-arg form: `Init(int version)` or `Init(int version, int target)` |
| `[MetaStateVersion(N, "M.m", typeof(TConfig))]` | Class (state) | Schema migration breakpoint — schema N requires `TConfig >= M.m`. Multiple per state form an AND gate. (0.19.0+) |
| `[NoMigrate]` | Method | Skip lazy migration; pin each gated config to its schema-floor branch. (0.19.0+) |
| `[MinStateVersion(N)]` | Method | The method never runs below schema N; refused when the entity cannot be migrated that far. (0.19.0+; a guarantee since 0.57.0) |
| `[MetaConfig]` | Class | Marks a class as static game configuration |
| `[ServiceConfig(typeof(TConfig), "Name")]` | Interface | Independently-versioned config, repeatable, all symmetric (no privileged "primary") — resolves synchronously in every execution mode; the only way to bind a config. (0.33.0+) |
| `[MetaConfigVersion(Client = …, Config = …)]` | Class (config) | Per-client config branch routing rule. Pattern grammar: literal / `x` capture / `N+` range / `*` wildcard. Multiple per class. (0.19.0+) |
| `[SharedState]` | Class | Optional readability marker; no effect on generation or runtime — state classes are recognized by `ISharedState` |
| `[Tracked]` | Field | Push-based change tracking property for UI binding (client-only) |
| `[Trigger]` | Method | Auto-execute after condition on another method |
| `[MetaMethod(ReplayEvents = ...)]` | Method | Client-side UI events around an incoming broadcast: `On{Method}_Replaying` (before local state changes) / `On{Method}_Replayed` (after). Opt-in; default `None`. (0.41.0+) |
| `[MetaMethod(Metrics = ...)]` / `[MetaService(Metrics = ...)]` | Method / Interface | Own metric series for the method (`MetaMetrics.On` / `Off`); others fold into `method="_other"`. Host `MetaTelemetryOptions` decides the default. Not in any signature hash. (0.47.0+) |
| `[RequirePermission]` | Method / Interface | Account-level entitlement required to call (server-enforced). (0.42.0+) |
| `[DeclaredPermissions]` | Assembly | Permission names this game recognizes; validates `[RequirePermission]`. (0.42.0+) |
| `[ServerMetaService]` | Interface | Server-only service (generates replayer) |
| `[StatelessMetaService(typeof(TConfig))]` | Interface | No-entity service resolving only a linked `[MetaConfig]`. (0.33.0+) |
| `[StatelessMetaServiceImpl(typeof(IThing))]` | Class | Impl for `[StatelessMetaService]` — injects only a typed `Config` property. (0.33.0+) |
| `[Transformer]` | Class | Register argument transformer |
| `[Transform]` | Parameter | Explicit transformer for parameter |
| `[SkipTransform]` | Parameter | Disable auto-transformation |
| `[ResultComparer]` | Class | Optional marker on an `IMetaResultComparer<T>` (auto-discovered without it): `NoAutoRegister`, `Priority` |
| `[MetaSerializer]` | Assembly | Serializer type configuration |
| `[MetaMethodIdRange(start)]` | Assembly | First method id of this service assembly; needed only when one process loads several service assemblies (§20) |
| `[MetaServiceAssembly]` | Assembly | Generated on every service assembly (id range, discovery and interface namespaces) — not applied by hand |
| `[SharedMetaCompatibilityOptions(Enabled = false)]` | Assembly | Drop the signature-negotiation surface (client signature, capability gates) from generated code |
| `[SharedMetaDiagnosticsOptions(DesyncValues = ...)]` | Assembly | Detail level of generated desync value dumps (`MetaDescribe`) |
| `[MetaCallTapProvider]` | Assembly | Marks an `IMetaCallTap` implementation (e.g. `SharedMeta.Inspector`); referencing it makes the server generator wrap dispatch with the tap |
| `[MemoryPackable]` | Class | MemoryPack transport serialization |
| `[MessagePackObject]` | Class | MessagePack transport serialization |
| `[MemoryPackOrder(n)]` | Property | MemoryPack field ordering for version tolerance |
| `[Key(n)]` | Property | MessagePack field ordering for version tolerance |

### MetaMethod Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | ExecutionMode | Optimistic | Execution strategy. A method without `Mode` runs Optimistic on both sides |
| `AllowOptimisticOnGlobal` | bool | false | Permit `Optimistic` / `CrossOptimistic` on an `[EntityScope(Global)]` service that declares a config (otherwise build error `SHMETA_OPT_GLOBAL`). Only for bodies that do not read config |
| `Alias` | string | method name | RPC method identifier |
| `Version` | int | 0 | Method version (§20) |
| `MinCompatibleVersion` | int | 0 | Lowest client version still served; below it the method is rejected instead of force-patched |
| `GenerateClientApi` | bool | true | Generate API client method. When `false`: client API not generated **and** the server rejects forged client RPCs to this method (cross-entity / sibling calls still work). |
| `SkipServerOnFalse` | bool | false | Skip the server call when the local Optimistic run returns false/default. Optimistic only |
| `ForcePersist` | bool | false | Always persist after execution |
| `Sync` | SyncApi | None (`OnlySync` for LocalQuery) | `Generate` / `OnlySync` emit `{Method}Sync()`. Optimistic / LocalQuery only |
| `SyncPolicy` | SyncPolicy | Throw | What `{Method}Sync` does when the mode was overridden away from Optimistic: `Throw`, `Warn`, `Silent`. A server-forced ServerPatch always throws |
| `DeepStateCheck` | SnapshotTiming | None | Compare client/server state snapshots `Before` / `After` / `Both` the call. Optimistic only (`SHMETA_DSC_MODE`) |
| `ReplayEvents` | ReplayEvents | None | Client UI events around an incoming broadcast (§17) |
| `Metrics` | MetaMetrics | Default | Own metric series (`On`) or folded into `_other` (`Off`) |
| `Idempotent` | bool | service's | Entity applies each call at most once, even when resent after a lost session (§12). `Optimistic` and `CrossOptimistic` only (`SHMETA_IDEMPOTENT_MODE`) |
| `OpenAccess` | bool | false | Bypass EntityAccessPolicy for query methods |
| `Query` / `Signal` | bool | false | Obsolete — use `Mode = ExecutionMode.Query` / `Signal` |

### MetaService Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `StateType` | Type | required | State class type |
| `AccessPolicy` | EntityAccessPolicy | Open | Subscribe access control |
| `PatchTracking` | bool | true | Generate the patch-tracked copy when the service can be force-patched; `false` rejects force-patched clients instead |
| `Metrics` | MetaMetrics | Default | Service-wide default for `[MetaMethod(Metrics)]` |
| `Idempotent` | bool | false | Service-wide default for `[MetaMethod(Idempotent)]`; applies to `Optimistic` and `CrossOptimistic` methods |

---

## 22. Testing

### In-Process Testing

`InProcessServer` (package `CoreGame.SharedMeta.Debug`) puts the client and the silo into one process: the full pipeline (client → session → entity → provider) without a network. The test project references the server project as well: `ConfigureMeta()` is generated there. The silo is an ordinary host with memory storage; share one between the tests of a run:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Hosting;
using SharedMeta.Core;
using SharedMeta.Debug.InProcess;
using SharedMeta.Serialization.MemoryPack;
using SharedMeta.Server.Core.Transport;
using Xunit;
using MyGame.Shared.Server;   // generated ConfigureMeta()

public sealed class GameServer : IAsyncLifetime
{
    private IHost _host = null!;
    public InProcessServer Connections { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseOrleans(silo => silo
                .UseLocalhostClustering()               // ports 11111 / 30000: pass others when test processes run side by side
                .AddMemoryGrainStorage("Default")
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());
                    services.ConfigureMeta();           // the same registrations as in production
                }))
            .Build();
        await _host.StartAsync();
        Connections = new InProcessServer(_host.Services.GetRequiredService<IMetaConnectionHandlerFactory>());
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }
}
```

The client is the production `MetaClient` over an in-process connection:

```csharp
using SharedMeta.Client;
using SharedMeta.Serialization.MemoryPack;
using Xunit;
using MyGame.Shared;
using MyGame.Shared.Client;   // generated API clients, RegisterAllServices()

public class CounterTests(GameServer server) : IClassFixture<GameServer>
{
    private async Task<MetaClient> ConnectAsync(string playerId)
    {
        var client = new MetaClient(server.Connections.CreateConnection(), new MemoryPackMetaSerializer(),
            new MetaClientOptions
            {
                PlayerId = playerId,
                ClientSignature = MyGame.Shared.GameServiceDiscoveryBase.ClientSignature,
                ImmediateMode = true,   // no game loop: broadcasts are applied on arrival
            });
        client.Resolver.RegisterAllServices();
        await client.ConnectAsync();
        return client;
    }

    [Fact]
    public async Task AddValue_ChangesTheSum()
    {
        await using var client = await ConnectAsync("player1");
        var entityId = Guid.NewGuid().ToString();   // the silo is shared: a new entity per test

        var api = await client.Resolver.GetServiceAsync<CounterServiceApiClient>(entityId);
        await api.AddValueAsync(10, 1);

        Assert.Equal(10, client.Resolver.GetState<CounterState>(entityId).Sum);
    }
}
```

**Desyncs.** Pass your own `IDesyncDiagnostics` in `MetaClientOptions.Diagnostics`, collect what it is told and assert at the end of the test that nothing came (see [Desync Diagnostics](#19-desync-diagnostics--common-pitfalls)).

**Several clients** share one `InProcessServer`. A broadcast reaches the other clients after the caller's `await` has returned, so wait for the state instead of reading it at once:

```csharp
await using var first = await ConnectAsync("player1");
await using var second = await ConnectAsync("player2");
// both open the same entityId; first changes it; then poll second.Resolver.GetState<...>(entityId) with a timeout
```

`InProcessServer.ForceDisconnectAsync(connectionId)` and `FailureSettings` drop connections and packets, for reconnect tests.

### Orleans TestCluster

`Orleans.TestingHost.TestCluster` is for several silos, deactivation and restarts of a silo. Its silo is configured with the same calls (memory storage, serializer, `ConfigureMeta()`) in an `ISiloConfigurator`. The cluster does not hand out the silo's services, so a test client needs a handler factory built outside of it: see `TestClusterFixture.CreateHandlerFactory` and `TestClientSetup` in `tests/SharedMeta.IntegrationTests/Infrastructure/`, which are helpers of this repository, not part of the packages.

### Mux Transport — High-Fanout Stress Tests (0.22.0+)

`SharedMeta.Debug.Mux` is a debug-only transport that lets one physical SignalR socket carry **N logical client sessions** identified by a per-session tag. Use it when you want to drive thousands of simulated players from a single client process without exhausting socket / thread-pool resources.

**Server side** — map the hub alongside the regular `/meta`:

```csharp
using SharedMeta.Debug.Mux;

var app = builder.Build();
app.MapHub<MetaHub>("/meta");           // production / real clients
app.MapMetaMuxHub("/meta-mux");          // stress-test transport, opt-in
```

`MuxHub` reuses your existing `IMetaConnectionHandlerFactory` — every tag gets its own `IMetaConnectionHandler` keyed in `HubCallerContext.Items`, so all server-side machinery (sessions, capability negotiation, broadcasts, persistence) works exactly the way it does for a regular per-connection client.

**Client side** — build a channel pool once, hand each simulator a logical connection:

```csharp
using SharedMeta.Debug.Mux;

// 10 physical SignalR sockets shared across 1000 simulators (100 sessions/socket).
var channels = new MuxChannel[10];
for (int i = 0; i < channels.Length; i++)
    channels[i] = new MuxChannel("http://localhost:5050/meta-mux");
await Task.WhenAll(channels.Select(c => c.StartAsync()));

for (int player = 0; player < 1000; player++)
{
    IConnection connection = channels[player % channels.Length].CreateConnection(tag: player);
    var client = new MetaClient(connection, new MemoryPackMetaSerializer(), new MetaClientOptions
    {
        PlayerId = $"player-{player}",
        ClientAppVersion = "1.0.0",
    });
    // ... usual MetaClient flow ...
}
```

`MuxConnection` implements `IConnection`, so generated `*ApiClient`, dispatcher, replay, and capability gates work without changes.

**Trade-offs:**
- One physical socket = shared head-of-line behavior. SignalR's protocol serializes frames on the wire; per-tag frames interleave but don't parallelize beyond what SignalR can chunk.
- Capability handshake runs per tag, so the registry sees the same `ClientSignatureHash` from many sessions — cheap.
- Disconnect tears down all tags riding the channel; `GracefulDisconnect(tag)` removes a single session without affecting siblings.
- `SetDebugOptions` / `SendDesyncReport` are intentionally not bridged — use the regular `/meta` hub when you need deep-desync tracing.

**When to use:** load-testing the server's throughput and broadcast fan-out machinery without paying the socket cost of "one WebSocket per simulator." Reference: `examples/ClanWars/ClanWars.Client.Common/StressTestRunner.cs` — pass `--mux-channels 10` to fan 1000 players across 10 sockets.

### Observability (0.23.0+)

SharedMeta instruments the server-side hot paths with built-in `System.Diagnostics.Metrics` meters and `ActivitySource` traces. **No OpenTelemetry NuGet dependency in the framework packages** — hosts opt-in by subscribing to the static `Meter` and `ActivitySource` instances:

| Source | Where defined | What it produces |
|---|---|---|
| `SharedMeta` (Meter + ActivitySource) | `SharedMeta.Server.Core.Telemetry.SharedMetaMeters` / `.SharedMetaActivities` | Server-side instruments: RPC duration, broadcast fan-out, persistence, cross-entity, grain lifecycle, force-patch, sessions |
| `SharedMeta.Client` (Meter + ActivitySource) | `SharedMeta.Client.Telemetry.SharedMetaClientMeters` / `.SharedMetaClientActivities` | Client-side instruments: RPC round-trip, replay duration, connection state transitions, desync detection, config cache |

#### Server-side wire-up (host)

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(serviceName: "MyGame.Server", serviceVersion: "1.0.0"))
    .WithMetrics(m => m
        .AddMeter(SharedMeta.Server.Core.Telemetry.SharedMetaMeters.MeterName)
        .AddRuntimeInstrumentation()        // .NET GC, ThreadPool, JIT, exceptions
        .AddPrometheusExporter())           // scrape endpoint at /metrics
    .WithTracing(t => t
        .AddSource(SharedMeta.Server.Core.Telemetry.SharedMetaActivities.SourceName)
        .AddOtlpExporter());                 // or AddJaegerExporter, AddConsoleExporter, etc.

var app = builder.Build();
app.MapPrometheusScrapingEndpoint();        // GET http://server/metrics
```

NuGets required (host project only, NOT the SharedMeta packages): `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Instrumentation.Runtime`, `OpenTelemetry.Exporter.Prometheus.AspNetCore` (or `OpenTelemetry.Exporter.OpenTelemetryProtocol`).

Reference: `examples/ClanWars/ClanWars.Server/Program.cs`.

#### Client-side wire-up (.NET client host)

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m
        .AddMeter(SharedMeta.Client.Telemetry.SharedMetaClientMeters.MeterName)
        .AddRuntimeInstrumentation()
        .AddOtlpExporter());
```

On Unity hosts the same `Meter` / `ActivitySource` is reachable via `MeterListener` / `ActivityListener` directly — OpenTelemetry SDK is optional. If you don't subscribe at all, every instrumented call is a single volatile-flag check with no allocation.

#### Metric catalog (server-side `SharedMeta` meter)

| Metric | Type | Tags | Notes |
|---|---|---|---|
| `sharedmeta.session.connect.duration` | Histogram (ms) | `result` | Handshake including version-gate + signature lookup. `result = success | success_rebind | rejected | error`: `error` is a server fault, `rejected` a client turned away |
| `sharedmeta.session.active` | UpDownCounter | — | Currently connected sessions |
| `sharedmeta.session.terminated.count` | Counter | `reason` | Disconnects grouped by reason. A client lost on HTTP polling is `inactivity_timeout`, on SignalR `transport_drop`; `server_close` is a server shutdown |
| `sharedmeta.entity.subscribe.duration` | Histogram (ms) | `state_type`, `result` | Includes grain activation when cold |
| `sharedmeta.entity.subscribe.count` | Counter | `state_type` | Subscribe events |
| `sharedmeta.entity.subscribers.active` | UpDownCounter | `state_type` | Currently subscribed player-entity pairs |
| `sharedmeta.entity.rpc.duration` | Histogram (ms) | `service`, `method`, `mode`, `result`, `error_kind` | Per-method server processing. A call refused by `[RequirePermission]` has `error_kind = permission_denied` |
| `sharedmeta.entity.rpc.request_bytes` / `response_bytes` | Histogram (bytes) | `service`, `method` | Payload sizes |
| `sharedmeta.entity.query.duration` | Histogram (ms) | `service`, `method`, `result` | Query methods |
| `sharedmeta.entity.signal.count` | Counter | `service`, `method`, `result` | Signal methods |
| `sharedmeta.server.rpc.total_duration` | Histogram (ms) | `service`, `method`, `result`, `error_kind` | Transport entry → response; diff with `entity.rpc.duration` = queue + hops |
| `sharedmeta.compat.method_rejected.count` | Counter | `service`, `method`, `reason` | RPC, Query and Signal calls refused because the client may not call that method that way |
| `sharedmeta.desync.detected` | Counter | `service`, `method`, `kind` | Client desync reports — counted even with `DesyncReportingEnabled` off |
| `sharedmeta.rpc.out_of_order.stashed` / `.drain_wait` | Counter / Histogram (ms) | — | Server RPC ordering buffer |
| `sharedmeta.transport.requests` / `.request.duration` | Counter / Histogram (ms) | `transport`, `endpoint`, `result` | Opt-in (`TransportMetrics`): hub methods and HTTP endpoints |
| `sharedmeta.auth.requests` | Counter | `endpoint`, `provider`, `result` | Opt-in (`TransportMetrics`) |
| `sharedmeta.cross_entity.call.duration` | Histogram (ms) | `to_service`, `kind`, `result` | Cross-entity hops |
| `sharedmeta.cross_entity.call.count` | Counter | `to_service`, `kind` | `kind = normal | notification` |
| `sharedmeta.broadcast.fan_out_size` | Histogram | `state_type` | Subscribers per broadcast |
| `sharedmeta.broadcast.payload_bytes` | Histogram (bytes) | `state_type`, `kind` | `kind = replay | patch` |
| `sharedmeta.broadcast.tailored.count` | Counter | `state_type`, `path` | `path = patch | replay` — per-subscriber routing |
| `sharedmeta.persistence.write.duration` | Histogram (ms) | `state_type` | `WriteStateAsync` |
| `sharedmeta.compat.force_patch.applied` | Counter | `service`, `method`, `kind` | Force-patch decisions on RPC |
| `sharedmeta.grain.activation.count` | Counter | `state_type` | Cold starts |
| `sharedmeta.grain.active` | UpDownCounter | `state_type` | Currently active entity grains |

Plus the standard runtime instrumentation (GC, ThreadPool, JIT) provided by `OpenTelemetry.Instrumentation.Runtime`.

#### Cardinality budget

`service`, `method`, `state_type`, `kind`, `result`, `reason` are all schema-bounded. Typical project: 5–20 services × 5–30 methods + a handful of state types = 100–600 unique series total. Entity IDs are NOT used as metric tags — they go on `Activity` tags instead (no aggregation cost there).

Per-method series are opt-in (0.47.0+): a method without its own series is recorded under `method="_other"` of its service, so totals and error rates stay complete. See [Per-method metrics](#per-method-metrics-0470).

#### Distributed tracing

The span tree of one client call (0.47.0+) — the trace crosses grain calls inside `RpcCall.TraceParent` (subscribe: Orleans `RequestContext`), no Orleans activity propagation needed. The session grain is a pass-through hop with a log scope but no span:

```
sharedmeta.server.rpc            [ActivityKind.Server, parent = client traceparent]
└─ sharedmeta.entity.rpc         [service=IProfileService, method=GainPoints]
   └─ sharedmeta.cross_entity.call [service=IClanService, kind=normal]
sharedmeta.persistence.write
```

#### Call context and log correlation (0.47.0+)

Every call carries a **call id — the W3C trace id**. The generated API client starts it before the local (optimistic) body runs and sends it as `TraceParent` on Rpc / Query / Signal / DesyncReport requests (Rpc and Signal only once the server announced `SupportsTraceContext`). On the server every hop — transport handler, session grain (stashed out-of-order calls keep their own id), entity grain, cross-entity hops — opens an `ILogger` scope:

| Field | Value |
|---|---|
| `CallId` | trace id (32 hex), same on client and server |
| `SpanId` | this hop's span |
| `PlayerId`, `SessionId`, `ClientRequestId` | caller identity (`ClientRequestId` = per-session request number; ASP.NET already uses `RequestId`) |
| `EntityId`, `StateType`, `Service`, `Method`, `Op` | target |

`Context.Log` in service code and every framework log inherit the scope. Service code reads it as `Context.Call` (tag business events with `Context.Call?.CallId`). Calls with no client behind them (`*ServerApi`, timers) get a fresh id, or the host's `Activity.Current`.

Sinks must render scopes: Serilog — `Enrich.FromLogContext()` plus `{Properties:j}` (or a JSON formatter); `Microsoft.Extensions.Logging.Console` — `IncludeScopes = true` / JSON console. Disable per-hop scopes with `MetaTelemetryOptions.LogScopes = false`.

Client logs: errors, desync reports and failed optimistic sends carry `call=<CallId>`; a .NET client with real M.E.L. also gets the scope on `MetaLog.Logger`. With OpenTelemetry on a .NET client, calls join `Activity.Current`.

Framework `[LoggerMessage]` events have stable `EventId` / `EventName` (1xxx session, 2xxx entity, 3xxx persistence, 4xxx transport, 5xxx Orleans, 6xxx debug, 9xxx analytics).

#### Per-method metrics (0.47.0+)

```csharp
// Web host AND silo container (when they are separate DI graphs).
services.AddSharedMetaTelemetry(o =>
{
    o.MethodMetrics = MethodMetricsMode.Annotated;    // Off | Annotated (default) | All
    o.IncludeMethods.Add("IShopService.*");           // "Svc.Method" | "Svc.*" | "*"
    o.ExcludeMethods.Add("IChatService.Typing");      // wins over Include
    o.TransportMetrics = true;                        // hub + HTTP endpoint metrics (startup-only)
    o.AcceptClientTraceContext = true;                // false: server starts its own traces
    o.LogScopes = true;
    o.AnalyticsLog = false;                           // see Analytics hooks
});
```

```csharp
[MetaService(StateType = typeof(ShopState), Metrics = MetaMetrics.On)]   // default for the service
public interface IShopService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)] Task Buy(int itemId);      // inherits On
    [MetaMethod(Metrics = MetaMetrics.Off)] void Ping();                 // folded into _other
}
```

`Metrics` is not part of any signature hash — changing it never invalidates client compatibility. `generated ConfigureMeta()` calls `AddSharedMetaTelemetry()` itself; a hand-built `MetaConnectionHandlerFactory` must pass `telemetry: sp.GetService<SharedMetaTelemetry>()`.

Transport metrics: `builder.Services.AddSignalR().AddMetaSignalRTelemetry()` (MetaHub; `.AddMetaMuxTelemetry()` for the debug mux hub — one record per hub invocation plus `transport.batch_size`). HTTP polling, `MapMetaAuth` and `MapMetaConfigDownload` add their endpoint filters themselves when the flag is on. Long-poll requests are counted, not timed. For transport-level cross-checks also enable ASP.NET Core's own meters (`Microsoft.AspNetCore.Hosting`, `Microsoft.AspNetCore.Server.Kestrel`, `Microsoft.AspNetCore.Http.Connections`) and `Microsoft.Orleans`.

#### Analytics hooks (0.47.0+)

- `IMetaServerObserver` (register in the web host DI): `OnCallCompleted(in MetaCallInfo)` after every client call (call id, player, session, client version, entity, service, method, mode, result, error kind, duration), `OnSessionStarted`, `OnSessionEnded(MetaSessionEndReason)`. Runs outside grain turns; exceptions are logged and swallowed.
- `AnalyticsLog = true`: built-in observer writing `call_completed` / `session_started` / `session_ended` to the `SharedMeta.Analytics` category (Information). One record per client call — size the sink for your RPS.
- Client: `MetaClientOptions.Telemetry.CallObserver` (`IMetaClientCallObserver`) — wire time, result and `Mode` (the mode the call actually ran in, after `IExecutionModeProvider` overrides and a server-forced ServerPatch; `MetaCallModes` values, same as the server's `mode` tag) per RPC, Query and Signal; works on Unity without DiagnosticSource. Query proxies are built by hand, so pass the client's observer: `new XServiceQueryApi(connection, serializer, metaClient.CallObserver)` (your observer plus client metrics reporting, when on).

Unity: client meters compile with `SHAREDMETA_CLIENT_TELEMETRY`, set automatically when `System.Diagnostics.DiagnosticSource` comes as a UPM package; through NuGetForUnity add the scripting define by hand (same as `HAS_MEMORYPACK`). The NuGet `SharedMeta.Client` always has it.

#### Client metrics reporting (0.53.0+)

Field latency, error rates and connect problems as clients see them, aggregated on the server into fleet-wide p50/p90/p99. Each client counts samples into fixed buckets and posts the difference since its last accepted report once a minute; the server adds the buckets of all clients and exports a Prometheus histogram. A failed upload loses nothing — the next report carries it. Independent of the `SharedMeta.Client` meter and of DiagnosticSource, so it works on Unity.

Server (web host DI):

```csharp
builder.Services.AddMetaClientMetrics(o =>
{
    o.Allow(GameClientMetrics.Fps);      // game metrics: declared in shared code
    // o.AllowAnonymous = true;          // accept connect metrics from clients that have no token yet
});
app.MapMetaClientMetrics();              // POST /meta/client-metrics
// OpenTelemetry: .AddMeter(MeterClientMetricsSink.MeterName)   // "SharedMeta.ClientReported"
```

Client:

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    AccessTokenSource = tokens,          // reports are authenticated with the same token
    Telemetry = { Reporting = new ClientMetricsReportingOptions
    {
        Url = "https://host/meta/client-metrics",
        Platform = Application.platform.ToString(),
        Uploader = new UnityClientMetricsUploader(),   // .NET: omit (HttpClient)
        // AutoFlush = false on WebGL, then call client.Metrics.Tick() every frame
    } },
});
client.Metrics!.Histogram(GameClientMetrics.Fps).Record(fps, sceneName);
// OnApplicationPause / quit: await client.Metrics.FlushAsync();
```

A game metric is one `ClientMetricDefinition` both sides reference — it is the server's allowlist:

```csharp
public static class GameClientMetrics
{
    public static readonly ClientMetricDefinition Fps = new("game.fps", ClientMetricKind.Histogram, ClientMetricBuckets.Fps,
        ClientMetricTag.Free("scene", maxValues: 16)) { SegmentByClient = true };
}
```

Built in: `sharedmeta.client.call.duration` (RPC / Query round trip; per method), `.signal.count`, `.call.errors`, `.connect.duration` (cold / reconnect), `.connection.transition`, `.desync`, `.broadcast.queue_delay` (how long another player's update waited on the client before it was applied — mostly the `ProcessPendingBroadcasts` interval; measured on the client clock only). Rules the server enforces:

- Undeclared metrics, a histogram counted with other bounds (`ClientMetricBuckets` preset changed) and malformed series are dropped (`sharedmeta.client_metrics.dropped{reason}`).
- `service` / `method` go through the server's method table, like server metrics: methods without their own series (`MetaTelemetryOptions.MethodMetrics`, default `Annotated`) are `_other`, unknown names `_unknown`, and `mode` is added. Per-method series carry no client tags; `sharedmeta.client.op.duration` carries `op`, `result`, `platform`, `client_version` instead.
- Tag values outside `OneOf` or past `Free(maxValues)` fold into `_other`; `platform` maps to a closed set; `client_version` is cut to `major.minor`, at most `MaxClientVersions` per host.
- Histogram samples are non-negative (bounds ≥ 0; the client ignores negative values). A sum that does not fit the reported buckets is dropped or clamped.
- Rate limit per player (token bucket, burst 3, one per 30 s); anonymous reports are limited per address and keep only `AllowAnonymous` metrics. 401 / 413 / 429 / 400 otherwise; 202 accepted. The client retries after 401, 429 and 5xx, and drops a report on other 4xx.
- The route carries no authorization metadata. With `AllowAnonymous = true` on a host whose `FallbackPolicy` requires a user, append `.AllowAnonymous()` to `MapMetaClientMetrics()`.

Export: a histogram `X` is `X.bucket{le}` (cumulative), `X.sum`, `X.count` observable counters, so with the Prometheus exporter:

```promql
histogram_quantile(0.99, sum by (le, method) (rate(sharedmeta_client_call_duration_bucket_total[5m])))
histogram_quantile(0.5, sum by (le, platform) (rate(sharedmeta_client_op_duration_bucket_total[5m])))
sum by (method) (rate(sharedmeta_client_call_duration_count_total[1m]))      # client RPS per method
```

Raw buckets with the player id go to every registered `IClientMetricsSink` (DWH, ClickHouse); `UseMeterSink = false` keeps only those. Client data is statistics only: never use it for gameplay or billing.

#### Inspector, MCP & TimeMachine (0.49.0+, preview)

A server module that records what the server did — calls with arguments, results and state, triggers, cross-entity hops, broadcasts, client replies, sessions — and serves it to a web viewer and to AI agents over MCP. Full walkthrough, tool reference and deployment notes: [docs/INSPECTOR.md](INSPECTOR.md). Preview: tool names, options and the event format may change in minor versions.

```csharp
// Server project only — shared game code is untouched.
builder.Services.AddSharedMetaInspector(o =>
{
    o.AllowInvoke = builder.Environment.IsDevelopment();   // invoke_method; off by default
    o.InvokeMethods.Add("*");
});
builder.Services.AddSharedMetaInspectorMcp();
// Multi-silo (optional): builder.Services.AddSharedMetaInspectorNats(o => o.Url = "nats://127.0.0.1:4222");

app.MapSharedMetaInspectorMcp("/mcp");                    // Streamable HTTP MCP
app.MapSharedMetaInspectorUi("/inspector", "/mcp");       // web viewer
```

| Topic | Behaviour |
|---|---|
| How calls are seen | Referencing `SharedMeta.Inspector` (carries `[assembly: MetaCallTapProvider]`) makes the generator wrap the server provider's dispatches in `IMetaCallTap` and emit `GeneratedMetaMethodDescriptors`. Grain call filters add outgoing cross-entity calls, broadcasts and subscriptions; an `IMetaServerObserver` adds client replies and sessions |
| Cost | Nothing is captured until a watch or level is set (`Level = Off` by default). A call that is not captured costs a flag check and a table lookup; encoding to JSON runs on a background worker, never in the grain turn. Without the package the generated code is unchanged |
| Levels | `Off` → `Ids` → `Args` → `ArgsResult` → `Full` (state after the call, needed for `entity_state_at`). Set globally, per method (`"ISvc.Method"`, `"ISvc.*"`), per watched entity or player; changeable at runtime (`watch_entity`, `set_capture_config`) |
| Ordering | Timeline order is `(EntitySequence, SubOrder)`; triggers and nested calls are child spans of the call that caused them (`MetaCallContext.ParentSpanId`) |
| Security | Loopback and localhost `Host` / `Origin` only by default; `ApiKey` (`X-Inspector-Key` or Bearer) for remote access; `RedactMembers` masks matching members and dictionary keys; invoke is off unless `AllowInvoke` and `InvokeMethods` allow it |
| Multi-silo | `SharedMeta.Inspector.Nats`: every silo publishes to one JetStream stream; every inspector sees the cluster, reads entity history from the stream, shares watches and the method table through KV. `sharedmeta-inspector` (dotnet tool, `SharedMeta.Inspector.Service`) serves the same viewer and MCP standalone, without live state or invoke |
| Not captured | Sibling calls (`Get{I}SiblingAsync` — a direct C# call; its effect is in the outer call's state) and server-originated calls refused before dispatch (seen only as the sender's `call_sent` error) |

`IMetaCallObservationGate` (Server.Core) is the hook that keeps an idle Inspector free: an `IMetaServerObserver` implementing it with `ObservesCalls = false` stops the transport from building a `MetaCallInfo` per client call.

---

## 23. Capability Overview

| Category | Capabilities |
|----------|-------------|
| **Core** | Shared state definitions, source-generated dispatchers/API clients, context injection, 9 execution modes (LocalQuery, Optimistic, Server, CrossOptimistic, ServerPatch, ServerReplace, Query, Signal, Notification) |
| **Networking** | SignalR (WebSocket), HTTP Long-Polling, BestHTTP (Unity all platforms incl. WebGL), InProcess (testing). All transports implement `IConnection` — swappable at configuration time |
| **Session** | Per-player session management, reconnection with missed packet replay, request idempotency via RequestId, session supersede (single active session per player), optional server-side RPC reordering with stall notifications (0.8.0+) |
| **Broadcast Ordering** | Per-entity sequence ordering, RPC broadcast bundling, deferred responses for gap filling |
| **Authentication** | JWT (device-based), platform auth (Google Play Games / Apple / Steam), account linking and unlinking. Entity access policies (Open, OwnerOnly, UserOwned, Authorized) |
| **Advanced** | Cross-entity calls via Orleans grains, server-side triggers (`[Trigger]`), framework contracts inherited by a service (e.g. `ILobbyListener`), argument transformers (stateless and state-aware), per-method `ForcePersist` |
| **Deterministic Random** | `Context.Random` (optimistic, xoshiro128**) — identical on client and server. `Context.ServerRandom` — server-only with replay. ScrollId delta for desync detection |
| **Time Sync** | `Context.ServerTimeTicks` — synchronized UTC ticks for deterministic time-based mechanics (cooldowns, timers, regeneration) |
| **Desync Detection** | Four layers: result mismatch, random scroll mismatch, nested cross-entity result mismatch, **Patch CRC** (deep desync, 0.7.0+) — field-level state mutation tracking that catches "return value matched but state diverged". `DeepStateCheck` on an optimistic method additionally compares the whole state. Optional server-side reporting + JSON renderer with `PatchSchema` for human-readable diff (0.7.0+) |
| **Push-Based Reactive** | `[Tracked]` field annotations generate per-property change tracking; clients subscribe to specific field changes via generated `Tracked{State}` API |
| **Serialization** | MemoryPack (transport) + Orleans GenerateSerializer (persistence). MessagePack alternative via `IMetaSerializer` |
| **Persistence** | FileGrainStorage, configurable persistence policy (5 modes), per-method ForcePersist override |
| **Code Generation** | Service dispatchers, typed API clients, context injection, DI registration, MetaProvider routing, PatchWrapper / PatchApplier / PatchSchema per state — all generated at compile time |
| **Inspector (preview)** | Opt-in server call capture (args, results, state), TimeMachine entity timeline / graph / state-at-sequence, call trees, embedded web viewer, MCP tools for AI agents, multi-silo history over NATS JetStream (0.49.0+) |

### Planned

- Unit & integration test framework improvements
- Multi-node cluster deployment support

---

## 24. Tutorial: Building Your First Service

Step-by-step guide from empty project to working service.

### Step 1: Define State

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class InventoryState : ISharedState
{
    [MemoryPackOrder(0)] public Dictionary<string, int> Items { get; set; } = new();
    [MemoryPackOrder(1)] public int Gold { get; set; }
}
```

`GenerateType.VersionTolerant` with `[MemoryPackOrder(n)]` lets you add fields later without losing saved states. For MessagePack, use `[MessagePackObject]` + `[Key(n)]` instead.

### Step 2: Define Service Interface

```csharp
[MetaService(StateType = typeof(InventoryState))]
public interface IInventoryService : IMetaService
{
    [MetaMethod(SkipServerOnFalse = true)]
    bool AddItem(string itemId, int count);

    [MetaMethod(ForcePersist = true, Mode = ExecutionMode.Server)]
    bool Purchase(string itemId, int price);

    [MetaMethod(Mode = ExecutionMode.LocalQuery)]
    int GetItemCount(string itemId);   // 0.29.0+: client-side read over replicated State, no RPC
}
```

### Step 3: Implement Service

```csharp
[MetaServiceImpl(typeof(IInventoryService), typeof(InventoryState))]
public partial class InventoryService : IInventoryService
{
    // Generated: Context property with State, CallerId, etc.

    public bool AddItem(string itemId, int count)
    {
        if (count <= 0) return false;
        var items = Context.State.Items;
        items[itemId] = items.GetValueOrDefault(itemId) + count;
        return true;
    }

    public bool Purchase(string itemId, int price)
    {
        if (Context.State.Gold < price) return false;
        Context.State.Gold -= price;
        AddItem(itemId, 1);
        return true;
    }

    public int GetItemCount(string itemId)
    {
        return Context.State.Items.GetValueOrDefault(itemId);
    }
}
```

### Step 4: Server Configuration

```csharp
// Program.cs
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseOrleans(silo =>
{
    silo.UseLocalhostClustering();
    silo.AddFileGrainStorage("Default", o =>
    {
        o.RootDirectory = "./data";
        // Saves states through IMetaSerializer. The default, the Orleans serializer, needs
        // [GenerateSerializer] and [Id(n)] on every state.
        o.UseOrleansSerializer = false;
    });
    silo.ConfigureServices(services =>
    {
        services.AddSingleton<IMetaSerializer>(new MemoryPackMetaSerializer());
        services.ConfigureMeta(); // Generated: registers all providers and factories
    });
});

builder.Services.AddSignalR();
var app = builder.Build();
app.MapHub<MetaHub>("/meta");  // SignalR endpoint
app.Run();
```

### Step 5: Client Configuration

```csharp
var client = new MetaClient(
    new SignalRConnection("https://localhost:5001/meta"),
    new MemoryPackMetaSerializer(),
    new MetaClientOptions { PlayerId = playerId });
client.Resolver.RegisterAllServices(); // Generated
await client.ConnectAsync();

var api = await client.GetInventoryServiceAsync(playerId); // Generated; the entity id is the player's id
var success = await api.PurchaseAsync("sword", 100);
```

### AI Agent Automation

The entire workflow — defining states, service interfaces, implementations, and server/client configuration — can be automated using AI code assistants like Claude Code. Give the assistant `SharedMeta-AI.md` from the package: it describes the framework, the generated code and the conventions. The folder [`skills/`](https://github.com/CoreGameIO/SharedMeta/tree/main/skills) of the repository has instructions for typical tasks, such as a release with a smooth migration, to copy into your project.

### Quick Reference Checklists

**Add a new method to existing service:**
1. Add method to `IYourService` interface with `[MetaMethod]` attribute
2. Implement in `YourService` class
3. Build — generator updates dispatcher and API client automatically

**Add a new service:**
1. Create state class with `[MemoryPackable(GenerateType.VersionTolerant)]`/`[MessagePackObject]`, `ISharedState`, `[MemoryPackOrder(n)]`/`[Key(n)]` on properties
2. Create interface with `[MetaService(StateType = typeof(YourState))]`
3. Create implementation with `[MetaServiceImpl]`
4. Build — generator produces dispatcher, API client, DI extensions, MetaProvider routing

**Add a new entity type:**
1. Define state and service(s) as above
2. Server: `ConfigureMeta()` picks up everything automatically
3. Client: `client.Resolver.RegisterAllServices()` picks up the new service; open it with `client.GetYourServiceAsync(entityId)`

---

## 25. Example: Expedition (Cross-Entity Economy)

A complete example demonstrating cross-entity calls, energy/money economy, procedural map generation, push-based change tracking, and static game configuration.

**Source code:** `examples/Expedition/`. The Unity game in `examples/Unity/Expedition/` shares the idea and the type names, not the contract: it adds energy and social services and a `[NamedRandom]` map stream. A client of one cannot play on the server of the other.

### Overview

Expedition is a maze exploration game with fog of war. The player navigates a procedurally generated map, collecting treasures and spending energy. Two entities work together:

| Entity | State | Access Policy | ID Pattern |
|--------|-------|---------------|------------|
| **Profile** | `ProfileState` — energy, money, expedition counter | `UserOwned` (entityId == playerId) | `playerId` |
| **Expedition** | `ExpeditionState` — maze cells, fog, player position | `Authorized` (owner-checked) | `expedition-{playerId}-{counter}` |

Cross-entity calls connect them: Expedition spends energy and awards money on Profile; Profile creates and checks Expedition status.

```
┌──────────────────────┐         ┌──────────────────────────┐
│ ProfileState         │         │ ExpeditionState           │
│  Energy, Money       │◄────────│  Map, PlayerXY, Fog       │
│  ExpeditionCounter   │ Spend   │  TreasuresCollected       │
│                      │ Energy  │                           │
│                      │ Add     │                           │
│ ResumeOrStart ──────►│ Money   │  Move (CrossOptimistic)   │
│ Expedition           │         │  RemoveObstacle (CrossOpt)│
└──────────────────────┘         └──────────────────────────┘
```

### State Classes

```csharp
// Player profile — energy regenerates over time, money earned from treasures
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject(AllowPrivate = true)]
[SharedState]
public partial class ProfileState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
    [Key(1), MemoryPackOrder(1), MemoryPackInclude, Tracked] private int _energy = 50;
    [Key(2), MemoryPackOrder(2)] public int MaxEnergy { get; set; } = 50;
    [Key(3), MemoryPackOrder(3), MemoryPackInclude, Tracked] private int _money = 100;
    [Key(4), MemoryPackOrder(4)] public long LastEnergyUpdateTicks { get; set; }
    [Key(5), MemoryPackOrder(5)] public int EnergyRegenSeconds { get; set; } = 10;
    [Key(6), MemoryPackOrder(6)] public string? CurrentExpeditionEntityId { get; set; }
    [Key(7), MemoryPackOrder(7)] public int ExpeditionCounter { get; set; }
}
```

Key points:
- `_energy` and `_money` are `[Tracked]` — generator creates `Energy`/`Money` public properties with change tracking setters
- `LastEnergyUpdateTicks` uses `Context.ServerTimeTicks` for deterministic regen across client and server

```csharp
// Expedition map — cells, fog of war, player position
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
[SharedState]
public partial class ExpeditionState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public int Width { get; set; }
    [Key(1), MemoryPackOrder(1)] public int Height { get; set; }
    [Key(2), MemoryPackOrder(2)] public List<byte> Cells { get; set; } = new();      // CellType enum
    [Key(3), MemoryPackOrder(3)] public List<bool> Revealed { get; set; } = new();    // fog of war
    [Key(4), MemoryPackOrder(4)] public int PlayerX { get; set; }
    [Key(5), MemoryPackOrder(5)] public int PlayerY { get; set; }
    [Key(6), MemoryPackOrder(6)] public bool IsGenerated { get; set; }
    [Key(7), MemoryPackOrder(7)] public string? ProfileEntityId { get; set; }
    [Key(8), MemoryPackOrder(8)] public int TreasuresCollected { get; set; }
    [Key(9), MemoryPackOrder(9)] public int TotalTreasures { get; set; }
    [Key(10), MemoryPackOrder(10)] public bool IsComplete { get; set; }
    [Key(11), MemoryPackOrder(11)] public string? OwnerPlayerId { get; set; }
}
```

### Static Configuration

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
public partial class ExpeditionConfig
{
    [Key(0), MemoryPackOrder(0)] public int MapWidth { get; set; } = 15;
    [Key(1), MemoryPackOrder(1)] public int MapHeight { get; set; } = 10;
    [Key(2), MemoryPackOrder(2)] public int WallPercent { get; set; } = 20;
    [Key(3), MemoryPackOrder(3)] public int ObstaclePercent { get; set; } = 10;
    [Key(4), MemoryPackOrder(4)] public int TreasurePercent { get; set; } = 8;
    [Key(5), MemoryPackOrder(5)] public int MoveCost { get; set; } = 1;
    [Key(6), MemoryPackOrder(6)] public int ObstacleCost { get; set; } = 5;
    [Key(7), MemoryPackOrder(7)] public int TreasureReward { get; set; } = 25;
}
```

Balance parameters are served by `IMetaConfigProvider<ExpeditionConfig>` on the server, downloaded and cached by clients. Each service binds it with `[ServiceConfig(typeof(ExpeditionConfig), "Config")]`.

### Service Interfaces

```csharp
[MetaService(StateType = typeof(ExpeditionState), AccessPolicy = EntityAccessPolicy.Authorized)]
[ServiceConfig(typeof(ExpeditionConfig), "Config")]
public interface IExpeditionService : IMetaService
{
    // Called cross-entity from ProfileService to set ownership
    [MetaMethod(Alias = "Init", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    void Init(string ownerPlayerId);

    // Move player — reveals fog, collects treasures, spends energy via cross-entity call.
    // Idempotent: a move made offline is sent again after a lost session and applied once
    [MetaMethod(Alias = "Move", Mode = ExecutionMode.CrossOptimistic, Idempotent = true)]
    Task<MoveResult> Move(int dx, int dy);

    // Remove obstacle at adjacent cell — costs more energy
    [MetaMethod(Alias = "RemoveObstacle", Mode = ExecutionMode.CrossOptimistic, Idempotent = true)]
    Task<bool> RemoveObstacle(int dx, int dy);

    // Check if expedition is still active (cross-entity query)
    [MetaMethod(Alias = "IsActive", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    bool IsActive();
}
```

```csharp
[MetaService(StateType = typeof(ProfileState), AccessPolicy = EntityAccessPolicy.UserOwned)]
public interface IExpeditionProfileService : IMetaService
{
    // Recalculate energy based on elapsed server time
    [MetaMethod(Alias = "UpdateEnergy")]
    int UpdateEnergy();

    // Buy energy with money (bypasses MaxEnergy cap)
    [MetaMethod(Alias = "BuyEnergy")]
    bool BuyEnergy(int energyAmount, int moneyCost);

    // Cross-entity only: spend energy (called by ExpeditionService.Move)
    [MetaMethod(Alias = "SpendEnergy", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    bool SpendEnergy(int amount);

    // Cross-entity only: award money (called by ExpeditionService on treasure)
    [MetaMethod(Alias = "AddMoney", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    void AddMoney(int amount);

    // Resume current expedition or start a new one
    [MetaMethod(Alias = "ResumeOrStartExpedition", Mode = ExecutionMode.Server)]
    Task<ResumeExpeditionResult> ResumeOrStartExpedition();
}
```

Key patterns:
- `GenerateClientApi = false` — methods reserved for cross-entity / sibling calls only. The client API is not generated **and** the server rejects forged client RPCs at `EntityGrain.HandleCallAsync` / `HandleQueryAsync` / `HandleSignalAsync` (the generated dispatcher throws `MetaNotClientCallableException`). Cross-entity (`HandleCallFromEntityAsync`) and sibling-bypass paths are server-internal and remain available — the trust boundary is the public method on the *calling* entity, which authorized the originating client through its own access policy. A modified client cannot bypass this by hand-crafting an `RpcCallRequest` packet.
- `CrossOptimistic` — client executes Move locally for instant response, server validates
- `ExecutionMode.Server` for `ResumeOrStartExpedition` — makes cross-entity calls that can't run on client

### Cross-Entity Call Pattern

The `[MetaServiceImpl]` declares dependencies to get cross-entity callers:

```csharp
// ExpeditionService depends on IExpeditionProfileService (for energy/money)
[MetaServiceImpl(typeof(IExpeditionService), typeof(ExpeditionState), typeof(IExpeditionProfileService))]
public partial class ExpeditionService : IExpeditionService
{
    // Generator injects: GetIExpeditionProfileService(entityId) method

    public async Task<MoveResult> Move(int dx, int dy)
    {
        // ... validate move ...

        // Cross-entity call: spend energy on the profile entity
        if (!state.Revealed[idx])
        {
            var profileCaller = GetIExpeditionProfileService(state.ProfileEntityId!);
            bool spent = await profileCaller.SpendEnergyAsync(Config.MoveCost);
            if (!spent) return MoveResult.NoEnergy;
        }

        // ... move player, reveal fog ...

        // Cross-entity call: award money for treasure
        if (cellType == CellType.Treasure)
        {
            var profileCaller = GetIExpeditionProfileService(state.ProfileEntityId!);
            await profileCaller.AddMoneyAsync(Config.TreasureReward);
        }

        return MoveResult.Ok;
    }
}
```

```csharp
// ProfileService depends on IExpeditionService (for status checks and init)
[MetaServiceImpl(typeof(IExpeditionProfileService), typeof(ProfileState), typeof(IExpeditionService))]
public partial class ExpeditionProfileService : IExpeditionProfileService
{
    // Generator injects: GetIExpeditionService(entityId) method

    public async Task<ResumeExpeditionResult> ResumeOrStartExpedition()
    {
        // Check if current expedition is still active
        if (!string.IsNullOrEmpty(state.CurrentExpeditionEntityId))
        {
            var expService = GetIExpeditionService(state.CurrentExpeditionEntityId);
            bool active = await expService.IsActiveAsync();
            if (active)
                return new ResumeExpeditionResult { EntityId = state.CurrentExpeditionEntityId };
        }

        // Create new expedition
        state.ExpeditionCounter++;
        var entityId = $"expedition-{state.PlayerId}-{state.ExpeditionCounter}";
        state.CurrentExpeditionEntityId = entityId;

        // Initialize expedition (cross-entity call to new grain)
        var newExpService = GetIExpeditionService(entityId);
        await newExpService.InitAsync(state.PlayerId);

        return new ResumeExpeditionResult { EntityId = entityId, IsNew = true };
    }
}
```

### Map Generation with [MetaInit]

```csharp
[MetaInit]
public Task<int> GenerateMap(int version)
{
    if (version < 1)
    {
        var width = Config.MapWidth;    // from ExpeditionConfig
        var height = Config.MapHeight;

        // ... initialize cells list ...

        // Deterministic random — identical results on client and server
        for (int i = 0; i < totalCells; i++)
        {
            if (Context.Random!.Next(100) < Config.WallPercent)
                state.Cells[i] = (byte)CellType.Wall;
        }

        // ... place obstacles, treasures, reveal starting area ...

        state.IsGenerated = true;
        return Task.FromResult(1);
    }
    return Task.FromResult(version);
}
```

### Energy Regeneration with ServerTimeTicks

```csharp
public int UpdateEnergy()
{
    if (state.Energy >= state.MaxEnergy)
    {
        state.LastEnergyUpdateTicks = Context.ServerTimeTicks;
        return state.Energy;
    }

    var elapsed = Context.ServerTimeTicks - state.LastEnergyUpdateTicks;
    var secondsElapsed = elapsed / TimeSpan.TicksPerSecond;
    var regenAmount = (int)(secondsElapsed / state.EnergyRegenSeconds);

    if (regenAmount > 0)
    {
        state.Energy = Math.Min(state.Energy + regenAmount, state.MaxEnergy);
        // Advance by consumed ticks only (preserves fractional regen progress)
        state.LastEnergyUpdateTicks += regenAmount * state.EnergyRegenSeconds * TimeSpan.TicksPerSecond;
    }
    return state.Energy;
}
```

`Context.ServerTimeTicks` is synchronized — both client and server compute the same regen result.

### Unity Client

A minimal Unity MonoBehaviour that connects to the Expedition server and drives gameplay:

```csharp
using UnityEngine;
using UnityEngine.UI;
using SharedMeta.Client;
using SharedMeta.Core;
using SharedMeta.Core.Network;
using SharedMeta.Core.Reactive;
using SharedMeta.Serialization.MessagePack;
using Expedition.Shared;
using Expedition.Shared.Client;

public class ExpeditionGameClient : MonoBehaviour
{
    [SerializeField] string serverUrl = "http://localhost:5100";
    [SerializeField] Text energyText;
    [SerializeField] Text moneyText;
    [SerializeField] Text statusText;

    MetaClient client;
    ExpeditionProfileServiceApiClient profileApi;
    ExpeditionServiceApiClient expApi;
    string expeditionEntityId;

    async void Start()
    {
        // Configure MessagePack resolvers (generated)
        GeneratedMetaMessagePackConfiguration.Configure();

        // Authenticate
        var deviceId = SystemInfo.deviceUniqueIdentifier;
        var login = await MetaClient.LoginAsync($"{serverUrl}/meta/auth", deviceId);

        // Connect
        client = new MetaClient(
            new BestHttpSignalRConnection($"{serverUrl}/meta", login.Token),
            new MessagePackMetaSerializer(),
            new MetaClientOptions { PlayerId = login.PlayerId }
        );
        client.Resolver.RegisterAllServices();
        await client.ConnectAsync();

        // Subscribe to profile
        profileApi = await client.GetExpeditionProfileServiceAsync();
        await profileApi.UpdateEnergyAsync();

        // Register reactive change tracking
        TrackedProfileState.Register();
        TrackedProfileState.OnChanged += OnProfileChanged;

        // Start or resume expedition
        var result = await profileApi.ResumeOrStartExpeditionAsync();
        expeditionEntityId = result.EntityId;
        expApi = await client.GetServiceAsync<ExpeditionServiceApiClient>(expeditionEntityId);

        statusText.text = result.IsNew ? "New expedition!" : "Expedition resumed";
        UpdateUI();
    }

    void Update()
    {
        if (client == null) return;

        // Process server broadcasts on the main thread
        client.Dispatcher.ProcessPendingBroadcasts();
    }

    // Push-based UI updates — fires when Energy or Money changes
    void OnProfileChanged(ChangeTreeArgs args)
    {
        if (args.HasChange((int)TrackingProperty.ProfileState_Energy))
        {
            var leaf = args.FindLeaf((int)TrackingProperty.ProfileState_Energy);
            if (leaf != null)
                energyText.text = $"Energy: {leaf.Value.NewValue.IntValue}";
        }
        if (args.HasChange((int)TrackingProperty.ProfileState_Money))
        {
            var leaf = args.FindLeaf((int)TrackingProperty.ProfileState_Money);
            if (leaf != null)
                moneyText.text = $"Money: {leaf.Value.NewValue.IntValue}";
        }
    }

    // Called from UI buttons or input
    public async void MovePlayer(int dx, int dy)
    {
        var result = await expApi.MoveAsync(dx, dy);
        statusText.text = result switch
        {
            MoveResult.Ok => "",
            MoveResult.Treasure => $"Treasure! +{25} money",
            MoveResult.NoEnergy => "Not enough energy!",
            MoveResult.Blocked => "Blocked!",
            MoveResult.Complete => "All treasures found!",
            _ => ""
        };
        UpdateUI();
    }

    public async void RemoveObstacle(int dx, int dy)
    {
        bool removed = await expApi.RemoveObstacleAsync(dx, dy);
        statusText.text = removed ? "Obstacle removed!" : "Cannot remove";
        UpdateUI();
    }

    public async void BuyEnergy()
    {
        bool bought = await profileApi.BuyEnergyAsync(10, 50);
        statusText.text = bought ? "Bought 10 energy!" : "Not enough money";
    }

    public async void StartNewExpedition()
    {
        var result = await profileApi.ResumeOrStartExpeditionAsync();
        expeditionEntityId = result.EntityId;
        expApi = await client.GetServiceAsync<ExpeditionServiceApiClient>(expeditionEntityId);
        statusText.text = "New expedition started!";
        UpdateUI();
    }

    void UpdateUI()
    {
        var profile = client.GetProfileState();
        energyText.text = $"Energy: {profile.Energy}/{profile.MaxEnergy}";
        moneyText.text = $"Money: {profile.Money}";

        // Read expedition state for map rendering
        var exp = client.GetState<ExpeditionState>(expeditionEntityId);
        // ... render map tiles based on exp.Cells, exp.Revealed, exp.PlayerX/Y ...
    }

    void OnDestroy()
    {
        TrackedProfileState.OnChanged -= OnProfileChanged;
        TrackedProfileState.Unregister();
        client?.DisposeAsync();
    }
}
```

Key Unity patterns:
- **`ProcessPendingBroadcasts()`** in `Update()` — drains server broadcasts on the main thread, ensuring state mutations and UI updates don't race
- **`TrackedProfileState.OnChanged`** — push-based UI binding, no polling needed
- **`BestHttpSignalRConnection`** — Unity transport adapter (works on WebGL, mobile, desktop)
- **`async void`** for fire-and-forget button handlers — exceptions logged by Unity

### Running the Example

**Console client** (included in the repo):
```bash
# Terminal 1: start server
dotnet run --project examples/Expedition/Expedition.Server

# Terminal 2: start client
dotnet run --project examples/Expedition/Expedition.Client
```

**Unity client** (using the MonoBehaviour above):
1. Install SharedMeta UPM package
2. Add `Expedition.Shared` as linked project in your `.asmdef` or copy the shared code
3. Create a scene with the `ExpeditionGameClient` MonoBehaviour
4. Start the server (`dotnet run --project examples/Expedition/Expedition.Server`)
5. Press Play in Unity

---

## 26. Architecture Decisions

Key design decisions and their rationale.

### Code Generation over Reflection

All service dispatching uses compile-time generated switch-case routing instead of runtime delegate dictionaries or reflection. This provides:
- Compile-time validation of service/method existence
- Better performance (no dictionary lookups or delegate invocations)
- Full IDE support (go-to-definition, find-references)

### Layer Separation

The framework is organized into independent layers: Meta (business logic) → Middleware (context, replay) → Serialization → Transport → Server Backend. Each layer depends only on layers above it. This makes it easy to swap implementations — different serializer, different transport, different backend — without touching business logic.

### Async by Default

All server-side `IMetaProvider` methods are async (`Task<HandleCallResult>`). Even if a service method is synchronous, the pipeline is async because:
- Cross-entity calls require Orleans grain-to-grain RPC
- External service integration (lobby, leaderboard) is inherently async
- Orleans grain activation/deactivation is async

### Transport Serialization

Game state and DTO classes need a transport serializer attribute with field ordering:
- **MemoryPack**: `[MemoryPackable(GenerateType.VersionTolerant)]` + `[MemoryPackOrder(n)]` on properties
- **MessagePack**: `[MessagePackObject]` + `[Key(n)]` on properties
- **Both**: `[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]` + `[Key(n), MemoryPackOrder(n)]`

Orleans `[GenerateSerializer]` + `[Id(n)]` are required on `ISharedState` and nested DTOs when the server uses any standard Orleans storage provider (Azure Tables, Redis, ADO.NET, or `FileGrainStorage` with `UseOrleansSerializer = true` — the default). Unity-side compiles via `Orleans.Stubs`. Skipping them is only safe with `FileGrainStorage(UseOrleansSerializer = false)`.

### Deterministic Random

`System.Random` is forbidden in shared logic — different implementations on client/server cause desyncs. The framework provides:
- `Context.Random` (optimistic) — identical xoshiro128** PRNG on both sides, seeded from entityId
- `Context.ServerRandom` — real random on server, recorded results replayed on client
- `ScrollId` tracking for automatic desync detection

### Broadcast Ordering

Three mechanisms ensure clients process state changes in correct order:
1. **Per-entity ordering** — SessionManager keeps the last delivered number of every entity; out-of-order broadcasts are held until gaps fill
2. **RPC broadcast bundling** — during active RPC, all incoming broadcasts are queued and sent before the result in the same response
3. **Deferred responses** — when RPC result arrives before preceding broadcasts, the result is deferred until the gap fills; client completes the pending Task when the deferred response is pushed
