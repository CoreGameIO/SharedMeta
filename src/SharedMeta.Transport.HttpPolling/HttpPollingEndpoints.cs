using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharedMeta.Core.Transport;
using SharedMeta.Server.Core;
using SharedMeta.Server.Core.Telemetry;
using SharedMeta.Server.Core.Transport;

namespace SharedMeta.Transport.HttpPolling
{
    /// <summary>
    /// Minimal API endpoint registration for HTTP long-polling transport.
    /// All endpoints use X-Connection-Id header for connection identification.
    /// </summary>
    public static class HttpPollingEndpoints
    {
        private const string ConnectionIdHeader = "X-Connection-Id";
        private static readonly TimeSpan DefaultPollTimeout = TimeSpan.FromSeconds(30);
        private static readonly JsonSerializerOptions JsonOptions = MetaJsonContext.Default.Options;

        /// <summary>
        /// Map all HTTP polling endpoints under the given prefix.
        /// Usage: app.MapMetaHttpPolling("/meta-http");
        /// </summary>
        public static IEndpointRouteBuilder MapMetaHttpPolling(
            this IEndpointRouteBuilder endpoints,
            string prefix = "/meta")
        {
            var group = endpoints.MapGroup(prefix);

            group.MapPost("/session-connect", HandleSessionConnect);
            group.MapPost("/register-client-signature", HandleRegisterClientSignature);
            group.MapPost("/subscribe", HandleSubscribe);
            group.MapPost("/unsubscribe", HandleUnsubscribe);
            group.MapPost("/rpc", HandleRpcCall);
            group.MapPost("/query", HandleQueryCall);
            group.MapPost("/signal", HandleSignalCall);
            group.MapPost("/debug-options", HandleSetDebugOptions);
            group.MapPost("/desync-report", HandleSendDesyncReport);
            group.MapPost("/ack", HandleAcknowledge);
            group.MapPost("/poll", HandlePoll);
            group.MapPost("/config-url", HandleConfigDownloadUrl);
            group.MapPost("/config-version-resolve", HandleResolveStatelessConfigVersion);
            group.MapPost("/disconnect", HandleDisconnect);
            group.MapPost("/graceful-disconnect", HandleGracefulDisconnect);

            // Long-poll duration is the poll timeout, not server work — counted, not timed.
            group.WithMetaTransportTelemetry(endpoints.ServiceProvider,
                SharedMeta.Server.Core.Telemetry.TransportTelemetry.HttpPolling,
                skipDuration: route => route.EndsWith("/poll", StringComparison.Ordinal));

            DisconnectAllOnStopping(endpoints.ServiceProvider);

            return endpoints;
        }

        // SignalR closes its sockets when the web server stops, which is before the silo stops.
        // Polling connections are only state in the manager — without this they would be torn
        // down at container disposal, after the silo is gone, and every session-grain notify fails.
        private static void DisconnectAllOnStopping(IServiceProvider services)
        {
            var mgr = services.GetService<HttpPollingConnectionManager>();
            var lifetime = services.GetService<IHostApplicationLifetime>();
            if (mgr == null || lifetime == null) return;

            lifetime.ApplicationStopping.Register(() =>
            {
                if (!mgr.DisconnectAllAsync().Wait(ShutdownDrainTimeout))
                    services.GetService<ILoggerFactory>()?.CreateLogger(typeof(HttpPollingEndpoints))
                        .LogWarning("HTTP polling: disconnecting connections did not finish within {Timeout}", ShutdownDrainTimeout);
            });
        }

        private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(10);

        private static async Task<IResult> HandleSessionConnect(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var transportOptions = ctx.RequestServices.GetService<MetaTransportOptions>();
            var connectionId = GetConnectionId(ctx);
            if (connectionId == null)
                return Results.BadRequest("Missing X-Connection-Id header");

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.SessionConnectRequest);
            if (request == null)
                return Results.BadRequest("Invalid request body");

            // If authenticated via JWT, use PlayerId from token claims (trusted)
            var subject = GetSubject(ctx);
            if (ctx.User?.Identity?.IsAuthenticated == true)
            {
                if (string.IsNullOrEmpty(subject))
                    return AuthenticationRequired(
                        "Authentication rejected: the token has no 'sub' or NameIdentifier claim.");
                request.PlayerId = subject;
            }
            else if (transportOptions?.RequireAuthentication == true)
            {
                return AuthenticationRequired(
                    "Authentication is required: the connection presented no valid access token. " +
                    "Re-acquire a token and re-run the handshake.");
            }

            // Binds the id to this subject on first use. A handshake replayed onto an id that
            // already belongs to someone else would otherwise rebind their live handler and put
            // both callers on one poll queue.
            var state = mgr.GetOrCreateConnection(connectionId, subject);
            if (state == null) return ConnectionOwnedByAnotherSubject();
            mgr.Touch(connectionId);

