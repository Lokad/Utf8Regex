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
}
