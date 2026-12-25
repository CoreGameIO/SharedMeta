# SharedMeta User Guide

Quick-start reference for projects using the SharedMeta framework.

## Installation

### NuGet Packages

Use one version for all `CoreGame.SharedMeta.*` packages (examples below show 0.57.0).

Shared project (game logic):
```xml
<PackageReference Include="CoreGame.SharedMeta.Core" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Generator" Version="0.57.0" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

Server project:
```xml
<PackageReference Include="CoreGame.SharedMeta.Server" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Server.Core" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Orleans" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Transport.SignalR" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Serialization.MemoryPack" Version="0.57.0" />
```

Client project (.NET console, Godot) — client-only transport packages, no ASP.NET Core / Orleans:
```xml
<PackageReference Include="CoreGame.SharedMeta.Client" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Transport.SignalR.Client" Version="0.57.0" />
<PackageReference Include="CoreGame.SharedMeta.Serialization.MemoryPack" Version="0.57.0" />
```

### Unity (UPM)

Add to `Packages/manifest.json`:
```json
{
  "dependencies": {
    "com.coregame.sharedmeta": "https://github.com/CoreGameIO/SharedMeta.git#upm"
  }
}
```

Use **Tools > SharedMeta > Project Wizard** in Unity to scaffold server/client projects.

### Scripting Define Symbols

The package ships **stub attributes** so it compiles in a Unity project that has none of the
optional dependencies installed — no-op `[MemoryPackable]`, `[MessagePackObject]`,
`[GenerateSerializer]`. Each family is guarded by a define, and the stubs are only switched off when
that define is present. **A real dependency plus a missing define means two definitions of the same
attribute and an unbuildable project.**

| Define | Turns on | Set automatically when |
|--------|----------|------------------------|
| `HAS_MEMORYPACK` | real MemoryPack attributes, `SharedMeta.Serialization.MemoryPack` | UPM package `com.cysharp.memorypack` is present |
| `HAS_MESSAGEPACK` | real MessagePack attributes, `SharedMeta.Serialization.MessagePack` | UPM package `com.github.messagepack-csharp` is present |
| `HAS_NEWTONSOFT_JSON` | `SharedMeta.Transport.Http` | UPM package `com.unity.nuget.newtonsoft-json` is present |
| `HAS_BESTHTTP` | `SharedMeta.Transport.BestHttp` | UPM package `com.tivadar.besthttp` is present |
| `HAS_SIGNALR` | `SharedMeta.Transport.SignalR.Client` | **never — always set it by hand** |
| `HAS_MEL` | real `Microsoft.Extensions.Logging.Abstractions` instead of the bundled logging shim | UPM package `org.nuget.microsoft.extensions.logging.abstractions` is present |
| `SHAREDMETA_CLIENT_TELEMETRY` | client `Meter` / `ActivitySource` (`SharedMeta.Client`), joining `Activity.Current` traces | UPM package `org.nuget.system.diagnostics.diagnosticsource` is present |

**Call ids.** Every API call gets a call id (W3C trace id) that the server logs under too — client
errors, desync reports and failed optimistic sends print `call=<id>`; search the server logs for the
same id. For analytics without DiagnosticSource set `MetaClientOptions.Telemetry.CallObserver`
(`IMetaClientCallObserver`: wire time, result, execution mode and call id per call).

**Client metrics reporting (0.53.0+).** To see on the server what players' devices see — call
latency percentiles, connect failures, desyncs, by platform and app version — set
`MetaClientOptions.Telemetry.Reporting` and map the endpoint on the server
(`AddMetaClientMetrics` + `MapMetaClientMetrics`). No DiagnosticSource needed. On Unity pass the
uploader explicitly, and flush when the app pauses:

```csharp
options.Telemetry.Reporting = new ClientMetricsReportingOptions
{
    Url = "https://host/meta/client-metrics",
    Platform = Application.platform.ToString(),
    Uploader = new UnityClientMetricsUploader(),   // SharedMeta.Client.Config asmdef
    // WebGL: AutoFlush = false, then call metaClient.Metrics.Tick() from Update()
};

void OnApplicationPause(bool paused) { if (paused) _ = metaClient.Metrics?.FlushAsync(); }
```

Game metrics (FPS, load times) are declared once in shared code as `ClientMetricDefinition`, allowed
on the server with `o.Allow(...)` and recorded with `metaClient.Metrics.Histogram(def).Record(...)`.
Details: `docs/GUIDE.md` → Client metrics reporting.

**Logging.** SharedMeta logs through `Microsoft.Extensions.Logging.ILogger` (`MetaLog.SetLogger(ILogger)`,
`Context.Log`). Without the real package the UPM ships a minimal, source-compatible shim
(`Runtime/LoggingShim.cs`: `ILogger`, `LogLevel`, `EventId`, `NullLogger`, `Log*` extensions), so a
logger written against it keeps compiling once the real package arrives. The SignalR client pulls the
real package in as a dependency — **with `HAS_SIGNALR`, set `HAS_MEL` too**, or `ILogger` exists twice
(`CS0433`). In a file that also has `using UnityEngine;`, alias it: `using ILogger =
Microsoft.Extensions.Logging.ILogger;` (`UnityEngine.ILogger` exists as well).

Those "automatically" rows are `versionDefines` on the package's asmdefs, and a `versionDefine`
matches **only UPM package ids**. If a dependency arrives any other way — most commonly MemoryPack
or MessagePack through **NuGetForUnity**, which drops a DLL into `Assets/Packages/` — Unity never
registers a package id, the `versionDefine` never fires, and you must add the define yourself:

**Project Settings → Player → Other Settings → Scripting Define Symbols**

```
HAS_MEMORYPACK
```

Neither MemoryPack nor MessagePack is published as a UPM package, so **NuGetForUnity is the normal
way to install them and the manual define is the normal case, not an edge case.**

#### What it looks like when the define is missing

```
error CS0433: The type 'MemoryPackableAttribute' exists in both
  'MemoryPack.Core, Version=1.22.0.0' and 'SharedMeta.Runtime'
```

— once per attribute usage in the project, so a mid-sized state layer produces well over a thousand
of them. Two warnings above the wall name the cause more usefully than the wall does:

```
warning CS8785: Generator 'MemoryPackGenerator' failed to generate source ...
  'Type MemoryPack.MemoryPackableAttribute is not found in compilation.'
warning CS8785: Generator 'SharedMetaGenerator' failed to generate source ...
  IndexOutOfRangeException
```

The MemoryPack generator has not lost the attribute — it found two and cannot choose. The
`SharedMetaGenerator` exception is collateral from the same ambiguity; do not chase it separately.
All of it is one missing define.

There is a quieter failure in the same family. `SharedMeta.Serialization.MemoryPack.asmdef` carries
`"defineConstraints": ["HAS_MEMORYPACK"]`, so without the define that assembly is **skipped rather
than failed** — `MemoryPackMetaSerializer` simply does not exist, and the only symptom is a
`CS0246` on a type you are certain you installed.

A working reference project is `examples/Unity/Expedition/Client`, whose `ProjectSettings.asset`
reads `Standalone: HAS_MEMORYPACK;HAS_SIGNALR;HAS_NEWTONSOFT_JSON;HAS_MEL`.

---

## Step 1: Define Shared State

State classes need serialization attributes and must implement `ISharedState`:

```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public int Score { get; set; }
    [Key(1), MemoryPackOrder(1)] public List<string> Items { get; set; } = new();
    [Key(2), MemoryPackOrder(2)] public string CurrentPlayerId { get; set; } = "";
}
```

Rules:
- Class must be `partial` (required for code generation)
- Use `GenerateType.VersionTolerant` for MemoryPack on persisted state classes (allows adding fields without breaking old data)
- Every property needs ordinal attributes: `[Key(n)]` (MessagePack) and/or `[MemoryPackOrder(n)]` (MemoryPack)
- All nested types also need serialization attributes
- For server-side persistence through real Orleans storage providers (Azure Tables, Redis, ADO.NET, or `FileGrainStorage` in its default Orleans mode), add `[GenerateSerializer]` on the class plus `[Id(n)]` on each property. Unity compiles these via the bundled `Orleans.Stubs` (no-op attributes), so the same source builds on both sides:

```csharp
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]
[SharedState]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0), Id(0)] public int Score { get; set; }
    [Key(1), MemoryPackOrder(1), Id(1)] public List<string> Items { get; set; } = new();
}
```

You can skip the Orleans attributes only if you stay on `FileGrainStorage` with `UseOrleansSerializer = false` — that mode routes persistence through `IMetaSerializer` (MemoryPack/MessagePack) instead of the Orleans serializer.

---

## Step 2: Define Service Interface

```csharp
[MetaService(StateType = typeof(GameState), AccessPolicy = EntityAccessPolicy.Open)]
public interface IGameService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    bool AddItem(string itemId);

    [MetaMethod(Mode = ExecutionMode.Server)]
    void GrantReward(int amount);

    [MetaMethod(Mode = ExecutionMode.LocalQuery)]
    int ItemCount();   // client-side read over State, no RPC — client calls api.ItemCountSync()
}
```

> **LocalQuery is sync by default.** A `LocalQuery` method defaults to `Sync = SyncApi.OnlySync`,
> so the generator emits only the synchronous `{Method}Sync(...)` on the client API. It reads the
> local `State` snapshot in the calling frame with no server round-trip. Set `Sync` explicitly to
> override: `SyncApi.Generate` emits both sync and async, `SyncApi.None` emits only the async wrapper
> (which still runs locally — handy if the method may later move to a server-backed mode).

---

## Step 3: Implement the Service

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    // Auto-injected by source generator:
    //   MetaContext<GameState> Context
    //   GameState State

    public bool AddItem(string itemId)
    {
        State.Items.Add(itemId);
        return true;
    }

    public void GrantReward(int amount)
    {
        int bonus = Context.ServerRandom!.Next(10);
        State.Score += amount + bonus;
    }

    public int ItemCount() => State.Items.Count;   // LocalQuery — runs on the client only
}
```

