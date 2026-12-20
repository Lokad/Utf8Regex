using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Internal.Execution;

/// <summary>Unicode shorthand classes for the owned slice. Odd values are
/// the complements of the preceding even value.</summary>
internal enum Utf8SliceShorthand : byte
{
    Digit = 0,
    NonDigit = 1,
    Word = 2,
    NonWord = 3,
    Space = 4,
    NonSpace = 5,
}

// Boundary instruction B stores word membership; its existing encodings stay
// Unicode=0 and ECMA=1. Strict ASCII excludes ECMA's U+0130 member.
internal enum Utf8SliceWordKind : byte
{
    Unicode,
    Ecma,
    Ascii,
}

/// <summary>Anchor flavors for the owned slice: line edges honor Multiline,
/// absolute edges ignore it.</summary>
internal enum Utf8SliceAnchorKind : byte
{
    Beginning = 0,
    End = 1,
    VeryEnd = 2,
    Contiguous = 3,
    // Transported by the scalar lowerer for the POSIX runner. The profile
    // owns the word predicate, including its directional assertions.
    WordBoundary,
    NonWordBoundary,
    WordStart,
    WordEnd,
}

/// <summary>Immutable scalar node lowered into a slice program.</summary>
internal abstract record Utf8SliceNode
{
    internal enum EmissionShape : byte
    {
        Other,
        Atom,
        AtomRepeat,
        ShortSequence,
        ShortRepeatSequence,
        NestedRepeatSequence,
    }

    // IsZeroWidth is used by NonBacktracking expansion. The other facts are
    // identical across modes. Composite nodes take ownership of filled arrays.
    internal readonly record struct NodeFacts(bool CanMatchEmpty, bool IsZeroWidth, EmissionShape Shape,
        int Minimum, int Maximum);

    internal virtual NodeFacts Facts => this switch
    {
        LiteralNode literal => LiteralFacts(literal),
        LiteralRunNode run => new(run.ScalarCount == 0, run.MaximumBytes == 0, EmissionShape.Atom,
            run.MinimumBytes, run.MaximumBytes),
        EmptyNode or AnchorNode or BoundaryNode => new(true, true, EmissionShape.Atom, 0, 0),
        FailNode => new(false, true, EmissionShape.Atom, 0, int.MaxValue),
        SetNode set => new(false, false, EmissionShape.Atom, 1,
            set.Negated || set.FoldCase || set.Members.Length != 0 ? 4 : 1),
        DotNode or ShorthandNode or CategorySetNode => new(false, false, EmissionShape.Atom, 1, 4),
        BackrefNode => new(true, false, EmissionShape.Atom, 0, int.MaxValue),
        LookaheadNode or LookbehindNode => new(true, true, EmissionShape.Other, 0, 0),
        _ => new(false, false, EmissionShape.Other, 0, int.MaxValue),
    };

    private static NodeFacts LiteralFacts(LiteralNode literal)
    {
        if (!Rune.IsValid(literal.Value)) return new(false, true, EmissionShape.Atom, 0, 0);
        var width = literal.Value < 0x80 ? 1 : literal.Value < 0x800 ? 2 : literal.Value < 0x10000 ? 3 : 4;
        return literal.FoldCase ? new(false, false, EmissionShape.Atom, 1, 4)
            : new(false, false, EmissionShape.Atom, width, width);
    }

    private static NodeFacts RepeatFacts(Utf8SliceNode body, long minimum, long maximum)
    {
        var fact = body.Facts;
        var shape = fact.Shape == EmissionShape.Atom && body is not (CaptureNode or AtomicNode)
            ? EmissionShape.AtomRepeat : EmissionShape.Other;
        return new(minimum == 0 || fact.CanMatchEmpty, maximum == 0 || fact.IsZeroWidth, shape,
            SaturateWidth((long)fact.Minimum * minimum), maximum == long.MaxValue || fact.Maximum == int.MaxValue
                ? int.MaxValue : SaturateWidth((long)fact.Maximum * maximum));
    }

    private static NodeFacts SequenceFacts(Utf8SliceNode[] children)
    {
        var empty = true;
        var zero = true;
        var shallow = true;
        var bounded = children.Length <= 8;
        var atomRepeat = false;
        var wrappedRepeat = false;
        long minimum = 0, maximum = 0;
        foreach (var child in children)
        {
            Utf8ConstructionScope.Checkpoint();
            var fact = child.Facts;
            empty &= fact.CanMatchEmpty;
            zero &= fact.IsZeroWidth;
            minimum += fact.Minimum;
            maximum += fact.Maximum;

            // Preserve the emitter's pre-existing three-frame spill hint for
            // a small sequence with one nested capture or atomic sequence.
            switch (fact.Shape)
            {
                case EmissionShape.Atom:
                    break;
                case EmissionShape.AtomRepeat:
                    atomRepeat = true;
                    break;
                case EmissionShape.ShortRepeatSequence:
                    wrappedRepeat |= child is CaptureNode or AtomicNode;
                    goto case EmissionShape.ShortSequence;
                case EmissionShape.ShortSequence:
                    shallow = false;
                    break;
                default:
                    bounded = false;
                    break;
            }
        }
        var shape = EmissionShape.Other;
        if (bounded)
        {
            if (shallow) shape = atomRepeat ? EmissionShape.ShortRepeatSequence : EmissionShape.ShortSequence;
            else if (wrappedRepeat) shape = EmissionShape.NestedRepeatSequence;
        }
        return new(empty, zero, shape, SaturateWidth(minimum), SaturateWidth(maximum));
    }

    private static NodeFacts AlternativeFacts(Utf8SliceNode[] branches)
    {
        var empty = false;
        var zero = true;
        var minimum = int.MaxValue;
        var maximum = 0;
        foreach (var branch in branches)
        {
            Utf8ConstructionScope.Checkpoint();
            var fact = branch.Facts;
            empty |= fact.CanMatchEmpty;
            zero &= fact.IsZeroWidth;
            minimum = Math.Min(minimum, fact.Minimum);
            maximum = Math.Max(maximum, fact.Maximum);
        }
        return new(empty, zero, EmissionShape.Other, branches.Length == 0 ? 0 : minimum, maximum);
    }

    private static NodeFacts ConditionalFacts(NodeFacts yes, NodeFacts no) =>
        new(yes.CanMatchEmpty || no.CanMatchEmpty, yes.IsZeroWidth && no.IsZeroWidth, EmissionShape.Other,
            Math.Min(yes.Minimum, no.Minimum), Math.Max(yes.Maximum, no.Maximum));

    private static int SaturateWidth(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    internal sealed record EmptyNode() : Utf8SliceNode;
    internal sealed record FailNode() : Utf8SliceNode;

    internal sealed record LiteralNode(int Value, bool FoldCase) : Utf8SliceNode;

    // Borrow the parser's admitted string or UTF-8 bytes through emission.
    internal sealed record LiteralRunNode(object Source, int ScalarCount, int MinimumBytes, int MaximumBytes,
        bool FoldCase, bool RightToLeft, bool UseInvariantAsciiSets = false) : Utf8SliceNode;

    internal sealed record SetNode(byte[] Mask16, bool Negated, Utf8SliceShorthand[] Members, bool FoldCase) : Utf8SliceNode;

    internal sealed record ConcatNode(Utf8SliceNode[] Children) : Utf8SliceNode
    {
        public Utf8SliceNode[] Children { get; } = Children;
        internal override NodeFacts Facts { get; } = SequenceFacts(Children);
    }

    internal sealed record AlternationNode(Utf8SliceNode[] Branches) : Utf8SliceNode
    {
        public Utf8SliceNode[] Branches { get; } = Branches;
        internal override NodeFacts Facts { get; } = AlternativeFacts(Branches);
    }

    // Finite bounds fit uint below UINT_MAX; long.MaxValue alone means unbounded.
    internal sealed record RepeatNode(Utf8SliceNode Body, long Minimum, long Maximum, bool Lazy) : Utf8SliceNode
    {
        public Utf8SliceNode Body { get; } = Body;
        public long Minimum { get; } = Minimum;
        public long Maximum { get; } = Maximum;
        internal override NodeFacts Facts { get; } = RepeatFacts(Body, Minimum, Maximum);

        // Mandatory iterations need not participate in the optional loop's
        // zero-progress guard. Python's REPEAT/UNTIL distinction requires this.
        internal bool GuardEmptyAfterMinimum { get; init; }
    }

    internal sealed record CaptureNode(int Slot, Utf8SliceNode Body) : Utf8SliceNode
    {
        public Utf8SliceNode Body { get; } = Body;
        internal override NodeFacts Facts { get; } = Body.Facts;
    }

    internal sealed record DotNode(bool MatchNewline) : Utf8SliceNode;

    internal sealed record AnchorNode(Utf8SliceAnchorKind Anchor, bool MatchMultiline) : Utf8SliceNode;

    internal sealed record BoundaryNode(bool IsWordBoundary, Utf8SliceWordKind WordKind = Utf8SliceWordKind.Unicode)
        : Utf8SliceNode
    {
        // ASCII word membership is shared by all boundary kinds. The optional
        // fixed, bounded predicate handles only wider scalars.
        internal Func<int, bool>? NonAsciiWordPredicate { get; init; }
    }

    internal sealed record ShorthandNode(Utf8SliceShorthand Shorthand) : Utf8SliceNode;

    internal sealed record BackrefNode(int Slot, bool FoldCase, bool AllowUnmatched) : Utf8SliceNode
    {

        // An owned profile may supply a bounded simple-scalar lowercase table.
        internal Func<int, int>? LowerScalar { get; init; }
    }
    internal readonly struct CategorySetMember
    {
        internal CategorySetMember(Utf8SliceCategoryTable table, bool negated)
        {
            Table = table;
            Negated = negated;
            PlainCategoryMask = !negated && table is { Ranges.Length: 0, ClassProgram: null, ScalarPredicate: null }
                ? table.Mask : 0;
        }

        internal Utf8SliceCategoryTable Table { get; }
        internal bool Negated { get; }
        internal uint PlainCategoryMask { get; }
    }
    internal sealed record CategorySetNode(byte[] Mask16, bool Negated, Utf8SliceShorthand[] Members, CategorySetMember[] Categories, bool FoldCase) : Utf8SliceNode;
    internal sealed record LookaheadNode(Utf8SliceNode Body, bool Positive) : Utf8SliceNode;
    internal sealed record LookbehindNode(Utf8SliceNode Body, bool Positive) : Utf8SliceNode
    {
        internal uint? ForwardScalarCount { get; init; }
    }
    internal sealed record BalanceNode(int PopSlot, int CaptureSlot, Utf8SliceNode Body) : Utf8SliceNode
    {
        public Utf8SliceNode Body { get; } = Body;
        internal override NodeFacts Facts { get; } = Body.Facts with { CanMatchEmpty = true, Shape = EmissionShape.Other };
    }

    internal sealed record AtomicNode(Utf8SliceNode Body) : Utf8SliceNode
    {
        public Utf8SliceNode Body { get; } = Body;
        internal override NodeFacts Facts { get; } = Body.Facts;
    }

    internal sealed record ConditionalNode(int TestSlot, Utf8SliceNode YesBody, Utf8SliceNode NoBody, Utf8SliceNode? TestBody) : Utf8SliceNode
    {
        public Utf8SliceNode YesBody { get; } = YesBody;
        public Utf8SliceNode NoBody { get; } = NoBody;
        internal override NodeFacts Facts { get; } = ConditionalFacts(YesBody.Facts, NoBody.Facts);
    }
}

/// <summary>Flat immutable instruction kinds for the owned slice runner.</summary>
internal enum Utf8SliceInstructionKind : byte
{
    Literal = 0,
    Set = 1,
    Fork = 2,
    Jump = 3,
    RepeatGreedy = 4,
    RepeatLazy = 5,
    RepeatEnd = 6,
    RepeatExit = 7,
    CaptureStart = 8,
    CaptureEnd = 9,
    Accept = 10,
    Dot = 11,
    Anchor = 12,
    Boundary = 13,
    Shorthand = 14,
    Backref = 15,
    Fail = 16,
    Lookbehind = 17,
    Commit = 18,
    Hybrid = 19,
    BalancePop = 20,
    AtomicCommit = 21,
    Lookahead = 22,
    TestGroup = 23,
    CategorySet = 25,
    BalanceStart = 27,
    RepeatGreedyAfterMinimum = 28,
    RepeatLazyAfterMinimum = 29,
}

/// <summary>Unicode property table for one owned category atom: a
/// UnicodeCategory bit mask for general categories/groups plus half-open
/// scalar-valued half-open range endpoint pairs for named blocks/literal ranges,
/// or one immutable class subtraction program.</summary>
internal sealed class Utf8SliceCategoryTable
{
    private Utf8SliceCategoryTable(uint mask, int[] ranges, Utf8SliceClassProgram? classProgram, Func<int, bool>? scalarPredicate)
    { Mask = mask; Ranges = ranges; ClassProgram = classProgram; ScalarPredicate = scalarPredicate; }

    internal static ulong ObjectBytes => Utf8ConstructionBudget.ObjectBytes<(uint, int[], Utf8SliceClassProgram?, Func<int, bool>?)>();

    internal static Utf8SliceCategoryTable UnicodeWord => FixedShorthands.Word;
    internal static Utf8SliceCategoryTable UnicodeDigit => FixedShorthands.Digit;
    internal static byte[] UnicodeWordAsciiMask => FixedShorthands.WordAsciiMask;
    internal static byte[] UnicodeDigitAsciiMask => FixedShorthands.DigitAsciiMask;

    private static class FixedShorthands
    {
        internal static readonly Utf8SliceCategoryTable Word = new(Utf8SliceScalarClasses.WordCategories, [], null, null);
        internal static readonly Utf8SliceCategoryTable Digit = new(1u << (int)UnicodeCategory.DecimalDigitNumber, [], null, null);
        internal static readonly byte[] WordAsciiMask = CreateMask(Utf8AsciiBytePredicates.WordSearch.Mask0, Utf8AsciiBytePredicates.WordSearch.Mask1);
        internal static readonly byte[] DigitAsciiMask = CreateMask(Utf8AsciiBytePredicates.DecimalMask, 0);

        private static byte[] CreateMask(ulong low, ulong high)
        {
            var mask = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(mask, low);
            BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), high);
            return mask;
        }
    }

    internal static Utf8SliceCategoryTable ForCategoryMask(uint mask)
    {
        var budget = Utf8ConstructionScope.CurrentBudget;
        var shared = mask switch
        {
            Utf8SliceScalarClasses.WordCategories => UnicodeWord,
            1u << (int)UnicodeCategory.DecimalDigitNumber => UnicodeDigit,
            _ => null,
        };
        if (shared is null)
            return budget.AllocateObject(mask, static value => new Utf8SliceCategoryTable(value, [], null, null));
        budget.Checkpoint();
        return shared;
    }

    internal static Utf8SliceCategoryTable ForScalarRanges(int[] ranges)
    {
        using var owner = Utf8ConstructionScope.Enter();
        var result = owner.Budget.AllocateObject((Mask: 0u, ranges, ClassProgram: (Utf8SliceClassProgram?)null, Predicate: (Func<int, bool>?)null),
            static state => new Utf8SliceCategoryTable(state.Mask, state.ranges, state.ClassProgram, state.Predicate));
        owner.Complete(); return result;
    }

    internal static Utf8SliceCategoryTable Create(Utf8SliceClassProgram classProgram)
    {
        using var owner = Utf8ConstructionScope.Enter();
        var result = owner.Budget.AllocateObject((Mask: 0u, Ranges: Array.Empty<int>(), classProgram, Predicate: (Func<int, bool>?)null),
            static state => new Utf8SliceCategoryTable(state.Mask, state.Ranges, state.classProgram, state.Predicate));
        owner.Complete(); return result;
    }

    // An owned profile can supply a fixed, bounded, invocation-free predicate.
    // It includes its lexical case semantics; callers still charge the existing
    // class instruction and retain the original cancellation/deadline authority.
    internal static Utf8SliceCategoryTable ForScalarPredicate(Func<int, bool> predicate)
    {
        using var owner = Utf8ConstructionScope.Enter();
        var result = owner.Budget.AllocateObject((Mask: 0u, Ranges: Array.Empty<int>(), ClassProgram: (Utf8SliceClassProgram?)null, predicate),
            static state => new Utf8SliceCategoryTable(state.Mask, state.Ranges, state.ClassProgram, state.predicate));
        owner.Complete(); return result;
    }

    internal uint Mask { get; }
    internal int[] Ranges { get; }
    internal Utf8SliceClassProgram? ClassProgram { get; }
    internal Func<int, bool>? ScalarPredicate { get; }
}

internal readonly struct Utf8SliceInstruction
{
    internal const int RepeatExitRejectsShorterFlag = 1;
    internal const int RepeatExitAcceptsEmptyTailFlag = 2;
    internal const int RepeatExitBeforeTerminalDotFlag = 4;
    internal const int RepeatExitUnobservedDecimalFlag = 8;
    internal const int RepeatExitCoversOptionalTailFlag = 1 << 29;
    internal const int RepeatExitSharesTerminalRunFlag = 1 << 30;
    internal const int LeadingCaptureMarkerLimit = 31;
    internal const int AsciiIntervalPairFlag = 1 << 16;

    internal Utf8SliceInstruction(Utf8SliceInstructionKind kind, int a, int b, int c, int d,
        bool isLiteralChoice = false, bool isDecimalDigitSet = false)
    {
        Kind = kind;
        IsLiteralChoice = isLiteralChoice;
        IsDecimalDigitSet = isDecimalDigitSet;
        A = a;
        B = b;
        C = c;
        D = d;
    }

    internal Utf8SliceInstructionKind Kind { get; }
    // A leading set lowered from a choice retains the bounded prefix proof.
    internal bool IsLiteralChoice { get; }
    // A positive Nd category with no other members has exact ASCII digits.
    internal bool IsDecimalDigitSet { get; }
    internal bool IsInlineAssertionClass => Kind is Utf8SliceInstructionKind.Set or Utf8SliceInstructionKind.Shorthand or
        Utf8SliceInstructionKind.Hybrid or Utf8SliceInstructionKind.CategorySet;
    internal bool HasSingleAtomBody { get; init; }
    internal int A { get; }
    // RepeatExit uses a positive B as an exclusive byte bound to the input end.
    // A nonzero RepeatEnd B packs three ASCII stop bytes for its guarded fallback.
    internal int B { get; }
    // A backward Jump can carry an excluded starting ASCII byte plus one in C.
    // Negative Jump C holds the complemented pair of two-byte terminal loop arms.
    // A normal Fork can carry exclusive remaining byte bounds in C and D
    // for the fall-through and target respectively. Zero leaves an arm unknown.
    // A negative C on a normal Fork encodes a disjoint target byte as ~C.
    // That captured fork's target Literal can pack two following ASCII bytes here, plus one.
    // A negative Literal C holds the complemented jump of a fixed arm with a common delimiter.
    // A RepeatEnd can mark a proved consuming body for ordered discovery.
    // A leading Beginning anchor records a required first ASCII byte plus one,
    // or -1 for a folded scalar followed by a folded repeat and an end anchor.
    // A Contiguous anchor can record the exact literal width before a terminal LF-delimited line.
    // It uses -1 for a folded scalar followed by a terminal folded repeat.
    // Capture markers can record where a consecutive marker run ends.
    internal int C { get; }
    // For a positive unfolded Set, the low byte is the first ASCII byte
    // and the next byte is the interval width. Zero means no exact interval.
    // Bit 16 certifies that the following instruction tests the same interval.
    // A Literal at a fork entry can carry the destination after two equal
    // first literals fail the bounded prefix proof.
    // With negative Fork C, D can hold the packed captured prefix plus one.
    // A proved backward Jump can hold the negated ASCII body mask index plus one.
    // A Beginning or Contiguous anchor stores 1 for the short repeat proof.
    // A Beginning anchor can also store the negated start of a longer proof.
    // A RepeatEnd can pack the first instruction and byte length of a dot-tail prefix.
    internal int D { get; }

    // Inline lookahead forks use negative C for a scalar or repeat body.
    internal const int InlineRepeatAssertion = -1;
    internal const int InlineClassAssertion = -2;

    internal int AsciiIntervalStart => D & 255;
    internal int AsciiIntervalWidth => (D >> 8) & 255;
    internal bool HasAdjacentAsciiInterval => (D & AsciiIntervalPairFlag) != 0;
    internal bool MatchesAsciiInterval(int value)
        => (uint)(value - AsciiIntervalStart) < (uint)AsciiIntervalWidth;

    // RepeatExit C records independent proofs about the continuation.
    internal bool RepeatExitRejectsShorterEndpoints => (C & RepeatExitRejectsShorterFlag) != 0;
    internal bool RepeatExitAcceptsEmptyTail => (C & RepeatExitAcceptsEmptyTailFlag) != 0;
    internal bool RepeatExitBeforeTerminalDot => (C & RepeatExitBeforeTerminalDotFlag) != 0;
    internal bool RepeatExitUnobservedDecimal => (C & RepeatExitUnobservedDecimalFlag) != 0;
    internal bool RepeatExitCoversOptionalTail => (C & RepeatExitCoversOptionalTailFlag) != 0;
    internal bool RepeatExitSharesTerminalRun => (C & RepeatExitSharesTerminalRunFlag) != 0;
    // The remaining bits can pack an optional's required ASCII delimiter and its offset.
    internal int RepeatExitOptionalAsciiDelimiter => (C & ~(RepeatExitCoversOptionalTailFlag | RepeatExitSharesTerminalRunFlag)) >> 4;

    // A RepeatExit can pack up to three required ASCII starters for rewind.
    internal int RepeatExitRewindStarts => D;

    // Only repeat instructions interpret C/D as unsigned bounds. Keep the
    // existing instruction layout; UINT_MAX is their distinct infinity marker.
    internal long RepeatMinimum => unchecked((uint)C);
    internal long RepeatMaximum => D == -1 ? long.MaxValue : unchecked((uint)D);

    internal static bool TryGetLiteralAfterCaptureMarkers(ReadOnlySpan<Utf8SliceInstruction> instructions,
        int index, out int scalar)
    {
        index = SkipLeadingCaptureMarkers(instructions, index);
        if ((uint)index < (uint)instructions.Length &&
            instructions[index] is { Kind: Utf8SliceInstructionKind.Literal, B: 0 } literal &&
            System.Text.Rune.IsValid(literal.A))
        {
            scalar = literal.A;
            return true;
        }
        scalar = -1;
        return false;
    }

    internal static int SkipLeadingCaptureMarkers(ReadOnlySpan<Utf8SliceInstruction> instructions, int index)
    {
        for (var skipped = 0; skipped < LeadingCaptureMarkerLimit && (uint)index < (uint)instructions.Length &&
            instructions[index].Kind is Utf8SliceInstructionKind.CaptureStart or Utf8SliceInstructionKind.CaptureEnd; skipped++)
            index++;
        return index;
    }

    // The lowering passes visit the next instruction before this marker.
    internal static void MarkCaptureRun(Span<Utf8SliceInstruction> instructions, int index)
    {
        var next = index + 1;
        if (next >= instructions.Length ||
            instructions[next].Kind is not (Utf8SliceInstructionKind.CaptureStart or Utf8SliceInstructionKind.CaptureEnd))
            return;
        ref var marker = ref instructions[index];
        marker = new(marker.Kind, marker.A, marker.B, Math.Max(next + 1, instructions[next].C), marker.D);
    }
}

