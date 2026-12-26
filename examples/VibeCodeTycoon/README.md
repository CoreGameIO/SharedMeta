# VibeCode Tycoon

A small browser game that shows **offline play** in SharedMeta 0.56: run a studio of AI agents and race three
rival studios to Release 1.0. Turn the network off, keep playing, reload the tab, turn the network on, and every
action arrives on the server exactly once. Or race up to three other people in a [room](#a-race-with-other-people).

```bash
dotnet run --project examples/VibeCodeTycoon/VibeCodeTycoon.Server
```

Open <http://localhost:5200/?player=alice>. For a friend, open `?player=bob` in another window. Needs
the .NET 10 SDK. Studios are saved in `VibeCodeTycoon.Server/data`.

There is no password. A name belongs to the browser that opened it first, see
[Who is who](#who-is-who-without-a-password).

## Try it

1. Choose a strategy: one person who works in flow or runs between computers, a team, something in between, or a
   fast start with two desks.
   Start a ticket, then press **Go offline**. Collect, buy, start more. The lamp counts the actions that wait.
2. Reload the tab. The studio opens from the data saved in the browser, with the queue intact.
3. As Bob, visit Alice (**Friends**) and help her while she is offline.
4. As Alice, press **Go online**. The queue is sent in order, and Bob's help is there.
5. Open Alice in a second tab. Only one tab may write her offline data, so the second asks first.
6. Stop the server, keep playing, start it again. It has forgotten Alice's session: the client begins a new one,
   sends the queue, and the page opens the studio again.
7. Open the **Race** tab: what each rival decided, and what it did to the speed of their studio. It works offline
   too.
8. Finish a race offline, then go online: the release appears in the **Leaderboard**: the
   players of each league, by hours and by tokens spent, or everybody together with the rivals.
9. Open the room dialog as Alice, create a room, and open its link as Bob in another browser window. Both press
   **Ready**. In the race, Alice asks for a pause: it starts when Bob agrees. **Quick Match** in both windows
   brings them together without a link.

The bug button shows the queue, the journal, desyncs and the log.

`dotnet run` needs the server to load the page itself. To open the page with no server at all, publish: the
published build has a service worker that caches the whole client.

```bash
dotnet publish examples/VibeCodeTycoon/VibeCodeTycoon.Server -c Release -o .tmp/tycoon-publish
cd .tmp/tycoon-publish && dotnet VibeCodeTycoon.Server.dll
```

## Where to look

| What | Where |
|---|---|
| Which methods work offline and which do not | `VibeCodeTycoon.Shared/IStudioService.cs` |
| Game logic that survives a late replay | `VibeCodeTycoon.Shared/StudioService.cs` |
| `OfflineReplayWindow`: calls run at the time they were made | `VibeCodeTycoon.Server/Program.cs` |
| Rivals that need no network and no storage | `VibeCodeTycoon.Shared/RaceTrack.cs` |
| The leaderboard: one `Global` entity for all players | `VibeCodeTycoon.Shared/LeaderboardService.cs` |
| A room for four: seats, start, pause by agreement, places | `VibeCodeTycoon.Shared/RoomService.cs`, `RoomRules.cs` |
| Following a room from the page | `VibeCodeTycoon.Client.Wasm/Game/GameSession.Room.cs` |
| Client setup, start from saved data, sync state | `VibeCodeTycoon.Client.Wasm/Game/GameSession.cs` |
| Opening the game again after a lost session | `ReopenStudioAsync` in the same file |
| `IOfflineStorage` over `localStorage`, one tab at a time | `VibeCodeTycoon.Client.Wasm/Offline/BrowserOfflineStorage.cs` |
| Login without a password: a key per browser | `VibeCodeTycoon.Server/PlayerKeys.cs`, `VibeCodeTycoon.Client.Wasm/Game/BrowserLogin.cs` |
| Airplane mode for any transport | `VibeCodeTycoon.Client.Wasm/Offline/SwitchableConnection.cs` |
| Solo: one person, several computers (`GoTo`), flow (`BreakFlow`) | `VibeCodeTycoon.Shared/StudioService.cs`, `ApproachDef` in `TycoonConfig.cs` |
| The adviser: what to do or buy next | `VibeCodeTycoon.Shared/Adviser.cs` |
| Balance and texts | `VibeCodeTycoon.Shared/Content/content.json` |
| The math of the four strategies | [BALANCE.md](BALANCE.md) |

## How the methods are split

| Methods | Mode | Offline |
|---|---|---|
| The race and its strategy, the pause, running to a computer, tickets, desks, breaks, agents, models, MCP, boosts, events, goals | `Optimistic`, `Idempotent` | Applied at once, saved in the journal, sent later |
| Visiting a friend | `Query`, `OpenAccess` | Needs the server |
| Helping a friend, the benchmark | `Server` | Needs the server: it involves another player or a secret random |
| Receiving help | `Notification` | Sent by the helper's studio; the friend need not be online |
| Creating, joining and leaving a room, quick match, inviting | `Server` | Needs the server |
| Between a studio and its room: progress, start, pause, places | `Notification` | Sent on the server when a call of the studio runs there |
| Reading the leaderboard | `Query`, `OpenAccess` | Needs the server; offline the page shows your own results |
| A release for the leaderboard | `Notification` | Sent by the studio on the server, when the offline queue gets there |

## Rivals without a server

The rivals are not players, and nothing of them is stored or sent. Each one is a second `StudioState` played by the
same `StudioService` as yours, with a strategy from `content.json` making the decisions. What they do follows from
the seed of the race, the config, and the moments you reached the milestones, so:

- the client shows them live without a network;
- the server gets the same rivals, and so the same place for you, when your calls arrive hours later;
- a rule changed in `StudioService` changes for everyone.

`StartRace` draws the seed from `Context.Random`, which gives both sides the same number. The first team at a
milestone gets the bigger prize. You can take it from a rival, and their race then goes differently from there on.

`StudioRules.Pace` is the speed of a studio: clean features per minute with its desks, models, context and debt.
The service logs every decision with the pace before and after it, for you and the rivals alike. The **Race** tab
and the result screen read that log.

The adviser asks the same `Pace` what each purchase would add, so it works offline and never disagrees with the
rules.

`VibeCodeTycoon.Tests` races simulated players of six skills with every strategy in every league, which shows at
once what a change of the balance does to the odds. [BALANCE.md](BALANCE.md) has the tables.

## The studio's own clock

Closing the tab does not stop the race: tickets and rivals follow the time, not the page. **Pause** does. A studio
keeps when it was paused and for how long, and `StudioRules.Clock` takes that away from the server's time. All its
times are by that clock, and the rivals are played up to it, so a pause stops everything without moving a single
stored time. It works offline, and a race with a pause in it ends the same to the last byte as one without.

## A race with other people

A room holds up to four players. They come by a code, a link, an invitation to a friend, or **Quick Match**, which
finds an open room or opens one. A room starts when everybody is ready; a quick one also starts by itself 30 seconds
after there are two.

Everybody still plays their own studio, at once and `Optimistic`, as in a solo race. The room is a `Shared` entity
that only its members may open. When a call of a studio runs on the server, the studio tells the room how far it is,
and the room tells the others. So nobody waits for anybody else's network, and the players cannot spoil each other's
state.

- **The room decides who was first**, by the order in which the releases reach the server. The bigger milestone
  prize goes the same way. If a player's connection drops, they play on, but their release counts when it arrives.
- **A pause needs everybody** who is there and has not finished. One refusal, or 15 seconds without an answer, and
  the race goes on. It ends when everybody is back, or after 3 minutes. Each player may ask twice in a race.
- **A pause is agreed a few seconds ahead.** Every studio gets the same two moments and takes the time between them
  off its clock, so all of them stop and go on together however late the message comes. The countdown at the start
  works the same way, and the server needs no timers.
- **Being there** is a call every 20 seconds. After 80 seconds of silence a player is away and does not vote. A
  hidden tab wakes only once a minute, so less would throw out people who looked at another tab.
- Friends' help, the benchmark box and the solo pause are off in a room. The league stays as it was, and the results
  have a board of their own.
- Entering is allowed during a solo race; that race ends without a result when the one in the room starts.

The numbers are in `rooms` in `content.json`. `RoomTests` plays all this with real clients on a real server.

## A leaderboard for offline races

The client never sends a result. The call that merges the last ticket runs again on the server, and there the studio
itself notifies the leaderboard, so a result is what the server computed, not what a client claims. A race finished
offline gets there with the rest of the queue, exactly once. The leaderboard keeps the best release of every team
with every strategy in every league, so a repeated notification changes nothing either.

## Who is who without a password

A browser makes itself a random key on the first visit and keeps it in `localStorage`. It logs in with a name and the
key. The first key to come with a name owns it: the server stores its hash, and answers 403 to any other. The owner
gets a SharedMeta token, and the server takes the player from the token, never from what the client says. Offline
nothing is checked: the page plays from its own data and logs in when the network is back.

- The start page offers the names of this browser and a few that nobody has yet.
- One browser may own several names, so Alice and Bob can be two windows of it.
- Clearing the site's data loses the key, and the studio with it. There is no recovery. **Reset** in the bug panel
  keeps the key.
- On a public address serve the page over HTTPS, or the key can be read on the way. Nothing limits how many names one
  visitor takes.

A game with accounts would use SharedMeta's device or platform login instead (`MapMetaAuth`, see `docs/GUIDE.md`,
Authentication). It gives players random ids, and names become a part of the state.

## Writing logic for a late replay

Alice acts offline at 10:05. Bob helps her at 10:15. Her action reaches the server at 11:00 and runs there on
the studio Bob has already changed, with the clock back at 10:05. What keeps this working:

- **Help does not move the owner's clocks.** If it settled token regeneration at 10:15, the 10:05 action would
  find no tokens for the time before it. Elapsed time is also never negative.
- **Help only improves things**, so what Alice could afford stays affordable.
- **Every method draws a fixed number of randoms**, whatever its outcome. Otherwise one different result would
  change the luck of all later tickets.
- **The page disables buttons that would fail.** A call refused on the client is still sent, and could succeed
  on the server and spend money the player never saw spent.

Help can still turn a hallucinated ticket into a clean one. The server's state is what counts, and the client
takes it over after the sync. `VibeCodeTycoon.Tests` plays 600 random offline sessions with help in between and
checks that the studio stays sound and players lose next to nothing.

```bash
dotnet test examples/VibeCodeTycoon/VibeCodeTycoon.Tests
```
