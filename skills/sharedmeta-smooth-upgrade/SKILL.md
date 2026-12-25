---
name: sharedmeta-smooth-upgrade
description: "Plan, implement and test a release of a SharedMeta game that changes state, configs or methods while players on the old client are still online. Use when: a new client version is prepared; a field is added to, removed from or restructured in an ISharedState; [MetaStateVersion], [MetaInit] migration, [MetaConfigVersion], [MinStateVersion], [NoMigrate], [MetaConfigStructureBoundary] or MetaMethod.Version is added or changed; the minimum or current client version is about to be raised; players report 'update the client', a refused clan or profile, or MetaStateVersionException / IncompatibleFeatureException after a release. Needs SharedMeta 0.57.0 or later."
---

# Smooth upgrade of a SharedMeta game

The aim: players on the old and the new client play at the same time, nobody loses access to their own data, and shared entities (clans, chats) move to the new version by themselves.

A migration of a stored state cannot be undone. Decide the version numbers and the order of the rollout before writing code.

## How the framework behaves

The entity decides which client version it runs under. That version selects the config branch and limits the migration.

| Entity | Runs under | Migrates when |
|---|---|---|
| Belongs to a player (`UserOwned`, `OwnerOnly`, `Private` with `GetOwnerPlayerId()`) | the owner's client version | the owner logs in with the new client, or the owner's version is retired |
| `[EntityScope(EntityScope.Shared)]` | the lowest allowed version among those subscribed, at most the server's current one | nobody subscribed holds the old version any more |
| `[EntityScope(EntityScope.Global)]` | the server's current version | the server's current version is raised, for everybody at once |

- *Current* version: `IConfigVersionResolver.CurrentClientVersion`, the client you distribute now.
- *Retired* version: below the minimum client version.
- Only major and minor count. A schema step can never depend on a patch.
- Gifts, visits, queries and server calls do not migrate the entity of a player who has not updated.
- Once a player has logged in with a new major or minor version, an older one is refused for that player. There is no way back to the old client: fix forward with a newer build.

## Step 1. Classify the change

Read the diff of the shared project against the released version and sort every change:

| Change | What it needs |
|---|---|
| New balance values, same config class | A new config version. No schema step |
| New state field, the old code may ignore it | New field with the next `[MemoryPackOrder]` / `[Key]`. A schema step only if it needs an initial value |
| State restructured: a field has another meaning, data moved, the old code would read it wrong | A schema step with `Breaking = true` |
| Method body changed, same arguments | Raise `MetaMethod.Version`, do not keep the old one (modes that run or replay on the client; not needed for `ServerPatch`, `ServerReplace`, `Query`, `Signal`) |
| Method arguments changed | Declare a new version next to the old one, same `Alias` |
| New method that uses the new part of the state | `[MinStateVersion(N)]` on it |
| Config class restructured | `[MetaConfigStructureBoundary("M.m")]` on the config |

Prefer a change that is not `Breaking`: add the new field next to the old one, keep writing both for one release, remove the old one in the next. `Breaking` is for the case where that is not possible. Every `Breaking` step means that some players see "update the game" on entities they share with others.

Check while reading:

- No existing `[MemoryPackOrder(n)]` / `[Key(n)]` is changed or reused.
- A persisted MemoryPack state is `GenerateType.VersionTolerant`.
- Entities that should wait for their players are not `Global`. A clan or a chat is `Shared`.
- A `Private` state whose entity id is not a player id names its owner: `public string? GetOwnerPlayerId() => State.OwnerId;` in one service implementation. Without it a visitor can migrate the entity.

## Step 2. Route the new client to a new config branch

```csharp
[MetaConfig]
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]
public partial class GameConfig { … }
```

Keep the rule and the published configs of the old branch until the old client is retired.

## Step 3. Declare the schema step and migrate

```csharp
[SharedState]
[MetaStateVersion(1, "1.0", typeof(GameConfig))]
[MetaStateVersion(2, "2.0", typeof(GameConfig))]                      // old clients can still read the state
// [MetaStateVersion(2, "2.0", typeof(GameConfig), Breaking = true)]  // they cannot
public partial class ProfileState : ISharedState { … }

[MetaInit]
public Task<int> Init(int version, int target)
{
    if (version == 0)
    {
        State.Energy = Config.StartEnergy;                      // a new entity: build it as `target` needs it
        if (target >= 2) State.Season = Config.FirstSeason;
        return Task.FromResult(target);
    }
    if (version == 1 && target >= 2)
    {
        State.Season = Config.FirstSeason;
        return Task.FromResult(2);
    }
    return Task.FromResult(version);
}
```

- Keep the steps from all older schemas: an entity may have been asleep for a year.
- A new entity can still be created at schema 1, by an old client.
- `Config` is the branch the entity runs under, not the one of the threshold.
- A step may run again if storing its result failed. It must not depend on something outside the state having changed only once.

## Step 4. Protect the new methods

```csharp
[MetaMethod(Mode = ExecutionMode.Server), MinStateVersion(2)]
Task JoinSeason();
```