/// <summary>Immutable lowered slice program: instruction array, ASCII set masks,
/// repeat count, and capture slot count. All mutable run state is invocation-owned.</summary>
/// <summary>Lowered lookbehind body: a private instruction stream with local
/// repeat ids and set masks, plus byte-length bounds for the start search.
/// The body shares the parent capture slots at run time.</summary>
internal sealed class Utf8SliceAssertion
{
    private Utf8SliceAssertion(Utf8SliceProgram? body, int minLengthBytes, int maxLengthBytes, bool isLookbehind,
        uint? forwardScalarCount, int inlineLiteralPrefixLength, Utf8SliceInstruction inlineClass = default)
    {
        Body = body;
        MinLengthBytes = minLengthBytes;
        MaxLengthBytes = maxLengthBytes;
        IsLookbehind = isLookbehind;
        ForwardScalarCount = forwardScalarCount;
        InlineLiteralPrefixLength = inlineLiteralPrefixLength;
        InlineClass = inlineClass;
    }

    internal static ulong ObjectBytes =>
        Utf8ConstructionBudget.ObjectBytes<(Utf8SliceProgram?, int, int, bool, uint?, int, Utf8SliceInstruction)>();

    internal static Utf8SliceAssertion CreateInlineClassLookbehind(Utf8SliceInstruction atom, int minimum, int maximum,
        Utf8ConstructionBudget budget) =>
        budget.AllocateObject((atom, minimum, maximum), static state => new Utf8SliceAssertion(null,
            state.minimum, state.maximum, true, null, Utf8SliceInstruction.InlineClassAssertion, state.atom));

    internal static Utf8SliceAssertion Create(Utf8SliceProgram body, int minLengthBytes, int maxLengthBytes, bool isLookbehind,
        Utf8ConstructionBudget budget, uint? forwardScalarCount = null)
    {
        var code = body.Instructions;
        var inlineLiteralPrefixLength = code.Length != 0 && code[^1].Kind == Utf8SliceInstructionKind.Accept
            ? FindInlineLiteralPrefixLength(code, 0, code.Length - 1, budget) : -1;
        if (inlineLiteralPrefixLength < 0 && code is
            [{ IsInlineAssertionClass: true }, { Kind: Utf8SliceInstructionKind.Accept }])
            inlineLiteralPrefixLength = Utf8SliceInstruction.InlineClassAssertion;
        return budget.AllocateObject(
            (body, minLengthBytes, maxLengthBytes, isLookbehind, forwardScalarCount, inlineLiteralPrefixLength),
            static state => new Utf8SliceAssertion(state.body, state.minLengthBytes, state.maxLengthBytes,
                state.isLookbehind, state.forwardScalarCount, state.inlineLiteralPrefixLength));
    }

    internal static int FindInlineLiteralPrefixLength(ReadOnlySpan<Utf8SliceInstruction> code,
        int first, int end, Utf8ConstructionBudget budget)
    {
        var length = end - first;
        if (length is < 1 or > 32) return -1;
        budget.Checkpoint();
        var prefixEnd = EndOfAsciiLiterals(code, first, end);
        var position = prefixEnd;
        while (position < end)
        {
            // Flat alternatives rejoin at the assertion end. No path can update captures,
            // repeat or suspend the parent for a nested assertion.
            if (code[position] is not { Kind: Utf8SliceInstructionKind.Fork, B: 0 } choice ||
                choice.A <= position + 1 || choice.A > end ||
                EndOfAsciiLiterals(code, position + 1, end) != choice.A - 1 ||
                code[choice.A - 1].Kind != Utf8SliceInstructionKind.Jump || code[choice.A - 1].A != end)
                return -1;
            position = EndOfAsciiLiterals(code, choice.A, end);
            if (position != end && position != choice.A) return -1;
        }
        return prefixEnd - first;
    }

    private static int EndOfAsciiLiterals(ReadOnlySpan<Utf8SliceInstruction> code, int position, int end)
    {
        while (position < end && code[position] is { Kind: Utf8SliceInstructionKind.Literal, B: 0, A: >= 0 and < 128 })
            position++;
        return position;
    }

    // A compact reverse class uses the parent's table and has no separate
    // instructions or state to suspend into.
    internal Utf8SliceProgram? Body { get; }
    internal Utf8SliceInstruction InlineClass { get; }
    internal int MinLengthBytes { get; }
    internal int MaxLengthBytes { get; }
    internal bool IsLookbehind { get; }
    internal uint? ForwardScalarCount { get; }
    internal int InlineLiteralPrefixLength { get; }
    internal bool CanRunInline => InlineLiteralPrefixLength != -1;
}

internal enum Utf8SliceClassWindowCompletion : byte
{
    None,
    Whitespace,
    TerminalRuns,
    CapturedRepeat,
    CapturedSharedRun,
}

internal readonly record struct Utf8SliceClassWindowProof(
    byte LiteralLength, byte FirstSuffixClass, byte SecondSuffixClass,
    bool CanReusePrefix, bool CanAcceptAfterPair, bool? ExcludesDelimiter)
{
    internal Utf8SliceClassWindowCompletion Completion { get; init; }
    internal bool CanFinishWhitespace => Completion == Utf8SliceClassWindowCompletion.Whitespace;
    internal bool CanFinishTerminalRuns => Completion == Utf8SliceClassWindowCompletion.TerminalRuns;
    internal bool CanFinishCapturedRuns =>
        Completion is Utf8SliceClassWindowCompletion.CapturedRepeat or Utf8SliceClassWindowCompletion.CapturedSharedRun;

    internal (int First, int Second) SuffixAfter(int length)
        => length == LiteralLength ? (FirstSuffixClass, SecondSuffixClass) : default;
}

internal sealed class Utf8SliceProgram
{

    // Conservative carrier allowance; major children have separate admission.
    internal static ulong ObjectBytes =>
        512 + 4UL * (ulong)IntPtr.Size + (ulong)Unsafe.SizeOf<(int, byte, byte, byte)>() +
        (ulong)Unsafe.SizeOf<(long, Utf8SliceClassWindowProof)>() - sizeof(long) +
        (ulong)Unsafe.SizeOf<(int, int, byte[]?)>();

    private Utf8SliceProgram(
        Utf8ConstructionBudget budget,
        Utf8SliceInstruction[] instructions,
        bool isNonBacktracking,
        int nonBacktrackingCaptureOpeningCount,
        int[] nonBacktrackingEpsilonOrder,
        ulong[] nonBacktrackingEpsilonAncestors,
        (ulong[]? Closures, byte[]? Leaves, uint Conditions) nonBacktrackingOrdered,
        bool nonBacktrackingOrderedForwardOnly,
        ulong nonBacktrackingConsumerMask,
        ulong nonBacktrackingAcceptClosure,
        Func<int, int>[] backreferenceLowerings,
        byte[][] setMasks,
        Utf8SliceNode.CategorySetMember[][] categorySetMembers,
        int repeatCount,
        int groupCount,
        Utf8SliceAssertion[] assertions,
        bool hasNonFixedLookbehind,
        bool hasOrderSensitiveLookbehind,
        bool usesLiteralClassBracketSyntax,
        Utf8CaptureCatalog? captureCatalog,
        bool usesCaptureOpeningJournal,
        bool hasSingleCapturePerGroup,
        bool readsCaptures,
        bool hasBalancing,
        bool ignoreCase,
        Utf8ScalarCaseBehavior caseBehavior,
        bool hasContiguousAnchor,
        bool hasConditionalTest,
        bool sawLookaround,
        bool rightToLeft,
        bool canMatchEmpty,
        bool hasUnicodePatternAtoms,
        bool usesInterpretedLazyLoopSemantics,
        int[] groupNumbers,
        string[] groupNames,
        bool requiresUnicodeWordBoundary,
        bool requiresUnicodeShorthand,
        bool isRoot, Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8SliceTerminalRootKind knownTerminalRoot,
        (int Start, int TrailingBoundary, byte[]? Bytes) terminalDotTail)
    {
        Instructions = instructions;
        TerminalDotTail = terminalDotTail;
        IsNonBacktracking = isNonBacktracking;
        NonBacktrackingCaptureOpeningCount = nonBacktrackingCaptureOpeningCount;
        NonBacktrackingEpsilonOrder = nonBacktrackingEpsilonOrder;
        NonBacktrackingEpsilonAncestors = nonBacktrackingEpsilonAncestors;
        NonBacktrackingOrderedClosures = nonBacktrackingOrdered.Closures ?? [];
        NonBacktrackingOrderedLeaves = nonBacktrackingOrdered.Leaves ?? [];
        NonBacktrackingOrderedConditions = nonBacktrackingOrdered.Conditions;
        NonBacktrackingOrderedForwardOnly = nonBacktrackingOrderedForwardOnly;
        NonBacktrackingConsumerMask = nonBacktrackingConsumerMask;
        NonBacktrackingAcceptClosure = nonBacktrackingAcceptClosure;
        BackreferenceLowerings = backreferenceLowerings;
        SetMasks = setMasks;
        CategorySetMembers = categorySetMembers;
        RepeatCount = repeatCount;
        GroupCount = groupCount;
        Assertions = assertions;
        HasNonFixedLookbehind = hasNonFixedLookbehind;
        HasOrderSensitiveLookbehind = hasOrderSensitiveLookbehind;
        UsesLiteralClassBracketSyntax = usesLiteralClassBracketSyntax;
        CaptureCatalog = captureCatalog;
        UsesCaptureOpeningJournal = usesCaptureOpeningJournal;
        ReadsCaptures = readsCaptures;
        HasBalancing = hasBalancing;
        IgnoreCase = ignoreCase;
        CaseBehavior = caseBehavior;
        HasContiguousAnchor = hasContiguousAnchor;
        HasConditionalTest = hasConditionalTest;
        SawLookaround = sawLookaround;
        RightToLeft = rightToLeft;
        CanMatchEmpty = canMatchEmpty;
        HasUnicodePatternAtoms = hasUnicodePatternAtoms;
        UsesInterpretedLazyLoopSemantics = usesInterpretedLazyLoopSemantics;
        GroupNumbers = groupNumbers;
        GroupNames = groupNames;
        RequiresUnicodeWordBoundary = requiresUnicodeWordBoundary;
        RequiresUnicodeShorthand = requiresUnicodeShorthand;
        var forwardBacktracking = !rightToLeft && !isNonBacktracking;
        var hasAccept = instructions.Length >= 2 && instructions[^1].Kind == Utf8SliceInstructionKind.Accept;
        // An absolute start confines an empty match to byte zero. A terminal
        // anchor can then still exclude the last scalar on nonempty extents.
        var prepareFinalAscii = isRoot && forwardBacktracking && hasAccept && instructions.Length <= 128 &&
            (!canMatchEmpty || instructions[0] is
                { Kind: Utf8SliceInstructionKind.Anchor, A: (int)Utf8SliceAnchorKind.Beginning, B: 0 });
        var prepareTerminalRepeat = forwardBacktracking && hasAccept && repeatCount != 0 && instructions.Length >= 6;
        var tail = prepareFinalAscii || prepareTerminalRepeat
            ? FindLastBeforeCaptureEnds(instructions.AsSpan(0, instructions.Length - 1)) : -1;
        var absoluteEnd = tail >= 0 && IsAbsoluteEndConstraint(instructions[tail]);
        var decimalChain = false;
        if (prepareTerminalRepeat && tail >= 0)
        {
            var wordBoundary = instructions[tail] is
                { Kind: Utf8SliceInstructionKind.Boundary, A: 1, B: (int)Utf8SliceWordKind.Unicode, C: 0 };
            if (wordBoundary && isRoot && groupCount == 0 && !ignoreCase && !budget.HasActiveCheckpoint &&
                GetBoundedDecimalChainRewinds(instructions, tail, repeatCount) is > 0 and var decimalRewinds)
            {
                decimalChain = true;
                TerminalRepeatsWithoutRewind = (decimalRewinds, tail);
            }
            else if (absoluteEnd || wordBoundary)
                TerminalRepeatsWithoutRewind = Utf8SliceRunner.FindTerminalRepeatsWithoutRewind(this, tail, wordBoundary, budget);
        }
        // An assertion executes at an edge chosen by its parent. It uses the
        // repeat proofs inside RunSegment and never searches for its own origin.
        if (!isRoot) return;

        // Instructions and flags are complete before publishing the program.
        // Keep this bounded, allocation-free proof off repeated match attempts.
        TerminalRoot = knownTerminalRoot == Utf8SliceTerminalRootKind.None
            ? Utf8SliceRunner.ClassifyTerminalRoot(this)
            : knownTerminalRoot;
        HasSingleCapturePerGroup = hasSingleCapturePerGroup;
        if (decimalChain)
        {
            // The first decimal class admits wide scalars, so publish its
            // instruction position and the two already proved byte windows.
            LeadingByteCandidate = (-1, 0, -1, 0, 2, false, false);
            LeadingClassDelimiter = (instructions[5].A, 2, 5, 0, true);
            LeadingRepeatLiteralWindow = ((int)instructions[1].RepeatMinimum, (int)instructions[1].RepeatMaximum, (byte)instructions[5].A);
            FollowingDecimalLiteralWindow = ((int)instructions[6].RepeatMinimum, (int)instructions[6].RepeatMaximum, (byte)instructions[10].A);
        }
        else if (!rightToLeft && !isNonBacktracking)
        {
            var first = instructions[0];
            if (first is { Kind: Utf8SliceInstructionKind.Anchor, A: (int)Utf8SliceAnchorKind.Beginning })
            {
                var ascii = !ignoreCase && !canMatchEmpty && instructions.Length > 1 &&
                    instructions[1] is { Kind: Utf8SliceInstructionKind.Literal, B: 0, A: >= 0 and < 128 } literal
                    ? literal.A + 1 : 0;
                var proof = first.D;
                if (proof == 0 && repeatCount != 0)
                    proof = Utf8SliceRunner.PrepareAnchoredRepeatProof(this, budget);
                if (proof == -1 && first.B == 0 && instructions.Length == 8 &&
                    instructions[6] is { Kind: Utf8SliceInstructionKind.Anchor, A: (int)Utf8SliceAnchorKind.End or (int)Utf8SliceAnchorKind.VeryEnd, B: 0 } &&
                    instructions[7].Kind == Utf8SliceInstructionKind.Accept &&
                    HasFoldedLeadingRepeat(instructions, setMasks))
                    ascii = -1;
                if (ascii != 0 || proof != 0)
                    instructions[0] = new(first.Kind, first.A, first.B, ascii, proof);
            }
            else if (first is { Kind: Utf8SliceInstructionKind.Anchor, A: (int)Utf8SliceAnchorKind.Contiguous } &&
                !readsCaptures && repeatCount != 0 && instructions.Length <= 32)
            {
                var index = 1;
                var exactPrefix = true;
                if (groupCount == 0)
                {
                    // These atoms can share the bounded walk with a repeat
                    // whose greedy endpoint needs no rewind.
                    while (index < instructions.Length - 1 &&
                        instructions[index] is ({ Kind: Utf8SliceInstructionKind.Literal, B: 0, A: >= 0 and < 128 } or
                            { Kind: Utf8SliceInstructionKind.Set, B: 0, C: not 0 }))
                    {
                        budget.Checkpoint();
                        exactPrefix &= instructions[index].Kind == Utf8SliceInstructionKind.Literal;
                        index++;
                    }
                }
                if (instructions[index] is { Kind: Utf8SliceInstructionKind.RepeatGreedy } repeat &&
                    (index == 1 || repeat.HasSingleAtomBody) &&
                    (instructions[repeat.A].RepeatExitRejectsShorterEndpoints ||
                        (index == 1 || repeat.RepeatMaximum == long.MaxValue) &&
                        instructions[repeat.A].RepeatExitAcceptsEmptyTail))
                {
                    var terminalPrefix = exactPrefix && index > 1 && instructions.AsSpan(index) is
                    [
                        { Kind: Utf8SliceInstructionKind.RepeatGreedy, RepeatMinimum: 0, RepeatMaximum: long.MaxValue, HasSingleAtomBody: true },
                        { Kind: Utf8SliceInstructionKind.Dot, A: 0 }, _, _,
                        { Kind: Utf8SliceInstructionKind.Literal, A: '\n', B: 0 }, { Kind: Utf8SliceInstructionKind.Accept }
                    ] ? index - 1 : 0;
                    if (instructions.Length == 7 && instructions[6].Kind == Utf8SliceInstructionKind.Accept &&
                        HasFoldedLeadingRepeat(instructions, setMasks))
                        terminalPrefix = -1;
                    instructions[0] = new(first.Kind, first.A, first.B, terminalPrefix, index == 1 ? 1 : -1);
                }
            }
            else if (!canMatchEmpty && !hasContiguousAnchor)
            {
                if (caseBehavior == Utf8ScalarCaseBehavior.Invariant &&
                    first is { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 1 })
                {
                    // The lowered invariant K/k mask still needs scalar
                    // folding. Its only wider equivalent is Kelvin.
                    budget.Checkpoint();
                    var mask = SetMasks[first.A].AsSpan();
                    const ulong kelvinLetters = (1UL << ('K' - 64)) | (1UL << ('k' - 64));
                    if (BinaryPrimitives.ReadUInt64LittleEndian(mask) == 0 &&
                        BinaryPrimitives.ReadUInt64LittleEndian(mask[sizeof(ulong)..]) == kelvinLetters)
                        LeadingByteCandidate = ('K', (byte)'k', -1, 0, 0, false, true);
                }
                else if (!ignoreCase || first is { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 0 })
                    LeadingByteCandidate = Utf8SliceRunner.FindLeadingByteCandidate(this, budget);
            }
        }
        if (!decimalChain && !rightToLeft && !isNonBacktracking && !ignoreCase && !hasContiguousAnchor && repeatCount != 0 &&
            instructions[0].Kind != Utf8SliceInstructionKind.Literal)
        {
            // The class/delimiter shape is independent of the subject and its
            // search plan. Charge for the bounded inspection before it starts.
            budget.Checkpoint();
            var literal = Utf8SliceRunner.FindLeadingClassDelimiter(this,
                out var leadingClass, out var literalIndex, out var gapMaximum, out var direct);
            LeadingClassDelimiter = (literal, leadingClass, literalIndex, gapMaximum, direct);
            if (direct)
                LeadingClassWindowProof = Utf8SliceRunner.PrepareDirectClassWindow(
                    this, leadingClass, literalIndex, (byte)literal, budget);
        }
        var leadingIndex = LeadingByteCandidate.InstructionIndex;
        LeadingScalarIsDecimal = leadingIndex >= 0 && instructions[leadingIndex].IsDecimalDigitSet;
        if (HasCaptureFreeAsciiBranch && instructions[0].Kind == Utf8SliceInstructionKind.Fork)
            RequiredBranchLiteral = Utf8SliceRunner.PrepareRequiredBranchLiteral(this);
        if (!decimalChain && leadingIndex > 0 && repeatCount != 0)
        {
            budget.Checkpoint();
            LeadingRepeatLiteralWindow = Utf8SliceRunner.GetShortRepeatLiteralWindow(this, leadingIndex);
        }
        if (LeadingScalarIsDecimal && LeadingClassDelimiter is { Direct: true, LiteralIndex: >= 0 } delimiter &&
            instructions[0] is { Kind: Utf8SliceInstructionKind.Boundary, A: 1 } boundary)
        {
            if (!decimalChain)
            {
                budget.Checkpoint();
                FollowingDecimalLiteralWindow = Utf8SliceRunner.GetShortRepeatLiteralWindow(this, delimiter.LiteralIndex + 2);
            }
            if (FollowingDecimalLiteralWindow is { Min: > 0, Literal: var next } &&
                !Utf8AsciiBytePredicates.IsDigit(next) && instructions[delimiter.LiteralIndex + 2].IsDecimalDigitSet)
            {
                var index = delimiter.LiteralIndex + 6;
                budget.Checkpoint();
                // The class delimiter has already proved forward, case-sensitive
                // search with no contiguous anchor. Cache the remaining program tests.
                var aligned = !readsCaptures && boundary is { B: (int)Utf8SliceWordKind.Unicode, C: 0 } &&
                    delimiter is { LeadingClass: 2, LiteralIndex: 5, GapMaximum: 0 } &&
                    !Utf8AsciiBytePredicates.IsDigit((byte)delimiter.Literal) &&
                    instructions[1].RepeatMinimum == 1 && SkipsTerminalRewind(1);
                if (instructions.Length - index == 6 &&
                    instructions[index] is { Kind: Utf8SliceInstructionKind.RepeatGreedy, HasSingleAtomBody: true,
                        RepeatMinimum: > 0 and var minimum, RepeatMaximum: <= 4 and var maximum } &&
                    instructions[index + 1].IsDecimalDigitSet &&
                    instructions[index + 4] is { Kind: Utf8SliceInstructionKind.Boundary,
                        A: 1, B: (int)Utf8SliceWordKind.Unicode, C: 0 } &&
                    instructions[index + 5].Kind == Utf8SliceInstructionKind.Accept)
                    FollowingDecimalContinuation = (index, (byte)minimum, (byte)maximum, aligned);
                else
                    FollowingDecimalContinuation = (index, 0, 0, aligned);
            }
        }
        if (isNonBacktracking && instructions.Length > 64)
            NonBacktrackingWideMasks = Utf8SliceRunner.PrepareWideRegularMasks(this, budget);
        if (NonBacktrackingOrderedClosures.Length != 0)
            NonBacktrackingOrderedStartBytes = Utf8SliceRunner.GetOrderedRegularStartBytes(this, budget);
        else if (!rightToLeft && isNonBacktracking && !canMatchEmpty && instructions.Length > 64)
            NonBacktrackingOrderedStartBytes = Utf8SliceRunner.GetWideRegularStartBytes(this, budget);
        if (prepareFinalAscii &&
            (absoluteEnd || !canMatchEmpty && LeadingByteCandidate is { FromBranch: true, First: >= 0 and < 128 } &&
                instructions[^2] is { Kind: Utf8SliceInstructionKind.Literal, B: 0, A: >= 0 and < 128 }))
        {
            RequiredFinalAscii = FindRequiredFinalAscii(
                absoluteEnd ? tail : instructions.Length - 1, !absoluteEnd, budget, out var unanchoredByte);
            RequiredUnanchoredFinalByte = unanchoredByte;
        }
        if (proofCompilation == Utf8BoundedProgramEmitter.Compilation.TieredBranches && !HasCaptureFreeAsciiBranch)
            proofCompilation = Utf8BoundedProgramEmitter.Compilation.None;
        var eager = proofCompilation is Utf8BoundedProgramEmitter.Compilation.Eager or Utf8BoundedProgramEmitter.Compilation.EagerOrTiered;
        if (eager || proofCompilation == Utf8BoundedProgramEmitter.Compilation.Tiered)
            EmittedHistoryOffsets = Utf8BoundedProgramEmitter.PrepareHistoryOffsets(this, budget);
        if (eager)
            EmittedMatch = Utf8BoundedProgramEmitter.TryEmit(this, budget);
        if (EmittedMatch is null && proofCompilation is not
            (Utf8BoundedProgramEmitter.Compilation.None or Utf8BoundedProgramEmitter.Compilation.Eager))
        {
            if (Utf8BoundedProgramEmitter.CanTierUp(this, budget, proofCompilation))
            {
                // Branch-only consumers recover compilation cost on searches
                // that have more than a single candidate's bounded work.
                var minimumVisits = proofCompilation is Utf8BoundedProgramEmitter.Compilation.Tiered or Utf8BoundedProgramEmitter.Compilation.EagerOrTiered
                    ? 1 : Utf8SliceRunner.BranchedPrefixInstructionLimit + 1;
                _proofTier = budget.AllocateObject(minimumVisits, static visits => new ProofTier(visits));
            }
        }
    }

