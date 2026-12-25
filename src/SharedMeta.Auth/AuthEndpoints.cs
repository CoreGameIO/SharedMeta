using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans;
using SharedMeta.Server.Core.Telemetry;

namespace SharedMeta.Auth
{
    /// <summary>
    /// HTTP endpoints for authentication.
    /// </summary>
    public static class AuthEndpoints
    {
        /// <summary>
        /// Map authentication endpoints.
        /// Usage: app.MapMetaAuth("/meta/auth");
        /// </summary>
        public static IEndpointRouteBuilder MapMetaAuth(
            this IEndpointRouteBuilder endpoints,
            string prefix = "/meta/auth")
        {
            var group = endpoints.MapGroup(prefix);

            group.MapPost("/login", HandleLogin)
                .AllowAnonymous();

            group.MapPost("/login-platform", HandlePlatformLogin)
                .AllowAnonymous();

            // Anonymous: the refresh token itself is the credential.
            group.MapPost("/refresh", HandleRefresh)
                .AllowAnonymous();

            // Anonymous: the access token may have run out already. The session is found by its random
            // id inside the refresh token, so an already replaced refresh token ends it too.
            group.MapPost("/logout", HandleLogout)
                .AllowAnonymous();

            group.MapPost("/link", HandleLink)
                .RequireAuthorization();

            group.MapPost("/unlink", HandleUnlink)
                .RequireAuthorization();

            group.MapPost("/reset-device", HandleResetDevice)
                .RequireAuthorization();

            group.MapGet("/keys", HandleGetKeys)
                .RequireAuthorization();

            group.WithMetaTransportTelemetry(endpoints.ServiceProvider, TransportTelemetry.Http);
            if (endpoints.ServiceProvider.GetService<IOptions<MetaTelemetryOptions>>()?.Value.TransportMetrics == true)
                group.AddEndpointFilter(new AuthTelemetryFilter());

            return endpoints;
        }

        // Handlers name the provider once they resolved it to a registered validator (or to the
        // stored auth key) — never the raw request value, so the metric tag stays bounded.
        internal const string ProviderItemKey = "sm.auth.provider";

        private static void SetProvider(HttpContext ctx, string provider) => ctx.Items[ProviderItemKey] = provider;

        /// <summary><c>sharedmeta.auth.requests{endpoint, provider, result}</c> for every auth endpoint.</summary>
        private sealed class AuthTelemetryFilter : IEndpointFilter
        {
            public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
            {
                var http = context.HttpContext;
                var endpoint = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unknown";
                try
                {
                    var result = await next(context);
                    var status = result is IStatusCodeHttpResult { StatusCode: { } code } ? code : http.Response.StatusCode;
                    TransportTelemetry.RecordAuth(endpoint, http.Items[ProviderItemKey] as string, TransportTelemetry.ResultOf(status));
                    return result;
                }
                catch
                {
                    TransportTelemetry.RecordAuth(endpoint, http.Items[ProviderItemKey] as string, TransportTelemetry.Error);
                    throw;
                }
            }
        }

        /// <summary>
        /// Device login: POST /meta/auth/login { "deviceId": "..." }
        /// </summary>
        private static async Task<IResult> HandleLogin(
            HttpContext ctx,
            IGrainFactory grainFactory,
            JwtTokenService jwtService,
            IEnumerable<IExternalAuthValidator> validators)
        {
            SetProvider(ctx, "device");
            var request = await ReadBodyAsync<LoginRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.DeviceId))
                return Results.BadRequest(new { error = "DeviceId is required" });

            // Device ids and platform keys are keys of the same grain. A platform user id is no secret
            // (a SteamID64 is public), so its key may be used only after the platform confirmed it.
            if (AuthKeys.PlatformOf(request.DeviceId, validators) != null)
                return Results.BadRequest(new { error = "DeviceId must not be a platform key" });

            var grain = grainFactory.GetGrain<IAuthGrain>(request.DeviceId);
            var result = await grain.LoginAsync();

            var token = jwtService.GenerateToken(result.PlayerId, "device");
            var refreshGrain = grainFactory.GetGrain<IRefreshTokenGrain>(result.PlayerId);
            var refreshToken = await refreshGrain.IssueAsync(request.DeviceId, jwtService.Options.RefreshTokenLifetime);

