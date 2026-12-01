using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8PublicConstructionTests
{
    private static Utf8Regex Compile(Utf8ConstructionPolicy policy, CancellationToken token = default)
        => Utf8Regex.Compile("(?<x>😀){2,4}", options: RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = new Utf8ResourcePolicy
            {
                MaxDepth = 4096
            },
            ConstructionPolicy = policy,
            ConstructionTimeout = Regex.InfiniteMatchTimeout
        }, cancellationToken: token);

    [Theory]
[InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void EachFiniteConstructionLimitDeniesAndFreshCallRecovers(int limit)
    {
        var policy = limit switch
        {
            0 => new Utf8ConstructionPolicy {  },
            1 => new Utf8ConstructionPolicy { MaxDepth = 1 },
            2 => new Utf8ConstructionPolicy { MaxInstructionCapacity = 1 },
            _ => new Utf8ConstructionPolicy { MaxBytes = 1 },
        };
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Compile(policy));
        Assert.Equal(limit switch
        {
            1 => Utf8ResourceLimitKind.ConstructionDepth,
            2 => Utf8ResourceLimitKind.ConstructionInstructionCapacity,
            _ => Utf8ResourceLimitKind.ConstructionBytes,
        }, failure.ResourceKind);
        Assert.Equal(1ul, failure.Limit);
        Assert.True(failure.Requested > 1);
        Assert.False(Utf8ConstructionScope.IsActive);
        Assert.True(Compile(Utf8ConstructionPolicy.Default).IsMatch("😀😀"u8));
    }

    [Fact]
    public void FundedConstructionPreservesCapturesAndIndependentExecutionPolicy()
    {
        var regex = Compile(new() { MaxDepth = 128,
            MaxInstructionCapacity = 10000, MaxBytes = 1000000 });
        var match = regex.Match("x😀😀y"u8);
        Assert.True(match.Success);
        Assert.Equal(1, match.StartOffsetInBytes);
        Assert.Equal(8, (match.EndOffsetInBytes - match.StartOffsetInBytes));
    }

    [Theory]
    [InlineData(RegexOptions.None)]
    [InlineData(RegexOptions.Compiled)]
    public void PublishedExpressionAndColdReplacementDoNotUseConstructionInterruption(RegexOptions options)
    {
        using var constructionCancellation = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        var regex = Utf8Regex.Compile("(?<x>😀){2,4}", options: options | RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = new()
            {
                MaxDepth = 64,
                MaxWorkingBytes = 1000000,
                MaxResultBytes = 1000000
            },
            ConstructionPolicy = Utf8ConstructionPolicy.Default,
            ConstructionTimeout = TimeSpan.FromMilliseconds(20)
        }, cancellationToken: constructionCancellation.Token);
        constructionCancellation.Cancel();
        ticks = 1000;
        Assert.False(Utf8ConstructionScope.IsActive);

        var match = regex.Match("x😀😀y"u8);
        Assert.True(match.Success);
        Assert.Equal((1, 8), (match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
        // First template use happens after the construction authority has ended.
        Assert.Equal("x😀y"u8.ToArray(), regex.Replace("x😀😀y"u8, "${x}"u8));

        using var invocationCancellation = new CancellationTokenSource();
        invocationCancellation.Cancel();
        var failure = Assert.Throws<OperationCanceledException>(() =>
            regex.IsMatch("😀😀"u8, invocationCancellation.Token));
        Assert.Equal(invocationCancellation.Token, failure.CancellationToken);
        Assert.Equal(1, regex.Count("😀😀"u8));
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Fact]
    public void PreCancellationPrecedesAllArgumentAndPatternFailures()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => Utf8Regex.Compile("(", options:             (RegexOptions)(-1), policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.Zero,
            ResourcePolicy = new()
            {
                MaxDepth = 4096
            },
            ConstructionPolicy = new()
            {
                MaxBytes = 0
            },
            ConstructionTimeout = TimeSpan.Zero
        }, cancellationToken: cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Fact]
    public void InFlightCancellationPreservesOriginalTokenAndAllowsFreshCompilation()
    {
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        using (Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
        {
            if (++reads == 8) cancellation.Cancel();
            return 0;
        }))
        {
            var error = Assert.Throws<OperationCanceledException>(() => Utf8Regex.Compile("(?<x>😀){2,4}", options:                 RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
            {
                MatchTimeout = Regex.InfiniteMatchTimeout,
                ResourcePolicy = Utf8ResourcePolicy.Unlimited,
                ConstructionPolicy = Utf8ConstructionPolicy.Default,
                ConstructionTimeout = TimeSpan.FromSeconds(30)
            }, cancellationToken: cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        Assert.Equal(8, reads);
        Assert.False(Utf8ConstructionScope.IsActive);
        Assert.True(Compile(Utf8ConstructionPolicy.Default).IsMatch("😀😀"u8));
    }

    [Fact]
    public void ExplicitLargeLimitsCannotRelaxFixedExpansionBackstop()
    {
        var error = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8Regex.Compile("a{1000000000}", options:             RegexOptions.NonBacktracking, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Utf8ResourcePolicy.Unlimited,
            ConstructionPolicy = new()
            {
                MaxInstructionCapacity = ulong.MaxValue,
                MaxBytes = ulong.MaxValue,
                MaxDepth = uint.MaxValue
            },
            ConstructionTimeout = Regex.InfiniteMatchTimeout
        }, cancellationToken: CancellationToken.None));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionInstructionCapacity, error.ResourceKind);
        Assert.Equal(Utf8ConstructionScope.DefaultInstructionCapacity, error.Limit);
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Fact]
    public void InvalidArgumentsAndSyntaxLeaveNoConstructionOwner()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Utf8Regex.Compile("(", options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Utf8ResourcePolicy.Unlimited,
            ConstructionPolicy = Utf8ConstructionPolicy.Default,
            ConstructionTimeout = TimeSpan.Zero
        }, cancellationToken: CancellationToken.None));
        Assert.Equal("policy", error.ParamName);
        Assert.Throws<ArgumentException>(() => Utf8Regex.Compile("(", options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Utf8ResourcePolicy.Unlimited,
            ConstructionPolicy = Utf8ConstructionPolicy.Default,
            ConstructionTimeout = Regex.InfiniteMatchTimeout
        }, cancellationToken: CancellationToken.None));
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Theory]
    [InlineData(4093)] [InlineData(4094)] [InlineData(4095)] [InlineData(4096)]
    public void NativePatternReportsMalformedScalarBeforeSyntaxErrors(int offset)
    {
        var pattern = new byte[offset + 4];
        pattern.AsSpan(0, offset).Fill((byte)'a');
        pattern[0] = (byte)'*';
        "😀"u8.CopyTo(pattern.AsSpan(offset));

        var syntax = Assert.ThrowsAny<ArgumentException>(() => Utf8Regex.Compile(pattern));
        Assert.NotEqual("byteOffset", syntax.ParamName);

        pattern[^1] = (byte)'a';
        var malformed = Assert.Throws<ArgumentException>(() => Utf8Regex.Compile(pattern));
        Assert.Equal("byteOffset", malformed.ParamName);
        Assert.Contains($"byte offset {offset}.", malformed.Message, StringComparison.Ordinal);
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Fact]
    public void DeadlineSpansConstructionAndDoesNotPublishAnExpiredExpression()
    {
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks++ * 1000);
        var error = Assert.Throws<RegexMatchTimeoutException>(() => Utf8Regex.Compile("😀+", options:             RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Utf8ResourcePolicy.Unlimited,
            ConstructionPolicy = Utf8ConstructionPolicy.Default,
            ConstructionTimeout = TimeSpan.FromMilliseconds(1)
        }, cancellationToken: CancellationToken.None));
        Assert.Equal(TimeSpan.FromMilliseconds(1), error.MatchTimeout);
        Assert.Equal("😀+", error.Pattern);
        Assert.False(Utf8ConstructionScope.IsActive);
    }

    [Theory]
     [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void ZeroConstructionBudgetsAreInvalidBeforeParsing(int limit)
    {
        var policy = limit switch
        {

            1 => new Utf8ConstructionPolicy { MaxDepth = 0 },
            2 => new Utf8ConstructionPolicy { MaxInstructionCapacity = 0 },
            _ => new Utf8ConstructionPolicy { MaxBytes = 0 },
        };
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Compile(policy));
        Assert.Equal("policy", error.ParamName);
        Assert.False(Utf8ConstructionScope.IsActive);
    }
}
