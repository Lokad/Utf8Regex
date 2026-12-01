using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Internal.Execution;

/// <summary>Lowers the authoritative owned tree to the shared UTF-8 VM.
/// Capture identities and scoped options are already resolved by the front end;
/// this pass translates execution order and decoded class unions without
/// lexing the pattern again.</summary>
internal static class Utf8OwnedTreeSliceLowerer
{
    private struct ConversionFrame(Utf8TreeNode node, int childStart)
    {
        internal readonly Utf8TreeNode Node = node;
        internal readonly int ChildStart = childStart;
        internal int NextChild;
        internal bool ChildWritesCaptures;
    }

    internal static Utf8SliceProgram? TryLower(Utf8OwnedRegexTree tree, RegexOptions options,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default)
    {
        if (tree.CaptureCatalog is not { } catalog)
            return null;

        using var construction = Utf8ConstructionScope.Enter();
        using var arena = new Utf8ConstructionArena(construction.Budget);

        var hasBalancing = false;
        // Both VM lanes retain interpreted rollback for the documented .NET
        // 10.0.12 capture-writing finite-lazy-loop defect. Lowering does not
        // reproduce compiled-oracle phantom matches or abandoned captures.
        // The same shared assertion trail retains interpreted positions for
        // .NET 10.0.12's compiled RTL conditional/capture-reference defect:
        // (?x:(?(?=(?<x>a+)) \k<x> | b)+) can return a different earlier
        // range on aaabab after a later match. Regression oracles use the
        // ordinary engine for this diagnosed case, per the user's guidance.
        var hasCaptureWritingLazyRange = false;
        var caseBehavior = Utf8SliceCaseEquivalences.GetBehavior(tree.Culture, options);
        var root = TryConvertRoot(tree.Root, catalog, arena, caseBehavior, ref hasBalancing, ref hasCaptureWritingLazyRange);
        if ((options & RegexOptions.Compiled) != 0)
            proofCompilation = proofCompilation == Utf8BoundedProgramEmitter.Compilation.Tiered
                ? Utf8BoundedProgramEmitter.Compilation.EagerOrTiered : Utf8BoundedProgramEmitter.Compilation.Eager;
        var program = root is null ? null : Utf8SliceLowerer.Lower(root, catalog.GroupNames,
            hasBalancing, tree.UsesIgnoreCase || (options & RegexOptions.IgnoreCase) != 0,
            (options & RegexOptions.RightToLeft) != 0, catalog,
            (options & RegexOptions.Compiled) != 0 && hasCaptureWritingLazyRange,
            tree.UsesLiteralClassBracketSyntax, caseBehavior,
            (options & RegexOptions.NonBacktracking) != 0, prepareUnbranchedSearch: true,
            proofCompilation: proofCompilation, budget: construction.Budget);
        if (program is not null) { arena.Complete(); construction.Complete(); }
        return program;
    }

