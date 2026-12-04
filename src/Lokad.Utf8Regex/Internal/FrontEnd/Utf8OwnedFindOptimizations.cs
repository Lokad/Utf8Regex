namespace Lokad.Utf8Regex.Internal.FrontEnd;

using System.Text.RegularExpressions;
using System.Text.Unicode;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;
// Owned find-optimization facts: lengths, anchors, alternate prefixes and
// fixed-distance literals and sets. Iterative walks over owned runtime-shaped
// trees. Literal text is pattern interoperability text, not subject matching
// units. Width bounds describe scalar byte consumption; exact-distance facts
// require fixed byte widths rather than the minimum length of a variable prefix.
internal static class Utf8OwnedFindOptimizations
{
    public readonly record struct ByteWidth
    {
        // Complement the upper bound so a zero-initialized width has an
        // unknown maximum and every valid nonnegative bound still fits.
        private readonly int _encodedMaximum;

        public ByteWidth(int minimum, int? maximum) : this(minimum, maximum ?? -1) { }

        internal ByteWidth(int minimum, int maximumOrUnknown)
        {
            Minimum = minimum;
            _encodedMaximum = ~maximumOrUnknown;
        }

        public int Minimum { get; }
        public int? Maximum => _encodedMaximum == 0 ? null : MaximumOrUnknown;
        internal int MaximumOrUnknown => ~_encodedMaximum;
        internal bool IsFixed => MaximumOrUnknown == Minimum;
    }

    public static (ByteWidth Width, (Utf8TreeNode Node, int Distance)? FixedLiteral) MeasureByteFacts(
        Utf8TreeNode node, bool selectFixedLiteral = true)
    {
        var leaf = node.ChildCount == 0;
        using var construction = Utf8ConstructionScope.IsActive ? null : Utf8ConstructionScope.Enter();
        var budget = Utf8ConstructionScope.CurrentBudget;
        if (leaf)
        {
            budget.EnterDepth();
            try
            {
                budget.Checkpoint();
                var width = new WidthFrame(node).Complete();
                var facts = new ByteFacts(selectFixedLiteral);
                facts.Enter(node, 0);
                facts.Observe(node, 0, width);
                return (width, facts.FixedLiteral);
            }
            finally { budget.LeaveDepth(); }
        }

        // Keep the root, flat sequence and one nested repeat/sequence local.
        // Deeper traversals continue in admitted, growable storage.
        const int localFrameCount = 4;
        var root = new WidthFrame(node);
        WidthFrame firstChild = default;
        WidthFrame secondChild = default;
        WidthFrame thirdChild = default;
        Utf8ConstructionFrames<WidthFrame>? continuations = null;
        var index = 0;
        var byteFacts = new ByteFacts(selectFixedLiteral);
        byteFacts.Enter(node, 0);
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var depth = budget.Depth;
        budget.EnterDepth();
        try
        {
            while (true)
            {
                budget.Checkpoint();
                ref var frame = ref CurrentFrame(index, ref root, ref firstChild, ref secondChild, ref thirdChild, continuations);
                if (frame.NextChild < frame.Node.ChildCount)
                {
                    var child = frame.Node.Child(frame.NextChild++);
                    byteFacts.Enter(child, index + 1);
                    if (child.ChildCount == 0)
                    {
                        // A leaf can complete without suspending the walk.
                        ByteWidth childWidth;
                        budget.EnterDepth();
                        try
                        {
                            budget.Checkpoint();
                            childWidth = new WidthFrame(child).Complete();
                            byteFacts.Observe(child, index + 1, childWidth);
                        }
                        finally { budget.LeaveDepth(); }
                        frame.Width.AddChild(frame.Node.Kind, frame.NextChild, childWidth);
                    }
                    else
                    {
                        if (index + 1 < localFrameCount)
                        {
                            budget.EnterDepth();
                            CurrentFrame(index + 1, ref root, ref firstChild, ref secondChild, ref thirdChild, continuations) = new(child);
                        }
                        else if (continuations is { } frames) frames.Push(new(child));
                        else continuations = Utf8ConstructionFrames<WidthFrame>.Create(budget, new(child));
                        index++;
                    }
                    continue;
                }

                var width = frame.Complete();
                byteFacts.Observe(frame.Node, index, width);
                if (index == 0) return (width, byteFacts.FixedLiteral);
                if (index < localFrameCount) budget.LeaveDepth();
                else continuations.GetValueOrDefault().Pop();
                ref var parent = ref CurrentFrame(--index, ref root, ref firstChild, ref secondChild, ref thirdChild, continuations);
                parent.Width.AddChild(parent.Node.Kind, parent.NextChild, width);
            }
        }
        finally
        {
            try { continuations?.Dispose(); }
            finally
            {
                for (var level = 0; level <= index && level < localFrameCount; level++)
                    budget.LeaveDepth();
                // The result borrows the tree. Restore the spill descriptor's
                // loan after leaving all local frames.
                if (construction is null && continuations.HasValue)
                    budget.Rollback(slots, bytes, depth);
            }
        }

    }

