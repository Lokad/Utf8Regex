using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;
using Lokad.Utf8Regex.Internal.Input;

namespace Lokad.Utf8Regex.Internal.Search;

internal enum PreparedMultiLiteralKind : byte
{
    None = 0,
    ExactDirect = 1,
    ExactTrie = 2,
    ExactAutomaton = 3,
    ExactPacked = 4,
    AsciiIgnoreCase = 5,
    ExactEarliest = 6,
}

internal readonly partial struct PreparedMultiLiteralSearch
{
    private const int TrieThreshold = 8;
    internal const int AutomatonThreshold = 5;

    public PreparedMultiLiteralKind Kind { get; }

    public bool HasValue => Kind != PreparedMultiLiteralKind.None;

    // Exact families with an empty branch use the direct portfolio.
    internal bool HasEmptyLiteral => Kind switch
    {
        PreparedMultiLiteralKind.ExactDirect => ExactSearch.SearchData.ShortestLength == 0,
        PreparedMultiLiteralKind.AsciiIgnoreCase => IgnoreCaseSearch.ShortestLength == 0,
        _ => false,
    };

    public byte[][] Literals { get; }

    public readonly PreparedLiteralSetSearch ExactSearch;

    public PreparedMultiLiteralTrieSearch TrieSearch { get; }

    public PreparedMultiLiteralAutomatonSearch AutomatonSearch { get; }

    public PreparedMultiLiteralEarliestExactSearch EarliestSearch { get; }

    public PreparedMultiLiteralPackedSearch PackedSearch { get; }

    public PreparedAsciiIgnoreCaseLiteralSetSearch IgnoreCaseSearch { get; }

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        return Kind switch
        {
            PreparedMultiLiteralKind.ExactDirect => ExactSearch.IndexOf(input),
            PreparedMultiLiteralKind.ExactTrie => TrieSearch.IndexOf(input),
            PreparedMultiLiteralKind.ExactAutomaton => AutomatonSearch.IndexOf(input),
            PreparedMultiLiteralKind.ExactPacked => PackedSearch.IndexOf(input),
            PreparedMultiLiteralKind.ExactEarliest => EarliestSearch.IndexOf(input),
            PreparedMultiLiteralKind.AsciiIgnoreCase => IgnoreCaseSearch.IndexOf(input),
            _ => -1,
        };
    }

    public bool TryFindFirstMatch(ReadOnlySpan<byte> input, out int index, out int matchedLength, out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        switch (Kind)
        {
            case PreparedMultiLiteralKind.ExactAutomaton:
                return AutomatonSearch.TryFindFirstMatch(input, out index, out matchedLength, out literalId);

            case PreparedMultiLiteralKind.ExactPacked:
                return PackedSearch.TryFindFirstMatch(input, out index, out matchedLength, out literalId);

            case PreparedMultiLiteralKind.ExactEarliest:
            case PreparedMultiLiteralKind.ExactDirect:
            case PreparedMultiLiteralKind.ExactTrie:
            case PreparedMultiLiteralKind.AsciiIgnoreCase:
                index = IndexOf(input);
                return index >= 0 && TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId);

            default:
                return false;
        }
    }

    public bool TryFindLastMatch(ReadOnlySpan<byte> input, out int index, out int matchedLength, out int literalId)
    {
        index = LastIndexOf(input);
        matchedLength = 0;
        literalId = -1;

        return index >= 0 && TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId);
    }

    public bool TryFindNextNonOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (Kind == PreparedMultiLiteralKind.ExactAutomaton)
        {
            return AutomatonSearch.TryFindNextNonOverlappingMatch(input, ref state, out index, out matchedLength, out literalId,
                TrieSearch.RootSearch);
        }

        if (Kind == PreparedMultiLiteralKind.ExactPacked)
        {
            return PackedSearch.TryFindNextNonOverlappingMatch(input, ref state, out index, out matchedLength, out literalId);
        }

        if (Kind == PreparedMultiLiteralKind.ExactDirect &&
            ExactSearch.TryFindFirstMatchWithLength(input[state.NextStart..], out var fusedRelative, out matchedLength))
        {
            index = state.NextStart + fusedRelative;
            // Recover branch identity in alternation order for consumers that need it.
            if (!TryGetMatchedLiteralInfo(input, index, out _, out literalId))
            {
                literalId = -1;
            }

            state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
            return true;
        }

        if (Kind == PreparedMultiLiteralKind.ExactDirect)
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out literalId))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
        return true;
    }

    public bool TryFindNextNonOverlappingLength(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength)
    {
        index = -1;
        matchedLength = 0;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (Kind == PreparedMultiLiteralKind.ExactAutomaton)
        {
            return AutomatonSearch.TryFindNextNonOverlappingMatch(input, ref state, out index, out matchedLength, out _,
                TrieSearch.RootSearch);
        }

        if (Kind == PreparedMultiLiteralKind.ExactPacked)
        {
            return PackedSearch.TryFindNextNonOverlappingLength(input, ref state, out index, out matchedLength);
        }

        if (Kind == PreparedMultiLiteralKind.ExactDirect &&
            ExactSearch.TryFindFirstMatchWithLength(input[state.NextStart..], out var fusedRelative, out matchedLength))
        {
            index = state.NextStart + fusedRelative;
            state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
            return true;
        }

        if (Kind == PreparedMultiLiteralKind.AsciiIgnoreCase &&
            IgnoreCaseSearch.TryFindFirstMatchWithLength(input[state.NextStart..], out var foldedRelative, out matchedLength))
        {
            index = state.NextStart + foldedRelative;
            state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
            return true;
        }

        if (Kind == PreparedMultiLiteralKind.ExactEarliest)
        {
            return EarliestSearch.TryFindNextNonOverlappingLength(input, ref state, out index, out matchedLength);
        }

        if (Kind is PreparedMultiLiteralKind.ExactDirect or PreparedMultiLiteralKind.AsciiIgnoreCase)
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        var slice = input[state.NextStart..];
        var relativeIndex = IndexOf(slice);
        if (relativeIndex < 0)
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        if (!TryGetMatchedLiteralLength(input, index, out matchedLength))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            index = -1;
            return false;
        }

        state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
        return true;
    }

    public bool TryFindNextOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (Kind == PreparedMultiLiteralKind.ExactAutomaton)
        {
            return AutomatonSearch.TryFindNextOverlappingMatch(input, ref state, out index, out matchedLength, out literalId);
        }

        if (Kind == PreparedMultiLiteralKind.ExactPacked)
        {
            return PackedSearch.TryFindNextOverlappingMatch(input, ref state, out index, out matchedLength, out literalId);
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out literalId))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = PreparedMultiLiteralScanState.AfterOverlappingMatch(index);
        return true;
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        return Kind switch
        {
            PreparedMultiLiteralKind.ExactDirect => ExactSearch.LastIndexOf(input),
            PreparedMultiLiteralKind.ExactTrie => TrieSearch.LastIndexOf(input),
            PreparedMultiLiteralKind.ExactAutomaton => AutomatonSearch.LastIndexOf(input),
            PreparedMultiLiteralKind.ExactPacked => PackedSearch.LastIndexOf(input),
            PreparedMultiLiteralKind.ExactEarliest => EarliestSearch.LastIndexOf(input),
            PreparedMultiLiteralKind.AsciiIgnoreCase => IgnoreCaseSearch.LastIndexOf(input),
            _ => -1,
        };
    }

    public bool TryGetMatchedLiteralLength(ReadOnlySpan<byte> input, int index, out int matchedLength)
    {
        matchedLength = 0;
        return Kind switch
        {
            PreparedMultiLiteralKind.ExactDirect => ExactSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            PreparedMultiLiteralKind.ExactTrie => TrieSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            PreparedMultiLiteralKind.ExactAutomaton => TrieSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            PreparedMultiLiteralKind.ExactPacked => PackedSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            PreparedMultiLiteralKind.ExactEarliest => EarliestSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            PreparedMultiLiteralKind.AsciiIgnoreCase => IgnoreCaseSearch.TryGetMatchedLiteralLength(input, index, out matchedLength),
            _ => false,
        };
    }

    public bool TryGetMatchedLiteralInfo(ReadOnlySpan<byte> input, int index, out int matchedLength, out int literalId)
    {
        matchedLength = 0;
        literalId = -1;

        switch (Kind)
        {
            case PreparedMultiLiteralKind.ExactDirect:
            case PreparedMultiLiteralKind.ExactEarliest:
            case PreparedMultiLiteralKind.AsciiIgnoreCase:
                for (var i = 0; i < Literals.Length; i++)
                {
                    var literal = Literals[i];
                    if ((uint)index >= (uint)input.Length || literal.Length > input.Length - index)
                    {
                        continue;
                    }

                    var matches = Kind == PreparedMultiLiteralKind.AsciiIgnoreCase
                        ? AsciiSearch.MatchesIgnoreCase(input.Slice(index, literal.Length), literal)
                        : input.Slice(index, literal.Length).SequenceEqual(literal);
                    if (matches)
                    {
                        matchedLength = literal.Length;
                        literalId = i;
                        return true;
                    }
                }

                return false;

            case PreparedMultiLiteralKind.ExactTrie:
                return TrieSearch.TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId);

            case PreparedMultiLiteralKind.ExactAutomaton:
                if (AutomatonSearch.TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId))
                {
                    return true;
                }

                return TrieSearch.TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId);

            case PreparedMultiLiteralKind.ExactPacked:
                return PackedSearch.TryGetMatchedLiteralInfo(input, index, out matchedLength, out literalId);

            default:
                return false;
        }
    }


}

