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
                var emptyMap = budget.AllocateArray<short>(256, false);
                budget.Checkpoint();
                Array.Fill(emptyMap, (short)-1);
                emptyMap[0] = 0;
                var empty = new AsciiExactLiteralSearchData(PreparedByteSearch.FromOwnedValues([], null), emptyBuckets, emptyMap, 0, 0);
                scope?.Complete();
                return empty;
            }

            Span<short> indexByByte = stackalloc short[256];
            var groupCapacity = Math.Min(literals.Length, indexByByte.Length);
            Span<int> counts = stackalloc int[groupCapacity];
            Span<byte> firstBytes = stackalloc byte[groupCapacity];
            budget.Checkpoint();
            indexByByte.Fill(-1);
            counts.Clear();
            short distinct = 0; // At most one bucket per byte value.
            var contiguous = true;
            foreach (var literal in literals)
            {
                budget.Checkpoint();
                var first = literal[0];
                var group = indexByByte[first];
                if (group < 0)
                {
                    group = distinct++;
                    indexByByte[first] = group;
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
            var map = budget.AllocateArray<short>(256, false);
            budget.Checkpoint();
            indexByByte.CopyTo(map);
            var firstByteSearch = packedFacts?.FirstBytes ?? PreparedByteSearch.Create(firstBytes[..distinct], budget);
            var result = new AsciiExactLiteralSearchData(firstByteSearch, buckets, map, shortest, longest);
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    internal static bool HasProperStartLiteralOverlap(ReadOnlySpan<byte> literal, ReadOnlySpan<byte> alternate)
    {
        if (literal.Length <= 1) return false;
        if (alternate.IsEmpty) return true;
        // An overlap needs the first byte of the other literal. Search bounded
        // blocks and compare only the suffixes which can actually overlap.
        var interior = literal[1..];
        while (!interior.IsEmpty)
        {
            Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(2048, interior.Length);
            var found = interior[..length].IndexOf(alternate[0]);
            if (found >= 0)
            {
                if (HaveCommonLiteralPrefix(interior[found..], alternate)) return true;
                length = found + 1;
            }
            interior = interior[length..];
        }
        return false;
    }

    // The overlap proof needs either literal to prefix the other.
    internal static bool HaveCommonLiteralPrefix(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        var common = Math.Min(first.Length, second.Length);
        for (var offset = 0; offset < common;)
        {
            Utf8ConstructionScope.Checkpoint();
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