    internal static Utf8SliceNode? TryConvertRoot(Utf8TreeNode root, Utf8CaptureCatalog catalog,
        Utf8ConstructionArena arena, Utf8ScalarCaseBehavior caseBehavior,
        ref bool hasBalancing, ref bool hasCaptureWritingLazyRange)
    {
        if (root.ChildCount == 0)
        {
            Utf8ConstructionScope.Checkpoint();
            return ConvertNode(root, catalog, 0, [], false, arena, caseBehavior,
                ref hasBalancing, ref hasCaptureWritingLazyRange);
        }

        // The root wrapper and a flat body can both resume from local frames.
        // Admit a buffer when a third compound node needs to suspend.
        var rootFrame = new ConversionFrame(root, 0);
        ConversionFrame firstChild = default;
        Utf8ConstructionBuffer<ConversionFrame>? continuations = null;
        var depth = 0;
        try
        {
            using var children = new Utf8ConstructionBuffer<Utf8SliceNode?>(arena.Budget);
            Utf8SliceNode? singleChild = null;
            while (true)
            {
                Utf8ConstructionScope.Checkpoint();
                ref var frame = ref CurrentFrame(depth, ref rootFrame, ref firstChild, continuations);
                var node = frame.Node;
                var childCount = node.ChildCount;
                Utf8SliceNode? lowered;
                bool captures;
                if (frame.NextChild < childCount)
                {
                    var child = node.Child(frame.NextChild++);
                    if (child.ChildCount != 0)
                    {
                        var childFrame = new ConversionFrame(child, children.Count);
                        if (depth == 0) firstChild = childFrame;
                        else
                        {
                            var frames = continuations ??= new(arena.Budget);
                            if (frames.Count == frames.Capacity)
                            {
                                // Double the total frame capacity, including the two
                                // locals, so growth still occurs at the same depths.
                                var available = arena.Budget.AvailableArrayCapacity<ConversionFrame>();
                                var capacity = (int)Math.Min(2L * frames.Capacity + 2, available);
                                frames.EnsureCapacity(Math.Max(checked(frames.Count + 1), capacity), exact: true);
                            }
                            frames.Push(childFrame);
                        }
                        depth++;
                        continue;
                    }

                    Utf8ConstructionScope.Checkpoint();
                    lowered = ConvertNode(child, catalog, depth + 1, [], false, arena, caseBehavior,
                        ref hasBalancing, ref hasCaptureWritingLazyRange);
                    captures = WritesCapture(child);
                }
                else
                {
                    var childStart = frame.ChildStart;
                    captures = frame.ChildWritesCaptures || WritesCapture(node);
                    var loweredChildren = childCount == 1 ? new ReadOnlySpan<Utf8SliceNode?>(in singleChild) : children.Span[childStart..];
                    lowered = ConvertNode(node, catalog, depth, loweredChildren, frame.ChildWritesCaptures, arena, caseBehavior,
                        ref hasBalancing, ref hasCaptureWritingLazyRange);
                    if (depth == 0) return lowered;
                    if (depth > 1) continuations!.Pop();
                    depth--;
                    if (children.Count != childStart) children.Truncate(childStart);
                }
                ref var parent = ref CurrentFrame(depth, ref rootFrame, ref firstChild, continuations);
                parent.ChildWritesCaptures |= captures;
                // A unary parent resumes immediately. Siblings wait in source order.
                var siblingCount = parent.Node.ChildCount;
                if (siblingCount == 1) singleChild = lowered;
                else
                {
                    singleChild = null;
                    if (parent.NextChild == 1 && !arena.Budget.HasMemoryAllowance)
                    {
                        // This parent must stage all its children before it can
                        // resume. Keep progressive admission under a tight cap.
                        var required = checked(parent.ChildStart + siblingCount);
                        if (required > children.Capacity && required <= arena.Budget.AvailableArrayCapacity<Utf8SliceNode?>())
                            children.EnsureCapacity(required);
                    }
                    children.Add(lowered);
                }
            }
        }
        finally { continuations?.Dispose(); }

        static ref ConversionFrame CurrentFrame(int depth, ref ConversionFrame rootFrame,
            ref ConversionFrame firstChild, Utf8ConstructionBuffer<ConversionFrame>? continuations)
        {
            if (depth == 0) return ref rootFrame;
            if (depth == 1) return ref firstChild;
            return ref continuations!.Peek();
        }

        static bool WritesCapture(Utf8TreeNode node) => node.Kind == Utf8TreeNodeKind.Capture && (node.M > 0 || node.N >= 0);

        static Utf8SliceNode? ConvertNode(Utf8TreeNode node, Utf8CaptureCatalog catalog, int depth,
            ReadOnlySpan<Utf8SliceNode?> loweredChildren, bool childWritesCaptures,
            Utf8ConstructionArena arena, Utf8ScalarCaseBehavior caseBehavior,
            ref bool hasBalancing, ref bool hasCaptureWritingLazyRange)
        {
            var foldCase = node.MatchCaseInsensitive;
            var rightToLeft = (node.Options & RegexOptions.RightToLeft) != 0;
            switch (node.Kind)
            {
                case Utf8TreeNodeKind.Empty:
                    return new Utf8SliceNode.EmptyNode();
                case Utf8TreeNodeKind.Nothing:
                    return new Utf8SliceNode.FailNode();
                case Utf8TreeNodeKind.One:
                    return new Utf8SliceNode.LiteralNode(node.Ch, foldCase);
                case Utf8TreeNodeKind.Set:
                    return node.ScalarClass is { } set ? DecodeClass(set, foldCase, caseBehavior, arena) : null;
                case Utf8TreeNodeKind.Multi:
                    if (node.LiteralUtf8 is { } utf8)
                    {
                        var nativeCount = 0;
                        foreach (var value in utf8)
                        {
                            Utf8ConstructionScope.Checkpoint();
                            if ((value & 0xc0) != 0x80) nativeCount++;
                        }
                        var nativeLiterals = arena.Allocate<int>(nativeCount, false);
                        var nativeNext = 0;
                        for (var offset = 0; offset < utf8.Length;)
                        {
                            Utf8ConstructionScope.Checkpoint();
                            if (System.Text.Rune.DecodeFromUtf8(utf8.AsSpan(offset), out var scalar, out var consumed) != System.Buffers.OperationStatus.Done)
                                return null;
                            nativeLiterals[rightToLeft ? nativeCount - 1 - nativeNext : nativeNext] = scalar.Value;
                            nativeNext++; offset += consumed;
                        }
                        return LiteralRun(nativeLiterals, foldCase, nativeCount, utf8.Length);
                    }
                    if (node.Str is not { } text) return null;
                    var count = 0;
                    for (var index = 0; index < text.Length; count++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        index += char.IsSurrogatePair(text, index) ? 2 : 1;
                    }
                    var literals = arena.Allocate<int>(count, false);
                    var next = 0;
                    var validCount = 0;
                    long exactBytes = 0;
                    for (var index = 0; index < text.Length;)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var width = char.IsSurrogatePair(text, index) ? 2 : 1;
                        var value = width == 2 ? char.ConvertToUtf32(text, index) : text[index];
                        literals[rightToLeft ? count - 1 - next : next] = value;
                        if (Rune.TryCreate(value, out var scalar))
                        {
                            validCount++;
                            exactBytes += scalar.Utf8SequenceLength;
                        }
                        next++;
                        index += width;
                    }
                    return LiteralRun(literals, foldCase, validCount, exactBytes);
                case Utf8TreeNodeKind.Concatenate:
                    var children = arena.Allocate<Utf8SliceNode>(loweredChildren.Length, false);
                    for (var index = 0; index < children.Length; index++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var child = loweredChildren[rightToLeft ? children.Length - 1 - index : index];
                        if (child is null) return null;
                        children[index] = child;
                    }
                    return new Utf8SliceNode.ConcatNode(children);
                case Utf8TreeNodeKind.Alternate:
                    var branches = arena.Allocate<Utf8SliceNode>(loweredChildren.Length, false);
                    for (var index = 0; index < branches.Length; index++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var branch = loweredChildren[index];
                        if (branch is null) return null;
                        branches[index] = branch;
                    }
                    return new Utf8SliceNode.AlternationNode(branches);
                case Utf8TreeNodeKind.Oneloop:
                case Utf8TreeNodeKind.Onelazy:
                case Utf8TreeNodeKind.Setloop:
                case Utf8TreeNodeKind.Setlazy:
                    var atom = node.Kind switch
                    {
                        Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy =>
                            new Utf8SliceNode.LiteralNode(node.Ch, foldCase),
                        _ => node.ScalarClass is { } loopSet ? DecodeClass(loopSet, foldCase, caseBehavior, arena) : null,
                    };
                    if (atom is null) return null;
                    return new Utf8SliceNode.RepeatNode(atom, node.M, node.IsUnboundedRepeat ? long.MaxValue : node.N,
                        node.Kind is Utf8TreeNodeKind.Onelazy or Utf8TreeNodeKind.Setlazy);
                case Utf8TreeNodeKind.Loop:
                case Utf8TreeNodeKind.Lazyloop:
                    if (loweredChildren.Length != 1) return null;
                    var repeatBody = loweredChildren[0];
                    hasCaptureWritingLazyRange |= node.Kind == Utf8TreeNodeKind.Lazyloop &&
                        !node.IsUnboundedRepeat && node.N > 1 && node.N > node.M && childWritesCaptures;
                    return repeatBody is null ? null : new Utf8SliceNode.RepeatNode(repeatBody, node.M, node.IsUnboundedRepeat ? long.MaxValue : node.N,
                        node.Kind == Utf8TreeNodeKind.Lazyloop);
                case Utf8TreeNodeKind.Group:
                case Utf8TreeNodeKind.Capture:
                case Utf8TreeNodeKind.Atomic:
                case Utf8TreeNodeKind.PositiveLookaround:
                case Utf8TreeNodeKind.NegativeLookaround:
                    if (loweredChildren.Length != 1) return null;
                    var body = loweredChildren[0];
                    if (body is null) return null;
                    if (node.Kind == Utf8TreeNodeKind.Group) return body;
                    if (node.Kind == Utf8TreeNodeKind.Atomic) return new Utf8SliceNode.AtomicNode(body);
                    if (node.Kind is Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround)
                        return rightToLeft
                            ? new Utf8SliceNode.LookbehindNode(body, node.Kind == Utf8TreeNodeKind.PositiveLookaround)
                            : new Utf8SliceNode.LookaheadNode(body, node.Kind == Utf8TreeNodeKind.PositiveLookaround);
                    if (node.N >= 0)
                    {
                        hasBalancing = true;
                        var popOrdinal = catalog.OrdinalFromNumber(node.N);
                        if (popOrdinal == 0) return new Utf8SliceNode.FailNode();
                        if (popOrdinal < 0) return null;
                        return new Utf8SliceNode.BalanceNode(popOrdinal - 1,
                            node.M < 0 ? -1 : catalog.OrdinalFromNumber(node.M) - 1, body);
                    }
                    if (node.M == 0) return depth == 0 ? body : null;
                    var ordinal = catalog.OrdinalFromNumber(node.M);
                    return ordinal <= 0 ? null : new Utf8SliceNode.CaptureNode(ordinal - 1, body);
                case Utf8TreeNodeKind.Backreference:
                    var reference = catalog.OrdinalFromNumber(node.M);
                    var ecmaReference = (node.Options & RegexOptions.ECMAScript) != 0;
                    return reference < 0 ? null : reference == 0
                        ? ecmaReference ? new Utf8SliceNode.EmptyNode() : new Utf8SliceNode.FailNode()
                        : new Utf8SliceNode.BackrefNode(reference - 1, foldCase, ecmaReference);
                case Utf8TreeNodeKind.BackreferenceConditional:
                case Utf8TreeNodeKind.ExpressionConditional:
                    var expression = node.Kind == Utf8TreeNodeKind.ExpressionConditional;
                    var firstBranch = expression ? 1 : 0;
                    if (loweredChildren.Length < firstBranch + 1 || loweredChildren.Length > firstBranch + 2) return null;
                    var yes = loweredChildren[firstBranch];
                    var no = loweredChildren.Length == firstBranch + 2
                        ? loweredChildren[firstBranch + 1]
                        : new Utf8SliceNode.EmptyNode();
                    var test = expression ? loweredChildren[0] : null;
                    return yes is null || no is null || expression && test is null ? null
                        : new Utf8SliceNode.ConditionalNode(expression ? -1 : catalog.OrdinalFromNumber(node.M) - 1, yes, no, test);
                case Utf8TreeNodeKind.Bol:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.Beginning, true);
                case Utf8TreeNodeKind.Beginning:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.Beginning, false);
                case Utf8TreeNodeKind.Eol:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.End, true);
                case Utf8TreeNodeKind.EndZ:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.End, false);
                case Utf8TreeNodeKind.End:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.VeryEnd, false);
                case Utf8TreeNodeKind.Start:
                    return new Utf8SliceNode.AnchorNode(Utf8SliceAnchorKind.Contiguous, false);
                case Utf8TreeNodeKind.Boundary:
                case Utf8TreeNodeKind.NonBoundary:
                    return new Utf8SliceNode.BoundaryNode(node.Kind == Utf8TreeNodeKind.Boundary);
                case Utf8TreeNodeKind.ECMABoundary:
                case Utf8TreeNodeKind.NonECMABoundary:
                    return new Utf8SliceNode.BoundaryNode(node.Kind == Utf8TreeNodeKind.ECMABoundary, Utf8SliceWordKind.Ecma);
                default:
                    return null;
            }
        }
        static Utf8SliceNode.LiteralRunNode LiteralRun(int[] scalars, bool foldCase, int validCount, long exactBytes) =>
            new(scalars, foldCase, foldCase ? validCount : (int)Math.Min(int.MaxValue, exactBytes),
                (int)Math.Min(int.MaxValue, foldCase ? (long)validCount * 4 : exactBytes));

        static Utf8SliceNode? DecodeClass(Utf8ScalarClass scalarClass, bool foldCase,
            Utf8ScalarCaseBehavior caseBehavior, Utf8ConstructionArena arena)
        {
            var data = scalarClass.Data;
            if (data.SequenceEqual([0, 2, 0, 0, 0x110000])) return new Utf8SliceNode.DotNode(true);
            if (data.SequenceEqual([1, 2, 0, '\n', '\n' + 1])) return new Utf8SliceNode.DotNode(false);
            // A complete, range-free shorthand needs no category or range builders.
            if (data.Length is 4 or 13 && data[1] == 0 && data[2] == data.Length - 3 &&
                Utf8ScalarAsciiProjector.TryGetShorthand(data[3..], out var shorthand, out var categoryNegated))
            {
                var negated = data[0] != 0;
                if (shorthand == Utf8ScalarAsciiProjector.Shorthand.Whitespace)
                {
                    var member = categoryNegated ? Utf8SliceShorthand.NonSpace : Utf8SliceShorthand.Space;
                    var members = arena.Allocate<Utf8SliceShorthand>(1, false);
                    members[0] = member;
                    var mask = arena.Allocate<byte>(16, true);
                    var (low, high) = WhitespaceBits(member);
                    BinaryPrimitives.WriteUInt64LittleEndian(mask, low);
                    BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), high);
                    return new Utf8SliceNode.SetNode(mask, negated, members, foldCase);
                }

                var categoryMask = shorthand == Utf8ScalarAsciiProjector.Shorthand.Word
                    ? Utf8SliceScalarClasses.WordCategories
                    : 1u << (int)UnicodeCategory.DecimalDigitNumber;
                var table = Utf8SliceCategoryTable.ForCategoryMask(categoryMask);
                var categories = arena.Allocate<Utf8SliceNode.CategorySetMember>(1, true);
                categories[0] = new(table, categoryNegated);
                return new Utf8SliceNode.CategorySetNode(arena.Allocate<byte>(16, true), negated, [], categories, foldCase);
            }
            // A complete ASCII definition needs only the published mask.
            // The final endpoint cheaply screens the usual wider definitions.
            if (data.Length > 3 && data[^1] <= 128 && Utf8ScalarAsciiProjector.TryProjectPositiveAsciiDefinition(scalarClass, out var ascii))
            {
                var asciiMask = arena.Allocate<byte>(16, true);
                BinaryPrimitives.WriteUInt64LittleEndian(asciiMask, ascii.LowMask);
                BinaryPrimitives.WriteUInt64LittleEndian(asciiMask.AsSpan(8), ascii.HighMask);
                var foldedMask = foldCase && !Utf8ScalarAsciiProjector.CloseAsciiCaseFiber(asciiMask, caseBehavior);
                return new Utf8SliceNode.SetNode(asciiMask, false, [], foldedMask);
            }
            if (data.IsEmpty) return null;
            var position = 0;
            var first = DecodeSegment(data, ref position, foldCase, caseBehavior, arena);
            if (first is null || position == data.Length) return first;

            // Only a subtraction chain needs to retain multiple segments.
            using var segments = new Utf8ConstructionBuffer<Utf8SliceNode>(arena.Budget);
            segments.Add(first);
            do
            {
                var segment = DecodeSegment(data, ref position, foldCase, caseBehavior, arena);
                if (segment is null) return null;
                segments.Add(segment);
            }
            while (position < data.Length);
            return Utf8SliceClassProgram.Subtract(segments, arena);

            static (ulong Low, ulong High) WhitespaceBits(Utf8SliceShorthand member) => member == Utf8SliceShorthand.Space
                ? (Utf8AsciiBytePredicates.WhitespaceMask, 0UL)
                : (~Utf8AsciiBytePredicates.WhitespaceMask, ulong.MaxValue);

            static Utf8SliceNode? DecodeSegment(ReadOnlySpan<int> data, ref int position, bool foldCase,
                Utf8ScalarCaseBehavior caseBehavior, Utf8ConstructionArena arena)
            {
                Utf8ConstructionScope.Checkpoint();
                if (data.Length - position < 3) return null;
                var followingSegment = position != 0;
                var negated = data[position] != 0;
                var rangeLength = data[position + 1];
                var categoryLength = data[position + 2];
                position += 3;
                if ((rangeLength & 1) != 0 || rangeLength < 0 || categoryLength < 0 ||
                    (long)rangeLength + categoryLength > data.Length - position) return null;
                var ranges = data.Slice(position, rangeLength);
                if (!Utf8ScalarAsciiProjector.TryProjectRanges(ranges, 0x110000, out var asciiRanges)) return null;
                position += rangeLength;
                using var categories = new Utf8ConstructionBuffer<Utf8SliceNode.CategorySetMember>(arena.Budget);
                using var members = new Utf8ConstructionBuffer<Utf8SliceShorthand>(arena.Budget);
                if (!DecodeCategories(data.Slice(position, categoryLength), categories, members, arena)) return null;
                position += categoryLength;
                var mask = arena.Allocate<byte>(16, true);
                BinaryPrimitives.WriteUInt64LittleEndian(mask, asciiRanges.LowMask);
                BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), asciiRanges.HighMask);
                using var unicode = new Utf8ConstructionBuffer<int>(arena.Budget);
                var pendingLow = -1;
                var pendingHigh = -1;
                for (var index = 0; index < ranges.Length; index += 2)
                {
                    Utf8ConstructionScope.Checkpoint();
                    var start = ranges[index];
                    if (index != 0 && start < ranges[index - 2]) return null;
                    var low = Math.Max(start, 128);
                    var high = ranges[index + 1];
                    if (low >= high) continue;
                    if (pendingLow >= 0 && low <= pendingHigh) pendingHigh = Math.Max(pendingHigh, high);
                    else
                    {
                        if (pendingLow >= 0) AppendRange(unicode, pendingLow, pendingHigh);
                        pendingLow = low;
                        pendingHigh = high;
                    }
                }
                if (pendingLow >= 0) AppendRange(unicode, pendingLow, pendingHigh);

                // The folded ASCII mask already covers each singleton in its
                // case fibers. Drop the table only when it adds no members.
                var covered = 0;
                if (foldCase)
                {
                    for (; covered < unicode.Count; covered += 2)
                    {
                        if (unicode[covered + 1] != unicode[covered] + 1 ||
                            !Rune.TryCreate(unicode[covered], out var alias)) break;
                        Utf8ConstructionScope.Checkpoint();
                        if (!Utf8SliceScalarClasses.MatchesMask(alias, mask, true, caseBehavior)) break;
                    }
                }
                if (covered != unicode.Count)
                    categories.Add(new Utf8SliceNode.CategorySetMember(
                        Utf8SliceCategoryTable.ForScalarRanges(arena.Take(unicode, true)), false));
                // The class decoder emits only space and non-space shorthands.
                // Hybrid instructions use their mask on ASCII and the original
                // shorthand bits for wider scalars.
                if (members.Count != 0)
                {
                    var low = BinaryPrimitives.ReadUInt64LittleEndian(mask);
                    var high = BinaryPrimitives.ReadUInt64LittleEndian(mask.AsSpan(8));
                    foreach (var member in members)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var (memberLow, memberHigh) = WhitespaceBits(member);
                        low |= memberLow;
                        high |= memberHigh;
                    }
                    BinaryPrimitives.WriteUInt64LittleEndian(mask, low);
                    BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), high);
                }
                var foldMask = foldCase && (categories.Count != 0 || members.Count != 0 ||
                    !Utf8ScalarAsciiProjector.CloseAsciiCaseFiber(mask, caseBehavior));
                var shorthand = arena.Take(members, followingSegment || position < data.Length);
                return categories.Count == 0
                    ? new Utf8SliceNode.SetNode(mask, negated, shorthand, foldMask)
                    : new Utf8SliceNode.CategorySetNode(mask, negated, shorthand, arena.Take(categories, true), foldMask);
            }
        }

        static void AppendRange(Utf8ConstructionBuffer<int> ranges, int low, int high)
        {
            ranges.Add(low);
            ranges.Add(high);
        }

        static bool DecodeCategories(ReadOnlySpan<int> encoded,
            Utf8ConstructionBuffer<Utf8SliceNode.CategorySetMember> categories,
            Utf8ConstructionBuffer<Utf8SliceShorthand> members, Utf8ConstructionArena arena)
        {
            for (var index = 0; index < encoded.Length; index++)
            {
                Utf8ConstructionScope.Checkpoint();
                if (encoded[index] == Utf8ScalarClass.RangePredicateCode)
                {
                    if (index + 2 >= encoded.Length) return false;
                    var negated = encoded[++index] != 0;
                    var length = encoded[++index];
                    if (length < 0 || (length & 1) != 0 || length > encoded.Length - index - 1) return false;
                    var ranges = arena.Allocate<int>(length, true);
                    for (var range = 0; range < length; range++) {
                        Utf8ConstructionScope.Checkpoint();
                        ranges[range] = encoded[++index];
                    }
                    for (var range = 0; range < length; range += 2)
                        if (ranges[range] < 0 || ranges[range] >= ranges[range + 1] || ranges[range + 1] > 0x110000) return false;
                    categories.Add(new Utf8SliceNode.CategorySetMember(Utf8SliceCategoryTable.ForScalarRanges(ranges), negated));
                    continue;
                }
                var code = encoded[index];
                if (code is 100 or -100)
                {
                    members.Add(code > 0 ? Utf8SliceShorthand.Space : Utf8SliceShorthand.NonSpace);
                    continue;
                }
                if (code == 0)
                {
                    var close = index + 1;
                    while (close < encoded.Length && encoded[close] != 0) {
                        Utf8ConstructionScope.Checkpoint();
                        close++;
                    }
                    if (close >= encoded.Length || close == index + 1) return false;
                    uint positive = 0, negative = 0;
                    for (var member = index + 1; member < close; member++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var value = encoded[member];
                        var number = Math.Abs((int)value);
                        if (number is < 1 or > 30) return false;
                        if (value > 0) positive |= 1u << (number - 1);
                        else negative |= 1u << (number - 1);
                    }
                    var mask = positive == 0 ? negative : positive & ~negative;
                    categories.Add(new Utf8SliceNode.CategorySetMember(Utf8SliceCategoryTable.ForCategoryMask(mask),
                        positive == 0));
                    index = close;
                    continue;
                }
                var category = Math.Abs((int)code);
                if (category is < 1 or > 30) return false;
                categories.Add(new Utf8SliceNode.CategorySetMember(Utf8SliceCategoryTable.ForCategoryMask(1u << (category - 1)), code < 0));
            }
            return true;
        }
    }
}