internal readonly partial struct PreparedMultiLiteralPackedSearch
{
    private PreparedMultiLiteralPackedSearch(
        PreparedByteSearch discriminatorSearch,
        byte[][] literals,
        byte[][] literalByDiscriminator,
        int[] literalIdByDiscriminator,
        byte[] secondByteByDiscriminator,
        byte[] thirdByteByDiscriminator,
        bool hasSecondByteAnchor,
        bool hasThirdByteAnchor,
        int discriminatorOffset,
        int shortestLength)
    {
        DiscriminatorSearch = discriminatorSearch;
        Literals = literals;
        LiteralByDiscriminator = literalByDiscriminator;
        LiteralIdByDiscriminator = literalIdByDiscriminator;
        SecondByteByDiscriminator = secondByteByDiscriminator;
        ThirdByteByDiscriminator = thirdByteByDiscriminator;
        HasSecondByteAnchor = hasSecondByteAnchor;
        HasThirdByteAnchor = hasThirdByteAnchor;
        DiscriminatorOffset = discriminatorOffset;
        ShortestLength = shortestLength;
    }

    public PreparedByteSearch DiscriminatorSearch { get; }

    public byte[][] Literals { get; }

    public byte[][] LiteralByDiscriminator { get; }

    public int[] LiteralIdByDiscriminator { get; }

    public byte[] SecondByteByDiscriminator { get; }

    public byte[] ThirdByteByDiscriminator { get; }

    public bool HasSecondByteAnchor { get; }

    public bool HasThirdByteAnchor { get; }

    public int DiscriminatorOffset { get; }

    public int ShortestLength { get; }

    public static PreparedMultiLiteralPackedSearch Create(byte[][] literals)
    {
        if (!TryCreate(literals, out var search))
        {
            throw new InvalidOperationException("Packed literal search requires a unique discriminator offset.");
        }

        return search;
    }

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        return TryFindFirstMatch(input, out var index, out _, out _) ? index : -1;
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        if (ShortestLength == int.MaxValue)
        {
            return -1;
        }

        if (ShortestLength == 0)
        {
            return input.Length;
        }

        for (var end = input.Length - ShortestLength + 1; end > 0;)
        {
            var discriminatorEnd = end + DiscriminatorOffset;
            if (discriminatorEnd <= 0)
            {
                return -1;
            }

            var relative = DiscriminatorSearch.LastIndexOf(input[..discriminatorEnd]);
            if (relative < 0)
            {
                return -1;
            }

            var candidate = relative - DiscriminatorOffset;
            if (candidate >= 0)
            {
                var literal = LiteralByDiscriminator[input[relative]];
                if (literal is not null && MatchesAnchorAndLiteral(input, relative, candidate, literal))
                {
                    return candidate;
                }
            }

            // Exclude the rejected start. Keeping it in the next window can
            // rediscover the same discriminator indefinitely on a miss.
            end = relative - DiscriminatorOffset;
        }

        return -1;
    }

    public bool TryFindFirstMatch(ReadOnlySpan<byte> input, out int index, out int matchedLength, out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if (ShortestLength == int.MaxValue)
        {
            return false;
        }

        if (ShortestLength == 0)
        {
            index = 0;
            return true;
        }

        var searchIndex = 0;
        while (searchIndex <= input.Length - ShortestLength)
        {
            var discriminatorStart = searchIndex + DiscriminatorOffset;
            if (discriminatorStart >= input.Length)
            {
                return false;
            }

            var relative = DiscriminatorSearch.IndexOf(input[discriminatorStart..]);
            if (relative < 0)
            {
                return false;
            }

            var discriminatorIndex = discriminatorStart + relative;
            var candidate = discriminatorIndex - DiscriminatorOffset;
            var discriminator = input[discriminatorIndex];
            var literal = LiteralByDiscriminator[discriminator];
            if (literal is not null && MatchesAnchorAndLiteral(input, discriminatorIndex, candidate, literal))
            {
                index = candidate;
                matchedLength = literal.Length;
                literalId = LiteralIdByDiscriminator[discriminator];
                return true;
            }

            searchIndex = candidate + 1;
        }

        return false;
    }

    public bool TryFindNextNonOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out literalId))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
        return true;
    }

    public bool TryFindNextNonOverlappingLength(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength)
    {
        index = -1;
        matchedLength = 0;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out _))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
        return true;
    }

    public bool TryFindNextOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out literalId))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = PreparedMultiLiteralScanState.AfterOverlappingMatch(index);
        return true;
    }

    public bool TryGetMatchedLiteralLength(ReadOnlySpan<byte> input, int index, out int matchedLength)
    {
        return TryGetMatchedLiteralInfo(input, index, out matchedLength, out _);
    }

    public bool TryGetMatchedLiteralInfo(ReadOnlySpan<byte> input, int index, out int matchedLength, out int literalId)
    {
        matchedLength = 0;
        literalId = -1;
        if ((uint)index >= (uint)input.Length || index > input.Length - ShortestLength)
        {
            return false;
        }

        var discriminatorIndex = index + DiscriminatorOffset;
        if ((uint)discriminatorIndex >= (uint)input.Length)
        {
            return false;
        }

        var discriminator = input[discriminatorIndex];
        var literal = LiteralByDiscriminator[discriminator];
        if (literal is null || !MatchesAnchorAndLiteral(input, discriminatorIndex, index, literal))
        {
            return false;
        }

        matchedLength = literal.Length;
        literalId = LiteralIdByDiscriminator[discriminator];
        return true;
    }

    private static bool LiteralMatchesAt(ReadOnlySpan<byte> input, int index, ReadOnlySpan<byte> literal)
    {
        return (uint)index <= (uint)input.Length &&
            literal.Length <= input.Length - index &&
            input.Slice(index, literal.Length).SequenceEqual(literal);
    }

    private bool MatchesAnchorAndLiteral(ReadOnlySpan<byte> input, int discriminatorIndex, int candidate, ReadOnlySpan<byte> literal)
    {
        if (HasSecondByteAnchor)
        {
            var secondByteIndex = discriminatorIndex + 1;
            if ((uint)secondByteIndex >= (uint)input.Length ||
                input[secondByteIndex] != SecondByteByDiscriminator[input[discriminatorIndex]])
            {
                return false;
            }
        }

        if (HasThirdByteAnchor)
        {
            var thirdByteIndex = discriminatorIndex + 2;
            if ((uint)thirdByteIndex >= (uint)input.Length ||
                input[thirdByteIndex] != ThirdByteByDiscriminator[input[discriminatorIndex]])
            {
                return false;
            }
        }

        return LiteralMatchesAt(input, candidate, literal);
    }
}

