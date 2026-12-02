namespace Lokad.Utf8Regex.Internal.Search;

internal readonly partial struct PreparedLiteralSetSearch
{
    private PreparedLiteralSetSearch(AsciiExactLiteralSearchData data, PreparedLiteralSetUniqueAnchor? anchor,
        PreparedMultiLiteralTrieSearch trie, PreparedLiteralSetStrategy strategy)
    { SearchData = data; UniqueAnchor = anchor; MultiLiteral = trie; Strategy = strategy; }

    // Supplied search facts were built from these literals in their original order.
    public PreparedLiteralSetSearch(byte[][] literals, in PreparedMultiLiteralTrieSearch preparedTrie = default,
        (PreparedByteSearch FirstBytes, int Shortest, int Longest)? packedFacts = null, Utf8ConstructionBudget? budget = null)
    {
        if (literals.Length == 0)
        { this = new(AsciiSearch.CreateExactLiteralSearchData(literals), null, default, PreparedLiteralSetStrategy.Empty); return; }
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            var data = AsciiSearch.CreateExactLiteralSearchData(literals, fullMetadata: true, packedFacts, budget);
            this = Prepare(data, literals, preparedTrie, packedFacts.HasValue, budget);
            scope?.Complete();
        }
        finally { budget.LeaveDepth(); }
    }

    private static PreparedLiteralSetSearch Prepare(AsciiExactLiteralSearchData data, byte[][] literals,
        in PreparedMultiLiteralTrieSearch preparedTrie, bool hasPackedSearch, Utf8ConstructionBudget budget)
    {
        if (data.Buckets.Length == 1)
        {
            if (data.Buckets[0].CommonPrefix.Length > 1)
                return new(data, null, default, PreparedLiteralSetStrategy.SingleBucketPrefix);
            // Preserve first-byte selection for a varying second-byte family.
            // Its membership filter remains live, but the unused search tier is gone.
            if (data.Buckets[0].SecondByteCandidates is not null)
                return new(data, null, default, PreparedLiteralSetStrategy.Bucketed);
        }
        var count = 0;
        var singles = data.Buckets.Length > 0;
        foreach (var bucket in data.Buckets)
        {
            budget.Checkpoint();
            count = checked(count + bucket.Literals.Length);
            singles &= bucket.Literals.Length == 1;
        }
        if (singles) return new(data, null, default, PreparedLiteralSetStrategy.SingleLiteralBuckets);
        // The packed boundary search already finds candidates on long inputs.
        // Its short, multi-head fallback only needs the exact first-byte buckets.
        if (hasPackedSearch && data.Buckets.Length > 1)
            return new(data, null, default, PreparedLiteralSetStrategy.Bucketed);
        var anchor = CreateUniqueAnchor(data, count, budget);
        if (anchor.HasValue) return new(data, anchor, default, PreparedLiteralSetStrategy.UniqueAnchorByte);
        if (count < MultiLiteralThreshold || data.ShortestLength == 0)
            return new(data, null, default, PreparedLiteralSetStrategy.Bucketed);
        var trie = preparedTrie.StateCount > 0 ? preparedTrie : PreparedMultiLiteralTrieSearch.Create(literals);
        return new(data, null, trie, PreparedLiteralSetStrategy.MultiLiteralTrie);
    }

    private static PreparedLiteralSetUniqueAnchor? CreateUniqueAnchor(AsciiExactLiteralSearchData data, int count,
        Utf8ConstructionBudget budget)
    {
        if (data.ShortestLength <= 1 || count <= 1 || count > 256) return null;
        Span<byte> anchors = stackalloc byte[256];
        Span<bool> seen = stackalloc bool[256];
        for (var offset = 1; offset < data.ShortestLength; offset++)
        {
            budget.Checkpoint();
            seen.Clear();
            var used = 0;
            var duplicate = false;
            foreach (var bucket in data.Buckets)
            {
                budget.Checkpoint();
                foreach (var literal in bucket.Literals)
                {
                    budget.Checkpoint();
                    var value = literal[offset];
                    if (seen[value]) { duplicate = true; break; }
                    seen[value] = true;
                    anchors[used++] = value;
                }
                if (duplicate) break;
            }
            if (duplicate) continue;
            var map = budget.AllocateArray<ushort>(256, false);
            for (var bucketIndex = 0; bucketIndex < data.Buckets.Length; bucketIndex++)
            {
                budget.Checkpoint();
                var literals = data.Buckets[bucketIndex].Literals;
                for (var index = 0; index < literals.Length; index++)
                {
                    budget.Checkpoint();
                    map[literals[index][offset]] = (ushort)((bucketIndex << 8) | index);
                }
            }
            return new PreparedLiteralSetUniqueAnchor(offset, PreparedByteSearch.Create(anchors[..used]), map, data.ShortestLength);
        }
        return null;
    }
}