            var response = await state.Handler.SessionConnectAsync(request);
            return Results.Json(response, MetaJsonContext.Default.SessionConnectResponse);
        }

        // 401 is kept — it's the honest HTTP answer and proxies/monitoring read it — but the body
        // now carries the same structured SessionConnectResponse the SignalR hub returns, so a
        // client can tell "re-acquire the token and retry" from a generic transport error without
        // parsing prose.
        private static IResult AuthenticationRequired(string error) => Results.Json(
            SessionConnectResponse.AuthenticationRequired(error),
            MetaJsonContext.Default.SessionConnectResponse,
            statusCode: StatusCodes.Status401Unauthorized);

        private static async Task<IResult> HandleRegisterClientSignature(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.RegisterClientSignatureRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.RegisterClientSignatureAsync(request);
            return Results.Json(response, MetaJsonContext.Default.RegisterClientSignatureResponse);
        }

        private static async Task<IResult> HandleSubscribe(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.SubscribeRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.SubscribeAsync(request);
            return Results.Json(response, MetaJsonContext.Default.SubscribeResponse);
        }

        private static async Task<IResult> HandleUnsubscribe(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.UnsubscribeRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.UnsubscribeAsync(request);
            return Results.Json(response, MetaJsonContext.Default.UnsubscribeResponse);
        }

        private static async Task<IResult> HandleRpcCall(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.RpcCallRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.RpcCallAsync(request);
            return Results.Json(response, MetaJsonContext.Default.SessionResponse);
        }

        private static async Task<IResult> HandleQueryCall(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.QueryCallRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.QueryCallAsync(request);
            return Results.Json(response, MetaJsonContext.Default.QueryCallResponse);
        }

        /// <summary>
        /// Fire-and-forget signal endpoint. Accepts the request, schedules handler work on
        /// the task scheduler, returns <c>202 Accepted</c> immediately — the client is free
        /// to stop waiting the moment the HTTP response lands (well before server execution
        /// completes). Server-side errors are caught inside <c>Handler.SignalCallAsync</c>
        /// and never surfaced back through the HTTP response.
        /// </summary>
        private static async Task<IResult> HandleSignalCall(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.SignalCallRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            // Schedule execution but do not await — HTTP response returns 202 immediately,
            // server-side work continues on the task scheduler. Handler swallows exceptions.
            _ = state.Handler.SignalCallAsync(request);
            return Results.Accepted();
        }

        private static async Task<IResult> HandleSetDebugOptions(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var transportOptions = ctx.RequestServices.GetService<MetaTransportOptions>();
            if (transportOptions?.AllowDebugApi != true)
                return Results.Json(
                    new DebugOptionsResponse { Success = false, Error = "Debug API disabled" },
                    MetaJsonContext.Default.DebugOptionsResponse);

            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.DebugOptionsRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.SetDebugOptionsAsync(request);
            return Results.Json(response, MetaJsonContext.Default.DebugOptionsResponse);
        }

        private static async Task<IResult> HandleSendDesyncReport(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var transportOptions = ctx.RequestServices.GetService<MetaTransportOptions>();
            if (transportOptions?.DesyncReportingEnabled != true)
                return Results.Json(
                    new DesyncReportResponse { Status = "disabled" },
                    MetaJsonContext.Default.DesyncReportResponse);

            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.DesyncReportRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.SendDesyncReportAsync(request);
            return Results.Json(response, MetaJsonContext.Default.DesyncReportResponse);
        }

        private static async Task<IResult> HandleAcknowledge(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.AcknowledgeRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            var response = await state.Handler.AcknowledgeSequenceAsync(request);
            return Results.Json(response, MetaJsonContext.Default.AcknowledgeResponse);
        }

        private static async Task<IResult> HandlePoll(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            // Read optional poll request body for piggybacked acknowledgment
            PollRequest? pollRequest = null;
            if (ctx.Request.ContentLength is > 0)
            {
                pollRequest = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.PollRequest);
            }

            // Process piggybacked acknowledgment
            if (pollRequest?.LastAcknowledgedSequence > 0)
            {
                await state.Handler.AcknowledgeSequenceAsync(new AcknowledgeRequest
                {
                    SequenceNumber = pollRequest.LastAcknowledgedSequence
                });
            }

            // Long poll: wait for messages or timeout
            var response = await state.BroadcastSender.WaitForMessagesAsync(
                DefaultPollTimeout,
                ctx.RequestAborted);