    // Both traversals visit children in subject order. Only concatenation and
    // its wrappers expose their children as a prefix sequence.
    internal struct ByteFacts(bool selectFixedLiteral)
    {
        private const int NoMorePrefixAtoms = 0;
        private const int BetweenPrefixAtoms = -1;
        // Positive values are the active atom's depth plus one. Zero keeps
        // prefix selection disabled in the default struct as well.
        private int _prefixAtom = selectFixedLiteral ? BetweenPrefixAtoms : NoMorePrefixAtoms;
        private int _bestLength;
        private int _distance;
        internal bool Enabled { get; } = true;
        internal ByteWidth Width { get; private set; }
        internal (Utf8TreeNode Node, int Distance)? FixedLiteral { get; private set; }
        internal (Utf8TreeNode? Literal, int Length, bool IsLongestTextLiteral, bool NoLongestText)? RequiredLiteral { get; set; }

        internal void Enter(Utf8TreeNode node, int depth)
        {
            if (_prefixAtom == BetweenPrefixAtoms && IsPrefixAtom(node)) _prefixAtom = depth + 1;
        }

        internal void Observe(Utf8TreeNode node, int depth, ByteWidth width)
        {
            if (depth == 0) Width = width;
            if (_prefixAtom != depth + 1) return;
            if (!width.IsFixed || width.Minimum > int.MaxValue - _distance)
            {
                _prefixAtom = NoMorePrefixAtoms;
                return;
            }
            _prefixAtom = BetweenPrefixAtoms;
            var length = ExactLiteralLength(node);
            if (length > 0 && length >= _bestLength)
            {
                FixedLiteral = (node, _distance);
                _bestLength = length;
            }
            _distance += width.Minimum;
        }
    }

    private static ref WidthFrame CurrentFrame(int index, ref WidthFrame root, ref WidthFrame firstChild,
        ref WidthFrame secondChild, ref WidthFrame thirdChild, Utf8ConstructionFrames<WidthFrame>? continuations)
    {
        if (index == 0) return ref root;
        if (index == 1) return ref firstChild;
        if (index == 2) return ref secondChild;
        if (index == 3) return ref thirdChild;
        return ref continuations.GetValueOrDefault().Peek();
    }

    private static bool IsPrefixAtom(Utf8TreeNode node) =>
        node.Kind is not (Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic or Utf8TreeNodeKind.Concatenate);

    private static int ExactLiteralLength(Utf8TreeNode node)
    {
        // A fixed width already proves the exact run consists of complete
        // scalars. Folding still needs a separate identity proof.
        var length = node.Kind == Utf8TreeNodeKind.One ? 1 : node.Kind == Utf8TreeNodeKind.Multi ? node.LiteralText.Length : 0;
        return length > 0 && (!node.MatchCaseInsensitive || IsExactLiteral(node)) ? length : 0;
    }

    private struct WidthFrame(Utf8TreeNode node)
    {
        internal readonly Utf8TreeNode Node = node;
        internal int NextChild;
        internal WidthAccumulator Width = new(node.Kind);
        internal readonly ByteWidth Complete() => Width.Complete(Node);
    }

    internal struct WidthAccumulator(Utf8TreeNodeKind kind)
    {
        private int _minimum = kind is Utf8TreeNodeKind.Alternate or Utf8TreeNodeKind.BackreferenceConditional or
            Utf8TreeNodeKind.ExpressionConditional ? int.MaxValue : 0;
        // All valid widths are nonnegative. A negative maximum means unknown.
        private int _maximum;

