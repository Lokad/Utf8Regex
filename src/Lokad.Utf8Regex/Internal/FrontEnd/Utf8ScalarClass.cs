using System.Globalization;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

/// <summary>Owned scalar class data. Each subtraction segment has a negation,
/// range-endpoint count and predicate count followed by half-open scalar ranges
/// ordered by start, then predicates. Counts and endpoints are full integers.
/// U+110000 is the exclusive upper bound. No subject is interpreted as UTF-16 units.
/// </summary>
internal readonly struct Utf8ScalarClass
{
    internal const int RangePredicateCode = 101;
    private const int DecimalDigit = (int)UnicodeCategory.DecimalDigitNumber + 1;

    // Fixed grammar definitions are shared. Each pattern retains its own
    // node and lexical options, and admission still covers lowered data.
    internal static readonly Utf8ScalarClass Dot = new([1, 2, 0, '\n', '\n' + 1]);
    internal static readonly Utf8ScalarClass DotAll = new([0, 2, 0, 0, 0x110000]);
    private static readonly Utf8ScalarClass s_digit = new([0, 0, 1, DecimalDigit]);
    private static readonly Utf8ScalarClass s_nonDigit = new([0, 0, 1, -DecimalDigit]);
    private static readonly Utf8ScalarClass s_word = new([0, 0, 10, 0, 2, 4, 5, 3, 1, 6, 9, 19, 0]);
    private static readonly Utf8ScalarClass s_nonWord = new([0, 0, 10, 0, -2, -4, -5, -3, -1, -6, -9, -19, 0]);
    private static readonly Utf8ScalarClass s_space = new([0, 0, 1, 100]);
    private static readonly Utf8ScalarClass s_nonSpace = new([0, 0, 1, -100]);

    private readonly int[]? _data;

    private Utf8ScalarClass(int[] data) => _data = data;

    internal ReadOnlySpan<int> Data => _data;
    internal object? Payload => _data;
    internal static Utf8ScalarClass? FromPayload(object? payload) => payload is int[] data ? new(data) : null;

    internal static Utf8ScalarClass? GetUnicodeShorthand(char head) => head switch
    {
        'd' => s_digit,
        'D' => s_nonDigit,
        'w' => s_word,
        'W' => s_nonWord,
        's' => s_space,
        'S' => s_nonSpace,
        _ => null,
    };

    // The parser already identified these shared definitions. Lowering can
    // use their opcode form without decoding the predicate vector again.
    internal Utf8ScalarAsciiProjector.Shorthand CanonicalPositiveShorthand =>
        _data == s_word._data ? Utf8ScalarAsciiProjector.Shorthand.Word :
        _data == s_space._data ? Utf8ScalarAsciiProjector.Shorthand.Whitespace :
        _data == s_digit._data ? Utf8ScalarAsciiProjector.Shorthand.Decimal :
        Utf8ScalarAsciiProjector.Shorthand.None;

    internal static Utf8ScalarClass? GetFoldedLiteral(char value, Utf8ScalarCaseBehavior behavior)
    {
        var index = (value | 0x20) - 'a';
        if (behavior == Utf8ScalarCaseBehavior.Invariant && (uint)index < 26)
            return InvariantAsciiLiterals.Entries[index].Definition;

        var equivalents = Utf8SliceCaseEquivalences.GetEquivalents(value, behavior);
        if (equivalents.Length < 2) return null;
        Span<int> ranges = stackalloc int[3 + equivalents.Length * 2];
        WriteFoldedRanges(equivalents, ranges);
        return Create(ranges);
    }

    internal Utf8SliceNode.SetNode? TryGetInvariantLiteralSet()
    {
        if (_data is not { Length: >= 7 } data) return null;
        // The first endpoint of a sorted ASCII-letter fiber is its uppercase letter.
        var index = data[3] - 'A';
        if ((uint)index >= 26) return null;
        ref readonly var entry = ref InvariantAsciiLiterals.Entries[index];
        return ReferenceEquals(data, entry.Definition._data) ? entry.Set : null;
    }

    internal static Utf8SliceNode.SetNode? GetInvariantAsciiLiteralSet(byte value)
    {
        var index = (value | 0x20) - 'a';
        return (uint)index < 26 ? InvariantAsciiLiterals.Entries[index].Set : null;
    }

    internal Utf8SliceNode.SetNode? TryGetFixedAsciiSet() => GetFixedAscii(_data).Set;

    private static (Utf8ScalarClass? Definition, Utf8SliceNode.SetNode? Set) GetFixedAscii(ReadOnlySpan<int> data) =>
        data switch
        {
            [0, 2, 0, '0', '9' + 1] => FixedAsciiClasses.Decimal,
            [0, 2, 0, 'A', 'Z' + 1] => FixedAsciiClasses.Upper,
            [0, 2, 0, 'a', 'z' + 1] => FixedAsciiClasses.Lower,
            [0, 4, 0, 'A', 'Z' + 1, 'a', 'z' + 1] => FixedAsciiClasses.Letters,
            [0, 6, 0, '0', '9' + 1, 'A', 'Z' + 1, 'a', 'z' + 1] => FixedAsciiClasses.Alphanumeric,
            _ => (null, null),
        };

    // Both representations are immutable. Only the emitted table of references
    // belongs to the individual program.
    private static class FixedAsciiClasses
    {
        internal static readonly (Utf8ScalarClass, Utf8SliceNode.SetNode) Decimal = Create([0, 2, 0, '0', '9' + 1]);
        internal static readonly (Utf8ScalarClass, Utf8SliceNode.SetNode) Upper = Create([0, 2, 0, 'A', 'Z' + 1]);
        internal static readonly (Utf8ScalarClass, Utf8SliceNode.SetNode) Lower = Create([0, 2, 0, 'a', 'z' + 1]);
        internal static readonly (Utf8ScalarClass, Utf8SliceNode.SetNode) Letters = Create([0, 4, 0, 'A', 'Z' + 1, 'a', 'z' + 1]);
        internal static readonly (Utf8ScalarClass, Utf8SliceNode.SetNode) Alphanumeric = Create([0, 6, 0, '0', '9' + 1, 'A', 'Z' + 1, 'a', 'z' + 1]);

        private static (Utf8ScalarClass, Utf8SliceNode.SetNode) Create(int[] data)
        {
            var mask = new byte[16];
            for (var range = 3; range < data.Length; range += 2)
            for (var value = data[range]; value < data[range + 1]; value++)
                mask[value >> 3] |= (byte)(1 << (value & 7));
            return (new(data), new(mask, false, [], false));
        }
    }

    // The invariant table owns both shapes. The node's mask is read-only
    // throughout emission and matching. Each pattern admits its references.
    private static class InvariantAsciiLiterals
    {
        internal static readonly (Utf8ScalarClass Definition, Utf8SliceNode.SetNode Set)[] Entries = CreateEntries();

        private static (Utf8ScalarClass, Utf8SliceNode.SetNode)[] CreateEntries()
        {
            var entries = new (Utf8ScalarClass, Utf8SliceNode.SetNode)[26];
            for (var index = 0; index < entries.Length; index++)
            {
                var equivalents = Utf8SliceCaseEquivalences.GetEquivalents((char)('a' + index), Utf8ScalarCaseBehavior.Invariant);
                var ranges = new int[3 + equivalents.Length * 2];
                WriteFoldedRanges(equivalents, ranges);
                var mask = new byte[16];
                var hasNonAscii = false;
                foreach (var value in equivalents)
                {
                    if (value < 128) mask[value >> 3] |= (byte)(1 << (value & 7));
                    else hasNonAscii = true;
                }
                entries[index] = new(new Utf8ScalarClass(ranges), new Utf8SliceNode.SetNode(mask, false, [], hasNonAscii));
            }
            return entries;
        }
    }

    private static void WriteFoldedRanges(ReadOnlySpan<char> equivalents, Span<int> ranges)
    {
        // The case fiber's lookup order can differ from scalar order.
        Span<char> ordered = stackalloc char[equivalents.Length];
        equivalents.CopyTo(ordered);
        ordered.Sort();
        ranges[0] = 0;
        ranges[1] = equivalents.Length * 2;
        ranges[2] = 0;
        for (var index = 0; index < equivalents.Length; index++)
        {
            ranges[3 + index * 2] = ordered[index];
            ranges[4 + index * 2] = ordered[index] + 1;
        }
    }

    internal static Utf8ScalarClass Create(ReadOnlySpan<int> data)
    {
        var budget = Utf8ConstructionScope.CurrentBudget;
        if (GetFixedAscii(data).Definition is { } definition)
        {
            budget.Checkpoint();
            return definition;
        }
        var payload = budget.AllocateArray<int>(data.Length, false);
        try
        {
            budget.Checkpoint();
            data.CopyTo(payload);
            budget.Checkpoint();
            return new(payload);
        }
        catch { budget.ReleaseArray(payload, false); throw; }
    }

    internal static Utf8ScalarClass Create(Utf8ConstructionBuffer<int> data)
    {
        // Take transfers the array's loan from the buffer. Refund that exact
        // extent if the publication checkpoint fails.
        var budget = Utf8ConstructionScope.CurrentBudget;
        var payload = data.Take();
        try
        {
            budget.Checkpoint();
            return new(payload);
        }
        catch { budget.ReleaseArray(payload, false); throw; }
    }

}