internal enum PreparedMultiLiteralCandidatePrefilterKind : byte
{
    None = 0,
    Earliest = 2,
    PackedNibbleSimd = 6,
    LeadingUtf8Segment = 7,
}

internal readonly struct PreparedMultiLiteralCandidatePrefilter
{
    private PreparedMultiLiteralCandidatePrefilter(
        PreparedMultiLiteralCandidatePrefilterKind kind,
        byte[][] literals,
        int shortestLength,
        int longestLength,
        PreparedMultiLiteralEarliestExactSearch earliest,
        PreparedMultiLiteralPackedNibbleSimdPrefilter packedNibbleSimd,
        PreparedMultiLiteralLeadingUtf8SegmentPrefilter leadingUtf8Segment)
    {
        Kind = kind;
        Literals = literals;
        ShortestLength = shortestLength;
        LongestLength = longestLength;
        Earliest = earliest;
        PackedNibbleSimd = packedNibbleSimd;
        LeadingUtf8Segment = leadingUtf8Segment;
    }

    public PreparedMultiLiteralCandidatePrefilterKind Kind { get; }

    public byte[][] Literals { get; }

    public int ShortestLength { get; }

    public int LongestLength { get; }

    public PreparedMultiLiteralEarliestExactSearch Earliest { get; }

    public PreparedMultiLiteralPackedNibbleSimdPrefilter PackedNibbleSimd { get; }

    public PreparedMultiLiteralLeadingUtf8SegmentPrefilter LeadingUtf8Segment { get; }

    public bool HasValue => Kind != PreparedMultiLiteralCandidatePrefilterKind.None;

    public static PreparedMultiLiteralCandidatePrefilter CreateEarliest(byte[][] literals)
    {
        return new PreparedMultiLiteralCandidatePrefilter(
            PreparedMultiLiteralCandidatePrefilterKind.Earliest,
            literals,
            GetShortestLength(literals),
            GetLongestLength(literals),
            new PreparedMultiLiteralEarliestExactSearch(literals),
            default,
            default);
    }

    public static PreparedMultiLiteralCandidatePrefilter CreatePackedNibbleSimd(byte[][] literals)
    {
        var packedNibbleSimd = new PreparedMultiLiteralPackedNibbleSimdPrefilter(literals);
        return new PreparedMultiLiteralCandidatePrefilter(
            packedNibbleSimd.HasValue ? PreparedMultiLiteralCandidatePrefilterKind.PackedNibbleSimd : PreparedMultiLiteralCandidatePrefilterKind.None,
            literals,
            packedNibbleSimd.ShortestLength,
            GetLongestLength(literals),
            default,
            packedNibbleSimd,
            default);
    }

    public static PreparedMultiLiteralCandidatePrefilter CreateLeadingUtf8Segment(byte[][] literals)
    {
        var leadingUtf8Segment = new PreparedMultiLiteralLeadingUtf8SegmentPrefilter(literals);
        return new PreparedMultiLiteralCandidatePrefilter(
            leadingUtf8Segment.HasValue ? PreparedMultiLiteralCandidatePrefilterKind.LeadingUtf8Segment : PreparedMultiLiteralCandidatePrefilterKind.None,
            literals,
            leadingUtf8Segment.ShortestLength,
            GetLongestLength(literals),
            default,
            default,
            leadingUtf8Segment);
    }

    public bool TryFindNextCandidate(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int candidateIndex)
    {
        candidateIndex = -1;
        return Kind switch
        {
            PreparedMultiLiteralCandidatePrefilterKind.Earliest => Earliest.TryFindNextCandidate(input, ref state, out candidateIndex),
            PreparedMultiLiteralCandidatePrefilterKind.PackedNibbleSimd => PackedNibbleSimd.TryFindNextCandidate(input, ref state, out candidateIndex),
            PreparedMultiLiteralCandidatePrefilterKind.LeadingUtf8Segment => LeadingUtf8Segment.TryFindNextCandidate(input, ref state, out candidateIndex),
            _ => false,
        };
    }

    public bool TryGetMatchedLength(ReadOnlySpan<byte> input, int candidateIndex, out int matchedLength)
    {
        matchedLength = 0;
        switch (Kind)
        {
            case PreparedMultiLiteralCandidatePrefilterKind.Earliest:
                return Earliest.TryGetMatchedLiteralLength(input, candidateIndex, out matchedLength);
            case PreparedMultiLiteralCandidatePrefilterKind.PackedNibbleSimd:
            case PreparedMultiLiteralCandidatePrefilterKind.LeadingUtf8Segment:
                for (var i = 0; i < Literals.Length; i++)
                {
                    var literal = Literals[i];
                    if ((uint)candidateIndex > (uint)input.Length || literal.Length > input.Length - candidateIndex)
                    {
                        continue;
                    }

                    if (input.Slice(candidateIndex, literal.Length).SequenceEqual(literal))
                    {
                        matchedLength = literal.Length;
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static int GetShortestLength(byte[][] literals)
    {
        if (literals.Length == 0)
        {
            return int.MaxValue;
        }

        var shortest = int.MaxValue;
        for (var i = 0; i < literals.Length; i++)
        {
            shortest = Math.Min(shortest, literals[i].Length);
        }

        return shortest;
    }

    private static int GetLongestLength(byte[][] literals)
    {
        var longest = 0;
        for (var i = 0; i < literals.Length; i++)
        {
            longest = Math.Max(longest, literals[i].Length);
        }

        return longest;
    }
}

internal readonly partial struct PreparedMultiLiteralLeadingUtf8SegmentPrefilter
{
    public int ShortestLength { get; }

    public byte[][] Segments { get; }

    public bool HasValue => Segments.Length > 0;

    public bool TryFindNextCandidate(ReadOnlySpan<byte> input, ref PreparedMultiLiteralScanState state, out int candidateIndex)
    {
        candidateIndex = -1;
        if (!HasValue || (uint)state.NextStart > (uint)input.Length || ShortestLength == int.MaxValue)
        {
            return false;
        }

        var bestIndex = int.MaxValue;
        for (var i = 0; i < Segments.Length; i++)
        {
            var relative = input[state.NextStart..].IndexOf(Segments[i]);
            if (relative < 0)
            {
                continue;
            }

            var absolute = state.NextStart + relative;
            if (absolute < bestIndex)
            {
                bestIndex = absolute;
            }
        }

        if (bestIndex == int.MaxValue)
        {
            state = new PreparedMultiLiteralScanState(input.Length, 0, 0);
            return false;
        }

        candidateIndex = bestIndex;
        state = new PreparedMultiLiteralScanState(bestIndex + 1, 0, 0);
        return true;
    }

    private static bool TryGetLeadingSegmentLength(ReadOnlySpan<byte> literal, out int segmentLength)
    {
        segmentLength = 0;
        if (literal.Length <= 2)
        {
            return false;
        }

        var first = literal[0];
        if (first is >= 0xE0 and < 0xF0)
        {
            if (literal.Length >= 6 && literal[3] is >= 0xE0 and < 0xF0)
            {
                segmentLength = 6;
                return true;
            }

            segmentLength = 3;
            return true;
        }

        if (first is >= 0xC2 and < 0xE0)
        {
            segmentLength = 2;
            return true;
        }

        return false;
    }
}

internal readonly partial struct PreparedMultiLiteralPackedNibbleSimdPrefilter
{
    private const int MaxMaskLen = 4;
    private const int SseLaneCount = 16;
    private const int AvxLaneCount = 32;

    public static PreparedMultiLiteralPackedNibbleSimdPrefilter CreateAsciiIgnoreCase(byte[][] foldedLiterals)
        => new(foldedLiterals, asciiIgnoreCase: true, invariantCyrillicIgnoreCase: false);

    public static PreparedMultiLiteralPackedNibbleSimdPrefilter CreateInvariantCyrillicIgnoreCase(byte[][] literals)
        => new(literals, asciiIgnoreCase: false, invariantCyrillicIgnoreCase: true);

    public int ShortestLength { get; }

    public int MaskLength { get; }

    public int[] MaskOffsets { get; }

    public Vector256<byte>[] LowMaskVectors { get; }

    public Vector256<byte>[] HighMaskVectors { get; }

    public PreparedByteSearch Search { get; }

    public bool HasValue => Search.Count > 0;

    private static bool IsFoldedAsciiLetter(byte value) => (uint)(value - (byte)'a') <= 'z' - 'a';

    public bool TryFindNextCandidate(ReadOnlySpan<byte> input, ref PreparedMultiLiteralScanState state, out int candidateIndex)
    {
        candidateIndex = -1;
        if (!HasValue || (uint)state.NextStart > (uint)input.Length || ShortestLength == int.MaxValue)
        {
            return false;
        }

        if (state.ScanIndex != 0)
        {
            var pendingMask = (uint)state.ScanIndex;
            var lane = BitOperations.TrailingZeroCount(pendingMask);
            pendingMask &= pendingMask - 1;
            candidateIndex = state.AutomatonState + lane;
            state = new PreparedMultiLiteralScanState(state.NextStart, (int)pendingMask, state.AutomatonState);
            return true;
        }

        var maxStart = input.Length - ShortestLength;
        var baseIndex = state.NextStart;
        if (Avx512BW.IsSupported && MaskLength == 3 &&
            baseIndex <= maxStart - (Vector512<byte>.Count - 1))
        {
            var blockCount = (maxStart - baseIndex + 1) / Vector512<byte>.Count;
            var lowNibbleMask = Vector512.Create((byte)0x0F);
            var zero = Vector512<byte>.Zero;
            var offset0 = MaskOffsets[0];
            var offset1 = MaskOffsets[1];
            var offset2 = MaskOffsets[2];
            // Each offset is inside the shortest needle. All three spans
            // cover the same complete blocks of candidate starts.
            var blocks0 = MemoryMarshal.Cast<byte, Vector512<byte>>(input[(baseIndex + offset0)..])[..blockCount];
            var blocks1 = MemoryMarshal.Cast<byte, Vector512<byte>>(input[(baseIndex + offset1)..])[..blockCount];
            var blocks2 = MemoryMarshal.Cast<byte, Vector512<byte>>(input[(baseIndex + offset2)..])[..blockCount];
            var low0 = Vector512.Create(LowMaskVectors[0], LowMaskVectors[0]);
            var low1 = Vector512.Create(LowMaskVectors[1], LowMaskVectors[1]);
            var low2 = Vector512.Create(LowMaskVectors[2], LowMaskVectors[2]);
            var high0 = Vector512.Create(HighMaskVectors[0], HighMaskVectors[0]);
            var high1 = Vector512.Create(HighMaskVectors[1], HighMaskVectors[1]);
            var high2 = Vector512.Create(HighMaskVectors[2], HighMaskVectors[2]);
            var block = 0;
            // Exact three-scalar families select these continuation offsets.
            // The helper also checks the tables for other families with the same offsets.
            var wideMask = Avx512Vbmi.IsSupported && offset0 == 2 && offset1 == 5 && offset2 == 8
                ? FindContinuationBlock(blocks0, blocks1, blocks2, low0, low1, low2, high0, high1, high2, out block)
                : 0;
            if (wideMask == 0)
            {
                for (; block < blockCount; block++)
                {
                    var candidates = CreateAvx512Mask(blocks0[block], low0, high0, lowNibbleMask);
                    candidates &= CreateAvx512Mask(blocks1[block], low1, high1, lowNibbleMask);
                    if (Vector512.EqualsAll(candidates, zero)) continue;
                    candidates &= CreateAvx512Mask(blocks2[block], low2, high2, lowNibbleMask);
                    if (!Vector512.EqualsAll(candidates, zero))
                    {
                        wideMask = ~Vector512.ExtractMostSignificantBits(Vector512.Equals(candidates, zero));
                        break;
                    }
                }
            }
            if (wideMask != 0)
            {
                var matchMask = (uint)wideMask;
                var pendingBase = baseIndex + block * Vector512<byte>.Count;
                var nextStart = pendingBase + AvxLaneCount;
                if (matchMask == 0)
                {
                    matchMask = (uint)(wideMask >> AvxLaneCount);
                    pendingBase += AvxLaneCount;
                    nextStart += AvxLaneCount;
                }
                // Preserve the compact pending mask. A lower-half false
                // candidate can require rescanning the upper half later.
                var lane = BitOperations.TrailingZeroCount(matchMask);
                candidateIndex = pendingBase + lane;
                state = new PreparedMultiLiteralScanState(nextStart,
                    (int)(matchMask & (matchMask - 1)), pendingBase);
                return true;
            }
            baseIndex += blockCount * Vector512<byte>.Count;
        }
        if (Avx2.IsSupported)
        {
            var vectorLimit = maxStart - (AvxLaneCount - 1);
            var lowNibbleMask = Vector256.Create((byte)0x0F);
            var zero = Vector256<byte>.Zero;
            if (MaskLength == 3 && baseIndex <= vectorLimit)
            {
                // Exact and folded families reuse these immutable masks for the
                // complete scan. Admit their array entries once, before the loop;
                // input loads remain checked independently at each block.
                var offset0 = MaskOffsets[0];
                var offset1 = MaskOffsets[1];
                var offset2 = MaskOffsets[2];
                var low0 = LowMaskVectors[0];
                var low1 = LowMaskVectors[1];
                var low2 = LowMaskVectors[2];
                var high0 = HighMaskVectors[0];
                var high1 = HighMaskVectors[1];
                var high2 = HighMaskVectors[2];
                while (baseIndex <= vectorLimit)
                {
                    var candidates = CreateAvxMask(input, baseIndex + offset0,
                        low0, high0, lowNibbleMask);
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + offset1, low1, high1, lowNibbleMask));
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + offset2, low2, high2, lowNibbleMask));
                    if (!Vector256.EqualsAll(candidates, zero))
                    {
                        var matchMask = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(candidates, zero));
                        var lane = BitOperations.TrailingZeroCount(matchMask);
                        candidateIndex = baseIndex + lane;
                        state = new PreparedMultiLiteralScanState(
                            baseIndex + AvxLaneCount,
                            (int)(matchMask & ~(1U << lane)), baseIndex);
                        return true;
                    }
                    baseIndex += AvxLaneCount;
                }
            }
            else if (MaskLength == 4 && baseIndex <= vectorLimit)
            {
                var offset0 = MaskOffsets[0];
                var offset1 = MaskOffsets[1];
                var offset2 = MaskOffsets[2];
                var offset3 = MaskOffsets[3];
                var low0 = LowMaskVectors[0];
                var low1 = LowMaskVectors[1];
                var low2 = LowMaskVectors[2];
                var low3 = LowMaskVectors[3];
                var high0 = HighMaskVectors[0];
                var high1 = HighMaskVectors[1];
                var high2 = HighMaskVectors[2];
                var high3 = HighMaskVectors[3];
                while (baseIndex <= vectorLimit)
                {
                    var candidates = CreateAvxMask(input, baseIndex + offset0,
                        low0, high0, lowNibbleMask);
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + offset1, low1, high1, lowNibbleMask));
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + offset2, low2, high2, lowNibbleMask));
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + offset3, low3, high3, lowNibbleMask));
                    var matchMask = ~(uint)Avx2.MoveMask(Avx2.CompareEqual(candidates, zero));
                    if (matchMask != 0)
                    {
                        var lane = BitOperations.TrailingZeroCount(matchMask);
                        candidateIndex = baseIndex + lane;
                        state = new PreparedMultiLiteralScanState(
                            baseIndex + AvxLaneCount,
                            (int)(matchMask & ~(1U << lane)), baseIndex);
                        return true;
                    }
                    baseIndex += AvxLaneCount;
                }
            }
            else while (baseIndex <= vectorLimit)
            {
                var candidates = Vector256.Create((byte)0xFF);
                for (var offset = 0; offset < MaskLength; offset++)
                {
                    candidates = Avx2.And(candidates, CreateAvxMask(
                        input, baseIndex + MaskOffsets[offset], LowMaskVectors[offset],
                        HighMaskVectors[offset], lowNibbleMask));
                }

                var zeroMask = Avx2.MoveMask(Avx2.CompareEqual(candidates, zero));
                var matchMask = ~(uint)zeroMask;
                if (matchMask != 0)
                {
                    var lane = BitOperations.TrailingZeroCount(matchMask);
                    candidateIndex = baseIndex + lane;
                    state = new PreparedMultiLiteralScanState(
                        baseIndex + AvxLaneCount,
                        (int)(matchMask & ~(1U << lane)),
                        baseIndex);
                    return true;
                }

                baseIndex += AvxLaneCount;
            }
        }

        var sseVectorLimit = maxStart - (SseLaneCount - 1);
        var sseLowNibbleMask = Vector128.Create((byte)0x0F);
        var sseZero = Vector128<byte>.Zero;
        while (baseIndex <= sseVectorLimit)
        {
            var candidates = Vector128.Create((byte)0xFF);
            for (var offset = 0; offset < MaskLength; offset++)
            {
                var window = MemoryMarshal.Read<Vector128<byte>>(input[(baseIndex + MaskOffsets[offset])..]);
                var low = Sse2.And(window, sseLowNibbleMask);
                var high = Sse2.And(
                    Sse2.ShiftRightLogical(window.AsUInt16(), 4).AsByte(),
                    sseLowNibbleMask);
                var lowMask = Ssse3.Shuffle(LowMaskVectors[offset].GetLower(), low);
                var highMask = Ssse3.Shuffle(HighMaskVectors[offset].GetLower(), high);
                candidates = Sse2.And(candidates, Sse2.And(lowMask, highMask));
            }

            var zeroMask = Sse2.MoveMask(Sse2.CompareEqual(candidates, sseZero));
            var matchMask = (~zeroMask) & 0xFFFF;
            if (matchMask != 0)
            {
                var lane = BitOperations.TrailingZeroCount((uint)matchMask);
                candidateIndex = baseIndex + lane;
                state = new PreparedMultiLiteralScanState(
                    baseIndex + SseLaneCount,
                    matchMask & ~(1 << lane),
                    baseIndex);
                return true;
            }

            baseIndex += SseLaneCount;
        }

        while (baseIndex <= maxStart)
        {
            var relative = Search.IndexOf(input[baseIndex..]);
            if (relative < 0)
            {
                state = new PreparedMultiLiteralScanState(input.Length, 0, 0);
                return false;
            }

            var start = baseIndex + relative;
            if ((uint)start > (uint)maxStart)
            {
                state = new PreparedMultiLiteralScanState(input.Length, 0, 0);
                return false;
            }

            ulong candidates = ulong.MaxValue;
            for (var offset = 0; offset < MaskLength; offset++)
            {
                var value = input[start + MaskOffsets[offset]];
                var lowMask = LowMaskVectors[offset].GetLower().GetElement(value & 0xF);
                var highMask = HighMaskVectors[offset].GetLower().GetElement(value >> 4);
                candidates &= (ulong)(lowMask & highMask);
                if (candidates == 0)
                {
                    break;
                }
            }

            if (candidates != 0)
            {
                candidateIndex = start;
                state = new PreparedMultiLiteralScanState(start + 1, 0, 0);
                return true;
            }

            baseIndex = start + 1;
        }

        state = new PreparedMultiLiteralScanState(input.Length, 0, 0);
        return false;
    }

    private static ulong FindContinuationBlock(ReadOnlySpan<Vector512<byte>> blocks0,
        ReadOnlySpan<Vector512<byte>> blocks1, ReadOnlySpan<Vector512<byte>> blocks2,
        Vector512<byte> low0, Vector512<byte> low1, Vector512<byte> low2,
        Vector512<byte> high0, Vector512<byte> high1, Vector512<byte> high2, out int block)
    {
        block = 0;
        var zero = Vector512<byte>.Zero;
        var allowed = Vector128.Create((byte)0, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0);
        var allowedHalf = Vector256.Create(allowed, allowed);
        if (!Vector512.EqualsAll((high0 | high1 | high2) & ~Vector512.Create(allowedHalf, allowedHalf), zero))
            return 0;

        // All members fit one 64-byte lookup indexed by the low six bits.
        var selectors = Vector512.Create(
            Vector256.Create(Vector128.Create((byte)8), Vector128.Create((byte)9)),
            Vector256.Create(Vector128.Create((byte)10), Vector128.Create((byte)11)));
        low0 &= Avx512BW.Shuffle(high0, selectors);
        low1 &= Avx512BW.Shuffle(high1, selectors);
        low2 &= Avx512BW.Shuffle(high2, selectors);
        for (; block < blocks0.Length; block++)
        {
            var first = blocks0[block];
            var second = blocks1[block];
            var candidates = Avx512Vbmi.PermuteVar64x8(low0, first) & Avx512Vbmi.PermuteVar64x8(low1, second);
            if (Vector512.EqualsAll(candidates, zero)) continue;
            var third = blocks2[block];
            candidates &= Avx512Vbmi.PermuteVar64x8(low2, third);
            if (Vector512.EqualsAll(candidates, zero)) continue;

            // Validate the ignored high bits only on surviving blocks.
            var bit7 = Vector512.Create((byte)0x80);
            var bit6 = Vector512.Create((byte)0x40);
            candidates &= Vector512.Equals((first & second & third) & bit7, bit7) &
                Vector512.Equals((first | second | third) & bit6, zero);
            var mask = ~Vector512.ExtractMostSignificantBits(Vector512.Equals(candidates, zero));
            if (mask != 0) return mask;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> CreateAvx512Mask(
        Vector512<byte> window,
        Vector512<byte> lowMaskVector,
        Vector512<byte> highMaskVector,
        Vector512<byte> lowNibbleMask)
    {
        var low = window & lowNibbleMask;
        var high = Avx512BW.ShiftRightLogical(window.AsUInt16(), 4).AsByte() & lowNibbleMask;
        return Avx512BW.Shuffle(lowMaskVector, low) & Avx512BW.Shuffle(highMaskVector, high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> CreateAvxMask(
        ReadOnlySpan<byte> input,
        int inputOffset,
        Vector256<byte> lowMaskVector,
        Vector256<byte> highMaskVector,
        Vector256<byte> lowNibbleMask)
    {
        var window = MemoryMarshal.Read<Vector256<byte>>(input[inputOffset..]);
        var low = Avx2.And(window, lowNibbleMask);
        var high = Avx2.And(
            Avx2.ShiftRightLogical(window.AsUInt16(), 4).AsByte(),
            lowNibbleMask);
        var lowMask = Avx2.Shuffle(lowMaskVector, low);
        var highMask = Avx2.Shuffle(highMaskVector, high);
        return Avx2.And(lowMask, highMask);
    }
}

internal readonly partial struct PreparedMultiLiteralEarliestExactSearch
{
    public byte[][] Literals { get; }

    public int ShortestLength { get; }

    public int LongestLength { get; }

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        var best = int.MaxValue;
        for (var i = 0; i < Literals.Length; i++)
        {
            var found = AsciiSearch.IndexOfExact(input, Literals[i]);
            if ((uint)found >= (uint)best)
            {
                continue;
            }

            if (found < 0)
            {
                continue;
            }

            best = found;
            if (best == 0)
            {
                break;
            }
        }

        return best == int.MaxValue ? -1 : best;
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        var best = -1;
        for (var i = 0; i < Literals.Length; i++)
        {
            var found = input.LastIndexOf(Literals[i]);
            if (found > best)
            {
                best = found;
            }
        }

        return best;
    }

    public bool TryGetMatchedLiteralLength(ReadOnlySpan<byte> input, int index, out int matchedLength)
        => TryGetMatchedLiteralInfo(input, index, out matchedLength, out _);

    public bool TryGetMatchedLiteralInfo(ReadOnlySpan<byte> input, int index, out int matchedLength, out int literalId)
    {
        matchedLength = 0;
        literalId = -1;

        for (var i = 0; i < Literals.Length; i++)
        {
            var literal = Literals[i];
            if ((uint)index > (uint)input.Length || literal.Length > input.Length - index)
            {
                continue;
            }

            if (input.Slice(index, literal.Length).SequenceEqual(literal))
            {
                matchedLength = literal.Length;
                literalId = i;
                return true;
            }
        }

        return false;
    }

    public bool TryFindNextNonOverlappingLength(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength)
    {
        index = -1;
        matchedLength = 0;

        if ((uint)state.NextStart > (uint)input.Length || ShortestLength == int.MaxValue)
        {
            return false;
        }

        var slice = input[state.NextStart..];
        var bestRelative = int.MaxValue;
        var bestLength = 0;

        for (var i = 0; i < Literals.Length; i++)
        {
            var literal = Literals[i];
            var relative = AsciiSearch.IndexOfExact(slice, literal);
            if ((uint)relative >= (uint)bestRelative)
            {
                continue;
            }

            if (relative < 0)
            {
                continue;
            }

            bestRelative = relative;
            bestLength = literal.Length;
            if (bestRelative == 0)
            {
                break;
            }
        }

        if (bestRelative == int.MaxValue)
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + bestRelative;
        matchedLength = bestLength;
        state = new PreparedMultiLiteralScanState(index + matchedLength, index + matchedLength, 0);
        return true;
    }

    public bool TryFindNextCandidate(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int candidateIndex)
    {
        candidateIndex = -1;
        if (!TryFindNextNonOverlappingLength(input, ref state, out var index, out _))
        {
            return false;
        }

        candidateIndex = index;
        return true;
    }
}

internal readonly partial struct PreparedMultiLiteralAutomatonSearch
{
    private readonly byte[] _columns;
    private readonly int _columnShift;

    private PreparedMultiLiteralAutomatonSearch(int[] transitions, byte[] columns, int columnShift,
        int[] bestOutputOrders, int[] bestOutputLengths, int[] shortestOutputLengths, int shortestLength, int longestLength)
    {
        Transitions = transitions;
        _columns = columns;
        _columnShift = columnShift;
        BestOutputOrders = bestOutputOrders;
        BestOutputLengths = bestOutputLengths;
        ShortestOutputLengths = shortestOutputLengths;
        ShortestLength = shortestLength;
        LongestLength = longestLength;
    }

    public int[] Transitions { get; }

    public int[] BestOutputOrders { get; }

    public int[] BestOutputLengths { get; }

    public int[] ShortestOutputLengths { get; }

    public int ShortestLength { get; }

    public int LongestLength { get; }

    public int StateCount => BestOutputOrders.Length;

    internal int Advance(int state, byte value) => Transitions[(state << _columnShift) + _columns[value]];

    public int RootFanout
    {
        get
        {
            if (Transitions.Length == 0)
            {
                return 0;
            }

            var count = 0;
            var width = 1 << _columnShift;
            for (var column = 0; column < width; column++)
            {
                if (Transitions[column] != 0)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int OutputStateCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < BestOutputOrders.Length; i++)
            {
                if (BestOutputOrders[i] >= 0)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        return TryFindFirstMatch(input, out var index, out _, out _) ? index : -1;
    }

    public bool TryFindFirstMatch(ReadOnlySpan<byte> input, out int index, out int matchedLength, out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if (ShortestLength == int.MaxValue)
        {
            return false;
        }

        if (ShortestLength == 0)
        {
            index = 0;
            return true;
        }

        // Ordered alternation reports the lowest-order branch at the leftmost start, not the
        // first-ending match: keep scanning while a better match can still emerge, bounded by
        // the longest literal.
        var bestStart = int.MaxValue;
        var bestOrder = int.MaxValue;
        var bestReportedLength = 0;
        var bestLiteralId = -1;
        var state = 0;
        for (var i = 0; i < input.Length; i++)
        {
            state = Advance(state, input[i]);
            var bestLength = BestOutputLengths[state];
            if (bestLength > 0)
            {
                var candidateStart = i - bestLength + 1;
                var candidateOrder = BestOutputOrders[state];
                if (candidateStart < bestStart ||
                    (candidateStart == bestStart && candidateOrder < bestOrder))
                {
                    bestStart = candidateStart;
                    bestOrder = candidateOrder;
                    bestReportedLength = bestLength;
                    bestLiteralId = candidateOrder;
                }
            }

            if (bestOrder >= 0 && i - bestStart >= LongestLength - 1)
            {
                break;
            }
        }

        if (bestLiteralId < 0)
        {
            return false;
        }

        index = bestStart;
        matchedLength = bestReportedLength;
        literalId = bestLiteralId;
        return true;
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        if (ShortestLength == int.MaxValue)
        {
            return -1;
        }

        if (ShortestLength == 0)
        {
            return input.Length;
        }

        var lastIndex = -1;
        var state = 0;
        for (var i = 0; i < input.Length; i++)
        {
            state = Advance(state, input[i]);
            var shortest = ShortestOutputLengths[state];
            if (shortest != int.MaxValue)
            {
                var candidate = i - shortest + 1;
                if (candidate > lastIndex)
                {
                    lastIndex = candidate;
                }
            }
        }

        return lastIndex;
    }

    public bool TryGetMatchedLiteralInfo(ReadOnlySpan<byte> input, int index, out int matchedLength, out int literalId)
    {
        matchedLength = 0;
        literalId = -1;

        if (TryFindFirstMatch(input[index..], out var relative, out matchedLength, out literalId) && relative == 0)
        {
            return true;
        }

        matchedLength = 0;
        literalId = -1;
        return false;
    }

    public bool TryFindNextNonOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId,
        in PreparedByteSearch rootSearch = default)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if (ShortestLength == int.MaxValue || state.NextStart > input.Length)
        {
            return false;
        }

        if (ShortestLength == 0)
        {
            index = state.NextStart;
            state = new PreparedMultiLiteralScanState(Math.Min(input.Length, state.NextStart + 1), Math.Min(input.Length, state.NextStart + 1), 0);
            return true;
        }

        var scanIndex = state.ScanIndex;
        var automatonState = state.AutomatonState;
        if (scanIndex < state.NextStart)
        {
            scanIndex = state.NextStart;
            automatonState = 0;
        }

        // Ordered alternation reports the lowest-order branch at the leftmost start, not the
        // first-ending match: keep scanning while a better match can still emerge, bounded by
        // the longest literal.
        var bestStart = int.MaxValue;
        var bestOrder = int.MaxValue;
        var bestReportedLength = 0;
        var bestLiteralId = -1;
        var canSeekRoot = rootSearch.Count is > 0 and <= 5;
        for (var i = scanIndex; i < input.Length; i++)
        {
            automatonState = Advance(automatonState, input[i]);
            var bestLength = BestOutputLengths[automatonState];
            if (bestLength > 0)
            {
                var candidateStart = i - bestLength + 1;
                var candidateOrder = BestOutputOrders[automatonState];
                if (candidateStart < bestStart ||
                    (candidateStart == bestStart && candidateOrder < bestOrder))
                {
                    bestStart = candidateStart;
                    bestOrder = candidateOrder;
                    bestReportedLength = bestLength;
                    bestLiteralId = candidateOrder;
                }
            }

            if (bestOrder >= 0 && i - bestStart >= LongestLength - 1)
            {
                break;
            }

            // At the root, discarded bytes cannot start or extend a literal.
            // Once a result exists, keep the original lookahead for priority.
            if (canSeekRoot && automatonState == 0 && bestLiteralId < 0 && input.Length - i > 16)
            {
                var next = rootSearch.IndexOf(input[(i + 1)..]);
                if (next < 0) break;
                i += next;
            }
        }

        if (bestLiteralId < 0)
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, automatonState);
            return false;
        }

        index = bestStart;
        matchedLength = bestReportedLength;
        literalId = bestLiteralId;
        var nextStart = index + matchedLength;
        state = new PreparedMultiLiteralScanState(nextStart, nextStart, 0);
        return true;
    }

    public bool TryFindNextOverlappingMatch(
        ReadOnlySpan<byte> input,
        ref PreparedMultiLiteralScanState state,
        out int index,
        out int matchedLength,
        out int literalId)
    {
        index = -1;
        matchedLength = 0;
        literalId = -1;

        if ((uint)state.NextStart > (uint)input.Length)
        {
            return false;
        }

        if (!TryFindFirstMatch(input[state.NextStart..], out var relativeIndex, out matchedLength, out literalId))
        {
            state = new PreparedMultiLiteralScanState(input.Length, input.Length, 0);
            return false;
        }

        index = state.NextStart + relativeIndex;
        state = PreparedMultiLiteralScanState.AfterOverlappingMatch(index);
        return true;
    }

}

