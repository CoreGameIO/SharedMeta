using SharedMeta.Core;
using SharedMeta.Server.Core;
using Xunit;

namespace SharedMeta.IntegrationTests;

/// <summary>
/// [MetaConfigVersion] rule grammar and precedence: "N+" in the config patch, omitted config
/// components, position-wise specificity, duplicate Client patterns, malformed patterns.
/// </summary>
public class ConfigVersionPolicyTests
{
    private static MetaConfigVersionResolver Rules(params (string Client, string Config)[] rules)
        => new(rules.Select(r => new MetaConfigVersionAttribute(r.Client, r.Config)));

    private static MetaConfigVersion Resolve(MetaConfigVersionResolver rules, string client, params string[] published)
        => ((IMetaConfigProvider<object>)new ListedProvider(published)).ResolveForClient(client, rules);

    [Fact]
    public void PatchRange_PicksTheLatestPublishedPatch_AtLeastTheMinimum()
    {
        var rules = Rules(("1.4.3", "1.4.17+"));
        Assert.Equal(new MetaConfigVersion(1, 4, 19), Resolve(rules, "1.4.3", "1.4.16", "1.4.17", "1.4.19", "1.5.0"));

        var request = rules.Resolve("1.4.3")!;
        Assert.True(request.PatchIsLatest);
        Assert.Equal(17, request.PatchMin);
    }

    [Fact]
    public void OmittedConfigComponent_IsZero_NotTheClientsValue()
        => Assert.Equal(new MetaConfigVersion(1, 2, 0), Resolve(Rules(("1.2.*", "1.2")), "1.2.5", "1.2.0", "1.2.5"));

    [Theory]
    [InlineData("1.2.0", 1, 2)]    // "1.2.*" — a literal minor beats "1.*.0"'s literal patch
    [InlineData("1.3.0", 1, 0)]    // only "1.*.0" matches
    public void Specificity_IsPositional_FromMajor(string client, int major, int minor)
    {
        var rules = Rules(("1.*.0", "1.0.0"), ("1.2.*", "1.2.0"));
        var v = Resolve(rules, client);
        Assert.Equal((major, minor), (v.Major, v.Minor));
    }

    [Fact]
    public void OfTwoRanges_TheHigherMinimumWins_WhateverTheDeclarationOrder()
    {
        var v = Resolve(Rules(("1.2+.*", "1.2.0"), ("1.5+.*", "1.5.0")), "1.6.0");
        Assert.Equal(new MetaConfigVersion(1, 5, 0), v);
        v = Resolve(Rules(("1.5+.*", "1.5.0"), ("1.2+.*", "1.2.0")), "1.6.0");
        Assert.Equal(new MetaConfigVersion(1, 5, 0), v);
    }

    [Fact]
    public void SameClientPattern_TwiceIsAnError()
    {
        // "1.2" is "1.2.*": the same pattern spelled differently.
        var ex = Assert.Throws<InvalidOperationException>(() => Rules(("1.2.*", "1.2.0"), ("1.2", "1.3.0")));
        Assert.Contains("1.2.x", ex.Message);
    }

    [Theory]
    [InlineData("v1.0.0", "1.0.0")]   // client: not a component
    [InlineData("1.x.*", "1.*.0")]    // config: "*" outside the patch
    [InlineData("1.x.*", "2+.0.0")]   // config: a range outside the patch
    [InlineData("1.x.*", "")]         // config: empty
    [InlineData("1.2.3.4", "1.0.0")]  // client: too many components
    public void MalformedPattern_Throws(string client, string config)
        => Assert.Throws<FormatException>(() => Rules((client, config)));

    [Fact]
    public void ClientVersionZero_IsAVersion_NotAParseFailure()
        => Assert.Equal(new MetaConfigVersion(0, 1, 0), Resolve(Rules(("0.0.0", "0.1.0")), "0.0.0"));

    [Fact]
    public void UnparsableClientVersion_MatchesNoRule()
        => Assert.Null(Rules(("x.x.*", "x.x.*")).Resolve("dev-build"));

    /// <summary>A provider that knows its published versions, as BroadcastingConfigProvider does.</summary>
    private sealed class ListedProvider : IMetaConfigProvider<object>
    {
        private readonly MetaConfigVersion[] _published;
        public ListedProvider(string[] published) => _published = published.Select(MetaConfigVersion.Parse).ToArray();

        public object GetConfig(MetaConfigVersion version) => new();

        public MetaConfigVersion ResolveLatestMatching(int major, int minor)
            => _published.Where(v => v.Major == major && v.Minor == minor).DefaultIfEmpty(new MetaConfigVersion(major, minor, 0)).Max();
    }
}
