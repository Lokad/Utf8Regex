using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;
using Allowance = Lokad.Utf8Regex.PythonRe.Tests.PythonReSharedWorkingAllowanceTests.Allowance;

namespace Lokad.Utf8Regex.PythonRe.Tests;

public sealed class PythonReNativeSubstitutionTests
{
    [Theory]
    [InlineData("(?P<x>é|😀)(a)?", "!é😀a!", @"[\g<x>\2\g<0>]", 0, 0, "![éé][😀a😀a]!", 2)]
    [InlineData("(?P<𝒜>é)", "é😀é", "😀\\g<𝒜>\0\\377", 1, 2, "é😀😀é\0ÿ", 1)]
    [InlineData("x*", "abxd", @"[\g<0>]", 0, 0, "[]a[]b[x][]d[]", 5)]
    [InlineData("x*?", "éx😀", @"\101\n", 0, 2, "éA\nA\nA\n😀A\n", 4)]
    [InlineData("x*", "éx😀", "", 2, 2, "é😀", 2)]
    [InlineData("(?<=é)a", "éaéa", "😀", 1, 2, "é😀éa", 1)]
    [InlineData("^a", "éaaa", "!", 0, 2, "éaaa", 0)]
    [InlineData("a", "aaaa", "é\\&\\101", -1, 0, "aaaa", 0)]
    public void ByteTemplatesExpandCapturesAndRespectOffsetsAndCounts(
        string pattern, string subject, string template, int count, int start, string result, int replacements)
    {
        var regex = new Utf8PythonRegex(Encoding.UTF8.GetBytes(pattern));
        var input = Encoding.UTF8.GetBytes(subject);
        var replacement = Encoding.UTF8.GetBytes(template);
        var expected = Encoding.UTF8.GetBytes(result);
        var actual = regex.Subn(input, replacement, count, start);
        Assert.Equal(replacements, actual.ReplacementCount);
        Assert.Equal(expected, actual.ResultBytes);
        Assert.Equal(expected, regex.Replace(input, replacement, count, start));
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(3, 3)]
    [InlineData(8, 8)]
    [InlineData(9, 9)]
    public void LiteralCopyKeepsMatchOrderAcrossTheSearchBatch(int count, int replaced)
    {
        using var regex = new Utf8PythonRegex("cat");
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("é cat ", 12)));
        var expected = string.Concat(Enumerable.Repeat("é 😀 ", replaced)) +
            string.Concat(Enumerable.Repeat("é cat ", 12 - replaced));
        var actual = regex.Subn(input, "😀"u8, count);
        Assert.Equal(replaced, actual.ReplacementCount);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), actual.ResultBytes);
    }

    [Theory]
    [InlineData("tiger", "é tiger cat")]
    [InlineData("", "é  cat")]
    public void ShortAsciiLiteralCanReplaceWithoutTemplateWorkingStorage(string template, string expected)
    {
        using var regex = new Utf8PythonRegex("cat", policy: new Utf8RegexPolicy
        {
            ResourcePolicy = new()
            {
                MaxWorkingBytes = Utf8ConstructionBudget.ArrayBytes<byte>(Encoding.UTF8.GetByteCount(expected)),
                MaxResultBytes = 128,
            },
        });
        var bytes = Encoding.UTF8.GetBytes(template);
        var actual = regex.Subn("é cat cat"u8, bytes, 1);
        Array.Clear(bytes);

        Assert.Equal(1, actual.ReplacementCount);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), actual.ResultBytes);
        Assert.Equal(0, regex.DebugReplacementPlanCacheEntryCount);
    }

    [Fact]
    public void NativeKeysAreImmutableAndWarmCallsBorrowTheirQueries()
    {
        var regex = new Utf8PythonRegex("(?P<x>a)"); var key = "é\\g<x>😀"u8.ToArray();
        Assert.Equal("éa😀", Encoding.UTF8.GetString(regex.Replace("a"u8, key)));
        var held = regex.DebugReplacementPlanCachePayloadBytes;
        key[0] = 0xff;
        Assert.Throws<ArgumentException>(() => regex.Replace(""u8, key));
        Assert.Equal(1, regex.DebugReplacementPlanCacheEntryCount);
        Assert.Equal(held, regex.DebugReplacementPlanCachePayloadBytes);
        using var construction = Utf8ConstructionScope.Enter();
        Assert.Equal("éa😀", Encoding.UTF8.GetString(regex.Replace("a"u8, "é\\g<x>😀"u8)));
        Assert.Equal(0UL, construction.Budget.ReservedBytes);
        Assert.Equal(1, regex.DebugReplacementPlanCacheEntryCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeGrammarAndUtf8ErrorsAreValidatedOnMissEvenWithNegativeCount(bool warm)
    {
        var regex = new Utf8PythonRegex("a");
        if (warm)
        {
            regex.Replace("a"u8, "é\\g<0>"u8);
            regex.Replace("a"u8, "tiger"u8);
        }
        var retained = regex.DebugReplacementPlanCachePayloadBytes;
        foreach (var count in new[] { -1, 0, 1 })
        {
            var grammar = Assert.Throws<PythonRePatternException>(() => regex.Subn("none"u8, "é😀\\q"u8, count));
            Assert.Equal(3, grammar.Position); Assert.Equal(PythonReErrorSource.Replacement, grammar.ErrorSource);
            byte[] malformed = [.. "é😀\\q"u8, 0x80];
            Assert.Throws<ArgumentException>(() => regex.Replace("none"u8, malformed, count));
            Assert.Throws<ArgumentException>(() => regex.Replace("none"u8, [0x80], count));
            Assert.Equal(retained, regex.DebugReplacementPlanCachePayloadBytes);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => regex.Subn("éa"u8, "!"u8, startOffsetInBytes: 1));
        using var token = new CancellationTokenSource(); token.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            regex.Subn([0x80], [0x80], startOffsetInBytes: -1, cancellationToken: token.Token));
        Assert.Equal(token.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(4093)]
    [InlineData(4094)]
    [InlineData(4095)]
    public void ExactReplacementKeepsOwnedBytesAcrossOutputBlockBoundary(int gapLength)
    {
        using var regex = new Utf8PythonRegex("cat", policy: new Utf8RegexPolicy
        {
            ResourcePolicy = new() { MaxWorkingBytes = 64 << 10, MaxResultBytes = 64 << 10 },
        });
        var gap = new string('x', gapLength);
        var input = Encoding.UTF8.GetBytes(gap + "cat!");
        var template = "é"u8.ToArray();
        var result = regex.Subn(input, template, count: 1);
        input.AsSpan().Clear();
        template.AsSpan().Clear();
        Assert.Equal(1, result.ReplacementCount);
        Assert.Equal(Encoding.UTF8.GetBytes(gap + "é!"), result.ResultBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativePreparationRefusalAndInterruptionRefundEveryTemporaryLoan(bool timeout)
    {
        long ticks = 0; using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        var allowance = new Allowance(4 << 20);
        using var regex = Utf8PythonRegex.Compile("(?P<x>a)"u8, options: default, policy: new Utf8RegexPolicy()
        {
            MatchTimeout = timeout ? TimeSpan.FromMilliseconds(100) : Timeout.InfiniteTimeSpan,
            ResourcePolicy = default,
            ConstructionPolicy = default,
            ConstructionTimeout = Timeout.InfiniteTimeSpan,
            ProgramMemoryAllowance = allowance
        }, cancellationToken: default);
        regex.Replace("a"u8, "warm\\g<x>"u8);
        var held = allowance.Used; var entries = regex.DebugReplacementPlanCacheEntryCount;
        using var token = new CancellationTokenSource();
        allowance.AfterGrant = () => { if (timeout) ticks = 100; else token.Cancel(); };
        try
        {
            if (timeout)
            {
                var failure = Assert.Throws<RegexMatchTimeoutException>(() => regex.Subn("a"u8, "new\\g<x>"u8));
                Assert.Empty(failure.Input);
            }
            else Assert.Equal(token.Token, Assert.Throws<OperationCanceledException>(() =>
                regex.Subn("a"u8, "new\\g<x>"u8, cancellationToken: token.Token)).CancellationToken);
        }
        finally { allowance.AfterGrant = null; ticks = 0; }
        Assert.Equal(held, allowance.Used); Assert.Equal(entries, regex.DebugReplacementPlanCacheEntryCount);
        allowance.Maximum = held + 32;
        Assert.Throws<Utf8MemoryAdmissionException>(() => regex.Replace("a"u8, "new\\g<x>"u8));
        Assert.Equal(held, allowance.Used);
        allowance.Maximum = 4 << 20;
        Assert.Equal("warma", Encoding.UTF8.GetString(regex.Replace("a"u8, "warm\\g<x>"u8)));
        regex.Dispose(); Assert.Equal(0UL, allowance.Used);
    }

    [Fact]
    public void NativeKeysAndRetainedOutputKeepSeparateDeterministicLifetimes()
    {
        var allowance = new Allowance(4 << 20);
        using var regex = Utf8PythonRegex.Compile("(?P<x>a)"u8, options: default, policy: new Utf8RegexPolicy()
        {
            MatchTimeout = Timeout.InfiniteTimeSpan,
            ResourcePolicy = default,
            ConstructionPolicy = default,
            ConstructionTimeout = Timeout.InfiniteTimeSpan,
            ProgramMemoryAllowance = allowance
        }, cancellationToken: default);
        using var result = regex.SubnRetained("éaa😀"u8, "[\\g<x>]"u8);
        var bytes = result.Result.ResultBytes;
        Assert.Equal("é[a][a]😀", Encoding.UTF8.GetString(bytes)); Assert.Equal(2, result.Result.ReplacementCount);
        regex.Dispose(); Assert.Equal(result.ChargedBytes, allowance.Used);
        Assert.Throws<ObjectDisposedException>(() => regex.Subn("a"u8, "[\\g<x>]"u8));
        result.Dispose(); Assert.Equal(0UL, allowance.Used);
        Assert.Equal("é[a][a]😀", Encoding.UTF8.GetString(bytes));
        Assert.Throws<InvalidOperationException>(() => new Utf8PythonRegex("a").SubnRetained("a"u8, "!"u8));
    }

    [Theory]
    [InlineData(32, null)]
    [InlineData(null, 1)]
    public void NativeSubstitutionEnforcesStorageLimits(int? working, int? result)
    {
        var regex = new Utf8PythonRegex("(?P<x>a)", options: default, policy: new Utf8RegexPolicy()
        {
            MatchTimeout = Timeout.InfiniteTimeSpan,
            ResourcePolicy = new Utf8ResourcePolicy
            {
                MaxWorkingBytes = (ulong?)working,
                MaxResultBytes = (ulong?)result
            }
        });
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => regex.Subn("aaa"u8, "[\\g<x>]"u8));
        Assert.Equal(working is not null ? Utf8ResourceLimitKind.ExecutionWorkingBytes : Utf8ResourceLimitKind.ExecutionResultBytes,
            failure.ResourceKind);
    }

    [Fact]
    public async Task ConcurrentNativeReuseKeepsOnlyItsBoundedRetainedFunding()
    {
        var allowance = new Allowance(4 << 20);
        using var regex = Utf8PythonRegex.Compile("(?P<x>a)"u8, options: default, policy: new Utf8RegexPolicy()
        {
            MatchTimeout = Timeout.InfiniteTimeSpan,
            ResourcePolicy = default,
            ConstructionPolicy = default,
            ConstructionTimeout = Timeout.InfiniteTimeSpan,
            ProgramMemoryAllowance = allowance
        }, cancellationToken: default);
        byte[][] templates = ["0\\g<x>é"u8.ToArray(), "1\\g<x>é"u8.ToArray(), "2\\g<x>é"u8.ToArray(), "3\\g<x>é"u8.ToArray()];
        foreach (var template in templates) regex.Replace("a"u8, template);
        var held = allowance.Used;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            using var token = new CancellationTokenSource();
            for (var index = 0; index < 32; index++)
                Assert.Equal((index % 4) + "aé", Encoding.UTF8.GetString(
                    regex.Replace("a"u8, templates[index % 4], cancellationToken: token.Token)));
        })));
        Assert.Equal(held, allowance.Used);
        regex.Dispose(); Assert.Equal(0UL, allowance.Used);
    }
}
