using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Tests;

public sealed class PackedNibbleLiteralFamilyCountTests
{
    private const string Pattern = "夏洛克·福尔摩斯|约翰华生|阿德勒|雷斯垂德|莫里亚蒂教授";

    [Fact]
    public void FoldedFirstBytesKeepDistinctSpellingsInLiteralOrderAtFullCapacity()
    {
        if (!(Sse2.IsSupported && Ssse3.IsSupported)) return;
        var literals = "alpha|bravo|charlie|delta|echo|foxtrot|golf|hotel"
            .Split('|').Select(Encoding.UTF8.GetBytes).ToArray();
        var full = PreparedMultiLiteralPackedNibbleSimdPrefilter.CreateAsciiIgnoreCase(literals);
        Assert.Equal("aAbBcCdDeEfFgGhH"u8.ToArray(), full.Search.Values.ToArray());

        literals[^1] = "apple"u8.ToArray();
        var repeated = PreparedMultiLiteralPackedNibbleSimdPrefilter.CreateAsciiIgnoreCase(literals);
        Assert.Equal("aAbBcCdDeEfFgG"u8.ToArray(), repeated.Search.Values.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CandidateBlocksRespectBorrowedOffsetsAndEveryTail(bool folded, bool fourOffsets)
    {
        if (!(Sse2.IsSupported && Ssse3.IsSupported)) return;
        var literals = (fourOffsets ? "class|record|struct"
            : folded ? "abcdefghjlmn|qrstuvwxyzab|cdefghjklmno|pqrstuvwxyza" : Pattern)
            .Split('|').Select(Encoding.UTF8.GetBytes).ToArray();
        var prefilter = folded
            ? PreparedMultiLiteralPackedNibbleSimdPrefilter.CreateAsciiIgnoreCase(literals)
            : new PreparedMultiLiteralPackedNibbleSimdPrefilter(literals);
        foreach (var borrowedOffset in new[] { 0, 1, 17, 31 })
        for (var prefix = 0; prefix < 96; prefix++)
        for (var tail = 0; tail < 64; tail++)
        {
            var literal = folded ? Encoding.UTF8.GetBytes(fourOffsets ? "RECORD" : "ABCDEFGHJLMN") : literals[1];
            var length = prefix + literal.Length + tail;
            var storage = Enumerable.Repeat((byte)'x', borrowedOffset + length + 32).ToArray();
            literal.CopyTo(storage.AsSpan(borrowedOffset + prefix));
            var subject = storage.AsSpan(borrowedOffset, length);
            var state = new PreparedMultiLiteralScanState(0, 0, 0);
            var previous = -1;
            var found = false;
            while (prefilter.TryFindNextCandidate(subject, ref state, out var candidate))
            {
                Assert.InRange(candidate, previous + 1, length - prefilter.ShortestLength);
                previous = candidate;
                found |= candidate == prefix;
            }
            Assert.True(found);
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(31)] [InlineData(32)]
    [InlineData(63)] [InlineData(64)] [InlineData(65)]
    public void FalsePrefixesKeepEveryPendingCandidateAcrossHalves(int prefix)
    {
        if (!(Sse2.IsSupported && Ssse3.IsSupported)) return;
        const string pattern = "猫猫猫猫|狗狗狗狗";
        var text = new string('.', prefix) + string.Concat(Enumerable.Repeat("猫猫猫狗", 24));
        var bytes = Encoding.UTF8.GetBytes(text);
        var storage = new byte[bytes.Length + 17];
        bytes.CopyTo(storage.AsSpan(5));
        var input = storage.AsSpan(5, bytes.Length);
        var literals = pattern.Split('|').Select(Encoding.UTF8.GetBytes).ToArray();
        var prefilter = new PreparedMultiLiteralPackedNibbleSimdPrefilter(literals);
        var state = new PreparedMultiLiteralScanState(0, 0, 0);
        var actual = new List<int>();
        while (prefilter.TryFindNextCandidate(input, ref state, out var candidate))
            actual.Add(candidate);
        Assert.Equal(Enumerable.Range(0, 24).Select(index => prefix + 12 * index), actual);
        foreach (var options in new[] { RegexOptions.None, RegexOptions.Compiled })
            Assert.Equal(0, new Utf8Regex(pattern, options: options).Count(input));
    }

    [Fact]
    public void ContinuationLookupRejectsAsciiAliasesAtTheSelectedOffsets()
    {
        if (!(Sse2.IsSupported && Ssse3.IsSupported)) return;
        var literals = Pattern.Split('|').Select(Encoding.UTF8.GetBytes).ToArray();
        var prefilter = new PreparedMultiLiteralPackedNibbleSimdPrefilter(literals);
        var asciiAliases = literals[0].Select(value => (byte)(value & 0x3f)).ToArray();
        var subject = new byte[128 + literals[0].Length];
        asciiAliases.CopyTo(subject.AsSpan(63));
        var state = default(PreparedMultiLiteralScanState);

        Assert.False(prefilter.TryFindNextCandidate(subject, ref state, out _));

        literals[0].CopyTo(subject.AsSpan(63));
        state = default;
        Assert.True(prefilter.TryFindNextCandidate(subject, ref state, out var candidate));
        Assert.Equal(63, candidate);
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void ChineseLiteralFamilyUsesPackedNibbleCountStrategy(RegexOptions options)
    {
        const string input = "夏洛克·福尔摩斯和约翰华生拜访阿德勒。雷斯垂德追踪莫里亚蒂教授。";
        var regex = new Utf8Regex(Pattern, options: options);
        var oracle = new Regex(Pattern, options, Regex.InfiniteMatchTimeout);
        var bytes = Encoding.UTF8.GetBytes(input);

        Assert.Equal(Sse2.IsSupported && Ssse3.IsSupported, regex.Inspection.DebugHasPackedNibbleLiteralFamilyCountStrategy);
        Assert.Equal(oracle.Count(input), regex.Count(bytes));
        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            Assert.Equal("literal_family_packed_nibble_simd_count", regex.CollectCountDiagnostics(bytes).ExecutionRoute);
        }
    }

    [Fact]
    public void BoundaryFamilyCountUsesItsPackedCounterWithTheDirectVerifier()
    {
        if (!(Sse2.IsSupported && Ssse3.IsSupported)) return;
        const string pattern = @"\b(?:the|and|that|have|for)\b";
        var text = string.Concat(Enumerable.Repeat("the éthe and! thatx ", 128));
        var input = Encoding.UTF8.GetBytes(text);
        using var regex = new Utf8Regex(pattern);

        Assert.Equal(Regex.Count(text, pattern), regex.Count(input));
        Assert.Equal("literal_family_packed_nibble_simd_count", regex.CollectCountDiagnostics(input).ExecutionRoute);
    }

    [Fact]
    public void CountCoversEveryVectorLaneAndTheScalarTail()
    {
        var regex = new Utf8Regex(Pattern, options: RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var oracle = new Regex(
            Pattern,
            RegexOptions.CultureInvariant | RegexOptions.Compiled,
            Regex.InfiniteMatchTimeout);
        var literal = "莫里亚蒂教授"u8;

        for (var offset = 0; offset < 96; offset++)
        {
            var input = Enumerable.Repeat((byte)'.', 160).ToArray();
            literal.CopyTo(input.AsSpan(offset));

            Assert.Equal(oracle.Count(Encoding.UTF8.GetString(input)), regex.Count(input));
        }
    }

    [Theory]
    [InlineData("猫猫猫猫|猫猫猫", "猫猫猫猫猫猫")]
    [InlineData("猫猫猫|猫猫猫猫", "猫猫猫猫猫猫")]
    [InlineData("猫猫猫|狗狗狗", "猫猫猫猫猫猫狗狗狗")]
    public void CountPreservesLeftmostBranchOrderAndNonOverlap(string pattern, string input)
    {
        var regex = new Utf8Regex(pattern, options: RegexOptions.CultureInvariant);
        var oracle = new Regex(pattern, RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);

        Assert.Equal(oracle.Count(input), regex.Count(Encoding.UTF8.GetBytes(input)));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(17)] [InlineData(31)]
    public void LongScansKeepBorrowedOffsetsDenseFalsePrefixesAndChunkCrossings(int borrowedOffset)
    {
        foreach (var options in new[] { RegexOptions.CultureInvariant, RegexOptions.CultureInvariant | RegexOptions.Compiled })
        {
            var regex = new Utf8Regex(Pattern, options: options);
            var oracle = new Regex(Pattern, options);
            foreach (var prefix in new[] { 31, 32, 33, 2047, 2048, 2049, 4096 })
            {
                var text = "é😀" + new string('x', prefix) + "约翰华生" +
                    string.Concat(Enumerable.Repeat("夏洛克x", 512)) + "阿德勒";
                var length = Encoding.UTF8.GetByteCount(text);
                var storage = Enumerable.Repeat((byte)0xff, borrowedOffset + length + 1).ToArray();
                Encoding.UTF8.GetBytes(text, storage.AsSpan(borrowedOffset, length));
                Assert.Equal(oracle.Count(text), regex.Count(storage.AsSpan(borrowedOffset, length)));
            }
        }
    }

    [Fact]
    public void CountMatchesDotNetOnDeterministicValidSubjects()
    {
        var regex = new Utf8Regex(Pattern, options: RegexOptions.CultureInvariant);
        var oracle = new Regex(Pattern, RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);
        var random = new Random(0x43A11);
        string[] fragments =
        [
            "甲", "乙", "丙", "。", " ", "x", "夏", "洛", "克",
            "夏洛克·福尔摩斯", "约翰华生", "阿德勒", "雷斯垂德", "莫里亚蒂教授",
        ];

        for (var subjectIndex = 0; subjectIndex < 256; subjectIndex++)
        {
            var builder = new StringBuilder();
            var fragmentCount = random.Next(1, 80);
            for (var fragmentIndex = 0; fragmentIndex < fragmentCount; fragmentIndex++)
            {
                builder.Append(fragments[random.Next(fragments.Length)]);
            }

            var input = builder.ToString();
            Assert.Equal(oracle.Count(input), regex.Count(Encoding.UTF8.GetBytes(input)));
        }
    }

    [Fact]
    public void FiniteTimeoutRetainsTheBudgetedCountRoute()
    {
        var regex = new Utf8Regex(            Pattern, options:             RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromSeconds(1)
        });

        Assert.False(regex.Inspection.DebugHasPackedNibbleLiteralFamilyCountStrategy);
        Assert.Equal(2, regex.Count("夏洛克·福尔摩斯和阿德勒"u8));
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void FiniteAndLiveTokenCallsKeepTheirScalarAuthority(RegexOptions options)
    {
        var regex = new Utf8Regex(Pattern, options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromSeconds(5),
            ResourcePolicy = new()
            {
                MaxDepth = 1024,
                MaxWorkingBytes = 1_048_576,
                MaxResultBytes = 1_048_576
            }
        });
        using var cancellation = new CancellationTokenSource();
        Assert.Equal(2, regex.Count("夏洛克·福尔摩斯和阿德勒"u8, cancellation.Token));
        cancellation.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            regex.Count("夏洛克·福尔摩斯和阿德勒"u8, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData("alpha|beta", RegexOptions.CultureInvariant)]
    [InlineData("夏洛克|Sherlock", RegexOptions.CultureInvariant)]
    [InlineData("夏洛|约翰", RegexOptions.CultureInvariant)]
    [InlineData(@"\b(?:夏洛克|约翰华生)\b", RegexOptions.CultureInvariant)]
    [InlineData(Pattern, RegexOptions.CultureInvariant | RegexOptions.RightToLeft)]
    public void SelectorRejectsUnprovenFamilyShapes(string pattern, RegexOptions options)
    {
        var regex = new Utf8Regex(pattern, options: options);

        Assert.False(regex.Inspection.DebugHasPackedNibbleLiteralFamilyCountStrategy);
    }
}