---

## State Initialization (`[MetaInit]`)

Add a `[MetaInit]` method to your service implementation to initialize or migrate state. Two signatures are supported — the generator picks the matching call shape automatically:

```csharp
// Single-arg form (legacy)
[MetaInit] public Task<int> Init(int version) { ... }

// Two-arg form (0.19.0+) — also receives the target schema for this step
[MetaInit] public Task<int> Init(int version, int target) { ... }
```

Use the two-arg form when you have `[MetaStateVersion]` migration breakpoints (see [Per-Client Config Branches & State Migration](#per-client-config-branches--state-migration)). It lets each migration step branch by both source and target version:

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    [MetaInit]
    public Task<int> InitState(int version, int target)
    {
        if (version == 0)
        {
            // Fresh entity — one call, created directly at `target` with the current config
            State.Score = 0;
            State.Items = new List<string> { "starter-sword" };
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(target);
        }
        if (version < 2 && target >= 2)
        {
            // 1→2 migration of a persisted entity
            State.NewField = Config.NewFieldDefault;
            return Task.FromResult(2);
        }
        return Task.FromResult(version);
    }
}
```

A fresh entity gets one call targeting the highest schema its client allows; a persisted one gets one call per remaining step. If init returns less than `target`, the remaining steps still run — so with the ladder style a migration step must also be correct for a just-created entity.

**When `[MetaInit]` runs (changed in 0.19.0):**
- Activation no longer pre-migrates fresh entities. Init/migration is deferred to the first client `SubscribeAsync` or RPC call, capped to that client's resolved config branch — so a 1.x client never triggers a 2.0 migration on a fresh entity.
- For services with `[MetaInit]` but no `[MetaStateVersion]`, base init runs exactly once on first interaction.

**Available during `[MetaInit]`:**
- `State` — entity state to mutate
- `Context.Random` and `Context.ServerRandom` — deterministic randomness for init
- `Config` / `[ServiceConfig]` accessors — resolved for the client that triggered init, same as a method call from that client (never a historical branch)
- `Context.Version` / `Context.ConfigVersions` — current schema and the config versions

### Normalizing Loaded State (`IStateLoadedHook`)

When a member was added after old records were written, it loads as `null`. Fix it on load instead of bumping a schema version:

```csharp
public partial class GameState : ISharedState, IStateLoadedHook
{
    [MemoryPackOrder(5)] public List<string> Badges { get; set; } = new();

    public bool OnLoadedFromStorage()
    {
        if (Badges != null) return false;
        Badges = new List<string>();
        return true;   // changed — persist on deactivation
    }
}
```

- Server-only, once per entity activation, before `[MetaInit]`. The client always receives the already-normalized state.
- Return `true` when something changed — the entity is saved on deactivation even if nobody called it.
- Keep it idempotent and check for **absence** (`??=`), not emptiness — an empty list may be legitimate gameplay.
- Not for caches/indexes over state (they go stale on later changes) and not for versioned migrations (use `[MetaInit]`).

---

## Static Game Configuration

Define read-only config data (balance, level design, etc.) separately from entity state.

### 1. Define Config

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
public partial class GameConfig
{
    [Key(0), MemoryPackOrder(0)] public int MaxEnergy { get; set; } = 100;
    [Key(1), MemoryPackOrder(1)] public int StarterGold { get; set; } = 500;
}
```

### 2. Link to Service

```csharp
[MetaService(StateType = typeof(GameState))]
[ServiceConfig(typeof(GameConfig), "Config")]
public interface IGameService : IMetaService { ... }
```

`[ServiceConfig]` is repeatable — declare it more than once to give a service several independently-versioned configs, each with its own accessor name:

```csharp
[MetaService(StateType = typeof(GameState))]
[ServiceConfig(typeof(GameConfig), "Config")]
[ServiceConfig(typeof(SeasonConfig), "Season")]
public interface IGameService : IMetaService { ... }
```

`[ServiceConfig]` is the only way to bind a config (the older `[MetaService(ConfigType = …)]` / `DefaultConfig = true` were removed in 0.50.0). Register a client provider for each config type — `RegisterConfigProvider<GameConfig>(…)` — before subscribing.

### 3. Access in Code

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState))]
public partial class GameServiceImpl : IGameService
{
    // Auto-injected: protected GameConfig Config

    public bool BuyItem(string itemId, int price)
    {
        if (State.Gold < price) return false;
        State.Gold -= price;
        return true;
    }

    [MetaInit]
    public Task<int> InitState(int version)
    {
        if (version < 1)
        {
            State.Gold = Config.StarterGold;  // Config available during init
            return Task.FromResult(1);
        }
        return Task.FromResult(version);
    }
}
```

### 4. Server Config Provider

```csharp
public class GameConfigProvider : IMetaConfigProvider<GameConfig>
{
    public GameConfig GetConfig(MetaConfigVersion version) => /* fetch by version */;
    // Optional — the latest published patch of a branch (default: every branch is a single .0 patch).
    public MetaConfigVersion ResolveLatestMatching(int major, int minor) => new(major, minor, 0);
    public string? GetDownloadUrl(MetaConfigVersion version)
        => $"https://example.com/config/{version}";
}

