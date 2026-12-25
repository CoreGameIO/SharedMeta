# Changelog

## [0.57.1] - 2026-12-26

Fixes a generator crash in 0.57.0. Only the generator changed.

### Fixed

- The generator stopped with CS8785 (`TypedConstant is an array`) and produced no code when a state, or a type in it, had a member with an array in an attribute argument. MemoryPack types from another assembly could cause it too.

## [0.57.0] - 2026-12-25

An entity runs under the client version of its owner or its members, whoever calls it, so a release can migrate players gradually. Closes two security holes and fixes a large number of defects found in an audit of the codebase. Read Changed before you update. Rebuild Shared and Server projects.

### Security

- A modified client could run any client-callable method through the Query channel on a state without Query methods, on other players' entities too. The server now accepts there only methods it declares as Query.
- Query, Signal and LocalQuery methods sent as an ordinary RPC are refused; a Query sent that way skipped its `[RequirePermission]`.
- `POST /login` refuses a `deviceId` that is a platform key (`steam:<id>`, `google:<id>`, `apple:<id>` or the prefix of a registered validator). With a public SteamID64 anyone could log in as that player.

### Added

- `public string? GetOwnerPlayerId()` in a service implementation names the player a `Private` entity belongs to, when its id is not the player's. A static or async one fails the build.
- `GetServerApi<T>(id, allowForcedMigration: true)`: administrative code may migrate an entity whose players have not updated.
- `skills/` in the repository: instructions for AI assistants to copy into a game project. The first one covers a release with a smooth migration.

### Changed

- **The entity decides which client version it runs under, not whoever calls or subscribes first** (guide: "Which client version an entity runs under"):
  - an entity with an owner follows the owner's client. A gift, a query or a visit from a newer build no longer migrates it; before, a `Breaking` step locked the owner out;
  - a `Shared` entity runs under the lowest allowed version of its subscribers and moves on as soon as nobody holds it, not when everybody has left. It does not go past the server's current version;
  - an entity whose version is below the minimum migrates to the server's current one.
- **Breaking:** `[MinStateVersion(N)]` is a guarantee: the method is refused with `MetaStateVersionException` below schema N. It used to run on the old schema.
- The guide named a clan as an example of `Global`. A clan that should wait for its members is `Shared`.
- `ConnectionStatus.Connected` is raised for every session the client opens, the first one and after `RestartSessionAsync` included. If you open the game on it, check the detail for `"Session restarted"`.
- `WaitingForNetwork` is raised again when the connection drops during a probe.
- Optimistic and CrossOptimistic calls: `[Tracked]` events and `OnStateMutated` are raised after the call is sent, `OnStateMutated` once per call (it was raised for the body and again for the triggers). A handler that throws is logged and no longer fails the call.
- SMPATCH003 also covers `[Tracked]` fields of a type whose in-place changes a patch cannot carry (`List`, `Dictionary`, classes). Projects that treat warnings as errors may need a fix or a suppression.
- New build errors on the server: an `Authorized` state without a usable `IsAuthorized` (nobody could subscribe), or with several (only one was asked). An inherited `IsAuthorized` is now accepted. New warning `SHMETA_IMPL_IN_SERVER`: a service implementation in the server project itself is not hosted.
- New build errors: `Sync` or `SkipServerOnFalse` on a Notification (`SHMETA_NOTIFICATION_OPTION`), `[NoMigrate]` together with `[MinStateVersion]` (`SHMETA_MIGRATION_CONFLICT`); one of the two did nothing. A state that is sent as patches and has no numbered member is reported by name (`SHMETA_STATE_ORDINALS`); patches of it were empty.
- `ExecutionModeProvider.SetMode` refuses `LocalQuery` and `Notification`, as it does `Query` and `Signal`; such a method ran as Optimistic.
- Metrics: `sharedmeta.session.connect.duration` has `result = error` for a server fault (was `rejected`); `sharedmeta.compat.method_rejected.count` and call observers also show refused Query and Signal calls. A polling client that went silent ends its session as `inactivity_timeout` and a server shutdown as `server_close` (both were `transport_drop`); a call refused by `[RequirePermission]` has the error kind `permission_denied` (was `rejected`).

### Fixed

- Sign in with Apple refused every valid token; a malformed one gave 500 instead of 401.
- Sign in with Apple accepts a token signed with a key Apple published less than 6 hours ago. An unreadable answer from Apple or Google refuses the login (401) instead of 500.
- Auth endpoints answered 500 to a body that is not JSON; now 400.
- A storage error during login, link, unlink or token refresh could lock the player out or leave a revoked session alive. A retry now completes the operation. `IAuthGrain.UnlinkAsync` / `ForceUnlinkAsync` called from server code also revoke the key's refresh sessions.
- A refreshed token of a device id with a colon in it got the wrong `auth_type`; it is now `device`.
- Idle SignalR connections dropped about every 30 seconds between a Debug or editor client and a server with default settings. The client no longer changes its ping interval.
- The example servers and the project wizard set the server's `KeepAliveInterval` to 15 minutes, which disconnects idle release clients. **If your server was generated by the wizard or copied from an example, remove that line.**
- Project wizard, Expedition template: `IsAuthorized` was missing, so every client was refused access to an expedition.
- Generated code did not compile for: `[Tracked]` with only `[Id(n)]`, a state without members, two states with the same short name (their short name now finds neither). `PatchState` was missing for a state whose members are all inherited or `[Tracked]`. A MessagePack key that is a name stopped the generator.
- Config upload (`IConfigAdminGrain.UploadAsync`) refuses bytes that cannot be read as the config. A published version that a silo cannot read is no longer offered as the latest patch; the previous patch stays in use. An unreadable seed is logged and skipped at startup.
- A config publish that failed halfway is completed by publishing again. It used to report success and leave the version unlisted.
- The state of an entity whose write failed during a migration (forced by an administrator, or by a subscribe) was lost when the entity was deactivated. The next call, the repeated migration or the deactivation now writes it.
- Permissions, client-version bounds, branch holds and other service data kept a change in memory after a failed write, and a retry did not store it.
- Minimum and maximum client version: text that is not a version is refused by the setters and logged when it comes from settings; it used to switch the gate off silently. The maximum accepts `2.*`.
- `LobbyGrain`: players waiting without a limit were lost when Orleans collected the idle grain.
- Client: a connection event handler that throws no longer stops the reconnect or hides the event from the other handlers; the exception is logged.
- Client: `ConnectAsync` or `TryReconnectNowAsync` after a declined or failed session recovery left the open entities without updates and answers. They are subscribed again.
- Client: an entity the server refuses for good or cannot load any more stayed open with a frozen state. It is dropped and `ConnectionInvalidated` is raised.
- Client: `RestartSessionAsync` hid a refused session. It now throws `MetaSessionConnectException` and retries once with new credentials, as `ConnectAsync` does.
- Client in `ImmediateMode`: unanswered calls were not sent again and connection health and offline sync progress were not reported, because only `ProcessPendingBroadcasts` checked them. A timer does it now.
- Client: discarding offline progress, or a refusal by the server, left the saved entity checkpoints on disk, so the next cold start showed the discarded state.
- Client metrics: a connection opened or closed inside an `OnConnectionStatusChanged` handler was counted in the wrong order, and a connect that lost its session while sending saved calls was counted as connected.
- Client: permissions changed by a reconnect are reported through `PermissionsChanged`.
- Client: a stall reported to `SessionHealthListener` ends with `OnSessionRecovered` also when the session ends or reconnects.
- `HttpPollingConnection` sends polls through the given `HttpClient` as well (proxy, certificates) and no longer disposes it.
- HTTP polling: a connection id that belongs to another player ends the connection (it was polled forever); a request whose token has expired gets 401 instead of 403 and is tried again.
- SignalR: a stopping server waited 30 seconds for clients that had already reconnected to it. A connection the server closes is reported as `ServerDisconnect`, not as requested by the client, and `DisconnectAsync` always raises `OnDisconnected` (it did so only sometimes).
- `UnityHttpConnection`, `BestHttpPollingConnection`: cancelling a call aborts its HTTP request.
- Best HTTP SignalR: a call cut off by a closed connection failed with a `NullReferenceException`; it is now an ordinary connection error.
- Project wizard: a server with SignalR and MemoryPack did not compile.
- Project wizard: after a package update, new projects still referenced the old SharedMeta version, and newer entries in `Directory.Packages.props` were lowered. It now takes the version of the installed package; a version typed by hand is kept and shown as a difference.
- Project wizard: scripting defines (`HAS_MEMORYPACK`, `HAS_SIGNALR`, …) are added for every installed platform, not only the active one.
- Project wizard: `Directory.Packages.props` of an existing solution did not get the versions of Orleans and Serilog. New projects use Orleans 10.1.0, as the framework does.
- Server Runner on macOS and Linux: Stop left the server running and its port taken. The last log lines before a crash are shown.
- Project wizard, Othello template: games had no players and no results, and anyone could open a game and move for either side.
- `GetConfigDownloadUrlAsync` returned `null` when the server failed; it now throws with the server's message, and the server logs the cause.
- `MuxHub`: one failed entry failed the whole batch, and a graceful disconnect did not end the session on the server.
- Steam login: a ticket that is not a hex string is refused without asking Steam.
- Signals that fail or whose target is not found are counted as errors in the metrics. Writes at deactivation and from timers are in the state write metric, and the client signature cache metric is recorded.
- Debug tools: a simulated disconnect (`DebugConnectionWrapper`, `InProcessConnection`) ends the connection on the server as a real one does; `DisconnectProbability` works for requests, not only for broadcasts.
- Inspector: `MaxGlobalCaptureDuration` did not limit the level set in the host's options, nor one raised by an inspector without a cap over NATS.
- Inspector: `SampleRate` kept parts of calls (a call without its broadcast or reply); a call is now kept or left out whole.
- Inspector: labels in the timeline diagram (Mermaid) were empty, and a `;` in a name broke the diagram.
- Inspector: a `"*"` method rule now covers `[MetaInit]`.
- Standalone inspector: `list_sessions` says that it needs a silo instead of returning an empty list; the command line wins over environment variables.
- Inspector viewer: failed calls with their chain across entities, and the capture level for them.
- `PatchableList<T>.RemoveAll` returns the number of removed elements, as `List<T>` does.
- A server call on the entity of a player who has left ran under the server's client version and could migrate the state past what the player's build reads.
- Client: it could hang for good when a config had to be downloaded for a replay while another entity was being opened.
- Client: after a resume without a snapshot it kept its old configs, though the entity could run under others by then.
- `[MetaInit]` saw the client version of the previous call in `Context.CallerClientVersion`.
- `Context.CallerClientVersion` was `null` in a server call on an entity without players, and on a Global entity the version of some subscriber. It is the server's client version there.
- The directory of config versions kept calling silos that were gone. An observer that has not repeated `SubscribeAsync` for 5 minutes is now forgotten; `BroadcastingConfigProvider` repeats it every minute.
- A config version that has gone from the registry was still offered as the latest patch if the notice about it was lost.
- A service call made from a state event handler reached the server before the call that raised the event, and the triggers of that call could run with the wrong context: desync.
- With several versions of one method declared, a client without that service replayed only the first of them; calls of the other versions were not applied.
- ServerPatch could lose a change: some methods that write state were taken for read-only (writes through `ref` locals, pattern variables, `??=`, structs holding a reference, `list[^1]`, mutual recursion, getters, constructors, overrides and interface methods that write, state objects handed to other objects, functions from elsewhere given to `List` and LINQ methods), and a collection read raw and then replaced in the same call.
- A state method with a chain like `a?.b?.c` could hang or crash the compiler.
- `Alias` and `Version` given as a constant, not a literal, were ignored by a part of the generators.
- `[NoMigrate]` had no effect on a Signal: it ran under the caller's config instead of the schema-floor one. A Query or Signal from a client that names no version runs under the subscriber's version, as an ordinary call does.
- A Query or Signal after a CrossOptimistic call could see `IsCrossOptimistic` left set on the server.
- `Context.Random` and the other streams of the last call were visible to a Signal and could be advanced without the clients knowing. They are now always `null` there, as on an entity just loaded.
- `[StatelessMetaService]` as a dependency of another service: the guide said that it works from `Server` methods, but it throws in an ordinary shared project. The guide and the message now show a way that works.
- `FileGrainStorage`: after `ClearStateAsync`, or a read that finds nothing, the state is a new instance, as with the providers of Orleans.
- `ConfigureConfigs` works in a host without `IConfiguration`.
- `INetwork` implementations without support for cancellation no longer send a call that is already cancelled.
- The text of a desync report was not valid JSON for a dictionary cleared and refilled in one call.
- `MetaTokenManager`: a `proactiveSkew` above 5 minutes had no effect. A token shorter than the skew is renewed after half of its life.
- Client meter `sharedmeta.client.connection.state.transition` counts background reconnects, with the states `reconnecting`, `reconnected` and `waiting_for_network`.

### Compatibility

- Clients built with 0.56 work with a 0.57 server; new wire and storage fields are optional.
- While 0.56 and 0.57 silos run together, an entity on a 0.56 silo still takes the version of its caller or first subscriber. Finish the rollout before you raise the current client version.
- The version a shared entity runs under is recorded from 0.57 on. Until players have opened such an entity once, a server call migrates it to the server's current version, as in 0.56. Do not combine this update with a `Breaking` schema step.

## [0.56.0] - 2026-12-23

Opt-in offline play: Optimistic and CrossOptimistic calls keep working without a network and survive session loss and app restarts. A lost session now starts the game over by default (see Changed). Rebuild Shared and Server projects; new wire fields are optional in both directions.

### Added

- `MetaClientOptions.Offline` (`OfflineQueueOptions`): calls are queued without a network and sent in order later, Server calls included; only blocking calls count for connection health; `MaxQueuedCalls`, `IOfflineSyncListener`. Turns on `PendingOnSessionLost.ResendIdempotent`.
- `ConnectionStatus.WaitingForNetwork`: the client keeps probing after reconnect attempts run out; `MetaClient.TryReconnectNowAsync()` reconnects on demand.
- Base classes for custom transports: `MetaHubConnection`, and `LongPollingConnection` for HTTP polling.
- Offline storage and cold start (`OfflineQueueOptions.Storage`, `FileOfflineStorage`, `OfflineStoragePath`): a journal of idempotent calls and entity checkpoints on disk; `StartOfflineFirstAsync()`, `ConnectOrStartOfflineAsync()`, `SaveOfflineCheckpointsAsync()`, `FlushOfflineStorageAsync()`.
- App upgrade with unsent progress: it is sent under the old build's signature first (`WalVersionMismatchPolicy`, `DrainAttempts`). If the server fails, `ConnectAsync()` throws `OfflineWalDrainException` and the progress is kept; `DiscardOfflineProgressAsync()` drops it.
- `EntityGrainOptions.OfflineReplayWindow` (off by default) allows offline play: idempotent Optimistic and CrossOptimistic calls sent late run at the time the player made them. Clients get the setting with every session. When it is off, a client drops its unsent offline progress and starts from the server's state (`IOfflineSyncListener.OnOfflineProgressRefused`).
- `Idempotent = true` on `CrossOptimistic` methods: every entity of the call is changed exactly once, and the client predicts all of them again together after a snapshot. Such calls are always written, whatever the persistence policy.
- The server repeats an idempotent call that got no answer (lost silo, failed write) instead of failing it: `SessionManagerOptions.UnansweredCallTimeout` (1 min), `EntityGrainOptions.UnansweredCrossCallTimeout` (12 s).
- Idempotency marks cover a player's 8 most recent client instances and do not expire on Private entities (`EntityGrainOptions.PrivateIdempotencyMarkRetention`).
- Cancelling unsent non-Optimistic calls: `MetaClient.WithCallCancellation(ct)`, `CancellationToken` overloads of `SendAsync` / `Call*Async`.
- `SessionLostInfo.FailureReason`, `MetaSessionEndReason.Lost`, `SessionConnectFailureReason.ClientRejected`.
- `MetaClient.ServerTimeTicks`: the server time for client UI (countdowns, progress bars).

### Changed

