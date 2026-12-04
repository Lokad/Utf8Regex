using System.Reflection;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Planning;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8ExactLiteralSetAdmissionTests
{
    public static IEnumerable<object[]> Families() => Enumerable.Range(0, 20).Select(i => new object[] { i });
    public static IEnumerable<object[]> Cutoffs() => from kind in Enumerable.Range(0, 3) select new object[] { kind };
    public static IEnumerable<object[]> Depths() => from kind in Enumerable.Range(0, 3) from depth in Enumerable.Range(0, 5) select new object[] { kind, depth };
    private static byte[][] Bytes(params string[] values) => values.Select(Encoding.UTF8.GetBytes).ToArray();
    private static byte[][] Family(int id) => id switch
    {
        0 => [], 1 => [[]], 2 => Bytes("ax", "by", "", "cz"), 3 => Bytes("a", "b", "c"),
        4 => Bytes("alpha"), 5 => Bytes("abc", "abd", "abef"), 6 => Bytes("a", "ab", "ac"),
        7 => Bytes("ab0", "ac1", "bd2", "be3"), 8 => Bytes("aa0", "aa1", "ba2", "ba3"),
        9 => Bytes("aX0", "aX1", "bX0", "bX1", "cX0", "cX1", "dX0", "dX1"),
        10 => Enumerable.Range(0, 12).Select(i => Encoding.UTF8.GetBytes("a" + (char)('b' + i) + "tail")).ToArray(),
        11 => Bytes("😀tail", "😁tail", "😀toe"), 12 => Bytes("abc", "abc"),
        13 => Enumerable.Range(0, 256).Select(i => new[] { (byte)i, (byte)127 }).ToArray(),
        14 => Enumerable.Range(0, 257).Select(i => new[] { (byte)97, (byte)i, (byte)127 }).ToArray(),
        15 => Bytes("aX0", "aX1", "bX0", "bX1", "cX0", "cX1", "dX0", "dX1", "a"),
        17 => Enumerable.Range(0, 256).Select(i => new[] { (byte)'a', (byte)'b', (byte)i }).ToArray(),
        18 => Enumerable.Range(0, 256).Select(i => new[] { (byte)('a' + i % 2), (byte)i, (byte)'z' }).ToArray(),
        19 => [.. Enumerable.Range(0, 256).Select(i => new[] { (byte)(255 - i), (byte)127 }), [2, 0], [0, 0]],
        _ => Bytes("中abc", "文xy", "中tail", "字tail"),
    };
    private static byte[][][] Groups(byte[][] literals) => literals.Length == 0 ? [] : literals.Any(v => v.Length == 0) ? new[] { new byte[][] { [] } }
        : literals.GroupBy(v => v[0]).Select(g => g.ToArray()).ToArray();
    private static byte[] Prefix(byte[][] group)
    {
        var length = Enumerable.Range(0, group.Min(v => v.Length)).TakeWhile(i => group.All(v => v[i] == group[0][i])).Count();
        return length > 1 ? group[0].Take(length).ToArray() : [];
    }
    private static byte[]? Seconds(byte[][] group)
    {
        if (group.Length <= 1 || group.Any(v => v.Length < 2)) return null;
        var values = group.Select(v => v[1]).Distinct().ToArray(); return values.Length > 1 ? values : null;
    }
    private static int UniqueOffset(byte[][][] groups, int shortest)
    {
        var literals = groups.SelectMany(g => g).ToArray();
        if (literals.Length <= 1 || literals.Length > 256 || shortest < 2) return -1;
        return Enumerable.Range(1, shortest - 1).Where(i => literals.Select(v => v[i]).Distinct().Count() == literals.Length).DefaultIfEmpty(-1).First();
    }
    private static PreparedLiteralSetStrategy Strategy(byte[][] literals)
    {
        var groups = Groups(literals); if (groups.Length == 0) return PreparedLiteralSetStrategy.Empty;
        if (groups.Length == 1 && Prefix(groups[0]).Length > 1) return PreparedLiteralSetStrategy.SingleBucketPrefix;
        if (groups.Length == 1 && Seconds(groups[0]) is not null) return PreparedLiteralSetStrategy.Bucketed;
        if (groups.All(g => g.Length == 1)) return PreparedLiteralSetStrategy.SingleLiteralBuckets;
        var shortest = groups.SelectMany(g => g).Min(v => v.Length);
        if (UniqueOffset(groups, shortest) >= 0) return PreparedLiteralSetStrategy.UniqueAnchorByte;
        return shortest > 0 && groups.Sum(g => g.Length) >= 8 ? PreparedLiteralSetStrategy.MultiLiteralTrie : PreparedLiteralSetStrategy.Bucketed;
    }
    private static ulong SearchLoan(PreparedByteSearch search) => Utf8ConstructionBudget.ArrayBytes<byte>(search.Count) + (search.Count > 5 ? Math.Max(128ul, Utf8ConstructionBudget.ObjectBytes<PreparedByteSetState>()) : 0);
    private static ulong DataLoan(AsciiExactLiteralSearchData data, byte[][] source) => SearchLoan(data.FirstByteSearch)
        + Utf8ConstructionBudget.ArrayBytes<byte>(data.BucketIndexMap.Length) + Utf8ConstructionBudget.ArrayBytes<AsciiExactLiteralBucket>(data.Buckets.Length)
        + (ReferenceEquals(source, data.LiteralsInBucketOrder) ? 0 : Utf8ConstructionBudget.ArrayBytes<byte[]>(data.LiteralsInBucketOrder.Length))
        + data.Buckets.Aggregate(0ul, (sum, b) => sum
            + (ReferenceEquals(b.Literals[0], b.CommonPrefix) ? 0 : Utf8ConstructionBudget.ArrayBytes<byte>(b.CommonPrefix.Length))
            + Utf8ConstructionBudget.ArrayBytes<byte>(b.SecondByteCandidates?.Length ?? 0)
            + (b.PrefixDiscriminator.HasValue ? Utf8ConstructionBudget.ArrayBytes<ushort>(256) : 0));
    private static object? Property(PreparedLiteralSetSearch search, string name) => typeof(PreparedLiteralSetSearch).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(search);
    private static ulong ExtraLoan(PreparedLiteralSetSearch search)
    {
        if (search.Strategy == PreparedLiteralSetStrategy.UniqueAnchorByte)
        { var anchor = Assert.IsType<PreparedLiteralSetUniqueAnchor>(Property(search, "UniqueAnchor")); return SearchLoan(anchor.AnchorSearch) + Utf8ConstructionBudget.ArrayBytes<ushort>(256); }
        if (search.Strategy != PreparedLiteralSetStrategy.MultiLiteralTrie) return 0;
        var trie = Assert.IsType<PreparedMultiLiteralTrieSearch>(Property(search, "MultiLiteral"));
        // One construction vector descriptor and the published trie storage.
        return 256 + SearchLoan(trie.RootSearch) + Utf8ConstructionBudget.ArrayBytes<int>(trie.RootMap.Length)
            + Utf8ConstructionBudget.ArrayBytes<PreparedMultiLiteralTrieNode>(trie.StateCount)
            + Utf8ConstructionBudget.ArrayBytes<byte>(trie.Keys.Length) + Utf8ConstructionBudget.ArrayBytes<int>(trie.Children.Length);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void ExactBucketsFollowIndependentOrderPrefixAndMembershipModelsWithExactLoans(int family)
    {
        var literals = Family(family); var groups = Groups(literals);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new Box(value));
        var data = AsciiSearch.CreateExactLiteralSearchData(literals);
        Assert.Equal(literals.Length == 0 ? int.MaxValue : literals.Min(v => v.Length), data.ShortestLength);
        Assert.Equal(groups.Length, data.Buckets.Length);
        Assert.Equal(literals.Length == 0 ? Array.Empty<byte>() : data.ShortestLength == 0 ? Array.Empty<byte>() : groups.Select(g => g[0][0]).ToArray(), data.FirstByteSearch.Values.ToArray());
        Assert.Equal(128 + DataLoan(data, literals), owner.Budget.ReservedBytes);
        if (data.ShortestLength > 0)
            Assert.Equal(literals.SequenceEqual(groups.SelectMany(group => group)), ReferenceEquals(literals, data.LiteralsInBucketOrder));
        for (var group = 0; group < groups.Length; group++)
        {
            var bucket = data.Buckets[group]; var expected = groups[group]; var prefix = Prefix(expected);
            Assert.Same(data.LiteralsInBucketOrder, bucket.LiteralStorage);
            Assert.Equal(expected[0].Length == 0 ? 0 : expected[0][0], bucket.FirstByte);
            Assert.Equal(expected.Length, bucket.Literals.Length);
            for (var i = 0; i < expected.Length; i++) Assert.Same(expected[i], bucket.Literals[i]);
            Assert.Equal(prefix, bucket.CommonPrefix); Assert.Equal(Seconds(expected), bucket.SecondByteCandidates);
            if (prefix.Length > 1 && prefix.Length == expected[0].Length)
                Assert.Same(expected[0], bucket.CommonPrefix);
            var discriminator = expected.Length > 1 && prefix.Length > 0 && prefix.Length < expected.Min(v => v.Length)
                && expected.Select(v => v[prefix.Length]).Distinct().Count() == expected.Length;
            Assert.Equal(discriminator, bucket.PrefixDiscriminator.HasValue);
            if (discriminator)
                foreach (var literal in expected) Assert.Same(literal, bucket.PrefixDiscriminator.FindLiteral(literal[prefix.Length], bucket.Literals));
        }
        for (var value = 0; value < data.BucketIndexMap.Length; value++)
            Assert.Equal(Array.FindIndex(data.Buckets, b => b.FirstByte == value), data.FindBucket((byte)value));
        Assert.Equal(0ul, owner.Budget.Depth); Assert.Equal(0ul, owner.Budget.Reserved); Assert.Equal(17, parent.Value);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void OnlySelectedStrategiesAcquireAnchorsOrTries(int family)
    {
        var values = Family(family);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new Box(value));
        var search = new PreparedLiteralSetSearch(values);
        Assert.Equal(Strategy(values), search.Strategy);
        Assert.Equal(128 + DataLoan(search.SearchData, values) + ExtraLoan(search), owner.Budget.ReservedBytes);
        if (search.Strategy != PreparedLiteralSetStrategy.UniqueAnchorByte) Assert.Null(Property(search, "UniqueAnchor"));
        if (search.Strategy != PreparedLiteralSetStrategy.MultiLiteralTrie)
        { var trie = Assert.IsType<PreparedMultiLiteralTrieSearch>(Property(search, "MultiLiteral")); Assert.Null(trie.RootMap); }
        Assert.Equal(0ul, owner.Budget.Depth); Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void PackedBoundaryVerifierOnlyAcquiresDiscriminatorsForSingleHead(RegexOptions options)
    {
        if (!Sse2.IsSupported || !Ssse3.IsSupported) return;

        using var multiple = new Utf8Regex(@"\b(?:the|that|cake|coat|for)\b", options);
        Assert.Equal(NativeExecutionKind.ExactUtf8Literals, multiple.Inspection.ExecutionKind);
        var plan = multiple.Inspection.SearchPlan;
        Assert.NotNull(plan.BoundaryFamilyCounter);
        var search = plan.AlternateLiteralSearch;
        Assert.Equal(PreparedLiteralSetStrategy.Bucketed, search.Strategy);
        var buckets = search.SearchData.Buckets;
        Assert.Equal("th"u8.ToArray(), buckets[0].CommonPrefix);
        Assert.Equal("ao"u8.ToArray(), buckets[1].SecondByteCandidates);
        Assert.All(buckets, bucket => Assert.False(bucket.PrefixDiscriminator.HasValue));
        var subject = "éthe that; coat! cake fora for"u8;
        Assert.Equal(new Utf8CaptureRange(6, 10), multiple.Match(subject));
        Assert.Equal(4, multiple.Count(subject));

        using var single = new Utf8Regex(@"\b(?:there|thunder|think|throw|thaw)\b", options);
        var singlePlan = single.Inspection.SearchPlan;
        Assert.NotNull(singlePlan.BoundaryFamilyCounter);
        var singleSearch = singlePlan.AlternateLiteralSearch;
        Assert.Equal(PreparedLiteralSetStrategy.SingleBucketPrefix, singleSearch.Strategy);
        Assert.True(Assert.Single(singleSearch.SearchData.Buckets).PrefixDiscriminator.HasValue);
        Assert.Equal(new Utf8CaptureRange(8, 13), single.Match("éthere think"u8));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public void PackedBoundaryFamilyNeedsNoSeparateRuntimeForPublicOperations(int prefixLength)
    {
        const string pattern = @"\b(?:the|and|that|have|for)\b";
        const RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        using var regex = new Utf8Regex(pattern, options);
        using var finite = new Utf8Regex(pattern, options, new()
        {
            ResourcePolicy = new() { MaxWorkingBytes = 1 << 20, MaxResultBytes = 1 << 20 }
        });
        using var timed = new Utf8Regex(pattern, options, new() { MatchTimeout = TimeSpan.FromSeconds(10) });
        using var cancellation = new CancellationTokenSource();

        if (Sse2.IsSupported && Ssse3.IsSupported)
        {
            Assert.NotNull(regex.Inspection.SearchPlan.BoundaryFamilyCounter);
            Assert.Null(regex.Inspection.CompiledRuntime);
        }
        else
        {
            Assert.Null(regex.Inspection.SearchPlan.BoundaryFamilyCounter);
            Assert.NotNull(regex.Inspection.CompiledRuntime);
        }

        Assert.NotNull(timed.Inspection.CompiledRuntime);
        var prefix = new string('.', prefixLength);
        var input = Encoding.UTF8.GetBytes(prefix + "éthe and😀for thatx");
        var miss = Encoding.UTF8.GetBytes(prefix + "éthe thatx");
        var first = new Utf8CaptureRange(prefixLength + 6, prefixLength + 9);
        var second = new Utf8CaptureRange(prefixLength + 13, prefixLength + 16);
        var replacement = prefix + "éthe |😀| thatx";
        string[] pieces = [prefix + "éthe ", "😀", " thatx"];

        foreach (var engine in new[] { regex, finite, timed })
        foreach (var token in new[] { CancellationToken.None, cancellation.Token })
        {
            Assert.True(engine.IsMatch(input, token));
            Assert.False(engine.IsMatch(miss, token));
            Assert.Equal(0, engine.Count(miss, token));
            Assert.Equal(2, engine.Count(input, token));
            Assert.Equal(first, engine.Match(input, cancellationToken: token));
            Assert.Equal(default, engine.Match(miss, cancellationToken: token));
            var slots = new Utf8CaptureRange[1];
            Assert.Equal(second, engine.Match(input, first.EndOffsetInBytes, slots, token));
            Assert.Equal(second, slots[0]);
            var ranges = engine.EnumerateMatches(input, cancellationToken: token);
            Assert.True(ranges.MoveNext());
            Assert.Equal(first.StartOffsetInBytes, ranges.Current.StartOffsetInBytes);
            Assert.True(ranges.MoveNext());
            Assert.Equal(second.StartOffsetInBytes, ranges.Current.StartOffsetInBytes);
            Assert.False(ranges.MoveNext());
            using var cursor = engine.CreateMatchCursor(input, first.EndOffsetInBytes, token);
            Assert.True(cursor.MoveNext(out var match));
            Assert.Equal(second.StartOffsetInBytes, match.Value.StartOffsetInBytes);
            Assert.False(cursor.MoveNext(out _));
            Assert.Equal(replacement, Encoding.UTF8.GetString(engine.Replace(input, "|"u8, token)));
            var actual = new List<string>();
            foreach (var piece in engine.EnumerateSplits(input, cancellationToken: token))
                actual.Add(Encoding.UTF8.GetString(piece.GetValueBytes()));
            Assert.Equal(pieces, actual);
        }
    }

    private static byte[][] CutoffFamily(int kind) => Family(kind == 0 ? 5 : kind == 1 ? 7 : 9);
    private static ulong Prepare(int kind, byte[][] values)
    {
        if (kind == 0) return DataLoan(AsciiSearch.CreateExactLiteralSearchData(values), values);
        var search = new PreparedLiteralSetSearch(values);
        return DataLoan(search.SearchData, values) + ExtraLoan(search);
    }
    [Theory]
    [MemberData(nameof(Cutoffs))]
    public void ByteCutoffsPreserveFundedParents(int kind)
    {
        var values = CutoffFamily(kind);
        const ulong parentLoan = 128;
        ulong peak;
        using (var funded = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            _ = funded.Budget.AllocateObject(17, static value => new Box(value));
            _ = Prepare(kind, values); peak = funded.Budget.PeakBytes - parentLoan;
        }
        var successes = 0;
        for (var allowance = 0ul; allowance <= peak; allowance++)
        {
            using var owner = new Utf8ConstructionScope(0, parentLoan + allowance,
                ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new Box(value)); var checkpoint = owner.Budget.ReservedBytes;
            var loan = 0ul; var error = Record.Exception(() => loan = Prepare(kind, values));
            if (error is null) { successes++; Assert.Equal(parentLoan + loan, owner.Budget.ReservedBytes); }
            else
            {
                Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes,
                    Assert.IsType<Utf8ResourceLimitExceededException>(error).ResourceKind);
                Assert.Equal(parentLoan, owner.Budget.ReservedBytes); Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
            }
            Assert.Equal(17, parent.Value); Assert.Equal(0ul, owner.Budget.Depth); Assert.Equal(0ul, owner.Budget.Reserved);
        }
        Assert.Equal(1, successes);
    }

    [Theory]
    [MemberData(nameof(Depths))]
    public void PreparationOwnersAndNestedSearchDenyDepthBeforeAcquisition(int kind, int depth)
    {
        var values = kind == 0 ? Family(13) : kind == 1 ? Family(7) : Family(9);
        // Four-byte search membership no longer acquires a nested set owner.
        var required = 3;
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, (ulong)depth);
        var parent = owner.Budget.AllocateObject(17, static value => new Box(value)); var checkpoint = owner.Budget.ReservedBytes;
        var error = Record.Exception(() => { if (kind == 0) _ = AsciiSearch.CreateExactLiteralSearchData(values); else _ = new PreparedLiteralSetSearch(values); });
        if (depth < required)
        {
            Assert.Equal(Utf8ResourceLimitKind.ConstructionDepth, Assert.IsType<Utf8ResourceLimitExceededException>(error).ResourceKind);
            Assert.Equal(128ul, owner.Budget.ReservedBytes); Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        }
        else Assert.Null(error);
        Assert.Equal(0ul, owner.Budget.Depth); Assert.Equal(17, parent.Value);
        if (depth == 0) Assert.Equal(128ul, owner.Budget.PeakBytes);
    }

    [Fact]
    public void EmptyFamiliesBorrowEveryExtentWithoutAnAllowance()
    {
        using var owner = new Utf8ConstructionScope(0, 0, 0);
        var data = AsciiSearch.CreateExactLiteralSearchData([]); Assert.Empty(data.Buckets); Assert.Empty(data.BucketIndexMap);
        Assert.Equal(PreparedLiteralSetStrategy.Empty, new PreparedLiteralSetSearch(Array.Empty<byte[]>()).Strategy);
        Assert.Equal(0ul, owner.Budget.PeakBytes); Assert.Equal(0ul, owner.Budget.PeakDepth);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(1024)]
    public void SharedPrefixSelectionDoesNotBuildUnusedAnchorsOrTriesAsFamilyGrows(int count)
    {
        var values = Enumerable.Range(0, count).Select(i => Encoding.UTF8.GetBytes("prefix" + i)).ToArray();
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        var search = new PreparedLiteralSetSearch(values);
        Assert.Equal(PreparedLiteralSetStrategy.SingleBucketPrefix, search.Strategy);
        Assert.Null(Property(search, "UniqueAnchor"));
        var trie = Assert.IsType<PreparedMultiLiteralTrieSearch>(Property(search, "MultiLiteral"));
        Assert.Null(trie.RootMap);
        Assert.Equal(DataLoan(search.SearchData, values), owner.Budget.ReservedBytes);
    }

    [Fact]
    public void SeededDiscoveryAgreesWithIndependentOrderedByteMatching()
    {
        var random = new Random(234982); byte[] alphabet = [0, 97, 98, 120, 128, 255];
        for (var sample = 0; sample < 300; sample++)
        {
            var values = Enumerable.Range(0, random.Next(1, 21)).Select(_ => Enumerable.Range(0, random.Next(1, 9))
                .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray()).ToArray();
            var subject = values.SelectMany(v => alphabet.Concat(v)).Concat(alphabet).ToArray();
            var search = new PreparedLiteralSetSearch(values);
            var first = -1; var last = -1; var firstLength = 0;
            for (var start = 0; start < subject.Length; start++)
            {
                var literal = values.FirstOrDefault(v => subject.AsSpan(start).StartsWith(v));
                var found = search.TryGetMatchedLiteralLength(subject, start, out var length);
                Assert.Equal(literal is not null, found); Assert.Equal(literal?.Length ?? 0, length);
                if (literal is null) continue;
                if (first < 0) { first = start; firstLength = literal.Length; }
                last = start;
            }
            Assert.Equal(first, search.IndexOf(subject)); Assert.Equal(last, search.LastIndexOf(subject));
            Assert.Equal(first >= 0, search.TryFindFirstMatchWithLength(subject, out var index, out var matched));
            Assert.Equal(first, index); Assert.Equal(firstLength, matched);
        }
    }

    [Theory]
    [InlineData("alpha", 0)]
    [InlineData("xxalpha", 2)]
    [InlineData("alpha|alpXX", 0)]
    [InlineData("alpXX", -1)]
    public void ReversePrefixWindowIncludesCompleteFinalCandidateAndExcludesRejectedStarts(string subject, int expected)
    {
        var search = new PreparedLiteralSetSearch(Bytes("alpha", "alpine"));
        Assert.Equal(expected, search.LastIndexOf(Encoding.UTF8.GetBytes(subject)));
    }
    [Fact]
    public void ReverseSupplementaryPrefixWindowFindsTheCompleteLastScalarLiteral()
    {
        var search = new PreparedLiteralSetSearch(Bytes("😀tail", "😁tail", "😀toe"));
        Assert.Equal(20, search.LastIndexOf("xx😀tail|😁tail|😀toe"u8));
        Assert.Equal(0, search.LastIndexOf("😀tail"u8));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    public void FullByteTablesSelectEveryLiteralInBothDirections(int family)
    {
        var literals = Family(family);
        var search = new PreparedLiteralSetSearch(literals);
        Span<byte> input = stackalloc byte[5];
        input.Clear();
        foreach (var literal in literals)
        {
            literal.CopyTo(input[1..]);
            Assert.Equal(1, search.IndexOf(input));
            Assert.Equal(1, search.LastIndexOf(input));
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(7)] [InlineData(8)]
    [InlineData(63)] [InlineData(64)] [InlineData(65)] [InlineData(71)]
    [InlineData(72)] [InlineData(127)] [InlineData(128)] [InlineData(129)]
    public void DistinctHeadSearchKeepsBorrowedVectorOffsetsAndPartialTails(int prefixLength)
    {
        var values = Bytes("Tom", "Sawyer", "Huckleberry", "Finn");
        foreach (var count in new[] { 3, 4 })
        {
            var literals = values.Take(count).ToArray();
            var search = new PreparedLiteralSetSearch(literals);
            foreach (var literal in literals)
            foreach (var partial in new[] { false, true })
            foreach (var paddedLength in new[] { 0, 256 })
            {
                var copied = literal.Length - (partial ? 1 : 0);
                var length = Math.Max(prefixLength + copied, paddedLength);
                var backing = Enumerable.Repeat((byte)'T', length + 13).ToArray();
                var subject = backing.AsSpan(5, length);
                literal.AsSpan(0, copied).CopyTo(subject[prefixLength..]);
                // A missing last byte exists just outside the borrowed range.
                if (partial && length == prefixLength + copied) backing[5 + length] = literal[^1];
                Assert.Equal(!partial, search.TryFindFirstMatchWithLength(subject, out var index, out var matched));
                Assert.Equal(partial ? -1 : prefixLength, index);
                Assert.Equal(partial ? 0 : literal.Length, matched);
                Assert.Equal(index, search.IndexOf(subject));
            }
        }
    }

    [Theory]
    [InlineData(RegexOptions.None)]
    [InlineData(RegexOptions.Compiled)]
    public void DistinctHeadsPreserveLengthsAfterRejectedPrefixesAndAtTails(RegexOptions options)
    {
        const string pattern = "Tom|Sawyer|Huckleberry|Finn";
        var reference = new Regex(pattern, options);
        {
            var regex = new Utf8Regex(pattern, options: options);
            foreach (var text in new[] { "", "To", "Huckleberr", "ToxSawyeXHuckleberrXFixx/TomSawyerHuckleberryFinn/Huckleberr", "é😀FinnToméSawyer汉Huckleberry" })
            {
                var input = Encoding.UTF8.GetBytes(text);
                var expected = reference.Matches(text).ToArray();
                Assert.Equal(expected.Length, regex.Count(input));
                Assert.Equal(expected.Length != 0, regex.IsMatch(input));
                var first = regex.Match(input);
                Assert.Equal(expected.Length != 0, first.Success);
                var ranges = new List<(int, int)>();
                foreach (var match in regex.EnumerateMatches(input))
                    ranges.Add((match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
                Assert.Equal(expected.Select(match => (Encoding.UTF8.GetByteCount(text.AsSpan(0, match.Index)),
                    Encoding.UTF8.GetByteCount(match.Value))), ranges);
                if (first.Success)
                    Assert.Equal(ranges[0], (first.StartOffsetInBytes, (first.EndOffsetInBytes - first.StartOffsetInBytes)));
            }
        }
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)] [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.RightToLeft)] [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.RightToLeft)]
    public void PublicSupplementaryPrefixFamilyKeepsCompleteScalarRanges(RegexOptions options)
    {
        var regex = new Utf8Regex("(?:😀tail|😁tail|😀toe)", options: options); var subject = "xx😀tail|😁tail|😀toe"u8;
        Assert.Equal(3, regex.Count(subject)); var ranges = new List<(int, int)>();
        foreach (var match in regex.EnumerateMatches(subject)) ranges.Add((match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
        var expected = new[] { (2, 8), (11, 8), (20, 7) }; if ((options & RegexOptions.RightToLeft) != 0) Array.Reverse(expected);
        Assert.Equal(expected, ranges); Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null);
    }
    private sealed class Box(int value) { internal readonly int Value = value; }
}
