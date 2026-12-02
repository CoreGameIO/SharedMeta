using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SharedMeta.Generator.Generators;
using Xunit;
using static SharedMeta.Generator.Tests.GeneratorHarness;

namespace SharedMeta.Generator.Tests;

/// <summary>SMCFG001-002: [MetaConfigVersion] patterns are checked at build time.</summary>
public class ConfigVersionRuleAnalyzerTests
{
    private static List<string> Run(string rules)
    {
        var result = RunShared(GenericHeader + $$"""
            namespace GenTest
            {
            {{rules}}
                public class RuledConfig { public int Value { get; set; } }
            }
            """);
        Assert.True(result.Errors.Count == 0, result.ErrorText);
        return result.Output
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ConfigVersionRuleAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().Result
            .Where(d => d.Id.StartsWith("SMCFG"))
            .Select(d => d.Id + " " + d.GetMessage())
            .ToList();
    }

    [Fact]
    public void ValidRules_AreNotReported()
        => Assert.Empty(Run("""
                [MetaConfigVersion(Client = "1.x.*", Config = "1.x.*")]
                [MetaConfigVersion(Client = "1.4.3", Config = "1.4.17+")]
                [MetaConfigVersion("2.2+", "2.2")]
            """));

    [Theory]
    [InlineData("v1.0.0", "1.0.0", "Client")]
    [InlineData("1.x.*", "1.*.0", "Config")]
    [InlineData("1.x.*", "2+.0.0", "Config")]
    [InlineData("99999999999.0.0", "1.0.0", "Client")]
    [InlineData("1.x.*", "1.0.99999999999+", "Config")]
    public void MalformedComponent_IsReported(string client, string config, string side)
    {
        var d = Assert.Single(Run($"    [MetaConfigVersion(Client = \"{client}\", Config = \"{config}\")]"));
        Assert.StartsWith("SMCFG001", d);
        Assert.Contains($"RuledConfig.{side}", d);
    }

    [Fact]
    public void SameClientPattern_SpelledDifferently_IsReported()
    {
        var d = Assert.Single(Run("""
                [MetaConfigVersion(Client = "1.2.*", Config = "1.2.0")]
                [MetaConfigVersion(Client = "1.02", Config = "1.3.0")]
            """));
        Assert.StartsWith("SMCFG002", d);
        Assert.Contains("'1.2.x'", d);
    }
}