internal readonly record struct PreparedMultiLiteralScanState(int NextStart, int ScanIndex, int AutomatonState)
{
    /// <summary>
    /// Advances one byte from the match start, rather than from its end, and resets backend scan state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PreparedMultiLiteralScanState AfterOverlappingMatch(int matchIndex) =>
        new(matchIndex + 1, matchIndex + 1, 0);
}

internal readonly partial struct PreparedMultiLiteralTrieSearch
{
    // Keep the shared arrays behind one reference so other portfolios do not
    // pay for additional fields when they carry an empty trie.
    private sealed class Storage(PreparedMultiLiteralTrieNode[] nodes, byte[] keys, int[] children)
    {
        internal readonly PreparedMultiLiteralTrieNode[] Nodes = nodes;
        internal readonly byte[] Keys = keys;
        internal readonly int[] Children = children;
    }

    private readonly Storage? _storage;

    private PreparedMultiLiteralTrieSearch(
        PreparedByteSearch rootSearch,
        int[] rootMap,
        Storage? storage,
        int shortestLength)
    {
        RootSearch = rootSearch;
        RootMap = rootMap;
        _storage = storage;
        ShortestLength = shortestLength;
    }

    public PreparedByteSearch RootSearch { get; }

    public int[] RootMap { get; }

    public int ShortestLength { get; }

    internal int StateCount => _storage?.Nodes.Length ?? 0;
    internal ReadOnlySpan<PreparedMultiLiteralTrieNode> Nodes => _storage?.Nodes;
    internal ReadOnlySpan<byte> Keys => _storage?.Keys;
    internal ReadOnlySpan<int> Children => _storage?.Children;

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        if (ShortestLength == int.MaxValue)
        {
            return -1;
        }

        if (ShortestLength == 0)
        {
            return 0;
        }

        var index = 0;
        while (index <= input.Length - ShortestLength)
        {
            var relative = RootSearch.IndexOf(input[index..]);
            if (relative < 0)
            {
                return -1;
            }

            var candidate = index + relative;
            if (TryGetMatchedLiteralLength(input, candidate, out _))
            {
                return candidate;
            }

            index = candidate + 1;
        }

        return -1;
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        if (ShortestLength == int.MaxValue)
        {
            return -1;
        }

        if (ShortestLength == 0)
        {
            return input.Length;
        }

        for (var end = input.Length - ShortestLength + 1; end > 0;)
        {
            var relative = RootSearch.LastIndexOf(input[..end]);
            if (relative < 0)
            {
                return -1;
            }

            if (TryGetMatchedLiteralLength(input, relative, out _))
            {
                return relative;
            }

            end = relative;
        }

        return -1;
    }

    public bool TryGetMatchedLiteralLength(ReadOnlySpan<byte> input, int index, out int matchedLength)
    {
        return TryGetMatchedLiteralInfo(input, index, out matchedLength, out _);
    }

    public bool TryGetMatchedLiteralInfo(ReadOnlySpan<byte> input, int index, out int matchedLength, out int literalId)
    {
        matchedLength = 0;
        literalId = -1;
        if ((uint)index >= (uint)input.Length || index > input.Length - ShortestLength)
        {
            return false;
        }

        var rootChild = RootMap[input[index]];
        if (rootChild < 0)
        {
            return false;
        }

        var nodeIndex = rootChild;
        var bestOrder = -1;
        var bestLength = 0;
        var offset = 1;
        var storage = _storage!;
        var nodes = storage.Nodes;
        var keys = storage.Keys;
        var children = storage.Children;
        while (true)
        {
            var node = nodes[nodeIndex];
            if (node.TerminalOrder >= 0 && (bestOrder < 0 || node.TerminalOrder < bestOrder))
            {
                bestOrder = node.TerminalOrder;
                bestLength = node.TerminalLength;
            }

            if (index + offset >= input.Length)
            {
                break;
            }

            var edge = keys.AsSpan(node.EdgeStart, node.EdgeCount).BinarySearch(input[index + offset]);
            if (edge < 0)
            {
                break;
            }

            nodeIndex = children[node.EdgeStart + edge];
            offset++;
        }

        if (bestOrder < 0)
        {
            return false;
        }

        matchedLength = bestLength;
        literalId = bestOrder;
        return true;
    }

}

internal readonly record struct PreparedMultiLiteralTrieNode(int EdgeStart, int EdgeCount, int TerminalOrder, int TerminalLength);