- **Breaking:** the default action after a lost session is `SessionRecoveryAction.Restart`, was `Reconnect`: API clients are dropped, kept calls are sent first, and `Connected` "Session restarted" tells the game to open its entities again. `Reconnect` stays the default when only an entity refused the subscription. To keep the old behaviour return `Reconnect` from `SessionRecoveryHandler`.
- **Breaking:** `ClientDispatcher.RestartHandler` is replaced by `DropConnectionsHandler`.
- `[MetaService(Idempotent = true)]` covers CrossOptimistic methods too. Opt out with `[MetaMethod(Idempotent = false)]`.
- The server ends the session when it lost something the client cannot get back (an entity's answer, a subscription with missed operations, the session itself). A stall and a full stash start the game over instead of leaving the client disconnected.
- State events of a snapshot are raised after all entities it touches are in place, on the thread the client was created on.
- `ConnectAsync`, `ResumeSessionAsync` and `RestartSessionAsync` wait for a connect or a recovery under way instead of opening a second session.
- Unity and BestHTTP polling connections throw `IOException` for failed requests, was a plain `Exception`.
- Custom transports: `IConnection.OnSessionTerminated` means a takeover only when the reason starts with "Session superseded"; the word anywhere in it used to be enough.

### Fixed

- After a failed call the client reloads the entities whose updates the session may have missed; they used to stop getting answers.
- A connection that drops while a session opens or recovers is dialled again; a session that ends during the first `ConnectAsync` fails the connect.
- Changes made while a new session starts are no longer missed, and an entity refused at that moment is subscribed again.
- A late disconnect, answer or "superseded" notice of an old connection no longer affects the current session; SignalR transports close the hub that `ConnectAsync` replaces.
- A device that was taken over no longer takes the player back when its network blinks, and `RestartSessionAsync` no longer hides the next takeover.
- A `Notification` sent from a CrossOptimistic call reaches the caller, and triggers of a called entity run on the client.
- HTTP polling: messages under way when a session starts on the same connection are no longer lost, nor taken by a poll of the session before (server and client).
- HTTP polling: a poll that times out is reported as `Reconnecting`, a handler that throws no longer loses the other messages of the poll, and a late 410 does not close the next session.
- `[StatelessMetaService]` configs resolve over every transport; only .NET HTTP polling supported it.
- An `[EntityScope(Global)]` state without a config no longer breaks the build of the server project (`CS0103: _configVersionResolver`).
- SignalR: `Dispose` closes the connection in the background and no longer throws in a browser (Blazor WebAssembly), where nothing can wait for a socket. A connect under way is dropped, and a later one throws `ObjectDisposedException`.
- SignalR: of two overlapping `ConnectAsync` calls only one connection stays open.
- Restarting the session twice in a row after a lost answer is no longer taken for another device.
- `InProcessConnection.Dispose` no longer deadlocks on a UI thread.
- `MetaClient.DisposeAsync` no longer throws when the connection cannot be closed cleanly.
- The client's server time read while the first answer arrives is no longer thousands of years off.
- After a resume the client's server time no longer falls back to that of the updates missed while away.
- An offline start after the device's clock was set back freezes game time until the clock catches up; the time used to run on, and jumped ahead once the clock was right.
- `LocalQuery` methods see `Context.ServerTimeTicks`; it was 0.
- SignalR: `ConnectAsync` during a `DisconnectAsync` keeps the new connection. BestHTTP: disconnecting a closed connection no longer waits 5 s.
- Resending more than 256 pending calls after a reconnect no longer overflows the server's stash.
- An access token that expired before a lost session is replaced is renewed through `AuthRecoveryHandler`; it ended in `Failed`.
- Reconnects no longer wait for calls sent into a dropped connection, nor for an entity on a lost silo.
- A call whose answer waited for earlier updates of its entity no longer hangs when the player leaves the entity or the server drops the subscription.
- A server storage error on the way to the session no longer fails a call for good; the client sends it again.
- Entities closed while the connection was down no longer send updates after a resume.
- The `sharedmeta.entity.subscribers.active` metric counts each subscriber once.
- `EntityAccessDeniedException` gets an Orleans codec: on a multi-silo cluster a denied subscribe was not reported as access denied.

### Compatibility

- Idempotency marks are a typed field of the entity record (`EntityGrainState.AppliedCallMarks`, was `AppliedCallMarksBytes`). Upgrading from 0.55.x or rolling back to it forgets the marks: a call that was applied but not answered at that moment can run once more. States are not affected.
- While 0.55 and 0.56 silos run together, a disconnect reported across versions fails, and the session's subscriptions stay until its next connect (`ISessionManager.OnTransportDisconnectedAsync` has a new parameter).
- Offline play needs a 0.56+ server with `OfflineReplayWindow` set. Rolling the server back below 0.56 or turning the setting off makes clients drop the offline progress they have not sent; it cannot be restored.

## [0.55.2] - 2026-12-11

0.55.1 was published to NuGet by mistake and is skipped; use 0.55.2.

Inspector traces `[ServerMetaService]` calls; Web Viewer Timeline, Live Stream and Graph upgrades; `System.Text.Json` security update. Rebuild Shared and Server projects to regenerate `*Recorder` / `*ServerApi`; the wire protocol is unchanged.

### Added

- `[ServerMetaService]` tracing: `IServerServiceCallTap` on `IServerRecordContext`; generated `*Recorder` wrappers record calls (args, result, duration, error) as child spans, `callKind: "server_service"`. No cost when Inspector is off.
- Generated `*ServerApi` propagates the trace parent, so cross-entity calls made inside a `[ServerMetaService]` nest under its span.
- Timeline: Group ×N for repeated methods, Compact ✓ for verified replies, `⚙` server-service pills, jump from an incoming `CROSS-ENTITY` call to its caller.
- Live Stream: filter bar (add/exclude by value, pause, invert, saved in `localStorage`); `server_service` in the `callKind` filter.
- Graph: `entity_graph` edges carry `methodCounts`, `kinds`, `errors`, plus client `signal` / `query` edges; redesigned view with edge details, zoom/pan and node dragging.

### Fixed

- Timeline: overlapping columns, lost scroll position on live updates, client events attached to the wrong span.
- Web Viewer: stale out-of-order responses, unescaped HTML from imported snapshots, crashes when browser storage is blocked.
- `[ServerMetaService]` wrappers compile for `result`-named parameters, constrained generics and `in`/`ref`/`out`/ref-struct parameters on awaitable methods; a synchronous throw from the service returns a faulted task whether or not Inspector is on.

### Security

- `System.Text.Json` DoS (CVE-2026-128145): Microsoft.Extensions.* and SignalR packages raised to 10.0.16; `Inspector.Mcp` on net8.0 references `System.Text.Json` 10.0.16 directly.

## [0.54.0] - 2026-12-10

Raising `Version` on a `Notification` or `GenerateClientApi = false` method now patches old clients instead of silently desyncing them. Server-side: rebuild the server with 0.54.0; clients need no update.

### Fixed

- Old clients of a re-versioned `Notification` / `GenerateClientApi = false` method dropped its broadcasts; they now get `ForceServerPatch` and receive patches, and still cannot call the method.
- A `ServerPatch` method with `GenerateClientApi = false` got no patch-tracking copy and fell back to replay when no other method on the state needed one.
- `[MetaConfigStructureBoundary]` did not force-patch services whose methods are all `Notification` / `GenerateClientApi = false`.
- Force-patch fan-out skipped the method with id 0.
- A `GenerateClientApi = false` method whose arguments differ between client and server mapped its broadcasts to the client anyway; it is now unmapped.

### Changed

- More services get a `{Impl}_PatchTracked` copy: those with a `Notification` / `GenerateClientApi = false` method above `MinCompatibleVersion`, or a `ServerPatch` method with `GenerateClientApi = false`. A body the copy can't compile needs `[MetaService(PatchTracking = false)]`.
- Old clients subscribing to such a service with `PatchTracking = false` behind a config boundary are now refused at subscribe.
- Where a service gains the copy, the server signature hash changes and each client build registers its signature once more.

## [0.53.0] - 2026-12-08

Client metrics reporting: fleet-wide p50/p90/p99 of what clients see, aggregated on the server. Off unless configured on both sides; the game protocol is unchanged, client and server can be updated in any order.

### Added

- `MetaClientTelemetryOptions.Reporting` (`ClientMetricsReportingOptions`): the client counts call round trips, errors, signals, connects, connection transitions, desyncs and broadcast queue delay into fixed buckets and posts the delta to the server once a minute; an undelivered report is carried into the next. `MetaClient.Metrics` records game metrics; `MetaClient.CallObserver` is the observer to pass to Query proxies.
- `ClientMetricDefinition` / `ClientMetricBuckets` / `ClientMetricTag` (Core): a metric declared in shared code is the server's allowlist.
- Server: `AddMetaClientMetrics` / `MapMetaClientMetrics` (`POST /meta/client-metrics`), meter `SharedMeta.ClientReported` (Prometheus histograms as `.bucket{le}` / `.sum` / `.count`), `IClientMetricsSink` for raw data; self-meters `sharedmeta.client_metrics.reports` / `.dropped`. Method tags fold by `MetaTelemetryOptions.MethodMetrics`; per-player rate limit; anonymous reports opt-in.
- `UnityClientMetricsUploader` (UnityWebRequest); `HttpClientMetricsUploader` is the .NET default.
- `MetaCallInfo.Mode` / `MetaCallContext.Mode` on the client — the mode the call ran in, after runtime overrides — and the `mode` tag on `sharedmeta.client.rpc.duration`. Names in `MetaCallModes`.
- Client meter: `sharedmeta.client.broadcast.queue_delay`.

### Fixed

- A rejected session connect recorded the `connecting → failed` transition twice.

## [0.52.0] - 2026-12-06

Synchronous callers for Notification methods. Additive, no wire or signature change; client and server can be updated in any order.

### Added

- `Mode = Notification` methods returning no value get a synchronous `void X(...)` next to `Task XAsync(...)` on cross-entity callers and `{Service}ServerApi`. Use it instead of `_ = XAsync(...)`: it disappears if the method stops being a Notification, so the call site fails to compile.

### Changed

- A synchronous Notification call to the same entity throws `InvalidOperationException` when the async body has not completed.
- Failed OneWay sends are logged by the source grain; a missing `EntityCallOneWayHandler` throws at the call instead of faulting the Task.

## [0.51.0] - 2026-12-04

Idempotent Optimistic calls; pending calls survive a lost session. Wire- and storage-compatible with 0.50.x (new fields optional), client and server can be updated in any order.

### Added

- `[MetaMethod(Idempotent = true)]` / `[MetaService(Idempotent = true)]` (Optimistic only; `SHMETA_IDEMPOTENT_MODE` otherwise). The entity keeps per player the highest applied call key in its state record (`EntityGrainState.AppliedCallMarksBytes`) and answers a repeat as already applied, without running it.
- `MetaClientOptions.PendingOnSessionLost = ResendIdempotent`: idempotent calls pending when the session is lost are re-predicted on the resubscribe snapshot and delivered in the new session, in order, at most once.
- `EntityGrainOptions.IdempotencyMarkRetention` (2 h), `IdempotencyMaxCallers` (256).
- `IConnection.SessionConnectAsync(..., clientInstanceId)` overload (default drops the id: idempotency off for that transport).

### Fixed

- A `Refreshed` snapshot on Resume (or a mid-session reload) erased the local predictions of calls still pending, and the client stayed without their effects. Calls the session had not dispatched are now re-predicted on the snapshot.

## [0.50.1] - 2026-12-02

Session-loss recovery no longer hangs client RPCs; Inspector failure journal. Wire-compatible with 0.50.0.

### Added

- Inspector failure capture: failed calls (exceptions, cross-entity cycles, gate refusals) are recorded whatever the capture rules, once per entity the error passed through, into a separate journal. Level `InspectorCaptureSettings.Failures` (Off / Ids / Args / Full, default Args), rate limit `MaxFailuresPerMinute`. Free while calls succeed.
- MCP tools `list_failures`, `get_failure_chain`; `set_capture_config(failures)`.
- `IMetaFailureTap` / `MetaTapFailure` (Server.Core.Diagnostics); `CrossEntityCycleException.Cycle`; `CrossEntityCallScope.CurrentChain`.

### Fixed

- After session loss recovered via `SessionRecoveryAction.Reconnect` (Resume → SessionUnknown, e.g. a meta restart), every client RPC hung: the client kept numbering requests from the old session while the new one waits for id 1. A new session now restarts request numbering; calls still pending then fail with `SessionLostException`.
- `RestartSessionAsync` no longer carries the last completed request id into the next Resume (the server refused the new session's requests as stale).

## [0.50.0] - 2026-12-02

Audit release: generator, one config model, server sessions and security, client dispatch, ServerPatch per collection element, config versioning and transformers. Lockstep client/server deploy.

### Changed

- **Breaking:** `[ServiceConfig(typeof(T), "Name")]` is the only config declaration. Removed: `[MetaService(ConfigType / DefaultConfig)]`, `[MetaConfig(Default)]`, `Context.Config` / `ConfigVersion`, `MetaServiceConfig.ConfigType`, `ICrossEntityResolver.GetEntityConfig`, the primary-config provider members (`InitializeConfig[Async]`, `ResolveClientConfigVersion`, `ResolveEffectiveConfigVersion`, `GetCachedConfigForClient`, `GetSchemaFloorConfig[Version]`). Migration: `ConfigType = typeof(C)` → `[ServiceConfig(typeof(C), "Config")]`; register the client provider explicitly (no auto-default).
- **Breaking:** `[MetaStateVersion]` requires the config type; a gate may name a config no service binds.
- **Breaking:** `IConfigVersionResolver.ResolveVersion(configTypeName, stateTypeName, entityId, defaultVersion)` — called per config on Private/Shared pin and unpinned resolution, never for Global.
- **Breaking:** `IsClientConfigCompatible(callerClientVersion, out requirement)`; `FeatureRequirement.MinRequiredVersion` names the unmet condition (`"{Config} >= M.m"`).
- **Breaking (wire):** config versions travel as `List<ConfigVersionEntry>` (type key + version) under new field ids.
- `SubscribedEntityInfo.Configs` lists every `(type, version, instance)`; `ConfigType` / `ConfigVersion` / `Config` removed.
- `ServerMethodEntry.ConfigTypeFullNames` replaces `ConfigTypeFullName`.

- **Breaking (behaviour):** a `[MetaMethod]` without `Mode` runs **Optimistic** on the client, as documented. The client generator had used Server since 0.1.0, so `SkipServerOnFalse`, `Sync` and `DeepStateCheck` on such methods had no effect. Check those bodies for determinism.
- **Breaking (wire):** `SignatureHash` treats `ValueTask[<T>]` as `Task[<T>]`; `ArgHash` includes the transformer of each transformed parameter. Old clients are rejected for affected methods.
- **Breaking:** Query methods no longer get a synchronous member on `*ApiClient` (it did not compile for `Task<T>`). Use `*QueryApi`, or `Mode = LocalQuery` for reads over a subscribed entity.
- **Breaking:** new build errors — `SHMETA_OPT_GLOBAL` (Optimistic on a Global service with a config; opt out with `AllowOptimisticOnGlobal = true`), `SHMETA_DSC_MODE` (`DeepStateCheck` outside Optimistic), misdeclared `[Tracked]` fields, more than 100 `[Tracked]` fields per type.
- `{Method}Sync` throws when the server forces ServerPatch for this client, whatever the `SyncPolicy`.
- `*ServerApi` no longer emits Signal methods (they could only fail).
- Generated file names are namespace-qualified.
- `[OrderedExecution]` removed (never implemented).
- **Breaking (wire):** the client signature hash is `MetaClientSignature.ComputeHash()` — SHA-256 of the canonical content — and the server recomputes it on registration, refusing a mismatch, repeated method ids or oversized signatures. Every client re-registers once.
- **Breaking:** session-bound `ISessionManager` methods take the caller's `sessionId` (`SetObserverAsync`, `ClearObserverAsync`, `OnTransportDisconnectedAsync`, `Subscribe/UnsubscribeFromEntityAsync`, `AcknowledgeSequenceAsync`); a stale or empty id is ignored. `GracefulDisconnectAsync(Guid.Empty)` no longer matches any session.
- **Breaking:** the debug API is closed unless `MetaTransportOptions.AllowDebugApi = true` is registered (it was open when no options were registered).
- **Breaking:** RPC ordering is always on; `SessionManagerOptions.EnforceRpcOrder` is removed. Request id 0 is refused. Refusals before the session (`ISessionManager.RejectRequestAsync`), unsubscribed targets and failed calls are error ops in their turn; an unreachable session answers `SessionErrorKind.Retryable` (the client keeps the call). Stall stages run on a timer and `MaxStallDuration` ends the session. Queries and signals go straight to the entity grain. `ConnectAsync` takes the observer.
- **Breaking:** `FileGrainStorage` layout and format: encoded, case-safe names and an ETag header — old files are not read (one warning; migration in the guide).
- **Breaking:** `ILobbyGrain.RequestMatchAsync(profileEntityId, playerId, MatchRequest)`; `MatchRequestResult` removed (unused). Reference lobby: player count 2..64, `MaxWaitSeconds` → `OnMatchCancelled(Timeout)`, `SkillRating` matching, `OnMatchmakingUpdate`; no callback into a cancelling caller. `AddSharedMetaLobby()` registers `ILobbyRequester`.
- **Breaking (behaviour):** `Context.GetState<T>` returns null for an entity nobody created, as documented (it returned a default state). A cross-entity call back into an entity waiting further up the chain (A → B → A) throws `CrossEntityCycleException` at once instead of timing out; cross-entity calls carry `RpcCall.CallChain`.
- **Breaking (behaviour):** frame mode works again (lost in 0.12.1): with `ImmediateMode = false` (default) other clients' broadcasts are applied only in `ProcessPendingBroadcasts()`; replies to own calls still arrive on their own. Clients without a frame loop set `MetaClientOptions.ImmediateMode = true`. `ProcessPendingBroadcasts()` returns the number of responses applied.
- **Breaking (behaviour):** a broadcast handler that blocks on an RPC (`.Wait()`, `.Result`) now hangs — handlers must continue with `await`. A delivery stuck over 5 s is logged.
- `SessionRecoveryAction.Restart` performs the full restart (`MetaClient.RestartSessionAsync` after a transport re-dial); it only disconnected. `ClientDispatcher.RestartHandler`.
- **Breaking:** `ICrossEntityResolver`: `GetEntityConfigs` / `RecordCrossEntityResult` / `TakeRecordedResults` replaced by `PrepareTargetContext` and `NotifyEntitiesMutated`; locally run cross-entity results are collected per call in `MetaContext.CrossEntityResults` (`CrossEntityLocalResult.StateTypeName` added). `CrossOptimisticMetaContext` takes the serializer. `MetaServiceConfig.EntityReplayDispatcher` takes the entity id; `MetaServiceConfig.StateRefresher` removed — snapshots reach API clients through `IRefreshableApiClient`.
- `IClientDispatcher.IsInSnapshot`; call responses carry `ContainedInSnapshot`.
- **Breaking:** removed `IMetaServiceResolver.OnMethodReplayed` (both overloads), `IMethodSubscription`, `MethodReplayedContext`, the unimplemented `IMetaClient` and its delegates (`LocalMethodInvoker`, `DirectLocalInvoker`, …), `MetaServiceConfig.LocalInvokerFactory` / `ConnectFactory`, and `ExecutionModeManifest`. Migration: declare `[MetaMethod(ReplayEvents = ReplayEvents.After)]` and subscribe to `api.On{Method}_Replayed`.
- **Breaking:** `ChangeNode.ChildStartIndex` → `FirstChildIndex` / `LastChildIndex` / `NextSiblingIndex`.
- **Breaking (wire):** ServerPatch ships dictionaries per entry, hash sets per item and arrays per element; element wrappers come from the indexer, `TryGetValue`, `Values` and enumeration. The patch tree has its own format, `PatchCodec`, for MemoryPack and MessagePack projects. Migration: code that serialized `PatchNode` itself uses `PatchCodec.Encode` / `Decode`.
- **Breaking (behaviour):** dictionary and hash set iteration order is not replicated. `DeepStateCheck` compares the generated `{State}CanonicalHash`, which ignores it.
- **Breaking:** `[MetaConfigVersion]` patterns: an omitted Config component is 0, `*` and `N+` (latest patch ≥ N) are allowed only in the Config patch, and priority is by position. A malformed or duplicate pattern throws and fails the build (`SMCFG001` / `SMCFG002`).
- **Breaking:** `IConfigRegistry.PublishIfChangedAsync` and `IConfigAdminGrain.UploadAsync` refuse different bytes under a published version by default (`failOnDrift: true`); `ConfigSeedStrategy.LoadAlways` is the only overwriting bootstrap.
- **Breaking:** `EntityGrain.ForceMigrateToFloorAsync(floor, evenWithSubscribers = false)` returns `ForceMigrateOutcome` and skips entities with live subscribers. When forced, it revokes their subscriptions and the clients re-subscribe.
- **Breaking (behaviour):** an active config pin also locks the schema on subscribe (Private / Shared).
- **Breaking:** an argument transformer boxes once before the body and unboxes under the configs the call ran with. A method whose parameter needs state the call site cannot have is `[Obsolete(error)]`: on `*QueryApi` this also covers config-aware transformers; on a cross-entity caller and `*ServerApi`, state-aware ones only.
- **Breaking:** new build errors — two `[MetaInit]` in one class, a wrong `[MetaInit]` signature, `[MetaStateVersion]` without `[MetaInit]`, a transformer for another state, an unusable `[Transform]`.
- `[NoMigrate]` runs under the highest published config below the next schema threshold (`IMetaConfigProvider.TryResolveLatestBelow`).
- Server-originated calls migrate under the version their configs resolve with: the owner's, else the server default.
- Nested `[MetaConfig]` types are named by `Type.FullName` everywhere, so their signature hash changes. Configs used only by stateless services are registered, served and catalogued.
- The client waits for a config version it lacks before delivering a response that ran under it, and before installing a Refreshed snapshot.
- The config download route parameter is `{configType}`. `TransformerAttribute.UseResolver` is obsolete.
- `FileConfigCache.KeepVersions` (default 3); `UnityConfigDownloader.TimeoutSeconds` (default 30); `HttpMetaAuthProvider(HttpClient)`.

### Added

- Several service assemblies in one process: `[assembly: MetaMethodIdRange(start)]` gives an assembly its own method-id range; overlapping ranges or a shared interface namespace fail the build (`SHMETA_ID_RANGE`, `SHMETA_ID_OVERFLOW`, `SHMETA_SERVICE_NS`). Services of one state may come from different assemblies. The server registers `MetaServerSignature.Merge(...)` over all of them; `ClientSignatureDefault.Add` merges client signatures (`ClientSignatureDefault.Value` is now read-only — pin through `MetaClientOptions.ClientSignature`). One service assembly needs nothing — its ids are unchanged.
- `MetaServerSignature.MethodIdCapacity` — size for tables indexed by method id.
- `IDesyncDiagnostics.OnCrossEntityResultMismatch` — CrossOptimistic now compares nested cross-entity results with the server's: paired by (entity, method), null results compared by declared type, a local call with no server counterpart reported.
- `CollectionPatchApplier.ApplyToField` — field-level list patching where either side may be null.
- ServerPatch project support: `[PatchAdapter]` / `PatchAdapter<T>` for member types the generator cannot wrap; tracked overloads of static helpers in `partial` classes; `[PatchWhole]` to accept an object travelling whole.
- Diagnostics:
  - `SMPATCH001` — opaque member type;
  - `SMPATCH002` — a state object travels whole;
  - `SMPATCH003` — in-place changes the patch cannot see;
  - `SMHASH001` — implement `ICanonicalHashable`;
  - `SMORDER001`–`003` — code that depends on dictionary / set iteration order; mark order-free loops with `.Unordered()`.
- `IMetaConfigProvider.ResolveLatestMatching(major, minor, minPatch)` and `TryResolveLatestBelow`; `MetaConfigVersion.TryParseLenient`.
- `ISessionManagerReference.NotifySubscriptionRevokedAsync` — an entity revokes a session's subscription; the client re-subscribes.

### Fixed

- **Security:** a Resume reclaim at an unchanged entity sequence skipped the access policy — any player could claim another's `OwnerOnly` / `UserOwned` / `Authorized` entity. It also skipped `[MetaInit]` and the schema compatibility check.
- **Security:** a superseded connection closing late tore down the session that replaced it; its observer renewal re-attached it to the new session's broadcasts.
- **Security:** `RegisterClientSignature` from a connection without a session, or with another `SessionId`, is refused. HTTP polling disconnect checks the connection owner.
- A reconnect after graceful disconnect could hit a null pending-packet list.
- The signature registry publishes a signature only after persisting it; its silo cache is bounded.
- Removed a dead Orleans surrogate for `RpcCall` that carried 4 of its 11 fields (the generated codec took precedence).
- `[MetaInit]` / migration run lazily by a cross-entity or `ServerApi` call persisted the state with the old schema version, so the next activation ran it again over migrated data.
- A method or trigger that threw left the patch wrapper set for the next call.
- `Context.GetState<T>` in a Query method failed ("Writer already completed").
- A force-patched subscriber got the replay of a body that changed nothing instead of an empty patch (method and trigger).
- Cross-entity calls made by triggers, by a nested self-call, or before the method failed were dropped from the result, leaving the caller's session holding that entity's broadcasts.
- `AugmentedCapabilities` reached no client (subscribe response, repeat subscribe, Resume verdicts).
- Ordering: an in-order request that failed or targeted an unsubscribed entity, or was refused by the handler, never advanced the baseline and stalled every later call; `AdvanceLastDispatched` on Resume misaligned the ring; a resend carrying an ack of its own response missed the cache.
- A subscribe or reclaim overwrote broadcasts already held for the entity; Resume could lose broadcasts between the response and `SetObserver`; ops of one entity could be reordered in batches over 16; deferred responses released together came out reversed.
- A stash-overflow termination kept the session's subscriptions; a partially failed Resume kept the reclaimed ones; cross-call slot markers were created for entities the session does not follow.
- Lobby: `PlayerCount <= 0` spun the grain forever; `CancelMatchAsync` called back into the waiting caller (30 s deadlock); the request that completed a match reported position 0 with a wait estimate.
- Config invalidation stopped reaching a silo once the directory grain deactivated (subscription now renewed and version lists reconciled); a failed provider start could not be retried; an unpublish could be undone by an in-flight refresh; providers were never warmed up without a bootstrapper; `DefaultClientVersionService` required `MetaTransportOptions`.
- `FileGrainStorage`: two grain ids differing in case shared a file on case-insensitive file systems; ETag checks missed blind writes, writes after delete and same-tick writes; clear ignored the ETag.
- Config download endpoints reject malformed versions (they became 0.0.0), the typed one no longer 500s on a cold silo and answers 404 for an unpublished version; both send `Cache-Control: immutable`. The admin grain refuses malformed versions instead of publishing 0.0.0.
- A permission push older than the connection's current set is ignored. `ServerApi` notifications with the generic serializer no longer hand the receiver a returned pool buffer.
- Resume verdicts dropped `AugmentedCapabilities` on the wire, clearing the client's per-entity overlay on every reconnect.
- A superseded or terminated connection stayed bound and kept serving queries and signals under its last permissions; a `SessionConnect` kept a higher-generation permission set from the connection's previous player.
- Client signatures with separators in names, repeated (service, alias, version) or empty state types are refused (they could reproduce another build's hash).
- A method that changed nothing sends an empty patch, not a missing one, to a force-patched caller's own response too.
- A `Retryable` answer is resent by the dispatcher itself (it waited for `ProcessPendingBroadcasts`).
- Broadcasts arriving while a subscribe / reclaim snapshot is in flight are held until it lands; the snapshot never moves the baseline back.
- Persisted subscribers whose config can no longer resolve no longer block activation; queries carry the call chain; multi-hop CrossOptimistic calls report every entity they moved; a migration whose call failed is written by the next successful call; lobby deliveries run in order; a refresh that lost to an unpublish no longer resurrects the version; the multi-config download endpoint answers 404 for an unpublished version.
- Signals bind the caller's configs and version; a nested self-call runs as server-internal; trigger `ForcePersist` is honoured; config pins come back on reactivation and a rejected subscribe releases its pin.
- Client: a broadcast sequenced after a Server / ServerPatch / ServerReplace reply could be applied before the caller replayed that reply (continuation posted to a `SynchronizationContext`, reply delivered by another thread).
- Client: two threads could deliver responses at once when one was started from a broadcast handler.
- Client on Resume: missed packets were applied before the Refreshed snapshots and the snapshot moved the entity sequence back; broadcasts already contained in a snapshot are now dropped.
- Pending calls of a lost session fail with `SessionLostException` (an `InvalidOperationException`), as documented.
- A client that only listens acknowledges received packets (every 64 / 5 s); the server kept up to 1000 of them.
- A delayed retry stops on dispose / restart; a resend that failed on a live connection is retried; `Dispose` detaches `OnRequireSessionReconnect`.
- CrossOptimistic, local target: no `EntityId`, `CallerId`, randoms (NRE on `Context.Random` / `[NamedRandom]`), serializer or siblings; the target's `OnStateMutated` never fired; two concurrent calls shared one results list.
- An entity subscribed lazily by a CrossOptimistic call dropped every broadcast of its service for good.
- Foreign-service replay had no `Context.EntityId` and no sibling resolution.
- A Refreshed snapshot / failed-call resync bumped `MutationCount` once per API client plus once, fired `OnStateMutated` before the clients had the new randoms and error reset, and ran game handlers under the resolver lock. A disposed API client stayed subscribed to `OnMutated`.
- A Server / ServerPatch / ServerReplace reply already contained in a Refreshed snapshot was applied on top of it again (ServerReplace rolled the snapshot back).
- Resolver registries are locked; an unknown method's state bytes are no longer applied to every state type sharing the entity id when the client has no state-type map.
- `[Tracked]`: a field changed after a change to another tracked object (CrossOptimistic, nested tracked objects) was missed or reported under the other object; a field written twice reported the first write. A throwing change subscriber left the tracker current and skipped the remaining subscribers; subscriptions were not thread-safe.
- ServerPatch: a write into a `Dictionary` value or array element (`PatchState.ById[id].Hp -= 10`) changed only the server — the patch stayed empty. Each write to a dictionary / set / array re-serialized the whole collection.
- Deep desync report: differences in list ops (insert / remove / set / clear / replace) were not reported, element paths of one-sided subtrees were wrong, and a patch present on one side only produced an empty diff.
- `DebugConnectionWrapper`: `RequestHang` now hangs (it threw at once); stateless config resolution passes through (it threw `NotSupportedException`); a failed reconnect in `SimulateTemporaryDisconnectAsync` no longer mutes the connection for good.
- A cross-entity cycle through server code (A → `[ServerMetaService]` → `ServerApi` → B → A, or server code calling back into its own entity) blocked until the grain call timeout; a `ServerApi` call made inside an entity call now carries and checks the call chain (`CrossEntityCallScope`).
- `FileConfigCache` wrote non-atomically and evicted every other version of the config type; `MetaClient.LoginAsync` and `HttpMetaAuthProvider` created an `HttpClient` per call; `UnityConfigDownloader` had no timeout and resumed awaiters inside the request callback.

- Configs on a state served by several services: the client read a sibling's config at another service's index; the client now keeps one config pool per entity, so a service it never opened replays under its own config.
- Replay under the executed config version for every config, not only the primary (`Server` responses, patch fallbacks, broadcasts, trigger ops).
- `[MetaConfigStructureBoundary]` on a `[ServiceConfig]` config force-patches the services binding it.
- Executed config versions on normal calls could be stale (`Context.ConfigVersions` was not set).
- A refreshed subscription re-materializes its configs; `[NoMigrate]` floor configs are fetched asynchronously before the call.
- `ValueTask` / `ValueTask<T>` on cross-entity callers, Notification, `[ServerMetaService]` bridges and QueryApi.
- `[ServerMetaService]` bridges with types from other namespaces (`List<T>`, DTOs) compile.
- A `[MetaServiceImpl]` class with any name, or in another namespace than its interface, compiles on client and server (it had to be `{interface namespace}.{interface name without I}`).
- With several service assemblies the server registered the first one's signature only and the client kept the last one loaded.
- Foreign-service replay unboxes `[Transformer]` arguments.
- A nullable `List<T>` patched while null on the receiver kept its old value; reading it through `PatchState` threw.
- `PatchState` reads a null collection (list, dictionary, set, array) as null, like the raw state, so `_PatchTracked` and DeepDesync branch the same as Optimistic and a pure read ships no patch; nullable collection properties are nullable on the wrapper and accept null.
- `[Tracked]` types in several namespaces compile.
- `using static ExecutionMode` and named constants in `[MetaMethod]`: a `Mode = Signal` method became an RPC; a constant `GenerateClientApi = false` lost the dispatcher gate.
- `DeepStateCheck` was ignored on the server for parameterless methods.
- The server signature reported `DeepStateCheck = None` for every method.
- Partial service interfaces, impls and states; states inheriting `ISharedState` from a base class.
- Same-named services or stateless configs in different namespaces no longer abort the generator.
- Contract methods declared on the impl are on every surface (method ids, replay, cross-entity, QueryApi).
- Keyword parameter names (`@event`) in generated callers.
- Read-only validator catches `++` / `--`, uses the state's real `[NamedRandom]` and dependency names, and checks legacy `Query = true` methods.
- Foreign-service replay validates every awaitable; async replay bodies report their exceptions.
- `MetaRandom.Next(min, max)` overflow on wide ranges.
- NuGet: `SharedMeta.Core` (netstandard2.1) references `MessagePack.Annotations` instead of bundling stubs (CS0433 next to MessagePack).
- ServerPatch and deep desync failed on MessagePack projects (`PatchNode is not registered in resolver`).
- ServerPatch: generic sub-types collided by name (CS0101), and types with private setters broke the build once wrapped (CS0272). Inherited members were not tracked.
- A pinned call could run under a config cached for another client version, or report versions it did not run under.
- Transformers:
  - a value was boxed after the body had changed the state;
  - broadcasts unboxed under the session's configs;
  - the ServerPatch / ServerReplace fallback replay got the caller's raw object;
  - the client's local cross-entity caller skipped box / unbox.
- Sibling services re-resolved configs past the pin. Nested configs were not found by the byte source, download URL or stateless resolution.
- A replay at a config version the client had not downloaded ran under the session's config, and the state diverged until the next snapshot.
- An unchanged republish rewrote the publish audit. `ConfigContentDriftException` could not cross a grain boundary.
- A client refused on automatic re-subscribe kept claiming the entity and failed the next Resume.
- `ServiceConfigLookup.Find<T>` could return a derived config. `FileConfigCache` kept `+` in nested type names. `DirectoryConfigBootstrapper` read `1.2.old.bin` as 1.2.0.

## [0.49.0] - 2026-11-24

Inspector (preview): call capture, TimeMachine timeline and graph, MCP endpoint and web viewer for a running server.

### Added

- **Preview:** `CoreGame.SharedMeta.Inspector` — opt-in server module (`AddSharedMetaInspector`) capturing meta calls with arguments, results and state, cross-entity hops, broadcasts and sessions, at a level set per method, entity and player. Off by default; its API may still change in minor versions.
- **Preview:** `CoreGame.SharedMeta.Inspector.Mcp` — Streamable HTTP MCP endpoint with 17 tools (`MapSharedMetaInspectorMcp`) and an embedded web viewer (`MapSharedMetaInspectorUi`): timelines, graphs, call trees, state at a sequence, live state, opt-in `invoke_method`. Loopback only by default, `ApiKey` for remote access.
- **Preview:** `CoreGame.SharedMeta.Inspector.Nats` — multi-silo over NATS JetStream: every inspector sees the whole cluster, reads entity history back from the stream, shares capture settings and the method table through KV.
- **Preview:** `CoreGame.SharedMeta.Inspector.Service` — `sharedmeta-inspector` dotnet tool: standalone viewer and MCP over the NATS stream.
- Generator: when the server references an assembly with `[assembly: MetaCallTapProvider]` (the Inspector does), the provider routes dispatches through `IMetaCallTap` and `GeneratedMetaMethodDescriptors` (method table with argument and result codecs) is emitted. Without it the generated code is unchanged.
- `MetaCallContext.ParentSpanId` — span of the hop that caused this one; not written to log scopes.
- `IMetaCallObservationGate` — lets an `IMetaServerObserver` switch per-call notifications off; while it is closed the transport skips building `MetaCallInfo`.

### Fixed

- Client: `ServerPatch` and `ServerReplace` broadcasts (both owned and unowned services) and direct responses advance optimistic and named randoms before applying state and firing `OnMutated`, so synchronous mutation handlers see them in step.

Guide: [docs/INSPECTOR.md](https://github.com/CoreGameIO/SharedMeta/blob/main/docs/INSPECTOR.md).

## [0.48.0] - 2026-11-23

`[MetaInit]` sees the triggering client's configs; fresh entities start at the current schema.

### Changed

- **Breaking (behaviour):** a fresh entity gets one `[MetaInit]` call with `target` = the highest schema its client allows; build the current shape and return `target`. Ladder-style inits still run the remaining steps.
- **Breaking (behaviour):** `[MetaInit]` and every `[MetaStateVersion]` step run under the triggering client's configs; `(1,0,0)` and threshold-version pinning removed. Migration: a step that relied on its threshold config must read the current one.

### Fixed

- `[MetaInit]` on a new entity threw NRE reading a `[ServiceConfig]` (`Context.Configs` was unset before init).
- Lazy init on an active entity could see configs left by a previous call from another client.
- Migration steps no longer read unwarmed config versions synchronously (failed on `BroadcastingConfigProvider`).
- A step whose conditions named one service twice ran its `[MetaInit]` twice.

## [0.47.0] - 2026-11-21

Call ids across client and server logs, opt-in per-method and per-endpoint metrics, analytics hooks.

### Added

- Every call carries a call id (W3C trace id) from the generated client to the server: `TraceParent` on call requests and `RpcCall`; `Context.Call` exposes it to service code.
- `ILogger` scope on every server hop (`CallId`, `SpanId`, `PlayerId`, `EntityId`, `Service`, `Method`, `ClientRequestId`); `Context.Log` inherits it.
- `services.AddSharedMetaTelemetry(o => …)` with `MetaTelemetryOptions`: `MethodMetrics`, `Include/ExcludeMethods`, `TransportMetrics`, `LogScopes`, `AcceptClientTraceContext`, `AnalyticsLog`.
- `[MetaMethod(Metrics = …)]` / `[MetaService(Metrics = …)]` opt a method into its own metric series.
- Hub and HTTP endpoint metrics (`sharedmeta.transport.*`, `sharedmeta.auth.requests`): `AddMetaSignalRTelemetry()`, `AddMetaMuxTelemetry()`; polling, auth and config download add theirs when `TransportMetrics` is on.
- Query and Signal metrics and spans; transport-handler span `sharedmeta.server.*`; `RpcResponseBytes`, `DesyncDetected`, `MethodRejected`, out-of-order stash metrics.
- `IMetaServerObserver` and `IMetaClientCallObserver` (`MetaClientOptions.Telemetry.CallObserver`, generated `QueryApi` constructor) for analytics; `SharedMeta.Analytics` log category via `AnalyticsLog`.
- Stable `EventId` / `EventName` on framework log messages.
- Client meters wired: RPC round trip, replay duration, desync, config cache; on by default in the NuGet client.

### Changed

- **Breaking:** methods without their own series are tagged `method="_other"`. Migration: `MethodMetrics = MethodMetricsMode.All` keeps the per-method breakdown.
- **Breaking:** `sharedmeta.server.rpc.total_duration` is tagged `service` / `method` instead of `method_id`.
- **Breaking:** `ISessionObserver.OnSessionTerminated(MetaSessionEndReason, string)`; `session.terminated.count{reason}` reports the real reason.
- Unity: client meters need `SHAREDMETA_CLIENT_TELEMETRY` (set from the DiagnosticSource package, or by hand under NuGetForUnity).

### Fixed

- Failed methods were recorded as `result=success` in RPC metrics.
- A second SessionConnect on one connection no longer inflates `sharedmeta.session.active`.

## [0.46.1] - 2026-11-15

Dependency bumps for MessagePack and SignalR security advisories.

### Security

- `MessagePack` 3.1.7 → 3.1.12 (GHSA-qhrr-8q5h-9q3h, memory-exhaustion DoS).
- `Microsoft.AspNetCore.SignalR.Client` / `SignalR.Protocols.MessagePack` and `Microsoft.Extensions.*` 10.0.9 → 10.0.15 (GHSA-334f-vvp4-7g6p, GHSA-86xp-94pg-8r6r).
- Wizard: generated projects get `MessagePack` 3.1.12 and Unity SignalR 8.0.34 (was 3.1.4 / 8.0.24, both vulnerable).

### Changed

- `MemoryPack` 1.21.4 → 1.22.0 in the NuGet packages and Wizard templates.
- Expedition example: Unity 6000.3.24, SignalR 8.0.34 and MemoryPack 1.22.0 on client and server.

### Fixed

- `ConfigVersionInfo.PublishedAtUtcTicks` (`long`) replaces `PublishedAt`, now `[Obsolete]`: MemoryPack wrote `DateTimeOffset` in a runtime-specific layout. Existing records migrate on `ConfigMetadataGrain` activation.

## [0.46.0] - 2026-11-14

Logging moves to `Microsoft.Extensions.Logging.ILogger`; HTTP polling hosts get config download and a clean shutdown.

### Changed

- **Breaking:** `ILogger` replaces `IMetaLogger`; `IMetaLogger`, `MetaLogLevel`, `NullMetaLogger` and `ConsoleMetaLogger` are removed. Migration: pass an `ILogger` to `MetaLog.SetLogger` (.NET: `LoggerFactory.Create(b => b.AddSimpleConsole())`); Unity loggers implement `ILogger.Log<TState>`.
- `Context.LogInfo` / `LogWarning` / `LogError` take message templates and stay structured on the server.
- Unity: the UPM package ships a minimal M.E.L. shim under `#if !HAS_MEL`. Set `HAS_MEL` when M.E.L. comes through NuGetForUnity; `HAS_SIGNALR` requires it.
- NuGet `SharedMeta.Core` depends on `Microsoft.Extensions.Logging.Abstractions` (8.0.3 or later on netstandard2.1).
- `AddMetaConfigPublicUrl` / `MapMetaConfigDownload` moved from `Transport.SignalR` to `Server.Core`, same namespace, so HTTP polling hosts have them too.
- `MetaClient.ConnectAsync` throws `MetaSessionConnectException` with `FailureReason` (still an `InvalidOperationException`); the `AccessTokenSource` retry no longer fires on `IdentityUnknown`.

### Fixed

- Server shutdown no longer calls grains after the silo stopped: HTTP polling connections and `BroadcastingConfigProvider` are released on `ApplicationStopping` / `StopAsync`.
- `UnityConfigDownloader` and `UnityMetaAuthProvider` work in Edit Mode.
- Wizard: the generated client used a removed `RegisterDownloadingConfigProvider` overload; SignalR setup also sets `HAS_MEL`; templates use `[ServiceConfig]`; the generated client logs in again when the server no longer knows the cached player.

## [0.45.1] - 2026-10-18

Concurrent resolves of one entity no longer leave a dead API client in the cache.

### Fixed

- Two concurrent `GetServiceAsync` calls for one entity could cache an API client that threw `ObjectDisposedException` on every call; concurrent resolves now share one subscribe and one live client.
- A cross-entity subscribe racing `GetServiceAsync` on the same entity no longer kills the API client either.
- `DisconnectAsync` / supersede restart during an in-flight subscribe fails that resolve with `OperationCanceledException` instead of caching the dropped connection afterwards.

## [0.45.0] - 2026-10-14

Cross-entity calls to Query methods no longer broadcast to the target's subscribers.

### Changed

- `GetI{Service}(id)` calls to a `Mode = Query` method run read-only on the target: no sequence advance, no broadcast, no persistence. The result is still recorded into the caller's replay.

### Added

- `IServerRecordContext.QueryEntityAsync` and `IMetaProvider.HandleQueryFromEntityAsync`; default implementations fall back to a full cross-entity call.

## [0.44.2] - 2026-10-12

A config publish while the server runs no longer breaks entities that stay active.

### Fixed

- After a config publish or republish (e.g. a rolling redeploy with changed config), every RPC and query of an active entity failed with `no cached config for X` until it deactivated. Per-call config is now materialized through `GetConfigAsync` before every dispatch, client calls and queries included.
- `BroadcastingConfigProvider` replaces a republished version's cached instance before announcing the publish, instead of dropping it; a newly published version becomes resolvable only once it is materialized. Sync reads (`[NoMigrate]` floor configs, migration steps, HTTP config endpoint) no longer miss after a publish.

## [0.44.1] - 2026-10-11

Unity no longer reports GUID conflicts with the Addressables package on import.

### Fixed

- `MessagePackMetaSerializer.cs.meta` and `MetaMessagePackOptions.cs.meta` shared GUIDs with test scripts in `com.unity.addressables` 2.11.2; both now have unique GUIDs.

## [0.44.0] - 2026-10-09

A state can normalize itself after it is read from storage, e.g. fill a member added after old records were written.

### Added

- `IStateLoadedHook` on an `ISharedState`: `bool OnLoadedFromStorage()` runs on the server once per entity activation, before `[MetaInit]`. Returning `true` persists the fix on deactivation, even without calls. Clients always receive the normalized state.

## [0.43.1] - 2026-10-07

Session manager records from versions before 0.43.0 no longer block server start-up; entity activation stops logging a caught exception when config versioning is unused.

### Fixed

- `SessionManagerGrain` failed to activate on records written before 0.43.0 (`SessionResponse` field 4 changed type). The record now lives under a new state name `"sessionMgr2"`; old records are ignored and the client reconnects once. Old `sessionMgr` data can be deleted.
- Entity activation no longer throws and logs a caught exception when `IConfigVersionResolver` is not registered; optional services resolve through `MetaProviderBase.OptionalServiceResolver`.

### Added

- Session resume records persist under grain storage `SessionStorage.ProviderName` (`"SharedMetaSessions"`), falling back to `"Default"`. Register a separate provider (in-memory, or a store that can be wiped) to keep them apart from game state.

## [0.43.0] - 2026-10-01

Subscribers move to their own store and survive idle deactivation; reconnect and session-loss recovery keep client and server in sync; triggers and server-computed modes behave as documented; a method failing on the server no longer stalls or diverges subscribers; transformers can read a service config.

### Breaking

- Entity subscribers persist in a separate record under grain storage `EntitySubscriptionStorage.ProviderName` (`"SharedMetaSubscriptions"`), falling back to `"Default"`. `EntityGrainState.Subscribers` is removed; subscriptions from before the upgrade are not carried over.
- **Wire-breaking:** state types travel as negotiated ids instead of full names (subscribe, unsubscribe, RPC, claims, verdicts, ops). Update client and server together.
- `IConnection.SubscribeAsync` / `UnsubscribeAsync` take a `ushort stateTypeId`; `IClientDispatcher.UnsubscribeAsync` takes the `stateTypeName`. Migration: custom transports put the id on the request as given.
- `IClientDispatcher.GetLastKnownEntitySequence` takes the state type name.
- `MetaServiceResolver.DisconnectAsync` now ends the server-side subscription.
- `[MetaMethod(Mode = ServerPatch | ServerReplace)]` is now honoured by the server without a runtime `IExecutionModeProvider` override: the method ships a patch / the full state instead of a body replay.
- `IClientDispatcher.OnBroadcast` takes an optional `stateTypeName`.
- Removed dead API: `MetaContext` transformer helpers (`GetTransformer`, `BoxValue`, `UnboxValue`, `TryAutoBox`, `TryAutoUnbox`, `ReadWithAutoUnbox`, `WriteWithAutoBox`, `TransformerRegistry`), `MetaContext.Observe` / `GetExternal`, `TransformerRegistry` / `ITransformerInvoker`, `MetaClient(Options).TransformerRegistry`, generated `TransformerRegistrations`, `GameServiceDiscoveryBase.GetDispatcher` / `CreateService` and the generated server `GameServiceDiscovery`. Migration: box by hand with `MetaTransformer<T>.Instance`; reach `[ServerMetaService]` bridges as declared dependencies; call services from server code with `GetServerApi<T>(entityId)`.
- Signature arg hashes change (nullable reference annotations no longer count); clients re-register once.

### Added

- Register a fast store (e.g. Redis) under `EntitySubscriptionStorage.ProviderName` for subscriber records.
- A subscription lost with its store is repaired on the player's next call; if the player missed operations, that call fails and the client reloads the entity (`SessionNotice.SubscriptionLost`).
- `SessionResponse.ErrorKind` — the client decides resend / fail / supersede from it, not from the message text.
- A replay that leaves recorded server values unread is logged as an error naming the entity.
- Config-aware argument transformers: `IConfigArgumentTransformer<TComplex, TSimple, TConfig>` and `IStateConfigArgumentTransformer<…, TState, TConfig>` box/unbox against a `[ServiceConfig]` config. The build fails if a service using one does not declare that config.

### Changed

- Subscribe, unsubscribe and reconnect no longer rewrite the entity state.
- Under ServerPatch every subscriber receives the patch, not only the caller.
- Resent-RPC lookup is O(1) instead of a scan over all unacknowledged packets.
- A method that throws on the server sends the entity's resulting state and random positions to every subscriber (the caller gets it with its exception) and writes nothing to storage. Not a rollback — see GUIDE "When a Method Throws on the Server". New `INetwork.OnStateResync` (no-op default).
- The generated dispatcher refuses a client call to a `GenerateClientApi = false` method with `MetaNotClientCallableException` (an `InvalidOperationException`, same message).

### Fixed

- An entity collected after 15 minutes idle came back with no subscribers and stopped broadcasting.
- Reconnect dropped a legacy client's force-patch tailoring and client version on the entity.
- Default session-loss recovery kept the client's stale state instead of installing the re-subscribed snapshots.
- Unsubscribing never reached the server; the entity kept broadcasting to the player and Resume reclaimed the subscription.
- Two state types sharing an entityId: only one was claimed on Resume and recovered after session loss, and both claimed one merged sequence number.
- Removed misleading `serverSeq` / `clientSeq` from the generated desync log.
- Triggers: an Optimistic / CrossOptimistic caller never ran them locally; clients taking a method or its trigger as a force-patch got trigger replays; broadcasts of methods without a local ApiClient dropped them; ServerReplace applied them twice; trigger method ids were not translated for clients with a different method table; a versioned `[Trigger]` on an impl method did not compile.
- A patch or state replace for a method without a local ApiClient left the optimistic random behind the server.
- An op for a method the client does not know was applied to every state type under its entityId.
- A client signature with gaps in `GlobalIndex` failed registration.
- An entity subscribed on demand for a CrossOptimistic call could not apply patches when the last-registered config had no applier.
- Annotating a parameter nullable reported the method's signature as drifted.
- `EntityScope.Shared` documentation promised a subscribe rejection that does not happen.
- A method that threw, or a call refused by a permission gate, took an operation sequence number nothing was delivered under: every other subscriber's session stalled for good. A throw after mutating state also left subscribers diverged and wrote the partial state.
- The `_PatchTracked` copy (generated for every service on a state with a ServerPatch or versioned method) did not compile when a service declared a `[ServerMetaService]` or `[StatelessMetaService]` dependency or used `PatchState`; a self-targeted entity dependency in the copy bypassed the sibling short-circuit.

## [0.42.0] - 2026-09-24

Account-level permissions: `[RequirePermission]` gates a method server-side, and the client learns what it holds.

### Breaking

- Messages about the session itself travel on their own channel: `SessionNotice`, raised by `IConnection.OnNotice`. `SessionResponse.StallNotification` is removed — a stall is `notice.Stall`. A custom `IConnection` must implement `OnNotice`, a custom `IBroadcastSender` `SendNotice`, an `ISessionObserver` `OnNotice`. Update client and server together: a 0.41 client gets no stall notifications from a 0.42 server.

### Added

- `[RequirePermission("Cheat")]` on a method or a service interface — account-level entitlements gating client-originated calls. Any one of the named permissions admits the call; a method's attribute replaces its interface's.
- `IPlayerEntitlements` (server) — the store the gate reads, with a grain-backed default registered by `ConfigureMeta`. Writes come from admin tooling and server code; shared game logic has no way to grant.
- `[assembly: DeclaredPermissions(...)]` — optional; declared, an undeclared name in a `[RequirePermission]` fails the build.
- Clients get their set at connect (`Dispatcher.Permissions`) and a push when it changes mid-session (`Dispatcher.PermissionsChanged`) — the signal to refresh gated UI. Write through `IPlayerEntitlements`, not the storage grain: only the service pushes.
- Generated clients refuse a gated call locally with `MetaPermissionDeniedException` when their set holds none of the names. Advisory — the server checks the set it stamped on the call itself.
- `ServerMethodEntry.RequiredPermissions` — the same table for a backend that does not run `MetaProviderBase`; the local backend enforces the gate from it.
- **Not for in-game roles** (clan leader, party host). Those live in entity state and belong in a check against that state — see `docs/GUIDE.md`.

### Fixed

- Stall notifications reach the client on every transport. The SignalR, BestHTTP SignalR and BestHTTP polling clients dropped them.
- `DeepDesyncCapabilities.Register`, called from generated `RegisterAllServices()`, wrote a non-thread-safe static dictionary: two clients bootstrapped in parallel could corrupt it and throw `IndexOutOfRangeException` far from the cause.

### Notes

- A permission change reaches a live session through a push. If that push fails (logged as an error naming the player), the session keeps its previous rights until it reconnects.

## [0.41.0] - 2026-09-23

### Breaking

- `MetaTransportOptions.MaxClientTimeSkew` (default 30s) bounds an RPC's client-supplied `ServerTimeTicks` to the silo clock. A host running a simulated or accelerated clock must set it to `TimeSpan.Zero`.
- `HttpPollingConnectionManager.GetOrCreateConnection` now takes the authenticated subject and returns `null` when the id belongs to someone else.
- **`[Subscribe]` is deleted.** It never had a consumer in any commit since 0.1.0 — applying it compiled and did nothing. Its client-side intent is now served by `[MetaMethod(ReplayEvents = ...)]`.
- `On{Method}_Replayed` is now opt-in: a method must declare `[MetaMethod(ReplayEvents = ReplayEvents.After)]` (or `Both`) to get it. Existing subscriptions stop compiling until the method is annotated; the error names the method.
- `INetwork` gained `OnBroadcastPre`. One implementation exists in the framework; games implement `IConnection`, not this.

### Added

- `IMetaConfigProvider<TConfig>.PublishGeneration` — a counter bumped on publish/unpublish that entity grains compare to drop their cached config. Default interface member returning 0, so existing providers compile unchanged; a provider that can republish at runtime must override it. `BroadcastingConfigProvider` already does.
- `BroadcastValidator.EnsureSyncCompletion` gained a `ValueTask<T>` overload. `Task<T>` binds to the `Task` one by inheritance, `ValueTask<T>` does not, so a `ValueTask<T>` service method failed to compile on the generated replay path.
- `[MetaMethod(ReplayEvents = ...)]` with `ReplayEvents { None, Before, After, Both }` — client-side UI events around an incoming broadcast. `On{Method}_Replaying` fires before the broadcast reaches local state, `On{Method}_Replayed` after, so a view can read a before/after delta. Default `None`.
- "Before" is raised from `INetwork.OnBroadcastPre`, ahead of every state-application path, so it reads pre-change state under `ServerPatch` / `ServerReplace` as well as for a replayed body. Raising it from the API client's own dispatch would have read post-change state in those modes.
- Query, LocalQuery and Signal methods never generate replay events — they cannot reach the replay path. A throwing `_Replaying` handler is logged, not propagated.

### Changed

- A new `PlayerId` is 128 random bits rendered as 32 hex chars, was 8 hex chars plus the date. Existing ids are untouched; nothing in the framework parses them.

### Fixed

- **Client-supplied time was authoritative on the server.** `RpcCall.ServerTimeTicks` reached `MetaContext.ServerTimeTicks` with no clamp, so every cooldown, timer and regeneration tick ran server-side under a timestamp the client chose. An honest client derives it from the last server sync, so the window is unreachable in normal traffic; a clamped call is logged with player, method and delta.
- **`PlayerId` had 32 bits of entropy per calendar day.** ~1.2% chance of a collision at 10K new players/day, ~25% at 50K — and a collision silently merges two accounts.
- **HTTP polling authenticated by connection id alone.** The token was checked once at `/session-connect` and never again, and a handshake replayed onto a live id rebound that handler to the new caller. The id is now bound to the `sub` that created it and re-checked on every request; anonymous connections are unaffected by design.
- **Interleaved broadcasts could ship the same operations twice.** `FlushOutgoingBatch` cleared its buffer after the notify await, so a broadcast interleaving at that point re-shipped the previous batch under a new session sequence — and the client has no per-entity dedup.
- **Two namespaces in one assembly did not compile.** `GameMethodIds` was emitted once, into the namespace of whichever service the pipeline collected first, while every per-service emitter references its own interface's namespace — they agree only at one namespace. The table is now emitted into every namespace that declares a service, from the same canonical sort.
- **The server dispatcher did not know `ValueTask`.** It classified return types by string and matched only `Task` / `Task<`, so a `ValueTask` method took the synchronous branch: never awaited, and the struct itself handed to the serializer. 0.40.0 taught every other emitter about `ValueTask` and missed this one; no test declared such a method.
- **`MetaClient.RestartSessionAsync` could not succeed.** It passed a fresh `Guid` with no mode, so the dispatcher defaulted to `Resume` and the server answered `SessionUnknown` for an id it never issued. It now starts new explicitly, and ignores the supersede notification its own restart triggers — that notification comes back to the same still-connected client and used to kill the session just created.
- **A published config never reached an already-active entity.** The provider dropped its own cached instance, but the grain's per-client materialized-config cache was cleared only at deactivation, so `GetConfig` was never reached. Affects `EntityScope.Global`; `Private` / `Shared` stay frozen behind their config pin by design.

## [0.40.0] - 2026-09-17

### Breaking

- Calling an API client whose entity was disconnected now throws `ObjectDisposedException` instead of silently sending into the void. Covers every mutating path, `Optimistic` and `Signal` included; the check runs before the method body, so an optimistic call refuses rather than applying a mutation it could never send. `LocalQuery` reads and properties stay available for teardown and recovery code.
- A `ValueTask`-returning service method now generates `Task FooAsync()`. It used to generate `Task<ValueTask> FooAsync()` — see Fixed.

### Added

- `MetaRef<T>` — a handle to a service on an entity, safe to hold for the process lifetime. Stores the lookup key, not the client, and re-resolves per access. `Current` / `TryGet` are the allocation-free path; `GetAsync()` completes synchronously once subscribed.
- `MetaClient.PlayerRef<T>()` (follows `PlayerId` across a relogin) and `MetaClient.Ref<T>(entityId)`.
- `MetaRefFactory<T>` for services whose entity id is only known at runtime.
- Generated per-assembly `MetaRefs` container — one property per service: `MetaRef<T>` for `UserOwned`, `MetaRefFactory<T>` for the rest.
- `MetaRefs.Accept(IMetaRefVisitor)` — DI registration with the API client type as a real generic argument. No `Type`, no `object`, no service named in the composition root.
- `MetaRefs.TryGet(Type, out object)` / `.All` for containers that can only resolve lazily by type. Handles are pre-built and type-indexed, so no `MakeGenericType` (AOT-safe).
- `MetaRefs(Func<MetaClient?>)` and `MetaRef` / `MetaRefFactory` constructors taking `Func<IMetaServiceResolver?>` — for hosts that build the client inside an async connect or replace it on re-bootstrap.
- `MetaServiceResolver.TryGetState<TState>` / `MetaClient.TryGetState<TState>` — non-throwing `GetState`, for state polled on a loop. An empty entity id reads as a miss.
- `MetaClient.ConnectionInvalidated` / `MetaServiceResolver.ConnectionInvalidated` — raised after a connection is dropped and its clients disposed. Nothing re-subscribes automatically; this is the signal to do it. Not raised on `Dispose()`.

### Changed

- Inbound broadcasts route through a flat array indexed by `MethodId` instead of a dictionary.
- The three registries keyed by state-type name (config, state-container factory, patch applier) collapsed into one entry per state type — they were filled independently, so one key had three places to drift.

### Fixed

- **`ValueTask` service methods were mishandled by the client generator.** Only `Task` counted as awaitable, so the awaitable was taken for the *result* (`Task<ValueTask>`) and every replay path invoked the method without awaiting it, with no `EnsureSyncCompletion` on the broadcast path. `Task` and `ValueTask` are now treated alike, matching the server API, contract API and desync formatting. `BroadcastValidator.EnsureSyncCompletion` gained a `ValueTask` overload.
- `DispatcherNetworkAdapter` never implemented `IDisposable` while the teardown gates on `Network is IDisposable`, so its cleanup had never run — every disconnected entity leaked a dispatcher broadcast subscription and an `OnDisconnected` handler onto the long-lived connection.
- `ServerDispatcherGenerator` dereferenced its optional `interfaceSymbol` / `compilation` arguments without the guard its neighbour uses — the generator, and so the consumer's build, crashed on any path that had neither.
- Generated cross-optimistic entity callers returned `Task.FromResult(default(T)!)`, whose inference picks the non-nullable `T` — a method declared `Task<string?>` handed back `Task<string>` and put a CS8619 in every consumer's build.
- A failed fire-and-forget send from `Optimistic` / `CrossOptimistic` is now logged with its service and method. The continuation only handled the success case, so *any* failed optimistic send was dropped and its exception surfaced later, if ever, as an unattributed `UnobservedTaskException`.
- `MetaServiceConfig.StateContainerFactory` docs claimed a reflection fallback. There is none: the resolver borrows another service's factory for the same state type, or subscribe fails.

## [0.39.0] - 2026-09-16

### Changed

- **Breaking:** `EntityGrainOptions.DeepDesyncEnabled` (`bool?`) → `DeepDesyncMode { Off, PerPlayer, Forced }`. Migration: `null` → `PerPlayer`, `true` → `Forced`, `false` → `Off`.
- `Off` now outranks a client request. It used to be OR-ed with the per-session toggle, so a client could switch CRC computation back on against the documented kill switch.
- Under `PerPlayer` the flag lives on `DesyncReportGrain` — set by `SetDeepDesyncAsync` or admin tooling, applied to the running session immediately, and kept across reconnects.
- The client builds a patch tree only while the analysis is on. A build carrying `[MetaServiceImpl(DeepDesync = true)]` used to allocate and hash one on every call whether or not anyone was looking.
- `RpcCall.DeepDesyncRequested` → `DeepDesyncActive`. Wire ids unchanged.

### Added

- Broadcasts carry a patch CRC whenever the server already built a patch tree, and an analysed client verifies its replay against it — a divergence caused by another player's call is now visible. `ServerPatch` / `ServerReplace` broadcasts stay unchecked: the client computes nothing there.
- `SessionConnectResponse.DeepDesyncActive` / `INetwork.DeepDesyncActive` — the client is told the verdict at connect.
- Startup logging: the silo lists the services able to report, the client logs the session verdict plus which of its own services are covered.
- `SetDeepDesyncAsync` returns false when the silo cannot honour the request (`Off`, or `Forced` asked to switch off) instead of accepting and ignoring it.

### Fixed

- `[MetaServiceImpl(DeepDesync = true)]` on a service declaring `[ServiceConfig]` failed to compile — the `_PatchTracked` copy emitted only the legacy `Config` accessor. Affected any force-patch-able service on the 0.33.0 config API, not just deep desync.
- `DeepDesyncEnabled`'s docs claimed `null` fell back to the per-service attribute and `false` was a kill switch. Neither held: `null` meant off, and `false` was overridable by the client.

## [0.38.0] - 2026-08-30

### Changed

- **Breaking:** the auth provider is per-client, not per-process. Removed: `MetaAuth` (static class), `MetaAuth.Provider`, the six legacy `Func` hooks, `UnityMetaAuth.Register()`. Replacement: `MetaAuthClient` — one auth URL + one `IMetaAuthProvider`, both fixed at construction.
- **Breaking:** `MetaTokenManager` takes a `MetaAuthClient` instead of an auth-URL string; its custom-login delegate receives that client.
- **Breaking:** `UnityMetaAuth` → `UnityMetaAuthProvider`, constructed explicitly. On non-Unity .NET the provider argument stays optional (`HttpMetaAuthProvider`).

```csharp
// before
UnityMetaAuth.Register();
var tokens = new MetaTokenManager(authUrl, deviceId, storage);

// after — one client and one storage scope per backend
var auth   = new MetaAuthClient(authUrl, new UnityMetaAuthProvider());
var tokens = new MetaTokenManager(auth, deviceId, storage);
```

### Fixed

- Re-authentication no longer loops when the token source returns the rejected token. `Invalidate()` now remembers it: a refresh repeating it escalates to a full login, and a dead end is reported via `MetaLog.Error`.
- `BestHttpTokenAuthProvider` raises `OnAuthenticationFailed` when the token provider throws and nothing was resolved, instead of reporting success and connecting with no `Authorization` header.

### Added

- `MetaTokenManager` warns once per credential when the access token is not JWS-compact — usually another backend's placeholder in a shared `ITokenStorage` scope. Warning only; the token value is never logged.
- `MetaAuthClient`'s login/refresh debug logs name the provider that served the call.

## [0.37.4] - 2026-08-18

### Fixed

- A `List<T>` parameter on a meta method broke the build. `{Service}ServiceExtensions.g.cs` writes parameter types exactly as the interface spelled them, but emitted only `using System;` — so an unqualified collection failed to resolve, while the ApiClient and server dispatcher rendering the same signature compiled fine. The file now carries `System.Collections.Generic` and `System.Threading.Tasks` like its two siblings.

## [0.37.3] - 2026-08-02

### Fixed

- HTTP polling clients now read the structured auth rejection instead of discarding it. All three (`HttpPollingConnection`, `BestHttpPollingConnection`, `UnityHttpConnection`) threw on any non-2xx before touching the response body, so the `SessionConnectResponse` that 0.37.2 attached to the 401 never reached the dispatcher — reconnect recovery still worked, but only through the message-text fallback. A 401 on `/session-connect` is now parsed as an answer; every other status keeps throwing as before.
- A 401 from ASP.NET authorization middleware (`.RequireAuthorization()` on the endpoint) carries no body at all. Clients synthesize the same `AuthenticationRequired` answer for it, so a rejection at the middleware layer and one from the endpoint reach the dispatcher identically.

### Added

- `SessionConnectResponse.AuthenticationRequired(error)` — one canonical construction of the rejection, now shared by both server transports and the three HTTP clients.

## [0.37.2] - 2026-08-02

### Fixed

- A background reconnect rejected for authentication now recovers instead of dead-ending. The 0.30.1 auto-reauth was wired only to `MetaClient.ConnectAsync`; the reconnect path lives in `ClientDispatcher` and is driven by a transport event that bypasses it, so an access token that expired while the app was suspended left the client permanently at `ConnectionStatus.Failed`. `ClientDispatcher` now re-acquires the token and retries the handshake once — including re-dialling the transport, since SignalR reads its token during the connection handshake, not per invocation.

### Changed

- **Breaking, minor:** auth rejection at `SessionConnect` is answered, not thrown. The SignalR hub returned `HubException("Authentication is required")`; it now returns `SessionConnectResponse { Success = false, FailureReason = AuthenticationRequired }`. The HTTP polling endpoint keeps its 401 status and adds the same structured body (clients start reading it in 0.37.3). Code catching the exception by message must read `FailureReason` instead.
- `IdentityUnknown` (0.37.1) is explicitly not retried on reconnect — re-acquiring would yield a different PlayerId, which a live session cannot adopt. Reported as `Failed` so the game restarts its login flow.

### Added

- `SessionConnectFailureReason.AuthenticationRequired` — recoverable credential failure, distinct from `IdentityUnknown` (account gone; re-login required).
- `ClientDispatcher.AuthRecoveryHandler` — populated by `MetaClient` from `MetaClientOptions.AccessTokenSource` / `OnConnectAuthFailedAsync`, so one policy covers both cold connect and reconnect.
- `AuthFailureHeuristic.LooksLikeAuthFailure` (`SharedMeta.Core.Auth`) — message-based fallback for pre-0.37.2 servers that throw, and transports that raise a 401 before any response exists.

## [0.37.1] - 2026-08-01

### Fixed

- `SessionConnect` no longer accepts a token whose player no longer exists. A JWT is stateless, so wiping the auth store left valid tokens in client hands: the transport trusted the `sub` claim and entity grains lazily created empty state under a PlayerId nobody could log in as again — an orphan profile with no auth record, until the access token expired.

### Added

- `IPlayerIdentityValidator` (`SharedMeta.Server.Core.Transport`) — asked at `SessionConnect` whether the token's PlayerId is a known account. `AddMetaAuth` registers an auth-index-backed implementation (`TryAdd`, so a host's own registration wins); with nothing registered the check is skipped.
- `SessionConnectFailureReason.IdentityUnknown` — rejection carries it, and the error message says "Authentication rejected", so existing client-side auth-failure handling (`MetaClientOptions.OnConnectAuthFailedAsync`) drops the cached token and re-logins instead of retrying the same dead credential.
- `MetaTransportOptions.ValidatePlayerIdentity` (default `true`) — opt-out for hosts whose authenticated connections may legitimately carry identities the auth store doesn't hold (service accounts, externally minted tokens). The gate also requires `RequireAuthentication`: without it the PlayerId is client-supplied, not claim-derived.
- `IAuthIndexGrain.HasKeysAsync()` — existence probe without allocating and serializing the key list.

## [0.37.0] - 2026-08-01

### Fixed

- Argument transformers (`[Transformer]` / `[Transform]` / `[SkipTransform]`) work. They were non-functional in every mode: the client never boxed (the only boxing implementation sat in a generator unregistered from the pipeline), `MetaContext.TransformerRegistry` was never assigned by anything, so auto-discovered transformers silently never ran, and any parameter attribute whose name contained "Transform" — `[SkipTransform]` included — flipped the MemoryPack dispatcher to a reader the client did not write for, failing the RPC outright.
- Query methods with arguments were misframed under MemoryPack: the query client wrote a length-prefixed envelope while the dispatcher deserialized positionally. Pre-existing and unrelated to transformers; no Query method in the repo took arguments, which is why it never fired.

### Changed

- **Breaking, behaviour:** the client substitutes `Unbox(Box(arg))` before running a method locally, so both sides execute against the same value. A method body now sees the unboxed object, not the instance the caller passed.
- **Breaking, wire:** a transformed argument travels as its boxed type in exactly one wire member instead of a length-prefixed `byte[]`. Framing is now identical to any other argument, so transformers stay on the MemoryPack fast path. Nothing working can regress — no configuration of this feature transmitted correctly before.
- Which parameter is transformed is settled at compile time from the compilation — client, server dispatcher, broadcast replay, query proxies, `{Service}ServerApi` and cross-entity hops all derive the same answer, so the two ends of a wire cannot disagree. `TransformerRegistrations.RegisterAll` is no longer needed and does nothing; remove the call.
- `[Transformer(UseResolver = true)]` is excluded from discovery — it could never work on the client, where `ClientMetaContext.ResolveService` throws by design.

### Added

- `MetaTransformer<T>.Instance` — per-type singleton the generated box/unbox call sites bind to. No reflection, no registry lookup on the RPC path.
- End-to-end coverage for the generic codegen branch (`[assembly: MetaSerializer(SerializerType.Generic)]`): `SharedMeta.Test.Meta2.Generic` plus `SharedMeta.GenericSerializerTests`, on its own cluster since method ids are per-assembly and a session carries one server signature. Only the MemoryPack branch was exercised before, and every wire bug in this release was serializer-specific.
- Desync messages print result values instead of type names — `DesyncException.Message` and the `[Desync]` log line used to show the same type name for both sides, because `object.ToString()` is all a plain DTO has. The generator emits a `MetaDescribe` formatter per result type (`DesyncFormatters.g.cs`); resolved at compile time, so IL2CPP stripping cannot break it. Types overriding `ToString()` (records included) keep their own rendering.
- `[assembly: SharedMetaDiagnosticsOptions(DesyncValues = DesyncValueDetail.Short)]` — trims the dump project-wide: nested types render as `<TypeName>`, collections as `[N items]`. Default `Full` recurses 3 levels and lists 8 elements.

## [0.36.0] - 2026-07-29

### Changed

- **Breaking:** framework subscriber interfaces are gone as a mechanism. `ILobbyListener` is now an ordinary contract carrying `[MetaServiceContract]`: inherit it on the `[MetaService]` interface and mark each implementing method `[MetaMethod(Mode = ExecutionMode.Server, GenerateClientApi = false)]` on the impl class. Its methods get a real game method id, a dispatcher case and client-side replay like any other meta method. Migration: rename `ILobbySubscriber` to `ILobbyListener` (nothing is subscribed to — the lobby sends a message and awaits the answer), drop `SubscriberInterfaces = new[] { typeof(ILobbySubscriber) }` from `[MetaService]`, add `, ILobbyListener` to the interface's base list, add `[MetaMethod]` to the three impl methods.
- `[MetaServiceContract]` — marks an interface a meta service can inherit so server code can address that service by contract. The generator emits an awaitable mirror `I{Contract}ServerApi` **into the contract's own assembly**, which is what lets code that cannot reference the game make a typed call:
  ```csharp
  public LobbyGrain(ILogger<LobbyGrain> logger, ILobbyListenerServerApi? players = null) { ... }
  await _players.OnMatchFoundAsync(entityId, evt);
  ```
  Every `void OnX(TEvent)` becomes `Task OnXAsync(string entityId, TEvent)` — the entity id is an argument, not a binding, so one injected instance serves every target. The implementation is generated into the assembly of whichever service inherits the contract and registered in DI; declare the dependency nullable, since a game need not inherit the contract.
- **Breaking, wire:** subscriber events no longer carry a hand-assigned id from the `0xF000` framework range — they use the per-game id space. Requires a lockstep client/server redeploy for a game that uses the lobby.
- **Breaking:** removed `MetaService.SubscriberInterfaces`, `IFrameworkServiceSubscriber`, `[ServiceTrigger]`, `FrameworkMethodIds`, `IEntityGrain.HandleExternalEventAsync`, `IMetaProvider.HandleExternalEventAsync`, `HandleEventResult`, and the generated `{Impl}SubscriberDispatcher` / `SubscriberLocalInvoker` / `SubscriberEvents`. `[ServiceTrigger]` never reached the client: the subscriber dispatcher's trigger list was discarded, so its method ran server-side only and the state diverged. Use a direct call from the method body, or the ordinary `[Trigger]`, which does replay.
- `LobbyGrain` delivers through the contract API instead of reaching into the entity grain, and **awaits** each delivery — a target-side failure now surfaces to the caller instead of being swallowed. It routes through `{Service}ServerApi`, so a match outcome is a normal dispatch (state, broadcast, persistence, replay) and works on a cold entity. A host with no service inheriting the contract logs and drops instead of failing activation.
- Client-side subscriber events (`api.OnMatchFound_Replayed`) are replaced by the ones the general path already generates for every method, plus `resolver.OnMethodReplayed<MatchFoundEvent>(entityId, GameMethodIds.IProfileService_OnMatchFound_v0, ...)`.
- Removed the unused `ServiceRegistration.AdditionalInvokerFactories` and two generators that were never wired into the pipeline (`MetaProviderBaseGenerator`, subscriber dispatcher emission).

### Fixed

- A `[MetaMethod]` on an implementation was missing from the generated provider's dispatch switch, so calling it failed with "Unknown method id" even though every other generator emitted it. Affected any service inheriting its contract from another assembly — the 0.35.0 feature had no user until now.
- `{Service}ServerApi` escapes parameter identifiers, so a method whose parameter is named after a C# keyword (`@event` is the common one) no longer emits uncompilable code.
- The generated dispatcher and API client emit usings for the namespaces an impl-declared method's signature references. Previously an inherited contract whose argument types live in the declaring assembly produced CS0246 in generated code.
- `MemoryPackPayloadWriter.Write` reserved the 4-byte length prefix by advancing the write index before growing the buffer, so a prefix landing in its last 3 bytes pushed the index past the end and the next growth threw `ArgumentOutOfRangeException` copying out of range. Hit any payload long enough to cross a growth boundary — a `[ServerMetaService]` recorder with a few dozen entries (e.g. a deck shuffle) reproduced it reliably, short payloads never did.

## [0.35.0] - 2026-07-28

### Added

- `{Service}ServerApi` — generated typed API for invoking a service's meta methods from server code that isn't itself inside a meta call (admin tooling, framework grains, background jobs): `grainFactory.GetServerApi<IProfileService>(entityId).AddResourcesAsync(...)`. Routes through the server-internal cross-entity entry, so replay recording, broadcast to subscribers, persistence and sequence advance all happen; works on a cold entity with no subscriber. Emitted into shared projects behind `SHAREDMETA_SERVER` and into server projects from referenced assemblies.
- `IMetaServerApiFactory` — DI handle for the server API, registered automatically. Inject it into an admin grain or endpoint and call `factory.GetServerApi<IMyService>(entityId)`: the call shape is identical whichever serializer the service's assembly declared, instead of demanding an `IMetaSerializer` argument under `[assembly: MetaSerializer(SerializerType.Generic)]`. The `IGrainFactory` extensions remain for callers holding no service provider.
- `grainFactory.GetServerApi<IService>(entityId, callerClientVersion)` — optional app version to run the call under, deciding the config branch the body executes against and how far state migration may advance. Omit it to let the entity resolve its own; pass one to deliberately act as a specific client build (e.g. driving a staged migration ahead of the owning player's version).
- `[MetaMethod]` on a `[MetaServiceImpl]` method now adds it to the service's method surface, so a service can inherit its contract from a base interface it doesn't own (id assignment, dispatcher, client broadcast replay all follow). Signature drift stays a compile error because the class must implement the inherited member.

### Fixed

- **Security:** methods with `Mode = ExecutionMode.Notification` were not gated server-side. The implicit "clients never originate notifications" rule lived only in the client API generator, so no client method was generated but the dispatcher emitted no `IsClientCall` guard and the server signature advertised the method as client-callable — a forged packet carrying its id was dispatched. The rule now has one implementation (`MetaMethodFacts`) shared by the dispatcher, the client generator and discovery.
- Server-originated calls (cross-entity, `{Service}ServerApi`, lobby notifications) now honour force-patch fan-out. Previously only client RPCs computed `requirePatchForFanOut`, so a subscriber needing the ServerPatch fallback received a replay-only broadcast and replayed a method body it was known to disagree with.
- `{Service}ServerApi` picks its serializer from the assembly that **declares** the service, not from the project being compiled. A server project referencing MemoryPack while its shared assembly does not produced raw MemoryPack argument bytes against a dispatcher reading the length-prefixed `IPayloadWriter` format — the reader consumed a length prefix out of member data and handed the method a plausible-looking object with empty collections. Silent, and invisible to client calls, since these are exactly the methods clients cannot reach.
- `[ServiceConfig]` accessors resolve their config by type instead of by a service-local index. `Context.Configs` holds the union of every service sharing a state, so on a multi-service state the index addressed a sibling's config — an `InvalidCastException`, or silently the wrong config where the types matched. Applies to both the server-side accessor and the client `ApiClient` one.
- Config version resolution substitutes `IConfigVersionResolver.CurrentClientVersion` on every path when the caller has no client version, not just in the cached-config getters. `ResolveClientConfigVersion`, `EstablishConfigPinsFromClientVersion` and the per-`[ServiceConfig]` version resolver each threw "clientAppVersion is required" for server-originated calls into a config-bound service.
- A server-originated call now runs under **the entity owner's app version** — taken from the persisted subscribers, so it still answers for an offline player — instead of the server's current client version. Acting on a player's entity under the server's latest branch would execute logic that player's build may not have, and could drive a state migration their client cannot read. Every config the call resolves comes from that one version, which is what keeps a multi-config entity internally consistent. Several subscribers on a shared entity resolve to the lowest version; entities that never had one fall back to the server default.
- Configs no longer have to be pre-cached to be usable: a server-originated call materializes the config for its effective version (`InitializeConfigAsync` / `InitializeConfigsAsync`) before the synchronous getters run. Async-backed providers previously threw "no cached config for X" for any version nobody had subscribed under.
- A direct RPC to an entity that a `CrossOptimistic` call had targeted no longer hangs. The session's sequence bookkeeping for a cross-call target was keyed under an empty state type since 0.33.0, so the target's grain sequence ran away from the tracked value one step per cross-call; the next direct call to it read as a sequence gap, deferred its response forever, and the client's request never resolved (then re-sent on timeout and came back as "processed by a previous server instance"). `ServerMethodEntry.StateTypeName` gives the server the methodId→state-type mapping the fix needs.
- A host that registers no `IConfigVersionResolver` no longer logs an error per entity activation — its absence is a normal configuration, now logged at Debug.

## [0.34.0] - 2026-07-18

### Fixed

- Cross-entity broadcasts preserve the real originator `CallerId`, so a Server-mode cross-entity call replays under the correct `Context.CallerId` on every subscriber — including a subscriber that is itself the caller (host-mode: server + client on one `MetaClient`). Previously the replayed method saw `Context.CallerId == null`.

### Changed

- Own-RPC echo suppression is now server-side only (fan-out excludes the originator when it already applied the effect locally); the client-side `CallerId == PlayerId` broadcast filters are removed. Lockstep client/server upgrade required — a 0.34.0 server paired with a 0.33.x client would drop self-addressed Server-mode cross-entity broadcasts.

## [0.33.0] - 2026-07-06

### Added

- `[ServiceConfig(typeof(TConfig), "Name")]` — repeatable, symmetric config declaration per service (0, 1, or many configs, no privileged "primary"), replacing `[MetaService(ConfigType=...)]`/`DefaultConfig` as the recommended way to declare service configs. Full parity with the legacy mechanism: pin support (`Private`/`Shared` scope), `[EntityScope(Global)]` substitution, `[MetaStateVersion]` schema-floor migration (including `[NoMigrate]` and the Breaking-schema compat gate), cross-entity/`CrossOptimistic` propagation, and multi-config sibling resolution (`Get{Iface}SiblingAsync()`).
- `ICrossEntityResolver.GetEntityConfigs(entityId)` — the list counterpart to `GetEntityConfig`, propagating `[ServiceConfig]` entries into cross-entity/`CrossOptimistic` call contexts.
- `[StatelessMetaService(typeof(TConfig))]` / `[StatelessMetaServiceImpl]` — no-entity, no-state services resolving only a linked `[MetaConfig]` (e.g. a pricing formula). Impl gets a typed `Config` property only, no `Context`.
- `MetaProviderBase.InitializeConfigsAsync` — async pre-warms `[ServiceConfig]` providers on subscribe, avoiding a cold-cache race on a service's first call.
- `IMetaServiceResolver.DisconnectAsync<TState>` / `GetEntityConfig<TState, TConfig>` — disambiguating overloads for entities that share an entityId across state types (e.g. Inventory/Profile/Wallet all keyed by playerId).

### Changed

- **Wire-breaking:** the scalar `ExecutedConfigVersion`/`ConfigVersion` fields on `MetaOperation`, `CallResponse<T>`/`VoidCallResponse`/`ByteCallResponse`, `SubscribeResponse`, and `SessionConnectResponse` are replaced by `List<MetaConfigVersion> ConfigVersions` — generalizes from exactly one config per service to any number. Old field ids are tombstoned, not reused. Requires a lockstep client/server redeploy.
- `[MetaService(ConfigType=...)]` and `DefaultConfig` are now `[Obsolete]` (compiler warning) but remain fully functional — no forced migration.
- **Wire-breaking:** subscriptions are now keyed by `(entityId, stateTypeName)`, not entityId alone — `RpcCallRequest`, `SessionConnectResponse`, `UnsubscribeRequest` gain `StateTypeName`. Requires lockstep client/server redeploy.
- **Wire-breaking:** config download URLs are now resolved by config type, not state type — `ConfigDownloadUrlRequest.StateTypeName` renamed to `ConfigTypeName`.
- `MetaClient.RegisterDownloadingConfigProvider` moved to a config-type-keyed URL resolver (`ConfigProvider.UrlResolverDelegate`). Migration: `RegisterDownloadingConfigProvider<TConfig, TState>` → `UnityRegisterDownloadingConfigProvider<TConfig>` (Unity) or `RegisterDownloadingConfigProvider<TConfig>` (generic).

### Fixed

- `MetaServiceResolver.GetEntityConfig<TConfig>` / `GetSubscribedEntities` now fall back to `[ServiceConfig]` entries when a service has no legacy primary config.
- `MetaConfigVersion` deserialized as `(0,0,0)` under SignalR's default JSON protocol — properties are now settable so reflection-based JSON binding works (MemoryPack/MessagePack were unaffected).

## [0.32.1] - 2026-07-03

### Added

- Config branch **hold** — `IConfigAdminGrain.SetBranchHoldAsync(name, branch, held, changedBy)` pins a `Major.Minor` branch so the cold-start seed skips it. Protects a manually uploaded config version from being overwritten (`LoadAlways`) or auto-patch-bumped (`LoadIfHashDiff`) on restart. Surfaced as `ConfigBranchInfo.Held` in the admin overview.

## [0.32.0] - 2026-07-03

### Added

- `ConfigSeedStrategy.LoadIfHashDiff` — cold-start seed strategy that treats the bootstrapper's version as a stable `Major.Minor` branch and lets the framework own the patch. The loader reports `Major.Minor` (reported patch ignored; `null` → latest branch in the registry); if its bytes differ from that branch's latest patch, they publish as `Major.Minor.(latestPatch+1)`, identical content is a no-op. Lets baked/derived config content auto-produce a new patch on a content change without a manual bump.

## [0.31.2] - 2026-06-28

### Fixed

- Config catalog no longer duplicates a `[MetaConfig]` shared by multiple states. A config type used by N states emitted N identical `ConfigCatalogEntry` rows, so the admin listed N duplicate sections (and bootstrap warmed the same provider N times). The generated `GeneratedConfigCatalog` now dedups by config type.

## [0.31.1] - 2026-06-25

### Added

- `MetaClient.OnConnectionStatusChanged` — passthrough of the dispatcher's status event (Connected / Reconnecting / Reconnected / Disconnected / Failed) so callers can react to reconnects without reaching into `Dispatcher`. API clients already survive a normal reconnect (the resolver reuses them and refreshes state in place); use this to re-acquire services after a supersede/restart, or to drive UI.

## [0.31.0] - 2026-06-23

### Added — platform sign-in (Google Play / Apple / Steam) through the token lifecycle

- `MetaTokenManager` takes a custom full-login strategy: `new MetaTokenManager(authUrl, storage, login: (url, ct) => MetaAuth.LoginWithPlatformAsync(url, "google", serverAuthCode, cancellation: ct))`. A session reset / rejected-refresh now re-logs in via the right platform account instead of falling back to device login. The game obtains a fresh platform credential (e.g. a Google Play server auth code via the GPGS SDK) inside the delegate.
- Server-side validation (`IExternalAuthValidator` → `GoogleAuthValidator` exchanges the server auth code with Google OAuth2 using the client secret) and refresh-token issuance on `/login-platform` were already in place; this wires platform sign-in into `MetaTokenManager` so it survives token expiry/rotation.

## [0.30.1] - 2026-06-23

### Added — recover from a server-rejected cached token

- Set `MetaClientOptions.AccessTokenSource` (e.g. your `MetaTokenManager`) and the client auto-recovers: on an auth-type connect failure it invalidates the token and retries the connect once. Requires a provider-based connection (`tokens.GetTokenAsync`), not a fixed token string. It also seeds `MetaClient.PlayerId` from the token source when `PlayerId` isn't set — required for UserOwned entities (acquire the first token before constructing the client).
- Primitives behind it: new `IAccessTokenSource` (`PlayerId` + `Invalidate()`); `MetaTokenManager.Invalidate()` forces re-acquire even if the cached token hasn't locally expired (e.g. the JWT signing key changed); `MetaClientOptions.OnConnectAuthFailedAsync` overrides the default retry policy.

### Fixed

- Unity auth now works when the access-token provider is invoked off the main thread (e.g. SignalR resolving it during its connect handshake): `UnityMetaAuth` marshals its `UnityWebRequest` login/refresh and `PlayerPrefsTokenStorage` marshals its `PlayerPrefs` read/write/clear onto Unity's main thread. Without this, off-thread acquisition threw "can only be called from the main thread" and fell back to the stale token. `MetaTokenManager` also adopts a freshly acquired token before persisting it, so a storage failure never discards it.

## [0.30.0] - 2026-06-23

### Added — JWT refresh tokens (rotation + reuse detection)

- Server: per-player `IRefreshTokenGrain` (SHA-256-hashed, rotating; replay of a used token revokes the family); `POST /refresh` + `/logout`; login returns a refresh token; reset-device/unlink revoke sessions. `MetaAuthOptions` gains `AccessTokenLifetime` (30 min) + `RefreshTokenLifetime` (30 days).
- Client: `MetaAuth.RefreshAsync` + `EnsureAuthenticatedAsync` auto-refresh; new `MetaTokenManager` (single-flight on-demand + proactive). All transports accept an access-token provider so reconnect picks up a fresh token.
- Breaking: `MetaAuthOptions.TokenLifetime` `[Obsolete]`, default now 30 min; `IMetaAuthProvider.RefreshAsync` added; `CachedToken`/`MetaLoginResult` gained refresh fields.

### Fixed

- A host-registered `IMetaConfigProvider<T>` was shadowed by the auto-registered `BroadcastingConfigProvider` (regression since 0.27.0) — `AddSharedMetaConfigProvider<T>` now `TryAdd`s the interface, so an explicit provider wins.

## [0.29.3] - 2026-06-18

### Added — synchronous `TryGetService` accessor (zero-alloc hot path)

- `bool TryGetService<TApiClient>(string entityId, [NotNullWhen(true)] out TApiClient? api)` on `IMetaServiceResolver` / `MetaServiceResolver` / `MetaClient` — returns the already-resolved client when the entity is subscribed and the client was created by a prior `GetServiceAsync`, otherwise false. Never subscribes, never allocates a `Task` (hot path = lock + two dictionary lookups). Pairs well with synchronous `LocalQuery` reads for an allocation-free per-frame access path.
- Generated typed convenience: `TryGet{Service}(out api)` for UserOwned services (auto `client.PlayerId`) and `TryGet{Service}(entityId, out api)` for Open/Authorized/OwnerOnly — mirrors the existing `Get{Service}Async` helpers.
- Note: `IMetaServiceResolver` gained a method — a source/binary break only for custom implementations of that interface (the built-in `MetaServiceResolver` implements it).

## [0.29.2] - 2026-06-18

### Changed — `LocalQuery` generates a synchronous client API by default

- `[MetaMethod(Mode = ExecutionMode.LocalQuery)]` now defaults to `Sync = SyncApi.OnlySync`: the generator emits only a synchronous `{Method}Sync(...)` on `{Service}ApiClient` that runs the impl over local `State` in the calling frame — no RPC, no async overload.
- An explicit `Sync` is honoured: `None` → only `{Method}Async`, `Generate` → both. The LocalQuery async wrapper completes synchronously (`Task.FromResult`, no RPC); it exists for forward-compat so callers that `await {Method}Async` keep compiling if the method later moves to a server-backed mode.
- LocalQuery must return a non-`Task` value (it executes synchronously); `void` / `Task` / `Task<T>` are rejected.
- LocalQuery is now excluded from server-side dispatch — no case in `DispatchCall` / the service dispatcher and not in the broadcast-filter id set. Its `GameMethodIds` constant is still emitted (id-space unchanged) but unused server-side.
- Fixed: the sync-API generation guards still tested the pre-0.29.0 `Local` mode name, so an explicit `Sync` on a LocalQuery method previously emitted nothing.

## [0.29.1] - 2026-06-18

### Added — Roslyn body validation for `LocalQuery` / `Query`

Generator walks every `[MetaServiceImpl]` body bound to a `LocalQuery` or `Query` interface declaration and emits `#error` diagnostics for read-only contract violations: State mutations (incl. aliases / locals / out-vars), collection mutators, random consumption, cross-entity calls. Recurses into same-class helpers. Full coverage matrix in [User Guide → Section 13 "Read-only validator"](SharedMeta-UserGuide.md).

**Opt-out:** `<SharedMetaDisableReadOnlyValidator>true</SharedMetaDisableReadOnlyValidator>` in the host project's `<PropertyGroup>`. Default: enabled.

## [0.29.0] - 2026-06-17

### Changed — `ExecutionMode.Local` → `LocalQuery` (breaking)

- `ExecutionMode.Local` removed. Replaced by `ExecutionMode.LocalQuery` — read-only client-side compute over locally replicated state, no RPC. Pre-0.29.0 `Local` permitted client-only writes which is a divergence anti-pattern (server never confirms; two clients diverge forever). UI-state mutations belong in a ViewModel / POCO outside SharedMeta.
- `LocalQuery` contract (enforced where possible by the generator): must return a value (no `void` / bare `Task`); must not mutate State, call cross-entity services, or consume `Context.Random`; requires the entity to be subscribed at call time.
- Pair with `Query` (server-roundtrip read for entities NOT subscribed). Use `LocalQuery` for cheap per-method reads over your own / any subscribed entity's state; use `Query` when authoritative source is on the server.

## [0.28.0] - 2026-06-16

### Changed — typed config bootstrap end-to-end (breaking)

- `IConfigBootstrapper` methods are now **generic**: `GetVersionAsync<TConfig>(ct)` / `GetBytesAsync<TConfig>(version, ct)`. No more `Type` arguments — `TConfig` closes at the compile-time dispatch site emitted by the generator.
- New `IConfigCatalog` (project-emitted `GeneratedConfigCatalog`) + `IConfigCatalogHandler` visitor — bootstrap / admin grain dispatch per `[MetaConfig]` type with the concrete `TConfig` parameter, zero reflection.
- `IConfigRegistry` gained typed extensions: `GetAsync<T>`, `ListVersionsAsync<T>`, `PublishAsync<T>`, `PublishIfChangedAsync<T>`, `UnpublishAsync<T>`.
- `IConfigAdminGrain` extensions: `DownloadAsync<T>` / `UploadAsync<T>` / `UnpublishAsync<T>` / `GetConfigAsync<T>` — admin call sites stay typed (wire stays string-based).

### Removed

- `IConfigByteSource.Configs` + `ConfigTypeEntry` — replaced by `IConfigCatalog.Entries` / `ForEachAsync` / `TryDispatchAsync`.
- `DefaultInstanceConfigBootstrapper` and `o.UseDefaultInstances(...)` — wizard now emits a typed project-side `ConfigBootstrapper` stub instead.

### Wizard

- Generated server projects ship `ConfigBootstrapper.cs` — typed `IConfigBootstrapper` with one branch per template `[MetaConfig]` (default-instance pattern, easy to swap for filesystem / CDN / GDrive). `o.UseBootstrapper<ConfigBootstrapper>()` replaces `o.UseDefaultInstances(...)`.

## [0.27.1] - 2026-06-13

### Changed — config bootstrap API split, no more filesystem dance

- `IConfigBootstrapper` is now two methods: `GetVersionAsync(type)` + `GetBytesAsync(type, version)`. Strategy gate runs between them — bytes materialized only when a publish is needed.
- New `DefaultInstanceConfigBootstrapper` (`o.UseDefaultInstances("0.1.0")`) — pure in-memory: `Activator.CreateInstance` + `IMetaSerializer`. Works in read-only Docker images, no filesystem writes.
- `DirectoryConfigBootstrapper` is now read-only — never writes. Production stands bake the `.bin` files into the image.
- Removed `DefaultBinSeeder` and `ConfigsOptions.OnBeforeSeed` — projects that need pre-bootstrap work register their own `IHostedService` ahead of `ConfigureConfigs` (IHostedServices start in registration order).
- Removed `ConfigsOptions.UseLoader` — implement `IConfigBootstrapper` directly (two short methods).
- `ConfigBootstrapSeed` renamed to `ConfigBootstrapBytes` (version no longer carried; it's now an argument to `GetBytesAsync`).

### Wizard

- Server template switches to `o.UseDefaultInstances("0.1.0")` + `Strategy = LoadIfNew`. Fresh `dotnet run` publishes defaults to the registry without touching the filesystem.

## [0.27.0] - 2026-06-12

### Added

- `services.ConfigureConfigs(o => …)` — one umbrella for the whole config subsystem (discovery, seeding, audit, admin grain, broadcasting providers). Replaces `AddSharedMetaConfig*` mix.
- `DirectoryConfigBootstrapper` + `ConfigSeedStrategy` (`LoadIfEmpty` / `LoadIfNew` / `LoadAlways`) + `DefaultBinSeeder.WriteMissingDefaults` — fresh stand boots with default-instance bins, no project code.
- `ClientVersionOptions` (`appsettings "ClientVersion"`) + `DefaultClientVersionService` + `ICurrentClientVersionGrain` — runtime Current/Min/Max via `IConfigAdminGrain.Set{Current,Min,Max}ClientVersionAsync`, no silo restart.

### Wizard

- Templates ship a `GameConfig`. Generated `Program.cs` wires `ConfigureConfigs` + `DefaultBinSeeder`, fixes `AddFileGrainStorage(UseOrleansSerializer=false)`, drops the shadowing `IMetaConnectionHandlerFactory` hand-reg. Generated `MetaGameClient.cs` pins `ClientAppVersion` + `ClientSignature`.

## [0.26.7] - 2026-06-07

### Added — defaults so the Wizard doesn't need to emit them

- `MetaClient` auto-logs `OnConnectionStatusChanged` transitions to `MetaLog` (Reconnecting/Disconnected → Warning, Failed → Error). Opt out with `MetaClientOptions.LogConnectionStatusToMetaLog = false`. Game-level handlers still cleanly subscribe alongside.
- `MetaClient.RegisterDownloadingConfigProvider<TConfig, TState>(downloader?, cache?)` extension — one-liner around `DownloadingConfigProvider<TConfig>` + the connection's URL resolver. Defaults to `UnityConfigDownloader.DownloadAsync` on Unity builds.

### Fixed — clean import on a fresh Unity project

- `Shimz.cs` extended with `MemoryPackAllowSerializeAttribute`, `GenerateType` enum, and `MemoryPackable(GenerateType)` ctor so SharedMeta compiles in Unity projects without the NuGet `MemoryPack` package.
- `ClientDispatcher.cs` / `DispatcherNetworkAdapter.cs` no longer reference `System.Collections.Immutable` (not shipped in Unity by default).

## [0.26.6] - 2026-06-07

### Added — deep state check debugging

Per-method opt-in CRC comparison between client and server state, with full serialized binaries surfaced to a user callback on mismatch.

```csharp
[MetaMethod(Alias = "Move", Mode = ExecutionMode.Optimistic,
            DeepStateCheck = SnapshotTiming.After)]   // Before | After | Both
bool Move(int dx, int dy);
```

The generator emits the snapshot/CRC wrap only for annotated methods — unannotated methods compile with zero overhead.

On mismatch the framework invokes:

```csharp
void IDesyncDiagnostics.OnDeepStateDesync<TState>(
    string entityId,
    byte[] clientStateBytes,
    byte[] serverStateBytes,
    SnapshotTiming timing,
    long timestampTicks)
    where TState : class;
```

`TState` is typed at compile time so user diff code can `Unpack<TState>` both binaries directly. Default impl is empty — existing `IDesyncDiagnostics` impls compile unchanged.

See `docs/GUIDE.md` for usage.

## [0.26.5] - 2026-06-06

- **Critical bug fix**: `MetaHub`, `HttpPollingEndpoints`, and `MuxHub` `GetConfigDownloadUrl` handlers dropped `request.ConfigPatchVersion` when constructing the `MetaConfigVersion` for the `IConfigDownloadUrlResolver` — a client asking for `v0.1.870` ended up downloading `/meta/config/{state}/0.1.0` (silently stale bytes). Now passes all three components. `InProcessServer` was already correct; only the wire transports leaked the bug.

## [0.26.4] - 2026-06-06

- New `IConfigRegistry.PublishIfChangedAsync(configType, version, bytes, failOnDrift)` extension — diagnostic publish that compares against existing bytes and returns `PublishedNew` / `Unchanged` / `OverwrittenAfterDrift`. `failOnDrift: true` throws `ConfigContentDriftException` (typed) — use in CI/prod to enforce "content changes require a version bump". Raw `PublishAsync` still silently overwrites; this helper makes drift visible.
- `FileConfigCache<TConfig>` filename now includes `Patch`: `{Name}.v{Major}.{Minor}.{Patch}.bin` (was `v{Major}.{Minor}.bin`). Pre-0.26.4 cache collapsed every patch of the same Major.Minor into one file — broken for hotfix patches and for content-derived dev-version workflows. Old-format files auto-evicted by the existing `v*.bin` cleanup glob on next `Put`.

## [0.26.3] - 2026-06-01

- `ConnectionStatus.Failed` now fires when the transport gives up retrying (BestHTTP "No more reconnect attempt!"). Previously the dispatcher only emitted `Disconnected`, leaving no terminal signal for UI to gate a "Reconnect" button on.
- `BestHttpSignalRConnection` no longer hardcodes `TransportDisconnectReason.ClientRequested` on `OnClosed` — distinguishes user-initiated disconnect from transport give-up via a `_disconnectRequested` flag. Also emits `OnDisconnected(NetworkError)` from the `OnError` path when the hub state is already `Closed` — some BestHTTP versions don't fire `OnClosed` after retry-budget exhaustion, only `OnError`, leaving the UI hung in `Reconnecting`.

## [0.26.2] - 2026-06-01

Server-side config-download wiring shrinks to 2 lines, supports multi-config out of the box; generator-emitted default resolver no longer fights user registrations.

- New `IConfigByteSource` + generator-emitted `GeneratedConfigByteSource` — non-generic source that auto-routes `(stateType, version)` → bytes by picking the right `IMetaConfigProvider<TConfig>`.
- New `app.MapMetaConfigDownload()` (non-generic, recommended) — one endpoint serves every `[MetaConfig]` declared in the assembly. Generic `MapMetaConfigDownload<TConfig>(routePrefix)` overload kept for single-config dedicated-route cases.
- New `builder.Services.AddMetaConfigPublicUrl(publicBaseUrl, routePrefix)` — registers an `IConfigDownloadUrlResolver` that emits URLs matching the paired endpoint. Removes the need for custom URL-builder classes.
- Generator switched `IConfigDownloadUrlResolver` and `IConfigByteSource` registrations to `TryAddSingleton` — host-side `AddSingleton<...>(...)` wins without `RemoveAll` or ordering tricks.
- New extensions live in `SharedMeta.Server` namespace, shipped from `CoreGame.SharedMeta.Transport.SignalR`.
- Docs: `StaticConfigProvider` ignores the requested version and never consults the server — clarified in `GUIDE.md`, `SharedMeta-AI.md`, `SharedMeta-UserGuide.md` with a Static / Downloading / Composite comparison table.

## [0.26.1] - 2026-06-01

- Client telemetry (`SharedMetaClientMeters` / `SharedMetaClientActivities`) gated behind `SHAREDMETA_CLIENT_TELEMETRY`, off by default. Unity builds without `System.Diagnostics.DiagnosticSource` no longer fail to compile.

## [0.26.0] - 2026-06-01

Generator cleanup + cross-entity OneWay fix. Source-breaking for server-side cross-entity calls.

- All generated API methods always end in `Async` (client `ApiClient` + cross-entity `EntityCaller`), with dedup. Migration: rename `GetIService(id).X(...)` → `XAsync(...)` in server-side service code.
- `Mode = Notification` cross-entity caller now returns `Task` awaiting the Orleans `[OneWay]` send-flush. Migration: previously-discarded calls produce `CS4014` — add `await` or `_ =`.
- Cross-entity handlers on `ServerMetaContext` / `MetaProviderBase` switched to named delegates: `EntityCallHandler`, `EntityCallOneWayHandler`, `EntityStateHandler`.
- `EntityGrain.OnActivateAsync` cross-entity lambdas extracted to instance methods.

## [0.25.1] - 2026-05-30

- Generated typed convenience helper for **non-UserOwned** services. Was: only UserOwned services got the no-arg `client.Get{Service}Async()` shortcut; every other service forced callers into the generic `client.GetServiceAsync<{Service}ApiClient>(entityId)`. Now Open / Authorized / OwnerOnly services also get `client.Get{Service}Async(string entityId)` — same name pattern, just typed at the call site (no generic, no ApiClient class name). Emitted by `ClientServiceAggregateGenerator` next to the existing UserOwned helper.

## [0.25.0] - 2026-05-30

Removed the legacy client `SignalRConnection` from `CoreGame.SharedMeta.Transport.SignalR`. **Wire-compatible, NuGet-API-breaking** for consumers that referenced the server SignalR package for their *client* transport.

- `src/SharedMeta.Transport.SignalR/SignalRConnection.cs` and `MetaHubProxy.cs` are deleted. The server package now contains only the server-side `MetaHub` (+ `MetaMessagePackServerExtensions`). The duplicate client `SignalRConnection` had drifted behind the `.Client` variant for several releases (no `configureBuilder`, no `clientVersion`, missing the 0.24.1 phase-2 `RegisterClientSignatureAsync` override — `NotSupportedException` on connect).
- **Migration** for non-Unity .NET clients (Godot, console, load tests) that used `CoreGame.SharedMeta.Transport.SignalR` as their client transport: switch the package reference to **`CoreGame.SharedMeta.Transport.SignalR.Client`**. Same namespace (`SharedMeta.Transport.SignalR`), same class name (`SignalRConnection`), same basic constructor (`new SignalRConnection(url, accessToken)`) — typically a one-line `.csproj` change. The `.Client` constructor additionally accepts `configureBuilder` and `clientVersion` (use them for MessagePack/version-gate). Unity clients are unaffected (their `SignalRConnection` comes from the UPM package). Server hosts are unaffected (they referenced the package only for `MetaHub`).

## [0.24.2] - 2026-05-29

Version-fallback for `MinCompatibleVersion` — server-side only, no wire change.

- A client whose method `Version` isn't declared on the server now falls back to the highest arg-compatible `(Service, Alias)` body: at/above `MinCompatibleVersion` → force `ServerPatch`, below → reject. Exact-version matches still run locally (floor no longer gates them). Lets a single server declaration force old clients to patch and auto-stop once they update — no per-method override list.
- `MinCompatibleVersion` semantics redefined accordingly (was: force-patch on exact match below floor).
- `MetaClient.ClearConfigCaches()` debug command — wipes registered config providers' caches (e.g. on-disk `FileConfigCache`) so the next subscribe re-downloads. Handy after re-publishing a config under the same version in dev. New opt-in markers `IClearableConfigProvider` / `IClearableConfigCache`.
- Fix (regression since 0.24.0): `[MetaMethod(Version = N)]` with `N != 0` broke the server build — generated `ServerMetaConfiguration.g.cs` referenced a non-existent `GameMethodIds.I..._v0` constant (`CS0117`). `ServerMetaConfigurationGenerator` now reads `Version` for the dispatch/signal/migration switches, matching the emitted `GameMethodIds`.
- Patch-tracking copy auto-generation decoupled from `DeepDesync`. The `{Impl}_PatchTracked` copy (where `State` writes route through the patch wrapper) is now emitted for any force-patch-able service — a client-callable `Optimistic`/`Server`/`CrossOptimistic` method with `Version > MinCompatibleVersion` or a `[MetaConfigStructureBoundary]` config, or any `ServerPatch` method. (All three of those modes run the body on the client — `Server` replays it from the recorded buffer — so all diverge from a changed server body.) Previously only `DeepDesync` services got the copy, so force-patched clients silently received empty patches. Service bodies must be copy-compatible (wrapper-typed helpers, no `wrapper → raw` collection leaks — see `PartyService`); incompatible bodies opt out via `[MetaService(PatchTracking = false)]`. Opt-out rejects force-patch clients instead of mis-serving them, at both force-patch entry points: method-level version-fallback (negotiation → `Rejected`) and service-level `[MetaConfigStructureBoundary]` (subscribe rejected with a `FeatureRequirement` before any state mutation). Copy generation is per-**state**: every service on a force-patch-able state gets the copy (and `ResolveSiblingByType` hands out the copy under patch tracking), so a force-patched call that fans out to a sibling service on the same state (e.g. `BuyEnergy` → `EnergyService`) tracks the sibling's mutations too instead of writing the raw state and dropping them from the diff.

## [0.24.1] - 2026-05-28

Unity BestHTTP/JSON compatibility patch for the 0.24.0 handshake. No wire change — interoperates with 0.24.0.

- Client signature auto-wired into `ClientSignatureDefault.Value` (via `RegisterAllServices()` / net5+ module initializer); `MetaClientOptions.ClientSignature` no longer required. New `DisableClientSignatureNegotiation` opt-out.
- Phase-2 `RegisterClientSignatureAsync` wired across all transports (BestHTTP SignalR + HTTP-polling clients) plus a new `/register-client-signature` polling endpoint — was unimplemented → `NotSupportedException`.
- LitJson fixes: `SessionConnectMode` enum byte→int; `ReadOnlyMemory<byte>` base64 converter; `long`→`ulong` importer for signature hashes.

## [0.24.0] - 2026-05-27

Two redesigns and a server-side allocation rework. Wire-breaking: 0.23.x ↔ 0.24.0 do not mix.

- **Signature handshake** — annotated client signature replaces `ClientCapabilities`. O(1) gate, < 100 B steady-state connect (vs ~5 KB). Client-side `IServerAnnotationCache` (in-memory + Unity PlayerPrefs); cache invalidation via `serverHash`.
- **Client-owned subscriptions** — server no longer persists subscription list; client claims its set on Resume via `SessionConnectRequest.ClaimedSubscriptions`, entity grain verdicts `Continued` / `Refreshed` / `Failed` per claim. Any `Failed` routes through `IMetaSessionRecoveryHandler`.
- **Session recovery** — explicit `SessionConnectMode.{Resume,StartNew}`; `IMetaSessionRecoveryHandler` game-level callback on `SessionUnknown`; unified `TriggerRecovery` (transport-reconnect + server-pushed). Persisted RPC-ordering baseline (`LastDispatchedRequestId` + `LastCompletedRequestId`) eliminates infinite retry loops after silo restart; stale + cache-miss returns an error op instead of silent re-execution.
- **Server-side allocation rework** — `PooledPayloadRegistry` (0.23.1 opt-in, never engaged) removed (~1500 LOC, 9 files). Replaced by cached `IPayloadWriter` per grain returning `ReadOnlyMemory<byte>` over pool-rented scratch (`IServerRecordContext.AcquireWriter()`); `Immutable<ROM>` kept only at Orleans grain boundaries; `SessionManagerGrain` hot-path wrappers flipped class → struct; `_pendingPackets` aliased to persisted state; `CleanupPendingPackets*` rewritten (prefix-scan + single `RemoveRange`).
- **Fixes** —
  - `ReclaimSubscriptionAsync` truth source is `EntitySequenceNumber` alone; missing `Subscribers` entry is repaired in place (no more state-rollback after silo restart with offline-applied RPCs).
  - Client `_lastKnownEntitySeq` advances on every `CrossEntityOperations[i]`, not just the outer entity (no more spurious Refreshed after cross-entity activity).
  - `ResendPendingRequestsAsync` now awaits `Task.WhenAll(resends)` — was fire-and-forget, racing with new user actions during recovery.
  - `CleanupPendingPacketsByCount` — leftover empty `for` loop caused N-times `RemoveRange` → broadcasts lost. Fixed.
  - Unity Expedition example — server projects switched from NuGet to `ProjectReference`.

See [docs/GUIDE.md](../docs/GUIDE.md) and [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md) for the integration details and rationale. [SharedMeta-AI.md](SharedMeta-AI.md) — AI-assistant context.

## [0.23.1] - 2026-05-22

First actual release of the 0.23 content. The earlier `v0.23.0` tag was pushed against the v0.22.0 commit by mistake (release prep ran before the wire-refactoring branch was merged) and NuGet/UPM versions are immutable once published — bumped to 0.23.1 to ship the real changes.

Allocation-pressure overhaul on the server hot path + `ushort MethodId`-only wire (service/method/version strings removed end-to-end) + refreshed compatibility negotiation. Wire-breaking on both axes: `byte[]?` → `ReadOnlyMemory<byte>` and the method-addressing string triple gone.

Highlights:
- **Pool-backed broadcast payloads** — `PooledPayload` + `PooledPayloadRegistry` (silo-scoped, ref-counted). DI-driven `PooledPayloadOptions` (default OFF). Cluster-singleton coordinator grain assigns unique `SiloId` per silo.
- **`GrainScopedSerializer`** — per-grain scratch buffer; `IMetaSerializer.Pack<T>(T)` returns `ReadOnlyMemory<byte>` over pool-rented memory. Primitive-return cache (`DispatchResult.True/False/Int/Void`) skips serialization entirely.
- **`ushort MethodId` dispatch** — flat `switch (methodId)` jump table replaces nested string/version switches. `GameMethodIds` const table per assembly. Force-patch refcounts indexed by `MethodId` (~200 B vs ~6 KB per entity at 100 methods).
- **Compatibility negotiation** — `MetaClientOptions.ClientSignature`, `MetaTransportOptions.RequireClientSignature`, two-phase handshake. `MetaConnectionHandler` rejects un-negotiated clients on RPC/Query/Signal.
- **Fixes** — cross-entity broadcast filter on outer-caller's client; CrossOptimistic broadcast race with third-party mutators; SessionManager pool-ref leak paths on transport drop; cluster-wide signature dedup under stress; Newtonsoft `RomByteJsonConverter` on Unity HTTP polling.

References:
- [docs/ARCHITECTURE.md §4.6](../docs/ARCHITECTURE.md) — hot-path allocation strategy
- [docs/ARCHITECTURE.md §4.7](../docs/ARCHITECTURE.md) — wire method addressing
- [docs/GUIDE.md](../docs/GUIDE.md) — opt-in pool config, serializer contract
- [SharedMeta-AI.md](SharedMeta-AI.md) — AI-assistant context

## [0.22.0] - 2026-05-16

Backwards-compatible multi-version operation. Old clients keep working against newer servers; new clients keep working against entities pinned at older config branches. Plus `ExecutionMode.Notification` for entity → entity fire-and-forget, and `SharedMeta.Debug.Mux` for stress tests that need many simulated players on few sockets.

### Added — Compatibility negotiation pipeline

Two-phase handshake (`ClientSignatureHash` → `RegisterClientSignature` if missing) populates a per-build `ClientCapabilities` blob; generated `*ApiClient` consults it before every call and the server-side `MetaConnectionHandler` enforces the same on receive. Covers four kinds of drift: structural state breaks, config-structure breaks, method-body version drift, method-signature drift.

- `[MetaStateVersion(Breaking = bool)]` — `Breaking = true` rejects clients below threshold with structured `IncompatibleFeatureException`.
- `[MetaMethod(Version, MinCompatibleVersion, Alias)]` — `(Alias, Version)` dispatch with `case 0` legacy fallback.
- `[MetaConfigStructureBoundary("X.Y", Reason)]` — asymmetric force-patch trigger: fires iff `clientCode < V && pinned >= V`. New client on old entity runs natively.
- `[assembly: SharedMetaCompatibilityOptions(Enabled = false)]` opt-out for projects that don't use negotiation.
- Per-subscriber broadcast tailoring: legacy subscribers get `PatchBytes`, modern subscribers get `ReplayPayload` — single execution, dual-format fan-out.
- Per-entity overlay (`EntityAugmentedCapabilities`) stacks on session-level caps; computed at subscribe time from the entity's pinned config version.

Full design in [docs/GUIDE.md § Per-Client Config Branches & State Migration](../docs/GUIDE.md#per-client-config-branches--state-migration) and [SharedMeta-AI.md](SharedMeta-AI.md). Reference example: `examples/ClanWars` (v1 + v2 clients sharing a pinned-2.0 clan).

### Added — `ExecutionMode.Notification`

Entity → entity fire-and-forget — peer of `Signal` on the cross-entity axis. Source grain dispatches via Orleans `[OneWay]` and continues; no result recorded into replay payload. Generator emits `void {Name}(args)` on the EntityCaller (any pre-0.22 `await GetIFoo(id).BarAsync(...)` site compile-errors and migrates).

```csharp
[MetaMethod(Mode = ExecutionMode.Notification)]
Task AddPower(int delta);
```

Implicit `GenerateClientApi = false`. Removes one grain-to-grain await from the latency path when caller doesn't read target state after the call. Full contract + perf in [docs/GUIDE.md § Notification Methods](../docs/GUIDE.md#notification-methods-entity--entity-fire-and-forget--0220).

### Added — `SharedMeta.Debug.Mux` transport

Debug-only transport where N logical client sessions share one physical SignalR socket. Map `app.MapMetaMuxHub("/meta-mux")` server-side; build a `MuxChannel` pool client-side and call `channel.CreateConnection(tag)` per simulator. Each `MuxConnection` implements `IConnection`, so the rest of MetaClient is unchanged. Useful for stress tests driving thousands of simulated players from one process. See [docs/GUIDE.md § Mux Transport](../docs/GUIDE.md#mux-transport--high-fanout-stress-tests-0220).

### Changed — `PlayerVersionGrain` moved into `SharedMeta.Server.Core`

The default version-gate grain (consulted by `MetaConnectionHandler` on connect when the client transmits `ClientVersion`) now ships with `SharedMeta.Server.Core` instead of `SharedMeta.Auth` — no transitive ASP.NET/JWT dependency needed for the base version-gate.

### Changed — `ValidateClientCompatibleWithPins` is now permissive

Cross-version subscribe to a shared-scoped entity is **allowed** by default. Open-Closed config evolution + `[MetaConfigStructureBoundary]`-driven force-patch handle compatibility — the pre-0.22 strict reject was redundant once boundary-driven force-patch landed.

### Fixed — Query method local sync wrapper now establishes `MetaContext`

`SimplifiedApiClientGenerator.GenerateLocalQueryMethod` now wraps the body with `SetupQueryContext()` / `RestoreQueryContext(prev)` so `Context.State` / `Context.EntityId` reads always succeed (previously worked only when AsyncLocal happened to carry a context from a prior async op).

### Fixed — Query single-primitive-arg framing

`QueryClientGenerator` now uses `_serializer.CreateWriter()` / `writer.Complete()` for all arg counts and serializers, matching the server-side dispatcher's length-prefixed framing (previously raw `MemoryPackSerializer.Serialize(int)` produced 4 raw bytes that the dispatcher's `ReadWithAutoUnbox<int>` mis-interpreted).

## [0.21.1] - 2026-05-13

### Changed — `FileGrainStorage` defaults to the Orleans serializer

`FileGrainStorageOptions.UseOrleansSerializer` (new, defaults to `true`) selects how grain state is persisted on disk. The default mode matches every real Orleans storage provider (Azure Tables, Redis, ADO.NET) and works for any grain state type with `[GenerateSerializer]` — including types like `ConfigStoreGrainState` / `ConfigDirectoryGrainState` that previously failed because they had no `[MemoryPackable]` / `[MessagePackObject]` attribute. Set `UseOrleansSerializer = false` to keep the prior behaviour (state routed through `IMetaSerializer`).

**Migration:** the two modes produce incompatible byte formats. Existing `./data` directories written by 0.21.0 (MemoryPack/MessagePack bytes) cannot be read by the new default — either delete the directory, or opt back into the old format with `UseOrleansSerializer = false`.

### Added — Orleans serialization attributes on built-in and example grain states

- `ConfigStoreGrainState` and `ConfigDirectoryGrainState` now carry `[MemoryPackable(GenerateType.VersionTolerant), MessagePackObject, GenerateSerializer]` — they work in both `FileGrainStorage` modes and through any standard Orleans storage provider.
- Example `ISharedState` types and nested DTOs (`GameState`, `ProfileState`, `Card`, `TablePair`, `Player`, `ExpeditionState`, Expedition `ProfileState`, `ResumeExpeditionResult`) now also carry `[GenerateSerializer]` + `[Id(n)]`. This is the recommended pattern for any project that uses a production Orleans storage provider.

### Docs — clarified transport vs persistence serialization

[docs/GUIDE.md](../docs/GUIDE.md), [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md), [SharedMeta-UserGuide.md](SharedMeta-UserGuide.md), and [SharedMeta-AI.md](SharedMeta-AI.md) now document the two channels: `IMetaSerializer` (MemoryPack/MessagePack) carries wire payloads and replay; Orleans storage providers persist grain state via the Orleans serializer and need `[GenerateSerializer]` + `[Id(n)]` on `ISharedState` and nested DTOs. The Unity UPM package already ships `Orleans.Stubs` (no-op attributes) for client-side compilation, so no client-side changes are needed.

## [0.21.0] - 2026-05-13

Server-side config-version handling reshaped in two coherent halves: a standardized versioned-config subsystem (registry + observer-driven hot reload) and a three-scope entity taxonomy (`Private` / `Shared` / `Global`) with runtime config-version pins driving per-scope semantics across subscribe, dispatch, and migration. Full design rationale and reference live in [docs/GUIDE.md § Entity Scope](../docs/GUIDE.md#entity-scope-entityscope) and [§ Per-Client Config Branches & State Migration](../docs/GUIDE.md#per-client-config-branches--state-migration).

### Breaking — `IMetaConfigProvider<TConfig>.CurrentVersion` removed

The pre-0.21.0 ambient "current version" property is gone — it was the framework's silent fallback for unresolved client versions, and gave migrations a way to advance state on a branch old clients couldn't handle. Per-call resolution is now always driven by the caller's client app version (real, propagated, or substituted via `IConfigVersionResolver.CurrentClientVersion` for server-internal callers). `BroadcastingConfigProvider` loses `CurrentVersion` / `SetCurrentVersion`; `ResolveLatestMatching(major, minor)` throws when no patch in the branch is published.

Generator changes: migration step conditions no longer read `_configProvider.CurrentVersion`. `CheckAndRunLazyMigrationAsync(callerClientVersion, schemaCap)` threads the caller's version into `ComputeRequiredStateSchema`, which resolves per-step via `ResolveForClient`. Redundant inner `_cv == CurrentVersion` AND-checks removed (already gated by `_migrationCap`).

### Added — `[EntityScope]` lifecycle taxonomy

`EntityScope` enum + `EntityScopeAttribute` on the state class. Default (no attribute) is `Private` — existing code unchanged. See [docs/GUIDE.md § Entity Scope](../docs/GUIDE.md#entity-scope-entityscope) for per-scope semantics (subscribe model, runtime pin, optimistic-mode applicability).

### Added — `IConfigVersionResolver.CurrentClientVersion`

```csharp
public interface IConfigVersionResolver
{
    string CurrentClientVersion { get; }                // 0.21.0+ — required when configs are used
    MetaConfigVersion ResolveVersion(string stateTypeName, string entityId, MetaConfigVersion defaultVersion);
}
```

`defaultVersion` now derives from `CurrentClientVersion` via the config class's `[MetaConfigVersion]` rules. Register a single implementation in DI; required when any `IMetaConfigProvider<>` is registered or any state declares `[EntityScope(EntityScope.Global)]`.

### Added — `MetaClientOptions.ClientAppVersion` + transport plumbing

Client-side `ClientAppVersion` is now stamped on `SessionConnectRequest.ClientVersion` at `MetaClient.ConnectAsync` and re-used on auto-reconnect. Server already extracts it into the connection-scoped `CallerClientVersion` for every RPC and subscribe. `IConnection.SessionConnectAsync(..., string? clientAppVersion = null)` and `IClientDispatcher.ConnectSessionAsync(..., string? clientAppVersion = null)` overloads add the parameter (optional — existing callers continue to work). All built-in transports updated (SignalR / HttpPolling / BestHttp variants / InProcess).

### Added — `ExecutedConfigVersion` on responses and broadcasts

`RpcResponse` (`[Id(9), Key(9)]`) and `EntityBroadcast` (`[Id(11)]`) carry the `MetaConfigVersion` the server actually executed under, populated from `MetaContext.ConfigVersion`. Propagated through `CallResponse<T>` / `VoidCallResponse` / `ByteCallResponse` / `NetworkBroadcast`. `SubscribeResponse.ConfigVersion` reflects the scope-aware effective version (pin for Private/Shared, `CurrentClientVersion`-resolved for Global) so the client materializes the same config the server will dispatch under. **Client replay path** (both `MetaServiceResolver`'s foreign-service `EntityReplayDispatcher` and generated `*ApiClient.DispatchServiceBroadcast`) now consumes `broadcast.ExecutedConfigVersion` and resolves the right `TConfig` for replay via `EntityConnection.ResolveConfigForBroadcast` — a lazy per-version cache backed by fire-and-forget `IClientMetaConfigProvider.GetConfigAsync`. The first broadcast at a drifted version replays under session config (one-time debug log), subsequent broadcasts at the same drifted version use the cached entry.

### Added — `IEntityGrain<TState>.ForceMigrateToFloorAsync(string floorClientVersion)`

Admin API for dropping support for an old config branch. Iterates entity IDs (sourced from the project's player DB / storage) and force-migrates each entity to the schema floor required by `floorClientVersion` (resolved via `[MetaConfigVersion]` rules). Returns `true` when migration ran. No subscriber required — works on cold or active entities. Existing active pins are not overwritten; only `state.Version` advances and is persisted.

### Added — server-side versioned config subsystem

Standardized server-side handling of multi-version configs with hot reload across silos. Closes the gap between `[MetaConfigVersion]` per-client branch rules (already in 0.19.0) and serving infrastructure, which until now was 100% user-side and reliably error-prone (cache staleness, missing fallback, no reload story without a silo restart).

**Shape:**

```csharp
// SharedMeta.Server.Core — Orleans-free contract, easy to mock in unit tests.
public interface IConfigRegistry
{
    Task<byte[]?> GetAsync(Type configType, MetaConfigVersion version);
    Task<IReadOnlyList<MetaConfigVersion>> ListVersionsAsync(Type configType);
    Task PublishAsync(Type configType, MetaConfigVersion version, byte[] configBytes);
    Task UnpublishAsync(Type configType, MetaConfigVersion version);
}
// + ConfigRegistryExtensions: typed GetAsync<TConfig> / PublishAsync<TConfig> via IMetaSerializer.
```

```csharp
// SharedMeta.Orleans — grain-backed impl.
//   IConfigStoreGrain     — one per (configType.FullName, MetaConfigVersion); holds the bytes
//   IConfigDirectoryGrain — one per configType.FullName; tracks the published version set + observer list
//   IConfigUpdateObserver — observer interface ([OneWay] callbacks)
//   GrainConfigRegistry   — IConfigRegistry façade that delegates to the grains
//   BroadcastingConfigProvider<TConfig> — IMetaConfigProvider<TConfig> with in-memory cache + observer-driven invalidation
```

**Wiring on the silo:**

```csharp
siloBuilder.ConfigureServices(services =>
{
    services.AddSharedMetaConfigVersioning();
    services.AddSharedMetaConfigProvider<ExpeditionConfig>();
    services.AddSharedMetaConfigProvider<ProfileConfig>();
});
// On startup: await serviceProvider.WarmUpConfigProvidersAsync(typeof(ExpeditionConfig), typeof(ProfileConfig));
```

**Multi-silo.** Each silo runs its own `BroadcastingConfigProvider<TConfig>` DI singleton and registers as a separate `IConfigUpdateObserver` with the per-type `ConfigDirectoryGrain`. On `PublishAsync` / `UnpublishAsync` the grain fans out `[OneWay]` callbacks to every subscriber. Dead observer references (from silo restarts before unsubscribe) are pruned lazily during fan-out. The cache-miss path always falls back to `IConfigRegistry.GetAsync`, so a dropped observer notification cannot cause stale serving — at worst the cache is briefly colder.

**Persistence.** `ConfigStoreGrain` and `ConfigDirectoryGrain` use `[PersistentState("ConfigStore", "Default")]` / `[PersistentState("ConfigDirectory", "Default")]`. The silo host picks which Orleans storage provider backs the `"Default"` name (in-memory for tests, Azure Tables / Redis / Postgres for production). Observer references are NOT persisted — they're cluster-runtime data, dropped on silo restart.

**Grain addressing.** Per-(type, version) keying for the store grain (`"{typeFullName}::{Major}.{Minor}.{Patch}"`) keeps writes contention-free and lets the cluster lazily activate only versions that are actually queried. Listing the version set is the directory grain's job.

Tests: `tests/SharedMeta.IntegrationTests/ConfigVersioningTests.cs` — 5 tests covering publish/get/list round-trip, cache hit/miss, observer-driven cache invalidation on publish, republish-invalidates-cache, and unpublish-drops-from-known-versions. Each test uses its own config type so the shared `TestCluster` fixture doesn't pollute per-test grain state.

### Added — strict `CallerClientVersion` contract

`IMetaConfigProvider.ResolveForClient(null, _)` now throws — every code path that resolves config for a client must supply a non-empty version. Server-internal callers (timers, triggers, server-only services, cross-entity calls from a non-client context) substitute `IConfigVersionResolver.CurrentClientVersion` automatically: `EntityGrain.EntityCallHandler` falls back when `MetaContextAccessor.Current` is null, and generator-emitted `GetCachedConfigForClient` for Private/Shared cold calls substitutes when no pin is set. Misconfigured server-internal callers (no resolver registered AND no client version passed) fail-loud with an actionable message instead of silently routing to `default(MetaConfigVersion)`.

### Added — `EntityScope` integration test coverage

`tests/SharedMeta.IntegrationTests/EntityScopeTests.cs` — 5 core scenarios:
- **Private + cross-entity call from a higher-version client**: pin locks both config dispatch and migration; target's schema doesn't advance.
- **Shared + new subscriber at a different patch** (same `Major.Minor`): joiner downgrades to the pinned patch; `RecordConfig` returns the pinned patch, not the joiner's.
- **Shared + incompatible `Major.Minor` joiner**: subscribe rejected with `EntityAccessDeniedException` ("Cannot join this shared session — your app version is on a different config branch").
- **Global + supported client**: subscribe succeeds; state migrates under `IConfigVersionResolver.CurrentClientVersion`; `[MetaInit]` records the server-side config at the migration step.
- **Global + unsupported (old) client**: compat gate rejects with "Your app version is too old / Please update your app".

`tests/SharedMeta.IntegrationTests/EntityScopeAdvancedTests.cs` — 4 edge-case scenarios:
- **Shared lifecycle on grain deactivation**: `ForceActivationCollection` drops the runtime-only pin; next first-subscriber re-establishes at their version (no stale pin from a previous activation).
- **Multi-config `[MetaStateVersion]` AND-gate**: schema 2 requires both `MultiConfigA ≥ 2.0` AND `MultiConfigB ≥ 2.0`. Client at "1.0.0" (ConfigA=2.0 ✓ via fixed mapping, ConfigB=1.0 ✗) does NOT migrate; client at "2.0.0" (both ✓) does. Surfaced a generator bug — see Fixed below.
- **`ForceMigrateToFloorAsync` over active pin**: admin force-migrate advances `state.Version` even when the entity has a live pin; pin itself is not touched.
- **Global + resolver flip mid-session**: server's `IConfigVersionResolver.CurrentClientVersion` changes between calls → next call dispatches under the new version, migration runs, `ExecutedConfigVersion` on the response reflects the new branch.

The remaining four corners of the design space — 2-hop cross-entity propagation, `BroadcastingConfigProvider` × `EntityScope`, resolver-not-registered fail-loud, server-internal nested async — are covered by inspection (1-hop already exercises the propagation contract; `BroadcastingConfigProvider` is tested in isolation by `ConfigVersioningTests`; the throw paths exist in generator-emitted code and `MetaProviderBase`). See the docstring in `EntityScopeAdvancedTests.cs` for the rationale.

### Fixed — pin survives subscriber churn (now correctly drops on count→0)

`EntityGrain.UnsubscribeAsync` now calls `ClearConfigPins` when the last subscriber leaves. The earlier behaviour kept pins alive across subscriber churn for the whole grain activation, which silently made admin-published patches invisible to reconnecting clients until the grain idle-deactivated or the silo restarted. Spec from the original design discussion: "pin lives while active subscriptions exist."

- **Private** (single owner) — disconnect + reconnect within the same grain activation now re-pins at the latest available patch. Hot-fix patches via `IConfigRegistry.PublishAsync` apply on every fresh reconnect.
- **Shared** — pin holds as long as at least one subscriber remains; all-leave + re-join is a fresh session (consistent with "Shared = natural update on the next session").
- **Global** — never pinned, unaffected.

Regression test: `EntityScopeAdvancedTests.Shared_AllSubscribersLeave_PinDropsAndRePinsOnNextSubscriber`.

### Changed — async config materialization on grain activation

Generator-emitted `InitializeConfigAsync` now uses `IMetaConfigProvider.GetConfigAsync` (replacing the sync `GetConfig` call which threw on `BroadcastingConfigProvider` cache miss because synchronous fetch from a grain-backed registry isn't possible). `EntityGrain.SubscribeAsync` awaits the async path; no sync-over-async on the grain activation thread. The sync `InitializeConfig` virtual remains for back-compat — `InitializeConfigAsync` default-forwards to it.

### Changed — `MetaConfigVersion.ToString` always 3-component

`ToString` now always returns `"Major.Minor.Patch"` (e.g. `"0.1.0"` instead of dropping the zero patch as `"0.1"`). The short-form was a footgun in logs and error messages — `"no cached config for 0.1"` was indistinguishable from a hypothetical 2-component version. `Parse` still accepts both forms for backward compatibility with user-typed strings in `[MetaConfigVersion]` attributes.

### Fixed — `[MetaStateVersion]` AND-gate bypass on multi-config migrations

The generator emitted `_migrationCap = schemaCap ?? int.MaxValue` in `CheckAndRunLazyMigrationAsync`, where `schemaCap` is the method/client cap that doesn't consider the AND-gate's secondary-config side. The inner per-step guard in `RunInitAsync` only checks `targetSchema <= _migrationCap`, so a step whose primary config crossed its threshold but whose secondary did NOT would still run — exactly the case `EntityScopeAdvancedTests.MultiConfig_AndGate_OnlyMigratesWhenAllConfigsCrossThreshold` exercises. The cap now uses `required` (the AND-gate-aware value from `ComputeRequiredStateSchema`); per-step guards naturally stop at the AND-gate boundary.

### Known limitations (deferred to follow-ups)

- **No compile-time `SHMETA_OPT_GLOBAL` diagnostic.** Optimistic / CrossOptimistic on `[EntityScope(Global)]` is unsafe and currently signaled only via runtime desync. Generator needs a `DiagnosticDescriptor` infrastructure (none today). Tracked separately.
- **Sweep helper for `ForceMigrateToFloorAsync`.** The per-entity API is in place (`IEntityGrain<TState>.ForceMigrateToFloorAsync`); iterating entity IDs is project-side (Orleans doesn't expose "all grains of type"). A reusable scanner that walks the storage layer for a given state type ships in a follow-up.

Full suite: 231 passing + 0 skipped on net8.0 and net10.0, plus 411 patch-fuzz tests.

## [0.20.3] - 2026-05-10

### Added — subscription introspection on the client

Debug helper for "which entities is this client tracking, which config branch got pinned, which services are wired locally?" — the question that comes up when a desync, NRE, or unexpected RPC failure needs context about the client's view of the world.

```csharp
IReadOnlyList<SubscribedEntityInfo> snapshot = client.GetSubscribedEntities();
foreach (var e in snapshot)
    Debug.Log($"{e.EntityId} ({e.StateType.Name}, {e.ConfigType?.Name}@{e.ConfigVersion.Major}.{e.ConfigVersion.Minor})");

// or, one-liner for logs / status panels:
Debug.Log(client.DescribeSubscriptions());
// alice (ProfileState, ExpeditionConfig@2.0, [IProfileService])
// expedition-alice-1 (ExpeditionState, ExpeditionConfig@2.0, [IExpeditionService])
```

`SubscribedEntityInfo` is a read-only record exposing `EntityId`, `StateType`, `ConfigType`, `ConfigVersion`, `ServiceNames` (locally-registered API clients), `State` (live reference), and `Config` (resolved config instance). Available on both `MetaServiceResolver` and `MetaClient` (forwards). `DescribeSubscriptions()` returns a multi-line debug summary — format is intentionally not parseable. Snapshot is taken at call time; do not branch production logic on it (use the existing `GetState<T>` / `OnMutated` for live data).

Coverage: `tests/SharedMeta.IntegrationTests/SubscriptionIntrospectionTests.cs`.

Full suite: 1252 tests pass on net8.0 and net10.0.

## [0.20.2] - 2026-05-10

### Fixed — `[MetaService(DefaultConfig = true)]` cross-assembly resolution

`[MetaService(DefaultConfig = true)]` without an explicit `ConfigType` silently failed to find the `[MetaConfig(Default = true)]` class when it lived in a referenced assembly (typical Models / Services project split). The generator's `FindDefaultConfigType` in both `ServiceRegistrationGenerator` and `PatchTrackedClassGenerator` only walked `compilation.SyntaxTrees`, so cross-assembly configs were invisible. Generated `MetaServiceConfig.ConfigType` stayed null, `MetaServiceResolver.ResolveConfigAsync` short-circuited via its `if (config.ConfigType == null) return null;` guard, `Context.Config` became null at runtime, and user code NRE'd at the first `Config.X` access — identical in shape to the pre-0.17.0 silent zeroed-config bug despite that fail-loud guard being in place.

Both generators now extend the discovery walk to `compilation.References`, mirroring the pattern already used by `ContextInjectionGenerator` and `ResultComparerScanner`. Search precedence in `ServiceRegistrationGenerator`: same-namespace-in-current → anywhere-in-current → same-namespace-in-references → anywhere-in-references. `PatchTrackedClassGenerator` returns the first match (no namespace preference). The reference walk skips BCL / serializer-runtime / Orleans assemblies; SharedMeta framework assemblies are not skipped (they don't carry `[MetaConfig]` types so the namespace scan returns empty cheaply, and the previous broad `StartsWith("SharedMeta")` skip would also exclude legitimate user projects under that namespace).

**Workaround for users on 0.20.1 and earlier:** add `ConfigType = typeof(...)` explicitly on the `[MetaService]` attribute — this bypasses the discovery walk entirely. `DefaultConfig = true` keeps controlling the auto-default `TryRegisterConfigProvider` emission independently.

Regression test: `tests/SharedMeta.IntegrationTests/CrossAssemblyDefaultConfigTests.cs` with split fixture (`SharedMeta.Test.SplitConfig.Models` / `SharedMeta.Test.SplitConfig.Services`) — config in one assembly, consumer service in another, asserts `MetaServiceConfig.ConfigType` resolves to the cross-assembly type. Verified to fail before the fix, pass after.

Full suite: 1248 tests pass on net8.0 and net10.0.

## [0.20.1] - 2026-05-09

### Security — `[MetaMethod(GenerateClientApi = false)]` is now actually enforced

In 0.20.0 the flag was advisory: the typed client API was still generated, and a modified client could forge a raw `RpcCallRequest` directly through the transport and the server would dispatch it.

0.20.1 closes both halves:

1. **Client-side:** the public callable is no longer emitted in `*ApiClient.g.cs` for methods declared `GenerateClientApi = false`. Cross-entity callers (`Get{Iface}(entityId)`) and sibling callers still see them. Replay events and broadcast handlers stay — subscribed clients keep receiving state changes when other entities invoke the method cross-entity.
2. **Server-side:** the generated dispatcher rejects the call at that method's case — `"Method '…' is not callable from clients"` — when it arrived through the client-RPC boundary. Cross-entity and sibling-bypass paths are unaffected.

Tests in `tests/SharedMeta.IntegrationTests/ClientApiSecurityTests.cs`:

- `ForgedClientRpc_GenerateClientApiFalse_IsRejected` — emulates a hacked client sending a raw `RpcCallRequest` directly to `IConnection.RpcCallAsync`; server rejects, state unchanged.
- `CrossEntityCall_GenerateClientApiFalse_StillWorks` and `SiblingBypass_GenerateClientApiFalse_StillWorks` — protected method remains reachable from server-internal paths.
- `GenerateClientApiFalse_PublicMethodAbsentFromApiClient` — reflection check that the typed `*ApiClient` no longer exposes the method.

### Breaking — `IMetaProvider` slimmed

For users with custom `IMetaProvider` implementations (rare — most consume the framework-generated provider):

- Three lookup methods removed from the interface: `IsQueryMethod`, `IsSignalMethod`, `IsOpenAccessQuery`. The framework-generated provider now embeds these decisions inside its own `HandleQueryAsync` / `HandleSignalAsync` overrides.
- `HandleCallAsync` gains a `bool isClientOriginated = true` parameter so server-internal callers can opt out of the client-callable gate.
- Public `MetaContext.IsClientCall` flag (default `true`) carries the same signal to generated dispatcher cases.

## [0.20.0] - 2026-05-09

### TL;DR

- **Fix:** `GetIInventoryService(entityId).GrantItem(...)` no longer deadlocks when `entityId` is the caller's own entity (gift-to-self / send-to-anyone-with-self-id). Sibling services on the same `TState` are now invoked through a typed in-process call path — no serialization, no grain RPC.
- **New:** explicit `Get{Iface}SiblingAsync()` accessor with async per-service typed `Config` resolution. Multi-config siblings (different `[MetaConfig]` types on the same state) each see their own typed config.
- **Fix:** `[MetaInit]` re-running on every grain reactivation (state.Version wasn't seeded into the provider). Already-initialized entities skip re-init now.
- **Architectural:** server hot path on `[MetaServiceImpl]` no longer goes through `MetaContextAccessor` (AsyncLocal) — `Context` is a typed instance property set by the provider on lazy creation. Framework-internal AsyncLocal usage is intentionally retained as the ambient-execution-context primitive.
- **Generator hygiene:** entity-caller helpers (Recorder/Replayer/LocalEntityCaller/SiblingCaller/EntityCaller) emit once per `(namespace, dep)` pair instead of per consumer — multiple `[MetaServiceImpl]` classes in the same namespace can now declare the same dep without CS0111.
- **Required:** every entity-service dep declared on `[MetaServiceImpl]` MUST carry `[MetaService(StateType = typeof(...))]`. Generator emits `#error` if missing.

### Fixed — gift-to-self grain deadlock

Calling another service on the same entity used to route through Orleans cross-entity RPC: `GetIInventoryService(entityId).GrantItem(...)` resolved a grain proxy regardless of `entityId`. When `entityId` happened to be the calling entity itself (user-to-self gift, generic "send to anyone" with caller's id, etc.), Orleans deadlocked — `EntityGrain` is non-reentrant, the outer call held the grain's task scheduler while awaiting the self-call which could never start.

0.20.0 fixes this with a generator-emitted sibling-caller path plus a runtime safety-net. User code is unchanged: `GetIInventoryService(entityId).GrantItem(...)` works whether `entityId` is self or another entity.

**Generated sibling-caller (primary path).** Each `GetI{Iface}(entityId)` accessor gains a runtime self-detect branch: when `entityId == Context.EntityId` and `Context.SiblingServiceResolver` returns an instance for the requested interface, the call is dispatched on the cached sibling impl directly — typed args, no serialization, no grain RPC. Cross-grain targets (different `TState`, same entity id) still flow through the recorder path.

Generator emissions:

- `Get{Iface}(entityId)` accessor — adds self-bypass branch (server + client).
- `{Iface}SiblingCaller` class — implements the async `{Iface}EntityCaller` shape, holds a typed `I{Iface}` impl reference, forwards each method without serialization.
- `MetaProviderBase.ResolveSiblingByType(Type)` override on each generated provider — switch over hosted services, returns the cached `Get{Name}()` instance.

Server side: `MetaProviderBase.Initialize` wires `MetaContext.SiblingServiceResolver = ResolveSiblingByType` so the accessor finds the sibling at runtime.

Client side: `MetaServiceConfig.ClientSiblingFactory` (typed lambda `(ctx) => new {Impl}() { Context = (MetaContext<TState>)ctx }`) is invoked by `ICrossEntityResolver.ResolveSibling(Type, MetaContext)`. The simplified ApiClient wires `ctx.SiblingServiceResolver = type => _crossEntityResolver?.ResolveSibling(type, ctx)` in `SetContext(...)` so client-side replay flows resolve siblings the same way as the server.

**Runtime safety-net.** For paths that bypass the typed accessor (e.g. raw `Context.CallEntityAsync(...)` with a self-id), `EntityGrain.EntityCallHandler` checks `targetEntityId == this.GetPrimaryKeyString()` and routes through a new `MetaProviderBase.HandleNestedCallAsync(...)` — runs `DispatchCall` as a sub-operation under the outer `MetaContext`. New `ServerMetaContext.PushNestedOperation`/`PopNestedOperation` helpers swap the inner replay-buffer and `CrossEntityCalls` list so the outer's recording state survives.

Patch / change-tracking compatibility: sibling-call mutations share the outer's `PatchWrapper` and `ChangeTracker`. `ServerPatch` / `ServerReplace` / `Optimistic` / `CrossOptimistic` modes still ship one patch per outer call. From the client's perspective a sibling-call is indistinguishable from a private helper-method invocation in the outer service.

### Added — explicit `Get{Iface}SiblingAsync()` accessor

For every entity-service dependency declared on a `[MetaServiceImpl]` whose `[MetaService(StateType=...)]` matches the calling impl's TState, the generator emits:

```csharp
// inside ProfileService impl — InventoryService is a sibling on ProfileState
var inv = await GetIInventoryServiceSiblingAsync();
inv.GrantItem("daily_bonus", 1);
```

Returns the **original** `IInventoryService` interface (sync/async methods exactly as declared), not the async `EntityCaller` wrapper. The `await` resolves the callee's typed `Config` through its own `IMetaConfigProvider<TConfig>.GetConfigAsync` (server) — multi-config siblings each see their own typed config branch independently of the calling service.

Use the implicit `GetIInventoryService(entityId)` accessor when the target id is dynamic (potentially self); use `GetIInventoryServiceSiblingAsync()` when the intent is "this entity's own sibling".

Generated body is wrapped in `#if SHAREDMETA_SERVER` for the config-resolution branch (uses `IMetaConfigProvider<TConfig>` from `SharedMeta.Server.Core`, not referenceable from shared client-side assemblies). On the client the getter falls back to typed sibling resolution without async config refresh — adequate for single-config sibling siblings; multi-config siblings on client require server-only outer modes (`Server` / `ServerReplace` / `ServerPatch`).

### Added — `IMetaConfigProvider<TConfig>.GetConfigAsync` default method

```csharp
public interface IMetaConfigProvider<TConfig> where TConfig : class
{
    TConfig GetConfig(MetaConfigVersion version);                          // existing, sync
    Task<TConfig> GetConfigAsync(MetaConfigVersion version)                // NEW
        => Task.FromResult(GetConfig(version));
}
```

Default impl delegates to sync. Existing providers continue to work. Override `GetConfigAsync` to fetch from DB / blob storage / remote service without blocking the entity grain. Consumed by `Get{Iface}SiblingAsync()` for typed per-service config resolution.

### Fixed — `[MetaInit]` re-running on every grain reactivation

`MetaProviderBase.CurrentStateSchemaVersion` was never seeded from the persisted `state.Version` after activation — it stayed at default `0`. The generated fresh-entity-floor rule (`if (CurrentStateSchemaVersion == 0 && ...)`) then re-triggered base `[MetaInit]` on every reactivation, even when the state had been initialized in a previous session. Symptom: a freshly-restarted server would call `GenerateMap(0)` on every entity activation, regenerating the world.

Fix: `MetaProviderBase.SeedSchemaVersion(int)` public method, called from `EntityGrain.OnActivateAsync` immediately after `_provider.Initialize(...)`. Lazy migration is still deferred to subscribe / first call (we don't yet know the client version at activation), but the provider now correctly knows which schema the persisted state is at.

### Changed — `[MetaServiceImpl]` partial: `Context` is now an instance property (server hot path)

Service-impl partial classes — both `[MetaServiceImpl]` and the generated `_PatchTracked` companions — declare `Context` as a settable instance property. The provider's lazy service-getter (`Get{Name}()`) sets `service.Context = MetaContext` immediately after `new`. Dispatched method calls read the field directly instead of indirecting through `MetaContextAccessor.Get<TState>()`.

The getter falls back to `MetaContextAccessor.Get<TState>()` when the instance field hasn't been assigned. Backward-compat for code paths that still set `MetaContextAccessor.Current` (client-side ApiClient flows, `LocalEntityCaller`, signal/trigger dispatchers, server-service recorders).

User code continues to compile unchanged. Direct reads of `MetaContextAccessor.Current` from user code (rare) should migrate to `Context`.

`Context.EntityId` is now also set in client-side `ClientMetaContext` by every `ApiClient.SetContext(...)` path — without this, `entityId == Context.EntityId` self-detect would never fire on the client (regression that bit Optimistic + CrossOptimistic flows).

### Changed — typed per-service `Config` is an instance field with fallback

Each `[MetaServiceImpl]` partial's typed `Config` accessor:

```csharp
private InventoryConfig? _config;
public InventoryConfig Config
{
    get => _config ?? (InventoryConfig)Context.Config!;
    set => _config = value;
}
```

The provider sets `_config` per-call via `Get{Iface}SiblingAsync()` for siblings (each gets its own typed config). The fallback to `Context.Config` keeps Optimistic / CrossOptimistic / replay client paths working unchanged.

### Generator — entity-caller helpers emit per `(namespace, dep)`, not per consumer

Pre-0.20.0, helper classes (`{Iface}EntityCaller` interface + `Recorder` / `Replayer` / `LocalEntityCaller` / `SiblingCaller`) were emitted in every `[MetaServiceImpl]`'s `Context.g.cs`. Two impls in the same namespace declaring the same dep → CS0111 (duplicate class definitions).

0.20.0 splits the pipeline:

- `ContextInjectionGenerator` runs per `[MetaServiceImpl]` and emits **only** consumer-specific bits: `Context` / `State` / `Config` accessors, named-randoms, `PatchState`, server-service getters, `Get{Iface}(entityId)` and `Get{Iface}SiblingAsync()` getters.
- A new pipeline stage in `SharedMetaGenerator` collects unique `(consumerNamespace, depInterfaceFqn)` pairs across all `[MetaServiceImpl]`s, deduplicates, and calls `ContextInjectionGenerator.GenerateHelpersForDep(...)` per pair. Result: one `{Ns}_{Dep}_EntityCallerHelpers.g.cs` file per pair, regardless of how many consumers in that namespace declare the dep.

### Generator — `[MetaService(StateType = typeof(...))]` is required for entity-service deps

When a service interface is declared as a dependency in `[MetaServiceImpl(typeof(IService), typeof(TState), typeof(IDep))]`, the dep interface MUST carry `[MetaService(StateType = typeof(DepTState))]` — otherwise the generator emits `#error` in the consumer's compilation. Without `StateType` the framework cannot route cross-entity calls or decide whether sibling-bypass is safe.

### Architectural — `MetaContextAccessor` (AsyncLocal) is intentionally kept

The user-code hot path (every `[MetaServiceImpl]` method body) no longer goes through `MetaContextAccessor.Get<TState>()`. That was the goal of the AsyncLocal-removal effort: hidden dependencies in user code are bad, instance fields are good.

The `MetaContextAccessor` class itself remains. Framework-internal generated code — signal / trigger / subscriber dispatchers, `EntityReplayDispatcher`, `LocalInvoker`, `OrleansLobbyRequester`, `ServerPatch` / `ServerReplace` appliers, and `EntityGrain.EntityCallHandler`'s cross-entity propagation — continues to use it as the ambient execution-context primitive (analogous to `Activity.Current` / `SynchronizationContext.Current`). Replacing it with method-parameter threading would be API churn for marginal gain on those paths.

The instance `Context` getter retains an AsyncLocal fallback so not-yet-migrated framework paths (e.g. `EntityReplayDispatcher` building a transient impl) keep working. Transient impls now set the instance `Context` directly via object initializer where it's straightforward, incrementally narrowing the surface that depends on the fallback.

### Test coverage

15 new sibling-execution integration tests in `tests/SharedMeta.IntegrationTests/SiblingExecutionTests.cs`:

- Implicit and explicit sibling getters (gift-to-self, by-name)
- Outer modes: `Server`, `ServerPatch`, `ServerReplace`, `CrossOptimistic`, `Optimistic`
- `[Tracked]` field via sibling, `[NamedRandom]` and `Context.ServerRandom` via sibling
- Recursive sibling A → B → A
- Sibling → real cross-entity to a different entity
- Multi-config sibling (`AltConfigService` with `CounterAltConfig`, distinct from `CounterConfig`)
- Multiple sibling calls in the same outer (cumulative mutations)
- Sibling throws after partial mutation (documented: no implicit rollback)
- Complex return type pass-through (`List<CounterOperation>`)
- ServerRandom record/replay symmetry
- By-reference pass-through (proves no serialization on sibling-bypass — also documents why `[Transformer]` doesn't apply to siblings)

Full suite: 1238 tests pass (`dotnet test SharedMeta.slnx`).

### Migration notes

- **No user code changes required** for single-config sibling support. Existing `GetI{Iface}(entityId)` calls continue to work with the new self-detect built in.
- **Multi-config siblings** require explicit `[MetaService(ConfigType = typeof(...))]` on the dep interface and a registered `IMetaConfigProvider<TConfig>` for each config type. Cannot use `DefaultConfig = true` for both services on the same state.
- **Direct `MetaContextAccessor.Current` reads** in user code (rare) should migrate to `Context` — the impl partial's instance property handles both server and client paths and is the documented user-facing API.
- **Cross-entity dep declarations** without `[MetaService(StateType = typeof(...))]` will fail compilation. Add the attribute to existing dep interfaces.

## [0.19.2] - 2026-05-08

### Changed

Version up

## [0.19.1] - 2026-05-07

### Added — `EntityGrainOptions.FreshRandomSeedFactory` for entropy-driven seed injection

Pre-0.19.1, `MetaProviderBase.Initialize` seeded fresh entity randoms (`server`, `optimistic`, `[NamedRandom]` slots) from a deterministic string `"{entityId}:{streamName}"`. That meant recreating an entity with the same id (profile reset → expedition counter reused, recycled per-game grain id, etc.) produced the **same random stream** — same map, same shuffle, same drops.

The seed is consumed locally by `MetaRandom.FromString` on the server and never sent to the client (clients receive the post-seed `MetaRandom` internal state via `SubscribeResponse`), so injecting non-deterministic entropy is replay-safe. The framework now exposes a hook:

```csharp
services.Configure<EntityGrainOptions>(o =>
{
    // Mix in non-deterministic entropy when seeding fresh randoms.
    o.FreshRandomSeedFactory = (entityId, streamName) =>
        $"{entityId}:{streamName}:{DateTime.UtcNow.Ticks:x}:{Random.Shared.NextInt64():x}";
});
```

Default behaviour (factory not set) is unchanged — deterministic `"{entityId}:{streamName}"` so existing tests keep passing. `[NamedRandom(Seed = "literal")]` continues to bypass both paths by design (the attribute exists specifically to pin a stream to a fixed seed across all entities).

Internally, `MetaProviderBase` exposes `protected virtual string CreateFreshRandomSeed(string streamName)` which derived providers can override directly when option-based wiring isn't enough.

The Expedition example now opts into entropy-based seeding in `Expedition.Server/Program.cs`.

## [0.19.0] - 2026-05-06

Per-client config versioning and state schema migration. Breaking storage change: `EntityGrainState.ConfigVersion` removed, `MetaConfigVersion` extended from `Major.Minor` to `Major.Minor.Patch`. Existing entities deserialize cleanly because `MetaConfigVersion` is no longer persisted on the entity grain (config is now resolved per-call from the connected client's app version).

### Added — Per-client config branches via `[MetaConfigVersion]`

Declare on a config class which client app version maps to which config version. The framework resolves each connecting client to its appropriate branch and pins `Context.Config` per-call:

```csharp
[MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]   // 1.x clients → 1.x configs
[MetaConfigVersion(Client = "2.x.*", Config = "2.x.*")]   // 2.x clients → 2.x configs
public class ExpeditionConfig { ... }
```

Pattern grammar — `Major.Minor.Patch` with three component forms:

- **Literal** — `2.0.5` matches exactly.
- **Capture** — `x` matches any value AND propagates from `Client` to `Config` (so `Client="1.x.*", Config="1.x.*"` routes 1.5.0 → 1.5.0 and 1.6.2 → 1.6.2 with one rule).
- **Latest range** — `2.2+` matches `2.2` or higher within the same major.
- **Wildcard** — `*` matches any version (terminal).

Resolution picks the most-specific rule (literal > capture > range > wildcard, then by component depth).

`IMetaConfigProvider<T>` gained:
- `GetConfig(MetaConfigVersion)` — fetch a specific historical version (used both at runtime and for download URLs).
- `ResolveLatestMatching(major, minor)` — pick the latest patch for a (major, minor) range.
- `GetDownloadUrl(version)` — optional, used by `DownloadingConfigProvider<T>` on the client.

Generated `MetaProvider` now caches per-call config in a two-level dictionary keyed by `clientVersion → resolvedVersion → TConfig`, invalidated when the provider's `CurrentVersion` advances (runtime patch deploy).

### Added — State schema migration via `[MetaStateVersion]` + per-client cap

Declare migration breakpoints on a state class. The framework runs `[MetaInit]` once per breakpoint, with `Context.Config` pinned to that step's transition version (not the latest), so each migration sees the config it was authored against:

```csharp
[MetaStateVersion(2, "2.0", typeof(ExpeditionConfig))]   // schema 2 needs config >= 2.0
[MetaStateVersion(3, "3.0", typeof(ExpeditionConfig))]   // schema 3 needs config >= 3.0
public partial class ProfileState : ISharedState { ... }
```

Migration is **client-aware** — a 1.x client connecting to a fresh entity does NOT trigger a 2.0 migration just because the server's `_configProvider.CurrentVersion` is 2.0. Activation no longer drives `[MetaInit]`; init/migration is deferred to:

- **`SubscribeAsync`** — runs `[MetaInit]` capped to the subscriber's resolved config branch.
- **`HandleCallAsync`** / **`HandleQueryAsync`** — lazy migration capped to `RpcCall.CallerClientVersion` (and per-method `[MinStateVersion]` when set).

The per-entity `IsClientConfigCompatible` gate still rejects subscribes from clients on a config branch below the entity's persisted schema (e.g. profile already at schema 2, client on 1.x).

### Added — `[MetaInit]` two-arg form + `Context.Version` / `Context.ConfigVersion`

`[MetaInit]` now accepts an optional second parameter — the *target* schema for the current step. Use it to write idempotent migrations without tracking step number by hand:

```csharp
[MetaInit]
public Task<int> Init(int version, int target)
{
    if (version < 1 && target >= 1) { /* base init */ }
    if (version < 2 && target >= 2) { /* 1→2, Context.Config pinned to 2.0 */ }
    return Task.FromResult(Math.Max(version, target));
}
```

The legacy single-arg form (`Init(int version)`) still works — generator detects the parameter count and emits the matching call shape. No changes required to existing services.

`MetaContext` now exposes:
- `Context.Version` — current state schema version (during a migration step, this is the source version).
- `Context.ConfigVersion` — the `MetaConfigVersion` currently pinned (matches `Context.Config`).

### Added — `[NoMigrate]` and `[MinStateVersion(N)]`

Per-method migration control on `[MetaMethod]`s:

- **`[NoMigrate]`** — the call skips lazy migration entirely and pins `Context.Config` to the schema-floor branch (the highest config branch that does not require migration past the entity's persisted schema). Use for cross-entity "administrative" methods like inbox/gift sending — sending a gift to a profile shouldn't force-upgrade that profile if its owner is still on an older client.
- **`[MinStateVersion(N)]`** — caps migration at schema N. If the entity is below N, migrate up to N (no further); if at or above, no migration runs.

```csharp
[MetaMethod(Mode = ExecutionMode.Server)]
[NoMigrate]
void DepositGift(GiftItem item);
```

### Added — `MaxClientVersion` + per-PlayerId downgrade tracking

`MetaTransportOptions` gained `MaxClientVersion`. Combined with the rewritten `ClientVersionPolicy.Validate` (which now uses inclusive Min/Max bounds rigorously instead of `clientMajor == serverMajor`), this lets servers explicitly support a client-version range without depending on the server's own version.

`IPlayerVersionGrain` records the highest client version a player has ever connected with — subsequent connects from a *lower* version are rejected with a clear "downgrade not allowed" error. Stored as two ints in `PlayerVersionGrainState` (no string parsing on the hot path).

### Added — `DownloadingConfigProvider<T>` for client-side config delivery

The Unity client can now resolve and download the right config for its app version on connect:

```csharp
Client.Resolver.RegisterConfigProvider<ExpeditionConfig>(
    new DownloadingConfigProvider<ExpeditionConfig>(
        urlResolver: Client.ConfigDownloadUrlResolver(typeof(ExpeditionState).FullName!),
        downloader:  UnityConfigDownloader.DownloadAsync,
        serializer:  Client.Serializer));
```

`UnityConfigDownloader.DownloadAsync` captures the Unity main-thread `SynchronizationContext` via `[RuntimeInitializeOnLoadMethod(SubsystemRegistration)]` and posts `UnityWebRequest` construction back to it, so async resolution that resumes on a threadpool thread (after `ConfigureAwait(false)` upstream) doesn't crash with `UnityException: Create can only be called from the main thread`.

### Added — `RpcCall.CallerClientVersion` + `MetaContext.CallerClientVersion`

The connecting client's app version is now propagated through SubscribeAsync and into every RpcCall, enabling per-call config resolution and per-call migration capping. `MetaContext.CallerClientVersion` mirrors it for the duration of the dispatch so cross-entity calls can carry it forward — without this, a 1.x session whose Profile cross-calls a fresh Expedition entity would see `clientVersion=null` on the target → migration cap defaults to the provider's `CurrentVersion` → unwanted schema-2 migration on what should have been a 1.x interaction.

### Changed — Activation no longer drives `[MetaInit]`

Previously `EntityGrain.OnActivateAsync` called `_provider.InitializeStateAsync(state.Version)`, which pre-migrated fresh entities to the latest schema before any client subscribed. This locked older clients out of fresh entities (their resolved config branch couldn't satisfy the new schema's compatibility gate).

Now activation only sets up the provider; first-time init and lazy migration run from `SubscribeAsync` / `HandleCallAsync`, capped to the connecting client's branch. For `[MetaInit]` services without `[MetaStateVersion]`, the generated provider emits a minimal `CheckAndRunLazyMigrationAsync` that triggers base init exactly once on first interaction.

### Changed — `MetaConfigVersion` is now `Major.Minor.Patch`

Added `Patch` field with `[Id(2), Key(2), MemoryPackOrder(2)]`. Adds `Parse(string)`, comparison operators, and `default == (0,0,0)`. Kept `[MemoryPackable]` (not `VersionTolerant`) — `MEMPACK041` rejects VersionTolerant on unmanaged structs.

### Removed — `EntityGrainState.ConfigVersion`

The persisted per-entity config pin is gone. Config is resolved per-call from the connecting client's app version, so a single entity grain serves multiple branches without re-activation. `Id(6)` is reserved as a tombstone in `EntityGrainState` to keep the serialization contract stable.

### Fixed — `OnDisconnectedAsync` crash on transport-level disconnect

`OnDisconnectedAsync` previously called `GrainFactory.GetGrain<>(playerId)` even when `playerId` was empty (transport disconnect before SessionConnect). Now early-returns when `!IsSessionConnected`.

## [0.18.0] - 2026-05-04

### Added — `IMetaResultComparer<T>` for structural result comparison

Pre-0.18.0 the generated Optimistic / CrossOptimistic / Server ApiClient methods compared local and server return values **byte-for-byte** through `Span.SequenceEqual` on the serialized payloads. That works fine for primitives and POCOs with stable serialization, but breaks for return types whose byte representation is not canonical for their value:

- `Dictionary<,>` — enumeration order depends on insertion sequence and hash buckets, so two semantically-equal dictionaries can produce different bytes when the inserts ran in different orders on client vs server.
- Types containing floats — `-0.0` vs `+0.0`, NaN payloads, denormals all fail bytewise comparison while passing structural equality.
- Types whose byte form depends on something the impl method doesn't actually care about (e.g. `HashSet<>`).

The fix is opt-in: implement `IMetaResultComparer<T>` for the affected return type, and the source generator rewrites the comparison path for every method returning `T` to call the comparer instead of comparing bytes.

```csharp
// Marker interface — discovered by the generator at compile time.
public class PendingGrantsComparer : IMetaResultComparer<PendingGrants>
{
    public bool AreEqual(PendingGrants server, PendingGrants local) =>
        DictsEqualByContent(server.Currencies, local.Currencies)
        && DictsEqualByContent(server.Resources, local.Resources)
        && /* ... */;
}
```

No registration required. The generator scans the compilation (own assembly + non-system referenced assemblies) for public, non-abstract, parameterless-ctor classes implementing `IMetaResultComparer<T>`, picks the winner per target type by `[ResultComparer(Priority = N)]` (default 0; ties at top priority produce a `#error` directive in the generated ApiClient naming all candidates so the build fails with an actionable message), and emits one static field per used return type:

```csharp
private static readonly IMetaResultComparer<PendingGrants> _resultComparer_MyGame_PendingGrants
    = new MyGame.PendingGrantsComparer();
```

Each Optimistic / CrossOptimistic / Server method dispatcher then routes through it:

```csharp
// Server method — serverResult is already deserialized for the call body
if (!_resultComparer_MyGame_PendingGrants.AreEqual(serverResult, localResult)) {
    _diagnostics?.OnResultMismatch(...);
    var localResultBytes = MemoryPackSerializer.Serialize(localResult);  // lazy, only on mismatch
    _ = _network.SendDesyncReportAsync(...);
    throw new DesyncException(...);
}

// Optimistic continuation — server bytes deserialized in try/catch up front
PendingGrants serverResult = default!;
bool serverDeserializedOk = false;
try { serverResult = MemoryPackSerializer.Deserialize<PendingGrants>(t.Result.ResultBytes)!; serverDeserializedOk = true; }
catch (Exception) { }
if (!serverDeserializedOk || !_resultComparer_MyGame_PendingGrants.AreEqual(serverResult, localResult)) { /* mismatch */ }
```

Notable properties:

- **Happy path is faster than 0.17.0.** Without a comparer, the byte path always serializes `localResult` to compare. With a comparer, `localResult` is serialized only on the mismatch branch (for the desync follow-up report) — one Pack saved per Optimistic call when the comparer accepts.
- **Mismatch path includes one Pack** (for the report) instead of zero — net loss is amortized by mismatches being rare.
- **Server-result deserialization failure is treated as a mismatch.** If the bytes don't decode, `OnResultMismatch` fires with `default(T)` for the server side rather than swallowing the exception silently.
- **Composes cleanly with deep desync.** The `OnPatchDesync` path is unaffected — patch CRCs still compare state mutations, comparers only affect `OnResultMismatch`.

### Added

- **`SharedMeta.Core.Diagnostics.IMetaResultComparer<in T>`** ([Runtime/Core/Diagnostics/IMetaResultComparer.cs](com.coregame.sharedmeta/Runtime/Core/Diagnostics/IMetaResultComparer.cs)) — single-method interface (`bool AreEqual(T server, T local)`). Implementations must be deterministic and thread-safe (the Optimistic continuation calls them from the threadpool).
- **`SharedMeta.Core.Diagnostics.ResultComparerAttribute`** — optional, on the comparer class. `NoAutoRegister = true` opts a comparer out of generator discovery; `Priority = N` resolves ambiguity when multiple comparers exist for the same `T` (highest wins; ties produce a build-time `#error`).
- **`ResultComparerScanner`** ([src/SharedMeta.Generator/Generators/ResultComparerScanner.cs](src/SharedMeta.Generator/Generators/ResultComparerScanner.cs)) — Roslyn scanner the generator runs against `compilation.Assembly.GlobalNamespace` plus non-system `compilation.References`. Mirrors the discovery convention used by transformers (`IArgumentTransformer<,>`).
- **Integration tests** ([tests/SharedMeta.IntegrationTests/ResultComparerTests.cs](tests/SharedMeta.IntegrationTests/ResultComparerTests.cs)) — symmetric pair: comparer returning `true` swallows desync despite divergent bytes (`System.Random` in impl), comparer returning `false` surfaces desync despite identical bytes.

### Changed

- **`SimplifiedApiClientGenerator`** — at the top of `Generate`, scans the compilation for comparers and resolves a per-method winner. Emits `#error` directives for ambiguous types (one line per affected return type, listing all candidates with their priorities). Adds a static field per used target type. The four mismatch-detection sites (Server / Optimistic / CrossOptimistic / OptimisticSync) branch on comparer presence: comparer path calls `AreEqual` and serializes `localResult` lazily for the desync report; byte path is unchanged.
- **`GenerateOptimisticResultDeserialization`** — accepts an optional `ResultComparerInfo`. When present, deserializes the server result up-front in a try/catch and gates the mismatch on either deserialization failure or `!comparer.AreEqual(...)`. When absent, falls through to the existing byte-comparison emission.

### Migration

Nothing required. The feature is purely additive — projects without an `IMetaResultComparer<T>` implementation see the same byte-comparison behavior as 0.17.0. To opt a return type in: drop a class implementing `IMetaResultComparer<T>` anywhere reachable from the assembly that compiles the corresponding `[MetaService]` interface (typically the Shared assembly), rebuild, done.

## [0.17.0] - 2026-05-02

### ⚠ Breaking — config delivery is now fail-loud

Pre-0.17.0 the generator unconditionally emitted `resolver.TryRegisterConfigProvider<TConfig>(new StaticConfigProvider<TConfig>(new TConfig()))` for every service that declared a config type, and `MetaServiceResolver.ResolveConfigAsync` returned `null` (with a warning) when no provider was registered. Together these two behaviors silently substituted an empty default-constructed config — bugs hid for hours: `Context.Config.X` looked legitimate but contained zeroed fields, NREs detonated deep inside service code, the warning got drowned in regular console output. Two changes close that:

1. **Generator no longer auto-registers a default-constructed `StaticConfigProvider<TConfig>` unconditionally.** Auto-registration is now opt-in via `[MetaService(DefaultConfig = true)]` — the flag is the explicit "I am OK with `new TConfig()` as a fallback" contract. Services that declare `ConfigType = typeof(X)` without `DefaultConfig = true` require an explicit `resolver.RegisterConfigProvider<X>(...)` call from the host.
2. **`MetaServiceResolver.ResolveConfigAsync` now throws `InvalidOperationException` when no provider is registered**, instead of warning-and-returning-null. The exception text names the missing config type, the failing service, the entity, and prints the two recommended registration recipes (`StaticConfigProvider` for preloaded instances, `DownloadingConfigProvider` for server-pushed bytes).

Failure now happens at the **first subscribe** — easy to spot, exact stack trace, actionable message. No more silent zeroed config.

### Migration

If your build broke after the bump, you have two paths depending on intent:

**(A) You always want the explicit registration** (recommended — works for both LocalBackend and real servers):

```csharp
// Before RegisterAllServices() is fine; RegisterConfigProvider is clobbering — order
// relative to RegisterAllServices doesn't matter, the explicit call always wins over
// any auto-emitted default that DefaultConfig = true might add.
client.Resolver.RegisterConfigProvider<MyConfig>(
    new StaticConfigProvider<MyConfig>(loadedConfig));

// or for server-driven configs:
client.Resolver.RegisterConfigProvider<MyConfig>(
    new DownloadingConfigProvider<MyConfig>(
        urlResolver: client.ConfigDownloadUrlResolver(typeof(MyState).FullName!),
        downloader:  UnityConfigDownloader.DownloadAsync,
        serializer:  client.Serializer,
        cache:       new FileConfigCache<MyConfig>(cacheDir, client.Serializer)));
```

**(B) An empty `new MyConfig()` truly is acceptable as a fallback** (the legacy behavior — opt in explicitly):

```csharp
[MetaService(StateType = typeof(MyState), DefaultConfig = true)]
//                                        ^^^^^^^^^^^^^^^^^^^
//        the generator sees this and emits TryRegisterConfigProvider<MyConfig>(...)
//        with new MyConfig() as before — same auto-default, but now requested.
public interface IMyService : IMetaService { ... }
```

If you're seeing the new exception and `MyConfig`'s ctor genuinely produces a usable default — option (B) is one attribute change. If `MyConfig` requires actual data (most cases) — option (A) is the right answer.

### Changed

- **`ServiceRegistrationGenerator`** — `Generate` now tracks `usesDefaultConfig` separately from `configTypeFullName`. Emission of `TryRegisterConfigProvider<TConfig>(new StaticConfigProvider<TConfig>(new TConfig()))` is gated by `usesDefaultConfig`; explicit `ConfigType = typeof(X)` without `DefaultConfig = true` produces no auto-fallback.
- **`MetaServiceResolver.ResolveConfigAsync`** — missing provider raises `InvalidOperationException` with an actionable message and registration recipes; the previous `MetaLog.Warning` + `return null` path is gone.

### Fixed

- **`[MetaMethod(SkipServerOnFalse = true)]` was silently ignored by `SimplifiedApiClientGenerator`** since the generator was rewritten — the attribute parsed and the docs described it, but the codegen always emitted an unconditional `_ = _network.CallBytesAsync(...)` for Optimistic methods. Old `XApiClientGenerator` had it; the rewrite lost it. Now `SimplifiedApiClientGenerator.GenerateMethod` parses `SkipServerOnFalse`, threads it into `GenerateOptimisticMethod` / `GenerateOptimisticMethodSync`, and wraps the fire-and-forget RPC in `if (!EqualityComparer<T>.Default.Equals(localResult, default!)) { ... }` for both async and sync overloads — when local impl returns the default value (typically `false` for validation-style methods), the RPC is short-circuited entirely. Compile-time validation (`#error`) now also rejects: (a) `SkipServerOnFalse = true` on a `void` method (no return value to compare against `default`), and (b) `SkipServerOnFalse = true` combined with an explicit non-Optimistic `Mode`. Coverage: new `SkipServerOnFalseTests` integration class with three scenarios (true → server receives, false → server skipped, mixed → only the trues land).

## [0.16.0] - 2026-04-30

### Added

- **`[GeneratedFromMetaMethod(typeof(IFoo), "Bar")]` on every generated client method** ([Runtime/Core/Attributes.cs](com.coregame.sharedmeta/Runtime/Core/Attributes.cs)). All four generators that produce client-side mirrors of `[MetaMethod]` now stamp this attribute on each emitted method, providing a stable, name-convention-independent link back to the original interface method:
  - `SimplifiedApiClientGenerator` — `*ApiClient.{Name}Async` / `*ApiClient.{Name}Sync` / `*ApiClient.{Name}Signal`
  - `QueryClientGenerator` — `*EntityQueryApi.{Name}Async`
  - `ContextInjectionGenerator` — `{Interface}EntityCaller.{Name}Async`, `{Service}EntityRecorder.{Name}Async`, `{Service}EntityReplayer.{Name}Async`, `{Service}LocalEntityCaller.{Name}Async`
- The attribute exposes `ServiceInterface` (`Type`) and `MethodName` (`string`), giving downstream tooling a `typeof()`-anchored identity that follows refactor-rename of the interface type. The SharedMeta Rider plugin (≥ 0.2.0) consumes this to bridge **Find Usages** between the user-authored `[MetaMethod]` and every generated counterpart, including cross-entity callers — the previous naming-heuristic approach missed `EntityCaller` because those types live in the consuming impl class's namespace, which the plugin couldn't predict.

### Migration

No source changes required — the attribute is purely additive on generated code. Old `.g.cs` regenerates with the attribute on next build. Tooling that depends on it (Rider plugin) must be ≥ 0.3.1.

## [0.15.1] - 2026-04-29

### Fixed

- **`PlayerPrefsTokenStorage` now scopes its keys by deviceId** ([Runtime/Auth/PlayerPrefsTokenStorage.cs](com.coregame.sharedmeta/Runtime/Auth/PlayerPrefsTokenStorage.cs)). Previously every instance keyed PlayerPrefs only by `Application.identifier`, so two clients running on one machine — or one client with `UseRandomDeviceId` — saw a shared "current token" slot. The first client cached a JWT for its PlayerId; the second `EnsureAuthenticatedAsync` call read that JWT back and reused the wrong PlayerId, even though it was passing a fresh deviceId to the auth flow. The server then dropped the second connection because both clients were trying to claim the same Player. Pass the deviceId to the new ctor (`new PlayerPrefsTokenStorage(deviceId)`) and each unique deviceId gets its own slot. The parameterless ctor still works and produces the same keys as before — backward compatible for projects with one stable deviceId.
- Wizard-emitted client and the Expedition Unity example now use the scoped form.

### Migration

```csharp
// Before: one slot per project — wrong PlayerId on multi-instance / UseRandomDeviceId
var storage = new PlayerPrefsTokenStorage();

// After: one slot per (project, deviceId)
var storage = new PlayerPrefsTokenStorage(deviceId);
```

## [0.15.0] - 2026-04-26

### Changed — client config delivery rewritten around `IClientMetaConfigProvider<TConfig>`

The pre-0.15.0 chain of four cooperating knobs — `MetaServiceConfig.ConfigFactory` + `MetaServiceResolver.ConfigCache` + `MetaServiceResolver.ConfigDownloader` + `MetaServiceResolver.ConfigDownloadUrlFactory` — collapsed into a single registration point per config type:

```csharp
// Before (0.14.x): three properties on the resolver, plus generator-emitted ConfigFactory
resolver.ConfigCache = new FileConfigCache("./cache", serializer);   // untyped
resolver.ConfigDownloader = new HttpConfigDownloader();
resolver.ConfigDownloadUrlFactory = (typeName, ver) => connection.GetConfigDownloadUrlAsync(typeName, ver);
// + generator-emitted MetaServiceConfig.ConfigFactory = () => new ExpeditionConfig();

// After (0.15.0): one provider per TConfig
resolver.RegisterConfigProvider<ExpeditionConfig>(new DownloadingConfigProvider<ExpeditionConfig>(
    urlResolver: client.ConfigDownloadUrlResolver(typeof(ExpeditionState).FullName!),
    downloader: url => http.GetByteArrayAsync(url),
    serializer: client.Serializer,
    cache: new FileConfigCache<ExpeditionConfig>("./cache", client.Serializer)));
```

Generator-emitted `Add{Service}Services()` extensions now also call `resolver.TryRegisterConfigProvider<TConfig>(new StaticConfigProvider<TConfig>(new TConfig()))` — non-clobbering, so an explicit `RegisterConfigProvider` call placed **before** `RegisterAllServices()` wins. Out of the box, services that declare a `[MetaService(ConfigType=...)]` or `[MetaConfig(Default=true)]` get a bundled-config provider for free without any wiring.

### Added

- **`IClientMetaConfigProvider<TConfig>`** ([Runtime/Core/Config/IClientMetaConfigProvider.cs](com.coregame.sharedmeta/Runtime/Core/Config/IClientMetaConfigProvider.cs)) — single point of materialization. `Task<TConfig> GetConfigAsync(MetaConfigVersion version)`. Three built-ins:
  - `StaticConfigProvider<TConfig>(TConfig instance)` — returns a fixed preloaded instance regardless of version. Use when the client has the config in hand (loaded from disk, bundled with the app, fetched outside SharedMeta).
  - `DownloadingConfigProvider<TConfig>(urlResolver, downloader, serializer, cache?)` — fetches bytes from a server-issued URL, deserializes via `IMetaSerializer`, optionally caches. The `urlResolver` is a `Func<MetaConfigVersion, Task<string?>>` (typically wrapping `IConnection.GetConfigDownloadUrlAsync`); `downloader` is a `Func<string, Task<byte[]>>` so callers pick the HTTP stack (`HttpClient`, `UnityWebRequest`, BestHTTP, …).
  - `CompositeConfigProvider<TConfig>(primary, fallback, onPrimaryFailed?)` — tries primary first, falls back on exception. Typical use: `new CompositeConfigProvider(downloading, static)` — try the network, fall back to a bundled snapshot when the server is unreachable.
- **`IClientMetaConfigCache<TConfig>`** — typed cache surface. Replaces the untyped `IMetaConfigCache`. `FileConfigCache<TConfig>` is the bundled disk-backed implementation; the cache directory is per-config-type (filename `{TConfigFullName}.v{Major}.{Minor}.bin`) and old version files are pruned on `Put`.
- **`MetaClient.ConfigDownloadUrlResolver(string stateTypeName)`** — convenience helper that returns a `Func<MetaConfigVersion, Task<string?>>` wrapping `Connection.GetConfigDownloadUrlAsync(stateTypeName, version)`. Drop-in for the `urlResolver` argument of `DownloadingConfigProvider<TConfig>`.
- **`UnityConfigDownloader.DownloadAsync(string url)`** — Unity-friendly `Func<string, Task<byte[]>>` over `UnityWebRequest`. Pass directly as the `downloader` argument when constructing `DownloadingConfigProvider<TConfig>` in Unity projects (raw `HttpClient` is unreliable on WebGL/IL2CPP).
- **`IMetaServiceResolver.RegisterConfigProvider<TConfig>` / `TryRegisterConfigProvider<TConfig>`** — overwriting and non-clobbering registration on the resolver interface. Internally stored as a typed closure built once at registration time so the hot path stays reflection-free (the resolver's no-reflection rule still applies).

### Removed (hard-deleted, no `[Obsolete]` shim)

- `IMetaConfigCache` and `IMetaConfigDownloader` interfaces (replaced by `IClientMetaConfigCache<TConfig>` and a plain `Func<string, Task<byte[]>>`).
- `MetaServiceResolver.ConfigCache`, `.ConfigDownloader`, `.ConfigDownloadUrlFactory` properties.
- `MetaServiceConfig.ConfigFactory` field.
- `HttpConfigDownloader` class — fold into `DownloadingConfigProvider<TConfig>` by passing `url => httpClient.GetByteArrayAsync(url)` as the `downloader` argument.
- `UnityConfigDownloader` is no longer a `class : IMetaConfigDownloader` — same name now scopes a single `static DownloadAsync(string url)` helper. Migration: pass `UnityConfigDownloader.DownloadAsync` directly instead of `new UnityConfigDownloader()`.

### Migration

| Before | After |
| --- | --- |
| `resolver.ConfigCache = new FileConfigCache(dir, ser);` | `cache: new FileConfigCache<TConfig>(dir, ser)` argument to `DownloadingConfigProvider<TConfig>` |
| `resolver.ConfigDownloader = new HttpConfigDownloader();` | `downloader: url => http.GetByteArrayAsync(url)` argument |
| `resolver.ConfigDownloadUrlFactory = (n,v) => connection.GetConfigDownloadUrlAsync(n,v);` | `urlResolver: client.ConfigDownloadUrlResolver(stateTypeName)` |
| Default bundled config came from generator-emitted `ConfigFactory` | Generator now emits `TryRegisterConfigProvider<TConfig>(new StaticConfigProvider<TConfig>(new TConfig()))` — same effect, but the fallback chain runs through the provider |

The `ConfigType` field on `MetaServiceConfig` stays — it's now used to route to the registered provider.

## [0.14.1] - 2026-04-26

### Fixed

- **`*ServiceExtensions.g.cs` no longer fails to compile when the state type and the service interface live in different namespaces.** `ServiceRegistrationGenerator` was emitting the `PatchApplier` lambda with an unqualified `{StateName}PatchApplier` reference. The applier class is generated in the *state's* namespace, while the extensions file only `using`s the *service interface's* namespace — so when the two namespaces differed, the build broke with `CS0103: The name '{State}PatchApplier' does not exist in the current context`. The bundled CardGame example colocates state and services in one namespace, which masked the bug. The reference is now fully qualified as `{stateTypeFullName}PatchApplier` ([ServiceRegistrationGenerator.cs:141](src/SharedMeta.Generator/Generators/ServiceRegistrationGenerator.cs#L141)).

## [0.14.0] - 2026-04-26

### Added — multi-service-on-entity state propagation

- **`EntityStateContainer<TState>` — shared state holder per entity** (`Runtime/Core/Client/EntityStateContainer.cs`). Owns the current state object, the `MutationCount` counter, and the `OnMutated` event. Every API client subscribed to the same entity now points at the same container, so:
  - **Foreign-service broadcasts update local state for ALL execution modes** — `Optimistic`, `Server`, `CrossOptimistic`, `ServerPatch`, `ServerReplace`. The entity-level handler in `MetaServiceResolver` applies state-data when the broadcast carries it; for pure replay broadcasts (Optimistic / Server / CrossOptimistic without state-data) it falls back to a generator-emitted `EntityReplayDispatcher` that spins up the foreign service's impl class on the fly and re-runs the method against the shared state. **No matching ApiClient required on the receiver.** Pre-0.14.0 the per-ApiClient `ServiceName` filter silently dropped foreign broadcasts in every mode; that gate is gone.
  - **No drift after `ServerReplace`.** When one ApiClient's wholesale-replace path swaps the state instance, every other ApiClient on the entity sees the new instance through the shared container — pre-0.14.0 the non-receiving ApiClients kept pointing at the stale instance.
  - **`MutationCount` is now shared per entity**, not per ApiClient. Every API client subscribed to the entity returns the same value; the counter bumps exactly once per mutation regardless of how many ApiClients are subscribed. The 0.13.1 polling semantic is preserved but more useful — `if (api.MutationCount != lastSeen) Invalidate();` now catches mutations from any service on the entity.
  - **`OnStateMutated` fires on every API client on the entity in lock-step** — sourced from `EntityStateContainer.OnMutated`. Fires on the same set of mutations as `MutationCount` bumps (foreign-service broadcasts included).

- **`MetaServiceResolver.GetStateContainer<TState>(entityId)`** — direct access to the shared container. Useful for entity-only consumers (e.g. UI views) that don't need a full ApiClient.

- **`IEntityStateContainer`** — non-generic surface so the resolver can drive the container without knowing `TState` at runtime. Exposes `State`, `MutationCount`, `OnMutated`, `NotifyMutated`, `ReplaceObject`.

- **`MetaServiceConfig.StateContainerFactory` / `PatchApplier` / `EntityReplayDispatcher`** — generator-emitted callbacks. `StateContainerFactory` wraps a deserialized state into a typed container without reflection. `PatchApplier` applies ServerPatch byte payloads to the shared state; the entity-level handler in `MetaServiceResolver` activates `ChangeTracker` around the call so `[Tracked]` field setters touched by the patch fire `Tracked{State}.OnChanged`. `EntityReplayDispatcher` is the foreign-service replay path — it instantiates the service's impl class, sets up `ClientMetaContext` with replay context (random + named randoms + config), activates `ChangeTracker`, dispatches the broadcast's method against the shared state, and `FlushAndNotify`s. Skips Query/Signal methods (they don't broadcast).

### Changed (breaking for generated code only)

- Generated `*ApiClient.g.cs` constructor signature: third positional parameter is now `EntityStateContainer<TState>` instead of `TState`. Source-compatible for callers because nobody constructs API clients directly — `MetaServiceResolver.GetServiceAsync` does it via the generated factory. Rebuild with the new generator DLL and any consumer code keeps working.
- `MetaServiceConfig.ApiClientFactory` third positional parameter now receives an `IEntityStateContainer` (boxed) instead of the raw state object. Generator-emitted lambdas cast inside.
- `MutationCount` is no longer per-ApiClient (`int { get; private set; }`) — it now delegates to the shared container.
- `OnStateMutated` is no longer fired manually from per-method code paths; it sources from `EntityStateContainer.OnMutated`. Firing order is preserved everywhere a setter actually runs (per-method paths, foreign-service replay, ServerPatch application): `Tracked{State}.OnChanged` first via `_tracker.FlushAndNotify()`, `OnStateMutated` after via `container.NotifyMutated()`. The one path that differs is `ServerReplace` wholesale-replace at entity level — the container is replaced with a freshly deserialized instance (no setter calls happen on the old one), so only `OnStateMutated` fires and `Tracked{State}.OnChanged` has nothing to notify (same as pre-0.14.0).

### Notes

- The foreign-service replay path requires that the impl class for the foreign service is reachable from the client assembly (it lives in shared code) and that its constructor is parameterless. Cross-entity calls (`Context.GetI{Service}(otherEntityId)`) inside foreign-service methods are not replayed during entity-level dispatch — that scenario still requires the matching service to be subscribed locally so its ApiClient handles the cascade.

## [0.13.1] - 2026-04-25

### Added

- **`MutationCount` property on generated API clients** — local-only `int` counter incremented on every state mutation: Optimistic / CrossOptimistic local execution, Server / ServerPatch / ServerReplace result application, incoming broadcasts (regular and subscriber-event), and reconnect refresh. Cheap polling alternative to the `OnStateMutated` event for flows that just want to ask "did anything modify my state since I last checked?" — e.g. cache invalidation, idempotent re-renders. Fires in more places than `OnStateMutated` (which intentionally skips Optimistic/CrossOptimistic), so prefer `MutationCount` when you want a unified "state was touched" signal. Not synchronized across clients, not persisted, not coordinated with the network sequence number.

### Internal

- `ClientVersionPolicy` refactor — single public method `Task<ClientVersionValidationResult> ValidateAsync(string?)` encapsulates TTL caching, grain refresh, and version parsing. `IsCacheExpired` and `RefreshFromGrainAsync` are no longer part of the public surface; `ValidateClientVersion` / `TryParseVersion` moved out of `MetaConnectionHandler`. Generator updated to inject `IGrainFactory` into the policy at construction time. No behavior change for consumers — the connect-path version gate still enforces the same rules.

## [0.13.0] - 2026-04-25

### Added

- **Client version checking on `SessionConnect`** — the server can now enforce a minimum client version and reject incompatible clients before they establish a session.
  - `SessionConnectRequest.ClientVersion` — client sends its version string (`"major.minor.patch"`) on every connect.
  - `SessionConnectResponse.ServerVersion` / `.MinClientVersion` — server echoes its version and the minimum it accepts; clients can surface these in upgrade prompts.
  - `ConnectionSessionConnectResult.ServerVersion` / `.MinClientVersion` — surfaced through `IConnection` to the application layer.
  - `MetaTransportOptions.ServerVersion` / `.MinClientVersion` — static startup configuration; `MinClientVersion` can be overridden at runtime without restarting.
  - **Compatibility rules** (applied on every `SessionConnect` when both `ServerVersion` and `MinClientVersion` are set):
    - Client did not send a version → allowed through (backward compatibility with old clients).
    - `clientMajor ≠ serverMajor` → rejected ("incompatible major version").
    - `clientVersion < MinClientVersion` (minor/patch) → rejected ("client too old, please upgrade").
    - Otherwise → accepted.
  - All six client transports updated: Unity `SignalRConnection` (new `clientVersion` constructor param), `UnityHttpConnection`, `BestHttpPollingConnection`, `BestHttpSignalRConnection` (new `ClientVersion` option), .NET `SignalRConnection` (new `clientVersion` param), `HttpPollingConnectionOptions.ClientVersion`.

- **`ClientVersionPolicy` — per-silo cache + validator** (registered automatically by `AddMetaServices()` / `ConfigureMeta()`):
  - Initialized from `MetaTransportOptions` at startup; the cluster-wide override is fetched from `IVersionPolicyGrain` and cached locally with a 60-second TTL (`ClientVersionPolicy.CacheTtl`).
  - Single public method: `Task<ClientVersionValidationResult> ValidateAsync(string? clientVersion)` — encapsulates the cache refresh, grain fetch, and version parsing. Returns `{ ServerVersion, MinClientVersion, Error }`; `Error == null` ⇒ allowed.
  - `MetaConnectionHandler` calls `ValidateAsync` once per connect — no direct grain or `Interlocked` access in handler code.

- **`IVersionPolicyGrain` + `VersionPolicyGrain` — cluster-wide version gate via Orleans grain singleton**:
  - Single activation (key `"global"`) shared across the entire cluster. State persisted to the `"Default"` storage provider.
  - Calls `SetMinClientVersionAsync(version)` from any process in the cluster (e.g. a dedicated admin service) to block old clients on all silos simultaneously.
  - Grain value overrides static config; setting it to `null` clears the override and falls back to `MetaTransportOptions.MinClientVersion`. Admin changes propagate to every silo within one TTL window without hammering the grain.

## [0.12.4] - 2026-04-24

### Removed

- **`MetaContext.GetEntityApi<T>(string id)` — the abstract method and its three overrides in `ClientMetaContext`, `ServerMetaContext` and `CrossOptimisticMetaContext`.** It was a documented-but-dead API: declared `abstract` on `MetaContext`, but every concrete implementation threw `NotImplementedException` ("requires generated recorder/replayer/caller"). The real cross-entity entry point has always been the typed `GetI{Service}(entityId)` accessor that the source generator injects into the service partial based on `[MetaServiceImpl(..., typeof(IService))]` dependency declarations. Leaving the dead method on the public surface actively misled AI-assisted code generation: agents reading `SharedMeta-AI.md` / `GUIDE.md §6` / `ARCHITECTURE.md` copied the `Context.GetEntityApi<IMapService>(mapId).MethodAsync(...)` snippet verbatim, producing code that compiled but threw at runtime. No runtime consumers existed (generator and tests don't reference it), so removal is source-compatible for anyone who was using the actual working pattern

### Fixed

- **Documentation swept for the dead `Context.GetEntityApi` snippet.** Every reference replaced with the declared-dependency + generated-`GetI{Service}` pattern, with an explicit "do not use" note citing this removal:
  - `SharedMeta-AI.md` — "Cross-Entity Calls" section and the `[MetaService]` vs `[ServerMetaService]` comparison table (the file AI agents read first)
  - `docs/GUIDE.md` — §6 "Cross-Entity Calls", §6.5 comparison table, §7 `ResolveSessionResources` example, Signal-method limitation wording
  - `docs/ARCHITECTURE.md` — §8 "Cross-Entity Communication"
  - `examples/Unity/Expedition/ServerSolution/Expedition.Server/SharedMeta-AI.md`
  - Project Wizard generated `SharedMeta-AI.md` snippet (emitted per-project)

## [0.12.3] - 2026-04-23

### Changed

- **Unity editor menus moved under `Tools/SharedMeta/`** — `Tools/SharedMeta/Project Wizard` and `Tools/SharedMeta/Server Runner`. The previous top-level `SharedMeta/` entries are gone. Aligns with Unity convention that third-party tooling lives under `Tools/`
- **Project Wizard default project names aligned with convention** — `Meta.Shared` (was `MyGame.Shared`), `Meta.Client` (was `Meta`), `Meta.Server` (was `MyGame.Server`). Default Unity folders follow suit (`Assets/Scripts/Meta.Shared`, `Assets/Scripts/Meta.Client`). Still user-editable in the wizard
- **Project Wizard generated `MetaGameClient.Start()` now wraps the connect flow in `try/catch`** — logs `Debug.LogError` + `Debug.LogException` on failure instead of letting the async-void exception become an unhandled UnityException, with an inline pointer to the Expedition sample's modal-reconnect UI pattern for production use
- **Project Wizard generated `MetaClientOptions` block now documents optional hooks** — `Diagnostics` (`IDesyncDiagnostics`) and `ConnectionHealth` (`IConnectionHealth`) as commented-out property initializers, plus a hint about `Dispatcher.DiagnosticsLog` for request-lifecycle tracing
- **Project Wizard Expedition template now showcases new 0.11 / 0.12 features** — `[NamedRandom("Map")]` + `[NamedRandom("Loot")]` on `ExpeditionState` (independent per-mechanic scroll), `[MetaMethod(Mode = ExecutionMode.Query)] bool IsActive()` (read-only, no-subscription polling), `[MetaMethod(Mode = ExecutionMode.Signal)] void Ping(string)` (fire-and-forget, state-immutable), and `GenerateMap` / `Move` impls now roll against `MapRandom` / `LootRandom` directly

### Fixed

- **Project Wizard no longer mutates an unrelated parent `Directory.Packages.props` when generating into a subfolder of a repository that already has a root-level CPM.** `FindDirectoryPackagesProps` used to walk up the directory tree without bound; if the wizard was invoked from within a repo that defines centralised package versions at its root (e.g. testing the wizard from inside this SharedMeta repo), it would append `CoreGame.SharedMeta.*` entries to that root file instead of creating a fresh one inside the wizard's target solution. Search is now capped at the declared solution root — no walk above. Existing CPM at solution root is still detected and extended
- **Generated Server `.csproj` no longer fails to compile when SignalR + MessagePack is selected.** `Program.cs` emits `AddMetaMessagePackProtocol()` from the separate `CoreGame.SharedMeta.Transport.SignalR.MessagePack` package; the wizard now includes that `<PackageReference>` (and the matching `<PackageVersion>` in the generated / merged `Directory.Packages.props`) whenever both conditions hold
- **Generated Server `Program.cs` Serilog config now surfaces SharedMeta diagnostic logs by default** — adds `.MinimumLevel.Override("SharedMeta", LogEventLevel.Debug)` to the `UseSerilog` initializer. Without it, `[Desync]`/`[Handler]` entries stayed hidden behind Serilog's default Information threshold
- **Generated Expedition client example pointed at non-existent `ResumeOrStartExpeditionAsync` / `result.EntityId`.** Corrected to `StartExpeditionAsync` / `entityId`, with added inline examples for `PingSignal` and the `ExpeditionServiceQueryApi.IsActiveAsync` flow

## [0.12.2] - 2026-04-23

### Fixed

- **Reconnect regression introduced by the 0.12.1 `OrderedDispatcher` refactor.** `ClientDispatcher.HandleDisconnected` called `_ordering.Reset(1)` on every transient disconnect, which cleared the pending buffer **and** rewound the expected sequence number to 1. On session resume the server continues numbering from `lastAcknowledgedSequence + 1` (e.g. seq 9, 10, 11 …) — those packets landed in the re-initialised buffer waiting for seq 1, which never comes, so nothing was ever delivered. The resent RPC's response flows through the same ordering path, so the retry loop saw no reply and fired again, producing the observable infinite `Re-sending ↔ Disconnected` oscillation. Pre-refactor `MessageBuffer.Clear()` correctly preserved the head. **Symptom was SignalR-specific only because Expedition's `DebugConnectionWrapper` uses `PacketLossMode.ConnectionDrop` for SignalR** (drops the whole connection → reconnect cycle triggers every time) whereas HTTP uses `PacketLossMode.RequestHang` (no reconnect for most cases → the rewind never fires)
- `ConnectSessionAsync` now explicitly `Reset(1)`s ordering and zeroes `_lastAcknowledgedSequence` when the server reports `IsNewSession = true` (resume attempt failed, server minted a fresh session). Without this, stale `_nextExpected` from the prior session would drop the new session's first broadcasts as duplicates

### Changed

- `OrderedDispatcher` now exposes two distinct methods: `Clear()` (drops the pending buffer, keeps `_nextExpected` — correct for transient disconnects that will resume the same session) and `Reset(long)` (drops buffer **and** sets a new `_nextExpected` — for session supersede / restart where the server will renumber from 1). Single-method API from 0.12.1 conflated the two cases

## [0.12.1] - 2026-04-23

### Fixed

- **HTTP transport desync reports silently dropped when invoked from a background continuation.** `UnityWebRequest` construction requires Unity's main thread, but the generated `ApiClient` fires `_network.SendDesyncReportAsync(...)` from a `.ContinueWith(...)` that runs on the thread pool — construction threw `UnityException: Create can only be called from the main thread` and the exception was absorbed by the fire-and-forget `_ = ...` path, so the server never received the report. `UnityHttpConnection` now captures the `SynchronizationContext` of the thread that constructs it (expected to be Unity's main thread) and marshals `UnityWebRequest` construction onto it when `PostRawAsync` is entered from a non-main thread. JSON body serialization stays off the main thread (CPU work). No overhead on the fast path when already on the main thread
- **`SessionManagerGrain.BroadcastToSessionOp` dropped `NamedRandomScrollDeltas` when building an `RpcResponse` from an `EntityBroadcast`**, so clients receiving a broadcast triggered by another client's RPC never saw per-named-stream scroll deltas — named-stream desync detection and `Skip`-catchup on `ServerPatch`/`ServerReplace` were silently broken in multi-client scenarios. Fix copies the field through in both bundling branches

### Changed

- **`ClientDispatcher` rewritten around a new `OrderedDispatcher`** — seq-ordered reassembly, dispatcher ownership, and re-entrant handler bypass (via `AsyncLocal<bool>` propagated through `ExecutionContext`) now live in a single dedicated class. Behavior is preserved (full test suite + 300× broadcast-race loop + re-entrant RPC deadlock regression test all green), but the scattered `lock`/`Volatile`/flag scaffolding is gone; ordering/re-entrancy contract is now readable end-to-end
- `InProcessConnection` simplified — ordering & re-entrancy responsibility lifted out of the transport; it now just delivers batches in the order the server produced them, like the other transports
- **Per-call chatty `[ClientDispatcher]` Debug logs removed** (`SendAndCompleteAsync`, `RPC response`, `HandleBatch`, `Resolved`, `DeliverBroadcast`, `Calling N handlers`). They fired on every RPC and swamped Debug output. Detailed per-request tracing remains available through the existing opt-in `ClientDispatcher.DiagnosticsLog` delegate — assign an `Action<string>` to it (e.g. a file writer) and the internal `LogDiag` channel emits `SEND/RECV/BATCH/CONFIRMED` events for post-mortem analysis

### Added

- **Desync-flow diagnostic logs on the rare desync path** — `[Desync]` entries in `DispatcherNetworkAdapter.SendDesyncReportAsync` (request sent / server response / local failure), `[UnityHttp]` entries in `UnityHttpConnection.SendDesyncReportAsync` (enter / response / failure), `[Handler]` entries in `MetaConnectionHandler.SendDesyncReportAsync` and `SetDebugOptionsAsync`. All at Debug level — zero cost on the happy path, full client → transport → server trace when a desync is being investigated
- `docs/ORDERING.md` and `docs/ORDERING-GUARANTEES.md` — formal documentation of the ordering pipeline: server-side (per-session monotonic sequence, per-entity `EntitySequenceNumber` + `HeldBroadcasts`, RPC response bundling, deferred responses, optional `EnforceRpcOrder`), client-side (seq-ordered reassembly via `OrderedDispatcher`, in-order op dispatch, TCS ↔ RequestId binding), and the transport contract every `IConnection` implementation must honor

### Removed

- `com.coregame.sharedmeta/Runtime/Client/MessageBuffer.cs` (+ `.cs.meta`) — replaced by `OrderedDispatcher`

## [0.12.0] - 2026-04-20

### Added

- **Signal methods — fire-and-forget RPC** — `[MetaMethod(Mode = ExecutionMode.Signal)]` marks a method as a one-way server call. Client generates a synchronous `{Method}Signal(params)` that returns `void` and delegates to `INetwork.SendSignalAsync`; no RequestId tracking, no response on the wire, no auto-retry interaction, no broadcast-suppression side effects. Server routes through a generated `{Service}SignalDispatcher` invoked from the grain's `[OneWay]` `HandleSignalAsync` — read-only execution, no sequence increment, no broadcasts, no persistence. Server-side errors are logged and swallowed (fire-and-forget contract). Primary use cases: heartbeat, telemetry ping, notification via `[ServerMetaService]` bridges
- **`IMetaHub.SignalCall` / `IConnection.SignalCallAsync` / `IMetaProvider.HandleSignalAsync` / `IEntityGrainBase.HandleSignalAsync`** — new transport-to-grain pipeline for signals. All three transports implement it: **InProcess** (direct grain invocation), **SignalR** (`HubConnection.SendAsync` instead of `InvokeAsync` — no wire-level ACK awaited), **HttpPolling** (`POST /meta-http/signal` → `202 Accepted` before execution completes). `ISessionManager.SignalEntityAsync` bridges handler → entity grain
- **`NullPayloadWriter` + `NullServerRecordContext`** — zero-allocation singletons (`Array.Empty<byte>()`, no-op writes) used during signal dispatch. `ServerMetaContext.SignalMode` toggles `Writer` to the null sink so `[ServerMetaService]` bridge Recorders called from inside a signal method body write into /dev/null — real side-effects (HTTP calls, Orleans grain hops) still happen, recording is silently discarded since there is no replay payload to feed back
- **`[OneWay]` on `IEntityGrain.HandleSignalAsync`** — Orleans is told the call is truly one-way; SessionManager grain does not wait for an ACK from the entity grain after handing off the signal
- **Unified `ExecutionMode` enum** — `ExecutionMode.Query` and `ExecutionMode.Signal` joined the existing modes (`Local`/`Optimistic`/`Server`/`CrossOptimistic`/`ServerPatch`/`ServerReplace`). Both Query and Signal change method signature and lifecycle (Query must return a value; Signal must be `void` and never awaits) and cannot coexist with other modes on the same method. Making them first-class enum members eliminates the former bool-flag clash-detection (`Query = true` + `Signal = true` was a `#error`; with the enum it is not expressible). See **Deprecated** below for the migration path from the legacy bool flags

### Changed

- **Runtime override is locked for Query and Signal.** `IExecutionModeProvider.GetMode(...)` short-circuits when the method's declared mode is `Query` or `Signal` — overrides map entries are ignored. `ExecutionModeProvider.SetMode` / `SetServiceMode` additionally throw `ArgumentException` if asked to apply a `Query`/`Signal` override, since these are structural traits that exist only at code-generation time, not routing strategies. Overriding into or out of them would be a silent no-op; the throw makes the misuse explicit
- Signal signature is validated at compile time via `#error` in the generated ApiClient when misused: non-`void` return type, combined with `Mode = ExecutionMode.Query` (same-field impossible; cross-mode collision still checked), explicit non-default `Mode = ...`, or `Sync = ...` each produce a named diagnostic
- `SignalCallRequest` DTO added alongside `RpcCallRequest` / `QueryCallRequest` — wire shape: `EntityId + ServiceName + MethodName + Payload` (no RequestId, no RandomScrollDelta, no response counterpart)

### Deprecated

- **`MetaMethodAttribute.Query` (bool)** and **`MetaMethodAttribute.Signal` (bool)** — marked `[Obsolete]`. Use `Mode = ExecutionMode.Query` or `Mode = ExecutionMode.Signal` respectively. The generator accepts either form for backward compatibility; setting both the legacy bool AND a conflicting explicit `Mode` on the same method produces a `#error` diagnostic. The legacy bool properties will be removed in a future major version

### Migration

- **From `[MetaMethod(Query = true)]`** → `[MetaMethod(Mode = ExecutionMode.Query)]`. Behavior is identical
- **From `[MetaMethod(Signal = true)]`** → `[MetaMethod(Mode = ExecutionMode.Signal)]`. Behavior is identical
- No runtime changes required for consumers; any existing source that uses the bool flags continues to compile with a `CS0618` warning until migrated
- Consumers of `ExecutionModeProvider.SetMode` must not pass `ExecutionMode.Query` or `ExecutionMode.Signal` — the method now throws `ArgumentException`. If you previously had code that tried to apply such an override, it was a silent no-op; remove the call

### Known limitations / TODO

- Compile-time syntactic check for **state mutations inside signal method bodies** is deferred. The runtime contract is "signal methods must not mutate state" — today this is documented but not enforced by the generator (convention-only, same as Query). Planned for a follow-up release as a Roslyn walker over the impl method body
- **Cross-entity calls** from inside a signal body throw `NotSupportedException` (via `NullServerRecordContext.CallEntityAsync`). If you need to chain into another entity, use a regular `Mode = Server` method instead

## [0.11.0] - 2026-04-17

### Added

- **Synchronous client API for Optimistic methods** — new `[MetaMethod(Sync = SyncApi.Generate)]` opt-in generates a sibling `{Method}Sync` overload on the generated `ApiClient` alongside `{Method}Async`. The sync overload returns `T` (or `void`) directly, completes the local mutation in the calling frame, and fires the server round-trip in the background via `ContinueWith`. Target use case: DOTS / main-thread game loops where a profile mutation must be visible in the *very next frame* with no `await` boundary in between
- **`SyncApi` enum** — `None` (default, async only), `Generate` (emit both async and sync overloads), `OnlySync` (emit only the sync overload; per-mode private dispatchers are omitted — the service is effectively locked to Optimistic/Local)
- **`SyncPolicy` enum** — controls runtime behavior when `IExecutionModeProvider` has overridden the effective mode away from Optimistic/Local (e.g. a downloaded config promoted the method to `Server`). `Throw` (default, raises `InvalidOperationException`), `Warn` (logs via `MetaLog.Warning` + `IDesyncDiagnostics.OnSyncPolicyViolation` and executes locally anyway), `Silent` (executes locally, diagnostics callback only)
- **`IDesyncDiagnostics.OnSyncPolicyViolation(serviceName, methodName, effectiveMode)`** — new default-implemented hook fired when `SyncPolicy.Warn` or `Silent` swallows a runtime mode override
- **`[NamedRandom]` — independent deterministic random streams per state** — `[NamedRandom("Combat")]` on a `[SharedState]` class declares a separately-seeded `IMetaRandom` stream; the generator emits a typed `{Name}Random` property on every service `Context` partial for that state. Lets `Combat`, `Loot`, `MapGen` advance independently so adding a wall-placement call does not shift the loot roll. Semantics mirror `Context.Random` (same algorithm and seed on both sides). Optional `Seed = "literal"` pins the stream to a fixed seed across entities
- **`NamedRandomAttribute`** — `AttributeUsage = Class, AllowMultiple = true`. Positional: the index into the generated `Context.NamedRandoms` list follows attribute declaration order on the state. Reordering / adding / removing attributes reseeds the affected slots from the derived seed — acceptable because the value being lost is random state
- **Per-index scroll-delta desync detection** — `RpcResponse.NamedRandomScrollDeltas` and `EntityBroadcast.NamedRandomScrollDeltas` carry a `long[]?` (null when nothing advanced). Client compares per-index and fires `OnRandomDesync` with method name suffixed `[NamedRandom:{i}]`. On `ServerPatch` / `ServerReplace` / broadcast catch-up, client calls `Skip(delta)` per-index to stay in sync
- **`EntityGrainState.NamedRandomsBytes` (Id 7)** — packed positional `MetaRandom[]` persisted alongside `ServerRandomBytes` / `OptimisticRandomBytes`. Transmitted on subscribe via new `NamedRandomsBytes` field on `SubscribeResponse`, `ConnectResponse`, `ResubscribedEntityInfo`, `EntitySnapshot`

### Changed

- `[MetaMethod(Sync = ...)]` with `Mode` other than `Optimistic`/`Local` produces a `#error` in the generated `ApiClient.g.cs` — Roslyn surfaces it as a compile error naming the method
- `[MetaMethod(Sync = ...)]` on a service method whose return type is `Task`/`Task<T>` produces a `#error` — sync generation requires a non-async signature because the local body cannot legitimately `await` and still complete in-frame

### Fixed

- **`IDesyncDiagnostics.OnRandomDesync` could fire false positives when two or more Optimistic methods that advance `Context.Random` (or a `[NamedRandom]` stream) were issued in close succession on the same `ApiClient`**. The generated Optimistic path captured `scrollIdBefore` before local exec but computed `localScrollDelta = _optimisticRandom.ScrollId - scrollIdBefore` **inside** the fire-and-forget `ContinueWith` — by the time that continuation ran, subsequent calls on the same client may have already advanced the shared `_optimisticRandom.ScrollId`, yielding a phantom local delta that didn't match the server's per-call delta. Generator now snapshots `localScrollDelta` (and `localNamedScrollDeltas` for named streams) synchronously right after local exec, so the continuation compares stable captured values against the server response. Affects `{Method}Async_Optimistic`, `{Method}Sync_Optimistic`, and `{Method}Async_CrossOptimistic` paths. No runtime correctness impact — the random state and replay were always consistent; only the diagnostic callback was noisy

### Migration

- No migration required. `Sync` defaults to `SyncApi.None`; existing services continue to generate only the async API, unchanged

### Known limitations / TODO

- On `SyncPolicy.Warn`/`Silent`, the sync body still runs locally even when the effective mode has been overridden to `Server`/`ServerPatch`/`ServerReplace`. A future opt-in may route such calls through a real server round-trip (fire-and-discard local result) for callers that prefer correctness over immediacy when config promotes the method — see `TODO(sync-mode-override)` in `SimplifiedApiClientGenerator.cs`

## [0.10.2] - 2026-04-15

### Fixed

- **`ServerMetaConfiguration.g.cs` referenced `PatchSchema` classes without namespace qualification**, causing `CS0103: The name '{State}PatchSchema' does not exist in the current context` in server projects whose namespace differs from the state type's namespace. Generator now emits fully-qualified `{StateFullName}PatchSchema.Instance` for both `byState` and `byService` registry entries

## [0.10.1] - 2026-04-14

### Added

- **Device reset endpoint** — `POST /meta/auth/reset-device` (`[Authorize]`) force-unlinks a `deviceId` from the current player. After reset, the next login with that device creates a new player profile. Unlike `/unlink`, this works even when the device is the player's only auth key
- **`IAuthGrain.ForceUnlinkAsync()`** — unconditional unlink that clears the auth key→PlayerId mapping and removes the key from the player's `AuthIndexGrain`, without the "last key" safety check
- **`MetaAuth.ResetDeviceAsync()`** — client-side helper. Calls the reset endpoint with the current JWT, optionally clears `ITokenStorage` on success. Works across all platforms (Unity via `UnityMetaAuth`, .NET via `HttpMetaAuthProvider`, local via `LocalMetaAuthProvider`)
- **`IMetaAuthProvider.ResetDeviceAsync()`** — new interface method implemented by all built-in providers

## [0.10.0] - 2026-04-13

### Added

- **Client-side connection health monitoring** — new `IConnectionHealthListener` interface and `ConnectionHealthOptions` notify the game when pending RPC requests exceed configurable timeout thresholds. Two stages: `Slow` (default 1s, show spinner) and `Unresponsive` (default 5s, show modal dialog). Wired via `MetaClientOptions.ConnectionHealth`. Callbacks fire on the game-loop thread from `ProcessPendingBroadcasts()`
- **Client-side auto-retry for lost requests** — `ClientDispatcher` automatically resends all pending requests every `ConnectionHealthOptions.RetryIntervalMs` (default 2s) when the oldest pending request exceeds `SoftTimeoutMs`. This is the primary recovery mechanism for packet loss — fully client-side, no server dependency
- **`MetaClient.ResumeSessionAsync()`** — attempts to restore the current session (same `sessionId`, missed packet recovery) without restarting. Use for "try again" after connection issues. Falls back to `RestartSessionAsync()` if resume fails
- **`ClientDispatcher.LastCompletedRequestId`** — tracks the last request ID that received a real entity response, useful for UI diagnostics (sent vs confirmed)
- **`ClientDispatcher.DiagnosticsLog`** — optional `Action<string>` delegate for request lifecycle tracing. When set, logs all SEND/RECV/CONFIRMED/TRANSPORT_ERROR/AUTO_RETRY/STALL/RESEND events with timestamps. Write to file for post-mortem analysis
- **`DebugConnectionWrapper`** — wraps any `IConnection` to simulate network problems for testing. Configurable added latency (`MinLatencyMs`/`MaxLatencyMs`), packet loss (`PacketLossPercent`), and manual disconnect (`SimulateDisconnect()`/`SimulateTemporaryDisconnectAsync()`). Lives in `Runtime/Core/Transport/`, available to all clients (Unity, Godot, console)
- **`PacketLossMode` enum** — `ConnectionDrop` (full disconnect, realistic for SignalR/TCP) vs `RequestHang` (individual request fails with `HttpRequestException`, realistic for HTTP polling). Set via `DebugConnectionSettings.LossMode`
- **Transport selection in Expedition Unity example** — startup panel lets user choose SignalR or HTTP Polling transport. HTTP polling auto-enables `EnforceRpcOrder` and sets `PacketLossMode.RequestHang`
- **Connection health UI in Expedition example** — red overlay with "Reconnect" button, modal blocker when `Unresponsive`. Request tracking strip shows `Sent: #N  Confirmed: #M  Pending: K`
- **Debug network panel in Expedition example** — Sim ON/OFF, Drop, Metro 3s (temporary disconnect with real server-side session recovery), Latency +/-, Loss +/- controls. Editor/Development builds only

### Changed

- **`ProcessPendingBroadcasts()` runs `CheckConnectionHealth()` first** — health checks and auto-retry now execute every frame regardless of broadcast suppression (`_broadcastSuppressCount`). Previously, pending optimistic RPCs blocked health checks entirely
- **Server-side stall notifications are now lazy** — `SessionManagerGrain` no longer creates periodic grain timers for stall detection. Instead, stall diagnostics are pushed on the next incoming request (if a gap exists) and logged on grain deactivation. Eliminates timer overhead for HTTP polling games that regularly trigger brief out-of-order arrival
- **HTTP polling clients deliver `StallNotification` broadcasts** — poll loop filter in `UnityHttpConnection` and `HttpPollingConnection` now passes through responses with `StallNotification != null` even when `Operations.Count == 0`. Previously, stall notifications were silently dropped as "empty broadcasts"
- **Expedition server enables `EnforceRpcOrder`** — required for HTTP polling transport where wire-level FIFO is not guaranteed. Safe for SignalR (one extra int comparison per in-order call)
- **Expedition server registers HTTP polling endpoint** — `app.MapMetaHttpPolling("/meta-http")` with `HttpPollingConnectionManager` in DI

### Fixed

- **HTTP poll loop dropped `StallNotification` broadcasts** — `UnityHttpConnection.RunPollLoop` and `HttpPollingConnection` filtered broadcasts with `Operations.Count > 0`, which excluded `StallNotification` (out-of-band, zero ops). Server-side stall detection worked but client never received the notifications. Fixed by adding `|| broadcast.StallNotification != null` to the filter
- **`CheckConnectionHealth` never ran during broadcast suppression** — when an optimistic RPC was awaiting replay (`_broadcastSuppressCount > 0`), `ProcessPendingBroadcasts()` returned early before reaching `CheckConnectionHealth()`. Auto-retry and health status updates stopped entirely. Moved health check to run first, before the suppression guard
- **Server stall timer never re-notified after partial drain** — when `EnforceRpcOrder` drained some stashed requests but a gap remained (e.g., #5,#6,#7 drained but #8 still missing), `_lastStallStage` stayed at `TimeoutPending` and the tick callback skipped notifications for the new gap. Replaced timer with lazy diagnostics on next request arrival

## [0.9.4] - 2026-04-11

### Changed

- **`MetaLoginResult` moved from `SharedMeta.Client` to `SharedMeta.Core.Auth` namespace.** The type itself and all its members are unchanged — only its namespace moved. In Unity (single `SharedMeta.Runtime` asmdef) the move is transparent. In the .NET NuGet build (`SharedMeta.Core` + `SharedMeta.Client` as separate assemblies) this fixes a circular reference that was introduced in 0.9.3: `IMetaAuthProvider` / `HttpMetaAuthProvider` in `SharedMeta.Core` could not legally reference `SharedMeta.Client.MetaLoginResult`, so 0.9.3 failed to build on the NuGet side

### Migration

- Code that uses `MetaLoginResult` **unqualified** (via `using SharedMeta.Client;` alone) must **add `using SharedMeta.Core.Auth;`**. Fully qualified references (`SharedMeta.Client.MetaLoginResult`) must be rewritten to `SharedMeta.Core.Auth.MetaLoginResult`. All first-party code in this repo has been updated — the grep for migration is `rg "MetaLoginResult" --type cs`

## [0.9.3] - 2026-04-11

### Added

- **`ICrossEntityResolver.UpdateCachedState(entityId, newState)`** — new interface method that lets generated `ApiClient` code push a fresh state reference into the resolver after `ServerReplace` mode replaces the local `_state`. Implementations should update whatever backing cache maps `entityId → state`. See the fix under **Fixed** below for context
- **`IMetaAuthProvider` interface** — unified extension point for replacing the default HTTP auth flow. Implement `LoginAsync` / `LoginWithPlatformAsync` / `LinkAsync` / `UnlinkAsync` and assign the instance to `MetaAuth.Provider` to route all auth calls through a custom transport (Unity, local backend, Firebase, PlayFab, etc.)
- **`HttpMetaAuthProvider`** — default `IMetaAuthProvider` implementation using `HttpClient`. Used automatically on non-Unity .NET targets when no custom provider is set
- **`MetaAuth.Provider` property** — takes precedence over the legacy Func-based hooks and the built-in HttpClient fallback

### Changed

- **`MetaAuth` priority order**: `Provider` → legacy `LoginFunc`/`PlatformLoginFunc`/`AuthActionFunc`/`UnlinkFunc` → default `HttpMetaAuthProvider` (non-Unity only). Existing `UnityMetaAuth.Register()` callers continue to work unchanged via the legacy-Func fallback
- Legacy `LoginFunc` / `PlatformLoginFunc` / `AuthActionFunc` / `UnlinkFunc` properties documented as legacy — prefer `MetaAuth.Provider` for new code

### Fixed

- **`Client.GetState<T>()` returned stale state after `ServerReplace` mode** — when a `[MetaMethod(Mode = ServerReplace)]` call completed, the generated `ApiClient` replaced its private `_state` field with the server-provided snapshot, but `MetaServiceResolver.EntityConnection.State` still pointed at the original subscribe-time instance. Any code reading via `Client.GetState<T>()` (including UI render paths and cross-entity `GetEntityState` calls from other services) saw the stale state, while `ApiClient.State` saw the fresh one. Fixed by adding `ICrossEntityResolver.UpdateCachedState(entityId, newState)` — the generated ApiClient now pushes the fresh reference into the resolver whenever `_state` is replaced (both in direct RPC responses and in broadcast `StateBytes` / trigger `StateBytes` paths). The resolver's cached `EntityConnection.State` stays in sync, and all read paths see the same live reference

## [0.9.2] - 2026-04-10

### Added

- **`Context.SaveStateAsync()`** — force-persist entity state mid-method for pseudo-transactional patterns. On server: persists state + random bytes to Orleans storage immediately. On client: no-op. Enables safe cross-entity resource transfer where state must be checkpointed before sending acknowledgements

## [0.9.1] - 2026-04-09

### Added

- **Natural property assignment for sub-wrappable fields** — generated `{State}PatchWrapper` now emits a setter alongside the getter for nested-object properties (`Profile`, `Stats`, etc.). Writing `state.RequiredProfile = new Profile { ... }` works directly through the implicit operator instead of requiring the `SetRequiredProfile(...)` helper. Assign-then-mutate in the same call (`state.RequiredProfile = new Profile { ... }; state.RequiredProfile.Level += 5`) is fully supported — the applier unpacks the Value snapshot first, then layers the subsequent field mutations on top
- `PatchNode.MarkChildFullReplace(fieldId, packed)` — convenience method that clears collection state and records a `FullReplace` structural op in one call, used by generated list-field setters
- 411-test `SharedMeta.PatchFuzzTests` project — standalone patch roundtrip suite (no Orleans, no network) covering scalars, sub-objects, nullable transitions, all scalar list ops, element-sub-wrappable list ops with nested Equipment/SkillIds/Tags, dict/hashset, reassign-then-mutate across every collection type, edge cases, and 70 randomized fuzz seeds

### Fixed

- **List field reassignment drops subsequent mutations** — generated list-field setters (`state.Heroes = newList`) wrote a terminal `Value` on the patch node; any `Add`/`Set`/`Insert` in the same call appended structural ops to the same node, but the receiver's early-return on `Value` silently dropped them. Setter now records a `FullReplace` structural op instead, keeping the invariant "list nodes never carry terminal Value". Subsequent mutations chain in submission order
- **`CollectionPatchApplier` early return on Value** — when a collection node had both `Value` and `StructuralOps` (which could happen with legacy patches or edge cases), the applier returned after unpacking Value without processing the ops. Now applies Value first, then continues with structural ops and element children
- **`PatchTextRenderer` diff hides divergent collection fields** — the skip condition `both terminals equal → skip` didn't check for `StructuralOps` or `Children` layered on top of the matching Value. Fields with identical Value snapshots but divergent ops were silently omitted from desync reports. Now requires empty Children and StructuralOps on both sides to skip
- **SubWrappable applier doesn't handle Value+Children** — `SetX(newObj)` followed by `state.X.Field = Y` in the same call produced a node with both Value and Children; the generated applier used `if/else` (terminal vs recurse). Changed to sequential: unpack Value first, then recurse into Children if present

## [0.9.0] - 2026-04-08

### Added — granular list patches

- **Element-sub-wrappable lists** — `[MetaServiceImpl(DeepDesync = true)]` services can now define state with `List<T>` where `T` itself has `[MemoryPackOrder]`/`[Id]`/`[Key]` properties. The generator emits a specialized `{Element}PatchableList` nested class that hands out per-element `{Element}PatchWrapper` instances bound to per-element subtree nodes in the patch tree. Mutations like `state.Heroes[5].Exp += 100` now flow into `Heroes/[5]/Exp` instead of dumping the whole list. Two-level nesting works end-to-end (`state.Heroes[i].Equipment.Add(item)`)
- **Compile-time tracking guard via type system** — every generated `{State}PatchWrapper` exposes a one-way `static implicit operator {Wrapper}({State}?)` that produces an untracked-proxy wrapper from raw state. Combined with the absence of any reverse operator, the C# type system enforces that helper methods exposing collection elements **must** be typed as `{Element}PatchWrapper`. Returning raw `{Element}` from a helper compiles fine in the regular service class but fails the generated `_PatchTracked` copy with a clear `CS0029` error pointing at the offending line. Silent loss of patch tracking is now a compile error
- **Granular structural ops for `List<T>`** — `Add`/`Insert`/`RemoveAt`/`Remove`/`Clear`/`Set` are recorded as individual `PatchListOp` entries on the collection node's new `StructuralOps` list, not as full snapshots. Same applies to scalar lists (`List<byte> Cells`, `List<int>`, etc.) — they now use the same op-based representation. `Sort`/`Reverse`/`AddRange`/`InsertRange`/`RemoveRange`/`RemoveAll` fall back to a `FullReplace` op
- **Index shifting for sub-wrappable element children** — when `Insert` or `RemoveAt` reshape a list that has pending element-subtree mutations, the sender automatically shifts the affected child indices via `PatchNode.ShiftElementChildren`. The receiver applies structural ops in order and looks up element children at their canonical post-op indices, so mixed structural+element mutations in one call (e.g. `MixedShift`: `hero.Exp += 500; heroes.RemoveAt(otherIdx);`) work correctly
- `PatchListOp` / `PatchListOpKind` types in `SharedMeta.Core.Patch` (`Insert`, `RemoveAt`, `Set`, `Clear`, `FullReplace`)
- `CollectionPatchApplier.Apply<T>(...)` runtime helper used by generated `{State}PatchApplier` for collection fields. Handles all three apply paths (terminal full-replace, structural ops, element subtrees) in one call
- `PatchTextRenderer` updated for collection nodes — renders `ops`/`elements` sections separately so diagnostic JSON shows the actual structural ops alongside per-element changes
- 10 `ElementSubWrappableTests` + new `PartyState`/`Hero`/`Item` test surface in `SharedMeta.Test.Meta1` covering AddHero, AwardExp via wrapper helper, BatchUpdate (two element subtrees), Insert/RemoveAt/Set/Clear ops, two-level `AddItemToHero`, two-level element mutation `UpgradeItem`, and the mixed-shift case

### Changed — wire format break

- **`PatchNode` wire format extended**: new `PatchChildKind Kind` field (`Field` | `ElementByIndex`), `FieldId` widened from `int` to `long`, new `StructuralOps: List<PatchListOp>?` field. Patches between 0.8.0 and 0.9.0 are not interoperable. Both client and server must upgrade together
- `IPatchSchema.GetFieldName` / `DecodeLeaf` / `GetNestedSchema` now take `long fieldId` (was `int`)
- `IPatchSchemaRegistry` and generated `{State}PatchSchema` updated to match
- `PatchNodeDiffer` keys child entries by `(Kind, FieldId)` so element children and field children no longer collide on the same dictionary key
- Generated `{State}PatchSchema` for state types containing element-sub-wrappable list fields now also emits the element type's schema as a sibling class, and `GetNestedSchema` resolves the collection field id to that element schema so the renderer can descend into element subtrees

### Fixed

- **Nullable type dedupe in `PatchSchemaGenerator`** — `Card?` and `Card` referenced from different parents previously emitted two competing `CardPatchSchema` classes in the same nested namespace. Now nullable annotations are stripped during sub-type collection, and the dedupe set is shared across all recursion levels

## [0.8.0] - 2026-04-08

### Added

- **Server-side RPC reordering** — `SessionManagerGrain` now optionally guarantees that RPC calls reach entity grains in monotonically increasing `RequestId` order, regardless of the threadpool / transport delivery order. New `SessionManagerOptions.EnforceRpcOrder` (default `false`) opts the gate in. The session manager parks out-of-order calls in a fixed-capacity ring buffer (`SessionManagerOptions.StashCapacity`, default 256), drains them in order when the missing predecessor arrives, and bundles all results into one `SessionResponse`. The client side requires no changes — `ClientDispatcher` already matches operations to pending TCS by `RequestId`. Required defense-in-depth for transports that don't preserve submission order at the wire level (HTTP polling, custom UDP, any pipeline with intermediate `Task.Run`); SignalR over a single hub connection works fine without it
- `RpcOrderingBuffer<T>` — generic, allocation-free ring buffer with `Classify` / `TryStash` / `TryDequeueNext` / `MarkDispatchedInOrder` / `Reset` API. Lives in `SharedMeta.Server.Core.Session` and is the only ordering primitive `SessionManagerGrain` knows about. 13 focused unit tests cover overflow, head wraparound, duplicate / stale handling, and reset
- **Session health stall notifications** — when an RPC ordering gap stays open beyond `SessionManagerOptions.SoftStallNotifyTimeout` (default 500 ms), the server pushes a `StallNotification` through the existing observer channel as a new `SessionResponse.StallNotification` field (with empty `Operations`). At `HardStallNotifyTimeout` (default 10 s) it pushes a second notification with `StallStage.TimeoutPending`. When the gap closes a `Recovered` notification follows. The hard upper bound is `MaxStallDuration` (default 5 minutes), after which the session is terminated and the client must reconnect
- `ISessionHealthListener` (in `SharedMeta.Core.Diagnostics`) — client-side interface with `OnSessionStalled(StallNotification)` and `OnSessionRecovered(StallNotification)`. Wired through `MetaClientOptions.SessionHealth`. `ClientDispatcher.ProcessServerResponse` short-circuits stall-only batches into the listener without touching the broadcast buffer or pending requests
- `SessionManagerOptions` — new DI-configurable options class controlling reordering, stall thresholds, stash capacity, duplicate-stash log level, and the stall timer tick interval
- Stash duplicate logging level (`SessionManagerOptions.DuplicateStashLogLevel`) — `Debug` / `Information` / `Warning` / `None`
- 4 new `SessionOrderingTests` — direct `ISessionManager` integration tests for in-order drain, stalled→recovered notification cycle, stash overflow → terminate session, and full stall stage progression (`Stalled` → `TimeoutPending` → `Recovered`)
- 1 new `DeepDesyncTests.ConcurrentDeterministicCalls_NoPatchDesync_StressGate` — fires 50 sequential Optimistic RPCs through a real client to verify the reordering gate prevents the threadpool-induced reordering that previously caused phantom patch desyncs

### Fixed

- **Concurrent Optimistic RPCs no longer trigger phantom patch desyncs** — when a client made several Optimistic RPCs in quick succession (`await api.AddAsync(10); await api.AddAsync(20);`), the threadpool could deliver them to the entity grain in the wrong order, causing the deep-desync CRC comparison to fail even though the local execution was correct. Fixed at the architectural level by adding the optional server-side RPC reordering gate described above. Production transports with native FIFO guarantees (single SignalR hub connection) are unaffected; HTTP polling and similar transports must opt in via `SessionManagerOptions.EnforceRpcOrder = true`

## [0.7.0] - 2026-04-04

### Added
- **Deep desync detection** — `[MetaServiceImpl(DeepDesync = true)]` enables field-level state mutation tracking. Generator produces a `_PatchTracked` service copy where `State` routes through `PatchWrapper`, recording all mutations into a PatchNode tree. Server computes FNV-1a CRC after each call; client compares local CRC. Catches state divergence even when return values match
- `PatchTrackedClassGenerator` — copies full service class via Roslyn SyntaxTree with `State` → `PatchWrapper` substitution
- `PatchCrc` — FNV-1a hash for patch comparison
- `PatchNodeDiffer` — field-by-field diff of two PatchNode trees
- `IPatchWrapper` interface, `DeepDesyncReport`, `IDesyncReportSink`
- `IDesyncDiagnostics.OnPatchDesync` — fires on patch CRC mismatch
- `RpcResponse.DeepDesyncCrc` — server → client CRC field
- `EntityGrainOptions.DeepDesyncEnabled` — global runtime override (null = per-service, true = force on, false = force off)
- `PatchableList<T>`, `PatchableDictionary<K,V>`, `PatchableHashSet<T>` — full API parity with base collections + implicit conversion
- **Debug API** — `MetaClient.SetDeepDesyncAsync()` toggles deep desync per-session from client. `MetaTransportOptions.AllowDebugApi` gates on server (default off)
- **Server-side desync logging for all mismatch kinds** — Result mismatches (Server execution mode) and Random scroll mismatches (Optimistic / CrossOptimistic modes) now also flow to the server through `SendDesyncReportAsync`. Gated by the same `MetaTransportOptions.DesyncReportingEnabled` option as patch reports. New `DesyncMismatchKind` flags enum (Patch | Result | Random); `DesyncReportRequest` and `DeepDesyncReport` carry the kind plus per-kind payload (server/client result bytes or scroll deltas). No server-side cache is needed for Result/Random — both values are sent inside the request
- **Patch schema + JSON renderer for desync diagnostics** — `IPatchSchema` interface generated alongside each `PatchWrapper` (`{State}PatchSchema.g.cs`) maps field ids to property names and decoder types. `PatchTextRenderer.ToJson` visualizes a single patch and `PatchTextRenderer.DiffToJson` produces a side-by-side `{ "server": ..., "client": ... }` JSON of two diverged patches. `IPatchSchemaRegistry` is registered automatically by `ConfigureMeta()` and looked up by service name in `MetaConnectionHandler.SendDesyncReportAsync`. Zero overhead in normal RPC flow — schemas are only consulted when a desync report is being formatted. Falls back to hex if no registry is wired up
- Expedition example: `GenerateNewMapBroken` is now mostly deterministic — it generates the full map via `Context.Random` and then corrupts only 5–15 cells with `System.Random`, so the patch diff JSON shows a small focused divergence instead of two completely different maps
- Expedition example: `GenerateNewMapBroken()` with `System.Random`, 3-button generation UI, server `--desync` flag, client-side toggle button

### Fixed
- `ServerMetaConfigurationGenerator`: assembly scan no longer skips user assemblies with `SharedMeta` prefix
- Test infrastructure: `Test.Server` uses project reference + fully generated server configuration
- **Deep desync runtime toggle now actually works** — `[MetaServiceImpl(DeepDesync = true)]` previously hardcoded `provider.DeepDesyncEnabled = true` in the generated factory, so the per-session `SetDebugOptions` toggle and `EntityGrainOptions.DeepDesyncEnabled = false` were ignored (server always computed CRCs). The compile-time flag now only generates the supporting infrastructure (PatchTracked service copy, PatchSchema). Runtime activation is fully opt-in via `EntityGrainOptions.DeepDesyncEnabled` (global) or client-side `SetDebugOptions(true)` (per session)

## [0.6.0] - 2026-04-03

### Added
- **Platform authentication** — `IExternalAuthValidator` interface for pluggable platform token validation. Server validates tokens via platform APIs, returns stable platform user ID. Three validator packages:
  - `CoreGame.SharedMeta.Auth.Google` — Google Play Games (server auth code → OAuth2 token exchange)
  - `CoreGame.SharedMeta.Auth.Apple` — Sign in with Apple (JWT identity token → JWKS verification)
  - `CoreGame.SharedMeta.Auth.Steam` — Steam (session ticket → Steam Web API validation)
- **Account linking** — `POST /meta/auth/link` [Authorize] associates a platform with the current player. `POST /meta/auth/unlink` [Authorize] removes an auth key (device or platform). Safety: cannot unlink the last key. Conflict detection: link fails if platform already bound to a different player
- **Platform login** — `POST /meta/auth/login-platform` authenticates via platform token without device ID. Same flow as device login but keyed on `{platform}:{platformUserId}`
- `GET /meta/auth/keys` [Authorize] — list all auth keys linked to the current player
- `IAuthIndexGrain` — per-player index of linked auth keys (device IDs + platform keys)
- `AuthGrain.LinkAsync`, `UnlinkAsync`, `GetPlayerIdAsync` — grain-level link/unlink operations
- Client: `MetaAuth.LoginWithPlatformAsync`, `MetaAuth.LinkAccountAsync`, `MetaAuth.UnlinkAsync` — cross-platform client methods (Unity + .NET)
- DI extensions: `AddMetaAuthGoogle()`, `AddMetaAuthApple()`, `AddMetaAuthSteam()`
- Integration tests: 12 auth tests covering device login, platform login, link, unlink, conflict detection, index tracking, full migration flow

## [0.5.2] - 2026-03-28

### Fixed
- BestHTTP transport asmdef: `HAS_BESTHTTP` now auto-defined via `versionDefines` when `com.tivadar.besthttp` package is installed — no longer requires manual scripting define or Wizard re-generation

## [0.5.1] - 2026-03-26

### Fixed
- Generator: Query methods (`[MetaMethod(Query = true)]`) no longer emit unused `On{Method}_Replayed` events in API client
- Unity transport: `QueryCallAsync` implemented in `BestHttpSignalRConnection`, `BestHttpPollingConnection`, `SignalRConnection`, and `UnityHttpConnection`

### Added
- Query methods available in `ApiClient` as local-only calls — when entity is already subscribed, `ApiClient.IsActive()` executes synchronously on client state without network call; `QueryApi` remains for unsubscribed entities

### Changed
- Expedition example: `ResumeOrStartExpedition` replaced with client-side Query flow — checks expedition status via `QueryApi.IsActiveAsync()` before subscribing; new expedition offers generation mode choice (ServerReplace vs Optimistic)

## [0.5.0] - 2026-03-22

### Added
- **Query Calls** — call any entity method without subscribing. Mark methods with `[MetaMethod(Query = true)]` for read-only access, add `OpenAccess = true` to bypass EntityAccessPolicy. Generated `{Service}QueryApi` class provides typed query methods bound to an entityId. Routes through `SessionManager.QueryEntityAsync` for consistent request flow. No state sync, no broadcasts, no persistence.
- `QueryCallRequest` / `QueryCallResponse` — new transport packets for query calls (SignalR, HttpPolling, InProcess)
- `QueryClientGenerator` — source generator for `{Service}QueryApi` client classes
- **`ExecutionMode.ServerReplace`** — new execution mode where server executes the method and sends full serialized state to the client. Client replaces state wholesale instead of replaying or patching. Efficient when state is fully regenerated (e.g., map generation) and full state is smaller than a patch diff. Broadcasts carry full state to all subscribers.
- **`Context.GetState<T>(entityId)`** — read-only cross-entity state access from shared code. System-level method on `MetaContext`, no explicit dependency injection required. Server calls target grain via `[AlwaysInterleave]` method (deadlock-safe), records bytes for deterministic client replay. Returns `null` if entity type is unknown.
- `IEntityGrainBase.GetEntityStateAsync()` — `[AlwaysInterleave]` grain method for read-only state serialization (no sequence increment, no broadcasts)
- `RpcResponse.StateBytes` / `EntityBroadcast.StateBytes` — full state delivery through the transport pipeline
- Integration tests for ServerReplace (3 tests) and GetState (3 tests)
- Documentation: ServerReplace mode section and GetState section in GUIDE.md

## [0.4.5] - 2026-03-15

### Fixed
- `EnsureSessionConnected` — guard now uses `IsSessionConnected` (checks `PlayerId.Length > 0`) instead of null check, preventing `ArgumentException` when Orleans receives empty string as grain key
- **SignalR connection stability** — removed `IsDevelopment()` guard on server-side SignalR timeouts; `ClientTimeoutInterval` and `KeepAliveInterval` now apply in all environments (Server Runner launches in Production mode by default, causing 30-second disconnects)

### Added
- **BestHTTP SignalR reconnect and keep-alive** — `BestHttpSignalRConnectionOptions` gains `PingInterval` (default 15s), `ReconnectDelays`, and `MaxReconnectAttempts`; adapter now configures `HubOptions.PingInterval` and `DefaultRetryPolicy` for automatic reconnect
- **Server Runner improvements** — explicit light text color in dark theme for readability; Copy button copies visible (filtered) log to clipboard
- **Documentation** — Quick Start (5 Minutes) section at the top of GUIDE.md; Expedition Unity client example (section 25); Common Pitfalls section (static state, non-deterministic collections, DateTime.Now, missing `partial`); Asset Store publication data

## [0.4.3] - 2026-03-15

### Added
- **Service error state** — generated API clients catch exceptions during shared method execution at the framework level:
  - `HasError` / `ErrorException` — check if the service is in error state
  - `OnServiceError` event — fires with `(serviceName, exception)` on any service method failure
  - `ClearError()` — manually clear error state to resume normal operation
  - `ServiceErrorStateException` — thrown when calling methods on an error-state service
  - Errors auto-logged via `MetaLog.Error` before re-throwing
  - Error state auto-cleared on reconnect (`RefreshState`)

## [0.4.2] - 2026-03-14

### Fixed
- CrossOptimistic cross-entity calls: `LocalEntityCaller` now propagates entity `Config` to the `CrossOptimisticMetaContext`, fixing `NullReferenceException` when cross-entity service methods access `Config` properties (e.g. energy regen, limits)

### Added
- `ICrossEntityResolver.GetEntityConfig(entityId)` — config resolution for cross-entity calls during client-side optimistic execution

## [0.4.1] - 2026-03-14

### Changed
- `PlayerPrefsTokenStorage` — keys now isolated by `Application.identifier` (bundle ID), preventing token conflicts between multiple SharedMeta projects on the same device

## [0.4.0] - 2026-03-14

### Added
- **Push-based change tracking** — `[Tracked]` attribute on private backing fields generates public properties with tracking setters
  - `ChangeTracker` — `AsyncLocal` change buffer, activated per method call, pooled for zero allocation
  - `ChangeNode` struct — flat-list tree of field changes with parent/child indices
  - `ChangeValue` — discriminated union avoiding boxing for int/long/float/double/bool/string
  - `ListPool<T>` and `ObjectPool<T>` — simple pools for change node lists and wrapper views
  - Client-only: `ChangeTracker.Current` is null on server (zero overhead)
- `ReactiveStateGenerator` — generates `TrackingProperty` enum, tracking property setters, and `Tracked{State}` static subscription classes per project
- Generated API clients now wrap method execution in `ChangeTracker.Activate()`/`FlushAndNotify()` — broadcasts, optimistic replay, and ServerPatch replay all fire tracked field subscriptions
- `OnStateMutated` event on generated API clients — fires after any state mutation (broadcast replay, subscriber event, reconnect)
- `GetEntityConfig<TConfig>(entityId)` on `MetaClient` and `IMetaServiceResolver` — access resolved server config from client code
- Push-Based Change Tracking section in GUIDE.md and SharedMeta-AI.md

### Changed
- Generated broadcast deserialization always uses `CreateReader` for correct length-prefixed format (fixes edge case with single-param broadcasts)

## [0.3.5] - 2026-03-12

### Added
- `MetaAuth` — cross-platform authentication helper with `LoginAsync` and `EnsureAuthenticatedAsync`
- `ITokenStorage` interface for persisting auth tokens across sessions
- `PlayerPrefsTokenStorage` (Unity) — `ITokenStorage` implementation using PlayerPrefs
- `CachedToken` — token data with automatic expiry validation (5-minute safety margin)
- `UnityMetaAuth` — Unity login via `UnityWebRequest`, auto-registered via `[RuntimeInitializeOnLoadMethod]`
- `SharedMeta.Auth.Client` asmdef — separate assembly for Unity-dependent auth code (`noEngineReferences: false`)
- Project Wizard: generated client uses `MetaAuth.EnsureAuthenticatedAsync` with `PlayerPrefsTokenStorage` when auth is enabled

## [0.3.4] - 2026-03-12

### Security

- SessionConnect claim resolution: now checks both `sub` and `ClaimTypes.NameIdentifier` (covers ASP.NET Identity and OIDC providers that remap standard JWT claims)
- SessionConnect no longer falls back to client-supplied PlayerId when user is authenticated but no identity claim found — returns an error instead
- `MetaTransportOptions.RequireAuthentication` — rejects anonymous connections at SessionConnect for both SignalR and HTTP Polling transports
- Project Wizard now registers `MetaTransportOptions { RequireAuthentication = true }` when auth is enabled

## [0.3.3] - 2026-03-11

### Fixed
- MetaInit version migration: all services now receive the original entity version instead of cascading updates; the entity version is set to the maximum across all services

## [0.3.2] - 2026-03-08

### Changed
- `MetaHub.SessionConnect` — now `virtual` for custom authentication/session logic in subclasses
- `MetaHub.GetOrCreateHandler()` — now `protected` (was `private`)
- `MetaHub.GetHandler()` — now `protected` (was `private`)
- `BestHttpPollingConnection.PostAsync<T>()` and `PostRawAsync()` — now `protected` (was `private`)

### Added
- `BestHttpSignalRConnection.Hub` — protected getter for the underlying BestHTTP `HubConnection` (ext-service adapters)
- `BestHttpPollingConnection.Options` — protected getter for connection options (ext-service adapters)

## [0.3.1] - 2026-03-06

### Added
- `[MetaConfig]` attribute for static game configuration
- `IMetaConfigProvider<TConfig>` — server-side versioned config provider
- `MetaConfigVersion` struct (Major.Minor) with full serialization support (MemoryPack, MessagePack, Orleans)
- `IConfigVersionResolver` — optional DI service for A/B tests and gradual config rollouts
- `IConfigDownloadUrlResolver` — generated resolver for config download URLs
- Config version pinning per entity in `EntityGrainState.ConfigVersion`
- `IMetaConfigCache` and `IMetaConfigDownloader` client-side interfaces for config caching/downloading
- `GetConfigDownloadUrlAsync` RPC for on-demand config URL resolution
- Static Game Configuration section in GUIDE.md and all user-facing docs

### Changed
- `IMetaConfigProvider.GetConfig` now takes `MetaConfigVersion` instead of `string entityId`
- `IMetaConfigProvider.Version` renamed to `CurrentVersion`
- Config download URL API changed from `(entityId, stateTypeName)` to `(stateTypeName, MetaConfigVersion)`
- `EntityGrainState` and `PersistedSubscriberInfo` now use `[MemoryPackable(GenerateType.VersionTolerant)]` for backward-compatible persistence
- Wizard generates `[MemoryPackable(GenerateType.VersionTolerant)]` for state classes
- All documentation updated: state classes should use `GenerateType.VersionTolerant` with MemoryPack
- `[MetaInit]` docs corrected: `Context.Random`, `Context.ServerRandom`, and `Config` are all available during init

## [0.3.0] - 2026-03-06

### Added
- `[MetaInit]` attribute for state initialization/migration on grain activation
- `EntityGrainState.Version` for tracking state migration version
- `_isDirty` persistence guard — grains not persisted unless players interact

### Changed
- Unified persistence: `PersistIfNeeded` in `finally` blocks across all `EntityGrain.Handle*` methods
- Removed force-persist from error catch blocks

## [0.2.0] - 2026-03-03

### Added
- Client-only NuGet transport packages for Godot / .NET clients:
  - `CoreGame.SharedMeta.Transport.SignalR.Client` — SignalR with JSON protocol (no server deps)
  - `CoreGame.SharedMeta.Transport.HttpPolling.Client` — HTTP polling with HttpClient (no server deps)
  - `CoreGame.SharedMeta.Transport.SignalR.MessagePack` — optional MessagePack protocol extension
- `SignalRConnection` `configureBuilder` callback for custom protocol configuration
- Unity BestHTTP transport adapters:
  - `BestHttpSignalRConnection` — SignalR transport via BestHTTP plugin
  - `BestHttpPollingConnection` — HTTP polling transport via BestHTTP plugin

### Fixed
- Subscriber broadcast dispatchers now call service methods to update client state (not just fire events)

### Changed
- Server-side `SharedMeta.Transport.SignalR` refactored to use `SharedMeta.Transport.SignalR.MessagePack` for protocol extensions

## [0.1.0] - 2026-03-03

### Added
- Core framework with `[MetaService]`, `[MetaMethod]`, `[MetaServiceImpl]` attributes
- Source generator for dispatchers, API clients, context injection, and service discovery
- Execution modes: Optimistic, Server, Local, CrossOptimistic, ServerPatch
- `MetaClient` — client-side connection manager with state subscription and RPC
- Deterministic random: `Context.Random` (optimistic xoshiro128**) and `Context.ServerRandom` (server-recorded)
- `ServerTimeTicks` — synchronized server time for deterministic time-based mechanics
- State patching with `PatchNode`, `PatchableList<T>`, `PatchableDictionary<K,V>`
- Cross-entity calls via `Context.CallEntityAsync`
- Triggers and subscribers for reactive event handling
- MemoryPack serializer (`SharedMeta.Serialization.MemoryPack`)
- MessagePack serializer (`SharedMeta.Serialization.MessagePack`)
- SignalR transport (`SharedMeta.Transport.SignalR`)
- HTTP polling transport (`SharedMeta.Transport.Http`)
- InProcess transport for testing
- Orleans stubs for Unity compatibility
- Unity Editor tools
