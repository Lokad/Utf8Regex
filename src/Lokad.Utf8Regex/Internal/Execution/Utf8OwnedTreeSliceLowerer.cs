using System.Buffers.Binary;
using System.Text;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Internal.Execution;

/// <summary>Lowers the authoritative owned tree to the shared UTF-8 VM.
/// Capture identities and scoped options are already resolved by the front end;
/// this pass translates execution order and decoded class unions without
/// lexing the pattern again.</summary>
internal static class Utf8OwnedTreeSliceLowerer
{
    internal const int MaxAsciiLiteralProbe = 2048;
    private const int MaxStreamedInstructionReservation = 64;
    private const int StreamedCounterRepeatInstructions = 4;

    internal static (Utf8SliceAnchorKind Kind, bool Multiline)? GetAnchor(Utf8TreeNodeKind kind) => kind switch
    {
        Utf8TreeNodeKind.Bol => (Utf8SliceAnchorKind.Beginning, true),
        Utf8TreeNodeKind.Beginning => (Utf8SliceAnchorKind.Beginning, false),
        Utf8TreeNodeKind.Eol => (Utf8SliceAnchorKind.End, true),
        Utf8TreeNodeKind.EndZ => (Utf8SliceAnchorKind.End, false),
        Utf8TreeNodeKind.End => (Utf8SliceAnchorKind.VeryEnd, false),
        Utf8TreeNodeKind.Start => (Utf8SliceAnchorKind.Contiguous, false),
        _ => null,
    };

    // These fixed payloads are read-only through emission and matching.
    // Each program still admits the reference vector that publishes its masks.
    private static class UnicodeWhitespaceSets
    {
        private static readonly Utf8SliceNode.SetNode s_space = Create(Utf8SliceShorthand.Space);
        private static readonly Utf8SliceNode.SetNode s_nonSpace = Create(Utf8SliceShorthand.NonSpace);
        private static readonly Utf8SliceNode.SetNode s_notSpace = s_space with { Negated = true };
        private static readonly Utf8SliceNode.SetNode s_notNonSpace = s_nonSpace with { Negated = true };

        internal static Utf8SliceNode.SetNode Get(bool categoryNegated, bool negated) =>
            categoryNegated ? (negated ? s_notNonSpace : s_nonSpace) : (negated ? s_notSpace : s_space);

