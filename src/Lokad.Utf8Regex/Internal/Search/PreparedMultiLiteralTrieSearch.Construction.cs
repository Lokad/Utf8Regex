namespace Lokad.Utf8Regex.Internal.Search;

internal readonly partial struct PreparedMultiLiteralTrieSearch
{
    // Every non-root node owns one incoming edge. Store its byte and sibling
    // link with the node during construction. A sibling chain has at most 256 keys.
    private readonly record struct ConstructionNode(byte Key, int FirstChild, int NextSibling, int TerminalOrder);
    private readonly record struct ConstructionChild(byte Key, int Child);

    public static PreparedMultiLiteralTrieSearch Create(byte[][] literals)
    {
        // No runtime route reads the root map of an empty trie.
        if (literals.Length == 0) return new(default, [], null, int.MaxValue);
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            using var nodes = Utf8ConstructionBuffer<ConstructionNode>.Create(budget);
            nodes.Add(new(0, -1, -1, -1));
            var shortestLength = int.MaxValue;
            for (var order = 0; order < literals.Length; order++)
            {
                budget.Checkpoint();
                var literal = literals[order];
                shortestLength = Math.Min(shortestLength, literal.Length);
                var nodeIndex = 0;
                foreach (var key in literal)
                {
                    budget.Checkpoint();
                    var parent = nodes[nodeIndex];
                    var child = parent.FirstChild;
                    while (child >= 0)
                    {
                        budget.Checkpoint();
                        var candidate = nodes[child];
                        if (candidate.Key == key) break;
                        child = candidate.NextSibling;
                    }
                    if (child < 0)
                    {
                        child = nodes.Count;
                        nodes.Add(new(key, -1, parent.FirstChild, -1));
                        nodes[nodeIndex] = parent with { FirstChild = child };
                    }
                    nodeIndex = child;
                }
                budget.Checkpoint();
                var terminal = nodes[nodeIndex];
                if (terminal.TerminalOrder < 0 || order < terminal.TerminalOrder)
                    nodes[nodeIndex] = terminal with { TerminalOrder = order };
            }

            var flattened = budget.AllocateArray<PreparedMultiLiteralTrieNode>(nodes.Count, false);
            var keys = budget.AllocateArray<byte>(nodes.Count - 1, false);
            var children = budget.AllocateArray<int>(nodes.Count - 1, false);
            budget.Checkpoint();
            Span<ConstructionChild> ordered = stackalloc ConstructionChild[256];
            var edgeStart = 0;
            for (var index = 0; index < nodes.Count; index++)
            {
                budget.Checkpoint();
                var node = nodes[index];
                var count = 0;
                for (var child = node.FirstChild; child >= 0;)
                {
                    budget.Checkpoint();
                    var descendant = nodes[child];
                    ordered[count++] = new(descendant.Key, child);
                    child = descendant.NextSibling;
                }
                Utf8ConstructionSort.Sort(ordered[..count], static (left, right) => left.Key.CompareTo(right.Key), budget);
                budget.Checkpoint();
                for (var child = 0; child < count; child++)
                {
                    keys[edgeStart + child] = ordered[child].Key;
                    children[edgeStart + child] = ordered[child].Child;
                }
                var terminalLength = node.TerminalOrder < 0 ? 0 : literals[node.TerminalOrder].Length;
                flattened[index] = new(edgeStart, count, node.TerminalOrder, terminalLength);
                edgeStart += count;
            }

            var rootKeys = keys.AsSpan(0, flattened[0].EdgeCount);
            var rootMap = budget.AllocateArray<int>(256, false);
            budget.Checkpoint();
            Array.Fill(rootMap, -1);
            for (var index = 0; index < rootKeys.Length; index++) rootMap[rootKeys[index]] = children[index];
            var storage = budget.AllocateObject((flattened, keys, children),
                static arrays => new Storage(arrays.flattened, arrays.keys, arrays.children));
            var result = new PreparedMultiLiteralTrieSearch(PreparedByteSearch.Create(rootKeys), rootMap, storage, shortestLength);
            scope.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }
}
