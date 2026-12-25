# SharedMeta

Framework for shared game meta-logic between Client and Server with deterministic replay.

## Features

- **Shared business logic** — write game services once, run on both client and server
- **Deterministic replay** — optimistic execution on client, server-authoritative confirmation
- **Code generation** — compile-time dispatchers, typed API clients, context injection
- **Multiple execution modes** — Optimistic, Server, CrossOptimistic, ServerPatch, ServerReplace, LocalQuery, Query, Signal, Notification
- **Deterministic random** — `Context.Random` (optimistic) and `Context.ServerRandom` (server-only with replay)
- **Push-based change tracking** — `[Tracked]` fields for reactive UI binding (client-only, zero server overhead)
- **Cross-entity calls** — call methods on other entities from server-side logic
- **State patching** — ServerPatch mode ships only what changed: list ops, dictionary entries, set items, array elements
- **Resilient sync** — subscriptions survive entity deactivation, reconnect and session loss re-install server state, and a method failing on the server resyncs every client instead of stalling them; idempotent calls are applied at most once and survive a lost session
- **Offline play** *(opt-in)* — Optimistic and CrossOptimistic calls keep working without a network; those marked `Idempotent` survive an app restart and are applied exactly once after a reconnect, at the time the player made them; cold start from local checkpoints. The server allows it with one setting
- **Gradual releases** — old and new clients play side by side: a player's entity migrates when that player updates, a clan when its connected members have
- **Pluggable transport** — SignalR, HTTP polling, in-process (testing)
- **Pluggable serialization** — MemoryPack, MessagePack
- **Observability** — call id shared by client and server logs, OpenTelemetry metrics and traces, opt-in per-method metrics, call observers for analytics, client metrics reporting (device-side latency percentiles aggregated on the server)
- **Inspector & MCP** *(preview)* — server-side call capture, TimeMachine timeline and web viewer, MCP tools for AI agents

## Installation

### Unity (UPM)

Add via **Window > Package Manager > Add package from git URL**:

```
https://github.com/CoreGameIO/SharedMeta.git#upm
```

### .NET (NuGet)

```
dotnet add package CoreGame.SharedMeta.Core
dotnet add package CoreGame.SharedMeta.Client
dotnet add package CoreGame.SharedMeta.Serialization.MemoryPack
```

## Quick Start

### 1. Define state and service

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class PlayerState : ISharedState
{
    [MemoryPackOrder(0)] public string Name { get; set; } = "";
    [MemoryPackOrder(1)] public int Level { get; set; }
}

[MetaService(StateType = typeof(PlayerState), AccessPolicy = EntityAccessPolicy.UserOwned)]
public interface IPlayerService : IMetaService
{
    [MetaMethod(Mode = ExecutionMode.Optimistic)]
    void SetName(string name);
}
```

### 2. Implement service

```csharp
[MetaServiceImpl(typeof(IPlayerService), typeof(PlayerState))]
public partial class PlayerService : IPlayerService
{
    public void SetName(string name)
    {
        State.Name = name;
    }
}
```

### 3. Use on client

```csharp
var client = new MetaClient(connection, serializer);
client.Resolver.RegisterAllServices(); // Generated — before ConnectAsync
await client.ConnectAsync();

var api = await client.GetPlayerServiceAsync(); // Generated UserOwned helper
await api.SetNameAsync("Alice");                // Runs locally immediately, confirmed on server
```

## Requirements

- Unity 6000.0+ (UPM) or .NET 8.0+ (NuGet)

## Tooling

**Rider plugin** — [`SharedLibs/RiderPlugin`](https://github.com/CoreGameIO/SharedLibs/tree/main/RiderPlugin) extends Find Usages and Go to Declaration so they walk both the user-authored `[MetaMethod]` and every generated counterpart (`*ApiClient`, `*EntityQueryApi`, cross-entity callers). Requires SharedMeta ≥ 0.16.0 — uses the `[GeneratedFromMetaMethod]` attribute that the generator now stamps on every emitted client-side mirror.

**Inspector, MCP & TimeMachine** *(preview, server-side NuGet)* — `CoreGame.SharedMeta.Inspector` + `CoreGame.SharedMeta.Inspector.Mcp` on the server add a web viewer and an MCP endpoint for AI agents: captured calls with arguments, results and state, entity timelines and graphs, live state. Off until something is watched; the Unity package is unaffected. See [docs/INSPECTOR.md](https://github.com/CoreGameIO/SharedMeta/blob/main/docs/INSPECTOR.md).

## Documentation

See the [full guide](https://github.com/CoreGameIO/SharedMeta) for detailed documentation.
