using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Posix;

internal static partial class PosixGnuClasses
{
    // One byte identifies a shared 512-scalar page of eight 64-bit words.
    internal static bool IsWord(int scalar)
    {
        var page = WordPages[scalar >> 9];
        return (WordBits[page * 8 + ((scalar >> 6) & 7)] & (1UL << (scalar & 63))) != 0;
    }

    // ASCII is represented entirely in the bracket mask. In particular,
    // [:alnum:] and \w differ there even though they share a wide predicate.
    internal static readonly Func<int, bool> WideWord = static value => value >= 128 && IsWord(value);
    internal static readonly Func<int, bool> WideSpace = static value => value is
        0x1680 or >= 0x2000 and <= 0x2006 or >= 0x2008 and <= 0x200a or 0x2028 or 0x2029 or 0x205f or 0x3000;

    // HT through CR, and space. GNU \s includes LF even with Newline.
    internal static readonly byte[] SpaceAsciiMask = [0, 0x3e, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    internal static bool AtWordEdge(ReadOnlySpan<byte> input, int at, Utf8SliceAnchorKind kind)
    {
        var left = at > 0 && (input[at - 1] < 128 ? Utf8AsciiBytePredicates.IsWord(input[at - 1])
            : Utf8ScalarNeighbors.TryGetPrevious(input, at, out var previous) && IsWord(previous.Value));
        var right = at < input.Length && (input[at] < 128 ? Utf8AsciiBytePredicates.IsWord(input[at])
            : Utf8ScalarNeighbors.TryGetNext(input, at, out var next) && IsWord(next.Value));
        return kind switch
        {
            Utf8SliceAnchorKind.WordBoundary => left != right,
            Utf8SliceAnchorKind.NonWordBoundary => left == right,
            Utf8SliceAnchorKind.WordStart => !left && right,
            Utf8SliceAnchorKind.WordEnd => left && !right,
            _ => throw new InvalidOperationException("Unsupported POSIX anchor."),
        };
    }
}
