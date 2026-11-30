namespace Lokad.Utf8Regex.Internal.Search;

internal readonly partial struct PreparedMultiLiteralTrieSearch
{
    // Temporary value rows replace separately allocated nodes and dictionaries.
    // Each node's sibling chain is bounded by the 256-byte alphabet.
    private readonly record struct ConstructionNode(int FirstEdge, int TerminalOrder, int TerminalLength);
    private readonly record struct ConstructionEdge(byte Key, int Child, int Next);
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
            using var edges = Utf8ConstructionBuffer<ConstructionEdge>.Create(budget);
            nodes.Add(new(-1, -1, 0));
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
                    var edgeIndex = parent.FirstEdge;
                    while (edgeIndex >= 0)
                    {
                        budget.Checkpoint();
                        if (edges[edgeIndex].Key == key) break;
                        edgeIndex = edges[edgeIndex].Next;
                    }
                    if (edgeIndex < 0)
                    {
                        var child = nodes.Count;
                        nodes.Add(new(-1, -1, 0));
                        edgeIndex = edges.Count;
                        edges.Add(new(key, child, parent.FirstEdge));
                        nodes[nodeIndex] = parent with { FirstEdge = edgeIndex };
                    }
                    nodeIndex = edges[edgeIndex].Child;
                }
                budget.Checkpoint();
                var terminal = nodes[nodeIndex];
                if (terminal.TerminalOrder < 0 || order < terminal.TerminalOrder)
                    nodes[nodeIndex] = terminal with { TerminalOrder = order, TerminalLength = literal.Length };
            }

            var flattened = budget.AllocateArray<PreparedMultiLiteralTrieNode>(nodes.Count, false);
            var keys = budget.AllocateArray<byte>(edges.Count, false);
            var children = budget.AllocateArray<int>(edges.Count, false);
            budget.Checkpoint();
            Span<ConstructionChild> ordered = stackalloc ConstructionChild[256];
            var edgeStart = 0;
            for (var index = 0; index < nodes.Count; index++)
            {
                budget.Checkpoint();
                var node = nodes[index];
                var count = 0;
                for (var edgeIndex = node.FirstEdge; edgeIndex >= 0; edgeIndex = edges[edgeIndex].Next)
                {
                    budget.Checkpoint();
                    var edge = edges[edgeIndex];
                    ordered[count++] = new(edge.Key, edge.Child);
                }
                Utf8ConstructionSort.Sort(ordered[..count], static (left, right) => left.Key.CompareTo(right.Key), budget);
                budget.Checkpoint();
                for (var child = 0; child < count; child++)
                {
                    keys[edgeStart + child] = ordered[child].Key;
                    children[edgeStart + child] = ordered[child].Child;
                }
                flattened[index] = new(edgeStart, count, node.TerminalOrder, node.TerminalLength);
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