    private static ulong GetBoundedDecimalChainRewinds(ReadOnlySpan<Utf8SliceInstruction> code, int end, int repeats)
    {
        // A short positive decimal repeat occupies four instructions. Each
        // internal repeat is followed by one exact nondigit separator, and the
        // terminal repeat meets the Unicode word boundary proved by the caller.
        if (repeats is < 3 or > 12 || end != 5 * repeats || code.Length != end + 2 ||
            code[0] is not { Kind: Utf8SliceInstructionKind.Boundary, A: 1, B: (int)Utf8SliceWordKind.Unicode, C: 0 })
            return 0;

        ulong mask = 0;
        for (var index = 1; index < end; index += 5)
        {
            if (code[index] is not { Kind: Utf8SliceInstructionKind.RepeatGreedy, HasSingleAtomBody: true,
                    RepeatMinimum: > 0, RepeatMaximum: <= 3 } || !code[index + 1].IsDecimalDigitSet)
                return 0;

            if (index + 4 < end &&
                (code[index + 4] is not { Kind: Utf8SliceInstructionKind.Literal, B: 0, A: >= 0 and < 128 } separator ||
                 Utf8AsciiBytePredicates.IsDigit((byte)separator.A)))
                return 0;

            // Shortening exposes a decimal before its separator. In the last
            // run it leaves two Unicode word scalars beside the boundary.
            mask |= 1UL << (end - index);
        }
        return mask;
    }

    private static bool HasFoldedLeadingRepeat(ReadOnlySpan<Utf8SliceInstruction> instructions, byte[][] setMasks)
        => instructions is
            [_, { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 1 } head,
                { Kind: Utf8SliceInstructionKind.RepeatGreedy, HasSingleAtomBody: true, RepeatMinimum: 0, RepeatMaximum: long.MaxValue },
                { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 1 } body, ..] &&
            setMasks[head.A].Length == 16 && setMasks[body.A].Length == 16;

    // The lowering scope owns all metadata and refunds it if finalization fails.
    internal static Utf8SliceProgram Create(Utf8ConstructionBudget budget,
        Utf8SliceInstruction[] instructions, byte[][] setMasks, Utf8SliceNode.CategorySetMember[][] categorySetMembers, int repeatCount, int groupCount, Utf8SliceAssertion[] assertions, string[] groupNames, bool hasBalancing, bool ignoreCase, bool hasContiguousAnchor, bool hasConditionalTest, bool rightToLeft, bool sawLookaround, bool canMatchEmpty, Utf8CaptureCatalog? captureCatalog, bool usesInterpretedLazyLoopSemantics, bool usesLiteralClassBracketSyntax, Utf8ScalarCaseBehavior caseBehavior, bool isNonBacktracking, int nonBacktrackingCaptureOpeningCount, int[] nonBacktrackingEpsilonOrder, ulong[] nonBacktrackingEpsilonAncestors, Func<int, int>[] backreferenceLowerings,
        bool isRoot, (ulong[]? Closures, byte[]? Leaves, uint Conditions) nonBacktrackingOrdered = default,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default, bool terminalSuffixAlternatives = false)
    {
        var usesCaptureOpeningJournal = captureCatalog is { HasSharedCaptureDeclarations: true };
        var canUseCompletedCapture = groupCount == 1 && !rightToLeft && !hasBalancing &&
            !hasConditionalTest && !sawLookaround && assertions.Length == 0;
        var captureIsOpen = false;
        var hasClosedCapture = false;
        var readsCaptures = false;
        var requiresUnicodeWordBoundary = false;
        var requiresUnicodeShorthand = false;
        var hasUnicodePatternAtoms = false;
        var hasNonFixedLookbehind = false;
        var hasOrderSensitiveLookbehind = false;
        var nonBacktrackingOrderedForwardOnly = nonBacktrackingOrdered.Closures is { Length: > 0 };
        var terminalDotTail = default((int Start, int TrailingBoundary, byte[]? Bytes));
        ulong consumers = 0, accepts = 0;
        var forwardBacktracking = !rightToLeft && !isNonBacktracking;
        var hasEpsilonAncestors = nonBacktrackingEpsilonAncestors.Length != 0;
        var singleCaptureSlots = isRoot && forwardBacktracking && groupCount is >= 1 and <= 64 &&
            instructions.Length <= 64 && !hasBalancing && !sawLookaround && assertions.Length == 0;
        ulong closedCaptureSlots = 0;
        var lastCaptureMarker = -1;
        budget.Checkpoint();
        var knownTerminalRoot = terminalSuffixAlternatives ? Utf8SliceTerminalRootKind.AsciiSuffixAlternatives :
            Utf8SliceTerminalRootKind.None;
        var firstUnpreparedInstruction = 0;
        if (instructions.Length == 11 && isRoot && forwardBacktracking && groupCount == 0 &&
            Utf8SliceRunner.HasTerminalDecimalWithOptionalFraction(instructions))
        {
            knownTerminalRoot = Utf8SliceTerminalRootKind.DecimalWithOptionalFraction;
            if (!budget.HasActiveCheckpoint && !hasEpsilonAncestors)
            {
                // The exact shape proves both single-atom bodies. The first
                // repeat can skip the fraction and the second ends at Accept.
                PrepareTerminalDecimalRepeat(instructions, 0, 3);
                PrepareTerminalDecimalRepeat(instructions, 6, 9);
                requiresUnicodeShorthand = hasUnicodePatternAtoms = true;
                firstUnpreparedInstruction = instructions.Length;
            }
        }
        for (var pc = firstUnpreparedInstruction; pc < instructions.Length; pc++)
        {
            ref readonly var instruction = ref instructions[pc];
            var kind = instruction.Kind;
            switch (kind)
            {
                case Utf8SliceInstructionKind.RepeatGreedy:
                case Utf8SliceInstructionKind.RepeatLazy:
                    singleCaptureSlots &= instruction.A > pc;
                    // Record the final repeat layout once for runtime verification.
                    instructions[pc] = instruction with { HasSingleAtomBody = Utf8SliceRunner.IsSingleAtomRepeat(instructions, pc, instruction) };
                    if (rightToLeft)
                        Utf8SliceRunner.PrepareReverseDelimitedRepeat(instructions, setMasks, pc, budget);
                    else if (forwardBacktracking)
                    {
                        Utf8SliceRunner.PrepareScalarRepeatContinuation(instructions, setMasks, categorySetMembers,
                            pc, caseBehavior, budget);
                        if (!hasBalancing && terminalDotTail.Bytes is null &&
                            instructions[pc].HasSingleAtomBody && instructions[pc + 1].Kind == Utf8SliceInstructionKind.Dot &&
                            instructions[instruction.A - 1].D is > 0 and var packedTail)
                            terminalDotTail = Utf8SliceRunner.PrepareTerminalDotTail(instructions, packedTail >> 4, budget);
                    }
                    break;
                case Utf8SliceInstructionKind.Jump when forwardBacktracking:
                    singleCaptureSlots &= instruction.A > pc || instruction.A > lastCaptureMarker;
                    Utf8SliceRunner.MarkExcludedLoopStart(instructions, setMasks, pc, budget);
                    break;
                case Utf8SliceInstructionKind.Fork when forwardBacktracking:
                    singleCaptureSlots &= instruction.B == 0 && instruction.A > pc;
                    Utf8SliceRunner.PrepareAsciiFork(instructions, setMasks, pc, budget);
                    break;
                case Utf8SliceInstructionKind.RepeatGreedyAfterMinimum:
                case Utf8SliceInstructionKind.RepeatLazyAfterMinimum:
                    singleCaptureSlots &= instruction.A > pc;
                    break;
                case Utf8SliceInstructionKind.RepeatEnd:
                    // Repeating a body bypasses capture unwinding. Its edge
                    // must stay after the last capture marker.
                    singleCaptureSlots &= instruction.A > lastCaptureMarker;
                    break;
                case Utf8SliceInstructionKind.Set when forwardBacktracking && instruction.D > 0 && pc + 1 < instructions.Length:
                    budget.Checkpoint();
                    if (instructions[pc + 1] is { Kind: Utf8SliceInstructionKind.Set } follower && follower.D == instruction.D)
                        instructions[pc] = new(instruction.Kind, instruction.A, instruction.B, instruction.C,
                            instruction.D | Utf8SliceInstruction.AsciiIntervalPairFlag, instruction.IsLiteralChoice);
                    break;
                case Utf8SliceInstructionKind.Backref:
                    singleCaptureSlots = false;
                    readsCaptures = true;
                    // A locally completed capture already occupies its final slot.
                    // Earlier references and references inside its body need the journal.
                    usesCaptureOpeningJournal |= !canUseCompletedCapture || captureIsOpen || !hasClosedCapture;
                    break;
                case Utf8SliceInstructionKind.TestGroup:
                case Utf8SliceInstructionKind.BalanceStart:
                case Utf8SliceInstructionKind.BalancePop:
                    singleCaptureSlots = false;
                    readsCaptures = true;
                    break;
                case Utf8SliceInstructionKind.CaptureStart:
                    lastCaptureMarker = pc;
                    captureIsOpen = true;
                    break;
                case Utf8SliceInstructionKind.CaptureEnd:
                    lastCaptureMarker = pc;
                    var slot = 1UL << instruction.A;
                    singleCaptureSlots &= (closedCaptureSlots & slot) == 0;
                    closedCaptureSlots |= slot;
                    captureIsOpen = false;
                    hasClosedCapture = true;
                    break;
                case Utf8SliceInstructionKind.Boundary:
                    requiresUnicodeWordBoundary = true;
                    hasUnicodePatternAtoms |= instruction.C != 0;
                    break;
                case Utf8SliceInstructionKind.CategorySet:
                    hasUnicodePatternAtoms = true;
                    goto case Utf8SliceInstructionKind.Shorthand;
                case Utf8SliceInstructionKind.Shorthand:
                case Utf8SliceInstructionKind.Hybrid:
                    requiresUnicodeShorthand = true;
                    break;
                case Utf8SliceInstructionKind.Literal:
                    hasUnicodePatternAtoms |= instruction.A >= 128;
                    if (!hasEpsilonAncestors)
                    {
                        // ASCII literals add no metadata of their own unless
                        // the ordered graph needs a leaf at each instruction.
                        while (pc + 1 < instructions.Length &&
                            instructions[pc + 1] is { Kind: Utf8SliceInstructionKind.Literal, A: < 128 })
                            pc++;
                        continue;
                    }
                    break;
                case Utf8SliceInstructionKind.Set:
                case Utf8SliceInstructionKind.RepeatExit:
                case Utf8SliceInstructionKind.Accept:
                case Utf8SliceInstructionKind.Fail:
                case Utf8SliceInstructionKind.Dot:
                case Utf8SliceInstructionKind.Anchor:
                    break;
                default:
                    singleCaptureSlots = false;
                    break;
            }
            if (!hasEpsilonAncestors) continue;
            var bit = 1UL << pc;
            switch (kind)
            {
                case Utf8SliceInstructionKind.Accept:
                    accepts |= nonBacktrackingEpsilonAncestors[pc];
                    break;
                case Utf8SliceInstructionKind.Fail:
                    break;
                case Utf8SliceInstructionKind.Fork:
                case Utf8SliceInstructionKind.Jump:
                    nonBacktrackingOrderedForwardOnly &= instruction.A > pc;
                    break;
                case Utf8SliceInstructionKind.RepeatEnd:
                    nonBacktrackingOrderedForwardOnly = false;
                    break;
                case Utf8SliceInstructionKind.RepeatGreedy:
                case Utf8SliceInstructionKind.RepeatLazy:
                case Utf8SliceInstructionKind.RepeatExit:
                case Utf8SliceInstructionKind.CaptureStart:
                case Utf8SliceInstructionKind.CaptureEnd:
                case Utf8SliceInstructionKind.Anchor:
                case Utf8SliceInstructionKind.Boundary:
                    break;
                default:
                    consumers |= bit;
                    break;
            }
        }
        budget.Checkpoint();
        foreach (var assertion in assertions)
        {
            hasNonFixedLookbehind |= assertion.IsLookbehind && assertion.MinLengthBytes != assertion.MaxLengthBytes;
            if (assertion.Body is not { } body)
            {
                requiresUnicodeShorthand |= assertion.InlineClass.Kind == Utf8SliceInstructionKind.Hybrid;
                continue;
            }
            usesCaptureOpeningJournal |= body.UsesCaptureOpeningJournal;
            readsCaptures |= body.ReadsCaptures;
            requiresUnicodeWordBoundary |= body.RequiresUnicodeWordBoundary;
            requiresUnicodeShorthand |= body.RequiresUnicodeShorthand;
            hasUnicodePatternAtoms |= body.HasUnicodePatternAtoms;
            hasNonFixedLookbehind |= body.HasNonFixedLookbehind;
            hasOrderSensitiveLookbehind |= body.HasOrderSensitiveLookbehind;
            hasConditionalTest |= body.HasConditionalTest;
            usesLiteralClassBracketSyntax |= body.UsesLiteralClassBracketSyntax;
            if (assertion.IsLookbehind)
            {
                budget.Checkpoint();
                foreach (var instruction in body.Instructions)
                    hasOrderSensitiveLookbehind |= instruction.Kind is Utf8SliceInstructionKind.Backref
                        or Utf8SliceInstructionKind.TestGroup or Utf8SliceInstructionKind.Lookahead
                        or Utf8SliceInstructionKind.Lookbehind or Utf8SliceInstructionKind.AtomicCommit;
            }
        }
        var groupNumbers = captureCatalog?.GroupNumbers ?? budget.AllocateArray<int>(checked(groupCount + 1), false);
        if (captureCatalog is null)
        {
            budget.Checkpoint();
            for (var group = 0; group < groupNumbers.Length; group++) groupNumbers[group] = group;
        }
        budget.ReserveBytesAtCheckpoint(ObjectBytes);
        return new Utf8SliceProgram(
            budget,
            instructions,
            isNonBacktracking,
            nonBacktrackingCaptureOpeningCount,
            nonBacktrackingEpsilonOrder,
            nonBacktrackingEpsilonAncestors,
            nonBacktrackingOrdered,
            nonBacktrackingOrderedForwardOnly,
            consumers,
            accepts,
            backreferenceLowerings,
            setMasks,
            categorySetMembers,
            repeatCount,
            groupCount,
            assertions,
            hasNonFixedLookbehind,
            hasOrderSensitiveLookbehind,
            usesLiteralClassBracketSyntax,
            captureCatalog,
            usesCaptureOpeningJournal,
            singleCaptureSlots && !usesCaptureOpeningJournal,
            readsCaptures,
            hasBalancing,
            ignoreCase,
            caseBehavior,
            hasContiguousAnchor,
            hasConditionalTest,
            sawLookaround,
            rightToLeft,
            canMatchEmpty,
            hasUnicodePatternAtoms,
            usesInterpretedLazyLoopSemantics,
            groupNumbers,
            groupNames,
            requiresUnicodeWordBoundary,
            requiresUnicodeShorthand,
            isRoot, proofCompilation, knownTerminalRoot, terminalDotTail);
    }

    private static void PrepareTerminalDecimalRepeat(Span<Utf8SliceInstruction> code, int header, int exit)
    {
        code[header] = code[header] with { HasSingleAtomBody = true };
        var instruction = code[exit];
        code[exit] = new(instruction.Kind, instruction.A, instruction.B,
            instruction.C | Utf8SliceInstruction.RepeatExitAcceptsEmptyTailFlag, instruction.D);
    }

    internal Utf8SliceInstruction[] Instructions { get; }
    internal (int Start, int TrailingBoundary, byte[]? Bytes) TerminalDotTail { get; }
    internal bool IsNonBacktracking { get; }
    internal int NonBacktrackingCaptureOpeningCount { get; }
    internal int[] NonBacktrackingEpsilonOrder { get; }
    internal ulong[] NonBacktrackingWideMasks { get; } = [];
    internal ulong[] NonBacktrackingEpsilonAncestors { get; }
    internal ulong[] NonBacktrackingOrderedClosures { get; }
    internal byte[] NonBacktrackingOrderedLeaves { get; }
    internal uint NonBacktrackingOrderedConditions { get; }
    internal bool NonBacktrackingOrderedForwardOnly { get; }
    internal PreparedByteSearch NonBacktrackingOrderedStartBytes { get; }
    internal ulong NonBacktrackingConsumerMask { get; }
    internal ulong NonBacktrackingAcceptClosure { get; }
    internal Func<int, int>[] BackreferenceLowerings { get; }

    internal byte[][] SetMasks { get; }

    internal Utf8SliceNode.CategorySetMember[][] CategorySetMembers { get; }
    internal int RepeatCount { get; }
    internal int GroupCount { get; }
    internal Utf8SliceAssertion[] Assertions { get; }
    internal bool HasNonFixedLookbehind { get; }
    // PCRE2-INTEGRATION-POINT: profiles that execute fixed lookbehind forward
    // cannot reuse these bodies.
    internal bool HasOrderSensitiveLookbehind { get; }
    // PCRE2-INTEGRATION-POINT: .NET reads POSIX-looking class syntax as
    // literal members; profiles with a different grammar keep their programs.
    internal bool UsesLiteralClassBracketSyntax { get; }
    internal Utf8CaptureCatalog? CaptureCatalog { get; }
    internal bool UsesCaptureOpeningJournal { get; }
    internal bool ReadsCaptures { get; }
    internal bool HasExplicitCaptureNumbers => CaptureCatalog is { HasExplicitCaptureNumbers: true };
    internal bool HasSharedCaptureDeclarations => CaptureCatalog is { HasSharedCaptureDeclarations: true };
    internal bool HasBalancing { get; }
    internal bool IgnoreCase { get; }
    internal Utf8ScalarCaseBehavior CaseBehavior { get; }
    internal bool HasContiguousAnchor { get; }
    internal bool HasConditionalTest { get; }
    internal bool SawLookaround { get; }
    internal bool RightToLeft { get; }
    internal bool CanMatchEmpty { get; }
    internal bool HasUnicodePatternAtoms { get; }
    internal Utf8SliceTerminalRootKind TerminalRoot { get; }
    // Every capture in this complete root participates and closes in slot order.
    internal bool HasTerminalCaptureRoot => TerminalRoot == Utf8SliceTerminalRootKind.Capture;
    internal bool HasSingleCapturePerGroup { get; }
    internal (int First, byte Last, int Second, byte SecondLast, int InstructionIndex, bool FromBranch, bool SparsePair) LeadingByteCandidate { get; }
        = (-1, 0, -1, 0, -1, false, false);
    internal bool HasCaptureFreeAsciiBranch => GroupCount == 0 &&
        LeadingByteCandidate is { First: >= 0 and < 128, FromBranch: true, InstructionIndex: 0 };
    internal (int Instruction, byte Min, byte Max, byte Value) RequiredBranchLiteral { get; }
    internal bool LeadingByteAdmitsKelvin => LeadingByteCandidate is { First: 'K', InstructionIndex: 0, SparsePair: true } &&
        Instructions[0] is { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 1 };
    internal (int Literal, int LeadingClass, int LiteralIndex, long GapMaximum, bool Direct) LeadingClassDelimiter { get; }
        = (-1, -1, -1, 0, false);
    internal Utf8SliceClassWindowProof LeadingClassWindowProof { get; }
    internal bool LeadingScalarIsDecimal { get; }
    internal bool HasShortDecimalHead => LeadingScalarIsDecimal && Instructions.Length <= 32 &&
        LeadingByteCandidate.InstructionIndex is > 0 and var index &&
        Instructions[index - 1] is { Kind: Utf8SliceInstructionKind.RepeatGreedy,
            RepeatMinimum: > 0, RepeatMaximum: <= 4 };
    internal (int Min, int Max, byte Literal) LeadingRepeatLiteralWindow { get; }
    internal (int Min, int Max, byte Literal) FollowingDecimalLiteralWindow { get; }
    internal (int Index, byte TerminalMin, byte TerminalMax, bool Aligned) FollowingDecimalContinuation { get; }
    internal Utf8BoundedProgramEmitter.Match? EmittedMatch { get; }
    internal int[]? EmittedHistoryOffsets { get; }
    internal const int ProofTierThreshold = 512 * 1024;
    // Construction admits a separate state object only for eligible roots.
    // Published instructions and their metadata remain immutable.
    private readonly ProofTier? _proofTier;
    internal bool ObservesProofWork => _proofTier is { } tier && Volatile.Read(ref tier.InterpretedVisits) >= 0;
    internal Utf8BoundedProgramEmitter.Match? TieredProof => _proofTier?.Emitted;

    private sealed class ProofTier(int minimumVisits)
    {
        internal readonly int MinimumVisits = minimumVisits;
        internal int InterpretedVisits; // Negative once preparation is claimed.
        internal volatile Utf8BoundedProgramEmitter.Match? Emitted;
    }

    internal void ObserveCaptureProofWork(ref Utf8SliceInvocation invocation)
    {
        // An accepted straight-line capture result accounts for one bounded
        // walk. Candidate misses and controlled invocations add no credit.
        if (EmittedHistoryOffsets is not null && ObservesProofWork &&
            invocation.IsUnmetered && invocation.CheckpointHook is null)
            ObserveProofWork(Instructions.Length);
    }

    internal void ObserveProofWork(int visits)
    {
        if (_proofTier is not { } tier || visits < tier.MinimumVisits) return;
        int previous, next;
        do
        {
            previous = Volatile.Read(ref tier.InterpretedVisits);
            if (previous < 0) return;
            next = previous + visits;
            if (next >= ProofTierThreshold)
            {
                // A host callback may be inside another construction owner.
                if (Utf8ConstructionScope.IsActive) return;
                next = -1;
            }
        } while (Interlocked.CompareExchange(ref tier.InterpretedVisits, next, previous) != previous);

        if (next >= 0) return;
        using var construction = Utf8ConstructionScope.Enter();
        try
        {
            var emitted = Utf8BoundedProgramEmitter.TryEmit(this, construction.Budget, allowSpanRuns: true);
            construction.Complete();
            tier.Emitted = emitted;
        }
        catch (Utf8ResourceLimitExceededException)
        {
            // A failed speculative optimization leaves the interpreter available.
        }
    }

    private (ulong Mask, int Anchor) TerminalRepeatsWithoutRewind { get; }
    internal int TerminalRepeatAnchor => TerminalRepeatsWithoutRewind.Anchor;
    private (Utf8SliceAnchorKind End, Utf8SearchAsciiSet Ascii) RequiredFinalAscii { get; }
    internal byte? RequiredUnanchoredFinalByte { get; }