            return Results.Ok(new LoginResponse
            {
                Token = token,
                PlayerId = result.PlayerId,
                IsNewPlayer = result.IsNewPlayer,
                ExpiresAt = DateTime.UtcNow + jwtService.Options.AccessTokenLifetime,
                RefreshToken = refreshToken,
                RefreshExpiresAt = DateTime.UtcNow + jwtService.Options.RefreshTokenLifetime
            });
        }

        /// <summary>
        /// Platform login: POST /meta/auth/login-platform { "platform": "google", "platformToken": "..." }
        /// </summary>
        private static async Task<IResult> HandlePlatformLogin(
            HttpContext ctx,
            IGrainFactory grainFactory,
            JwtTokenService jwtService,
            IEnumerable<IExternalAuthValidator> validators)
        {
            var request = await ReadBodyAsync<PlatformLoginRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.Platform) || string.IsNullOrEmpty(request.PlatformToken))
                return Results.BadRequest(new { error = "Platform and PlatformToken are required" });

            var validator = validators.FirstOrDefault(v =>
                v.Platform.Equals(request.Platform, StringComparison.OrdinalIgnoreCase));
            if (validator == null)
                return Results.BadRequest(new { error = $"Unsupported platform: {request.Platform}" });
            SetProvider(ctx, validator.Platform);

            ExternalAuthResult authResult;
            try
            {
                authResult = await ValidateAsync(validator, request.PlatformToken);
            }
            catch (ExternalAuthException)
            {
                return Results.Unauthorized();
            }

            var authKey = AuthKeys.ForPlatform(validator.Platform, authResult.PlatformUserId);
            var grain = grainFactory.GetGrain<IAuthGrain>(authKey);
            var result = await grain.LoginAsync();

            var token = jwtService.GenerateToken(result.PlayerId, request.Platform.ToLowerInvariant());
            var refreshGrain = grainFactory.GetGrain<IRefreshTokenGrain>(result.PlayerId);
            var refreshToken = await refreshGrain.IssueAsync(authKey, jwtService.Options.RefreshTokenLifetime);

            return Results.Ok(new LoginResponse
            {
                Token = token,
                PlayerId = result.PlayerId,
                IsNewPlayer = result.IsNewPlayer,
                ExpiresAt = DateTime.UtcNow + jwtService.Options.AccessTokenLifetime,
                RefreshToken = refreshToken,
                RefreshExpiresAt = DateTime.UtcNow + jwtService.Options.RefreshTokenLifetime
            });
        }

        /// <summary>
        /// Exchange a refresh token for a new access token: POST /meta/auth/refresh { "refreshToken": "..." }
        /// Rotates the refresh token (the presented one becomes invalid). Replay of a used token revokes
        /// the whole session family and returns 401.
        /// </summary>
        private static async Task<IResult> HandleRefresh(
            HttpContext ctx,
            IGrainFactory grainFactory,
            JwtTokenService jwtService,
            IEnumerable<IExternalAuthValidator> validators)
        {
            var request = await ReadBodyAsync<RefreshRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.RefreshToken))
                return Results.BadRequest(new { error = "RefreshToken is required" });

            if (!RefreshTokens.TryParse(request.RefreshToken, out var playerId, out _, out _))
                return Results.Unauthorized();

            var refreshGrain = grainFactory.GetGrain<IRefreshTokenGrain>(playerId);
            var rotation = await refreshGrain.RotateAsync(request.RefreshToken, jwtService.Options.RefreshTokenLifetime);

            // Both Invalid and Reused surface as 401 — never reveal which to the caller.
            if (rotation.Outcome != RefreshOutcome.Valid)
                return Results.Unauthorized();

            // The credential that owns the session: "google:123" gives "google", a device id "device".
            var authType = AuthKeys.PlatformOf(rotation.AuthKey ?? "", validators) ?? "device";
            SetProvider(ctx, authType);
            var accessToken = jwtService.GenerateToken(playerId, authType);

            return Results.Ok(new LoginResponse
            {
                Token = accessToken,
                PlayerId = playerId,
                IsNewPlayer = false,
                ExpiresAt = DateTime.UtcNow + jwtService.Options.AccessTokenLifetime,
                RefreshToken = rotation.NewRefreshToken!,
                RefreshExpiresAt = rotation.RefreshExpiresAt
            });
        }

        /// <summary>
        /// Revoke the session behind a refresh token: POST /meta/auth/logout { "refreshToken": "..." }
        /// Idempotent — an unknown/expired token still returns success.
        /// </summary>
        private static async Task<IResult> HandleLogout(
            HttpContext ctx,
            IGrainFactory grainFactory)
        {
            var request = await ReadBodyAsync<RefreshRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.RefreshToken))
                return Results.BadRequest(new { error = "RefreshToken is required" });

            if (RefreshTokens.TryParse(request.RefreshToken, out var playerId, out var familyId, out _))
            {
                var refreshGrain = grainFactory.GetGrain<IRefreshTokenGrain>(playerId);
                await refreshGrain.RevokeFamilyAsync(familyId);
            }

            return Results.Ok(new AuthOperationResponse { Success = true });
        }

        /// <summary>
        /// Link platform to current account: POST /meta/auth/link [Authorize]
        /// { "platform": "google", "platformToken": "..." }
        /// </summary>
        private static async Task<IResult> HandleLink(
            HttpContext ctx,
            IGrainFactory grainFactory,
            IEnumerable<IExternalAuthValidator> validators)
        {
            var playerId = GetPlayerId(ctx);
            if (playerId == null)
                return Results.Unauthorized();

            var request = await ReadBodyAsync<LinkAccountRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.Platform) || string.IsNullOrEmpty(request.PlatformToken))
                return Results.BadRequest(new { error = "Platform and PlatformToken are required" });

            var validator = validators.FirstOrDefault(v =>
                v.Platform.Equals(request.Platform, StringComparison.OrdinalIgnoreCase));
            if (validator == null)
                return Results.BadRequest(new { error = $"Unsupported platform: {request.Platform}" });
            SetProvider(ctx, validator.Platform);

            ExternalAuthResult authResult;
            try
            {
                authResult = await ValidateAsync(validator, request.PlatformToken);
            }
            catch (ExternalAuthException)
            {
                return Results.Json(new AuthOperationResponse { Success = false, Error = "Platform token validation failed" },
                    statusCode: 401);
            }

            var authKey = AuthKeys.ForPlatform(validator.Platform, authResult.PlatformUserId);
            var grain = grainFactory.GetGrain<IAuthGrain>(authKey);
            var linkResult = await grain.LinkAsync(playerId);

            if (!linkResult.Success)
                return Results.Json(new AuthOperationResponse { Success = false, Error = linkResult.Error },
                    statusCode: 409);

            return Results.Ok(new AuthOperationResponse { Success = true });
        }

        /// <summary>
        /// Unlink auth key from current account: POST /meta/auth/unlink [Authorize]
        /// { "authKey": "google:123456" }
        /// </summary>
        private static async Task<IResult> HandleUnlink(
            HttpContext ctx,
            IGrainFactory grainFactory)
        {
            var playerId = GetPlayerId(ctx);
            if (playerId == null)
                return Results.Unauthorized();

            var request = await ReadBodyAsync<UnlinkRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.AuthKey))
                return Results.BadRequest(new { error = "AuthKey is required" });

            // Asked of the key, not of the index: an unlink that was cut off has already left the index.
            var grain = grainFactory.GetGrain<IAuthGrain>(request.AuthKey);
            if (await grain.GetPlayerIdAsync() != playerId)
                return NotLinked();

            var keys = await grainFactory.GetGrain<IAuthIndexGrain>(playerId).GetKeysAsync();
            if (!keys.Exists(k => k != request.AuthKey))
                return Results.Json(
                    new AuthOperationResponse { Success = false, Error = "Cannot unlink the last auth key" },
                    statusCode: 400);

            if (!await grain.UnlinkAsync(playerId))
                return NotLinked();

            static IResult NotLinked() => Results.Json(
                new AuthOperationResponse { Success = false, Error = "Auth key not linked to this player" },
                statusCode: 404);

            return Results.Ok(new AuthOperationResponse { Success = true });
        }

        /// <summary>
        /// Get all auth keys for current player: GET /meta/auth/keys [Authorize]
        /// </summary>
        private static async Task<IResult> HandleGetKeys(
            HttpContext ctx,
            IGrainFactory grainFactory)
        {
            var playerId = GetPlayerId(ctx);
            if (playerId == null)
                return Results.Unauthorized();

            var index = grainFactory.GetGrain<IAuthIndexGrain>(playerId);
            var keys = await index.GetKeysAsync();
            return Results.Ok(keys);
        }

        /// <summary>
        /// Reset device binding: POST /meta/auth/reset-device [Authorize]
        /// { "deviceId": "..." }
        /// Force-unlinks the device from the current player. Next login with this
        /// deviceId will create a new player profile.
        /// </summary>
        private static async Task<IResult> HandleResetDevice(
            HttpContext ctx,
            IGrainFactory grainFactory)
        {
            var playerId = GetPlayerId(ctx);
            if (playerId == null)
                return Results.Unauthorized();

            var request = await ReadBodyAsync<ResetDeviceRequest>(ctx);
            if (request == null || string.IsNullOrEmpty(request.DeviceId))
                return Results.BadRequest(new { error = "DeviceId is required" });

            var grain = grainFactory.GetGrain<IAuthGrain>(request.DeviceId);
            var linkedPlayerId = await grain.GetPlayerIdAsync();

            if (linkedPlayerId == null)
                return Results.Json(
                    new AuthOperationResponse { Success = false, Error = "Device is not linked to any player" },
                    statusCode: 404);

            if (linkedPlayerId != playerId)
                return Results.Json(
                    new AuthOperationResponse { Success = false, Error = "Device is linked to a different player" },
                    statusCode: 403);

            if (!await grain.UnlinkAsync(playerId))
                return Results.Json(new AuthOperationResponse { Success = false, Error = "Reset failed" },
                    statusCode: 400);

            return Results.Ok(new AuthOperationResponse { Success = true });
        }

        /// <summary>The request body, or null when it is not the expected JSON: the caller answers 400.</summary>
        private static async Task<T?> ReadBodyAsync<T>(HttpContext ctx) where T : class
        {
            if (!ctx.Request.HasJsonContentType()) return null;
            try
            {
                return await ctx.Request.ReadFromJsonAsync<T>();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static async Task<ExternalAuthResult> ValidateAsync(IExternalAuthValidator validator, string token)
        {
            var result = await validator.ValidateAsync(token);
            // All such users would share one account.
            if (string.IsNullOrWhiteSpace(result.PlatformUserId))
                throw new ExternalAuthException($"The {validator.Platform} validator returned no user id");
            return result;
        }

        private static string? GetPlayerId(HttpContext ctx)
        {
            return ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? ctx.User.FindFirstValue("sub");
        }
    }
}