// Register in DI:
services.AddSingleton<IMetaConfigProvider<GameConfig>>(new GameConfigProvider());
```

`MetaConfigVersion` is `Major.Minor.Patch`. `ResolveLatestMatching` answers a `[MetaConfigVersion]` rule whose config patch is `*` or `N+` (e.g. `1.6.*` → `1.6.17`). With Orleans, `BroadcastingConfigProvider<TConfig>` (registered by `ConfigureMeta()`) serves configs from the registry.

### 5. Config Admin & Bootstrap (0.27.0+ / 0.28.0)

The framework ships the full publish-side stack so a host wires it with one DI call instead of per-config registrations + a hand-rolled bootstrapper. The bootstrapper is **typed two-phase** (0.28.0): `GetVersionAsync<TConfig>` / `GetBytesAsync<TConfig>` are dispatched per `[MetaConfig]` type by the generator-emitted `IConfigCatalog` — `TConfig` is closed at the compile-time call site, no reflection, no `Type` arguments.

```csharp
siloBuilder.ConfigureServices(services =>
{
    services.ConfigureMeta(svc => { /* impls */ });

    services.ConfigureConfigs(o =>
    {
        // Project-side typed IConfigBootstrapper. Wizard emits ConfigBootstrapper.cs with one
        // typed branch per [MetaConfig] in the template (default-instance pattern). Swap each
        // branch for a real source (manifest, CDN, GDrive) when a content pipeline arrives.
        o.UseBootstrapper<ConfigBootstrapper>();

        // LoadIfEmpty — only seed when registry has nothing for that type.
        // LoadIfNew (default) — seed when the specific version isn't published yet.
        // LoadAlways — always run the bootstrapper (idempotent re-publish on identical bytes).
        o.Strategy = ConfigSeedStrategy.LoadIfNew;
    });
});
```

What this does, all in:

- The generator emits per-`[MetaConfig]` `BroadcastingConfigProvider<T>` registrations + a `GeneratedConfigCatalog` typed dispatcher — no hand-listing, no reflection.
- `ConfigBootstrapHostedService` runs on startup: catalog visits each entry typed, then `bootstrapper.GetVersionAsync<TConfig>` → strategy gate → `bootstrapper.GetBytesAsync<TConfig>(version)` → `IConfigRegistry.PublishIfChangedAsync<TConfig>` → audit row through `IConfigMetadataGrain` → broadcast provider warm-up.
- `DefaultClientVersionService` is auto-registered as `IConfigVersionResolver` + `IHostedService` — see *Client App Version* below.
- `IConfigAdminGrain` is auto-discovered by Orleans — admin tools join the cluster as a client and call it directly (no HTTP controller). Typed extensions (`admin.DownloadAsync<TConfig>(version)`, `admin.UploadAsync<TConfig>(...)`) live in `SharedMeta.Server.Core.Config.Admin.ConfigAdminGrainExtensions`.

**Bootstrapper choice.** Pick one per project:

```csharp
o.UseBootstrapper<ConfigBootstrapper>(); // project-side typed dispatcher (Wizard default)
o.UseDirectorySeed("data/drafts");       // built-in, read-only scan {root}/{Type.Name}/{M.m.p}.bin
o.UseBootstrapper<MyBootstrapper>();     // project-typed: implements IConfigBootstrapper
o.UseBootstrapper(new MyInstance());     // project instance
```

`IConfigBootstrapper` is two methods (`GetVersionAsync` returns the project's offered version or `null` to skip, `GetBytesAsync` materializes when a publish is decided) — implement directly for inline custom sources (embedded resources, internal CDN, etc.).

**Pre-bootstrap project work** (e.g. dev YAML → bin compile that feeds `UseDirectorySeed`): register your own `IHostedService` **before** `ConfigureConfigs`. `IHostedService.StartAsync` runs in registration order, so the prep step completes before `ConfigBootstrapHostedService` scans.

**Admin operations from any project tool joined to the cluster as a client:**

```csharp
var admin = cluster.GetGrain<IConfigAdminGrain>(0);
ConfigOverview[]  list      = await admin.ListConfigsAsync();
byte[]            bytes     = await admin.DownloadAsync(name, version);
ConfigOverview    afterPub  = await admin.UploadAsync(name, version, bytes, origin: "edit", publishedBy: user, notes: null);
bool              dropped   = await admin.UnpublishAsync(name, version, deletedBy: user);
```

### 6. Client App Version (0.27.0+)

Bind a `"ClientVersion"` section in `appsettings.json` and the framework's `DefaultClientVersionService` handles the three roles formerly stitched together project-side (current default, rejection gates, server build label):

```json
{
  "ClientVersion": {
    "Current": "0.1.0",
    "Min":     "",
    "Max":     "",
    "Server":  ""
  }
}
```

| Field | Role |
|---|---|
| `Current` | Bootstrap value for `ICurrentClientVersionGrain` (the cluster-wide `IConfigVersionResolver.CurrentClientVersion`). Admin overrides survive restarts. |
| `Min` / `Max` | Bootstrap mirror into `MetaTransportOptions.MinClientVersion` / `MaxClientVersion`. Runtime overrides flow through the existing `IVersionPolicyGrain` → `ClientVersionPolicy`. |
| `Server` | One-shot mirror into `MetaTransportOptions.ServerVersion`. Not runtime-managed (a "new server version" is a redeploy). |

Runtime control from admin tooling — one grain, four operations:

```csharp
var admin = cluster.GetGrain<IConfigAdminGrain>(0);
ClientVersionSnapshot snap = await admin.GetClientVersionsAsync();
await admin.SetCurrentClientVersionAsync("0.2.0", "release-bot");
await admin.SetMinClientVersionAsync("0.1.5", "release-bot");
await admin.SetMaxClientVersionAsync(null,    "release-bot");  // clear override
```

Cross-silo propagation: the admin grain pushes through to `ICurrentClientVersionGrain` / `IVersionPolicyGrain` and locally pokes `DefaultClientVersionService.SetCurrentLocally()` so the silo serving the admin request reflects the change immediately. Other silos pick it up via the 30-second background poll.

### Per-Client Config Branches & State Migration

> **Added in 0.19.0**: route connecting clients to their own config branch and migrate entity state schema gradually as live config advances. See the [framework guide](https://github.com/CoreGameIO/SharedMeta/blob/main/docs/GUIDE.md#per-client-config-branches--state-migration) for the full treatment.

#### Route clients to a config branch

Declare on the config class which client app version maps to which config:

```csharp
[MetaConfig]
[MemoryPackable, MessagePackObject]
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]   // 1.x clients → 1.x configs
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]   // 2.x clients → 2.x configs
public partial class GameConfig { … }
```

Pattern grammar — `Major.Minor.Patch`. Client side: `N` (exact), `N+` (N or higher), `x` / `*` (any); an omitted component means any. Config side: `N`, `x` (the client's value), and in the patch `*` (latest published) or `N+` (latest, at least N); an omitted component means 0. The most specific Client pattern wins, compared from Major; a duplicate Client pattern or a malformed component is a build error (`SMCFG001`/`SMCFG002`).

#### Schema migration breakpoints

Declare on a state class that schema N requires config ≥ X:

```csharp
[SharedState]
[MemoryPackable(GenerateType.VersionTolerant)]
[MetaStateVersion(2, "2.0", typeof(GameConfig))]   // schema 2 needs GameConfig >= 2.0
public partial class ProfileState : ISharedState { … }
```

Migration is **client-aware** — a 1.x client connecting to a fresh entity gets schema 1. A 2.x client creating a fresh entity gets it directly at schema 2. An existing entity migrates when its owner updates; a shared one when nobody on an old build is subscribed any more. Gifts, visits and server calls do not migrate the entity of a player who has not updated. The rules in full: [Which client version an entity runs under](https://github.com/CoreGameIO/SharedMeta/blob/main/docs/GUIDE.md#which-client-version-an-entity-runs-under). For a step declared `Breaking = true`, the per-entity `IsClientConfigCompatible` gate rejects subscribes from clients whose config branch can't satisfy the entity's persisted schema; non-breaking steps let them in.

#### Per-method controls

- **`[NoMigrate]`** — skip lazy migration; each gated config runs at the highest branch not requiring migration past the entity's schema. Use for methods that work on any schema.
- **`[MinStateVersion(N)]`** — the method never runs below schema N; the call is refused when the players of the entity have not updated. `GetServerApi<IService>(id, allowForcedMigration: true)` migrates anyway (administrative code).

```csharp
[MetaMethod(Mode = ExecutionMode.Server)]
[NoMigrate]
void DepositGift(GiftItem item);
```

#### MaxClientVersion + downgrade gate

```csharp
builder.Services.AddSingleton(new MetaTransportOptions
{
    ServerVersion    = "2.0.0",
    MinClientVersion = "1.1.0",
    MaxClientVersion = "2.0.*",   // accept any 2.0.x; reject 2.1+
    RequireAuthentication = true,
});
```

`IPlayerVersionGrain` records the highest version a player has connected with — subsequent connects with a lower major or minor version are rejected (downgrade prevention; a lower patch is accepted).

#### Entity Scope (`[EntityScope]`) — 0.21.0+

Declare the sharing model of an entity on its state class. Default (no attribute) = `Private`.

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

| Scope | Subscribers | Config-version pin | Optimistic? |
|---|---|---|---|
| `Private` | The owner, and whoever the access policy lets in | The owner's version; dropped when the last subscriber leaves | Safe |
| `Shared` | Any number (a joiner below a `[MetaConfigStructureBoundary]` the pin is past is force-patched) | The lowest allowed version among the subscribers | Safe |
| `Global` | Open subscribe gated on schema compatibility | **Never pinned** — always `IConfigVersionResolver.CurrentClientVersion`-resolved | Not safe for config-reading bodies — use Server / ServerPatch. With a declared config, `Optimistic` (the default) is a build error `SHMETA_OPT_GLOBAL`; opt out with `[MetaMethod(AllowOptimisticOnGlobal = true)]` for bodies that don't read config |

A `Private` entity whose id is not the player's id (a farm friends can visit) names its owner in the service implementation: `public string? GetOwnerPlayerId() => State.OwnerId;`.

Set up `MetaClientOptions.ClientAppVersion` on the client so server-side resolution can route per-client config branches:

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    PlayerId         = playerId,
    ClientAppVersion = "2.0.0",   // 0.21.0+ — stamped on SessionConnect + every RPC/subscribe
});
```

**0.27.0+**: `services.ConfigureConfigs(...)` auto-registers `DefaultClientVersionService` as `IConfigVersionResolver`, backed by `ICurrentClientVersionGrain` and bootstrapped from `appsettings.json "ClientVersion:Current"`. Only register your own when you need a non-passthrough `ResolveVersion` (A/B routing, staged rollouts):

```csharp
services.AddSingleton<IConfigVersionResolver>(new MyResolver());

public class MyResolver : IConfigVersionResolver
{
    public string CurrentClientVersion => "2.0.0";
    // Per config type, Private/Shared entities only; return another branch for A/B tests.
    public MetaConfigVersion ResolveVersion(string configTypeName, string stateTypeName, string entityId, MetaConfigVersion defaultVersion)
        => defaultVersion;
}
```

**Admin force-migrate:** drop support for an old config branch by iterating entity IDs and calling `entityGrain.ForceMigrateToFloorAsync("3.0.0")` on each. Runs the full `[MetaStateVersion]` migration ladder up to the floor's required schema, every step under the floor version's configs, and persists; returns `ForceMigrateOutcome`. An entity with live subscribers is skipped (`SkippedActiveSubscribers`) — retry later, or pass `evenWithSubscribers: true` when the old schema must not stay live (an exploit): their subscriptions are then revoked, and each client re-subscribes — getting the migrated state with the new schema's configs, or a refusal when a `Breaking` step excludes its version.

### Client-Side Config (0.15.0+)

Each `[ServiceConfig]` type is materialized by an `IClientMetaConfigProvider<TConfig>` registered on the resolver. Nothing is registered by default: subscribing to an entity whose service declares a config with no provider fails with an `InvalidOperationException` that names the type. Register one explicitly — `StaticConfigProvider<TConfig>` for the config compiled into shared code, or a downloading provider for server-driven configs.

> **Common mistake:** assuming `StaticConfigProvider` auto-updates on subscribe. It does not — `GetConfigAsync(version)` ignores the version argument and always returns the instance passed at construction. The server reports the pinned version, but the static provider returns the bundled object regardless. Server-side config changes only reach the client through `DownloadingConfigProvider` (or `CompositeConfigProvider` with a downloading primary).

To download from the server with disk caching, register a downloading provider before subscribing:

```csharp
resolver.RegisterConfigProvider<GameConfig>(new DownloadingConfigProvider<GameConfig>(
    urlResolver: client.ConfigDownloadUrlResolver,      // keyed by config type, not state type
    downloader: UnityConfigDownloader.DownloadAsync,
    serializer: client.Serializer,
    cache: new FileConfigCache<GameConfig>(Application.persistentDataPath + "/cfg", client.Serializer)));
resolver.RegisterAllServices();
```

`CompositeConfigProvider<TConfig>(primary, fallback)` chains two providers — typical use is to fall back to the bundled snapshot when the server is unreachable.

