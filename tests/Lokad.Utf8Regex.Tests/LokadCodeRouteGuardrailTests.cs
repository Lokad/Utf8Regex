using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex.Tests;

public sealed class LokadCodeRouteGuardrailTests
{
    [Theory]
    [InlineData(RegexOptions.CultureInvariant)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void DistinctAsciiHeadsUseThePreparedFamily(RegexOptions options)
    {
        using var regex = new Utf8Regex("[ab]{0,1}z", options);
        ReadOnlySpan<byte> input = "xzbzéaz"u8;

        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
        Assert.False(regex.Inspection.HasEmittedLiteralFamily);
        Assert.True(regex.IsMatch(input));
        Assert.False(regex.IsMatch("éabb"u8));
        Assert.Equal(3, regex.Count(input));
        Assert.Equal(new Utf8CaptureRange(1, 2), regex.Match(input));
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void DirectCommonPrefixFamilyUsesPreparedSearchUnlessCompiled(RegexOptions options)
    {
        using var regex = new Utf8Regex("leading(?:foo|bar)?end", options);
        var shortInput = "é leadingfooend leadingbarend leadingend leadingsend"u8;

        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
        Assert.Equal(RuntimeFeature.IsDynamicCodeSupported && (options & RegexOptions.Compiled) != 0,
            regex.Inspection.HasEmittedLiteralFamily);
        Assert.Equal(new Utf8CaptureRange(3, 16), regex.Match(shortInput));
        Assert.True(regex.IsMatch(shortInput));
        Assert.Equal(3, regex.Count(shortInput));
        Assert.Equal(3, regex.Count(Encoding.UTF8.GetBytes(new string(' ', 4096) + Encoding.UTF8.GetString(shortInput))));
        Assert.Equal(0, regex.Count("é leadingfo leadingsend leadingbar"u8));
    }

    [Fact]
    public void TypeTokenFamilyStaysOnLiteralFamilyEngine()
    {
        var regex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);

        Assert.Equal(NativeExecutionKind.ExactUtf8Literals, regex.Inspection.ExecutionKind);
        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
        Assert.True(regex.Inspection.HasEmittedLiteralFamily);
    }

    [Fact]
    public void FinitePolicyRetainsLiteralFamilyWithoutAnEmittedCounter()
    {
        using var regex = Utf8Regex.Compile(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", policy: new()
        {
            ResourcePolicy = new() { MaxDepth = 4096 }
        });

        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
        Assert.False(regex.Inspection.HasEmittedLiteralFamily);
        Assert.Equal(2, regex.Count("Task ValueTask"u8));
    }

    [Fact]
    public void MethodTokenFamilyUsesLiteralFamilyEngine()
    {
        var regex = new Utf8Regex(@"\b(?:LogTrace|LogDebug|LogInformation|LogWarning|LogError)\b", options: RegexOptions.CultureInvariant);

        Assert.Equal(NativeExecutionKind.ExactUtf8Literals, regex.Inspection.ExecutionKind);
        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
    }

    [Fact]
    public void CompiledMethodTokenFamilyKeepsScalarBoundariesOnMixedSubjects()
    {
        const string pattern = @"\b(?:LogTrace|LogDebug|LogInformation|LogWarning|LogError)\b";
        const string input = "é LogTrace λLogError LogWarning_ LogDebug.";
        var regex = new Utf8Regex(pattern, options: RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var bytes = System.Text.Encoding.UTF8.GetBytes(input);
        var expected = Regex.Count(input, pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

        Assert.True(regex.Inspection.HasEmittedLiteralFamily);
        Assert.Equal(expected, regex.Count(bytes));
        Assert.Equal(expected > 0, regex.IsMatch(bytes));
        // Mixed subjects preserve scalar word boundaries and byte coordinates.
        Assert.Equal("compiled_scalar_boundary_literal_family_count", regex.CollectCountDiagnostics(bytes).ExecutionRoute);
        var match = regex.Match(bytes);
        var expectedMatch = Regex.Match(input, pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(input.AsSpan(0, expectedMatch.Index)), match.StartOffsetInBytes);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(expectedMatch.Value), match.EndOffsetInBytes - match.StartOffsetInBytes);
        Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void LiteralFamiliesLimitEmittedComparisonsAndKeepPublicResults(bool sharedPrefix, int excess)
    {
        var compared = Utf8EmittedLiteralFamilyCounter.MaximumComparedBytes + excess;
        var prefix = new string('a', compared + 1);
        var first = sharedPrefix ? prefix + "x" : new string('a', compared / 2) + "x";
        var second = sharedPrefix ? prefix + "y" : new string('b', compared - compared / 2) + "y";
        var pattern = $@"\b(?:{first}|{second})\b";
        var text = $"é{first}; {second}! {first}_ {first}.";
        var input = Encoding.UTF8.GetBytes(text);
        var oracle = new Regex(pattern, RegexOptions.CultureInvariant);
        using var regex = new Utf8Regex(pattern);

        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, regex.Inspection.CompiledEngineKind);
        Assert.Equal(RuntimeFeature.IsDynamicCodeSupported && excess == 0, regex.Inspection.HasEmittedLiteralFamily);
        Assert.Equal(oracle.Count(text), regex.Count(input));
        Assert.True(regex.IsMatch(input));
        var expected = oracle.Match(text);
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected.Index));
        Assert.Equal(new Utf8CaptureRange(start, start + expected.Length), regex.Match(input));

        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Equal(source.Token, Assert.Throws<OperationCanceledException>(() => regex.Count(input, source.Token)).CancellationToken);
    }

    [Fact]
    public void WideSharedPrefixConstructsWithinThePreparedSearchBudget()
    {
        var prefix = new string('a', 2050);
        var pattern = $"(?:{prefix}A|{prefix}B|{prefix}C|{prefix}D)";
        using var regex = Utf8Regex.Compile(Encoding.UTF8.GetBytes(pattern), policy: new()
        {
            ConstructionPolicy = new() { MaxBytes = 1024 * 1024 }
        });
        using var finite = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = new() { MaxWorkingBytes = 1024 * 1024, MaxDepth = 1024, MaxResultBytes = 1024 * 1024 }
        });
        using var ordinary = new Utf8Regex(pattern);
        var input = Encoding.UTF8.GetBytes($"!{prefix}Z? {prefix}C.");

        Assert.False(ordinary.Inspection.HasEmittedLiteralFamily);
        Assert.Equal(1, ordinary.Count(input));
        Assert.Equal(1, regex.Count(input));
        Assert.Equal(1, finite.Count(input));
        var start = prefix.Length + 4;
        var expected = new Utf8CaptureRange(start, start + prefix.Length + 1);
        Assert.Equal(expected, ordinary.Match(input));
        Assert.Equal(expected, regex.Match(input));
        Assert.Equal(expected, finite.Match(input));
    }
}