            return Results.Json(response, MetaJsonContext.Default.PollResponse);
        }

        private static async Task<IResult> HandleConfigDownloadUrl(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var configUrlResolver = ctx.RequestServices.GetService<IConfigDownloadUrlResolver>();
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.ConfigDownloadUrlRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            try
            {
                // 0.26.4 bug-fix: include request.ConfigPatchVersion (was dropped — see MetaHub).
                var url = configUrlResolver?.GetDownloadUrl(
                    request.ConfigTypeName,
                    new SharedMeta.Core.MetaConfigVersion(request.ConfigMajorVersion, request.ConfigMinorVersion, request.ConfigPatchVersion));
                var response = new ConfigDownloadUrlResponse { Success = true, DownloadUrl = url };
                return Results.Json(response, MetaJsonContext.Default.ConfigDownloadUrlResponse);
            }
            catch (Exception ex)
            {
                var response = new ConfigDownloadUrlResponse { Success = false, Error = ex.Message };
                return Results.Json(response, MetaJsonContext.Default.ConfigDownloadUrlResponse);
            }
        }

        /// <summary>
        /// Resolve the config version a [StatelessMetaService] should use for this client.
        /// Resolved via IConfigVersionResolutionSource (DI) — no entity, no grain chain.
        /// </summary>
        private static async Task<IResult> HandleResolveStatelessConfigVersion(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var configVersionSource = ctx.RequestServices.GetService<IConfigVersionResolutionSource>();
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            var request = await ctx.Request.ReadFromJsonAsync(MetaJsonContext.Default.ResolveStatelessConfigVersionRequest);
            if (request == null) return Results.BadRequest("Invalid request body");

            try
            {
                var version = configVersionSource?.ResolveVersion(request.ConfigTypeName, request.ClientAppVersion);
                var response = version == null
                    ? new ResolveStatelessConfigVersionResponse { Success = true, Found = false }
                    : new ResolveStatelessConfigVersionResponse
                    {
                        Success = true,
                        Found = true,
                        Major = version.Value.Major,
                        Minor = version.Value.Minor,
                        Patch = version.Value.Patch,
                    };
                return Results.Json(response, MetaJsonContext.Default.ResolveStatelessConfigVersionResponse);
            }
            catch (Exception ex)
            {
                var response = new ResolveStatelessConfigVersionResponse { Success = false, Error = ex.Message };
                return Results.Json(response, MetaJsonContext.Default.ResolveStatelessConfigVersionResponse);
            }
        }

        private static async Task<IResult> HandleGracefulDisconnect(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var (state, error) = GetExistingConnection(ctx, mgr);
            if (state == null) return error!;

            await state.Handler.GracefulDisconnectAsync();
            var connectionId = GetConnectionId(ctx)!;
            await mgr.RemoveConnectionAsync(connectionId);
            return Results.Ok();
        }

        private static async Task<IResult> HandleDisconnect(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var connectionId = GetConnectionId(ctx);
            if (connectionId == null)
                return Results.BadRequest("Missing X-Connection-Id header");

            // Same owner check as every other endpoint: a leaked connection id must not let
            // someone else close the session. An already expired connection has nothing to close.
            var state = mgr.GetConnection(connectionId);
            if (state == null) return Results.Ok();
            if (!state.MatchesOwner(GetSubject(ctx)))
                return ConnectionOwnedByAnotherSubject();

            await mgr.RemoveConnectionAsync(connectionId);
            return Results.Ok();
        }

        private static string? GetConnectionId(HttpContext ctx)
        {
            return ctx.Request.Headers[ConnectionIdHeader].FirstOrDefault();
        }

        private static (ConnectionState? state, IResult? error) GetExistingConnection(
            HttpContext ctx,
            HttpPollingConnectionManager mgr)
        {
            var connectionId = GetConnectionId(ctx);
            if (connectionId == null)
                return (null, Results.BadRequest("Missing X-Connection-Id header"));

            var state = mgr.GetConnection(connectionId);
            if (state == null)
                return (null, Results.StatusCode(410)); // 410 Gone — connection expired

            // The header alone must not be enough to act on someone's session. Re-checking the
            // principal on every request is what makes a leaked connection id useless to anyone
            // who cannot also present the token it was bound to.
            if (!state.MatchesOwner(GetSubject(ctx)))
                return (null, ConnectionOwnedByAnotherSubject());

            mgr.Touch(connectionId);
            return (state, null);
        }

        /// <summary>The authenticated subject on this request, or null when anonymous.</summary>
        private static string? GetSubject(HttpContext ctx)
        {
            if (ctx.User?.Identity?.IsAuthenticated != true) return null;
            var sub = ctx.User.FindFirst("sub")?.Value
                      ?? ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return string.IsNullOrEmpty(sub) ? null : sub;
        }

        private static IResult ConnectionOwnedByAnotherSubject() => Results.Json(
            SessionConnectResponse.AuthenticationRequired(
                "This connection id belongs to a different authenticated player. " +
                "Start a new connection with a fresh X-Connection-Id."),
            MetaJsonContext.Default.SessionConnectResponse,
            statusCode: StatusCodes.Status403Forbidden);
    }
}
