namespace Lokad.Utf8Regex.Internal.Search;

internal static partial class AsciiSearch
{
    public static AsciiExactLiteralSearchData CreateExactLiteralSearchData(byte[][] literals)
        => CreateExactLiteralSearchData(literals, fullMetadata: true);

    // The input literal vector is immutable after publication. Buckets can
    // borrow it when grouped; interleaved buckets share one ordered copy.
    // Small-family verification needs no prefix copies or second-byte membership.
    internal static AsciiExactLiteralSearchData CreateExactLiteralSearchData(byte[][] literals, bool fullMetadata,
        (PreparedByteSearch FirstBytes, int Shortest, int Longest)? packedFacts = null, Utf8ConstructionBudget? budget = null)
    {
        if (literals.Length == 0) return new(PreparedByteSearch.FromOwnedValues([], null), [], [], int.MaxValue, 0);
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            var shortest = packedFacts?.Shortest ?? int.MaxValue;
            var longest = packedFacts?.Longest ?? 0;
            if (!packedFacts.HasValue)
            {
                foreach (var literal in literals)
                {
                    budget.Checkpoint();
                    shortest = Math.Min(shortest, literal.Length);
                    if (shortest == 0) break;
                    longest = Math.Max(longest, literal.Length);
                }
            }
            if (shortest == 0)
            {
                var references = budget.AllocateArray<byte[]>(1, false);
                references[0] = [];
                var emptyBuckets = budget.AllocateArray<AsciiExactLiteralBucket>(1, false);
                emptyBuckets[0] = new(0, new(references), [], null, default);
                var emptyMap = budget.AllocateArray<byte>(256, false);
                budget.Checkpoint();
                Array.Fill(emptyMap, byte.MaxValue);
                emptyMap[0] = 0;
                var empty = new AsciiExactLiteralSearchData(PreparedByteSearch.FromOwnedValues([], null), emptyBuckets, emptyMap, 0, 0);
                scope?.Complete();
                return empty;
            }

            var indexByByte = budget.AllocateArray<byte>(256, false);
            var groupCapacity = Math.Min(literals.Length, indexByByte.Length);
            Span<int> counts = stackalloc int[groupCapacity];
            Span<byte> firstBytes = stackalloc byte[groupCapacity];
            budget.Checkpoint();
            Array.Fill(indexByByte, byte.MaxValue);
            counts.Clear();
            var distinct = 0;
            var contiguous = true;
            foreach (var literal in literals)
            {
                budget.Checkpoint();
                var first = literal[0];
                var group = (int)indexByByte[first];
                if (group >= distinct)
                {
                    group = distinct++;
                    indexByByte[first] = (byte)group;
                    firstBytes[group] = first;
                }
                else contiguous &= group == distinct - 1;
                counts[group]++;
            }
            var buckets = budget.AllocateArray<AsciiExactLiteralBucket>(distinct, false);
            var ordered = literals;
            if (!contiguous)
            {
                ordered = budget.AllocateArray<byte[]>(literals.Length, false);
                Span<int> next = stackalloc int[distinct];
                var start = 0;
                for (var group = 0; group < distinct; group++)
                {
                    budget.Checkpoint();
                    next[group] = start;
                    start += counts[group];
                }
                foreach (var literal in literals)
                {
                    budget.Checkpoint();
                    var group = indexByByte[literal[0]];
                    ordered[next[group]++] = literal;
                }
            }
            // A multi-head packed boundary verifier uses the bucketed search.
            // Its prefix and second-byte filters remain live, but only the
            // single-head route can dispatch through a prefix discriminator.
            var useDiscriminator = !packedFacts.HasValue || distinct == 1;
            var offset = 0;
            for (var group = 0; group < distinct; group++)
            {
                budget.Checkpoint();
                var segment = new ArraySegment<byte[]>(ordered, offset, counts[group]);
                ReadOnlySpan<byte[]> references = segment;
                var prefixLength = 0;
                var prefix = fullMetadata || references.Length > 1
                    ? GetCommonPrefix(references, budget, fullMetadata, out prefixLength) : [];
                // A retained prefix already proves the second byte is shared.
                buckets[group] = new(firstBytes[group], segment, prefix,
                    fullMetadata && prefixLength == 0 ? GetDistinctSecondBytes(references, budget) : null,
                    useDiscriminator ? CreatePrefixDiscriminator(references, prefixLength, budget) : default);
                offset += segment.Count;
            }
            var firstByteSearch = packedFacts?.FirstBytes ?? PreparedByteSearch.Create(firstBytes[..distinct], budget);
            var result = new AsciiExactLiteralSearchData(firstByteSearch, buckets, indexByByte, shortest, longest);
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8AlternateLiteralOverlapKind GetLiteralOverlap(byte[][] literals,
        in AsciiExactLiteralSearchData data, Utf8ConstructionBudget budget)
    {
        const Utf8AlternateLiteralOverlapKind both = Utf8AlternateLiteralOverlapKind.SameStartPrefix |
            Utf8AlternateLiteralOverlapKind.ProperStart;
        budget.Checkpoint();
        var overlap = Utf8AlternateLiteralOverlapKind.None;
        if (literals.Length < 2) return overlap;
        if (data.ShortestLength == 0)
        {
            // Exact search canonicalizes the unconditional family to one
            // empty bucket. The caller still has the original alternatives.
            foreach (var literal in literals)
            {
                budget.Checkpoint();
                if (literal.Length > 1) return both;
                if (literal.Length == 1) overlap = Utf8AlternateLiteralOverlapKind.SameStartPrefix;
            }
            return overlap;
        }

        // A complete one-byte suffix needs only its existing head bucket.
        foreach (var literal in literals)
        {
            budget.Checkpoint();
            if (literal.Length > 1 && data.FindBucket(literal[^1]) >= 0)
            {
                overlap = Utf8AlternateLiteralOverlapKind.ProperStart;
                break;
            }
        }
        if (overlap == Utf8AlternateLiteralOverlapKind.ProperStart && data.Buckets.Length == literals.Length)
            return overlap;

        foreach (var bucket in data.Buckets)
        {
            budget.Checkpoint();
            var group = bucket.Literals;
            for (var index = 0; index < group.Length; index++)
            {
                budget.Checkpoint();
                var literal = group[index];
                if ((overlap & Utf8AlternateLiteralOverlapKind.SameStartPrefix) == 0)
                {
                    for (var next = index + 1; next < group.Length; next++)
                    {
                        budget.Checkpoint();
                        var alternate = group[next];
                        if (literal.Length == alternate.Length || !HaveCommonLiteralPrefix(literal, alternate, budget)) continue;
                        overlap |= Utf8AlternateLiteralOverlapKind.SameStartPrefix;
                        break;
                    }
                }
                if ((overlap & Utf8AlternateLiteralOverlapKind.ProperStart) == 0 && literal.Length > 2 &&
                    HasProperStartOverlap(literal, data, budget))
                    overlap |= Utf8AlternateLiteralOverlapKind.ProperStart;
                if (overlap == both) return overlap;
            }
        }

        return overlap;
    }

    private static bool HasProperStartOverlap(ReadOnlySpan<byte> literal,
        in AsciiExactLiteralSearchData data, Utf8ConstructionBudget budget)
    {
        var firstBytes = data.FirstByteSearch;
        var interior = literal[1..^1];
        var offset = 0;
        while (offset < interior.Length)
        {
            budget.Checkpoint();
            var length = Math.Min(2048, interior.Length - offset);
            var relative = firstBytes.IndexOf(interior.Slice(offset, length));
            if (relative < 0)
            {
                offset += length;
                continue;
            }

            offset += relative;
            var bucket = data.Buckets[data.FindBucket(interior[offset])];
            var suffix = literal[(offset + 1)..];
            foreach (var alternate in bucket.Literals)
            {
                budget.Checkpoint();
                if (HaveCommonLiteralPrefix(suffix, alternate, budget)) return true;
            }
            offset++;
        }
        return false;
    }


    // The overlap proof needs either literal to prefix the other.
    internal static bool HaveCommonLiteralPrefix(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second,
        Utf8ConstructionBudget budget)
    {
        var common = Math.Min(first.Length, second.Length);
        for (var offset = 0; offset < common;)
        {
            budget.Checkpoint();
            var length = Math.Min(2048, common - offset);
            if (!first.Slice(offset, length).SequenceEqual(second.Slice(offset, length))) return false;
            offset += length;
        }
        return true;
    }

    private static byte[] GetCommonPrefix(ReadOnlySpan<byte[]> literals, Utf8ConstructionBudget budget, bool retain, out int prefixLength)
    {
        var first = literals[0];
        var length = first.Length;
        for (var index = 1; index < literals.Length && length > 1; index++)
        {
            budget.Checkpoint();
            var other = literals[index];
            var limit = Math.Min(length, other.Length);
            var common = 0;
            while (common < limit)
            {
                budget.Checkpoint();
                if (first[common] != other[common]) break;
                common++;
            }
            length = common;
        }
        prefixLength = length <= 1 ? 0 : length;
        if (prefixLength == 0 || !retain) return [];
        // Every bucket already holds its immutable first literal.
        if (length == first.Length) return first;
        var prefix = budget.AllocateArray<byte>(length, false);
        budget.Checkpoint();
        first.AsSpan(0, length).CopyTo(prefix);
        return prefix;
    }

    private static byte[]? GetDistinctSecondBytes(ReadOnlySpan<byte[]> literals, Utf8ConstructionBudget budget)
    {
        if (literals.Length <= 1) return null;
        Span<bool> seen = stackalloc bool[256];
        Span<byte> values = stackalloc byte[256];
        budget.Checkpoint();
        seen.Clear();
        var count = 0;
        foreach (var literal in literals)
        {
            budget.Checkpoint();
            if (literal.Length <= 1) return null;
            var value = literal[1];
            if (seen[value]) continue;
            seen[value] = true;
            values[count++] = value;
        }
        if (count <= 1) return null;
        var owned = budget.AllocateArray<byte>(count, false);
        budget.Checkpoint();
        values[..count].CopyTo(owned);
        return owned;
    }

    private static AsciiExactLiteralPrefixDiscriminator CreatePrefixDiscriminator(ReadOnlySpan<byte[]> literals, int prefixLength,
        Utf8ConstructionBudget budget)
    {
        if (literals.Length <= 1 || literals.Length > 256 || prefixLength <= 0) return default;
        var shortest = PreparedMultiLiteralConstruction.GetShortestLength(literals, budget);
        if (prefixLength >= shortest) return default;
        Span<bool> seen = stackalloc bool[256];
        budget.Checkpoint();
        seen.Clear();
        foreach (var literal in literals)
        {
            budget.Checkpoint();
            var value = literal[prefixLength];
            if (seen[value]) return default;
            seen[value] = true;
        }
        var map = budget.AllocateArray<ushort>(256, false);
        for (var index = 0; index < literals.Length; index++)
        {
            budget.Checkpoint();
            map[literals[index][prefixLength]] = (ushort)(index + 1);
        }
        return new(prefixLength, map);
    }
}

[Flags]
internal enum Utf8AlternateLiteralOverlapKind : byte
{
    None = 0,
    SameStartPrefix = 1,
    ProperStart = 2,
}