        internal void AddChild(Utf8TreeNodeKind parent, int nextChild, ByteWidth child)
        {
            var childMaximum = child.MaximumOrUnknown;
            switch (parent)
            {
                case Utf8TreeNodeKind.Loop:
                case Utf8TreeNodeKind.Lazyloop:
                    _minimum = child.Minimum;
                    _maximum = childMaximum;
                    break;
                case Utf8TreeNodeKind.Capture:
                case Utf8TreeNodeKind.Group:
                case Utf8TreeNodeKind.Atomic:
                case Utf8TreeNodeKind.Concatenate:
                    _minimum = CapMinimum((long)_minimum + child.Minimum);
                    _maximum = _maximum >= 0 && childMaximum >= 0 ? CapMaximum((long)_maximum + childMaximum) : -1;
                    break;
                case Utf8TreeNodeKind.ExpressionConditional when nextChild == 1:
                    // The condition selects a branch without consuming input.
                    break;
                case Utf8TreeNodeKind.Alternate:
                case Utf8TreeNodeKind.BackreferenceConditional:
                case Utf8TreeNodeKind.ExpressionConditional:
                    _minimum = Math.Min(_minimum, child.Minimum);
                    _maximum = _maximum >= 0 && childMaximum >= 0 ? Math.Max(_maximum, childMaximum) : -1;
                    break;
            }
        }

        internal readonly ByteWidth Complete(Utf8TreeNode node) => node.Kind switch
        {
            Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop => node.ChildCount == 1
                ? Repeat(new(_minimum, _maximum), node.M, node.N) : new(0, null),
            Utf8TreeNodeKind.Alternate when node.ChildCount == 0 => new(0, 0),
            Utf8TreeNodeKind.BackreferenceConditional when node.ChildCount < 2 => new(0, _maximum),
            Utf8TreeNodeKind.ExpressionConditional when node.ChildCount < 3 => new(0, _maximum),
            Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic or Utf8TreeNodeKind.Concatenate or
                Utf8TreeNodeKind.Alternate or Utf8TreeNodeKind.BackreferenceConditional or Utf8TreeNodeKind.ExpressionConditional => new(_minimum, _maximum),
            _ => MeasureAtomWidth(node),
        };
    }