---

## Authentication

### Server Setup

```csharp
builder.Services.AddMetaAuth(options =>
{
    options.SecretKey = "your-secret-key-minimum-32-characters";
    options.AccessTokenLifetime  = TimeSpan.FromMinutes(30); // short — renewed via refresh (0.30.0+)
    options.RefreshTokenLifetime = TimeSpan.FromDays(30);
});
builder.Services.AddSingleton(new MetaTransportOptions { RequireAuthentication = true });
app.MapMetaAuth("/meta/auth"); // POST /meta/auth/login, …
```

### Identity Validation (0.37.1+)

`AddMetaAuth` also registers an `IPlayerIdentityValidator`, and `SessionConnect` uses it to reject a token whose player no longer exists. This matters after any auth-store wipe (fresh environment, dropped volume, deleted account): a JWT carries only a signature, an expiry and a `sub` claim, so it keeps authenticating until it expires. Without the check the server trusts the claim and creates empty entity state for a PlayerId nobody can log in as again.

On the client, `ConnectAsync` throws `MetaSessionConnectException` with `FailureReason == SessionConnectFailureReason.IdentityUnknown`. Nothing retries it automatically — a fresh login yields a new PlayerId, and the client was built for the old one. Drop the token and rebuild:

```csharp
try { await ConnectClientAsync(auth, deviceId, tokenStorage); }   // login + connection + MetaClient + ConnectAsync
catch (MetaSessionConnectException ex) when (ex.FailureReason == SessionConnectFailureReason.IdentityUnknown)
{
    MetaAuthClient.ClearToken(tokenStorage);
    Client?.Dispose();
    await ConnectClientAsync(auth, deviceId, tokenStorage);       // full login → new player
}
```

The wizard-generated `MetaGameClient` does exactly this.

The gate needs `RequireAuthentication = true` — without it the PlayerId is client-supplied, not claim-derived. Turn it off with `ValidatePlayerIdentity = false` if authenticated connections may legitimately carry identities your auth store doesn't hold (service accounts, externally minted tokens). Custom identity sources implement `IPlayerIdentityValidator` and register before `AddMetaAuth`.

### Token Expiry and Reconnect (0.37.2+)

The case that bites on mobile: the app sits in the background, the access token expires (default lifetime 30 min), the transport reconnects with the dead token and the handshake is rejected. For this to heal automatically you need a **provider-based** connection — a fixed token string is captured once and re-sent verbatim forever:

```csharp
var auth   = new MetaAuthClient(authUrl, new UnityMetaAuthProvider());
var tokens = new MetaTokenManager(auth, deviceId, tokenStorage);
var connection = new SignalRConnection(url, tokens.GetTokenAsync);   // provider, not a string
var client = new MetaClient(connection, serializer, new MetaClientOptions
{
    AccessTokenSource = tokens,
});
tokens.StartAutoRefresh();
```

With `AccessTokenSource` set, both the cold connect and the background reconnect re-acquire the token and retry the handshake once (the transport is re-dialled too — SignalR reads its token during the handshake). Refresh keeps the same PlayerId, so subscriptions survive.

On resume from background call `await tokens.GetTokenAsync()` yourself — the process is frozen while backgrounded, so the auto-refresh loop doesn't tick.

`AuthenticationRequired` (credential expired, account fine) recovers automatically. `IdentityUnknown` (account gone) does not — a full login yields a different PlayerId, which a live session can't adopt, so restart your boot/login flow.

### Client Login

Use `MetaAuthClient` — works on both Unity and .NET. One client per backend; it holds the auth URL and the provider that carries the calls:

```csharp
// Unity. On other .NET targets the provider argument may be omitted (HttpMetaAuthProvider).
var auth = new MetaAuthClient($"{serverUrl}/meta/auth", new UnityMetaAuthProvider());

// Simple login
var login = await auth.LoginAsync(deviceId);
var connection = new SignalRConnection($"{serverUrl}/meta", accessToken: login.Token);
var client = new MetaClient(connection, serializer, new MetaClientOptions { PlayerId = login.PlayerId });
```

### Token Caching

Reuse tokens across app sessions with `ITokenStorage`:

```csharp
// Unity: PlayerPrefsTokenStorage stores token in PlayerPrefs.
// Pass deviceId so dev builds running multiple instances on one device — or with random/
// rotating deviceIds (UseRandomDeviceId) — each get their own token slot. Without scoping,
// a fresh deviceId picks up a JWT cached for a previous PlayerId and reuses the wrong account.
ITokenStorage storage = new PlayerPrefsTokenStorage(deviceId);

// Returns cached token if still valid, otherwise makes login request
var login = await auth.EnsureAuthenticatedAsync(deviceId, storage);

// Logout — clears stored token
MetaAuthClient.ClearToken(storage);

// Reset device binding (0.10.1+) — force-unlinks deviceId from current player.
// Useful for "Reset progress" / "Switch account" buttons. Next login creates a new player.
// Works even when the device is the player's only auth key (unlike /unlink).
await auth.ResetDeviceAsync(deviceId, login.Token, storage);
```

For other platforms, implement `ITokenStorage` (3 methods: `Load`, `Save`, `Clear`).

### Token Refresh (0.30.0+)

Login returns a long-lived **refresh token** with the short access JWT. `EnsureAuthenticatedAsync` uses it automatically — when the access token has expired but the refresh token is still valid, it silently refreshes (rotating the token) instead of a full re-login. Nothing to change in the code above; just keep using `EnsureAuthenticatedAsync` with an `ITokenStorage`.

Server-side, refresh sessions are stored per-player (SHA-256-hashed) with **rotation + reuse detection** — replaying a used token revokes that whole session. Tune lifetimes via `AccessTokenLifetime` / `RefreshTokenLifetime`.

For **long sessions** that outlive the access token, drive the connection from a `MetaTokenManager` so a reconnect picks up a fresh token automatically:

```csharp
var tokens = new MetaTokenManager(auth, deviceId, storage);
tokens.StartAutoRefresh();                                            // optional: renew before expiry
var connection = new SignalRConnection($"{serverUrl}/meta", tokens.GetTokenAsync); // provider, not a fixed string
// HTTP transports: set AccessTokenProvider = tokens.GetTokenAsync on the connection options.
```

> **Unity note**: pass `new UnityMetaAuthProvider()` when you construct the `MetaAuthClient` — there is no auto-registration. Unity-dependent auth code (`PlayerPrefsTokenStorage`, `UnityMetaAuthProvider`) lives in the `SharedMeta.Auth.Client` assembly. If your asmdef has explicit references, add `SharedMeta.Auth.Client`.

> **Custom auth provider (0.9.3+)**: To bypass the HTTP auth flow entirely (local backend, Firebase, PlayFab, etc.), implement `IMetaAuthProvider` and hand it to the `MetaAuthClient` for that backend. See `SharedMeta.Backend.Local`'s `LocalMetaAuthProvider` for a reference implementation.

> **Switching between a local and a remote backend (0.38.0+)**: give each backend its own `MetaAuthClient` **and** its own token-storage scope — `new PlayerPrefsTokenStorage("local:" + deviceId)` vs `new PlayerPrefsTokenStorage(deviceId)`. Sharing a storage slot lets a local placeholder token overwrite the real JWT, and every connect is then rejected with "Authentication is required". Two log lines catch a mix-up: `[MetaAuth] Logging in at: … (via …)` names the provider that actually served the call, and `MetaTokenManager` warns when the cached token is not a JWT (`header.payload.signature`).

---

## Push-Based Change Tracking

Track state field changes for reactive UI binding. Client-only — zero server overhead.

### 1. Mark fields with `[Tracked]`

```csharp
[MemoryPackable, MessagePackObject]
public partial class GameState : ISharedState
{
    [Key(0), MemoryPackOrder(0), MemoryPackInclude, Tracked] private int _gold;
    [Key(1), MemoryPackOrder(1), MemoryPackInclude, Tracked] private int _health = 100;
    [Key(2), MemoryPackOrder(2)] public string Name { get; set; } = "";  // not tracked
}
```

Rules: field must be **private**, underscore-prefixed, with serialization attribute. Add `[MemoryPackInclude]` for MemoryPack. Generator creates public property (`_gold` → `Gold`) with tracking setter.

### 2. Subscribe to changes

```csharp
// Register once at startup
TrackedGameState.Register();
TrackedGameState.OnChanged += args =>
{
    if (args.HasChange((int)TrackingProperty.GameState_Gold))
    {
        var leaf = args.FindLeaf((int)TrackingProperty.GameState_Gold);
        if (leaf != null)
            goldText.text = $"Gold: {leaf.Value.NewValue.IntValue}";
    }
};

// Cleanup
TrackedGameState.Unregister();
```

Changes fire automatically after method execution (optimistic replay, server broadcast, reconnect). Multiple field changes in one method call are batched into a single notification.

Generated API clients also fire `OnStateMutated` after any state change — use it when you don't need per-field granularity:
```csharp
api.OnStateMutated += () => UpdateUI(api.State);
```

For a polling signal instead of a subscription, use `int MutationCount` (0.13.1+) — bumped on every mutation across every execution mode (Optimistic, CrossOptimistic, Server, ServerPatch, ServerReplace, broadcast, subscriber-event broadcast, reconnect). Since 0.14.0 the counter is **shared across every API client on the same entity** and tracks "anything happened to this entity" regardless of which service triggered it:
```csharp
if (api.MutationCount != _lastSeen) { _lastSeen = api.MutationCount; Refresh(); }
```
`OnStateMutated` fires on the same set of events; pick whichever fits — event for push, counter for polling. Without an ApiClient: `client.Resolver.GetStateContainer<TState>(entityId).MutationCount` exposes the same value, and `.OnMutated` exposes the same event.

