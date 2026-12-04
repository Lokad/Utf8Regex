using System.Text;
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
    // The forward emitter supplies exact byte widths for unfolded leaves.
    // A short clean choice can be scored before allocating any of its bytes.
    internal struct LeafSelection
    {
        private Utf8TreeNode? _candidate;
        private long _score;
        private byte? _ascii;
        private Utf8TreeNode? _longestTextLiteral;
        private int _longestTextLength;
        private bool _inTextRun;
        private bool _needsLongestTextWalk;
        private bool _unknown;

        internal readonly bool IsKnown => !_unknown;

        internal readonly (Utf8TreeNode? Literal, int Length, bool IsLongestTextLiteral, bool NoLongestText) Result =>
            (_candidate, checked((int)_score), !_needsLongestTextWalk && _candidate is not null &&
                ReferenceEquals(_candidate, _longestTextLiteral), !_needsLongestTextWalk && _longestTextLiteral is null);

        // The text search reads only the root concatenation's direct children.
        // Captures can supply a required leaf but break a direct text run.
        internal void ObserveText(Utf8TreeNode node)
        {
            if (_needsLongestTextWalk) return;
            if (node.Kind != Utf8TreeNodeKind.One &&
                node is not { Kind: Utf8TreeNodeKind.Multi, HasLiteralText: true })
            {
                if (node.Kind != Utf8TreeNodeKind.Empty) _inTextRun = false;
                return;
            }
            if (node.MatchCaseInsensitive || _inTextRun)
            {
                _needsLongestTextWalk = true;
                return;
            }
            var length = node.Kind == Utf8TreeNodeKind.One ? 1 : node.LiteralText.Length;
            _inTextRun = length != 0;
            // Independent runs keep the first spelling on ties.
            if (length <= _longestTextLength) return;
            _longestTextLiteral = node;
            _longestTextLength = length;
        }

        internal void Observe(Utf8TreeNode node, Utf8OwnedFindOptimizations.ByteWidth width, Utf8ConstructionBudget budget)
        {
            _unknown = _unknown ? !TryResume(node) : !TryObserve(node, width, budget);
        }

        private bool TryObserve(Utf8TreeNode node, Utf8OwnedFindOptimizations.ByteWidth width,
            Utf8ConstructionBudget budget)
        {
            while (node is { Kind: Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group, ChildCount: 1 })
                node = node.Child(0);
            if (node.Kind == Utf8TreeNodeKind.Alternate)
            {
                long score = 0;
                for (var index = 0; index < node.ChildCount; index++)
                {
                    budget.Checkpoint();
                    var length = ShortAsciiLength(node.Child(index));
                    if (length == 0) return false;
                    score += length;
                }
                if (PreferScore(score, null, ref _score, ref _ascii)) _candidate = node;
                return true;
            }
            if (node.ChildCount != 0)
            {
                // RequiredChildCount also stops at a zero-minimum repeat.
                // Its body cannot contribute to or reset this selection.
                return !budget.HasActiveCheckpoint &&
                    node is { Kind: Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop, M: 0 };
            }
            if (node.Kind is Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi)
            {
                if (node.MatchCaseInsensitive) return false;
                if (!width.IsFixed || width.Minimum <= 0) return true;
                var ascii = SingleAsciiByte(node, width.Minimum);
                if (PreferScore(width.Minimum, ascii, ref _score, ref _ascii)) _candidate = node;
            }
            else if (IsResettingAtom(node)) Reset();
            return true;
        }

        private bool TryResume(Utf8TreeNode node)
        {
            // The common collector discards every earlier literal at this
            // atom, even if a previous compound needed its own traversal.
            if (!IsResettingAtom(node)) return false;
            Reset();
            return true;
        }

        private static bool IsResettingAtom(Utf8TreeNode node) =>
            node.Kind is Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy or
                Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy && ResetsSelection(node);

        private void Reset()
        {
            _candidate = null;
            _score = 0;
            _ascii = null;
        }
    }

    internal static (byte[]? Literal, byte[][]? Alternatives) MaterializeSelection(Utf8TreeNode? node,
        int length, Utf8ConstructionBudget budget) => node is { Kind: Utf8TreeNodeKind.Alternate }
            ? (null, CreateCleanBranches(node, budget))
            : (EncodeLiteral(node, length, budget), null);

    private static byte[]? EncodeLiteral(Utf8TreeNode? node, int length, Utf8ConstructionBudget budget)
    {
        if (node is null) return null;
        if (node.LiteralUtf8 is { } utf8) return utf8;
        ReadOnlySpan<char> text = node.Kind == Utf8TreeNodeKind.One ? [node.Ch] : node.LiteralText.Span;
        return budget.EncodeUtf8(text, length);
    }

    private static byte? SingleAsciiByte(Utf8TreeNode node, int length)
    {
        if (length != 1) return null;
        int value = node.LiteralUtf8 is { } utf8 ? utf8[0] : node.Kind == Utf8TreeNodeKind.One ? node.Ch : node.LiteralText.Span[0];
        return value < 128 ? (byte)value : null;
    }

    private static bool ResetsSelection(Utf8TreeNode repeat) =>
        repeat.N > 1 && (!repeat.IsUnboundedRepeat || repeat.M > 1);

    private static int ShortAsciiLength(Utf8TreeNode node) => node switch
    {
        { Kind: Utf8TreeNodeKind.One, MatchCaseInsensitive: false, Ch: < (char)128 } => 1,
        { Kind: Utf8TreeNodeKind.Multi, MatchCaseInsensitive: false, LiteralText: { Length: > 0 and <= 256 } text }
            when node.IsSourceAsciiLiteral || Ascii.IsValid(text.Span) => text.Length,
        { Kind: Utf8TreeNodeKind.Multi, MatchCaseInsensitive: false, LiteralUtf8: { Length: > 0 and <= 256 } bytes }
            when Ascii.IsValid(bytes) => bytes.Length,
        _ => 0,
    };

    private static int RequiredChildCount(Utf8TreeNode node) => node.Kind switch
    {
        Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic or Utf8TreeNodeKind.Concatenate => node.ChildCount,
        Utf8TreeNodeKind.PositiveLookaround when node.ChildCount == 1 => 1,
        Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop when node.M > 0 && node.ChildCount == 1 => 1,
        _ => 0,
    };

    // For equal one-byte exact filters, the rarer byte is more likely
    // to reject the subject before candidate discovery.
    private static bool PreferScore(long score, byte? ascii, ref long bestScore, ref byte? bestAscii)
    {
        if (score > bestScore || score == bestScore && ascii is byte value && bestAscii is byte prior &&
            AsciiSearch.GetAsciiFrequencyRank(value) < AsciiSearch.GetAsciiFrequencyRank(prior))
        {
            bestScore = score;
            bestAscii = ascii;
            return true;
        }
        return false;
    }

    private struct Frame(Utf8TreeNode node, int childCount)
    {
        internal readonly Utf8TreeNode Node = node;
        internal readonly int ChildCount = childCount;
        internal int NextChild;
    }

    public static (byte[]? Literal, byte[][]? Alternatives) FindBestRequiredLiterals(Utf8TreeNode node,
        Utf8ConstructionBudget? budget = null)
    {
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var depth = budget.Depth;
        var published = false;
        try
        {
            var result = FindCore(node, budget);
            published = result.Literal is not null || result.Alternatives is not null;
            if (published) scope?.Complete();
            return result;
        }
        finally
        {
            // A declined or interrupted proof transfers no loans.
            if (!published && scope is null) budget.Rollback(slots, bytes, depth);
        }
    }

    private static (byte[]? Literal, byte[][]? Alternatives) FindCore(Utf8TreeNode node, Utf8ConstructionBudget budget)
    {
        ulong candidateVectorBytes = 0;
        var (literal, family) = CollectRoot(node);
        if (literal is null && family is null) return default;
        if (family is [var member]) literal = member;
        var alternatives = family is { Length: > 1 } ? family : null;
        // All candidate vectors already have a loan. The selected vector
        // keeps its original loan, including when borrowed from a child.
        if (alternatives is not null)
            candidateVectorBytes -= Utf8ConstructionBudget.ArrayBytes<byte[]>(alternatives.Length);
        budget.Checkpoint();
        budget.ReleaseBytes(candidateVectorBytes);
        return (literal, alternatives);

        (byte[]? Literal, byte[][]? Family) CollectRoot(Utf8TreeNode root)
        {
            var parentDepth = budget.Depth;
            Utf8TreeNode body;
            try
            {
                body = EnterStructuralWrappers(root, budget);
                if (body.Kind != Utf8TreeNodeKind.Alternate) return Collect(body);
                budget.EnterDepth();
                budget.Checkpoint();
            }
            finally
            {
                while (budget.Depth > parentDepth) budget.LeaveDepth();
            }
            // Top-level alternatives compare branches at the caller's depth.
            // A sequence in the first arm already rules out a clean union.
            // Its singleton proof can intersect other shallow arms in place.
            if (TryIntersectSingletons(body, budget, out var common)) return (common, null);
            return (null, UnionCleanBranches(body) ?? BestCommonFamily(body));
        }

        static bool PreferFamily(ReadOnlySpan<byte[]> candidate, Utf8ConstructionBudget budget,
            ref long bestScore, ref byte? bestAscii)
        {
            long score = 0;
            foreach (var member in candidate)
            {
                budget.Checkpoint();
                score += member.Length;
            }
            byte? ascii = candidate is [[< 128 and var single]] ? single : null;
            return PreferScore(score, ascii, ref bestScore, ref bestAscii);
        }

        // Only the alternative intersection needs every family in a branch.
        (byte[]? Literal, byte[][]? Family) Collect(Utf8TreeNode node,
            Utf8ConstructionBuffer<byte[][]>? branchFamilies = null)
        {
            Utf8TreeNode? bestLiteral = null;
            byte[][]? bestFamily = null;
            long bestScore = -1;
            byte? bestAscii = null;
            var childCount = RequiredChildCount(node);
            if (childCount == 0)
            {
                CollectTerminal(node);
                return Finish();
            }

            // A shallow sequence with nested compounds can resume from
            // locals. Only deeper continuations need an admitted buffer.
            var rootFrame = new Frame(node, childCount);
            Frame firstChild = default;
            Frame secondChild = default;
            Utf8ConstructionFrames<Frame>? continuations = null;
            var entryDepth = budget.Depth;
            budget.EnterDepth();
            var depth = 0;
            try
            {
                while (true)
                {
                    budget.Checkpoint();
                    ref var frame = ref CurrentFrame(depth, ref rootFrame, ref firstChild, ref secondChild, continuations);
                    if (frame.NextChild == frame.ChildCount)
                    {
                        if (depth == 0) break;
                        if (depth < 3) budget.LeaveDepth();
                        else continuations.GetValueOrDefault().Pop();
                        depth--;
                        continue;
                    }

                    var child = frame.Node.Child(frame.NextChild++);
                    childCount = RequiredChildCount(child);
                    if (childCount == 0)
                    {
                        CollectTerminal(child);
                        continue;
                    }

                    var childFrame = new Frame(child, childCount);
                    if (depth < 2)
                    {
                        budget.EnterDepth();
                        if (depth == 0) firstChild = childFrame;
                        else secondChild = childFrame;
                    }
                    else if (continuations is { } frames) frames.Push(childFrame);
                    else continuations = Utf8ConstructionFrames<Frame>.Create(budget, childFrame);
                    depth++;
                }
            }
            finally
            {
                continuations?.Dispose();
                while (budget.Depth > entryDepth) budget.LeaveDepth();
            }
            return Finish();

            static ref Frame CurrentFrame(int depth, ref Frame root, ref Frame firstChild, ref Frame secondChild,
                Utf8ConstructionFrames<Frame>? continuations)
            {
                if (depth == 0) return ref root;
                if (depth == 1) return ref firstChild;
                if (depth == 2) return ref secondChild;
                return ref continuations.GetValueOrDefault().Peek();
            }

            (byte[]? Literal, byte[][]? Family) Finish()
            {
                if (bestLiteral is not { } literal) return (null, bestFamily);
                return (EncodeLiteral(literal, checked((int)bestScore), budget), null);
            }

            void RecordFamily(byte[][] candidate)
            {
                if (branchFamilies is not null) branchFamilies.Add(candidate);
                else if (PreferFamily(candidate, budget, ref bestScore, ref bestAscii))
                {
                    bestLiteral = null;
                    bestFamily = candidate;
                }
            }

            void RecordLiteral(Utf8TreeNode node, ReadOnlySpan<char> text)
            {
                var utf8 = node.LiteralUtf8;
                if (branchFamilies is not null)
                {
                    var member = budget.AllocateArray<byte[]>(1, false);
                    candidateVectorBytes += Utf8ConstructionBudget.ArrayBytes<byte[]>(1);
                    member[0] = utf8 ?? (node.IsSourceAsciiLiteral ? budget.EncodeUtf8(text, text.Length) : budget.EncodeUtf8(text));
                    branchFamilies.Add(member);
                    return;
                }
                var length = utf8?.Length ?? (node.IsSourceAsciiLiteral ? text.Length : budget.GetUtf8ByteCount(text));
                budget.Checkpoint();
                var ascii = SingleAsciiByte(node, length);
                if (PreferScore(length, ascii, ref bestScore, ref bestAscii))
                {
                    bestLiteral = node;
                    bestFamily = null;
                }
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
                            RecordLiteral(terminal, [terminal.Ch]);
                            break;
                        case Utf8TreeNodeKind.Multi when Utf8OwnedFindOptimizations.IsExactLiteral(terminal):
                            RecordLiteral(terminal, terminal.LiteralText.Span);
                            break;
                        case Utf8TreeNodeKind.Alternate:
                            var union = UnionCleanBranches(terminal);
                            if (union is not null) RecordFamily(union);
                            break;
                        case Utf8TreeNodeKind.Oneloop:
                        case Utf8TreeNodeKind.Onelazy:
                        case Utf8TreeNodeKind.Setloop:
                        case Utf8TreeNodeKind.Setlazy:
                            if (branchFamilies is null && ResetsSelection(terminal))
                            {
                                bestLiteral = null;
                                bestFamily = null;
                                bestScore = -1;
                                bestAscii = null;
                            }
                            break;
                    }
                }
                finally { budget.LeaveDepth(); }
            }

        }

        byte[][]? UnionCleanBranches(Utf8TreeNode node)
        {
            var result = CreateCleanBranches(node, budget);
            if (result is not null)
                candidateVectorBytes += Utf8ConstructionBudget.ArrayBytes<byte[]>(result.Length);
            return result;
        }

        byte[][]? BestCommonFamily(Utf8TreeNode node)
        {
            if (node.ChildCount == 0) return null;
            using var candidates = Utf8ConstructionBuffer<byte[][]>.Create(budget);
            Collect(node.Child(0), candidates);
            for (var branch = 1; branch < node.ChildCount && candidates.Count != 0; branch++)
            {
                budget.Checkpoint();
                using var families = Utf8ConstructionBuffer<byte[][]>.Create(budget);
                Collect(node.Child(branch), families);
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
            byte[][]? best = null;
            long bestScore = -1;
            byte? bestAscii = null;
            foreach (var candidate in candidates)
                if (PreferFamily(candidate, budget, ref bestScore, ref bestAscii)) best = candidate;
            return best;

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

    }

    private static bool TryIntersectSingletons(Utf8TreeNode choice, Utf8ConstructionBudget budget, out byte[]? literal)
    {
        literal = null;
        if (choice.ChildCount is < 2 or > 8 ||
            FindSingleton(choice.Child(0), budget) is not { } first)
            return false;

        for (var branch = 1; branch < choice.ChildCount; branch++)
        {
            if (FindSingleton(choice.Child(branch), budget) is not { } current) return false;
            budget.Checkpoint();
            // The first branch only offers this literal. One different
            // singleton is enough to rule it out for the whole choice.
            if (current.Length != first.Length || !SameLiteral(first.Node, current.Node)) return true;
        }
        literal = EncodeLiteral(first.Node, first.Length, budget);
        return true;

        static (Utf8TreeNode Node, int Length)? FindSingleton(Utf8TreeNode branch, Utf8ConstructionBudget budget)
        {
            if (branch is not { Kind: Utf8TreeNodeKind.Concatenate, ChildCount: >= 2 and <= 8 }) return null;
            budget.EnterDepth();
            try
            {
                (Utf8TreeNode Node, int Length)? result = null;
                for (var index = 0; index < branch.ChildCount; index++)
                {
                    budget.EnterDepth();
                    try
                    {
                        budget.Checkpoint();
                        var child = branch.Child(index);
                        if (child.Kind is Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi)
                        {
                            var length = ShortAsciiLength(child);
                            if (length == 0 || result is not null) return null;
                            result = (child, length);
                        }
                        else if (child.Kind == Utf8TreeNodeKind.Alternate || RequiredChildCount(child) != 0)
                            return null;
                    }
                    finally { budget.LeaveDepth(); }
                }
                return result;
            }
            finally { budget.LeaveDepth(); }
        }

        static bool SameLiteral(Utf8TreeNode left, Utf8TreeNode right)
        {
            ReadOnlySpan<char> leftText = left.Kind == Utf8TreeNodeKind.One ? [left.Ch] : left.LiteralText.Span;
            ReadOnlySpan<char> rightText = right.Kind == Utf8TreeNodeKind.One ? [right.Ch] : right.LiteralText.Span;
            if (left.LiteralUtf8 is { } leftBytes)
                return right.LiteralUtf8 is { } rightBytes ? leftBytes.AsSpan().SequenceEqual(rightBytes) : Ascii.Equals(leftBytes, rightText);
            return right.LiteralUtf8 is { } bytes ? Ascii.Equals(bytes, leftText) : leftText.SequenceEqual(rightText);
        }
    }

    private static byte[][]? CreateCleanBranches(Utf8TreeNode node, Utf8ConstructionBudget budget)
    {
        var count = node.ChildCount;
        if (count == 0) return null;
        // A small final vector costs less than the growing buffer's
        // descriptor. Large or dirty choices can still decline early.
        var result = count <= 8 ? budget.AllocateArray<byte[]>(count, false) : null;
        using var buffer = result is null ? Utf8ConstructionBuffer<byte[]>.Create(budget) : null;
        for (var i = 0; i < count; i++)
        {
            budget.Checkpoint();
            var literal = BranchBytes(node.Child(i), budget);
            if (literal is null)
            {
                if (result is not null) budget.ReleaseArray(result, false);
                return null;
            }
            if (result is null) buffer!.Add(literal);
            else result[i] = literal;
        }
        result ??= buffer!.Take();
        Utf8ConstructionSort.Sort(result.AsSpan(), CompareBytes, budget);
        return result;
    }

    private static int CompareBytes(byte[] left, byte[] right)
    {
        Utf8ConstructionScope.Checkpoint();
        return left.AsSpan().SequenceCompareTo(right);
    }

    private static Utf8TreeNode EnterStructuralWrappers(Utf8TreeNode node, Utf8ConstructionBudget budget)
    {
        // The caller releases depth after using the body. The walk returns
        // the same proof through every wrapper without storing ancestors.
        while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic && node.ChildCount == 1)
        {
            budget.EnterDepth();
            budget.Checkpoint();
            node = node.Child(0);
        }
        return node;
    }

    private static byte[]? BranchBytes(Utf8TreeNode node, Utf8ConstructionBudget budget)
    {
        var parentDepth = budget.Depth;
        try
        {
            node = EnterStructuralWrappers(node, budget);
            budget.EnterDepth();
            budget.Checkpoint();
        }
        finally
        {
            while (budget.Depth > parentDepth) budget.LeaveDepth();
        }
        if (node is { Kind: Utf8TreeNodeKind.Multi, MatchCaseInsensitive: false,
            LiteralText: { Length: > 0 } text })
            return node.IsSourceAsciiLiteral ? budget.EncodeUtf8(text.Span, text.Length) :
                budget.TryGetUtf8ByteCount(text.Span, out var length) ? budget.EncodeUtf8(text.Span, checked((int)length)) : null;
        return node.Kind switch
        {
            Utf8TreeNodeKind.One when Utf8OwnedFindOptimizations.IsExactLiteral(node) => budget.EncodeUtf8([node.Ch]),
            Utf8TreeNodeKind.Multi when Utf8OwnedFindOptimizations.IsExactLiteral(node) => node.LiteralUtf8 ?? budget.EncodeUtf8(node.LiteralText.Span),
            _ => null,
        };
    }
}
