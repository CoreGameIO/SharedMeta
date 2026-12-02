# SharedMeta.Benchmarks

Cost of one call per execution mode — Optimistic, ServerPatch, full state (ServerReplace) — on a
"rich meta" state (`BenchState`) of about 1 KB, 10 KB, 100 KB and 1 MB, with MemoryPack and
MessagePack.

Each mode is split into the server's work and a receiving client's work:

| Mode | Server | Client | Packet |
|---|---|---|---|
| Optimistic | unpack arguments, run | unpack arguments, run | arguments |
| Patch | unpack arguments, run patch-tracked, `Prune`, `PatchCodec.Encode` | `PatchCodec.Decode`, apply | patch |
| FullState | unpack arguments, run, serialize the state | deserialize the state | whole state |

Scenarios (`BenchLogic`, written once; the generator emits the patch-tracked overloads):

- `Point` — one field of one player;
- `Several` — Xp, an inventory entry and `Stats.Hp` of 8 players;
- `Sweep` — `Stats.Hp` of every player;
- `AddRemove` — an NPC and a loot drop added, the oldest of each removed.

Sizes are calibrated by MemoryPack bytes through the number of players (each brings 3 NPCs and 2
loot drops). The smallest state is one player, about 1.4 KB in MemoryPack. MessagePack makes the
same state about half that size.

An optional check: the project is not part of `SharedMeta.slnx`, so CI neither builds nor runs it.
Run it explicitly, before and after a change, to compare.

## Run

```bash
# Packet bytes per mode, plus a check that every mode reaches the same state (seconds)
dotnet run -c Release --project benchmarks/SharedMeta.Benchmarks -- --sizes

# Time and allocations (BenchmarkDotNet). The full matrix is 6 benchmarks × 4 sizes × 2
# serializers × 4 scenarios = 192 cases; narrow it down:
dotnet run -c Release --project benchmarks/SharedMeta.Benchmarks -- --filter "*" --job short
dotnet run -c Release --project benchmarks/SharedMeta.Benchmarks -- --filter "*Patch*"
```

Results land in `BenchmarkDotNet.Artifacts/` (or `--artifacts <dir>`).

Server states live across iterations, as in a grain: every call changes them further. Client
benchmarks apply a packet produced once in setup.