### 3. Access config from client

```csharp
// After subscribing to an entity, get its resolved config
var config = client.GetEntityConfig<GameConfig>(entityId);
```

---

## Replay Events — Reacting to Other Players (0.41.0+)

`[Tracked]` tells you *what* changed. A replay event tells you *which method* caused it, with the
method's own arguments — the hook for a hit animation, a toast, a coin tween. Opt in per method:

```csharp
// Interface
[MetaMethod(ReplayEvents = ReplayEvents.Both)]   // None (default) | Before | After | Both
void Buy(int itemId);

// Unity view
shop.OnBuy_Replaying += id => _coinsBefore = shop.State.Coins;  // state before the change
shop.OnBuy_Replayed  += id => TweenCoins(_coinsBefore, shop.State.Coins);
```

- `Before` → `On{Method}_Replaying`, `After` → `On{Method}_Replayed`. A method already named
  `OnSomething` keeps its name (`OnMatchFound_Replayed`). Signature follows the parameters:
  `Action`, `Action<T>`, or `Action<(T1, T2)>`.
- Both fire on every broadcast of the method, `ServerPatch` / `ServerReplace` included. `Before`
  always sees pre-change state, whichever mode delivered it.
- Handlers are UI observers only — they never take part in shared logic and cannot desync. A
  `_Replaying` handler that throws is logged; broadcast delivery continues.
- `Query` / `LocalQuery` / `Signal` methods generate no events (they never reach the replay path).
- Unsubscribe on view teardown as with any C# event.

Opt-in because every declared event costs a delegate field on the API client — declare only what
the UI listens to. These events are the only way to observe a replay (the untyped
`Resolver.OnMethodReplayed` was removed).

> **Upgrading from 0.40.x:** `On{Method}_Replayed` used to exist for every method, and
> `[Subscribe]` (which never did anything) is deleted. An existing subscription stops compiling
> until the method declares `ReplayEvents = ReplayEvents.After` or `Both`; the error names it.

---

## Permissions — Cheats and Admin Tools (0.42.0+)

Gate a method behind an account-level entitlement. The typical use is exactly what it sounds like:
test cheats you can switch on for yourself, and moderation tools for your support staff.

```csharp
[assembly: DeclaredPermissions("Cheat", "Admin")]   // optional; makes a typo a build error

public interface ICheatService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Server)]
    [RequirePermission("Cheat")]
    void GrantGold(int amount);
}
```

**Grant from server code** (admin console, a one-off job, your own dev tooling):

```csharp
var entitlements = serviceProvider.GetRequiredService<IPlayerEntitlements>();
await entitlements.GrantAsync(playerId, new[] { "Cheat" });
```

Works out of the box — the framework stores one set per player and registers the store itself.

**In the Unity client:**

```csharp
// Hide the cheat panel for players who cannot use it
var held = client.Dispatcher.Permissions;
cheatPanel.SetActive(held?.Has("Cheat") == true);

// Fires when the server changes your entitlements while you are online
client.Dispatcher.PermissionsChanged += set => cheatPanel.SetActive(set.Has("Cheat"));

// Calling a gated method without the permission throws before anything is sent
try { await cheats.GrantGoldAsync(1000); }
catch (MetaPermissionDeniedException e) { Debug.Log($"needs {string.Join("/", e.Required)}"); }
```

The client-side check is a convenience. The server checks every gated call against its own store, so
a modified client gains nothing by skipping it.

**Do not use this for in-game roles** — clan leader, party host, guild officer. Those belong to the
entity's state, change through game logic, and are checked in the method body:

```csharp
if (Context.CallerId != State.LeaderId) return OperationResult.NoPermission;
```

Permissions are account facts with a separate write path that shared game logic cannot reach; that
separation is what keeps `Cheat` unreachable from a bug in ordinary gameplay code. To restrict who
may *subscribe* to an entity, use `EntityAccessPolicy.Authorized` — the two compose.

---

## When a Method Throws on the Server (0.43.0+)

An exception in a meta method is a bug, not a way to say "no". To refuse an action, return a value:

```csharp
[MetaMethod(SkipServerOnFalse = true)]
bool Buy(string itemId);

public bool Buy(string itemId)
{
    if (!Config.Items.TryGetValue(itemId, out var item)) return false;   // not Config.Items[itemId]
    if (State.Gold < item.Price) return false;
    State.Gold -= item.Price;
    return true;
}
```

If a method does throw on the server, nothing is rolled back — the framework keeps everyone in sync
instead:

- every client subscribed to the entity receives the server's resulting state, including whatever
  the method changed before throwing, and replaces its own (your Optimistic prediction included);
- your `await` throws as usual, and by then the state you read is already the server's;
- the failed call is not saved — storage keeps the state from before it until the next successful call.

Each failure sends the whole state to every subscriber. Never let client input make a method throw
(a missing id, an out-of-range index): on a shared entity one player could flood everyone.

---

## Calls That Must Survive a Server Crash (0.51.0+)

When a silo goes down, the client's session is lost. Calls that wait for an answer then fail with
`SessionLostException`: the server cannot tell which of them were already applied. To keep them, mark
them idempotent and opt in on the client:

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

- The entity remembers which of your calls it already applied, in the same save as their effect, so a
  resend is never applied twice.
- The kept calls are sent again in the new session, in the order you made them. Calls not marked
  idempotent still fail.
- Only Optimistic and CrossOptimistic (0.56.0+) methods can be idempotent (the generator reports
  `SHMETA_IDEMPOTENT_MODE` otherwise).

By default the game starts over after a lost session (0.56.0+): all API clients are dropped, and
`OnConnectionStatusChanged(Connected, "Session restarted")` tells you to open your entities again. The
event can come from a transport thread, so set a flag and call the same method as after the first connect
from your game loop:

```csharp
client.OnConnectionStatusChanged += (status, detail) =>
{
    if (status == ConnectionStatus.Connected && detail == "Session restarted")
        _openGame = true;   // Update() then calls OpenGameAsync()
};
```

A dropped connection alone is not a lost session: the client resumes it and keeps your API clients. The
server can replace a state then, and no tracked-field events fire for that: redraw everything on the API
client's `OnStateRefreshed`.

---

## Playing Offline (0.56.0+)

Off by default. With `Offline` set, Optimistic and CrossOptimistic calls keep working without a network
and are sent in order when it is back. With `Storage` they also survive closing the app:

```csharp
var client = new MetaClient(connection, serializer, new MetaClientOptions   // on the main thread
{
    PlayerId = playerId,
    ClientAppVersion = Application.version,
    Offline = new OfflineQueueOptions
    {
        Storage = new FileOfflineStorage(OfflineStoragePath.GetDefaultDirectory()),
    }
});

// Starts at once from the data saved on the device and connects in the background.
var boot = await client.StartOfflineFirstAsync();
if (boot == OfflineConnectResult.NoOfflineCache ||
    boot == OfflineConnectResult.RequiresOnlineDrainForUpgrade)
    await client.ConnectAsync();   // first launch, or progress of the previous build to send first
```

`OfflineStoragePath` is in the `SharedMeta.Client.Config` assembly: add it to your asmdef references.

1. **Allow it on the server.** Calls made offline then run at the time the player made them, up to this
   long ago, so timers and energy come out as the player saw them. Set it on every silo of the cluster:

```csharp
services.Configure<EntityGrainOptions>(o => o.OfflineReplayWindow = TimeSpan.FromHours(24));
```

   Do not turn it off or forget it on a live game's server: a player who connects then loses the progress made offline and
   not sent yet, and it cannot be restored. The game is told through
   `IOfflineSyncListener.OnOfflineProgressRefused`.
2. **Mark the methods `Idempotent = true`.** Only such calls are saved on the device, and the server
   applies each of them once, however often it is sent.
3. **Save when the app is paused**, online too:

```csharp
void OnApplicationPause(bool paused)
{
    if (paused) _ = client.SaveOfflineCheckpointsAsync();
}

void OnApplicationFocus(bool focused)
{
    if (focused && client.IsWaitingForNetwork) _ = client.TryReconnectNowAsync();
}
```

4. **Show the state of the network.** `OnConnectionStatusChanged` reports `WaitingForNetwork` while the
   client waits for it. Server calls (rewards, purchases) wait too, so show that instead of a frozen button.
5. **Guard elapsed time** with `Math.Max(0, now - state.StartedAt)`. A call made offline can run after a
   gift from the server or another player's move that has a later time.

- Only `EntityScope.Private` states are saved by default. Rooms, clans and other shared entities stay in
  memory.
- After an app update the progress of the old build is sent first. If the server cannot take it,
  `ConnectAsync` throws `OfflineWalDrainException` and the progress stays on the device. Let the player
  decide whether to drop it with `DiscardOfflineProgressAsync()`.
- `FileOfflineStorage` is not supported on WebGL.
- The server has to be on 0.56 or newer; an older one counts as not allowing offline play.

The Unity Expedition example plays offline: it saves on the device, starts without a network and
disables the buttons that need the server.

---

## Holding a Service Reference (`MetaRef<T>`, 0.40.0+)

Do **not** cache an API client in a field or a DI singleton. Disconnecting an entity — and a
session restart, after a lost session or when the player logs in from another device — disposes
every API client on that connection, and nothing re-subscribes on its own. The cached instance is
then dead.

