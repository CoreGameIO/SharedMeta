using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;

namespace SharedMeta.Auth.Apple
{
    /// <summary>
    /// Configuration for Sign in with Apple authentication.
    /// </summary>
    public class AppleAuthOptions
    {
        /// <summary>
        /// Your app's bundle ID (e.g. "com.yourcompany.yourgame").
        /// Used to validate the 'aud' claim in Apple's identity token.
        /// </summary>
        public string BundleId { get; set; } = "";
    }

    /// <summary>
    /// Validates Sign in with Apple identity tokens.
    ///
    /// Flow:
    /// 1. Client uses ASAuthorizationAppleIDProvider → gets identity token (JWT)
    /// 2. Client sends identity token to SharedMeta server as platformToken
    /// 3. Server downloads Apple's public keys (JWKS) from appleid.apple.com
    /// 4. Server verifies JWT signature (RS256) using Apple's public keys
    /// 5. Server validates claims: iss, aud (bundle ID), exp
    /// 6. Server extracts stable Apple user ID from 'sub' claim
    ///
    /// Why reliable:
    /// - JWT is signed by Apple's private key (RS256) — cannot be forged
    /// - Server verifies signature against Apple's published JWKS public keys
    /// - 'aud' check ensures token was issued for this specific app
    /// - 'iss' check ensures token comes from Apple (not a different IdP)
    /// - 'sub' is a stable, per-app user identifier from Apple
    /// </summary>
    public class AppleAuthValidator : IExternalAuthValidator
    {
        private readonly AppleAuthOptions _options;
        private readonly HttpClient _http;
        // By default the handler renames "sub" and "email" to the long claim types of .NET.
        private readonly JwtSecurityTokenHandler _tokenHandler = new() { MapInboundClaims = false };

        private const string AppleIssuer = "https://appleid.apple.com";
        private const string AppleKeysUrl = "https://appleid.apple.com/auth/keys";

        private sealed record KeySet(IList<JsonWebKey> Keys, DateTime ValidUntil);

        private volatile KeySet? _cached;
        // Guarded by the lock.
        private DateTime _nextLookForUnknownKey = DateTime.MinValue;
        private readonly SemaphoreSlim _cacheLock = new(1, 1);
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
        private static readonly TimeSpan UnknownKeyInterval = TimeSpan.FromMinutes(1);

        public string Platform => "apple";

        public AppleAuthValidator(AppleAuthOptions options, HttpClient? httpClient = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(options.BundleId))
                throw new ArgumentException("BundleId is required", nameof(options));
            _http = httpClient ?? new HttpClient();
        }

        public async Task<ExternalAuthResult> ValidateAsync(string platformToken)
        {
            if (string.IsNullOrEmpty(platformToken))
                throw new ExternalAuthException("Identity token is empty");

            string? keyId;
            try
            {
                keyId = _tokenHandler.ReadJwtToken(platformToken).Header.Kid;
            }
            catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
            {
                throw new ExternalAuthException($"Apple token is not a JWT: {ex.Message}", ex);
            }

            var keys = await GetAppleKeysAsync(keyId);

            var validationParams = new TokenValidationParameters
            {
                ValidIssuer = AppleIssuer,
                ValidAudience = _options.BundleId,
                IssuerSigningKeys = keys,
                ValidateIssuerSigningKey = true,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
            };

            try
            {
                var principal = _tokenHandler.ValidateToken(platformToken, validationParams, out _);
                var sub = principal.FindFirst("sub")?.Value;
                if (string.IsNullOrEmpty(sub))
                    throw new ExternalAuthException("Apple identity token has no sub claim");

                var email = principal.FindFirst("email")?.Value;
                return new ExternalAuthResult
                {
                    PlatformUserId = sub,
                    DisplayName = email
                };
            }
            catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
            {
                throw new ExternalAuthException($"Apple token validation failed: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// The published keys, from the cache while it is valid. Apple can start to sign with a new key
        /// at any time, so a token that names an unknown one asks again; not more often than
        /// <see cref="UnknownKeyInterval"/>, because anybody can send such a token.
        /// </summary>
        private async Task<IList<JsonWebKey>> GetAppleKeysAsync(string? keyId)
        {
            if (_cached is { } cached && IsValid(cached) && Has(cached, keyId))
                return cached.Keys;

            await _cacheLock.WaitAsync();
            try
            {
                var known = _cached;
                if (known != null && IsValid(known))
                {
                    if (Has(known, keyId) || DateTime.UtcNow < _nextLookForUnknownKey)
                        return known.Keys;
                    _nextLookForUnknownKey = DateTime.UtcNow + UnknownKeyInterval;
                }

                var fresh = new KeySet(await FetchAppleKeysAsync(), DateTime.UtcNow + CacheDuration);
                _cached = fresh;
                return fresh.Keys;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        private static bool IsValid(KeySet set) => DateTime.UtcNow < set.ValidUntil;

        private static bool Has(KeySet set, string? keyId)
            => string.IsNullOrEmpty(keyId) || set.Keys.Any(k => k.Kid == keyId);

        private async Task<IList<JsonWebKey>> FetchAppleKeysAsync()
        {
            AppleJwks? jwks;
            try
            {
                using var response = await _http.GetAsync(AppleKeysUrl);
                response.EnsureSuccessStatusCode();
                jwks = await response.Content.ReadFromJsonAsync<AppleJwks>();
            }
            catch (Exception ex)
            {
                throw new ExternalAuthException("Failed to fetch Apple JWKS keys", ex);
            }

            if (jwks?.Keys == null || jwks.Keys.Count == 0)
                throw new ExternalAuthException("Apple JWKS response has no keys");

            return jwks.Keys.Select(k => new JsonWebKey
            {
                Kty = k.Kty,
                Kid = k.Kid,
                Use = k.Use,
                Alg = k.Alg,
                N = k.N,
                E = k.E,
            }).ToList();
        }

        private class AppleJwks
        {
            [JsonPropertyName("keys")]
            public List<AppleJwk>? Keys { get; set; }
        }

        private class AppleJwk
        {
            [JsonPropertyName("kty")] public string Kty { get; set; } = "";
            [JsonPropertyName("kid")] public string Kid { get; set; } = "";
            [JsonPropertyName("use")] public string Use { get; set; } = "";
            [JsonPropertyName("alg")] public string Alg { get; set; } = "";
            [JsonPropertyName("n")] public string N { get; set; } = "";
            [JsonPropertyName("e")] public string E { get; set; } = "";
        }
    }
}