    // Bounds concern consumed UTF-8 bytes. Assertions are zero-width; conditions
    // select their result branches, and references have no independent maximum.
    // Complex classes/case fibers may have conservative bounds. Equality is a
    // fixed-byte certificate only when the upper bound is known and unsaturated.
    internal static ByteWidth MeasureAtomWidth(Utf8TreeNode node)
    {
        switch (node.Kind)
        {
            case Utf8TreeNodeKind.One:
                return ComputeScalarByteWidth(node.Ch, node.MatchCaseInsensitive, node.Options);
            case Utf8TreeNodeKind.Multi:
                var budget = Utf8ConstructionScope.CurrentBudget;
                if (node.LiteralUtf8 is { } bytes)
                {
                    if (!node.MatchCaseInsensitive)
                        return IsCompleteUtf8(bytes, budget) ? new(bytes.Length, bytes.Length) : new(0, null);
                    long nativeLow = 0, nativeHigh = 0;
                    for (var offset = 0; offset < bytes.Length;)
                    {
                        budget.Checkpoint();
                        if (Rune.DecodeFromUtf8(bytes.AsSpan(offset), out var scalar, out var consumed) != System.Buffers.OperationStatus.Done)
                            return new(0, null);
                        var atom = ComputeScalarByteWidth(scalar.Value, true, node.Options);
                        nativeLow += atom.Minimum; nativeHigh += atom.Maximum.GetValueOrDefault(); offset += consumed;
                    }
                    return Bounds(nativeLow, nativeHigh);
                }
                if (!node.HasLiteralText) return new(0, null);
                var text = node.LiteralText.Span;
                if (!node.MatchCaseInsensitive)
                    return node.IsSourceAsciiLiteral ? new(text.Length, text.Length) :
                        budget.TryGetUtf8ByteCount(text, out var byteCount) ? Bounds(byteCount, byteCount) : new(0, null);
                long low = 0, high = 0;
                for (var offset = 0; offset < text.Length;)
                {
                    budget.Checkpoint();
                    if (Rune.DecodeFromUtf16(text[offset..], out var scalar, out var consumed) != System.Buffers.OperationStatus.Done)
                        return new(0, null);
                    var atom = ComputeScalarByteWidth(scalar.Value, true, node.Options);
                    low += atom.Minimum; high += atom.Maximum.GetValueOrDefault(); offset += consumed;
                }
                return Bounds(low, high);
            case Utf8TreeNodeKind.Set:
                return Class(node);
            case Utf8TreeNodeKind.Oneloop:
            case Utf8TreeNodeKind.Onelazy:
                return Repeat(ComputeScalarByteWidth(node.Ch, node.MatchCaseInsensitive, node.Options), node.M, node.N);
            case Utf8TreeNodeKind.Setloop:
            case Utf8TreeNodeKind.Setlazy:
                return Repeat(Class(node), node.M, node.N);
            case Utf8TreeNodeKind.Backreference:
            case Utf8TreeNodeKind.Unknown:
                return new(0, null);
            case Utf8TreeNodeKind.Bol:
            case Utf8TreeNodeKind.Eol:
            case Utf8TreeNodeKind.Boundary:
            case Utf8TreeNodeKind.NonBoundary:
            case Utf8TreeNodeKind.Beginning:
            case Utf8TreeNodeKind.Start:
            case Utf8TreeNodeKind.EndZ:
            case Utf8TreeNodeKind.End:
            case Utf8TreeNodeKind.Nothing:
            case Utf8TreeNodeKind.Empty:
            case Utf8TreeNodeKind.PositiveLookaround:
            case Utf8TreeNodeKind.NegativeLookaround:
            case Utf8TreeNodeKind.ECMABoundary:
            case Utf8TreeNodeKind.NonECMABoundary:
                return new(0, 0);
            default:
                return new(0, null);
        }

        static ByteWidth Bounds(long low, long high) => new(CapMinimum(low), CapMaximum(high));
        static ByteWidth Range(int low, int high)
        {
            var minimum = 4; var maximum = 0;
            if (low < 0 || high > 0x110000 || high <= low) return new(0, null);
            if (low < 0x80 && high > 0) { minimum = 1; maximum = 1; }
            if (low < 0x800 && high > 0x80) { minimum = Math.Min(minimum, 2); maximum = 2; }
            if (low < 0xd800 && high > 0x800 || low < 0x10000 && high > 0xe000)
                { minimum = Math.Min(minimum, 3); maximum = 3; }
            if (high > 0x10000) { minimum = Math.Min(minimum, 4); maximum = 4; }
            return maximum == 0 ? new(0, null) : new(minimum, maximum);
        }
        static ByteWidth Class(Utf8TreeNode node)
        {
            if (node.ScalarClass is not { } scalarClass) return new(0, null);
            var data = scalarClass.Data;
            var ranges = data[1]; var categories = data[2];
            if (data.Length != 3 + ranges + categories || data[0] != 0 || categories != 0) return new(1, 4);
            var owner = Utf8ConstructionScope.CurrentBudget;
            var minimum = 4; var maximum = 0;
            for (var index = 0; index < ranges; index += 2)
            {
                owner.Checkpoint();
                var low = data[3 + index]; var high = data[4 + index];
                var range = Range(low, high);
                if (range.Maximum is null) return new(0, null);
                if (node.MatchCaseInsensitive)
                {
                    if (high - low > 128) return new(1, 4);
                    for (var value = low; value < high; value++)
                    {
                        var scalar = ComputeScalarByteWidth(value, true, node.Options);
                        minimum = Math.Min(minimum, scalar.Minimum); maximum = Math.Max(maximum, scalar.Maximum.GetValueOrDefault());
                    }
                }
                else { minimum = Math.Min(minimum, range.Minimum); maximum = Math.Max(maximum, range.Maximum.Value); }
            }
            return maximum == 0 ? new(0, null) : new(minimum, maximum);
        }
    }