Hold a `MetaRef<T>` instead. It stores the lookup key, not the client, and re-resolves on each
access, so it keeps working across disconnects:

```csharp
// UserOwned service — follows client.PlayerId, so it survives a relogin
MetaRef<ProfileServiceApiClient> profile = client.PlayerRef<ProfileServiceApiClient>();

await profile.GetAsync();           // subscribes on first use; sync + alloc-free afterwards
profile.Current?.DoThingSync();     // null when not subscribed or the connection was dropped

// Explicit entity
MetaRef<ClanServiceApiClient> clan = client.Ref<ClanServiceApiClient>(clanId);
```

Each assembly also gets a generated `MetaRefs` container with one property per service — a ready
handle for `UserOwned` services, a `MetaRefFactory<T>` for the rest, whose entity id isn't known
at startup. Register it once with your DI container:

```csharp
var refs = new MyGame.Shared.Client.MetaRefs(client);

refs.ProfileService.Current?.DoThingSync();   // MetaRef<T>
var clan = refs.ClanService.For(clanId);      // MetaRefFactory<T> — hold the result
```

`For(entityId)` allocates a handle per call, so resolve it once when the id arrives rather than
inside `Update()`.

To re-subscribe after a connection dies (and to grey out the UI while you do):

```csharp
client.ConnectionInvalidated += (entityId, stateType) => { /* re-subscribe */ };
```

If you still use a client captured before the connection died, **every changing call** throws
`ObjectDisposedException` naming the service, method and entity. `Optimistic` calls throw as well, before
they change anything locally, so the state stays correct.

Reads (`LocalQuery`, `{Method}Sync()`) and properties keep working: cleanup and recovery code needs them.
A client used only for reads therefore goes on returning data frozen at the moment of the disconnect. Use
`MetaRef` for this case.

`GetServiceAsync` / `MetaRef<T>.GetAsync()` for one entity may be called concurrently, for example from
your handler of the connect and from UI initialization. They share one subscribe, and everyone asking for
the same client type gets the same instance. If the entity is disconnected (`DisconnectAsync` or a session
restart) while the subscribe is under way, all waiting calls end at once with
`OperationCanceledException`, and nothing is cached.

## Execution Modes

| Mode | Behavior | Use For |
|------|----------|---------|
| **Optimistic** | Client executes immediately, server validates. A mismatch is reported as a desync (`DesyncException`, desync report); the local state is replaced only when the server's call failed (`OnStateResync`). | UI-responsive actions (move, play card, buy item) |
| **Server** | Client waits for server response. | Loot drops, matchmaking, hidden state, ServerRandom |
| **LocalQuery** | Client-only read over the subscribed state, no RPC sent, must not mutate. | UI previews, client-side filtering |
| **CrossOptimistic** | Like Optimistic, but the method also touches other `ISharedState` entities owned by the same player. | Split-profile patterns where one player's data spans multiple states (Profile + Inventory + Quest, etc.). Do not use against entities mutated by other clients. |
| **ServerPatch** | Server sends state diffs instead of full state. | Large state optimization, bandwidth savings |
| **ServerReplace** | Server sends full serialized state. Client replaces state wholesale. | Full state regeneration (map gen, full reset) |

### Query Calls (No Subscription)

Call any entity method without subscribing — lightweight read-only RPC:

```csharp
// In service interface:
[MetaMethod(Mode = ExecutionMode.Query)]
Task<PlayerBriefInfo> GetBriefInfo();

[MetaMethod(Mode = ExecutionMode.Query, OpenAccess = true)]  // bypasses access policy
Task<PlayerBriefInfo> GetPublicInfo();

// Client usage (generated QueryApi):
// Create once
var profileQuery = new ProfileServiceQueryApi(connection, serializer);
// Per-entity proxy
var api = profileQuery.EntityApi("player-123");
var info = await api.GetBriefInfoAsync();
```

- No state sync, broadcasts, replay, or persistence
- `OpenAccess = true` bypasses EntityAccessPolicy for public data
- Query methods must return a value (not void)

### Signal Methods (Fire-and-Forget)

One-way RPC — client does not wait, server does not respond. Use for heartbeat, telemetry, and notifications that do not mutate shared state:

```csharp
// In service interface:
[MetaMethod(Mode = ExecutionMode.Signal)]
void NotifyHeartbeat(long clientTicks);

// Client usage (generated synchronous Signal overload):
api.NotifyHeartbeatSignal(DateTime.UtcNow.Ticks);  // returns instantly, no await
```

- Void return only; no RequestId tracking, no retry, no broadcast
- Server executes read-only: no sequence increment, no persistence, no broadcasts
- `[ServerMetaService]` bridges may be called from signal bodies (real side-effects happen, but recording is silently discarded — there is no replay payload)
- `EntityAccessPolicy` is still enforced (same as regular methods)
- Cannot combine with `Query`, explicit non-default `Mode`, or `Sync`
- Legacy `[MetaMethod(Signal = true)]` bool is deprecated (`CS0618`); migrate to `Mode = ExecutionMode.Signal`

**Transport shape:** InProcess dispatches directly to the grain; SignalR uses `HubConnection.SendAsync` (no wire-level ACK awaited); HttpPolling `POST /meta-http/signal` → `202 Accepted` before execution completes.

### Notification Methods (Entity → Entity Fire-and-Forget) — 0.22.0+

Peer of Signal on the **cross-entity axis**: Signal = client → entity fire-and-forget, Notification = entity → entity fire-and-forget. Use when one service wants to inform another entity about a state change without paying for a grain-to-grain round-trip.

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

- Method must return `void`, `Task` or `ValueTask` (no value)
- Implicit `GenerateClientApi = false` — clients never originate notifications
- Caller never observes the target's result; errors in target are logged server-side only
- Two caller forms: `Task {Method}Async(args)` (same shape as a Server method; completes when the call is sent) and synchronous `void {Method}(args)`. Prefer the synchronous one to `_ = …Async(...)`: if the method stops being a Notification, it disappears and the call site fails to compile
- On a same-entity target, a synchronous call to an async body that has not finished by the time it returns throws — await `…Async` there
- Server-side runs through Orleans `[OneWay]` grain entry — source grain does not wait

**Do not use** when caller reads target state after the call, or needs transactional consistency, or needs to react to target's failure.