The method never runs on an older schema. On an entity that cannot be migrated yet the call is refused and nothing changes. Handle that in the game:

- **Own entity:** cannot happen to an updated player, their entity has migrated.
- **A clan with an old member online:** hide or disable the feature while the entity is on the old schema ("available when all members online have updated"). Keep a readable marker in the state, such as a schema number written in `[MetaInit]`.
- **Another player who has not updated** (a new kind of gift): offer the old gift, or tell the sender.
- **Administrative code that must not wait:** `GetServerApi<IClanService>(id, allowForcedMigration: true)`. After a `Breaking` step this shuts out members on the old client until they update. Never use it on ordinary game paths.

## Step 5. Handle refusals in the client

Opening an entity can throw `IncompatibleFeatureException` when a `Breaking` step has passed. Show "update the game to open the clan", not a generic error, and leave the rest of the game usable. A login below the minimum version is refused as a whole; show the update screen there.

## Step 6. Test the cases players meet

Write integration tests with the in-process server (guide, "In-Process Testing") and clients of both versions (`MetaClientOptions.ClientAppVersion`). At least those that apply:

1. The owner plays on 1.0, leaves; a friend on 2.0 sends a gift and visits. The state is still on schema 1, and the owner can log in on 1.0.
2. The owner updates to 2.0 and logs in. The state migrates, and the old data is right.
3. The owner comes back on 2.0 while a friend is visiting. Both go on playing, or the friend is told to update.
4. A clan has one member on 1.0 and one on 2.0 online. Both can use the old features; the new one is refused and changes nothing.
5. The member on 1.0 leaves. The clan migrates, the member on 2.0 gets the new state without a restart.
6. The member on 1.0 comes back after a `Breaking` step and gets "update the game". After a step that is not `Breaking` they can open the clan.
7. The minimum is raised to 2.0. A server call on a player who has not logged in since migrates the state.
8. A state stored by the released build (keep a file of it in the tests) migrates through all steps.

```csharp
[Fact]
public async Task Gift_FromAnUpdatedPlayer_DoesNotLockTheOwnerOut()
{
    var ownerId = "owner-" + Guid.NewGuid().ToString("N");
    await using (var owner = await ConnectAsync(ownerId, "1.0.0"))
        await owner.GetProfileServiceAsync();

    await using (var friend = await ConnectAsync("friend-" + Guid.NewGuid().ToString("N"), "2.0.0"))
        await (await friend.GetProfileServiceAsync()).SendGiftAsync(ownerId, 1);

    await using var back = await ConnectAsync(ownerId, "1.0.0");
    var profile = await back.GetProfileServiceAsync();          // throws when the profile was migrated too early
    Assert.Equal(1, back.GetProfileState().Gifts);
}
```

`ConnectAsync` is the helper from the guide with `ClientAppVersion = version` added to the options. After a move the clients reload in the background: poll the state with a timeout, do not read it at once.

## Step 7. Roll out in this order

| # | Action | What happens |
|---|---|---|
| 1 | Publish the new configs. Deploy the server with *current* and *minimum* still at the old version, and a maximum that admits the new client | Nothing for the players |
| 2 | Check with a test account on the new client | Its own entities migrate. Shared ones stay |
| 3 | Release the client | Each player's entities migrate when they log in with it |
| 4 | When everybody can download it, raise *current* | Shared entities migrate as soon as nobody holds the old version. `Global` ones migrate at once |
| 5 | Announce the end of the old version and wait. Watch the share of old clients | |
| 6 | Raise *minimum* | Old clients are refused at login. Entities of players who are away migrate when something reaches them |
| 7 | Remove the old config branch and its rule, one release later at the earliest | |

```csharp
var admin = cluster.GetGrain<IConfigAdminGrain>(0);
await admin.SetCurrentClientVersionAsync("2.0.0", "release");   // 4
await admin.SetMinClientVersionAsync("2.0.0", "release");       // 6
```

- Do not raise *current* before the client is available in every store. New players and shared entities follow it.
- During a rolling deploy some silos do not know the new configs yet. Finish the deploy before step 3.
- Set the minimum through the grain, as above. One set only in the options of a separate gateway is not seen by the silos.
- Raising the minimum does not disconnect anybody. Players who are online stay until they reconnect, but every entity they open runs under *current* from then on. After a `Breaking` step they get "update the game" there, in the middle of a session.

**Something is wrong after step 3 or 4.** Do not lower the client version: those players would be refused, and migrated states stay migrated. Fix the method on the server and raise its `Version` (old bodies get patches), or publish a corrected config patch. For broken data add the next schema step that repairs it.

**Before old migration steps are deleted from `[MetaInit]`,** every stored entity must have passed them. Go through the ids and call `ForceMigrateToFloorAsync("2.0.0")` on each entity grain; repeat those that return `SkippedActiveSubscribers`.

## Finish

Report to the user:

- the table of changes from step 1 with the decision for each, and every `Breaking` step with its reason;
- which of the cases in step 6 have tests, and which do not and why;
- the rollout plan from step 7 with real version numbers;
- anything that shuts players out, and for how long.