    private static int CapMinimum(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
    private static int CapMaximum(long value) => value > int.MaxValue ? -1 : (int)value;

    internal static ByteWidth Repeat(ByteWidth body, int minimum, int maximum)
    {
        if (minimum < 0 || maximum < minimum) return new(0, null);
        var maximumBody = body.MaximumOrUnknown;
        return new(CapMinimum((long)body.Minimum * minimum), maximum == 0 || maximumBody == 0 ? 0 :
            maximum == int.MaxValue || maximumBody < 0 ? -1 : CapMaximum((long)maximumBody * maximum));
    }

    internal static ByteWidth ComputeScalarByteWidth(int scalar, bool folded, RegexOptions options)
    {
        var owner = Utf8ConstructionScope.CurrentBudget; owner.Checkpoint();
        if (!Rune.IsValid(scalar)) return new(0, null);
        var width = new Rune(scalar).Utf8SequenceLength;
        if (!folded) return new(width, width);
        // Supplementary equivalence uses runtime scalar casing, not this BMP
        // table. Keep sound bounds without assuming cross-plane closure.
        if (scalar > 0xffff) return new(1, 4);
        var low = width; var high = width;
        var lastBehavior = (options & RegexOptions.CultureInvariant) != 0 ? 0 : 2;
        for (var behavior = 0; behavior <= lastBehavior; behavior++)
        {
            owner.Checkpoint();
            foreach (var equivalent in Internal.Execution.Utf8SliceCaseEquivalences.GetEquivalents((char)scalar,
                (Internal.Execution.Utf8ScalarCaseBehavior)behavior))
            {
                owner.Checkpoint(); var bytes = new Rune(equivalent).Utf8SequenceLength;
                low = Math.Min(low, bytes); high = Math.Max(high, bytes);
            }
        }
        return new(low, high);
    }

    public static Utf8TreeNodeKind FindTrailingAnchor(Utf8TreeNode node)
    {
        using var construction = Utf8ConstructionScope.Enter();
        var budget = construction.Budget;
        budget.EnterDepth();
        while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic or Utf8TreeNodeKind.Concatenate)
        {
            budget.Checkpoint();
            if (node.ChildCount == 0) return Utf8TreeNodeKind.Unknown;
            node = node.Child(node.ChildCount - 1);
            budget.EnterDepth();
        }
        budget.Checkpoint();
        switch (node.Kind)
        {
            case Utf8TreeNodeKind.EndZ:
            case Utf8TreeNodeKind.End:
            case Utf8TreeNodeKind.Eol:
                return node.Kind;
            default:
                return Utf8TreeNodeKind.Unknown;
        }
    }
    // These are exact mandatory fragments, not a representative spelling of a
    // branch or a case fiber. Their pattern text must encode complete scalars.
    // Trees keep logical subject order even when the VM executes right to left.
    internal static bool IsExactLiteral(Utf8TreeNode node)
    {
        if (node.Kind == Utf8TreeNodeKind.One) return ExactScalar(node.Ch, node);
        if (node.Kind != Utf8TreeNodeKind.Multi) return false;
        if (node.IsSourceAsciiLiteral) return true;
        if (!node.MatchCaseInsensitive)
        {
            var budget = Utf8ConstructionScope.CurrentBudget;
            return node.LiteralUtf8 is { Length: > 0 } bytes
                ? IsCompleteUtf8(bytes, budget)
                : node.LiteralText.Span is { Length: > 0 } literal && budget.TryGetUtf8ByteCount(literal, out _);
        }
        if (node.LiteralUtf8 is { Length: > 0 } native)
        {
            Utf8ConstructionScope.Checkpoint();
            for (var offset = 0; offset < native.Length;)
            {
                if (Rune.DecodeFromUtf8(native.AsSpan(offset), out var scalar, out var consumed) != System.Buffers.OperationStatus.Done ||
                    !ExactScalar(scalar.Value, node)) return false;
                offset += consumed;
            }
            return true;
        }
        if (node.LiteralText.Span is not { Length: > 0 } text) return false;
        // Admit the bounded pattern-text scan before it runs. Supplementary
        // pairs are text interoperability storage, not matching coordinates.
        Utf8ConstructionScope.Checkpoint();
        for (var offset = 0; offset < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text[offset..], out var scalar, out var consumed) != System.Buffers.OperationStatus.Done ||
                !ExactScalar(scalar.Value, node)) return false;
            offset += consumed;
        }
        return true;

        static bool ExactScalar(int value, Utf8TreeNode node)
        {
            Utf8ConstructionScope.Checkpoint();
            if (!Rune.IsValid(value)) return false;
            if (!node.MatchCaseInsensitive) return true;
            // The BMP table proves identity. Supplementary folded literals use
            // scalar runtime casing and cannot acquire an identity certificate
            // from this table, so decline this optional exact-search fact.
            if (value > 0xffff) return false;
            var last = (node.Options & RegexOptions.CultureInvariant) != 0 ? 0 : 2;
            for (var behavior = 0; behavior <= last; behavior++)
            {
                Utf8ConstructionScope.Checkpoint();
                foreach (var equivalent in Utf8SliceCaseEquivalences.GetEquivalents((char)value,
                    (Utf8ScalarCaseBehavior)behavior))
                {
                    Utf8ConstructionScope.Checkpoint();
                    if (equivalent != value) return false;
                }
            }
            return true;
        }
    }

    private static bool IsCompleteUtf8(ReadOnlySpan<byte> bytes, Utf8ConstructionBudget budget)
    {
        for (var offset = 0; offset < bytes.Length;)
        {
            budget.Checkpoint();
            var length = Utf8SliceBufferWork.Utf8BlockLength(bytes[offset..]);
            if (!Utf8.IsValid(bytes.Slice(offset, length))) return false;
            offset += length;
        }
        return true;
    }

    public static ReadOnlyMemory<char>? TryExtractLeadingLiteral(Utf8TreeNode node, Utf8ConstructionBudget? budget = null)
    {
        using var construction = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= construction!.Budget;
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var depth = budget.Depth;
        ReadOnlyMemory<char>? literal = null;
        try
        {
            budget.EnterDepth();
            while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group)
            {
                budget.Checkpoint();
                if (node.ChildCount != 1) return null;
                node = node.Child(0);
                budget.EnterDepth();
            }
            budget.Checkpoint();
            literal = node.Kind switch
            {
                Utf8TreeNodeKind.One when IsExactLiteral(node) => budget.CopyText([node.Ch]).AsMemory(),
                Utf8TreeNodeKind.Multi when node.HasLiteralText && IsExactLiteral(node) => node.LiteralText,
                Utf8TreeNodeKind.Concatenate => LeadingRun(node, budget),
                _ => default(ReadOnlyMemory<char>?),
            };
            return literal;
        }
        finally
        {
            if (literal is not null)
            {
                budget.Rollback(budget.Reserved, budget.ReservedBytes, depth);
                construction?.Complete();
            }
            // Match scope rollback ordering on failed extraction.
            else if (construction is null) budget.Rollback(slots, bytes, depth);
        }

        static ReadOnlyMemory<char>? LeadingRun(Utf8TreeNode parent, Utf8ConstructionBudget budget)
        {
            var first = -1;
            var last = -1;
            for (var i = 0; i < parent.ChildCount; i++)
            {
                budget.Checkpoint();
                var child = parent.Child(i);
                if ((child.Kind == Utf8TreeNodeKind.One || child.Kind == Utf8TreeNodeKind.Multi && child.HasLiteralText) &&
                    IsExactLiteral(child))
                {
                    if (first < 0) first = i;
                    last = i;
                }
                else if (child.Kind != Utf8TreeNodeKind.Empty &&
                    !(first < 0 && child.Kind is Utf8TreeNodeKind.Bol or Utf8TreeNodeKind.Eol))
                    break;
            }

            if (first < 0) return null;
            return GetExtractedLiteralText(MaterializeLiteralRun(parent, first, last, budget));
        }
    }

    public static ReadOnlyMemory<char>? TryExtractLongestLiteral(Utf8TreeNode node, Utf8ConstructionBudget? budget = null)
    {
        using var construction = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= construction!.Budget;
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var enclosingDepth = budget.Depth;
        object? literal = null;
        try
        {
            // These wrappers return their child's proof unchanged. Keep their
            // live depth admitted without storing a continuation for each one.
            while (IsSingleChildWrapper(node))
            {
                budget.EnterDepth();
                budget.Checkpoint();
                node = node.Child(0);
            }
            if (node.Kind == Utf8TreeNodeKind.Alternate)
            {
                literal = AcrossAlternatives(node, budget);
            }
            else
            {
                budget.EnterDepth();
                budget.Checkpoint();
                literal = ReadLiteral(node, budget);
            }
            if (literal is null) return null;
            return GetExtractedLiteralText(literal);
        }
        finally
        {
            while (budget.Depth > enclosingDepth) budget.LeaveDepth();
            if (literal is not null) construction?.Complete();
            else if (construction is null) budget.Rollback(slots, bytes, enclosingDepth);
        }

        static bool IsSingleChildWrapper(Utf8TreeNode current) =>
            current.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group && current.ChildCount == 1;

        static object? ReadLiteral(Utf8TreeNode current, Utf8ConstructionBudget budget) => current.Kind switch
        {
            Utf8TreeNodeKind.One when IsExactLiteral(current) => budget.CopyText([current.Ch]),
            Utf8TreeNodeKind.Multi when current.HasLiteralText && IsExactLiteral(current) => current,
            Utf8TreeNodeKind.Concatenate => LongestRun(current, budget),
            _ => null,
        };

        static object? AcrossAlternatives(Utf8TreeNode node, Utf8ConstructionBudget budget)
        {
            using var frames = Utf8ConstructionFrames<LongestLiteralFrame>.Create(budget, new(node));
            while (true)
            {
                budget.Checkpoint();
                ref var frame = ref frames.Peek();
                var current = frame.Node;
                var usesChildFacts = current.Kind == Utf8TreeNodeKind.Alternate || IsSingleChildWrapper(current);
                if (usesChildFacts && frame.NextChild < current.ChildCount &&
                    (frame.NextChild == 0 || frame.Literal is not null))
                {
                    var child = current.Child(frame.NextChild++);
                    frames.Push(new(child));
                    continue;
                }

                var literal = usesChildFacts ? frame.Literal : ReadLiteral(current, budget);
                frames.Pop();
                if (frames.Count == 0) return literal;

                ref var parent = ref frames.Peek();
                if (parent.NextChild == 1)
                {
                    parent.Literal = literal;
                }
                else if (literal is not null && parent.Literal is { } common)
                {
                    // An alternate contributes a literal only when every branch
                    // proves the same spelling.
                    budget.Checkpoint();
                    if (!GetExtractedLiteralText(common).Span.SequenceEqual(GetExtractedLiteralText(literal).Span))
                        parent.Literal = null;
                }
                else
                {
                    parent.Literal = null;
                }
            }
        }

        static object? LongestRun(Utf8TreeNode parent, Utf8ConstructionBudget budget)
        {
            var start = 0;
            var length = 0;
            var bestStart = 0;
            var bestEnd = 0;
            var bestLength = 0;
            // Select before allocating text. A run may include empty nodes,
            // and equal-length runs keep the first spelling in source order.
            for (var i = 0; i < parent.ChildCount; i++)
            {
                budget.Checkpoint();
                var child = parent.Child(i);
                var width = child.Kind switch
                {
                    Utf8TreeNodeKind.One when IsExactLiteral(child) => 1,
                    Utf8TreeNodeKind.Multi when child.HasLiteralText && IsExactLiteral(child) => child.LiteralText.Length,
                    Utf8TreeNodeKind.Empty => 0,
                    _ => -1,
                };
                if (width < 0)
                {
                    length = 0;
                    continue;
                }
                if (width == 0) continue;
                if (length == 0) start = i;
                length = checked(length + width);
                if (length > bestLength)
                {
                    bestStart = start;
                    bestEnd = i;
                    bestLength = length;
                }
            }
            return bestLength == 0 ? null : MaterializeLiteralRun(parent, bestStart, bestEnd, budget);
        }
    }

    private static ReadOnlyMemory<char> GetExtractedLiteralText(object literal) =>
        literal is Utf8TreeNode node ? node.LiteralText : ((string)literal).AsMemory();

    private static object MaterializeLiteralRun(Utf8TreeNode parent, int first, int last, Utf8ConstructionBudget budget)
    {
        if (first == last)
        {
            var literal = parent.Child(first);
            return literal.Kind == Utf8TreeNodeKind.One ? budget.CopyText([literal.Ch]) : literal;
        }

        using var run = Utf8ConstructionText.Create();
        for (var i = first; i <= last; i++)
        {
            budget.Checkpoint();
            var child = parent.Child(i);
            if (child.Kind == Utf8TreeNodeKind.One) run.Append(child.Ch);
            else if (child.Kind == Utf8TreeNodeKind.Multi) run.Append(child.LiteralText.Span);
        }
        return run.ToText();
    }

    // A covering family is proved from the canonical logical tree. Partial
    // prefixes cover every alternative and never authorize a following suffix.
    public static byte[][]? FindAlternatePrefixes(Utf8TreeNode node, RegexOptions options, Utf8ConstructionBudget? budget = null)
        => Utf8OwnedPrefixFamilies.Find(node, options, budget);

    private struct LongestLiteralFrame(Utf8TreeNode node)
    {
        internal readonly Utf8TreeNode Node = node;
        internal int NextChild;
        internal object? Literal;
    }

}