See [docs/GUIDE.md § Notification Methods](../docs/GUIDE.md#notification-methods-entity--entity-fire-and-forget--0220) for the full contract + perf numbers.

---

## ServerPatch: What Reaches the Patch

ServerPatch, force-patch (an old client receiving a fixed method's result) and deep desync send a diff of the state instead of a replay. The server runs a generated copy of your service in which `State` is a tracking wrapper; ordinary `State.X = …` code works unchanged.

| Change | In the patch |
|---|---|
| a field | that field |
| `List<T>` | insert / remove / set / clear ops; writes into an element ship only its changed fields |
| `Dictionary<K, V>` | per entry: a write into a value ships that entry's fields, set / add the entry, remove a removal, `Clear` an op |
| `HashSet<T>` | per item; bulk operations (`UnionWith`, `RemoveWhere`…) the whole set |
| `T[]` | per element |
| an object handed to code the copy cannot follow | the whole object |

Reading creates nothing: iterating `State.Npcs.Values` adds nothing to the patch.

The build tells you where the patch is coarser than it could be — it is still correct there, only larger:

- **SMPATCH002** — a state object reaches code taking the raw type: a helper in a non-`partial` class, another assembly, a raw field. The fix is named in the warning: make the helper class `partial` (its static helpers then get tracked overloads), add a wrapper overload, or mark the parameter `[PatchWhole]` to accept the whole object and silence the warning.
- **SMPATCH001** — a member type the generator cannot wrap (non-public setter, ref indexer, own API, such as an `EnumArray`). Write a `[PatchAdapter]` for it: a `partial` class deriving `PatchAdapter<T>` exposing the API your services use and calling `MarkChanged()` on writes. See [docs/GUIDE.md § Deep Desync Detection](../docs/GUIDE.md#deep-desync-detection-070), "Opaque types and `[PatchAdapter]`", for an example.
- **SMPATCH003** — in-place changes the wrapper cannot see at all: a collection of collections, abstract / interface elements, a struct holding a mutable reference, `Queue` / `Stack` / `SortedDictionary`, a `[Tracked]` field of a collection or class type. Assign a new value instead of changing it in place.
- **SMHASH001** — a state type the canonical state hash cannot walk holds a dictionary or set; implement `ICanonicalHashable` on it.

Opt a service out with `[MetaService(PatchTracking = false)]`; force-patch clients are then refused instead of being served an empty patch.

**Fixing a method while old builds are live:** keep its arguments, replace the body and raise `[MetaMethod(Version = …)]`, without keeping the old version. Old builds then receive the new result as a patch until they update. This applies to every method clients run or replay, server-only and `Notification` methods included; `ServerPatch` / `ServerReplace` methods need no bump.

---

## Calling a Service from Server Code (0.35.0+)

Admin tools, framework grains and background jobs run outside any meta call, so they have no `Context` and no cross-entity accessor. The generator emits a typed server-side API for every service that declares a `StateType`:

```csharp
await grainFactory.GetServerApi<IProfileService>(playerId).AddResourcesAsync("gold", 500);
```

The call dispatches through the entity grain like any other: state changes are recorded, broadcast to every subscriber and persisted, so a connected player sees the effect right away. The entity doesn't need to be active — a cold one activates, migrates and persists.

**Admin-only methods** are ordinary meta methods that clients cannot call:

```csharp
[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]
void AddResources(string resource, int amount);
```

`GenerateClientApi = false` means no client API is generated **and** the server rejects a forged client packet — while the server API still exposes the method. Authorization is up to you: reaching this API already means running inside the silo. For a web admin panel, add a thin ASP.NET endpoint in the silo host and call the server API from it.

This code is server-only — it compiles in your server project and is fenced out of Unity/client builds, which have no Orleans.

---

## Deterministic Random

**Never use `System.Random` in shared logic.** It causes desyncs.

```csharp
// Optimistic random — identical on client and server
int roll = Context.Random!.Next(6) + 1;
float chance = Context.Random!.NextFloat();

// Server random — generated on server, replayed on client
int loot = Context.ServerRandom!.Next(100);
```

- `Context.Random` — xoshiro128**, same seed on both sides
- `Context.ServerRandom` — recorded on server, replayed on client via payload

### Named random streams — `[NamedRandom]`

Declare independent streams on the state when different mechanics must not share scroll position (adding a call to one system should not shift values in another):

```csharp
[SharedState]
[NamedRandom("Combat")]
[NamedRandom("Loot")]
[NamedRandom("MapGen", Seed = "map-v2")]  // pin seed across entities
public partial class GameState : ISharedState { ... }
```

The generator emits a typed property per attribute on every service `Context` partial for this state:

```csharp
int dmg  = CombatRandom.Next(100);      // independent from Loot / MapGen
int item = LootRandom.Next(drops.Count);
float h  = MapGenRandom.NextFloat();
```

Same algorithm and seed on server and client — optimistic methods see identical values on both sides. Persisted per-entity, transmitted on subscribe, and caught up on `ServerPatch` / broadcast replay via per-index scroll deltas.

**Add new `[NamedRandom]` attributes at the end.** Streams are stored by position: in entities already saved, a reorder swaps them, and an attribute inserted or removed above others shifts them all.

Keep `Context.Random` for the common case of one logical stream; reach for `[NamedRandom]` when mechanics need isolation.

---

## Server Time

```csharp
long now = Context.ServerTimeTicks;  // UTC ticks, synced with server
```

Available in all execution modes. Use for time-based mechanics (cooldowns, timers).

---

## Deterministic Math (Fixed-Point)

`float`/`double` arithmetic is **not deterministic** across platforms. For non-integer math in shared logic (Optimistic/CrossOptimistic), use the `Fp` fixed-point type from [CoreGame.FixedPoint](https://github.com/CoreGameIO/SharedLibs/tree/main/FixedPoint):

| Platform | Install |
|----------|---------|
| .NET | [`dotnet add package CoreGame.FixedPoint`](https://www.nuget.org/packages/CoreGame.FixedPoint) |
| Unity | UPM → Add by git URL: `https://github.com/CoreGameIO/SharedLibs.git#upm/fixedpoint` |

```csharp
using CoreGame.FixedPoint;

// Fp is Q48.16, backed by long — fully deterministic
[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject]
public partial class UnitState : ISharedState
{
    [Key(0), MemoryPackOrder(0)] public Fp PositionX { get; set; }
    [Key(1), MemoryPackOrder(1)] public Fp Speed { get; set; }
}

// In service
public void Move(Fp dx)
{
    State.PositionX += dx * State.Speed;
    Fp dist = FpMath.Sqrt(x * x + y * y);
}
```

`Fp` has built-in MemoryPack/MessagePack serialization — use it directly in state fields.

---

## Dictionary and HashSet Iteration Order

The order in which a `Dictionary` or `HashSet` enumerates is the history of its inserts and removals, not its content — and it is **not replicated**. A client that got the entity from a snapshot, or received dictionary changes per entry, can hold the same entries in a different order than the server. Logic that depends on the order (first match, a random draw per element, float sums, appending to a list) desyncs.

```csharp
// ✗ the winner depends on the enumeration order
var first = State.Players.Values.First(p => p.Ready);

// ✓ a defined order
var first = State.Players.OrderBy(kv => kv.Key).First(kv => kv.Value.Ready).Value;

// ✓ the result does not depend on the order — say so
int ready = 0;
foreach (var p in State.Players.Values.Unordered())
    if (p.Ready) ready++;
```

The analyzer checks client-run code (Optimistic, Server — the client replays the body — CrossOptimistic, and the methods they call) for loops and queries over dictionaries and sets that come from state:

| Code | Reported for |
|---|---|
| SMORDER001 | `First` / `ElementAt` / `Take` / `ToList` / `MinBy` / float `Sum`… without `OrderBy` |
| SMORDER002 | `foreach` |
| SMORDER003 | inside an `.Unordered()` loop: a random draw, a float accumulation, appending to a list |

`.Unordered()` is a no-allocation marker. Method arguments and configs are not reported: both sides deserialize them identically. Desync tooling (`DeepStateCheck`, deep desync) compares content and does not flag order alone.

---

## Service Dependencies

Inject other services via the `[MetaServiceImpl]` attribute:

```csharp
[MetaServiceImpl(typeof(IGameService), typeof(GameState), typeof(IRandomService))]
public partial class GameServiceImpl : IGameService
{
    // Auto-injected: IRandomService RandomService
}
```

---

## Cross-Entity Calls

```csharp
// The impl declares the dependency: [MetaServiceImpl(typeof(IProfileService), typeof(ProfileState), typeof(IInventoryService))]
[MetaMethod(Mode = ExecutionMode.CrossOptimistic)]
Task<bool> BuyItem(int itemId);

public async Task<bool> BuyItem(int itemId)
{
    State.Coins -= Price(itemId);
    await GetIInventoryService(Context.CallerId!).AddItemAsync(itemId); // target addressed explicitly
    return true;
}
```

The target is whatever entity id is passed to the generated `GetI{Service}(targetEntityId)` accessor — no parameter is picked automatically. On the server the call goes to the target entity's grain; on the client (CrossOptimistic) it runs locally on the subscribed target. CrossOptimistic is meant for one player's data split across several states (profile + inventory), not for entities other clients mutate.

### Sibling Services on the Same Entity (0.20.0)

A "sibling" is another `[MetaServiceImpl]` hosted on the same `TState` — both impls live in the same entity grain. 0.20.0 dispatches sibling calls in-process (typed C#, no serialization, no grain RPC) while keeping the existing cross-entity API intact.

**Implicit (gift-to-anyone with possible self-id):** declare the sibling service as a dep, the existing cross-entity getter handles self-detect:

```csharp
[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState),
    typeof(IInventoryService))]                 // declare InventoryService dep
public partial class ProfileService : IProfileService
{
    public async Task SendGift(string targetEntityId, int itemId)
    {
        // Self-id → typed in-process call to the cached sibling impl. Other id →
        // real cross-entity grain RPC. Same line of code handles both.
        await GetIInventoryService(targetEntityId).GrantItemAsync(itemId);
    }
}
```

This fixes the "gift-to-self deadlock" — pre-0.20.0 the call hung because Orleans grain RPC into a non-reentrant grain stalls awaiting itself.

**Explicit (this entity's own sibling):** the generator emits an async accessor that returns the original interface (sync methods stay sync) and resolves the callee's typed `Config` per-service:

```csharp
public async Task ApplyDailyBonus()
{
    var inv = await GetIInventoryServiceSiblingAsync();
    inv.GrantItem("daily_bonus", 1);
    State.LastBonusUtc = Context.ServerTimeTicks;
}
```

The await resolves the callee's typed `Config` through its own `IMetaConfigProvider<TConfig>`. Multi-config siblings (different `[MetaConfig]` types on the same state) each see their own typed config branch.

**What's preserved** across the sibling boundary: state, randoms (`Context.Random`/`ServerRandom`/named), `PatchWrapper`, `ChangeTracker`, and by-reference args. **What's not** (by design): `[Transformer]` Box/Unbox (transformers are a serialization-boundary concern; sibling-bypass skips it), implicit rollback on exception (sibling shares the outer's mutation pipeline — partial mutations stay if a sibling throws).

**Required:** every dep declared in `[MetaServiceImpl(..., typeof(IDep))]` MUST carry `[MetaService(StateType = typeof(...))]` on the dep interface — otherwise the generator emits `#error`.

**Hiding sibling-only / cross-entity-only methods from clients:** mark them `[MetaMethod(GenerateClientApi = false)]`. As of 0.20.0, this both suppresses client API generation **and** rejects forged client RPCs server-side (a modified client crafting an `RpcCallRequest` with the matching service+method gets `"... is not callable from clients"`). Cross-entity (`HandleCallFromEntityAsync`) and sibling-bypass paths are server-internal and continue to work — the trust boundary is the public method on the calling entity, which authorized the originating client through its own access policy.

### Read-Only Method Calls

```csharp
[MetaMethod(Mode = ExecutionMode.Query)]
int GetMemberCount();                         // on IClanService

// In a service that declares IClanService as a dependency:
int members = await GetIClanService(State.ClanId).GetMemberCountAsync();
```

A cross-entity call to a `Query` method is a read: the target does not advance its sequence, broadcast to its subscribers or persist. The result is recorded into the caller's replay, so it reaches every subscriber of the **caller** — return only what they may see (no access-policy check runs on the target, as for any cross-entity call). Cheaper than `GetState` when a projection is enough.

### Read-Only State Access

```csharp
// Read another entity's state (no method call, no mutation)
var otherState = await Context.GetState<ShardState>("shard_north");
```

System method on `MetaContext`. Server reads via `[AlwaysInterleave]` grain method (deadlock-safe). Result recorded for deterministic client replay. Returns `null` if entity type is unknown.

### Mid-Method State Persistence

```csharp
// Force-persist entity state at this point (server: saves to storage, client: no-op)
await Context.SaveStateAsync();
```

Use for pseudo-transactional patterns: mutate state → checkpoint → send acknowledgement to another entity. If the grain crashes after `SaveStateAsync()` but before the ACK, the saved state survives and the client can retry the ACK on reconnect.

---

## Triggers & Subscribers

### Triggers (run after another method when a condition holds)
```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    void AddXp(int amount);

    [Trigger(On = "AddXp", Condition = "CanLevelUp")]
    void LevelUp();
}

// Impl: public bool CanLevelUp() => State.Xp >= State.NextLevelXp;
```
The trigger runs on the server after `AddXp`; clients replay it with the call (or receive its patch).
For a server-to-client callback use a framework contract or a `GenerateClientApi = false`
server-mode method below.

### Framework contracts (e.g. matchmaking)
Inherit the contract on the service interface, and mark each implementing method
`[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]` on the impl class — the
declarations live in the framework assembly, so the attribute has to sit on your implementation.
```csharp
[MetaService(StateType = typeof(ProfileState))]
public interface IProfileService : IMetaService, ILobbyListener { }

[MetaServiceImpl(typeof(IProfileService), typeof(ProfileState))]
public partial class ProfileService : IProfileService
{
    [MetaMethod(Alias = "OnMatchFound", Mode = ExecutionMode.Server, GenerateClientApi = false)]
    public void OnMatchFound(MatchFoundEvent e) => State.CurrentGameId = e.MatchId;
}
```
Server code reaches the service through the generated mirror of the contract — inject it once,
pass the entity id per call:
```csharp
await _players.OnMatchFoundAsync(entityId, evt);
```

---

## Server Runner (Unity Editor)

Launch and manage the server directly from Unity without switching to a terminal.

**Open:** `Tools > SharedMeta > Server Runner`

### Setup
1. Click **"..."** to browse to your server `.csproj` file (e.g., `MyGame.Server/MyGame.Server.csproj`)
2. If you used the Project Wizard, the path is auto-detected

### Controls
- **Start** — runs `dotnet run --project <your.csproj>` and streams console output
- **Stop** — terminates the server process (including Orleans silo)
- **Clear** — clears the console log
- **IDE** — opens the server solution in your default IDE (Rider, Visual Studio, VS Code)
- **Reveal** — opens the server project folder in file explorer

### Features
- Console output with color-coded errors (red) and warnings (yellow)
- Search/filter console output
- Auto-scroll toggle
- Status indicator: Stopped / Starting / Running / Stopping
- **Survives domain reload** — the server keeps running when scripts recompile or you enter Play mode
- **Extra Args** field for additional CLI arguments (e.g., `--configuration Release`)
- Server is automatically stopped when Unity Editor closes

---

## Inspector & MCP — Seeing What the Server Did (0.49.0+, preview)

A server-side module: nothing changes in the Unity project or the shared code. Add `CoreGame.SharedMeta.Inspector` and `CoreGame.SharedMeta.Inspector.Mcp` to the **server** project:

```csharp
builder.Services.AddSharedMetaInspector();
builder.Services.AddSharedMetaInspectorMcp();
// after builder.Build():
app.MapSharedMetaInspectorMcp("/mcp");
app.MapSharedMetaInspectorUi("/inspector", "/mcp");
```

Start the server (e.g. from the Server Runner), open `http://localhost:<port>/inspector/`, watch the entity you are testing at level `Full`, then play in the Editor: the timeline shows every call your client made, what the server computed, the state after each step, and what it sent to other entities and players. AI agents connect to the same data over MCP: `claude mcp add --transport http mygame http://localhost:<port>/mcp`.

Capture is off until you watch something, and the endpoint accepts localhost only by default. Preview: tool names and options may change in minor versions. Full guide: [docs/INSPECTOR.md](https://github.com/CoreGameIO/SharedMeta/blob/main/docs/INSPECTOR.md).

---

## Rider Plugin (optional)

[`SharedLibs/RiderPlugin`](https://github.com/CoreGameIO/SharedLibs/tree/main/RiderPlugin) is a Rider plugin that links each `[MetaMethod]` on a `[MetaService]` interface to every method generated for it (`*ApiClient.{Name}Async / Sync / Signal`, `*EntityQueryApi.{Name}Async`, the `{I}EntityCaller` cross-entity proxy and its three runtime impls). With it installed:

- **Find Usages** on the interface method also returns every call site that goes through any generated layer — and vice versa.
- **Ctrl+Click / Go to Declaration** offers the original `[MetaMethod]` as an additional jump target on generated client methods.

Discovery is attribute-driven via `[GeneratedFromMetaMethod]`, which the SharedMeta source generator emits on every mirror starting with version 0.16.0 — so older generated code is invisible to the plugin until you rebuild.

**Install:** grab the pre-built zip from [`SharedLibs/RiderPlugin/dist/`](https://github.com/CoreGameIO/SharedLibs/tree/main/RiderPlugin/dist) (or build it locally with `./gradlew buildPlugin` per the project README), then **Settings → Plugins → ⚙ → Install Plugin from Disk…** and restart Rider.

---

## Checklist: Adding a New Method

1. Add method to `[MetaService]` interface with `[MetaMethod(Mode = ...)]`
2. Implement in `[MetaServiceImpl]` class
3. If using new argument/return types — add `[MemoryPackable, MessagePackObject]` + `[Key(n), MemoryPackOrder(n)]`
4. Build shared project (generator runs automatically)
5. On client: use the generated `{Service}ApiClient` to call the method

## Checklist: Adding a New Service

1. Create `[MetaService]` interface extending `IMetaService`
2. Create `[MetaServiceImpl]` class (must be `partial`)
3. Register in server DI: `services.ConfigureMeta(svc => svc.AddTransient<IMyService, MyServiceImpl>());`
4. On client: `client.Resolver.RegisterAllServices();` (generated)
5. Build both projects

## Checklist: Adding a New Entity Type

1. Create new state class implementing `ISharedState`
2. Create services for that state type
3. Register provider on server via generated `ServerMetaConfiguration`
4. Subscribe on client by resolving a service of that state: `await client.GetServiceAsync<MyServiceApiClient>(entityId)` (or hold a `MetaRef<T>`)

## Read-only validator (0.29.1+)

For every `[MetaServiceImpl]` method whose interface declaration has `Mode = ExecutionMode.LocalQuery` or `Mode = ExecutionMode.Query`, the generator walks the body syntactically and emits `#error` diagnostics for contract violations. Default: on.

### Coverage

| Pattern | Caught |
|---|---|
| Direct assignment to State (`State.X = …`, `State.X.Y[i] = …`, `State.X[k] = v`) | ✅ |
| Collection mutators on State — `State.X.{Add\|AddRange\|Remove\|RemoveAt\|RemoveAll\|RemoveRange\|Insert\|InsertRange\|Clear\|Sort\|Reverse\|Enqueue\|Dequeue\|Push\|Pop\|TrimExcess\|EnsureCapacity\|TryAdd}(...)` | ✅ |
| `Context.Random`, `Context.ServerRandom` consumption | ✅ |
| Generator-emitted `{Name}Random` accessors (`[NamedRandom]`) consumption | ✅ |
| Cross-entity calls — `GetI{Service}(entityId).{Method}(...)` pattern | ✅ |
| Class-level State aliases — `private GameState profile;`, `protected GameState S => State;`, etc. (any field/property typed as the impl's state) | ✅ |
| Local-variable State aliases — `var p = State;`, `var c = State.Cards;`, `foreach (var x in State.Cells)`, `out var v` from `State.Map.TryGetValue(k, out var v)` | ✅ |
| Same-class helper recursion — walks helpers in the same `[MetaServiceImpl]` class (depth limit 5, visited set) so violations behind `=> CountStuff();` surface with both FQNs | ✅ |
| Helpers in **other** classes (cross-file) | ❌ |
| Local **reassignment** (`var p = State; p = otherThing; p.X = 1;` — false positive, walker still treats `p` as State) | ❌ (Level-2 control-flow, deferred) |
| Virtual override targets, delegate-invoked callbacks, reflection (`GetField/SetValue`) | ❌ |
| User-defined collection mutator names (`State.Inventory.AddItem(x)`) | ❌ — extend `CollectionMutators` set in `ReadOnlyMethodValidator.cs` or rename for clarity |

### Diagnostic format

```
SharedMeta: [MetaMethod(Mode = ExecutionMode.LocalQuery)] 'ClanService.CardsInHand' at line 42:13 must not mutate State (direct assignment detected). Switch to ExecutionMode.Optimistic / Server for writes, or move the write out of this method.
```

Includes method FQN + line:col + concrete violation. For aliases, the alias name appears in the message: `must not mutate State alias 'profile'`. For helpers reached via recursion, the FQN shows the chain: `'ClanService.CardsInHand → CountCards'`.

### Opt-out

Add to the host project's `<PropertyGroup>`:

```xml
<SharedMetaDisableReadOnlyValidator>true</SharedMetaDisableReadOnlyValidator>
```

The validator becomes a no-op (other generators continue to run). Useful when generator-side compile cost matters more than catching contract violations at build time — though the cost is usually negligible.