        private static Utf8SliceNode.SetNode Create(Utf8SliceShorthand member)
        {
            var mask = new byte[16];
            var (low, high) = WhitespaceBits(member);
            BinaryPrimitives.WriteUInt64LittleEndian(mask, low);
            BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), high);
            // Whitespace and its complement are invariant under case folding.
            return new(mask, false, [member], FoldCase: false);
        }
    }

    // The complete word and digit definitions are fixed. Their category flags
    // are independent, and the emitter still admits each program's vectors.
    private static class UnicodeCategorySets
    {
        private const int FoldCase = 1;
        private const int Negated = 2;
        private const int NegatedMember = 4;
        private static readonly byte[] s_emptyMask = new byte[16];
        private static readonly Utf8SliceNode.CategorySetNode[] s_words = Create(Utf8SliceCategoryTable.UnicodeWord,
            Utf8SliceCategoryTable.UnicodeWordAsciiMask, completeFolded: false);
        private static readonly Utf8SliceNode.CategorySetNode[] s_digits = Create(Utf8SliceCategoryTable.UnicodeDigit,
            Utf8SliceCategoryTable.UnicodeDigitAsciiMask, completeFolded: true);

        internal static Utf8SliceNode.CategorySetNode Get(bool word, bool categoryNegated, bool negated, bool foldCase)
        {
            var index = (foldCase ? FoldCase : 0) | (negated ? Negated : 0) | (categoryNegated ? NegatedMember : 0);
            return (word ? s_words : s_digits)[index];
        }

        private static Utf8SliceNode.CategorySetNode[] Create(Utf8SliceCategoryTable table, byte[] completeMask,
            bool completeFolded)
        {
            Utf8SliceNode.CategorySetMember[] positive = [new(table, false)];
            Utf8SliceNode.CategorySetMember[] negative = [new(table, true)];
            var forms = new Utf8SliceNode.CategorySetNode[8];
            for (var index = 0; index < forms.Length; index++)
            {
                var negated = (index & Negated) != 0;
                var categoryNegated = (index & NegatedMember) != 0;
                var foldCase = (index & FoldCase) != 0;
                // Emission completes only positive masks. A positive decimal
                // class discards case folding because digits have no aliases.
                var mask = !negated && !categoryNegated && (!foldCase || completeFolded) ? completeMask : s_emptyMask;
                forms[index] = new(mask, negated, [], categoryNegated ? negative : positive, foldCase);
            }
            return forms;
        }
    }

    private static (ulong Low, ulong High) WhitespaceBits(Utf8SliceShorthand member) => member == Utf8SliceShorthand.Space
        ? (Utf8AsciiBytePredicates.WhitespaceMask, 0UL)
        : (~Utf8AsciiBytePredicates.WhitespaceMask, ulong.MaxValue);

    internal static Utf8SliceNode.SetNode UnicodeSpaceSet => UnicodeWhitespaceSets.Get(categoryNegated: false, negated: false);

    internal static Utf8SliceNode GetCanonicalUnicodeShorthand(Utf8ScalarAsciiProjector.Shorthand shorthand, bool foldCase)
    {
        Utf8ConstructionScope.Checkpoint();
        return shorthand == Utf8ScalarAsciiProjector.Shorthand.Whitespace
            ? UnicodeSpaceSet
            : UnicodeCategorySets.Get(shorthand == Utf8ScalarAsciiProjector.Shorthand.Word, false, false, foldCase);
    }

    // Streamed emission uses the immutable shorthand metadata and the
    // projected mask separately. Only the staged tree needs a new node.
    internal static Utf8SliceNode? GetUnicodeShorthand(ReadOnlySpan<int> data, bool foldCase,
        Utf8ConstructionArena arena, byte[]? previousMask, out byte[]? projectedMask)
    {
        projectedMask = null;
        if (data is not [_, >= 0 and <= 16, 1 or 10, ..] ||
            (data[1] & 1) != 0 || data.Length != 3 + data[1] + data[2] ||
            !Utf8ScalarAsciiProjector.TryGetShorthand(data[(3 + data[1])..], out var shorthand, out var categoryNegated))
            return null;

        var negated = data[0] != 0;
        var rangeLength = data[1];
        if (rangeLength != 0 && foldCase) return null;
        Utf8SliceNode template;
        byte[] baseMask;
        if (shorthand == Utf8ScalarAsciiProjector.Shorthand.Whitespace)
        {
            var space = UnicodeWhitespaceSets.Get(categoryNegated, negated);
            template = space;
            baseMask = space.Mask16;
        }
        else
        {
            var category = UnicodeCategorySets.Get(shorthand == Utf8ScalarAsciiProjector.Shorthand.Word,
                categoryNegated, negated, foldCase);
            template = category;
            baseMask = category.Mask16;
        }
        if (rangeLength == 0) return template;

        var ranges = data.Slice(3, rangeLength);
        if (!Utf8ScalarAsciiProjector.TryProjectRanges(ranges, 128, out var ascii)) return null;

        // The immutable template supplies the ASCII portion of its shorthand.
        // Outer negation is applied by the emitted instruction.
        var low = ascii.LowMask | BinaryPrimitives.ReadUInt64LittleEndian(baseMask);
        var high = ascii.HighMask | BinaryPrimitives.ReadUInt64LittleEndian(baseMask.AsSpan(8));
        if (previousMask is not null && low == BinaryPrimitives.ReadUInt64LittleEndian(previousMask) &&
            high == BinaryPrimitives.ReadUInt64LittleEndian(previousMask.AsSpan(8)))
        {
            projectedMask = previousMask;
        }
        else
        {
            projectedMask = arena.Allocate<byte>(16, true);
            BinaryPrimitives.WriteUInt64LittleEndian(projectedMask, low);
            BinaryPrimitives.WriteUInt64LittleEndian(projectedMask.AsSpan(8), high);
        }
        return template;
    }

    private struct ConversionFrame(Utf8TreeNode node, bool measureWidth)
    {
        internal readonly Utf8TreeNode Node = node;
        internal Utf8SliceNode[]? Children;
        internal int NextChild;
        internal bool ChildWritesCaptures;
        internal Utf8OwnedFindOptimizations.WidthAccumulator Width = measureWidth ? new(node.Kind) : default;
    }

    internal static Utf8SliceProgram? TryLower(Utf8OwnedRegexTree tree, RegexOptions options)
    {
        var byteFacts = default(Utf8OwnedFindOptimizations.ByteFacts);
        return TryLower(tree, options, ref byteFacts);
    }

    internal static Utf8SliceProgram? TryLower(Utf8OwnedRegexTree tree, RegexOptions options,
        ref Utf8OwnedFindOptimizations.ByteFacts byteFacts,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default, Utf8ConstructionBudget? budget = null)
    {
        if (tree.CaptureCatalog is not { } catalog)
            return null;

        // Preparation fails as a whole if conversion declines. Standalone
        // callers can recover and keep their enclosing construction alive.
        using var construction = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= construction!.Budget;
        using var arena = new Utf8ConstructionArena(budget);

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
        var caseBehavior = (options & RegexOptions.CultureInvariant) != 0 ? Utf8ScalarCaseBehavior.Invariant : tree.CaseBehavior;
        if ((options & RegexOptions.Compiled) != 0)
            proofCompilation = proofCompilation == Utf8BoundedProgramEmitter.Compilation.Tiered
                ? Utf8BoundedProgramEmitter.Compilation.EagerOrTiered : Utf8BoundedProgramEmitter.Compilation.Eager;
        if ((options & (RegexOptions.RightToLeft | RegexOptions.NonBacktracking)) == 0 &&
            CanStreamBody(tree.Root, budget, out var reservation))
        {
            var flat = Utf8SliceLowerer.LowerOwnedBody(tree, reservation, options, catalog, caseBehavior,
                arena, proofCompilation, ref byteFacts);
            if (flat is not null) { arena.Complete(); construction?.Complete(); }
            return flat;
        }

        var root = TryConvertRoot(tree.Root, catalog, arena, caseBehavior, ref hasBalancing, ref hasCaptureWritingLazyRange, ref byteFacts);
        var program = root is null ? null : Utf8SliceLowerer.Lower(root, catalog.GroupNames,
            hasBalancing, tree.UsesIgnoreCase || (options & RegexOptions.IgnoreCase) != 0,
            (options & RegexOptions.RightToLeft) != 0, catalog,
            (options & RegexOptions.Compiled) != 0 && hasCaptureWritingLazyRange,
            tree.UsesLiteralClassBracketSyntax, caseBehavior,
            (options & RegexOptions.NonBacktracking) != 0, prepareUnbranchedSearch: true,
            proofCompilation: proofCompilation, budget: budget);
        if (program is not null) { arena.Complete(); construction?.Complete(); }
        return program;
    }

    private static bool CanStreamBody(Utf8TreeNode body, Utf8ConstructionBudget budget,
        out (int Instructions, int SetMasks) reservation)
    {
        // The last instruction is Accept. Collect the small capacity hint in
        // the existing bounded shape walk, without scanning literal payloads.
        var instructions = 1;
        reservation = default;
        if (body.IsLiteralClassRepeatSequence && !budget.HasActiveCheckpoint &&
            body is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8TreeNode[] terms })
        {
            // The parser already checked all three leaves. A single class
            // cannot trigger the streamed reservation of three or more masks.
            instructions += StreamedCounterRepeatInstructions + StreamedLiteralInstructions(terms[0]) +
                StreamedLiteralInstructions(terms[2]);
            if (instructions <= MaxStreamedInstructionReservation) reservation = (instructions, 0);
            else if (!budget.HasMemoryAllowance && budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
                budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
                budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth &&
                TryGetAsciiLiteralLength(terms[0], out var first) && TryGetAsciiLiteralLength(terms[2], out var last))
                reservation = (1 + StreamedCounterRepeatInstructions + first + last, 0);
            return true;
        }
        if (body.Kind is not (Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate or Utf8TreeNodeKind.Group)) return false;
        var remaining = 32;
        if (!CanStream(body, budget, 4, ref remaining, ref instructions, out var setMasks)) return false;
        if (instructions <= MaxStreamedInstructionReservation) reservation = (instructions, setMasks);
        return true;
    }

    private static int StreamedLiteralInstructions(Utf8TreeNode node) => node.Kind == Utf8TreeNodeKind.One ? 1
        : Math.Min(MaxStreamedInstructionReservation, node.LiteralUtf8?.Length ?? node.LiteralText.Length);

    private static bool TryGetAsciiLiteralLength(Utf8TreeNode node, out int length)
    {
        // The large hint must be exact so it transfers the admitted array
        // without growth or a final trim. Wider scalars use incremental growth.
        length = 0;
        if (node.MatchCaseInsensitive || node.IsCompactFoldedUtf8Run) return false;
        if (node.Kind == Utf8TreeNodeKind.One)
        {
            length = 1;
            return node.Ch < 128;
        }
        if (node.LiteralUtf8 is { } bytes)
        {
            length = bytes.Length;
            return length <= MaxAsciiLiteralProbe && Ascii.IsValid(bytes);
        }
        var text = node.LiteralText.Span;
        length = text.Length;
        return length <= MaxAsciiLiteralProbe && (node.IsSourceAsciiLiteral || Ascii.IsValid(text));
    }

    private static bool CanStream(Utf8TreeNode node, Utf8ConstructionBudget budget, int depth, ref int remaining,
        ref int instructions, out int setMasks)
    {
        setMasks = 0;
        var childCount = node.ChildCount;
        if (childCount == 0) return CountStreamedLeaf(node, budget, ref remaining, ref instructions);
        if (remaining-- == 0) return false;
        budget.Checkpoint();
        if (depth == 0) return false;
        if (node is { Kind: Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround, ChildCount: 1 } &&
            node.Child(0) is { Kind: Utf8TreeNodeKind.One or Utf8TreeNodeKind.Set, ChildCount: 0 } assertion)
        {
            // A lookbehind contributes only its dispatch entry to this program.
            // The one-instruction body is compiled with its own Accept.
            if ((node.Options & RegexOptions.RightToLeft) == 0)
                instructions += node.Kind == Utf8TreeNodeKind.PositiveLookaround ? 4 : 3;
            return CanStream(assertion, budget, depth - 1, ref remaining, ref instructions, out _);
        }
        if (node is { Kind: Utf8TreeNodeKind.Capture, M: > 0, N: < 0, ChildCount: 1 })
        {
            instructions += 2;
            return CanStream(node.Child(0), budget, depth - 1, ref remaining, ref instructions, out _);
        }
        // A noncapturing group around a sequence or choice emits only its
        // children. Groups around atoms can expose adjacent simplifications.
        if (node is { Kind: Utf8TreeNodeKind.Group, ChildCount: 1 } &&
            node.Child(0) is { Kind: Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate } grouped)
            return CanStream(grouped, budget, depth - 1, ref remaining, ref instructions, out _);
        if (node is { Kind: Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop, ChildCount: 1 })
        {
            var body = node.Child(0);
            if (body is { Kind: Utf8TreeNodeKind.Group, ChildCount: 1 })
            {
                if (depth <= 1 || remaining-- == 0) return false;
                body = body.Child(0);
                depth--;
            }
            if (node is { M: 0, N: 1 } && body.Kind is Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate)
            {
                // An optional group uses a fork and, for lazy priority, a jump.
                instructions += node.Kind == Utf8TreeNodeKind.Lazyloop ? 2 : 1;
            }
            else if (node is { Kind: Utf8TreeNodeKind.Loop, M: 2 or 3 } && node.M == node.N)
            {
                var bodyInstructions = 0;
                if (!CanStream(body, budget, depth - 1, ref remaining, ref bodyInstructions, out _))
                    return false;
                // Small fixed bodies may emit copies or lower to one body
                // with a counter header, back edge, and exit.
                instructions += Math.Max(node.M * bodyInstructions, bodyInstructions + 3);
                return true;
            }
            else return false;
            return CanStream(body, budget, depth - 1, ref remaining, ref instructions, out _);
        }
        var kind = node.Kind;
        if (kind is not (Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate) ||
            childCount is < 2 or > 8) return false;
        // The general emitter can replace these alternatives with a set.
        if (kind == Utf8TreeNodeKind.Alternate && childCount == 2 &&
            IsAsciiChoice(node.Child(0)) && IsAsciiChoice(node.Child(1))) return false;

        if (kind == Utf8TreeNodeKind.Alternate) instructions += 2 * (childCount - 1);
        var previousNegatedRepeat = false;
        var concatenate = kind == Utf8TreeNodeKind.Concatenate;
        var countMasks = depth == 4 && concatenate && childCount >= 3;
        var children = node.Children as Utf8TreeNode[];
        Utf8ScalarClass previousAscii = default;
        object? earlierAscii = null;
        for (var index = 0; index < childCount; index++)
        {
            var child = children is not null ? children[index] : node.Child(index);
            // The general emitter can simplify two adjacent negated class runs.
            var negatedRepeat = concatenate &&
                child is { Kind: Utf8TreeNodeKind.Setloop, M: 1, IsUnboundedRepeat: true,
                ScalarClass.Data: [not 0, ..] };
            if (previousNegatedRepeat && negatedRepeat) return false;
            // Terminal children need the same visit and checkpoint, with no
            // descendant inspection or competing mask reservation.
            if (child.Children is null)
            {
                if (!CountStreamedLeaf(child, budget, ref remaining, ref instructions)) return false;
            }
            else if (!CanStream(child, budget, depth - 1, ref remaining, ref instructions, out _)) return false;
            previousNegatedRepeat = negatedRepeat;
            // Estimate table capacity from small class shapes. Emission still
            // decodes each predicate before publishing a mask.
            if (countMasks && child is { Kind: Utf8TreeNodeKind.Set or Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy,
                    MatchCaseInsensitive: false, ScalarClass: { } ascii } && MayProjectMask(ascii.Data))
            {
                // Two shared immutable definitions can alternate without
                // growing the table. Adjacent projected masks can also agree.
                if (!ReferenceEquals(ascii.Payload, earlierAscii) && !ascii.Data.SequenceEqual(previousAscii.Data))
                {
                    setMasks++;
                    earlierAscii = previousAscii.Payload;
                    previousAscii = ascii;
                }
            }
        }
        return true;

        static bool IsAsciiChoice(Utf8TreeNode child) =>
            child is { Kind: Utf8TreeNodeKind.One, MatchCaseInsensitive: false, Ch: < (char)128 };

        static bool MayProjectMask(ReadOnlySpan<int> data)
        {
            if (data is [0, > 0 and <= 16, 0, .., <= 128]) return true;
            if (data is not [0, >= 0 and <= 16, 1 or 10, ..] ||
                data.Length != 3 + data[1] + data[2] || (data[1] & 1) != 0 || data[2 + data[1]] > 128)
                return false;
            // Decimal and whitespace have individual tags. The word predicate
            // starts and ends with a group marker. Other masks may share that
            // shape, which can only overestimate this bounded reservation.
            return data[2] == 1 ? data[^1] is 9 or -9 or 100 or -100 : data[3 + data[1]] == 0 && data[^1] == 0;
        }
    }

    private static bool CountStreamedLeaf(Utf8TreeNode node, Utf8ConstructionBudget budget,
        ref int remaining, ref int instructions)
    {
        if (remaining-- == 0) return false;
        budget.Checkpoint();
        var count = node.Kind switch
        {
            Utf8TreeNodeKind.Empty => 0,
            Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi => StreamedLiteralInstructions(node),
            Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy or
                Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy => StreamedCounterRepeatInstructions,
            Utf8TreeNodeKind.Set or Utf8TreeNodeKind.Nothing or Utf8TreeNodeKind.Backreference or
                Utf8TreeNodeKind.Beginning or Utf8TreeNodeKind.Bol or Utf8TreeNodeKind.End or Utf8TreeNodeKind.EndZ or
                Utf8TreeNodeKind.Eol or Utf8TreeNodeKind.Start or Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary or
                Utf8TreeNodeKind.ECMABoundary or Utf8TreeNodeKind.NonECMABoundary => 1,
            _ => -1,
        };
        if (count < 0) return false;
        instructions += count;
        return true;
    }

    internal static Utf8SliceNode? TryConvertRoot(Utf8TreeNode root, Utf8CaptureCatalog catalog,
        Utf8ConstructionArena arena, Utf8ScalarCaseBehavior caseBehavior,
        ref bool hasBalancing, ref bool hasCaptureWritingLazyRange)
    {
        var byteFacts = default(Utf8OwnedFindOptimizations.ByteFacts);
        return TryConvertRoot(root, catalog, arena, caseBehavior, ref hasBalancing, ref hasCaptureWritingLazyRange, ref byteFacts);
    }

    internal static Utf8SliceNode? TryConvertRoot(Utf8TreeNode root, Utf8CaptureCatalog catalog,
        Utf8ConstructionArena arena, Utf8ScalarCaseBehavior caseBehavior, ref bool hasBalancing,
        ref bool hasCaptureWritingLazyRange, ref Utf8OwnedFindOptimizations.ByteFacts byteFacts,
        bool emitRepeatBodyOnly = false)
    {
        var measureWidth = byteFacts.Enabled;
        var budget = arena.Budget;
        var entryDepth = budget.Depth;
        if (measureWidth)
        {
            budget.EnterDepth();
            byteFacts.Enter(root, 0);
        }
        if (root.ChildCount == 0)
        {
            try
            {
                budget.Checkpoint();
                if (measureWidth)
                    byteFacts.Observe(root, 0, new Utf8OwnedFindOptimizations.WidthAccumulator(root.Kind).Complete(root));
                return ConvertNode(root, catalog, null, null, false, arena, caseBehavior,
                    ref hasBalancing, ref hasCaptureWritingLazyRange, emitRepeatBodyOnly);
            }
            finally { if (measureWidth) budget.LeaveDepth(); }
        }

        // The body and its first compound child can resume from local frames.
        // Admit a buffer when a third compound node needs to suspend.
        var rootFrame = new ConversionFrame(root, measureWidth);
        ConversionFrame firstChild = default;
        Utf8ConstructionBuffer<ConversionFrame>? continuations = null;
        var depth = 0;
        try
        {
            Utf8SliceNode? singleChild = null;
            while (true)
            {
                budget.Checkpoint();
                ref var frame = ref CurrentFrame(depth, ref rootFrame, ref firstChild, continuations);
                var node = frame.Node;
                var childCount = node.ChildCount;
                Utf8SliceNode? lowered;
                bool captures;
                Utf8OwnedFindOptimizations.ByteWidth width = default;
                if (frame.NextChild < childCount)
                {
                    var child = node.Child(frame.NextChild++);
                    if (measureWidth)
                    {
                        budget.EnterDepth();
                        byteFacts.Enter(child, depth + 1);
                    }
                    if (child.ChildCount != 0)
                    {
                        var childFrame = new ConversionFrame(child, measureWidth);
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

                    budget.Checkpoint();
                    lowered = ConvertNode(child, catalog, null, null, false, arena, caseBehavior,
                        ref hasBalancing, ref hasCaptureWritingLazyRange);
                    captures = WritesCapture(child);
                    if (measureWidth)
                    {
                        width = new Utf8OwnedFindOptimizations.WidthAccumulator(child.Kind).Complete(child);
                        byteFacts.Observe(child, depth + 1, width);
                        budget.LeaveDepth();
                    }
                }
                else
                {
                    captures = frame.ChildWritesCaptures || WritesCapture(node);
                    lowered = ConvertNode(node, catalog, childCount == 1 ? singleChild : null,
                        frame.Children, frame.ChildWritesCaptures, arena, caseBehavior, ref hasBalancing, ref hasCaptureWritingLazyRange);
                    if (measureWidth)
                    {
                        width = frame.Width.Complete(node);
                        byteFacts.Observe(node, depth, width);
                        budget.LeaveDepth();
                    }
                    if (depth == 0) return lowered;
                    if (depth > 1) continuations!.Pop();
                    depth--;
                }
                if (lowered is null) return null;
                ref var parent = ref CurrentFrame(depth, ref rootFrame, ref firstChild, continuations);
                parent.ChildWritesCaptures |= captures;
                if (measureWidth) parent.Width.AddChild(parent.Node.Kind, parent.NextChild, width);
                // A unary parent resumes immediately. For other parents, write
                // straight into the admitted array in the order emission uses.
                var siblingCount = parent.Node.ChildCount;
                if (siblingCount == 1) singleChild = lowered;
                else
                {
                    var children = parent.Children ??= arena.Allocate<Utf8SliceNode>(siblingCount, false);
                    var reverse = parent.Node.Kind == Utf8TreeNodeKind.Concatenate &&
                        (parent.Node.Options & RegexOptions.RightToLeft) != 0;
                    children[reverse ? siblingCount - parent.NextChild : parent.NextChild - 1] = lowered;
                }
            }
        }
        finally
        {
            try { continuations?.Dispose(); }
            finally { if (measureWidth) while (budget.Depth > entryDepth) budget.LeaveDepth(); }
        }

        static ref ConversionFrame CurrentFrame(int depth, ref ConversionFrame rootFrame,
            ref ConversionFrame firstChild, Utf8ConstructionBuffer<ConversionFrame>? continuations)
        {
            if (depth == 0) return ref rootFrame;
            if (depth == 1) return ref firstChild;
            return ref continuations!.Peek();
        }

        static bool WritesCapture(Utf8TreeNode node) => node.Kind == Utf8TreeNodeKind.Capture && (node.M > 0 || node.N >= 0);

        static Utf8SliceNode? ConvertNode(Utf8TreeNode node, Utf8CaptureCatalog catalog,
            Utf8SliceNode? child, Utf8SliceNode[]? children, bool childWritesCaptures,
            Utf8ConstructionArena arena, Utf8ScalarCaseBehavior caseBehavior,
            ref bool hasBalancing, ref bool hasCaptureWritingLazyRange, bool emitRepeatBodyOnly = false)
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
                    // The conversion checks interruption before visiting the
                    // node. Keep the ASCII probe bounded like other literal scans.
                    if (node.LiteralUtf8 is { } utf8)
                    {
                        if (utf8.Length <= MaxAsciiLiteralProbe && Ascii.IsValid(utf8))
                        {
                            Utf8ConstructionScope.Checkpoint();
                            return LiteralRun(utf8, utf8.Length, utf8.Length, utf8.Length, foldCase, rightToLeft,
                                node.IsCompactFoldedUtf8Run);
                        }

                        var nativeCount = 0;
                        for (var offset = 0; offset < utf8.Length; nativeCount++)
                        {
                            Utf8ConstructionScope.Checkpoint();
                            if (utf8[offset] < 128) { offset++; continue; }
                            if (Rune.DecodeFromUtf8(utf8.AsSpan(offset), out _, out var consumed) != System.Buffers.OperationStatus.Done)
                                return null;
                            offset += consumed;
                        }
                        return LiteralRun(utf8, nativeCount, nativeCount, utf8.Length, foldCase, rightToLeft,
                            node.IsCompactFoldedUtf8Run);
                    }
                    if (node.IsSourceAsciiLiteral)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        return LiteralRun(node, node.N, node.N, node.N, foldCase, rightToLeft);
                    }
                    if (node.Str is not { } text) return null;
                    if (text.Length <= MaxAsciiLiteralProbe && Ascii.IsValid(text))
                    {
                        Utf8ConstructionScope.Checkpoint();
                        return LiteralRun(text, text.Length, text.Length, text.Length, foldCase, rightToLeft);
                    }

                    var count = 0;
                    var validCount = 0;
                    long exactBytes = 0;
                    for (var index = 0; index < text.Length; count++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var value = text[index++];
                        if (!char.IsSurrogate(value))
                        {
                            validCount++;
                            exactBytes += value < 0x80 ? 1 : value < 0x800 ? 2 : 3;
                        }
                        else if (index < text.Length && char.IsSurrogatePair(value, text[index]))
                        {
                            validCount++;
                            exactBytes += 4;
                            index++;
                        }
                    }
                    return LiteralRun(text, count, validCount, exactBytes, foldCase, rightToLeft);
                case Utf8TreeNodeKind.Concatenate:
                    return new Utf8SliceNode.ConcatNode(children ?? CompositeChildren(child, arena));
                case Utf8TreeNodeKind.Alternate:
                    return new Utf8SliceNode.AlternationNode(children ?? CompositeChildren(child, arena));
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
                    if (atom is null || emitRepeatBodyOnly) return atom;
                    return new Utf8SliceNode.RepeatNode(atom, node.M, node.IsUnboundedRepeat ? long.MaxValue : node.N,
                        node.Kind is Utf8TreeNodeKind.Onelazy or Utf8TreeNodeKind.Setlazy);
                case Utf8TreeNodeKind.Loop:
                case Utf8TreeNodeKind.Lazyloop:
                    if (child is null) return null;
                    hasCaptureWritingLazyRange |= node.Kind == Utf8TreeNodeKind.Lazyloop &&
                        !node.IsUnboundedRepeat && node.N > 1 && node.N > node.M && childWritesCaptures;
                    return new Utf8SliceNode.RepeatNode(child, node.M, node.IsUnboundedRepeat ? long.MaxValue : node.N,
                        node.Kind == Utf8TreeNodeKind.Lazyloop);
                case Utf8TreeNodeKind.Group:
                case Utf8TreeNodeKind.Capture:
                case Utf8TreeNodeKind.Atomic:
                case Utf8TreeNodeKind.PositiveLookaround:
                case Utf8TreeNodeKind.NegativeLookaround:
                    if (child is not { } body) return null;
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
                    var loweredChildren = children is not null ? children.AsSpan() : child is null
                        ? default : new ReadOnlySpan<Utf8SliceNode>(in child);
                    var expression = node.Kind == Utf8TreeNodeKind.ExpressionConditional;
                    var firstBranch = expression ? 1 : 0;
                    if (loweredChildren.Length < firstBranch + 1 || loweredChildren.Length > firstBranch + 2) return null;
                    var yes = loweredChildren[firstBranch];
                    var no = loweredChildren.Length == firstBranch + 2
                        ? loweredChildren[firstBranch + 1]
                        : new Utf8SliceNode.EmptyNode();
                    var test = expression ? loweredChildren[0] : null;
                    return new Utf8SliceNode.ConditionalNode(expression ? -1 : catalog.OrdinalFromNumber(node.M) - 1, yes, no, test);
                case Utf8TreeNodeKind.Boundary:
                case Utf8TreeNodeKind.NonBoundary:
                    return new Utf8SliceNode.BoundaryNode(node.Kind == Utf8TreeNodeKind.Boundary);
                case Utf8TreeNodeKind.ECMABoundary:
                case Utf8TreeNodeKind.NonECMABoundary:
                    return new Utf8SliceNode.BoundaryNode(node.Kind == Utf8TreeNodeKind.ECMABoundary, Utf8SliceWordKind.Ecma);
                default:
                    return GetAnchor(node.Kind) is { } anchor
                        ? new Utf8SliceNode.AnchorNode(anchor.Kind, anchor.Multiline) : null;
            }
        }
        static Utf8SliceNode[] CompositeChildren(Utf8SliceNode? child, Utf8ConstructionArena arena)
        {
            if (child is null) return [];
            var children = arena.Allocate<Utf8SliceNode>(1, false);
            children[0] = child;
            return children;
        }

        static Utf8SliceNode.LiteralRunNode LiteralRun(object source, int count, int validCount, long exactBytes,
            bool foldCase, bool rightToLeft, bool useInvariantAsciiSets = false) =>
            new(source, count, foldCase ? validCount : (int)Math.Min(int.MaxValue, exactBytes),
                (int)Math.Min(int.MaxValue, foldCase ? (long)validCount * 4 : exactBytes),
                foldCase, rightToLeft, useInvariantAsciiSets);

        static Utf8SliceNode? DecodeClass(Utf8ScalarClass scalarClass, bool foldCase,
            Utf8ScalarCaseBehavior caseBehavior, Utf8ConstructionArena arena)
        {
            if (foldCase && caseBehavior == Utf8ScalarCaseBehavior.Invariant &&
                scalarClass.TryGetInvariantLiteralSet() is { } literalSet)
                return literalSet;
            if (!foldCase && scalarClass.TryGetFixedAsciiSet() is { } fixedSet)
            {
                arena.Budget.Checkpoint();
                return fixedSet;
            }

            var data = scalarClass.Data;
            if (data.SequenceEqual([0, 2, 0, 0, 0x110000])) return new Utf8SliceNode.DotNode(true);
            if (data.SequenceEqual([1, 2, 0, '\n', '\n' + 1])) return new Utf8SliceNode.DotNode(false);
            if (scalarClass.CanonicalPositiveShorthand is not Utf8ScalarAsciiProjector.Shorthand.None and var canonical)
                return GetCanonicalUnicodeShorthand(canonical, foldCase);
            if (GetUnicodeShorthand(data, foldCase, arena, previousMask: null, out var projectedMask) is { } shorthand)
                return projectedMask is null ? shorthand : shorthand is Utf8SliceNode.SetNode space
                    ? space with { Mask16 = projectedMask }
                    : (Utf8SliceNode.CategorySetNode)shorthand with { Mask16 = projectedMask };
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
                    var low = Math.Max(ranges[index], 128);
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