    internal bool SkipsTerminalRewind(int repeatIndex)
    {
        var (mask, anchor) = TerminalRepeatsWithoutRewind;
        var distance = anchor - repeatIndex;
        return mask != 0 && (uint)distance < 64 && (mask & (1UL << distance)) != 0;
    }

    internal bool RejectsByFinalAscii(ReadOnlySpan<byte> input)
    {
        var (end, ascii) = RequiredFinalAscii;
        return end != Utf8SliceAnchorKind.Beginning &&
            ascii.ExcludesFinalScalar(input, end == Utf8SliceAnchorKind.End, CanMatchEmpty);
    }

    // The lowerer includes every ASCII member for this single positive table.
    internal uint GetCompleteAsciiCategoryMask(in Utf8SliceInstruction atom)
        => GetCompleteAsciiCategoryMask(atom, CategorySetMembers);

    internal static uint GetCompleteAsciiCategoryMask(in Utf8SliceInstruction atom,
        Utf8SliceNode.CategorySetMember[][] categories)
        => atom is { Kind: Utf8SliceInstructionKind.CategorySet, B: 0, C: 0 } &&
            categories[atom.D] is [{ PlainCategoryMask: var mask }] ? mask : 0;

    internal bool TryGetUnfoldedAsciiSet(in Utf8SliceInstruction atom, out Utf8SearchAsciiSet ascii, out bool asciiOnly)
    {
        ascii = default;
        asciiOnly = false;
        if (atom is { Kind: Utf8SliceInstructionKind.Literal, B: 0 })
        {
            asciiOnly = (uint)atom.A < 128;
            if (asciiOnly) ascii = ascii.With((byte)atom.A);
            return true;
        }
        if (atom.IsDecimalDigitSet)
        {
            ascii = Utf8SearchAsciiSet.FromMasks(Utf8AsciiBytePredicates.DecimalMask, 0);
            return true;
        }
        if (atom is not { Kind: Utf8SliceInstructionKind.Set, C: 0 } && GetCompleteAsciiCategoryMask(atom) == 0)
            return false;
        ascii = ReadAsciiSetMask(atom);
        asciiOnly = atom is { Kind: Utf8SliceInstructionKind.Set, B: 0 };
        return true;
    }

    internal Utf8SearchAsciiSet ReadAsciiSetMask(in Utf8SliceInstruction atom)
    {
        var mask = SetMasks[atom.A].AsSpan();
        var low = BinaryPrimitives.ReadUInt64LittleEndian(mask);
        var high = BinaryPrimitives.ReadUInt64LittleEndian(mask[8..]);
        if (atom.B != 0) { low = ~low; high = ~high; }
        return Utf8SearchAsciiSet.FromMasks(low, high);
    }

    private (Utf8SliceAnchorKind End, Utf8SearchAsciiSet Ascii) FindRequiredFinalAscii(
        int end, bool unanchored, Utf8ConstructionBudget budget, out byte? unanchoredByte)
    {
        unanchoredByte = null;
        var code = Instructions.AsSpan();

        // An atom can provide the final scalar if its continuation can reach
        // the anchor or Accept without consuming. A required scalar repeat
        // rules out earlier atoms. Other repeat bodies may be nullable.
        Span<bool> empty = stackalloc bool[end + 1];
        empty[end] = true;
        var ascii = default(Utf8SearchAsciiSet);
        var hasRepeat = RepeatCount != 0;
        for (var pc = end - 1; pc >= 0; pc--)
        {
            budget.Checkpoint();
            var instruction = code[pc];
            var next = empty[pc + 1];
            empty[pc] = false;
            switch (instruction.Kind)
            {
                case Utf8SliceInstructionKind.Jump when pc > 0 && instruction.A < pc - 1 &&
                    code[pc - 1] is { Kind: Utf8SliceInstructionKind.Fork, B: 0 } loop && loop.A == pc + 1:
                    // A counterless loop consumes before it can revisit
                    // this fork. The forward exit accounts for the empty tail.
                    hasRepeat = true;
                    break;
                case Utf8SliceInstructionKind.Jump:
                case Utf8SliceInstructionKind.Fork:
                case Utf8SliceInstructionKind.RepeatGreedy:
                case Utf8SliceInstructionKind.RepeatLazy:
                case Utf8SliceInstructionKind.RepeatGreedyAfterMinimum:
                case Utf8SliceInstructionKind.RepeatLazyAfterMinimum:
                    // In particular, a jump around the anchor makes it optional.
                    if (instruction.A <= pc || instruction.A > end) return default;
                    empty[pc] = instruction switch
                    {
                        { Kind: Utf8SliceInstructionKind.Fork } => empty[instruction.A] || next,
                        { Kind: Utf8SliceInstructionKind.RepeatGreedy or Utf8SliceInstructionKind.RepeatLazy,
                            HasSingleAtomBody: true, RepeatMinimum: > 0 } when code[pc + 1].Kind is
                            Utf8SliceInstructionKind.Literal or Utf8SliceInstructionKind.Set or Utf8SliceInstructionKind.Dot or
                            Utf8SliceInstructionKind.CategorySet or Utf8SliceInstructionKind.Hybrid or Utf8SliceInstructionKind.Shorthand => false,
                        _ => empty[instruction.A]
                    };
                    break;
                case Utf8SliceInstructionKind.RepeatEnd:
                    // Its next instruction is the repeat's exit. Any path
                    // that uses only empty further iterations can exit there.
                    if (code[pc + 1].Kind != Utf8SliceInstructionKind.RepeatExit) return default;
                    empty[pc] = next;
                    break;
                case Utf8SliceInstructionKind.RepeatExit:
                case Utf8SliceInstructionKind.CaptureStart:
                case Utf8SliceInstructionKind.CaptureEnd:
                case Utf8SliceInstructionKind.Anchor:
                case Utf8SliceInstructionKind.Boundary:
                case Utf8SliceInstructionKind.Lookahead:
                case Utf8SliceInstructionKind.Lookbehind:
                case Utf8SliceInstructionKind.AtomicCommit:
                    empty[pc] = next;
                    break;
                case Utf8SliceInstructionKind.Fail:
                    break;
                case Utf8SliceInstructionKind.Literal:
                case Utf8SliceInstructionKind.Set:
                case Utf8SliceInstructionKind.Dot:
                case Utf8SliceInstructionKind.CategorySet:
                case Utf8SliceInstructionKind.Shorthand:
                case Utf8SliceInstructionKind.Hybrid:
                case Utf8SliceInstructionKind.Backref:
                    if (next)
                    {
                        if (!TryGetUnfoldedAsciiSet(instruction, out var set, out var asciiOnly) ||
                            unanchored && !asciiOnly) return default;
                        ascii = Utf8SearchAsciiSet.FromMasks(ascii.Low | set.Low, ascii.High | set.High);
                    }
                    break;
                default:
                    return default;
            }
        }
        if (unanchored)
        {
            // Collecting every possible last atom also accounts for branches
            // that jump past the last literal in storage.
            var last = (byte)code[^2].A;
            var required = default(Utf8SearchAsciiSet).With(last);
            if (hasRepeat && ascii.Low == required.Low && ascii.High == required.High) unanchoredByte = last;
            return default;
        }
        return ascii.Low == ulong.MaxValue && ascii.High == ulong.MaxValue
            ? default : ((Utf8SliceAnchorKind)code[end].A, ascii);
    }

    internal static int FindTerminalEnd(ReadOnlySpan<Utf8SliceInstruction> code)
    {
        var index = FindLastBeforeCaptureEnds(code);
        return index >= 0 && IsAbsoluteEndConstraint(code[index]) ? index : -1;
    }

    internal static bool IsAbsoluteEndConstraint(in Utf8SliceInstruction instruction)
        => instruction.Kind == Utf8SliceInstructionKind.Anchor &&
            (instruction.A == (int)Utf8SliceAnchorKind.VeryEnd ||
                instruction.A == (int)Utf8SliceAnchorKind.End && instruction.B == 0);

    internal static int FindLastBeforeCaptureEnds(ReadOnlySpan<Utf8SliceInstruction> code)
    {
        var index = code.Length - 1;
        while (index >= 0 && code.Length - index < 32 && code[index].Kind == Utf8SliceInstructionKind.CaptureEnd)
            index--;
        return index;
    }

    // The compiled .NET 10 lazy-loop defect is excluded from our semantics.
    // Route these programs through the owned VM even when a native plan exists.
    internal bool UsesInterpretedLazyLoopSemantics { get; }

    internal int[] GroupNumbers { get; }
    internal string[] GroupNames { get; }
    // Consumers with ASCII-only boundaries decline programs using Unicode boundaries.
    internal bool RequiresUnicodeWordBoundary { get; }

    // Consumers with ASCII-only predicates decline shorthands, hybrid classes and Unicode categories.
    internal bool RequiresUnicodeShorthand { get; }

}

/// <summary>Lowers immutable slice trees to flat programs with patched jumps.</summary>
internal static class Utf8SliceLowerer
{
    internal static Utf8SliceProgram? Lower(Utf8SliceNode root, string[]? groupNames, bool maintainBalance, bool matchCaseInsensitive, bool rightToLeft)
    {
        return Lower(root, groupNames, maintainBalance, matchCaseInsensitive, rightToLeft, null);
    }

    internal static Utf8SliceProgram? Lower(Utf8SliceNode root, string[]? groupNames, bool maintainBalance, bool matchCaseInsensitive, bool rightToLeft, Utf8CaptureCatalog? captureCatalog)
        => Lower(root, groupNames, maintainBalance, matchCaseInsensitive, rightToLeft, captureCatalog, false, false, Utf8ScalarCaseBehavior.Invariant);

    internal static Utf8SliceProgram? Lower(Utf8SliceNode root, string[]? groupNames, bool maintainBalance, bool matchCaseInsensitive, bool rightToLeft, Utf8CaptureCatalog? captureCatalog, bool usesInterpretedLazyLoopSemantics, bool usesLiteralClassBracketSyntax, Utf8ScalarCaseBehavior caseBehavior)
        => Lower(root, groupNames, maintainBalance, matchCaseInsensitive, rightToLeft,
            captureCatalog, usesInterpretedLazyLoopSemantics, usesLiteralClassBracketSyntax, caseBehavior, false);

    internal static Utf8SliceProgram? Lower(Utf8SliceNode root, string[]? groupNames, bool maintainBalance, bool matchCaseInsensitive, bool rightToLeft, Utf8CaptureCatalog? captureCatalog, bool usesInterpretedLazyLoopSemantics, bool usesLiteralClassBracketSyntax, Utf8ScalarCaseBehavior caseBehavior, bool nonBacktracking,
        bool prepareUnbranchedSearch = false, Utf8BoundedProgramEmitter.Compilation proofCompilation = default,
        Utf8ConstructionBudget? budget = null)
    {
        // A caller that aborts its whole conversion on decline owns the
        // rollback. Standalone lowering can fail inside a recoverable scope.
        using var construction = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= construction!.Budget;
        const int localFrameCount = 5;
        // A known nested repeat still starts with its existing growth hint.
        var spillCapacity = root.Facts.Shape == Utf8SliceNode.EmissionShape.NestedRepeatSequence && !nonBacktracking &&
            !budget.HasMemoryAllowance && budget.MaximumDepth - budget.Depth >= localFrameCount
            ? 8 - localFrameCount : 1;
        var rootFrame = new EmissionFrame(root, true, rightToLeft, null, null);
        EmissionFrame secondFrame = default;
        EmissionFrame thirdFrame = default;
        EmissionFrame fourthFrame = default;
        EmissionFrame fifthFrame = default;
        Utf8ConstructionFrames<EmissionFrame>? overflow = null;
        budget.EnterDepth();
        var frameCount = 1;
        try
        {
            while (frameCount != 0)
            {
                budget.Checkpoint();
                // Advance borrows this slot only until the next push or pop.
                // Failure cleanup sees the scratch recorded during the advance.
                ref var frame = ref Peek(frameCount, ref rootFrame, ref secondFrame, ref thirdFrame,
                    ref fourthFrame, ref fifthFrame, overflow);
                var owner = frame.Owner ??= new Lowering(groupNames, maintainBalance, matchCaseInsensitive,
                    frame.RightToLeft, caseBehavior, nonBacktracking, budget) { CaptureCatalog = captureCatalog };
                if (owner.Advance(ref frame, out var request))
                {
                    var child = new EmissionFrame(request.Node, request.Program, request.RightToLeft,
                        request.Program ? null : owner, request.LookaheadPositive);
                    if (frameCount < localFrameCount)
                    {
                        budget.EnterDepth();
                        Peek(frameCount + 1, ref rootFrame, ref secondFrame, ref thirdFrame,
                            ref fourthFrame, ref fifthFrame, overflow) = child;
                    }
                    else if (overflow is { } frames)
                    {
                        // Keep total capacity on power-of-two boundaries even
                        // when the first spill starts with only one slot.
                        var capacity = 0;
                        if (frames.Count == frames.Capacity)
                        {
                            var required = frames.Capacity + localFrameCount + 1;
                            var extent = BitOperations.RoundUpToPowerOf2((uint)required);
                            var available = (uint)budget.AvailableArrayCapacity<EmissionFrame>();
                            capacity = (int)Math.Min(extent - localFrameCount, available);
                        }
                        frames.Push(child, capacity);
                    }
                    else overflow = Utf8ConstructionFrames<EmissionFrame>.Create(budget, child, spillCapacity);
                    frameCount++;
                    continue;
                }
                var node = frame.Root;
                var isProgram = frame.Program;
                var scratch = frame.Scratch;
                Pop(ref frameCount, ref frame, budget, overflow);
                scratch?.Dispose();
                if (!isProgram)
                {
                    if (owner.Failed) return null;
                    continue;
                }
                try
                {
                    if (owner.Failed) return null;
                    var isRoot = frameCount == 0;
                    var program = FinishLowering(owner, node.Facts.CanMatchEmpty, isRoot,
                        usesInterpretedLazyLoopSemantics, usesLiteralClassBracketSyntax, prepareUnbranchedSearch,
                        proofCompilation);
                    if (isRoot) { construction?.Complete(); return program; }
                    var parent = Peek(frameCount, ref rootFrame, ref secondFrame, ref thirdFrame,
                        ref fourthFrame, ref fifthFrame, overflow).Owner
                        ?? throw new InvalidOperationException("Missing assertion parent.");
                    parent.LastSubprogram = program;
                }
                finally { owner.ReleaseConstructionStorage(); }
            }
            return null;
        }
        finally
        {
            while (frameCount != 0)
            {
                ref var frame = ref Peek(frameCount, ref rootFrame, ref secondFrame, ref thirdFrame,
                    ref fourthFrame, ref fifthFrame, overflow);
                frame.Scratch?.Dispose();
                if (frame.Program) frame.Owner?.ReleaseConstructionStorage();
                Pop(ref frameCount, ref frame, budget, overflow);
            }
            overflow?.Dispose();
        }

        static ref EmissionFrame Peek(int count, ref EmissionFrame rootFrame, ref EmissionFrame secondFrame,
            ref EmissionFrame thirdFrame, ref EmissionFrame fourthFrame, ref EmissionFrame fifthFrame,
            Utf8ConstructionFrames<EmissionFrame>? overflow)
        {
            if (count == 1) return ref rootFrame;
            if (count == 2) return ref secondFrame;
            if (count == 3) return ref thirdFrame;
            if (count == 4) return ref fourthFrame;
            if (count == localFrameCount) return ref fifthFrame;
            return ref overflow.GetValueOrDefault().Peek();
        }

        static void Pop(ref int count, ref EmissionFrame frame, Utf8ConstructionBudget budget,
            Utf8ConstructionFrames<EmissionFrame>? overflow)
        {
            if (count-- > localFrameCount) overflow.GetValueOrDefault().Pop();
            else
            {
                frame = default;
                budget.LeaveDepth();
            }
        }
    }

