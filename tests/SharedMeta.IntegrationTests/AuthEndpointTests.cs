using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using SharedMeta.Auth;
using SharedMeta.Auth.Apple;
using SharedMeta.Auth.Google;
using SharedMeta.IntegrationTests.Infrastructure;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>The auth endpoints over real HTTP, with the platform's answer faked.</summary>
[Collection(TestClusterCollection.Name)]
public class AuthEndpointTests
{
    private readonly TestClusterFixture _fixture;

    public AuthEndpointTests(TestClusterFixture fixture) => _fixture = fixture;

    private async Task<(WebApplication App, HttpClient Http)> StartAsync(params IExternalAuthValidator[] validators)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_fixture.GrainFactory);
        builder.Services.AddMetaAuth(o => o.SecretKey = new string('k', 64));
        foreach (var validator in validators) builder.Services.AddSingleton(validator);
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMetaAuth();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> DeviceLoginAsync(HttpClient http, string deviceId)
        => http.PostAsJsonAsync("/meta/auth/login", new { deviceId });

    private static Task<HttpResponseMessage> PlatformLoginAsync(HttpClient http, string platform, string token = "valid")
        => http.PostAsJsonAsync("/meta/auth/login-platform", new { platform, platformToken = token });

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
        => await response.Content.ReadFromJsonAsync<JsonElement>();

    [Theory(Timeout = 60_000)]
    [InlineData("steam", "steam")]
    [InlineData("steam", "Steam")]
    [InlineData("my-store", "my-store")]
    public async Task DeviceLogin_WithAPlatformKey_IsRefused(string platform, string prefix)
    {
        var userId = Guid.NewGuid().ToString("N");
        var (app, http) = await StartAsync(new FakeValidator(platform, userId));
        await using var _ = app;
        using var __ = http;
        Assert.Equal(HttpStatusCode.OK, (await PlatformLoginAsync(http, platform)).StatusCode);

        var response = await DeviceLoginAsync(http, $"{prefix}:{userId}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("google")]
    [InlineData("apple")]
    [InlineData("steam")]
    public async Task DeviceLogin_WithABuiltInPlatformKey_IsRefused_WhenThePlatformIsNotRegistered(string platform)
    {
        var (app, http) = await StartAsync();
        await using var _ = app;
        using var __ = http;

        var response = await DeviceLoginAsync(http, $"{platform}:{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("local:")]
    [InlineData("steamdeck:")]
    [InlineData("steam-")]
    public async Task DeviceLogin_WithAColonOfItsOwn_Works_AndStaysADevice(string prefix)
    {
        var (app, http) = await StartAsync();
        await using var _ = app;
        using var __ = http;

        var login = await DeviceLoginAsync(http, prefix + Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var refreshToken = (await BodyAsync(login)).GetProperty("refreshToken").GetString();
        var refreshed = await http.PostAsJsonAsync("/meta/auth/refresh", new { refreshToken });

        Assert.Equal("device", AuthTypeOf(await BodyAsync(refreshed)));
    }

    [Fact(Timeout = 60_000)]
    public async Task RefreshedPlatformSession_KeepsItsPlatform()
    {
        var (app, http) = await StartAsync(new FakeValidator("steam", Guid.NewGuid().ToString("N")));
        await using var _ = app;
        using var __ = http;

        var login = await BodyAsync(await PlatformLoginAsync(http, "steam"));
        var refreshToken = login.GetProperty("refreshToken").GetString();
        var refreshed = await http.PostAsJsonAsync("/meta/auth/refresh", new { refreshToken });

        Assert.Equal("steam", AuthTypeOf(await BodyAsync(refreshed)));
    }

    [Fact(Timeout = 60_000)]
    public async Task AppleLogin_WithAValidToken_Works()
    {
        using var apple = new FakeApple();
        var (app, http) = await StartAsync(apple.Validator);
        await using var _ = app;
        using var __ = http;

        var response = await PlatformLoginAsync(http, "apple", apple.Token("user-" + Guid.NewGuid().ToString("N")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AppleToken_GivesItsSubjectAndEmail()
    {
        using var apple = new FakeApple();

        var result = await apple.Validator.ValidateAsync(apple.Token("user-1", "a@example.com"));

        Assert.Equal("user-1", result.PlatformUserId);
        Assert.Equal("a@example.com", result.DisplayName);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("garbage")]
    [InlineData("a.b.c")]
    public async Task AppleLogin_WithAMalformedToken_IsUnauthorized(string token)
    {
        using var apple = new FakeApple();
        var (app, http) = await StartAsync(apple.Validator);
        await using var _ = app;
        using var __ = http;

        Assert.Equal(HttpStatusCode.Unauthorized, (await PlatformLoginAsync(http, "apple", token)).StatusCode);
    }

    [Fact]
    public async Task AppleToken_ForAnotherApp_IsRefused()
    {
        using var apple = new FakeApple();

        await Assert.ThrowsAsync<ExternalAuthException>(
            () => apple.Validator.ValidateAsync(apple.Token("user-1", audience: "com.other.app")));
    }

    [Fact]
    public async Task AppleToken_SignedWithANewKey_IsAccepted()
    {
        using var apple = new FakeApple();
        await apple.Validator.ValidateAsync(apple.Token("user-1"));

        apple.ChangeKey();

        Assert.Equal("user-2", (await apple.Validator.ValidateAsync(apple.Token("user-2"))).PlatformUserId);
        Assert.Equal(2, apple.Requests);
    }

    /// <summary>Anybody can send a token that names a key nobody has.</summary>
    [Fact]
    public async Task AppleTokens_WithUnknownKeys_DoNotAskAppleEachTime()
    {
        using var apple = new FakeApple();
        await apple.Validator.ValidateAsync(apple.Token("user-1"));

        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<ExternalAuthException>(
                () => apple.Validator.ValidateAsync(apple.Token("user-1", foreignKeyId: "unknown-" + i)));

        Assert.Equal(2, apple.Requests);
        Assert.Equal("user-1", (await apple.Validator.ValidateAsync(apple.Token("user-1"))).PlatformUserId);
    }

    [Fact]
    public async Task AppleKeys_ThatCannotBeRenewed_StayInUse()
    {
        using var apple = new FakeApple();
        await apple.Validator.ValidateAsync(apple.Token("user-1"));

        apple.Answer = "<html>maintenance</html>";

        await Assert.ThrowsAsync<ExternalAuthException>(
            () => apple.Validator.ValidateAsync(apple.Token("user-1", foreignKeyId: "unknown")));
        Assert.Equal("user-1", (await apple.Validator.ValidateAsync(apple.Token("user-1"))).PlatformUserId);
    }

    [Theory]
    [InlineData("<html>maintenance</html>")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task AppleKeys_ThatAreNotReadable_RefuseTheLogin(string answer)
    {
        using var apple = new FakeApple { Answer = answer };

        await Assert.ThrowsAsync<ExternalAuthException>(() => apple.Validator.ValidateAsync(apple.Token("user-1")));
    }

    [Fact]
    public async Task GoogleCode_GivesTheSubject()
    {
        var payload = Base64UrlEncoder.Encode("{\"email\":\"\\\"sub\\\":\\\"9\\\"\",\"sub\":\"42\"}");

        Assert.Equal("42", (await GoogleAsync($"{{\"id_token\":\"h.{payload}.s\"}}")).PlatformUserId);
    }

    [Theory]
    [InlineData("<html>maintenance</html>")]
    [InlineData("{}")]
    [InlineData("{\"id_token\":\"no dots\"}")]
    [InlineData("{\"id_token\":\"h.***.s\"}")]
    [InlineData("{\"id_token\":\"h.bm90IGpzb24.s\"}")]
    [InlineData("{\"id_token\":\"h.W10.s\"}")]
    [InlineData("{\"id_token\":\"h.eyJzdWIiOjQyfQ.s\"}")]
    public async Task GoogleAnswer_ThatIsNotReadable_RefusesTheLogin(string answer)
        => await Assert.ThrowsAsync<ExternalAuthException>(() => GoogleAsync(answer));

    private static async Task<ExternalAuthResult> GoogleAsync(string answer)
    {
        using var http = new HttpClient(new FixedAnswer(answer));
        return await new GoogleAuthValidator(new GoogleAuthOptions { ClientId = "id", ClientSecret = "secret" }, http).ValidateAsync("code");
    }

    private sealed class FixedAnswer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Theory(Timeout = 60_000)]
    [InlineData("login", "{", "application/json")]
    [InlineData("login", "", "application/json")]
    [InlineData("login", "deviceId=1", "text/plain")]
    [InlineData("login-platform", "[]", "application/json")]
    [InlineData("refresh", "{", "application/json")]
    [InlineData("logout", "{", "application/json")]
    public async Task ABodyThatIsNotTheRequest_IsABadRequest(string endpoint, string body, string contentType)
    {
        var (app, http) = await StartAsync();
        await using var _ = app;
        using var __ = http;

        var response = await http.PostAsync("/meta/auth/" + endpoint, new StringContent(body, System.Text.Encoding.UTF8, contentType));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task PlatformLogin_WithoutAUserId_IsUnauthorized()
    {
        var (app, http) = await StartAsync(new FakeValidator("my-store", ""));
        await using var _ = app;
        using var __ = http;

        Assert.Equal(HttpStatusCode.Unauthorized, (await PlatformLoginAsync(http, "my-store")).StatusCode);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("authIndex")]
    [InlineData("refreshTokens")]
    [InlineData("auth")]
    public async Task Unlink_CutOffByAStorageError_NeverTakesTheLastKey_AndCanBeRepeated(string failing)
    {
        var userId = Guid.NewGuid().ToString("N");
        var deviceId = Guid.NewGuid().ToString("N");
        var (app, http) = await StartAsync(new FakeValidator("steam", userId));
        await using var _ = app;
        using var __ = http;
        var platformKey = $"steam:{userId}";
        // A session of the platform key, so that revoking it has something to write.
        var playerId = (await BodyAsync(await PlatformLoginAsync(http, "steam"))).GetProperty("playerId").GetString()!;
        await _fixture.GrainFactory.GetGrain<IAuthGrain>(deviceId).LinkAsync(playerId);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await BodyAsync(await DeviceLoginAsync(http, deviceId))).GetProperty("token").GetString());
        Task<HttpResponseMessage> UnlinkAsync(string authKey) => http.PostAsJsonAsync("/meta/auth/unlink", new { authKey });
        IGrain grain = failing switch
        {
            "auth" => _fixture.GrainFactory.GetGrain<IAuthGrain>(platformKey),
            "authIndex" => _fixture.GrainFactory.GetGrain<IAuthIndexGrain>(playerId),
            _ => _fixture.GrainFactory.GetGrain<IRefreshTokenGrain>(playerId),
        };

        CountingGrainStorage.FailWrites(grain.GetGrainId(), times: 1, stateName: failing);
        try { Assert.Equal(HttpStatusCode.InternalServerError, (await UnlinkAsync(platformKey)).StatusCode); }
        finally { CountingGrainStorage.StopFailingWrites(grain.GetGrainId()); }

        Assert.Equal(HttpStatusCode.OK, (await UnlinkAsync(platformKey)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UnlinkAsync(deviceId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UnlinkAsync(platformKey)).StatusCode);
        Assert.Equal(playerId, (await BodyAsync(await DeviceLoginAsync(http, deviceId))).GetProperty("playerId").GetString());
    }

    [Fact]
    public async Task SteamTicket_CannotAddParametersToTheRequest()
    {
        var steam = new RecordingHandler();
        var validator = new SharedMeta.Auth.Steam.SteamAuthValidator(
            new SharedMeta.Auth.Steam.SteamAuthOptions { WebApiKey = "k", AppId = 1 }, new HttpClient(steam));

        await Assert.ThrowsAsync<ExternalAuthException>(() => validator.ValidateAsync("ab&appid=480"));
        Assert.Null(steam.Url);

        await Assert.ThrowsAsync<ExternalAuthException>(() => validator.ValidateAsync("14000000aBcD"));
        Assert.EndsWith("&appid=1&ticket=14000000aBcD", steam.Url!.Query);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? Url;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    private static string AuthTypeOf(JsonElement login)
        => new JwtSecurityTokenHandler().ReadJwtToken(login.GetProperty("token").GetString())
            .Claims.Single(c => c.Type == "auth_type").Value;

    private sealed class FakeValidator(string platform, string userId) : IExternalAuthValidator
    {
        public string Platform => platform;

        public Task<ExternalAuthResult> ValidateAsync(string platformToken)
            => Task.FromResult(new ExternalAuthResult { PlatformUserId = userId });
    }

    /// <summary>Signs identity tokens as Apple does and serves the matching public key.</summary>
    private sealed class FakeApple : HttpMessageHandler
    {
        private const string BundleId = "com.test.app";
        private readonly RSA _foreign = RSA.Create(2048);
        private RSA _rsa = RSA.Create(2048);

        public AppleAuthValidator Validator { get; }

        private string _keyId = "k1";

        /// <summary>What the key request gets instead of the keys.</summary>
        public string? Answer { get; set; }

        public int Requests { get; private set; }

        public FakeApple()
            => Validator = new AppleAuthValidator(new AppleAuthOptions { BundleId = BundleId }, new HttpClient(this));

        /// <summary>Apple starts to publish and sign with another key.</summary>
        public void ChangeKey()
        {
            _rsa.Dispose();
            _rsa = RSA.Create(2048);
            _keyId = "k2";
        }

        /// <param name="foreignKeyId">Names a key Apple does not have; the token is signed with it.</param>
        public string Token(string subject, string? email = null, string audience = BundleId, string? foreignKeyId = null)
        {
            var claims = new List<Claim> { new("sub", subject) };
            if (email != null) claims.Add(new Claim("email", email));
            var key = new RsaSecurityKey(foreignKeyId == null ? _rsa : _foreign) { KeyId = foreignKeyId ?? _keyId, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                "https://appleid.apple.com", audience, claims,
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Answer != null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer) });
            var p = _rsa.ExportParameters(false);
            var keys = new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA", kid = _keyId, use = "sig", alg = "RS256",
                        n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent),
                    },
                },
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(keys) });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _rsa.Dispose();
                _foreign.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
