using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

// Required literal families guide native search. Clean alternatives keep their
// byte-sorted branches; dirty top-level alternatives keep a whole family
// that covers a mandatory family in every branch. Families are disjunctions:
// intersecting individual members cannot prove that a match contains one.
// A required positive assertion can contribute bytes elsewhere in the subject.
// Negative assertions and opaque nodes contribute nothing. Selection uses UTF-8
// byte length as a heuristic, never as a scalar matching width or an origin.
internal static class Utf8OwnedRequiredLiterals
{
    private struct Frame(Utf8TreeNode node, int childCount)
    {
        internal readonly Utf8TreeNode Node = node;
        internal readonly int ChildCount = childCount;
        internal int NextChild;
    }

    public static byte[][]? FindBestRequiredLiteralFamily(Utf8TreeNode node)
    {
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        var top = UnwrapStructuralNode(node, budget);

        using var arena = Utf8ConstructionArena.Create(budget);
        byte[][]? selected;
        if (top.Kind == Utf8TreeNodeKind.Alternate)
            selected = UnionCleanBranches(top, budget, arena) ?? BestCommonFamily(top, budget, arena);
        else
        {
            using var families = Utf8ConstructionBuffer<byte[][]>.Create(budget);
            CollectInto(node, families, false, budget, arena);
            selected = families.Count == 0 ? null : BestByTotalLength(families, budget);
        }
        if (selected is null) return null;
        // Candidate arrays remain scratch. Copy only the selected family into a
        // transferred payload, admitting overlap with the still-live candidates.
        var result = budget.AllocateArray<byte[]>(selected.Length, false);
        budget.Checkpoint();
        selected.AsSpan().CopyTo(result);
        scope.Complete();
        return result;

        static byte[][] BestByTotalLength(Utf8ConstructionBuffer<byte[][]> families, Utf8ConstructionBudget budget)
        {
            var best = families[0];
            var bestScore = TotalLength(best, budget);
            for (var i = 1; i < families.Count; i++)
            {
                budget.Checkpoint();
                var candidate = families[i];
                var score = TotalLength(candidate, budget);
                // For equal one-byte exact filters, the rarer byte is more
                // likely to reject the subject before candidate discovery.
                if (score > bestScore || score == bestScore &&
                    candidate is [[< 128 and var value]] && best is [[< 128 and var prior]] &&
                    AsciiSearch.GetAsciiFrequencyRank(value) < AsciiSearch.GetAsciiFrequencyRank(prior))
                {
                    best = candidate;
                    bestScore = score;
                }
            }
            return best;
        }

        static long TotalLength(byte[][] family, Utf8ConstructionBudget budget)
        {
            long total = 0;
            foreach (var member in family) { budget.Checkpoint(); total += member.Length; }
            return total;
        }

        static void CollectInto(Utf8TreeNode node, Utf8ConstructionBuffer<byte[][]> families,
            bool branch, Utf8ConstructionBudget budget, Utf8ConstructionArena arena)
        {
            var childCount = RequiredChildCount(node);
            if (childCount == 0)
            {
                CollectTerminal(node);
                return;
            }

            // Structural nodes delegate to their children. Only those nodes
            // need continuations; terminal facts are collected at their own depth.
            using var frames = Utf8ConstructionFrames<Frame>.Create(budget, new(node, childCount));
            while (frames.Count != 0)
            {
                budget.Checkpoint();
                ref var frame = ref frames.Peek();
                if (frame.NextChild == frame.ChildCount)
                {
                    frames.Pop();
                    continue;
                }

                var child = frame.Node.Child(frame.NextChild++);
                childCount = RequiredChildCount(child);
                if (childCount == 0) CollectTerminal(child);
                else frames.Push(new(child, childCount));
            }

            void CollectTerminal(Utf8TreeNode terminal)
            {
                budget.EnterDepth();
                try
                {
                    budget.Checkpoint();
                    switch (terminal.Kind)
                    {
                        case Utf8TreeNodeKind.One when Utf8OwnedFindOptimizations.IsExactLiteral(terminal):
                            var one = arena.Allocate<byte[]>(1, false);
                            one[0] = budget.EncodeUtf8([terminal.Ch]);
                            families.Add(one);
                            break;
                        case Utf8TreeNodeKind.Multi when Utf8OwnedFindOptimizations.IsExactLiteral(terminal):
                            var multi = arena.Allocate<byte[]>(1, false);
                            multi[0] = terminal.LiteralUtf8 ?? budget.EncodeUtf8(terminal.Str);
                            families.Add(multi);
                            break;
                        case Utf8TreeNodeKind.Alternate:
                            var union = UnionCleanBranches(terminal, budget, arena);
                            if (union is not null) families.Add(union);
                            break;
                        case Utf8TreeNodeKind.Oneloop:
                        case Utf8TreeNodeKind.Onelazy:
                        case Utf8TreeNodeKind.Setloop:
                        case Utf8TreeNodeKind.Setlazy:
                            if (!branch && terminal.N > 1 && (!terminal.IsUnboundedRepeat || terminal.M > 1)) families.Clear();
                            break;
                    }
                }
                finally { budget.LeaveDepth(); }
            }

            static int RequiredChildCount(Utf8TreeNode current) => current.Kind switch
            {
                Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic or Utf8TreeNodeKind.Concatenate => current.ChildCount,
                Utf8TreeNodeKind.PositiveLookaround when current.ChildCount == 1 => 1,
                Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop when current.M > 0 && current.ChildCount == 1 => 1,
                _ => 0,
            };
        }

        static byte[][]? UnionCleanBranches(Utf8TreeNode node, Utf8ConstructionBudget budget, Utf8ConstructionArena arena)
        {
            if (node.ChildCount == 0) return null;
            using var result = Utf8ConstructionBuffer<byte[]>.Create(budget);
            for (var i = 0; i < node.ChildCount; i++)
            {
                budget.Checkpoint();
                var literal = BranchBytes(node.Child(i), budget);
                if (literal is null) return null;
                result.Add(literal);
            }
            result.Sort(CompareBytes);
            return arena.Take(result, false);
        }

        static int CompareBytes(byte[] left, byte[] right)
        {
            Utf8ConstructionScope.Checkpoint();
            return left.AsSpan().SequenceCompareTo(right);
        }

        static byte[][]? BestCommonFamily(Utf8TreeNode node, Utf8ConstructionBudget budget, Utf8ConstructionArena arena)
        {
            if (node.ChildCount == 0) return null;
            using var candidates = Utf8ConstructionBuffer<byte[][]>.Create(budget);
            CollectInto(node.Child(0), candidates, true, budget, arena);
            for (var branch = 1; branch < node.ChildCount && candidates.Count != 0; branch++)
            {
                budget.Checkpoint();
                using var families = Utf8ConstructionBuffer<byte[][]>.Create(budget);
                CollectInto(node.Child(branch), families, true, budget, arena);
                var kept = 0;
                for (var index = 0; index < candidates.Count; index++)
                {
                    budget.Checkpoint();
                    var candidate = candidates[index];
                    var covered = false;
                    foreach (var family in families)
                    {
                        budget.Checkpoint();
                        if (Covers(candidate, family)) { covered = true; break; }
                    }
                    if (covered) candidates[kept++] = candidate;
                }
                while (candidates.Count > kept) { budget.Checkpoint(); candidates.Pop(); }
            }
            return candidates.Count == 0 ? null : BestByTotalLength(candidates, budget);

            // A candidate disjunction covers a branch when it contains every
            // member of at least one mandatory family of that branch. Sorted
            // borrowed arrays permit a metered merge without flattening maps.
            static bool Covers(byte[][] candidate, byte[][] required)
            {
                if (candidate.Length == 0 || required.Length == 0) return false;
                var index = 0;
                foreach (var member in required)
                {
                    while (index < candidate.Length)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var order = CompareBytes(candidate[index], member);
                        if (order > 0) return false;
                        if (order == 0) break;
                        index++;
                    }
                    if (index == candidate.Length) return false;
                }
                return true;
            }
        }

        static Utf8TreeNode UnwrapStructuralNode(Utf8TreeNode node, Utf8ConstructionBudget budget)
        {
            // This walk never returns to a parent. Keep depth admission without storing ancestors.
            var parentDepth = budget.Depth;
            try
            {
                while (true)
                {
                    budget.EnterDepth();
                    budget.Checkpoint();
                    if (node.Kind is not (Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic) || node.ChildCount != 1)
                        return node;
                    node = node.Child(0);
                }
            }
            finally
            {
                while (budget.Depth > parentDepth) budget.LeaveDepth();
            }
        }

        static byte[]? BranchBytes(Utf8TreeNode node, Utf8ConstructionBudget budget)
        {
            node = UnwrapStructuralNode(node, budget);
            return node.Kind switch
            {
                Utf8TreeNodeKind.One when Utf8OwnedFindOptimizations.IsExactLiteral(node) => budget.EncodeUtf8([node.Ch]),
                Utf8TreeNodeKind.Multi when Utf8OwnedFindOptimizations.IsExactLiteral(node) => node.LiteralUtf8 ?? budget.EncodeUtf8(node.Str),
                _ => null,
            };
        }
    }
}