    // Flat forward sequences can emit each term as soon as it is translated.
    // Only the ordinary scalar emitter can publish its instruction stream.
    internal static Utf8SliceProgram? LowerOwnedBody(Utf8OwnedRegexTree tree,
        (int Instructions, int SetMasks) reservation,
        RegexOptions options, Utf8CaptureCatalog catalog, Utf8ScalarCaseBehavior caseBehavior,
        Utf8ConstructionArena arena, Utf8BoundedProgramEmitter.Compilation proofCompilation,
        ref Utf8OwnedFindOptimizations.ByteFacts byteFacts)
    {
        var budget = arena.Budget;
        var lowerer = new Lowering(catalog.GroupNames, false,
            tree.UsesIgnoreCase || (options & RegexOptions.IgnoreCase) != 0, false, caseBehavior, false, budget)
            { CaptureCatalog = catalog };
        try
        {
            // Keep the original admission sequence under tight or funded
            // capacities. A hint can exceed the Unicode scalar count.
            if (reservation.Instructions != 0 && !budget.HasMemoryAllowance &&
                budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
                budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
                (ulong)reservation.Instructions <= budget.Maximum - budget.Reserved &&
                reservation.Instructions <= budget.AvailableArrayCapacity<Utf8SliceInstruction>())
            {
                lowerer.EnsureCapacity(reservation.Instructions, exact: true);
                if (reservation.SetMasks >= 3 && budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth &&
                    !budget.CancellationToken.CanBeCanceled && budget.Deadline.IsInfinite &&
                    reservation.SetMasks <= budget.AvailableArrayCapacity<byte[]>())
                    lowerer.ReserveSetMasks(reservation.SetMasks);
            }
            var requiredLiteral = default(Utf8OwnedRequiredLiterals.LeafSelection);
            var observeRequired = byteFacts.Enabled && tree.Root.Kind == Utf8TreeNodeKind.Concatenate;
            if (!lowerer.EmitOwnedNode(tree.Root, catalog, arena, 0, ref byteFacts, ref requiredLiteral, observeRequired, out _, out var empty))
                return null;
            if (observeRequired && requiredLiteral.IsKnown) byteFacts.RequiredLiteral = requiredLiteral.Result;
            return FinishLowering(lowerer, empty, true, false, tree.UsesLiteralClassBracketSyntax,
                true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledRoot(ReadOnlySpan<char> leading,
        Utf8OwnedTreeParser.SettledRootSequence root, ReadOnlySpan<char> trailing,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            var boundaries = root.WordBoundaries ? 2 : 0;
            lowerer.EnsureCapacity(leading.Length + trailing.Length + 4 * root.RepeatCount + boundaries + 1, exact: true);
            budget.EnterDepth();
            try
            {
                lowerer.EmitSettledSequence(leading, root, trailing);
            }
            finally { budget.LeaveDepth(); }
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledMixedAlternation(ReadOnlySpan<char> leading,
        Utf8OwnedTreeParser.SettledMixedAlternation root, ReadOnlySpan<char> trailing, ReadOnlySpan<char> literal,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            lowerer.EnsureCapacity(leading.Length + trailing.Length + literal.Length + 4 * root.Sequence.RepeatCount + 3, exact: true);
            lowerer.EmitSettledMixedAlternation(leading, root, trailing, literal);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledClassWindow(Utf8OwnedTreeParser.SettledClassWindow root,
        ReadOnlySpan<char> literal, Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(root.Captures ? 1 : 0, budget);
        try
        {
            lowerer.EnsureCapacity(literal.Length + (root.Captures ? 9 : 7), exact: true);
            lowerer.EmitSettledClassWindow(root, literal);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledCapturePair(Utf8OwnedTreeParser.SettledCapturePair root,
        ReadOnlySpan<char> separator, Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(2, budget);
        try
        {
            lowerer.EnsureCapacity(separator.Length + 13, exact: true);
            lowerer.EmitSettledCapturePair(root, separator);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledCapturedAlternatives(ReadOnlySpan<char> first, ReadOnlySpan<char> second,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(2, budget);
        try
        {
            lowerer.EnsureCapacity(first.Length + second.Length + 15, exact: true);
            lowerer.EmitSettledCapturedAlternatives(first, second);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledOptionalDecimalTail(char separator,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            lowerer.EnsureCapacity(11, exact: true);
            lowerer.EmitSettledOptionalDecimalTail(separator);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledMultilineLabel(char delimiter,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            lowerer.EnsureCapacity(11, exact: true);
            lowerer.EmitSettledMultilineLabel(delimiter);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledDecimalChain(Utf8OwnedTreeParser.SettledDecimalChain root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            lowerer.EnsureCapacity(5 * root.Copies + 7, exact: true);
            lowerer.EmitSettledDecimalChain(root);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledDelimitedClasses(ReadOnlySpan<char> prefix, char optional,
        ReadOnlySpan<char> separator, Utf8OwnedTreeParser.SettledDelimitedClasses root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(0, budget);
        try
        {
            lowerer.EnsureCapacity(prefix.Length + separator.Length + 19, exact: true);
            lowerer.EmitSettledDelimitedClasses(prefix, optional, separator, root);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    internal static Utf8SliceProgram LowerSettledCapturedScalarReference(Utf8ScalarAsciiProjector.Shorthand shorthand,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        var lowerer = CreateSettledLowering(1, budget);
        try
        {
            lowerer.EnsureCapacity(5, exact: true);
            lowerer.EmitSettledCapturedScalarReference(shorthand);
            return FinishLowering(lowerer, false, true, false, false, true, proofCompilation);
        }
        finally { lowerer.ReleaseConstructionStorage(); }
    }

    private static Lowering CreateSettledLowering(int captures, Utf8ConstructionBudget budget)
    {
        var catalog = Utf8CaptureCatalog.BorrowSmallUnnamed(captures, budget)!;
        return new(catalog.GroupNames, false, false, false, Utf8ScalarCaseBehavior.Invariant, false, budget)
        {
            CaptureCatalog = catalog,
        };
    }

    private readonly record struct EmissionRequest(Utf8SliceNode Node, bool Program, bool RightToLeft, bool? LookaheadPositive = null);

    private struct EmissionFrame(Utf8SliceNode root, bool program, bool rightToLeft, Lowering? owner, bool? lookaheadPositive)
    {
        internal Utf8SliceNode Root = root;
        internal Lowering? Owner = owner;
        internal Utf8NonBacktrackingLoopScope? ParentScope;
        internal Utf8ConstructionBuffer<int>? Scratch;
        internal long Minimum, Maximum;
        internal int Index, Mark, Jump;
        internal bool? LookaheadPositive = lookaheadPositive;
        internal bool Program = program;
        internal bool RightToLeft = rightToLeft;
        internal byte Stage;
        internal bool NullableLoop;
    }

    private static Utf8SliceProgram FinishLowering(Lowering lowerer, bool canMatchEmpty, bool isRoot,
        bool usesInterpretedLazyLoopSemantics, bool usesLiteralClassBracketSyntax, bool prepareUnbranchedSearch,
        Utf8BoundedProgramEmitter.Compilation proofCompilation)
    {
        // A full buffer needs only its final Accept slot. Grow to the finished
        // extent so Take can transfer this array without allocating again.
        if (lowerer.Count == lowerer.Capacity)
            lowerer.EnsureCapacity(checked(lowerer.Count + 1), exact: true);
        lowerer.Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Accept, 0, 0, 0, 0));
        var assertions = lowerer.TakeAssertions();

        // Hand-built trees (tests, assertion bodies without renumbering
        // context) carry no names; decimal ordinals identify their slots since
        // only the parser admits named shapes, always with real names.
        var resolvedNames = lowerer.GroupNames;
        if (resolvedNames is null)
        {
            Span<char> numberText = stackalloc char[10];
            resolvedNames = lowerer.Budget.AllocateArray<string>(lowerer.GroupCount + 1, false);
            for (var number = 0; number <= lowerer.GroupCount; number++)
            {
                lowerer.Budget.Checkpoint();
                if (!((uint)number).TryFormat(numberText, out var written))
                    throw new InvalidOperationException("A scalar group number exceeds its decimal scratch.");
                resolvedNames[number] = lowerer.Budget.CopyText(numberText[..written]);
            }
        }

        var instructions = lowerer.Take();
        if (!lowerer.MirrorExecute && !lowerer.NonBacktracking && lowerer.RepeatCount != 0)
            MarkBoundedEndTails(instructions, lowerer.HasAlternation, lowerer.Budget);
        if (lowerer.HasNullableNonBacktrackingLoop && lowerer.NonBacktrackingScopes is { } scopes)
        {
            var lifted = Utf8NonBacktrackingLoopGraph.Lift(instructions, scopes, lowerer.Budget);
            lowerer.Budget.ReleaseArray(instructions, true);
            instructions = lifted;
        }
        ulong[] epsilonAncestors = [];
        (ulong[] Closures, byte[] Leaves, uint Conditions) ordered = ([], [], 0);
        // The complete group-zero suffix scanner handles all scalar origins
        // and needs no backtracking state or ordered graph.
        var terminalSuffixAlternatives = isRoot && !lowerer.NonBacktracking && !lowerer.MirrorExecute &&
            lowerer.GroupCount == 0 && lowerer.HasAlternation && lowerer.RepeatCount >= 2 &&
            Utf8SliceRunner.HasTerminalAsciiSuffixAlternatives(instructions);
        var prepareEpsilon = lowerer.NonBacktracking ||
            isRoot && lowerer.HasCounterlessAlternationLoop && lowerer.RepeatCount == 0 &&
            Utf8SliceRunner.CanPrepareOrdinaryOrderedSearch(instructions, lowerer.Budget);
        var epsilonOrder = prepareEpsilon
            ? Utf8NonBacktrackingSearchState.BuildEpsilonOrder(instructions, lowerer.Budget, out epsilonAncestors, out ordered)
            : isRoot && !terminalSuffixAlternatives && lowerer.RepeatCount != 0 &&
                (lowerer.HasAlternation || prepareUnbranchedSearch)
                ? Utf8SliceRunner.BuildOrdinaryRepeatClosures(instructions, lowerer.HasAlternation,
                    lowerer.Budget, out epsilonAncestors, out ordered)
                : [];
        lowerer.Budget.Checkpoint();
        return Utf8SliceProgram.Create(
            lowerer.Budget,
            instructions,
            lowerer.TakeSetMasks(),
            lowerer.TakeCategorySetMembers(),
            lowerer.RepeatCount,
            lowerer.GroupCount,
            assertions,
            resolvedNames, lowerer.MaintainBalance, lowerer.MatchCaseInsensitive, lowerer.SawContiguousAnchor, lowerer.HasConditionalTest, lowerer.MirrorExecute, lowerer.SawLookaround, canMatchEmpty, lowerer.CaptureCatalog,
            isRoot && usesInterpretedLazyLoopSemantics, isRoot && usesLiteralClassBracketSyntax, lowerer.CaseBehavior,
            lowerer.NonBacktracking, lowerer.CaptureOpeningCount,
            epsilonOrder, epsilonAncestors,
            lowerer.BackreferenceLowerings?.Take() ?? [], isRoot, ordered, proofCompilation, terminalSuffixAlternatives);
    }

    private static void MarkBoundedEndTails(Span<Utf8SliceInstruction> code, bool hasAlternation, Utf8ConstructionBudget budget)
    {
        if (code.Length < 2 || code[^1].Kind != Utf8SliceInstructionKind.Accept) return;
        var end = Utf8SliceProgram.FindTerminalEnd(code[..^1]);
        if (end < 0) return;

        // Walk a bounded suffix once. Zero means that reaching the anchor
        // cannot be proved. The lax end can leave an unconsumed final LF.
        const int precedingInstructions = 127;
        var start = Math.Max(0, end - precedingInstructions);
        Span<int> limits = stackalloc int[end - start + 1];
        limits[^1] = code[end].A == (int)Utf8SliceAnchorKind.VeryEnd ? 1 : 2;
        var shortAsciiAlternation = hasAlternation && code.Length <= 32;
        for (var index = end - 1; index >= start; index--)
        {
            budget.Checkpoint();
            var instruction = code[index];
            var next = limits[index - start + 1];
            long limit = 0;
            var width = ScalarMaximumBytes(instruction);
            shortAsciiAlternation &= width <= 1;
            if (width != 0 && next != 0)
                limit = (long)next + width;
            else switch (instruction.Kind)
            {
                case Utf8SliceInstructionKind.RepeatExit:
                    if (next != instruction.B)
                        code[index] = new(instruction.Kind, instruction.A, next, instruction.C, instruction.D);
                    limit = next;
                    break;
                case Utf8SliceInstructionKind.CaptureStart:
                case Utf8SliceInstructionKind.CaptureEnd:
                    Utf8SliceInstruction.MarkCaptureRun(code, index);
                    limit = next;
                    break;
                case Utf8SliceInstructionKind.Boundary:
                    limit = next;
                    break;
                case Utf8SliceInstructionKind.Jump when instruction.A > index && instruction.A <= end:
                    limit = limits[instruction.A - start];
                    break;
                case Utf8SliceInstructionKind.Fork when instruction.B == 0:
                    var other = instruction.A > index && instruction.A <= end ? limits[instruction.A - start] : 0;
                    if (instruction.C != next || instruction.D != other)
                        code[index] = new(instruction.Kind, instruction.A, 0, next, other);
                    if (next != 0 && other != 0) limit = Math.Max(next, other);
                    break;
                case Utf8SliceInstructionKind.RepeatGreedy:
                case Utf8SliceInstructionKind.RepeatLazy:
                    var exit = instruction.A;
                    if (exit == index + 3 && exit < end && code[index + 2] is { Kind: Utf8SliceInstructionKind.RepeatEnd } back &&
                        back.A == index && code[exit] is { Kind: Utf8SliceInstructionKind.RepeatExit, B: > 0 } done &&
                        done.A == instruction.B && instruction.RepeatMaximum != long.MaxValue &&
                        ScalarMaximumBytes(code[index + 1]) is > 0 and var atomWidth)
                        limit = done.B + instruction.RepeatMaximum * atomWidth;
                    break;
            }
            limits[index - start] = limit <= int.MaxValue ? (int)limit : 0;
        }

        // Reuse the short anchored proof when both ends bound a small
        // ASCII alternation. Wider consumers stay on the original path.
        if (shortAsciiAlternation && end > 0 && limits[1] is > 0 and <= 32 &&
            code[0] is { Kind: Utf8SliceInstructionKind.Anchor, A: (int)Utf8SliceAnchorKind.Beginning, B: 0 } begin)
            code[0] = new(begin.Kind, begin.A, begin.B, begin.C, 1);

        static int ScalarMaximumBytes(Utf8SliceInstruction instruction) => instruction switch
        {
            { Kind: Utf8SliceInstructionKind.Literal, B: 0, A: < 128 } or
                { Kind: Utf8SliceInstructionKind.Set, B: 0, C: 0 } => 1,
            { Kind: Utf8SliceInstructionKind.Literal or Utf8SliceInstructionKind.Set or Utf8SliceInstructionKind.Dot or
                Utf8SliceInstructionKind.Shorthand or Utf8SliceInstructionKind.CategorySet or Utf8SliceInstructionKind.Hybrid } => 4,
            _ => 0,
        };
    }

    private sealed class Lowering : Utf8ConstructionBuffer<Utf8SliceInstruction>
    {
        internal Utf8ConstructionBuffer<Func<int, int>>? BackreferenceLowerings;
        // A single table already owns its payload. Stage that reference in
        // place and acquire a vector only when the program needs its slots.
        private object? _setMasks;
        private object? _categorySetMembers;
        internal int RepeatCount;
        internal int CaptureOpeningCount;
        internal readonly Utf8ConstructionMap<Utf8SliceNode.CaptureNode, int>? CaptureOpenings;
        internal readonly Utf8ConstructionBuffer<Utf8NonBacktrackingLoopScope?>? NonBacktrackingScopes;
        internal Utf8NonBacktrackingLoopScope? NonBacktrackingScope;
        internal bool HasNullableNonBacktrackingLoop;
        internal bool HasCounterlessAlternationLoop;
        internal bool HasAlternation;
        internal int GroupCount;
        internal bool SawContiguousAnchor;
        internal bool HasConditionalTest;
        internal bool SawLookaround;
        private object? _assertions;
        internal readonly string[]? GroupNames;
        internal Utf8CaptureCatalog? CaptureCatalog;
        internal readonly bool MaintainBalance;
        internal readonly bool MatchCaseInsensitive;
        internal readonly Utf8ScalarCaseBehavior CaseBehavior;
        internal readonly bool MirrorExecute;
        internal readonly bool NonBacktracking;
        internal Utf8SliceProgram? LastSubprogram;
        internal bool Failed;

        internal Lowering(string[]? groupNames, bool maintainBalance, bool matchCaseInsensitive, bool mirrorExecute, Utf8ScalarCaseBehavior caseBehavior, bool nonBacktracking, Utf8ConstructionBudget budget)
            : base(budget, instructions: true)
        {
            GroupNames = groupNames;
            MaintainBalance = maintainBalance;
            MatchCaseInsensitive = matchCaseInsensitive;
            CaseBehavior = caseBehavior;
            MirrorExecute = mirrorExecute;
            NonBacktracking = nonBacktracking;
            CaptureOpenings = nonBacktracking ? new(budget, ReferenceEqualityComparer.Instance) : null;
            NonBacktrackingScopes = nonBacktracking ? new(budget) : null;
            // RTL references can precede their captures. Every program starts
            // with the final catalog tally when supplied, just as the old entry.
            if (groupNames is not null) GroupCount = groupNames.Length - 1;
        }

        internal void ReleaseConstructionStorage()
        {
            Dispose();
            BackreferenceLowerings?.Dispose();
            DisposeTable<byte[]>(_setMasks);
            DisposeTable<Utf8SliceNode.CategorySetMember[]>(_categorySetMembers);
            DisposeTable<Utf8SliceAssertion>(_assertions);
            CaptureOpenings?.Dispose();
            NonBacktrackingScopes?.Dispose();
        }

        private static int GetAsciiRange(ReadOnlySpan<byte> mask) => GetAsciiRange(
            BinaryPrimitives.ReadUInt64LittleEndian(mask), BinaryPrimitives.ReadUInt64LittleEndian(mask[8..]));

        private static int GetAsciiRange(ulong low, ulong high)
        {
            if ((low | high) == 0) return 0;
            var first = low != 0 ? BitOperations.TrailingZeroCount(low)
                : 64 + BitOperations.TrailingZeroCount(high);
            var last = high != 0 ? 127 - BitOperations.LeadingZeroCount(high)
                : 63 - BitOperations.LeadingZeroCount(low);
            // Equal population and width prove there are no holes.
            var width = last - first + 1;
            return BitOperations.PopCount(low) + BitOperations.PopCount(high) == width
                ? (width << 8) | first : 0;
        }

        internal void Emit(Utf8SliceInstruction instruction)
        {
            Add(instruction);
            NonBacktrackingScopes?.Add(NonBacktrackingScope);
        }

        private void EmitLiteral(int value, bool foldCase)
        {
            Emit(CreateLiteralInstruction(value, foldCase));
        }

        // An invalid scalar is an impossible atom. Repetition still controls
        // whether that atom must execute.
        private Utf8SliceInstruction CreateLiteralInstruction(int value, bool foldCase) =>
            Rune.TryCreate(value, out var scalar) ? CreateLiteralInstruction(scalar, foldCase)
                : new(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0);

        private void EmitLiteral(Rune scalar, bool foldCase) => Emit(CreateLiteralInstruction(scalar, foldCase));

        private Utf8SliceInstruction CreateLiteralInstruction(Rune scalar, bool foldCase) =>
            new(Utf8SliceInstructionKind.Literal, scalar.Value,
                foldCase && Utf8SliceCaseEquivalences.HasAlternateScalar(scalar, CaseBehavior) ? 1 : 0, 0, 0);

        internal byte[][] TakeSetMasks() => TakeTable<byte[]>(ref _setMasks);

        internal void ReserveSetMasks(int count)
        {
            var masks = new Utf8ConstructionBuffer<byte[]>(Budget);
            masks.EnsureCapacity(count, exact: true);
            _setMasks = masks;
        }

        internal Utf8SliceNode.CategorySetMember[][] TakeCategorySetMembers() =>
            TakeTable<Utf8SliceNode.CategorySetMember[]>(ref _categorySetMembers);

        internal Utf8SliceAssertion[] TakeAssertions() => TakeTable<Utf8SliceAssertion>(ref _assertions);

        private T[] TakeTable<T>(ref object? table) where T : class
        {
            if (table is null) return [];
            if (table is Utf8ConstructionBuffer<T> buffer) return buffer.Take();
            if (table is T[] pair)
            {
                table = null;
                return pair;
            }
            return PublishSingleEntry((T)table);
        }

        private T[] PublishSingleEntry<T>(T entry) where T : class
        {
            var result = Budget.AllocateArray<T>(1, false);
            result[0] = entry;
            return result;
        }

        private void DisposeTable<T>(object? table) where T : class
        {
            if (table is T[] pair) Budget.ReleaseArray(pair, false);
            else (table as Utf8ConstructionBuffer<T>)?.Dispose();
        }

        private int AddTableEntry<T>(ref object? table, T entry) where T : class
        {
            if (table is null)
            {
                table = entry;
                return 0;
            }
            if (table is T first)
            {
                if (ReferenceEquals(first, entry)) return 0;
                var finished = Budget.AllocateArray<T>(2, false);
                finished[0] = first;
                finished[1] = entry;
                table = finished;
                return 1;
            }
            if (table is T[] pair)
            {
                if (ReferenceEquals(pair[1], entry)) return 1;
                if (ReferenceEquals(pair[0], entry)) return 0;
                var growing = new Utf8ConstructionBuffer<T>(Budget, pair);
                table = growing;
                growing.Add(entry);
                return 2;
            }
            var buffer = (Utf8ConstructionBuffer<T>)table;
            var index = buffer.Count;
            // Alternating atoms can borrow either of the last two immutable
            // predicates. Assertions always add their independently created entry.
            if (index != 0 && ReferenceEquals(buffer[index - 1], entry)) return index - 1;
            if (index >= 2 && ReferenceEquals(buffer[index - 2], entry)) return index - 2;
            buffer.Add(entry);
            return index;
        }

        private void EmitSet(Utf8SliceNode.SetNode node, byte[]? projectedMask = null)
        {
            CheckSetMask(node);
            Emit(CreateSetInstruction(node, AddTableEntry(ref _setMasks, projectedMask ?? node.Mask16)));
        }

        private static void CheckSetMask(Utf8SliceNode.SetNode node)
        {
            if (node.Mask16.Length != 16)
                throw new ArgumentException("Slice set masks cover 16 bytes (128 ASCII bits).", nameof(node));
        }

        private static Utf8SliceInstruction CreateSetInstruction(Utf8SliceNode.SetNode node, int maskIndex)
        {
            if (node.Members.Length == 0)
                return CreatePureSetInstruction(node.Mask16, maskIndex, node.Negated, node.FoldCase);

            // The mask decides ASCII bytes. The shorthand members decide wider scalars.
            var memberMask = 0;
            foreach (var member in node.Members) memberMask |= 1 << (int)member;
            return new(Utf8SliceInstructionKind.Hybrid, maskIndex, node.Negated ? 1 : 0, memberMask, node.FoldCase ? 1 : 0);
        }

        private void EmitCategorySet(Utf8SliceNode.CategorySetNode categorySet, byte[]? projectedMask = null)
        {
            var categoryMask = projectedMask ?? categorySet.Mask16;
            var foldCategorySet = categorySet.FoldCase;
            var isDecimalDigitSet = false;
            var pureCategory = categorySet.Categories is [{ PlainCategoryMask: var mask }] ? mask : 0;
            if (!categorySet.Negated && pureCategory == 1u << (int)UnicodeCategory.DecimalDigitNumber)
            {
                var low = BinaryPrimitives.ReadUInt64LittleEndian(categoryMask);
                var high = BinaryPrimitives.ReadUInt64LittleEndian(categoryMask.AsSpan(8));
                // Decimal digits have no case equivalents. An explicit
                // member outside the digits retains its original folding.
                if ((low & ~Utf8AsciiBytePredicates.DecimalMask) == 0 && high == 0)
                {
                    foldCategorySet = false;
                    isDecimalDigitSet = categorySet.Members.Length == 0;
                }
                var complete = low | Utf8AsciiBytePredicates.DecimalMask;
                if (!foldCategorySet && complete != low)
                {
                    Budget.Checkpoint();
                    categoryMask = Budget.AllocateArray<byte>(16, false);
                    BinaryPrimitives.WriteUInt64LittleEndian(categoryMask, complete);
                    BinaryPrimitives.WriteUInt64LittleEndian(categoryMask.AsSpan(8), high);
                }
            }
            else if (!categorySet.Negated && !foldCategorySet && pureCategory == Utf8SliceScalarClasses.WordCategories)
            {
                // A projected mask already includes the immutable word mask.
                if (projectedMask is null && !ReferenceEquals(categoryMask, Utf8SliceCategoryTable.UnicodeWordAsciiMask))
                {
                    Budget.Checkpoint();
                    var low = BinaryPrimitives.ReadUInt64LittleEndian(categoryMask);
                    var high = BinaryPrimitives.ReadUInt64LittleEndian(categoryMask.AsSpan(8));
                    var word = Utf8AsciiBytePredicates.WordSearch;
                    var completeLow = low | word.Mask0;
                    var completeHigh = high | word.Mask1;
                    if (completeLow != low || completeHigh != high)
                    {
                        categoryMask = Budget.AllocateArray<byte>(16, false);
                        BinaryPrimitives.WriteUInt64LittleEndian(categoryMask, completeLow);
                        BinaryPrimitives.WriteUInt64LittleEndian(categoryMask.AsSpan(8), completeHigh);
                    }
                }
            }
            else if (!categorySet.Negated && !foldCategorySet && pureCategory != 0)
            {
                // Complete the existing positive ASCII mask once. Runtime
                // scalar tables still govern wider characters and misses.
                // Keep the immutable source mask available to other lowerings.
                Budget.Checkpoint();
                Span<byte> completed = stackalloc byte[16];
                categoryMask.CopyTo(completed);
                for (var value = 0; value < 128; value++)
                    if ((pureCategory & (1u << (int)Rune.GetUnicodeCategory(new Rune(value)))) != 0)
                        completed[value >> 3] |= (byte)(1 << (value & 7));
                if (!completed.SequenceEqual(categoryMask))
                {
                    categoryMask = Budget.AllocateArray<byte>(16, false);
                    completed.CopyTo(categoryMask);
                }
            }
            var categorySetMaskIndex = AddTableEntry(ref _setMasks, categoryMask);
            var categorySetMemberBits = 0;
            foreach (var shorthandMember in categorySet.Members)
            {
                categorySetMemberBits |= 1 << (int)shorthandMember;
            }

            var categorySetMemberIndex = AddTableEntry(ref _categorySetMembers, categorySet.Categories);
            Emit(new Utf8SliceInstruction(
                Utf8SliceInstructionKind.CategorySet,
                categorySetMaskIndex,
                (categorySet.Negated ? 1 : 0) | (foldCategorySet ? 2 : 0),
                categorySetMemberBits,
                categorySetMemberIndex,
                isDecimalDigitSet: isDecimalDigitSet));
        }

        private static Utf8SliceInstruction CreatePureSetInstruction(byte[] mask, int maskIndex, bool negated, bool folded)
        {
            var range = !negated && !folded ? GetAsciiRange(mask) : 0;
            return new(Utf8SliceInstructionKind.Set, maskIndex, negated ? 1 : 0, folded ? 1 : 0, range);
        }

        private byte[]? PrepareOwnedAsciiMask(Utf8ScalarClass scalar, Utf8ConstructionArena arena, out int range)
        {
            range = 0;
            var data = scalar.Data;
            var sharedMask = scalar.TryGetFixedAsciiSet()?.Mask16;
            AsciiCharClass ascii = default;
            if (sharedMask is null)
            {
                // The caller has proved a range-only first segment. A
                // subtraction would leave additional data after its ranges.
                Budget.Checkpoint();
                if (3L + data[1] != data.Length ||
                    !Utf8ScalarAsciiProjector.TryProjectRanges(data[3..], 128, out ascii))
                    return null;
            }

            // The last admitted table is already owned and immutable.
            Budget.Checkpoint();
            if (data[0] == 0)
            {
                // Fixed shapes contain one interval or separate letter/digit
                // intervals. For other classes use the projection already in hand.
                range = sharedMask is null ? GetAsciiRange(ascii.LowMask, ascii.HighMask)
                    : data.Length == 5 ? ((data[4] - data[3]) << 8) | data[3] : 0;
            }
            var previous = GetLastSetMask();
            if (previous is not null && (sharedMask is not null
                ? previous.AsSpan().SequenceEqual(sharedMask)
                : BinaryPrimitives.ReadUInt64LittleEndian(previous) == ascii.LowMask &&
                  BinaryPrimitives.ReadUInt64LittleEndian(previous.AsSpan(8)) == ascii.HighMask))
                return previous;

            if (sharedMask is not null) return sharedMask;
            var mask = arena.Allocate<byte>(16, true);
            BinaryPrimitives.WriteUInt64LittleEndian(mask, ascii.LowMask);
            BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(8), ascii.HighMask);
            return mask;
        }

        internal void EmitSettledClassWindow(Utf8OwnedTreeParser.SettledClassWindow root, ReadOnlySpan<char> literal)
        {
            using var arena = Utf8ConstructionArena.Create(Budget);
            Budget.EnterDepth();
            try
            {
                var space = Utf8OwnedTreeSliceLowerer.GetCanonicalUnicodeShorthand(
                    Utf8ScalarAsciiProjector.Shorthand.Whitespace, false);
                var mask = PrepareOwnedAsciiMask(root.CreateClass(), arena, out var range);
                if (mask is null || !EmitBoundedNode(space))
                    throw new InvalidOperationException("The settled class window could not be emitted.");
                if (root.Captures) EmitCaptureStart(0, 0);
                if (!EmitOwnedCounterRepeat(root.Minimum, root.Maximum, false, null, mask, false, range))
                    throw new InvalidOperationException("The settled class repeat could not be emitted.");
                EmitUnfoldedAsciiRun(literal);
                if (root.Captures) EmitCaptureEnd(0, 0);
                byte[]? projectedMask = null;
                var follower = root.Follower is { } mixed
                    ? Utf8OwnedTreeSliceLowerer.GetUnicodeShorthand(mixed.Data, false, arena, GetLastSetMask(), out projectedMask)
                    : space;
                if (follower is null || !EmitBoundedNode(follower, projectedMask))
                    throw new InvalidOperationException("The settled class window could not be emitted.");
                arena.Complete();
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand shorthand, int minimum = 1)
        {
            var atom = Utf8OwnedTreeSliceLowerer.GetCanonicalUnicodeShorthand(shorthand, false);
            if (!EmitOwnedCounterRepeat(minimum, long.MaxValue, false, atom))
                throw new InvalidOperationException("The settled shorthand could not be emitted.");
        }

        internal void EmitSettledMultilineLabel(char delimiter)
        {
            Budget.EnterDepth();
            try
            {
                EmitAnchor(Utf8SliceAnchorKind.Beginning, multiline: true);
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Whitespace, minimum: 0);
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Word);
                EmitLiteral(delimiter, false);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledSequence(ReadOnlySpan<char> leading, Utf8OwnedTreeParser.SettledRootSequence root,
            ReadOnlySpan<char> trailing)
        {
            if (!leading.IsEmpty) EmitUnfoldedAsciiRun(leading);
            if (root.WordBoundaries) EmitOwnedBoundary(true, Utf8SliceWordKind.Unicode);
            EmitSettledRepeat(root.First);
            if (root.Second != Utf8ScalarAsciiProjector.Shorthand.None) EmitSettledRepeat(root.Second);
            if (root.Third != Utf8ScalarAsciiProjector.Shorthand.None) EmitSettledRepeat(root.Third);
            if (root.Fourth != Utf8ScalarAsciiProjector.Shorthand.None) EmitSettledRepeat(root.Fourth);
            EmitUnfoldedAsciiRun(trailing);
            if (root.WordBoundaries) EmitOwnedBoundary(true, Utf8SliceWordKind.Unicode);
        }

        internal void EmitSettledMixedAlternation(ReadOnlySpan<char> leading, Utf8OwnedTreeParser.SettledMixedAlternation root,
            ReadOnlySpan<char> trailing, ReadOnlySpan<char> literal)
        {
            Budget.EnterDepth();
            try
            {
                HasAlternation = true;
                var fork = StartBranch(hasNext: true);
                if (root.SequenceFirst) EmitSettledSequence(leading, root.Sequence, trailing);
                else EmitUnfoldedAsciiRun(literal);
                var jump = 0;
                CloseBranch(fork, ref jump);
                if (root.SequenceFirst) EmitUnfoldedAsciiRun(literal);
                else EmitSettledSequence(leading, root.Sequence, trailing);
                FinishAlternation(jump);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledCapturePair(Utf8OwnedTreeParser.SettledCapturePair root, ReadOnlySpan<char> separator)
        {
            Budget.EnterDepth();
            try
            {
                EmitCaptureStart(0, 0);
                EmitSettledRepeat(root.First);
                EmitCaptureEnd(0, 0);
                EmitUnfoldedAsciiRun(separator);
                EmitCaptureStart(1, 0);
                EmitSettledRepeat(root.Second);
                EmitCaptureEnd(1, 0);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledCapturedAlternatives(ReadOnlySpan<char> first, ReadOnlySpan<char> second)
        {
            Budget.EnterDepth();
            try
            {
                EmitCaptureStart(0, 0);
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Word);
                EmitCaptureEnd(0, 0);
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Whitespace);
                EmitCaptureStart(1, 0);
                HasAlternation = true;
                var fork = StartBranch(hasNext: true);
                EmitUnfoldedAsciiRun(first);
                var jump = 0;
                CloseBranch(fork, ref jump);
                EmitUnfoldedAsciiRun(second);
                FinishAlternation(jump);
                EmitCaptureEnd(1, 0);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledOptionalDecimalTail(char separator)
        {
            Budget.EnterDepth();
            try
            {
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Decimal);
                var exit = StartOptionalBranch(false);
                EmitLiteral(separator, false);
                EmitSettledRepeat(Utf8ScalarAsciiProjector.Shorthand.Decimal);
                Patch(exit, Count);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledDecimalChain(Utf8OwnedTreeParser.SettledDecimalChain root)
        {
            Budget.EnterDepth();
            try
            {
                var decimalAtom = Utf8OwnedTreeSliceLowerer.GetCanonicalUnicodeShorthand(
                    Utf8ScalarAsciiProjector.Shorthand.Decimal, false);
                EmitOwnedBoundary(true, Utf8SliceWordKind.Unicode);
                for (var copy = 0; copy < root.Copies; copy++)
                {
                    if (!EmitOwnedCounterRepeat(root.Minimum, root.Maximum, false, decimalAtom))
                        throw new InvalidOperationException("The settled decimal repeat could not be emitted.");
                    EmitLiteral('.', false);
                }
                if (!EmitOwnedCounterRepeat(root.LastMinimum, root.LastMaximum, false, decimalAtom))
                    throw new InvalidOperationException("The settled decimal repeat could not be emitted.");
                EmitOwnedBoundary(true, Utf8SliceWordKind.Unicode);
            }
            finally { Budget.LeaveDepth(); }
        }

        internal void EmitSettledDelimitedClasses(ReadOnlySpan<char> prefix, char optional,
            ReadOnlySpan<char> separator, Utf8OwnedTreeParser.SettledDelimitedClasses root)
        {
            using var arena = Utf8ConstructionArena.Create(Budget);
            Budget.EnterDepth();
            try
            {
                EmitUnfoldedAsciiRun(prefix);
                if (!EmitOwnedCounterRepeat(0, 1, false, new Utf8SliceNode.LiteralNode(optional, false)))
                    throw new InvalidOperationException("The settled optional literal could not be emitted.");
                EmitUnfoldedAsciiRun(separator);
                EmitClass(root.First, 1, arena);
                EmitClass(root.Second, 0, arena);
                var exit = StartOptionalBranch(false);
                EmitLiteral('?', false);
                EmitClass(root.Query, 0, arena);
                Patch(exit, Count);
                arena.Complete();
            }
            finally { Budget.LeaveDepth(); }

            void EmitClass(Utf8ScalarClass scalar, int minimum, Utf8ConstructionArena owner)
            {
                var atom = Utf8OwnedTreeSliceLowerer.GetUnicodeShorthand(scalar.Data, false, owner,
                    GetLastSetMask(), out var mask);
                if (atom is null || !EmitOwnedCounterRepeat(minimum, long.MaxValue, false, atom, mask))
                    throw new InvalidOperationException("The settled delimited class could not be emitted.");
            }
        }

        internal void EmitSettledCapturedScalarReference(Utf8ScalarAsciiProjector.Shorthand shorthand)
        {
            Budget.EnterDepth();
            try
            {
                EmitCaptureStart(0, 0);
                var atom = Utf8OwnedTreeSliceLowerer.GetCanonicalUnicodeShorthand(shorthand, false);
                if (!EmitBoundedNode(atom)) throw new InvalidOperationException("The settled captured scalar could not be emitted.");
                EmitCaptureEnd(0, 0);
                EmitOwnedBackreference(0, false, false);
            }
            finally { Budget.LeaveDepth(); }
        }

        private byte[]? GetLastSetMask() => _setMasks switch
        {
            byte[] first => first,
            byte[][] pair => pair[1],
            Utf8ConstructionBuffer<byte[]> { Count: > 0 } tables => tables[tables.Count - 1],
            _ => null,
        };

        private void EmitBoundedAsciiSet(byte[] mask, bool negated, int range)
        {
            Budget.EnterDepth();
            try
            {
                Budget.Checkpoint();
                Emit(new(Utf8SliceInstructionKind.Set, AddTableEntry(ref _setMasks, mask), negated ? 1 : 0, 0, range));
            }
            finally { Budget.LeaveDepth(); }
        }

        private void EmitLiteralRun(object source, int scalarCount, bool foldCase, bool rightToLeft,
            bool useInvariantAsciiSets)
        {
            EnsureCapacity(checked(Count + scalarCount));
            if (source is byte[] utf8)
            {
                ReadOnlySpan<byte> remaining = utf8;
                while (!remaining.IsEmpty)
                {
                    Budget.Checkpoint();
                    var value = rightToLeft ? remaining[^1] : remaining[0];
                    if (value < 128)
                    {
                        if (useInvariantAsciiSets && Utf8ScalarClass.GetInvariantAsciiLiteralSet(value) is { } asciiSet)
                            EmitSet(asciiSet);
                        else EmitLiteral(value, foldCase);
                        remaining = rightToLeft ? remaining[..^1] : remaining[1..];
                        continue;
                    }
                    var status = rightToLeft ? Rune.DecodeLastFromUtf8(remaining, out var scalar, out var width)
                        : Rune.DecodeFromUtf8(remaining, out scalar, out width);
                    if (status != OperationStatus.Done)
                        throw new InvalidOperationException("The prepared UTF-8 literal is invalid during emission.");
                    EmitLiteral(scalar, foldCase);
                    remaining = rightToLeft ? remaining[..^width] : remaining[width..];
                }
                return;
            }

            var text = source is Utf8TreeNode node ? node.LiteralText.Span : ((string)source).AsSpan();
            while (!text.IsEmpty)
            {
                Budget.Checkpoint();
                var value = rightToLeft ? text[^1] : text[0];
                var width = 1;
                if (!char.IsSurrogate(value)) EmitLiteral(value, foldCase);
                else if ((rightToLeft ? Rune.DecodeLastFromUtf16(text, out var scalar, out var consumed)
                    : Rune.DecodeFromUtf16(text, out scalar, out consumed)) == OperationStatus.Done)
                {
                    EmitLiteral(scalar, foldCase);
                    width = consumed;
                }
                else Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
                text = rightToLeft ? text[..^width] : text[width..];
            }
        }

        // Eligibility bounds recursion and admits only forward ordinary
        // sequences, choices, captures, small repeats and single-atom assertions.
        internal bool EmitOwnedNode(Utf8TreeNode node, Utf8CaptureCatalog catalog, Utf8ConstructionArena arena,
            int depth, ref Utf8OwnedFindOptimizations.ByteFacts byteFacts,
            ref Utf8OwnedRequiredLiterals.LeafSelection requiredLiteral, bool observeRequired,
            out Utf8OwnedFindOptimizations.ByteWidth nodeWidth, out bool empty)
        {
            var measureWidth = byteFacts.Enabled;
            nodeWidth = default;
            if (measureWidth) byteFacts.Enter(node, depth);
            var kind = node.Kind;
            var childCount = node.ChildCount;
            if (childCount == 0 || kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop or
                Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround)
            {
                if (node is { Kind: Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop, M: 0, N: 1, ChildCount: 1 })
                {
                    empty = true;
                    if (!EmitOwnedOptional(node, catalog, arena, depth, measureWidth, out nodeWidth)) return false;
                }
                else if (node is { Kind: Utf8TreeNodeKind.Loop, M: 2 or 3, ChildCount: 1 } && node.M == node.N &&
                    TryMeasureFixedOwnedBody(node, out var repeatBody, out var upper))
                {
                    empty = false;
                    if (!EmitFixedOwnedBody(node, repeatBody, upper, catalog, arena, depth, measureWidth, out nodeWidth))
                        return false;
                }
                else if (!EmitOwnedTerm(node, catalog, arena, measureWidth, out nodeWidth, out empty)) return false;
                if (measureWidth) byteFacts.Observe(node, depth, nodeWidth);
                return true;
            }

            var width = new Utf8OwnedFindOptimizations.WidthAccumulator(kind);
            var alternate = kind == Utf8TreeNodeKind.Alternate;
            // Finalized sequences and choices keep their exact child array.
            var children = node.Children as Utf8TreeNode[];
            HasAlternation |= alternate;
            empty = !alternate;
            var jump = 0;
            Budget.EnterDepth();
            try
            {
                var slot = -1;
                if (kind == Utf8TreeNodeKind.Capture)
                {
                    slot = catalog.OrdinalFromNumber(node.M) - 1;
                    if (slot < 0) return false;
                    EmitCaptureStart(slot, 0);
                }
                for (var index = 0; index < childCount; index++)
                {
                    Budget.Checkpoint();
                    var child = children is not null ? children[index] : node.Child(index);
                    var fork = StartBranch(alternate && index + 1 < childCount);
                    // These children have the same required leaves as their
                    // parent sees. Score them in this traversal's original order.
                    var observeChildren = observeRequired && child.Kind is (Utf8TreeNodeKind.Capture or
                        Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Concatenate) && child.ChildCount != 0;
                    Utf8OwnedFindOptimizations.ByteWidth childWidth;
                    bool childEmpty;
                    if (child.Children is null)
                    {
                        // A leaf emits within this frame. Its byte facts still
                        // occupy the same position in the traversal.
                        if (measureWidth) byteFacts.Enter(child, depth + 1);
                        if (!EmitOwnedTerm(child, catalog, arena, measureWidth, out childWidth, out childEmpty)) return false;
                        if (measureWidth) byteFacts.Observe(child, depth + 1, childWidth);
                    }
                    else if (!EmitOwnedNode(child, catalog, arena, depth + 1, ref byteFacts, ref requiredLiteral, observeChildren,
                        out childWidth, out childEmpty))
                        return false;
                    CloseBranch(fork, ref jump);
                    empty = alternate ? empty || childEmpty : empty && childEmpty;
                    if (measureWidth)
                    {
                        width.AddChild(kind, index + 1, childWidth);
                        if (observeRequired)
                        {
                            if (depth == 0) requiredLiteral.ObserveText(child);
                            if (!observeChildren) requiredLiteral.Observe(child, childWidth, Budget);
                        }
                    }
                }
                FinishAlternation(jump);
                if (slot >= 0) EmitCaptureEnd(slot, 0);
            }
            finally { Budget.LeaveDepth(); }
            if (measureWidth)
            {
                nodeWidth = width.Complete(node);
                byteFacts.Observe(node, depth, nodeWidth);
            }
            return true;
        }

        private int StartBranch(bool hasNext)
        {
            if (!hasNext) return -1;
            var fork = Count;
            Emit(new(Utf8SliceInstructionKind.Fork, 0, 0, 0, 0));
            return fork;
        }

        private int StartOptionalBranch(bool lazy)
        {
            var fork = StartBranch(hasNext: true);
            if (!lazy) return fork;
            var skip = Count;
            Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
            Patch(fork, Count);
            return skip;
        }

        private void CloseBranch(int fork, ref int jump)
        {
            if (fork < 0) return;
            // Unpublished jumps link back to earlier exits. A one-based
            // index gives each branch list a zero sentinel.
            var exit = Count + 1;
            Emit(new(Utf8SliceInstructionKind.Jump, jump, 0, 0, 0));
            jump = exit;
            Patch(fork, Count);
        }

        private void FinishAlternation(int jump)
        {
            while (jump != 0)
            {
                Budget.Checkpoint();
                var exit = jump - 1;
                jump = this[exit].A;
                Patch(exit, Count);
            }
        }

        private bool EmitOwnedTerm(Utf8TreeNode term, Utf8CaptureCatalog catalog, Utf8ConstructionArena arena,
            bool measureWidth, out Utf8OwnedFindOptimizations.ByteWidth width, out bool canMatchEmpty)
        {
            width = default;
            canMatchEmpty = false;
            if (term.Kind == Utf8TreeNodeKind.Multi)
            {
                var source = (object?)term.LiteralUtf8 ?? (term.IsSourceAsciiLiteral ? term : term.Str);
                const int probe = Utf8OwnedTreeSliceLowerer.MaxAsciiLiteralProbe;
                var count = source switch
                {
                    byte[] { Length: <= probe } bytes when Ascii.IsValid(bytes) => bytes.Length,
                    string { Length: <= probe } text when Ascii.IsValid(text) => text.Length,
                    Utf8TreeNode => term.N,
                    _ => -1,
                };
                if (count >= 0)
                {
                    Budget.Checkpoint();
                    if (!term.MatchCaseInsensitive && !term.IsCompactFoldedUtf8Run)
                    {
                        if (measureWidth) width = new(count, count);
                        EmitUnfoldedAsciiRun(source!, count);
                    }
                    else
                    {
                        if (measureWidth) width = Utf8OwnedFindOptimizations.MeasureAtomWidth(term);
                        EmitLiteralRun(source!, count, term.MatchCaseInsensitive, false, term.IsCompactFoldedUtf8Run);
                    }
                    canMatchEmpty = count == 0;
                    return true;
                }
            }

            if (term is { Kind: Utf8TreeNodeKind.Set or Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy,
                    ScalarClass: { } scalar })
            {
                var canonical = scalar.CanonicalPositiveShorthand;
                if (canonical != Utf8ScalarAsciiProjector.Shorthand.None)
                {
                    // The shared positive shorthand already has the class
                    // bounds used by the byte-width analysis.
                    Budget.Checkpoint();
                    var shorthand = Utf8OwnedTreeSliceLowerer.GetCanonicalUnicodeShorthand(canonical, term.MatchCaseInsensitive);
                    if (term.Kind == Utf8TreeNodeKind.Set)
                    {
                        if (measureWidth) width = new(1, 4);
                        return EmitBoundedNode(shorthand);
                    }
                    if (measureWidth) width = Utf8OwnedFindOptimizations.Repeat(new(1, 4), term.M, term.N);
                    canMatchEmpty = term.M == 0;
                    return EmitOwnedCounterRepeat(term, shorthand);
                }

                var data = scalar.Data;
                if (!term.MatchCaseInsensitive && data is [0 or 1, > 0, 0, .., <= 128] &&
                    data is not [1, 2, 0, '\n', '\n' + 1] && // Preserve the dot opcode.
                    PrepareOwnedAsciiMask(scalar, arena, out var range) is { } mask)
                {
                    // A negated range-only mask also admits wider scalars.
                    var negated = data[0] != 0;
                    var atomWidth = new Utf8OwnedFindOptimizations.ByteWidth(1, negated ? 4 : 1);
                    if (term.Kind == Utf8TreeNodeKind.Set)
                    {
                        if (measureWidth) width = atomWidth;
                        EmitBoundedAsciiSet(mask, negated, range);
                        return true;
                    }
                    if (measureWidth) width = Utf8OwnedFindOptimizations.Repeat(atomWidth, term.M, term.N);
                    canMatchEmpty = term.M == 0;
                    return EmitOwnedCounterRepeat(term, null, mask, negated, range);
                }

                // A short set with a single shorthand can emit its scalar mask directly.
                if (data is [_, >= 0 and <= 16, 1 or 10, ..])
                {
                    Budget.Checkpoint();
                    var previousMask = data[1] == 0 ? null : GetLastSetMask();
                    if (Utf8OwnedTreeSliceLowerer.GetUnicodeShorthand(data,
                            term.MatchCaseInsensitive, arena, previousMask, out var projectedMask) is { } shorthand)
                    {
                        if (measureWidth) width = Utf8OwnedFindOptimizations.MeasureAtomWidth(term);
                        if (term.Kind == Utf8TreeNodeKind.Set) return EmitBoundedNode(shorthand, projectedMask);
                        canMatchEmpty = term.M == 0;
                        return EmitOwnedCounterRepeat(term, shorthand, projectedMask);
                    }
                }
            }

            if (term.Kind is Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround &&
                TryEmitSharedSpaceAssertion(term))
            {
                if (measureWidth) width = new(0, 0);
                canMatchEmpty = true;
                return true;
            }

            var measureSubtree = measureWidth && term.ChildCount != 0;
            // Streamed shape admission has already rejected compound kinds
            // here. Their width accumulators belong to the child walk.
            if (measureWidth && !measureSubtree)
                width = Utf8OwnedFindOptimizations.MeasureAtomWidth(term);
            if (term.Kind == Utf8TreeNodeKind.One)
            {
                EmitLiteral(term.Ch, term.MatchCaseInsensitive);
                return true;
            }
            if (term.Kind is Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary or
                Utf8TreeNodeKind.ECMABoundary or Utf8TreeNodeKind.NonECMABoundary)
            {
                // A boundary writes one instruction without a nested emission frame.
                var positive = term.Kind is Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.ECMABoundary;
                var wordKind = term.Kind is Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary
                    ? Utf8SliceWordKind.Unicode : Utf8SliceWordKind.Ecma;
                EmitOwnedBoundary(positive, wordKind);
                canMatchEmpty = true;
                return !Failed;
            }
            if (Utf8OwnedTreeSliceLowerer.GetAnchor(term.Kind) is { } anchor)
            {
                Budget.Checkpoint();
                EmitAnchor(anchor.Kind, anchor.Multiline);
                canMatchEmpty = true;
                return !Failed;
            }
            if (term.Kind == Utf8TreeNodeKind.Backreference &&
                catalog.OrdinalFromNumber(term.M) is > 0 and var ordinal && ordinal <= GroupCount)
            {
                Budget.Checkpoint();
                var allowUnmatched = (term.Options & RegexOptions.ECMAScript) != 0;
                EmitOwnedBackreference(ordinal - 1, term.MatchCaseInsensitive, allowUnmatched);
                canMatchEmpty = true;
                return !Failed;
            }

            var hasBalancing = false;
            var hasCaptureWritingLazyRange = false;
            // A repeat is one prefix atom. Only its total width escapes the
            // staged subtree, which keeps its own conversion depth.
            var subtreeFacts = measureSubtree ? new Utf8OwnedFindOptimizations.ByteFacts(selectFixedLiteral: false) : default;
            var atomRepeat = term.Kind is Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy or
                Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy;
            var node = Utf8OwnedTreeSliceLowerer.TryConvertRoot(term, catalog, arena, CaseBehavior,
                ref hasBalancing, ref hasCaptureWritingLazyRange, ref subtreeFacts, emitRepeatBodyOnly: atomRepeat);
            if (node is null) return false;
            if (atomRepeat)
            {
                canMatchEmpty = term.M == 0;
                return EmitOwnedCounterRepeat(term, node);
            }
            if (measureSubtree) width = subtreeFacts.Width;
            canMatchEmpty = node.Facts.CanMatchEmpty;
            // Tight slot limits also bound temporary buffer growth. Keep the
            // child loan in that admission order until the parent is published.
            if (node is Utf8SliceNode.LookbehindNode { ForwardScalarCount: null, Body: Utf8SliceNode.SetNode set } behind &&
                Budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity)
                return EmitInlineClassLookbehind(set, behind.Positive);
            if (node is Utf8SliceNode.LookaheadNode { Body: Utf8SliceNode.SetNode predicate } ahead &&
                !Budget.HasActiveCheckpoint)
            {
                EmitInlineClassLookahead(predicate, ahead.Positive);
                return true;
            }
            return EmitBoundedNode(node);
        }

        internal void EmitOwnedBoundary(bool positive, Utf8SliceWordKind wordKind)
        {
            Budget.Checkpoint();
            Emit(new(Utf8SliceInstructionKind.Boundary, positive ? 1 : 0, (int)wordKind, 0, 0));
        }

        private bool TryEmitSharedSpaceAssertion(Utf8TreeNode term)
        {
            // The canonical whitespace predicate already has its immutable
            // lowered mask. Both inline emitters admit the assertion and atom
            // depths. Keep the original conversion at observable checkpoints.
            if (Budget.HasActiveCheckpoint || Budget.Maximum != Utf8ConstructionScope.DefaultInstructionCapacity ||
                Budget.MaximumDepth - Budget.Depth < 2 || term.Children is not Utf8TreeNode
                {
                    Kind: Utf8TreeNodeKind.Set,
                    ScalarClass: { CanonicalPositiveShorthand: Utf8ScalarAsciiProjector.Shorthand.Whitespace },
                })
                return false;

            var positive = term.Kind == Utf8TreeNodeKind.PositiveLookaround;
            var set = Utf8OwnedTreeSliceLowerer.UnicodeSpaceSet;
            if ((term.Options & RegexOptions.RightToLeft) != 0)
                return EmitInlineClassLookbehind(set, positive);
            EmitInlineClassLookahead(set, positive);
            return true;
        }

        private void EmitInlineClassLookahead(Utf8SliceNode.SetNode predicate, bool positive)
        {
            SawLookaround = true;
            Budget.EnterDepth();
            try
            {
                // The class emits exactly one instruction. Resolve the same
                // fork and continuation without staging a frame to patch them.
                var fail = Count + (positive ? 4 : 3);
                Emit(new(Utf8SliceInstructionKind.Fork, positive ? fail : fail + 1, 1,
                    Utf8SliceInstruction.InlineClassAssertion, positive ? 1 : 0));
                Budget.EnterDepth();
                try { EmitSet(predicate); }
                finally { Budget.LeaveDepth(); }
                Emit(new(Utf8SliceInstructionKind.Commit, 0, 0, 0, 0));
                if (positive) Emit(new(Utf8SliceInstructionKind.Jump, fail + 1, 0, 0, 0));
                Emit(new(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
            }
            finally { Budget.LeaveDepth(); }
        }

        private bool EmitInlineClassLookbehind(Utf8SliceNode.SetNode set, bool positive)
        {
            // The same live depths cover the assertion and its one class.
            Budget.EnterDepth();
            try
            {
                Budget.Checkpoint();
                Utf8SliceInstruction atom;
                Budget.EnterDepth();
                try
                {
                    Budget.Checkpoint();
                    CheckSetMask(set);
                    atom = CreateSetInstruction(set, AddTableEntry(ref _setMasks, set.Mask16));
                }
                finally { Budget.LeaveDepth(); }
                var width = set.Facts;
                var index = AddTableEntry(ref _assertions,
                    Utf8SliceAssertion.CreateInlineClassLookbehind(atom, width.Minimum, width.Maximum, Budget));
                SawLookaround = true;
                Emit(new(Utf8SliceInstructionKind.Lookbehind, index, positive ? 1 : 0, 0, 0));
                return true;
            }
            finally { Budget.LeaveDepth(); }
        }

        private void EmitAnchor(Utf8SliceAnchorKind kind, bool multiline)
        {
            Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Anchor, (int)kind, multiline ? 1 : 0, 0, 0));
            if (kind == Utf8SliceAnchorKind.Contiguous) SawContiguousAnchor = true;
        }

        private bool EmitOwnedOptional(Utf8TreeNode term, Utf8CaptureCatalog catalog, Utf8ConstructionArena arena,
            int depth, bool measureWidth, out Utf8OwnedFindOptimizations.ByteWidth nodeWidth)
        {
            var body = term.Child(0);
            if (body.Kind == Utf8TreeNodeKind.Group) body = body.Child(0);
            // A skipped branch contributes no fixed prefix or required leaf.
            var facts = measureWidth ? new Utf8OwnedFindOptimizations.ByteFacts(selectFixedLiteral: false) : default;
            nodeWidth = default;
            Budget.EnterDepth();
            try
            {
                Budget.Checkpoint();
                var exit = StartOptionalBranch(term.Kind == Utf8TreeNodeKind.Lazyloop);
                var requiredLiteral = default(Utf8OwnedRequiredLiterals.LeafSelection);
                if (!EmitOwnedNode(body, catalog, arena, depth + 1, ref facts, ref requiredLiteral, false, out var bodyWidth, out _))
                    return false;
                Budget.Checkpoint();
                Patch(exit, Count);
                if (measureWidth)
                {
                    var width = new Utf8OwnedFindOptimizations.WidthAccumulator(term.Kind);
                    width.AddChild(term.Kind, 1, bodyWidth);
                    nodeWidth = width.Complete(term);
                }
                return true;
            }
            finally { Budget.LeaveDepth(); }
        }

        private bool EmitOwnedCounterRepeat(Utf8TreeNode term, Utf8SliceNode? atom, byte[]? mask = null, bool negatedMask = false,
            int asciiRange = 0)
            => EmitOwnedCounterRepeat(term.M, term.IsUnboundedRepeat ? long.MaxValue : term.N,
                term.Kind is Utf8TreeNodeKind.Onelazy or Utf8TreeNodeKind.Setlazy, atom, mask, negatedMask, asciiRange);

        internal bool EmitOwnedCounterRepeat(int minimum, long maximum, bool lazy, Utf8SliceNode? atom, byte[]? mask = null,
            bool negatedMask = false, int asciiRange = 0)
        {
            // These atom bodies have no captures and cannot match empty.
            // Keep the repeat and its body at their original live depths.
            Budget.EnterDepth();
            try
            {
                Budget.Checkpoint();
                ValidateRepeatBounds(minimum, maximum);
                var mark = BeginCounterRepeat(out var counter);
                if (atom is null) EmitBoundedAsciiSet(mask!, negatedMask, asciiRange);
                else if (!EmitBoundedNode(atom, mask)) return false;
                Budget.Checkpoint();
                var kind = lazy ? Utf8SliceInstructionKind.RepeatLazy : Utf8SliceInstructionKind.RepeatGreedy;
                FinishCounterRepeat(mark, counter, minimum, maximum, kind, 0, false);
                return true;
            }
            finally { Budget.LeaveDepth(); }
        }

        private bool TryMeasureFixedOwnedBody(Utf8TreeNode repeat, out Utf8TreeNode body, out int upper)
        {
            body = repeat.Child(0);
            if (body.Kind == Utf8TreeNodeKind.Group) body = body.Child(0);
            var sequence = body;
            upper = 0;
            var work = 1; // The concatenation itself is visited by the unroll proof.
            if (body is { Kind: Utf8TreeNodeKind.Capture, M: > 0, N: < 0, ChildCount: 1 })
            {
                sequence = body.Child(0);
                upper = 2;
                work += 2;
            }
            if (sequence is not { Kind: Utf8TreeNodeKind.Concatenate, ChildCount: >= 2 and <= 8 }) return false;

            var classCount = 0;
            var consuming = false;
            for (var index = 0; index < sequence.ChildCount; index++)
            {
                Budget.Checkpoint();
                var leaf = sequence.Child(index);
                var count = 1;
                switch (leaf.Kind)
                {
                    case Utf8TreeNodeKind.Multi when !leaf.IsCompactFoldedUtf8Run:
                        count = leaf.LiteralUtf8?.Length ?? leaf.LiteralText.Length;
                        if (count is <= 0 or > 32) return false;
                        // Code units bound the number of emitted scalar instructions.
                        work++;
                        consuming = true;
                        break;
                    case Utf8TreeNodeKind.One:
                        consuming = true;
                        break;
                    case Utf8TreeNodeKind.Set:
                        if (++classCount > 1) return false;
                        consuming = true;
                        break;
                    case Utf8TreeNodeKind.Setloop:
                    case Utf8TreeNodeKind.Setlazy:
                        if (++classCount > 1) return false;
                        goto case Utf8TreeNodeKind.Oneloop;
                    case Utf8TreeNodeKind.Oneloop:
                    case Utf8TreeNodeKind.Onelazy:
                        if (leaf.IsUnboundedRepeat || !IsSmallAtomRepeat(leaf.M, leaf.N, fixedOuter: true)) return false;
                        consuming |= leaf.M > 0;
                        count = 4;
                        break;
                    default:
                        return false;
                }
                upper += count;
                work += count;
                if (work > 32) return false;
            }
            // Copies can reuse the class payload. Scalar and capture operands
            // also stay fixed.
            return consuming;
        }

        private bool EmitFixedOwnedBody(Utf8TreeNode repeat, Utf8TreeNode body, int upper, Utf8CaptureCatalog catalog,
            Utf8ConstructionArena arena, int depth, bool measureWidth, out Utf8OwnedFindOptimizations.ByteWidth nodeWidth)
        {
            var facts = measureWidth ? new Utf8OwnedFindOptimizations.ByteFacts(selectFixedLiteral: false) : default;
            nodeWidth = default;
            Budget.EnterDepth();
            try
            {
                ReserveSmallUnroll(repeat.M, upper);
                var start = Count;
                var firstCounter = RepeatCount;
                Budget.Checkpoint();
                var requiredLiteral = default(Utf8OwnedRequiredLiterals.LeafSelection);
                if (!EmitOwnedNode(body, catalog, arena, depth + 1, ref facts, ref requiredLiteral, false, out var bodyWidth, out _))
                    return false;
                var end = Count;
                var counterCount = RepeatCount - firstCounter;
                for (var copy = 1; copy < repeat.M; copy++)
                {
                    var offset = Count - start;
                    var counterOffset = RepeatCount - firstCounter;
                    for (var index = start; index < end; index++)
                    {
                        Budget.Checkpoint();
                        var instruction = this[index];
                        Emit(instruction.Kind switch
                        {
                            Utf8SliceInstructionKind.RepeatGreedy or Utf8SliceInstructionKind.RepeatLazy =>
                                new(instruction.Kind, instruction.A + offset, instruction.B + counterOffset, instruction.C, instruction.D),
                            Utf8SliceInstructionKind.RepeatEnd =>
                                new(instruction.Kind, instruction.A + offset, instruction.B, instruction.C, instruction.D),
                            Utf8SliceInstructionKind.RepeatExit =>
                                new(instruction.Kind, instruction.A + counterOffset, instruction.B, instruction.C, instruction.D),
                            _ => instruction,
                        });
                    }
                    RepeatCount += counterCount;
                }
                if (measureWidth)
                {
                    var width = new Utf8OwnedFindOptimizations.WidthAccumulator(repeat.Kind);
                    width.AddChild(repeat.Kind, 1, bodyWidth);
                    nodeWidth = width.Complete(repeat);
                }
                return true;
            }
            finally { Budget.LeaveDepth(); }
        }

        private bool EmitBoundedNode(Utf8SliceNode node, byte[]? projectedMask = null)
        {
            if (node is Utf8SliceNode.SetNode or Utf8SliceNode.CategorySetNode)
            {
                Budget.EnterDepth();
                try
                {
                    Budget.Checkpoint();
                    if (node is Utf8SliceNode.SetNode set) EmitSet(set, projectedMask);
                    else EmitCategorySet((Utf8SliceNode.CategorySetNode)node, projectedMask);
                    return !Failed;
                }
                finally { Budget.LeaveDepth(); }
            }

            var frame = new EmissionFrame(node, false, false, this, null);
            Budget.EnterDepth();
            try
            {
                while (true)
                {
                    Budget.Checkpoint();
                    if (!Advance(ref frame, out var request)) return !Failed;
                    // Shape admission bounds recursion and assertion bodies.
                    if (request.Program)
                    {
                        if (!EmitBoundedAssertionBody(request)) return false;
                    }
                    else if (!EmitBoundedNode(request.Node)) return false;
                }
            }
            finally
            {
                frame.Scratch?.Dispose();
                Budget.LeaveDepth();
            }
        }

        private bool EmitBoundedAssertionBody(EmissionRequest request)
        {
            // These streamed leaves need only their atom and Accept. Keep
            // incremental admission when the exact body cannot be reserved.
            if (request.Node is Utf8SliceNode.SetNode or Utf8SliceNode.LiteralNode &&
                GroupNames is { } names && !NonBacktracking && !Budget.HasMemoryAllowance &&
                Budget.Depth < Budget.MaximumDepth && Budget.Maximum - Budget.Reserved >= 2 &&
                Budget.AvailableArrayCapacity<Utf8SliceInstruction>() >= 2)
            {
                LastSubprogram = CreateSingleAtomBody(request.Node, names, request.RightToLeft);
                return true;
            }

            var body = new Lowering(GroupNames, MaintainBalance, MatchCaseInsensitive, request.RightToLeft,
                CaseBehavior, NonBacktracking, Budget) { CaptureCatalog = CaptureCatalog };
            try
            {
                if (!body.EmitBoundedNode(request.Node)) return false;
                LastSubprogram = FinishLowering(body, request.Node.Facts.CanMatchEmpty, isRoot: false,
                    usesInterpretedLazyLoopSemantics: false, usesLiteralClassBracketSyntax: false,
                    prepareUnbranchedSearch: false, proofCompilation: default);
                return true;
            }
            finally { body.ReleaseConstructionStorage(); }
        }

        private Utf8SliceProgram CreateSingleAtomBody(Utf8SliceNode node, string[] groupNames, bool rightToLeft)
        {
            var instructions = Budget.AllocateArray<Utf8SliceInstruction>(2, instructions: true);
            var set = node as Utf8SliceNode.SetNode;
            try
            {
                Budget.Checkpoint();
                Budget.EnterDepth();
                try
                {
                    Budget.Checkpoint();
                    if (set is not null)
                    {
                        CheckSetMask(set);
                        instructions[0] = CreateSetInstruction(set, 0);
                    }
                    else
                    {
                        var literal = (Utf8SliceNode.LiteralNode)node;
                        instructions[0] = CreateLiteralInstruction(literal.Value, literal.FoldCase);
                    }
                }
                finally { Budget.LeaveDepth(); }
                instructions[1] = new(Utf8SliceInstructionKind.Accept, 0, 0, 0, 0);
            }
            catch { Budget.ReleaseArray(instructions, instructions: true); throw; }

            Budget.Checkpoint();
            return Utf8SliceProgram.Create(Budget, instructions,
                set is null ? [] : PublishSingleEntry(set.Mask16), [], repeatCount: 0,
                groupCount: groupNames.Length - 1, assertions: [], groupNames, hasBalancing: MaintainBalance,
                ignoreCase: MatchCaseInsensitive, hasContiguousAnchor: false, hasConditionalTest: false,
                rightToLeft, sawLookaround: false, node.Facts.CanMatchEmpty, CaptureCatalog,
                usesInterpretedLazyLoopSemantics: false, usesLiteralClassBracketSyntax: false, CaseBehavior,
                isNonBacktracking: false, nonBacktrackingCaptureOpeningCount: 0, nonBacktrackingEpsilonOrder: [],
                nonBacktrackingEpsilonAncestors: [], backreferenceLowerings: [], isRoot: false);
        }

        private void EmitUnfoldedAsciiRun(object source, int count)
        {
            // Only the forward, ordinary emitter reaches this checked ASCII
            // run. There is no parallel NonBacktracking scope vector to fill.
            if (source is not byte[] utf8)
            {
                var text = source is Utf8TreeNode node ? node.LiteralText.Span : ((string)source).AsSpan();
                EmitUnfoldedAsciiRun(text[..count]);
                return;
            }

            var destination = AppendSpan(count);
            const int checkpointInterval = 64;
            for (var index = 0; index < destination.Length; index++)
            {
                if (index % checkpointInterval == 0) Budget.Checkpoint();
                destination[index] = new(Utf8SliceInstructionKind.Literal, utf8[index], 0, 0, 0);
            }
        }

        internal void EmitUnfoldedAsciiRun(ReadOnlySpan<char> text)
        {
            var destination = AppendSpan(text.Length);
            const int checkpointInterval = 64;
            for (var index = 0; index < destination.Length; index++)
            {
                if (index % checkpointInterval == 0) Budget.Checkpoint();
                destination[index] = new(Utf8SliceInstructionKind.Literal, text[index], 0, 0, 0);
            }
        }

        internal bool Advance(ref EmissionFrame frame, out EmissionRequest request)
        {
            request = default;
            var node = frame.Root;
            if (frame.LookaheadPositive is bool positive)
                return EmitLookahead(node, positive, ref frame, out request);
            switch (node)
            {
                case Utf8SliceNode.EmptyNode:
                    break;
                case Utf8SliceNode.FailNode:
                    Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
                    break;
                case Utf8SliceNode.LiteralNode literal:
                    EmitLiteral(literal.Value, literal.FoldCase);
                    break;
                case Utf8SliceNode.LiteralRunNode run:
                    EmitLiteralRun(run.Source, run.ScalarCount, run.FoldCase, run.RightToLeft, run.UseInvariantAsciiSets);
                    break;
                case Utf8SliceNode.SetNode set:
                    EmitSet(set);
                    break;
                case Utf8SliceNode.ConcatNode concat:
                    while (frame.Index < concat.Children.Length)
                    {
                        var child = GetConcatChild(concat.Children, frame.Index++);
                        if (child is Utf8SliceNode.LiteralNode concatenatedLiteral)
                        {
                            // A literal emits one instruction without suspending this frame.
                            Budget.Checkpoint();
                            EmitLiteral(concatenatedLiteral.Value, concatenatedLiteral.FoldCase);
                            continue;
                        }
                        request = new(child, false, MirrorExecute);
                        return true;
                    }
                    break;
                case Utf8SliceNode.AlternationNode { Branches:
                    [Utf8SliceNode.LiteralNode { FoldCase: false, Value: >= 0 and < 128 } firstByte,
                     Utf8SliceNode.LiteralNode { FoldCase: false, Value: >= 0 and < 128 } secondByte] }:
                    // Both alternatives consume one byte and share a continuation.
                    var choiceMask = Budget.AllocateArray<byte>(16, false);
                    choiceMask[firstByte.Value >> 3] |= (byte)(1 << (firstByte.Value & 7));
                    choiceMask[secondByte.Value >> 3] |= (byte)(1 << (secondByte.Value & 7));
                    var choiceIndex = AddTableEntry(ref _setMasks, choiceMask);
                    Emit(new(Utf8SliceInstructionKind.Set, choiceIndex, 0, 0, GetAsciiRange(choiceMask), isLiteralChoice: true));
                    break;
                case Utf8SliceNode.AlternationNode alternate:
                    if (alternate.Branches.Length == 0)
                        throw new ArgumentException("Slice alternations need at least one branch.", nameof(node));
                    if (frame.Stage == 0)
                    {
                        HasAlternation |= alternate.Branches.Length > 1;
                        frame.Stage = 1;
                    }
                    while (frame.Index < alternate.Branches.Length)
                    {
                        Budget.Checkpoint();
                        if (frame.Stage == 1)
                        {
                            frame.Mark = StartBranch(frame.Index + 1 < alternate.Branches.Length);
                            frame.Stage = 2;
                            request = new(alternate.Branches[frame.Index], false, MirrorExecute);
                            return true;
                        }
                        CloseBranch(frame.Mark, ref frame.Jump);
                        frame.Index++;
                        frame.Stage = 1;
                    }
                    FinishAlternation(frame.Jump);
                    break;
                case Utf8SliceNode.RepeatNode repeat:
                    ValidateRepeatBounds(repeat.Minimum, repeat.Maximum);
                    if (NonBacktracking)
                    {
                        if (frame.Stage == 0)
                        {
                            frame.Minimum = repeat.Minimum;
                            frame.Maximum = repeat.Maximum;
                            if (repeat.Body.Facts.IsZeroWidth)
                            {
                                // Only the final zero-width completion is exposed.
                                // Keep predicates/preference without expanding a bound.
                                frame.Minimum = frame.Minimum == 0 ? 0 : 1;
                                frame.Maximum = frame.Maximum == 0 ? 0 : 1;
                            }
                            else
                            {
                                var copies = frame.Maximum == long.MaxValue ? frame.Minimum : frame.Maximum;
                                Budget.CheckReplacementMinimum((ulong)Capacity, (ulong)Count + (ulong)copies);
                            }
                            frame.Stage = 1;
                        }
                        if (Failed) return false;
                        if (frame.Stage == 5)
                        {
                            CompleteNullableNonBacktrackingIteration(ref frame, -1);
                            frame.Stage = 1;
                        }
                        if (frame.Stage == 1)
                        {
                            if (frame.Index < frame.Minimum)
                            {
                                frame.Index++;
                                // Earlier required copies must still reach the
                                // minimum. Once it is met, an empty completion
                                // exits rather than starting optional copies.
                                if (frame.Index == frame.Minimum && frame.Minimum < frame.Maximum &&
                                    repeat.Body.Facts is { CanMatchEmpty: true, IsZeroWidth: false })
                                {
                                    frame.ParentScope = NonBacktrackingScope;
                                    NonBacktrackingScope = new(frame.ParentScope);
                                    frame.Stage = 5;
                                }
                                request = new(repeat.Body, false, false);
                                return true;
                            }
                            frame.Stage = 2;
                        }
                        if (frame.Stage == 3)
                        {
                            if (frame.NullableLoop)
                                CompleteNullableNonBacktrackingIteration(ref frame,
                                    frame.Maximum == long.MaxValue ? frame.Mark : -1);
                            if (frame.Maximum == long.MaxValue)
                            {
                                if (!frame.NullableLoop)
                                    Emit(new(Utf8SliceInstructionKind.Jump, frame.Mark, 0, 0, 0));
                                NonBacktrackingScope = frame.ParentScope;
                                Patch(frame.Mark, Count);
                                frame.Stage = 4;
                            }
                            else
                            {
                                var exits = frame.Scratch ?? throw new InvalidOperationException("Missing repeat exits.");
                                exits.Add(frame.Mark);
                                frame.Stage = 2;
                            }
                        }
                        if (frame.Stage == 2 && frame.Index < frame.Maximum)
                        {
                            frame.Scratch ??= Utf8ConstructionBuffer<int>.Create(Budget);
                            frame.Mark = Count;
                            Emit(new(Utf8SliceInstructionKind.Fork, 0, repeat.Lazy ? 1 : 0, 0, 0));
                            frame.ParentScope = NonBacktrackingScope;
                            frame.NullableLoop = repeat.Body.Facts is { CanMatchEmpty: true, IsZeroWidth: false };
                            if (frame.NullableLoop)
                            {
                                NonBacktrackingScope = new(frame.ParentScope);
                                HasNullableNonBacktrackingLoop = true;
                            }
                            frame.Index++;
                            frame.Stage = 3;
                            request = new(repeat.Body, false, false);
                            return true;
                        }
                        if (frame.Scratch is { } remainingExits)
                            foreach (var exit in remainingExits) { Budget.Checkpoint(); Patch(exit, Count); }
                        break;
                    }
                    if (frame.Stage == 0 && !MirrorExecute && repeat.Minimum is 2 or 3 && repeat.Minimum == repeat.Maximum)
                    {
                        // Re-emit small consuming bodies without the repeat journal.
                        // Bound both the proof and emitted copies. Each copy still
                        // uses the ordinary work and instruction-buffer admission.
                        var remaining = 32;
                        var candidateBody = repeat.Body;
                        if (candidateBody is Utf8SliceNode.CaptureNode capture)
                        {
                            // Each copy opens and closes the same capture slot.
                            remaining -= 2;
                            candidateBody = capture.Body;
                        }
                        if (candidateBody is Utf8SliceNode.ConcatNode or Utf8SliceNode.AlternationNode or Utf8SliceNode.LiteralRunNode &&
                            !candidateBody.Facts.CanMatchEmpty && IsSmallPureBody(candidateBody, ref remaining, fixedOuter: true))
                        {
                            frame.Stage = 2;
                            ReserveSmallUnroll((int)repeat.Minimum, 32 - remaining);
                        }
                    }
                    if (frame.Stage == 2)
                    {
                        if (frame.Index == repeat.Minimum) break;
                        frame.Index++;
                        request = new(repeat.Body, false, false);
                        return true;
                    }
                    if (frame.Stage == 0 && !MirrorExecute && repeat is { Minimum: 0 or 1, Maximum: long.MaxValue, Lazy: false })
                    {
                        var remaining = 32;
                        var candidateBody = repeat.Body;
                        if (candidateBody is Utf8SliceNode.CaptureNode capture)
                        {
                            remaining -= 2;
                            candidateBody = capture.Body;
                        }
                        if (repeat.Minimum == 1 && GetDelimitedAsciiRunByte(repeat.Body) >= 0 ||
                            candidateBody is Utf8SliceNode.AlternationNode && candidateBody.Facts.Minimum > 0 &&
                            IsSmallPureBody(candidateBody, ref remaining))
                        {
                            if (repeat.Minimum == 0)
                            {
                                frame.Jump = Count;
                                Emit(new(Utf8SliceInstructionKind.Fork, 0, 0, 0, 0));
                            }
                            frame.Mark = Count;
                            frame.Stage = 3;
                            request = new(repeat.Body, false, false);
                            return true;
                        }
                    }
                    if (frame.Stage == 3)
                    {
                        // Each completed body has already advanced the input.
                        // A plain fork preserves greedy exits and capture undo.
                        Emit(new(Utf8SliceInstructionKind.Fork, Count + 2, 0, 0, 0));
                        // Jump.B carries the required delimiter plus one, or zero
                        // for a loop without a proved delimiter.
                        var delimiter = GetDelimitedAsciiRunByte(repeat.Body);
                        HasCounterlessAlternationLoop |= delimiter < 0;
                        Emit(new(Utf8SliceInstructionKind.Jump, frame.Mark, delimiter + 1, 0, 0));
                        if (repeat.Minimum == 0) Patch(frame.Jump, Count);
                        break;
                    }
                    // Zero or one iteration needs a branch, not a counter or
                    // rollback journal. Preserve single-atom repeats for the
                    // existing no-rewind/terminal kernels; compound bodies keep
                    // ordinary captures/assertions, including nullable completions.
                    if (repeat.Minimum == 0 && repeat.Maximum == 1 && repeat.Body is not
                        (Utf8SliceNode.LiteralNode or Utf8SliceNode.DotNode or Utf8SliceNode.SetNode or
                         Utf8SliceNode.ShorthandNode or Utf8SliceNode.CategorySetNode))
                    {
                        if (frame.Stage == 0)
                        {
                            frame.Mark = StartOptionalBranch(repeat.Lazy);
                            frame.Stage = 1;
                            request = new(repeat.Body, false, MirrorExecute);
                            return true;
                        }
                        Patch(frame.Mark, Count);
                        break;
                    }
                    if (frame.Stage == 0)
                    {
                        frame.Mark = BeginCounterRepeat(out frame.Index);
                        frame.Stage = 1;
                        request = new(repeat.Body, false, MirrorExecute);
                        return true;
                    }
                    var stopBytes = FindGuardedRepeatStopBytes(repeat, frame.Mark);
                    var orderedBodyConsumes = repeat is { Maximum: long.MaxValue, Minimum: <= 1 } &&
                        Count < 64 && Count - frame.Mark > 2 &&
                        repeat.Body.Facts.Minimum > 0;
                    var repeatKind = repeat.Lazy ? Utf8SliceInstructionKind.RepeatLazy : Utf8SliceInstructionKind.RepeatGreedy;
                    if (repeat.GuardEmptyAfterMinimum && repeat.Minimum > 0 && repeat.Minimum < repeat.Maximum &&
                        repeat.Body.Facts.CanMatchEmpty)
                        repeatKind = repeat.Lazy ? Utf8SliceInstructionKind.RepeatLazyAfterMinimum : Utf8SliceInstructionKind.RepeatGreedyAfterMinimum;
                    FinishCounterRepeat(frame.Mark, frame.Index, repeat.Minimum, repeat.Maximum, repeatKind, stopBytes, orderedBodyConsumes);
                    break;
                case Utf8SliceNode.DotNode dot:
                    Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Dot, dot.MatchNewline ? 1 : 0, 0, 0, 0));
                    break;
                case Utf8SliceNode.AnchorNode anchor:
                    EmitAnchor(anchor.Anchor, anchor.MatchMultiline);
                    break;
                case Utf8SliceNode.BoundaryNode boundary:
                    var wordTable = 0;
                    if (boundary.NonAsciiWordPredicate is { } wordPredicate)
                    {
                        // Borrow the existing category-table pool, with one-based
                        // operand C; zero preserves the builtin boundary encoding.
                        var members = Budget.AllocateArray<Utf8SliceNode.CategorySetMember>(1, false);
                        members[0] = new Utf8SliceNode.CategorySetMember(
                            Utf8SliceCategoryTable.ForScalarPredicate(wordPredicate), false);
                        wordTable = AddTableEntry(ref _categorySetMembers, members) + 1;
                    }
                    Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Boundary, boundary.IsWordBoundary ? 1 : 0,
                        (int)boundary.WordKind, wordTable, 0));
                    break;
                case Utf8SliceNode.ShorthandNode shorthand:
                    Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Shorthand, (int)shorthand.Shorthand, 0, 0, 0));
                    break;
                case Utf8SliceNode.CategorySetNode categorySet:
                    EmitCategorySet(categorySet);
                    break;
                case Utf8SliceNode.BackrefNode backref:
                    if (backref.Slot < 0 || backref.Slot >= GroupCount)
                    {
                        throw new ArgumentOutOfRangeException(nameof(node), "Slice backreferences require a defined group.");
                    }

                    var loweringIndex = 0;
                    if (backref.LowerScalar is { } lowerScalar)
                    {
                        var lowerings = BackreferenceLowerings ??= new(Budget);
                        var index = lowerings.IndexOf(lowerScalar);
                        if (index < 0) { index = lowerings.Count; lowerings.Add(lowerScalar); }
                        loweringIndex = index + 1;
                    }
                    Emit(new Utf8SliceInstruction(Utf8SliceInstructionKind.Backref, backref.Slot, backref.FoldCase ? 1 : 0, backref.AllowUnmatched ? 1 : 0, loweringIndex));
                    break;
                case Utf8SliceNode.BalanceNode balance:
                    if (balance.PopSlot < 0 || balance.CaptureSlot < -1)
                        throw new ArgumentOutOfRangeException(nameof(node), "Slice balance slots start at zero.");
                    if (frame.Stage == 0)
                    {
                        GroupCount = Math.Max(GroupCount, Math.Max(balance.PopSlot + 1, balance.CaptureSlot + 1));
                        if (balance.CaptureSlot >= 0) Emit(new(Utf8SliceInstructionKind.BalanceStart, balance.PopSlot, balance.CaptureSlot, 0, 0));
                        frame.Stage = 1;
                        request = new(balance.Body, false, MirrorExecute);
                        return true;
                    }
                    Emit(new(Utf8SliceInstructionKind.BalancePop, balance.PopSlot, balance.CaptureSlot, 0, 0));
                    break;
                case Utf8SliceNode.AtomicNode atomic:
                    if (frame.Stage == 0)
                    {
                        frame.Mark = Count;
                        Emit(new(Utf8SliceInstructionKind.Fork, 0, 2, 0, 0));
                        frame.Stage = 1;
                        request = new(atomic.Body, false, MirrorExecute);
                        return true;
                    }
                    Emit(new(Utf8SliceInstructionKind.AtomicCommit, 0, 0, 0, 0));
                    var atomicJump = Count;
                    Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
                    var atomicFail = Count;
                    Emit(new(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
                    Patch(frame.Mark, atomicFail);
                    Patch(atomicJump, Count);
                    break;
                case Utf8SliceNode.ConditionalNode conditional:
                    if (conditional.TestBody is { } testBody)
                    {
                        // Emit the two guarded branches directly, borrowing the
                        // test/body nodes. The former synthetic alternation,
                        // lookahead nodes and branch arrays are unnecessary.
                        HasConditionalTest = true;
                        switch (frame.Stage)
                        {
                            case 0:
                                frame.Mark = Count;
                                Emit(new(Utf8SliceInstructionKind.Fork, 0, 0, 0, 0));
                                frame.Stage = 1;
                                request = new(testBody, false, MirrorExecute, true); return true;
                            case 1:
                                frame.Stage = 2;
                                request = new(conditional.YesBody, false, MirrorExecute); return true;
                            case 2:
                                frame.Jump = Count;
                                Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
                                Patch(frame.Mark, Count);
                                frame.Stage = 3;
                                request = new(testBody, false, MirrorExecute, false); return true;
                            case 3:
                                frame.Stage = 4;
                                request = new(conditional.NoBody, false, MirrorExecute); return true;
                            default:
                                Patch(frame.Jump, Count); break;
                        }
                        break;
                    }
                    if (frame.Stage == 0)
                    {
                        frame.Mark = Count;
                        Emit(new(Utf8SliceInstructionKind.TestGroup, conditional.TestSlot, 0, 0, 0));
                        frame.Stage = 1;
                        request = new(conditional.YesBody, false, MirrorExecute); return true;
                    }
                    if (frame.Stage == 1)
                    {
                        frame.Jump = Count;
                        Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
                        this[frame.Mark] = new(Utf8SliceInstructionKind.TestGroup, conditional.TestSlot, Count, 0, 0);
                        frame.Stage = 2;
                        request = new(conditional.NoBody, false, MirrorExecute); return true;
                    }
                    Patch(frame.Jump, Count);
                    break;
                case Utf8SliceNode.LookaheadNode ahead:
                    return EmitLookahead(ahead.Body, ahead.Positive, ref frame, out request);
                case Utf8SliceNode.LookbehindNode behind:
                    SawLookaround = true;
                    if (frame.Stage == 0)
                    {
                        frame.Stage = 1;
                        request = new(behind.Body, true, !behind.ForwardScalarCount.HasValue); return true;
                    }
                    var body = LastSubprogram;
                    if (body is null) { Failed = true; return false; }
                    GroupCount = Math.Max(GroupCount, body.GroupCount);
                    var width = behind.Body.Facts;
                    var assertionIndex = AddTableEntry(ref _assertions,
                        Utf8SliceAssertion.Create(body, width.Minimum, width.Maximum, true, Budget, behind.ForwardScalarCount));
                    Emit(new(Utf8SliceInstructionKind.Lookbehind, assertionIndex, behind.Positive ? 1 : 0, 0, 0));
                    break;
                case Utf8SliceNode.CaptureNode capture:
                    if (capture.Slot < 0)
                        throw new ArgumentOutOfRangeException(nameof(node), "Slice capture slots start at zero.");
                    if (frame.Stage == 0)
                    {
                        if (CaptureOpenings is { } openings && !openings.TryGetValue(capture, out frame.Index))
                        {
                            frame.Index = CaptureOpeningCount++;
                            openings.Add(capture, frame.Index);
                        }
                        EmitCaptureStart(capture.Slot, frame.Index);
                        frame.Stage = 1;
                        request = new(capture.Body, false, MirrorExecute); return true;
                    }
                    EmitCaptureEnd(capture.Slot, frame.Index);
                    break;
                default:
                    throw new ArgumentException($"Unsupported slice node {node.GetType().Name}.", nameof(node));
            }
            return false;
        }

        private void EmitCaptureStart(int slot, int opening)
        {
            GroupCount = Math.Max(GroupCount, slot + 1);
            Emit(new(Utf8SliceInstructionKind.CaptureStart, slot, opening, 0, 0));
        }

        private void EmitCaptureEnd(int slot, int opening) =>
            Emit(new(Utf8SliceInstructionKind.CaptureEnd, slot, opening, 0, 0));

        private void EmitOwnedBackreference(int slot, bool foldCase, bool allowUnmatched) =>
            Emit(new(Utf8SliceInstructionKind.Backref, slot, foldCase ? 1 : 0, allowUnmatched ? 1 : 0, 0));

        private static void ValidateRepeatBounds(long minimum, long maximum)
        {
            if (minimum < 0 || minimum >= uint.MaxValue || maximum < minimum ||
                maximum != long.MaxValue && maximum >= uint.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(minimum), "Slice repeat bounds need 0 <= min <= max.");
        }

        private int BeginCounterRepeat(out int counter)
        {
            counter = RepeatCount++;
            var mark = Count;
            Emit(new(Utf8SliceInstructionKind.RepeatGreedy, 0, 0, 0, 0));
            return mark;
        }

        private void FinishCounterRepeat(int mark, int counter, long minimum, long maximum,
            Utf8SliceInstructionKind kind, int stopBytes, bool orderedBodyConsumes)
        {
            Emit(new(Utf8SliceInstructionKind.RepeatEnd, mark, stopBytes, orderedBodyConsumes ? 1 : 0, 0));
            var exit = Count;
            Emit(new(Utf8SliceInstructionKind.RepeatExit, counter, 0, 0, 0));
            this[mark] = new(kind, exit, counter, unchecked((int)minimum),
                maximum == long.MaxValue ? -1 : unchecked((int)maximum));
        }

        private Utf8SliceNode GetConcatChild(Utf8SliceNode[] children, int index)
        {
            var child = children[index];
            if (NonBacktracking || MirrorExecute || index + 1 == children.Length ||
                child is not Utf8SliceNode.RepeatNode { Minimum: 1, Maximum: long.MaxValue, Lazy: false,
                    Body: Utf8SliceNode.SetNode { Negated: true, FoldCase: false } first } ||
                children[index + 1] is not Utf8SliceNode.RepeatNode { Minimum: 1, Maximum: long.MaxValue, Lazy: false,
                    Body: Utf8SliceNode.SetNode { Negated: true, FoldCase: false } second })
                return child;

            Budget.Checkpoint();
            if (!first.Members.AsSpan().SequenceEqual(second.Members)) return child;
            for (var i = 0; i < first.Mask16.Length; i++)
                if ((second.Mask16[i] & ~first.Mask16[i]) != 0) return child;

            // Both atoms are effect-free, and every first-class member also
            // belongs to the second. A+ B+ tries the same candidate ends in
            // descending order as A B+; additional splits only repeat ends.
            return first;
        }

        private bool IsSmallPureBody(Utf8SliceNode node, ref int remaining, bool fixedOuter = false)
        {
            if (--remaining < 0) return false;
            Budget.Checkpoint();
            switch (node)
            {
                case Utf8SliceNode.LiteralNode or Utf8SliceNode.SetNode or Utf8SliceNode.ShorthandNode or
                    Utf8SliceNode.CategorySetNode or Utf8SliceNode.DotNode:
                    return true;
                case Utf8SliceNode.ConcatNode concat:
                    foreach (var child in concat.Children)
                        if (!IsSmallPureBody(child, ref remaining, fixedOuter)) return false;
                    return true;
                case Utf8SliceNode.LiteralRunNode run:
                    remaining -= run.ScalarCount;
                    return remaining >= 0;
                case Utf8SliceNode.AlternationNode alternate:
                    foreach (var branch in alternate.Branches)
                    {
                        // Each preceding branch adds a fork and jump.
                        remaining -= 2;
                        if (remaining < 0 || !IsSmallPureBody(branch, ref remaining, fixedOuter)) return false;
                    }
                    return true;
                case Utf8SliceNode.RepeatNode { Body:
                    Utf8SliceNode.LiteralNode or Utf8SliceNode.SetNode or Utf8SliceNode.ShorthandNode or
                    Utf8SliceNode.CategorySetNode or Utf8SliceNode.DotNode } repeat
                    when IsSmallAtomRepeat(repeat.Minimum, repeat.Maximum, fixedOuter):
                    remaining -= 3;
                    return remaining >= 0;
                default:
                    return false;
            }
        }

        private static bool IsSmallAtomRepeat(long minimum, long maximum, bool fixedOuter) =>
            maximum <= 8 && (minimum == maximum || minimum == 0 && maximum == 1 ||
                fixedOuter && minimum > 0 && maximum <= 4);

        private void ReserveSmallUnroll(int copies, int instructionsPerCopy)
        {
            if (Capacity >= 32 || Budget.HasMemoryAllowance ||
                Budget.MaximumBytes != Utf8ConstructionScope.DefaultBufferBytes ||
                Budget.Maximum != Utf8ConstructionScope.DefaultInstructionCapacity) return;

            var upper = (uint)(Count + copies * instructionsPerCopy);
            var capacity = (int)BitOperations.RoundUpToPowerOf2(upper);
            if ((ulong)capacity <= Budget.Maximum - Budget.Reserved &&
                capacity <= Budget.AvailableArrayCapacity<Utf8SliceInstruction>())
                EnsureCapacity(capacity, exact: true);
        }

        private static int GetDelimitedAsciiRunByte(Utf8SliceNode body)
        {
            if (body is Utf8SliceNode.CaptureNode capture) body = capture.Body;
            return body is Utf8SliceNode.ConcatNode { Children: [
                Utf8SliceNode.RepeatNode { Minimum: 1, Maximum: long.MaxValue, Lazy: false, Body:
                    Utf8SliceNode.SetNode { Mask16.Length: 16, Negated: false, Members.Length: 0, FoldCase: false } set },
                Utf8SliceNode.LiteralNode { Value: >= 0 and < 128, FoldCase: false } delimiter] } &&
                (set.Mask16[delimiter.Value >> 3] & (1 << (delimiter.Value & 7))) == 0 ? delimiter.Value : -1;
        }

        private void CompleteNullableNonBacktrackingIteration(ref EmissionFrame frame, int continueAt)
        {
            var scope = NonBacktrackingScope ?? throw new InvalidOperationException("Missing nullable iteration scope.");
            scope.End = Count;
            scope.ContinueAt = continueAt < 0 ? Count + 1 : continueAt;
            frame.Scratch ??= Utf8ConstructionBuffer<int>.Create(Budget);
            frame.Scratch.Add(Count);
            // Lifting replaces this marker with the continuation after scalar
            // progress or the patched repeat exit after an empty completion.
            Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
            NonBacktrackingScope = frame.ParentScope;
            HasNullableNonBacktrackingLoop = true;
        }

        internal bool EmitLookahead(Utf8SliceNode body, bool positive, ref EmissionFrame frame, out EmissionRequest request)
        {
            request = default;
            SawLookaround = true;
            if (frame.Stage == 0)
            {
                frame.Stage = 1;
                if (!MirrorExecute)
                {
                    frame.Mark = Count;
                    Emit(new(Utf8SliceInstructionKind.Fork, 0, 1, 0, 0));
                }
                request = new(body, MirrorExecute, false);
                return true;
            }
            if (MirrorExecute)
            {
                var program = LastSubprogram;
                if (program is null) { Failed = true; return false; }
                GroupCount = Math.Max(GroupCount, program.GroupCount);
                var width = body.Facts;
                var index = AddTableEntry(ref _assertions,
                    Utf8SliceAssertion.Create(program, width.Minimum, width.Maximum, false, Budget));
                Emit(new(Utf8SliceInstructionKind.Lookahead, index, positive ? 1 : 0, 0, 0));
                return false;
            }
            var first = frame.Mark + 1;
            var inlinePrefixLength = Utf8SliceAssertion.FindInlineLiteralPrefixLength(Span,
                first, Count, Budget);
            var inlineBody = inlinePrefixLength >= 0 ? inlinePrefixLength + 1 : 0;
            if (Count - first == 1 && this[first].IsInlineAssertionClass)
                inlineBody = Utf8SliceInstruction.InlineClassAssertion;
            Emit(new(Utf8SliceInstructionKind.Commit, 0, 0, 0, 0));
            if (positive)
            {
                var jump = Count;
                Emit(new(Utf8SliceInstructionKind.Jump, 0, 0, 0, 0));
                var fail = Count;
                Emit(new(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
                Patch(frame.Mark, fail);
                Patch(jump, Count);
            }
            else
            {
                Emit(new(Utf8SliceInstructionKind.Fail, 0, 0, 0, 0));
                Patch(frame.Mark, Count);
            }
            // Preserve the emitted edges for program analyses. The runner can
            // evaluate a proved body at the fork without materializing its frame.
            if (inlineBody != 0)
            {
                var target = this[frame.Mark].A;
                this[frame.Mark] = new(Utf8SliceInstructionKind.Fork, target, 1,
                    inlineBody, positive ? 1 : 0);
            }
            return false;
        }

        private int FindGuardedRepeatStopBytes(Utf8SliceNode.RepeatNode repeat, int start)
        {
            if (MirrorExecute || repeat.Lazy || repeat.Minimum != 0 || repeat.Maximum != long.MaxValue ||
                repeat.Body is not Utf8SliceNode.AlternationNode)
                return 0;
            var code = Span;
            var atom = code.Length - 1;
            if (code[atom] is not { Kind: Utf8SliceInstructionKind.Dot, A: 1 }) return 0;

            // At other bytes the earlier arms cannot reach their first literal.
            // The final arm must be a pure negative literal assertion and a dot.
            Span<byte> stops = stackalloc byte[3];
            var count = 0;
            var position = start + 1;
            for (var arms = 0; position < atom &&
                code[position] is { Kind: Utf8SliceInstructionKind.Fork, B: 0 } arm; arms++)
            {
                Budget.Checkpoint();
                if (arms == 3 || arm.A <= position || arm.A >= atom ||
                    !Utf8SliceInstruction.TryGetLiteralAfterCaptureMarkers(code, position + 1, out var first) ||
                    !AddStop(stops, ref count, first))
                    return 0;
                position = arm.A;
            }
            if (position == start + 1 || position >= atom ||
                code[position] is not { Kind: Utf8SliceInstructionKind.Fork, B: 1, C: > 0, D: 0 } guard || guard.A != atom)
                return 0;

            var assertionEnd = atom - 2;
            position++;
            Budget.Checkpoint();
            // A common prefix contributes just its first byte. Otherwise all
            // arms must start with a literal. An empty arm would always match.
            if (guard.C == 1)
            {
                while (position < assertionEnd && code[position] is { Kind: Utf8SliceInstructionKind.Fork } choice)
                {
                    if (!AddLiteralStop(stops, ref count, code[position + 1])) return 0;
                    position = choice.A;
                }
            }
            if (position >= assertionEnd || !AddLiteralStop(stops, ref count, code[position])) return 0;
            stops[count..].Fill(stops[count - 1]);
            return (1 << 24) | stops[0] | (stops[1] << 8) | (stops[2] << 16);

            static bool AddLiteralStop(Span<byte> bytes, ref int length, Utf8SliceInstruction literal)
                => literal is { Kind: Utf8SliceInstructionKind.Literal, B: 0 } && AddStop(bytes, ref length, literal.A);

            static bool AddStop(Span<byte> bytes, ref int length, int scalar)
            {
                if ((uint)scalar >= 0x80) return false;
                if (bytes[..length].Contains((byte)scalar)) return true;
                if (length == bytes.Length) return false;
                bytes[length++] = (byte)scalar;
                return true;
            }
        }

        private void Patch(int index, int target)
        {
            var existing = this[index];
            this[index] = new Utf8SliceInstruction(existing.Kind, target, existing.B, existing.C, existing.D);
        }
    }
}
