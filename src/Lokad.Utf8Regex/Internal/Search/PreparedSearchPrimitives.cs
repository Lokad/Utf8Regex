using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
#if NET
using System.Runtime.Intrinsics;
#endif

namespace Lokad.Utf8Regex.Internal.Search;

internal enum PreparedExactSearchTier : byte
{
    None = 0,
    ShortFirstByte = 1,
    MediumLastByte = 2,
    SpanIndexOf = 3,
}


internal readonly struct PreparedByteSearch
{
    private readonly byte[] _values;

    private PreparedByteSearch(byte[] values, PreparedByteSet? byteSet)
    {
        _values = values;
        ByteSet = byteSet;
    }

    public int Count => _values?.Length ?? 0;

    public ReadOnlySpan<byte> Values => _values ?? [];
    public bool Contains(byte value) => ByteSet is { } set ? set.Contains(value) : Values.Contains(value);

    private PreparedByteSet? ByteSet { get; }

    public static PreparedByteSearch Create(params byte[] values)
        => Create(values.AsSpan());

    internal static PreparedByteSearch Create(ReadOnlySpan<byte> values, Utf8ConstructionBudget? budget = null)
    {
        if (values.IsEmpty) return FromOwnedValues([], null);
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            var owned = budget.AllocateArray<byte>(values.Length, false);
            budget.Checkpoint();
            values.CopyTo(owned);
            var result = FromOwnedValues(owned, owned.Length > 5 ? PreparedByteSet.CreateOwned(owned, budget) : null);
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    // Owned preparation supplies an immutable array with independent admission.
    // The reusable kernel has no dependency on a flavor's construction owner.
    internal static PreparedByteSearch FromOwnedValues(byte[] values, PreparedByteSet? byteSet) => new(values, byteSet);

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        return _values.Length switch
        {
            0 => -1,
            1 => input.IndexOf(_values[0]),
            2 => input.IndexOfAny(_values[0], _values[1]),
            3 => input.IndexOfAny(_values[0], _values[1], _values[2]),
            4 or 5 => input.IndexOfAny(_values),
            _ => GetRequiredByteSet().IndexOf(input),
        };
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        return _values.Length switch
        {
            0 => -1,
            1 => input.LastIndexOf(_values[0]),
            2 => input.LastIndexOfAny(_values[0], _values[1]),
            3 => input.LastIndexOfAny(_values[0], _values[1], _values[2]),
            4 or 5 => input.LastIndexOfAny(_values),
            _ => GetRequiredByteSet().LastIndexOf(input),
        };
    }

    private PreparedByteSet GetRequiredByteSet()
        => ByteSet ?? throw new InvalidOperationException("A large byte search requires a prepared byte set.");
}

internal readonly struct PreparedSubstringSearch
{
    private readonly byte[]? _foldedNeedle;
    private readonly int[]? _ignoreCaseShiftTable;
    private readonly int _ignoreCasePreferredCompareIndex;
    private readonly PreparedExactSearchTier _exactTier;
    private readonly AsciiAnchorSelection _exactAnchors;

    public PreparedSubstringSearch(byte[] needle, bool ignoreCase)
    {
        this = default;
        Needle = needle;
        IgnoreCase = ignoreCase;
        _exactTier = !ignoreCase ? DetermineExactTier(needle.Length) : PreparedExactSearchTier.None;
        _ignoreCasePreferredCompareIndex = -1;

        // Larger kernels borrow the needle without preparation. Exact short
        // needles can prepare anchors within this bounded inspection window.
        if (needle.Length <= 1 || !ignoreCase &&
            (needle.Length is not (>= 4 and <= 16) &&
             (needle.Length is not (>= 17 and <= 32) || needle[0] < 0xE0)))
            return;

        if (!ignoreCase)
        {
            // Exact anchor selection retains only offsets. Borrow any active
            // interruption and depth authority without a rollback scope.
            var budget = Utf8ConstructionScope.IsActive ? Utf8ConstructionScope.CurrentBudget : null;
            budget?.EnterDepth();
            try
            {
                budget?.Checkpoint();
                if (needle.Length <= 16 && AsciiSearch.TryGetDotNetLikeAsciiAnchorSelection(needle, false, out var anchors))
                    _exactAnchors = anchors;
                else if (needle.Length > 16)
                {
                    // A two-byte lead can distinguish a mixed-width UTF-8
                    // literal from surrounding wider scalars. Keep the first
                    // byte too, by borrowing a BCL prefix search below.
                    for (var index = 1; index < needle.Length - 1; index++)
                        if (needle[index] is >= 0xC2 and < 0xE0)
                        { _exactAnchors = new(index, 0); break; }
                }
            }
            finally { budget?.LeaveDepth(); }
            return;
        }

        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget; owner.EnterDepth();
        try
        {
            // The caller already owns the immutable needle. A canonical folded
            // needle can be borrowed; uppercase ASCII needs one final owned copy.
            owner.Checkpoint();
            var foldedNeedle = needle;
            if (needle.AsSpan().IndexOfAnyInRange((byte)'A', (byte)'Z') >= 0)
            {
                foldedNeedle = owner.AllocateArray<byte>(needle.Length, false);
                owner.Checkpoint();
                for (var i = 0; i < needle.Length; i++)
                    foldedNeedle[i] = AsciiSearch.FoldCase(needle[i]);
            }
            _foldedNeedle = foldedNeedle;

            // Forward searches of up to eight bytes use the short kernel.
            // Reverse searches still need folded bytes, but never the shift table.
            if (needle.Length >= 9)
            {
                var shifts = owner.AllocateArray<int>(256, false);
                owner.Checkpoint();
                shifts.AsSpan().Fill(needle.Length);
                owner.Checkpoint();
                for (var i = 0; i < needle.Length - 1; i++)
                    shifts[foldedNeedle[i]] = needle.Length - 1 - i;
                _ignoreCaseShiftTable = shifts;
                _ignoreCasePreferredCompareIndex = GetPreferredCompareIndex(foldedNeedle, foldedNeedle[0], needle.Length - 1, owner);
            }
            construction.Complete();
        }
        finally { owner.LeaveDepth(); }
    }

    public byte[] Needle { get; }

    public bool IgnoreCase { get; }

    public int Length => Needle.Length;

    internal bool HasExactAnchors => _exactAnchors.Anchor2 > 0;

    internal int GetExactCountAnchor(int inputLength) =>
        Length > 16 && inputLength >= 256 ? _exactAnchors.Anchor2 : 0;

    public int IndexOf(ReadOnlySpan<byte> input)
    {
        return IgnoreCase
            ? IndexOfIgnoreCase(input)
            : IndexOfExactPrepared(input);
    }

    public int LastIndexOf(ReadOnlySpan<byte> input)
    {
        return IgnoreCase
            ? LastIndexOfIgnoreCase(input)
            : LastIndexOfExactPrepared(input);
    }

    internal int Count(ReadOnlySpan<byte> input)
    {
        if (Length == 0) throw new InvalidOperationException("Prepared counting requires a nonempty needle.");
#if NET
        if (IgnoreCase && Length >= 9 && input.Length >= 256 && input.Length - Length >= Vector512<byte>.Count - 1 &&
            Vector512.IsHardwareAccelerated && _foldedNeedle is { } foldedNeedle &&
            foldedNeedle[0] < 128 && foldedNeedle[_ignoreCasePreferredCompareIndex] < 128)
            return ScanFoldedVector512(input, foldedNeedle, _ignoreCasePreferredCompareIndex, firstOnly: false);
#endif

        // The runtime keeps a complete sequence search in flight. Prepared
        // single-byte anchors can produce many more candidates for these lengths.
        if (!IgnoreCase && Length is >= 5 and <= 16) return CountExactSequence(input, Needle);

        var count = 0;
        var index = 0;
        while (index <= input.Length - Length)
        {
            var found = IgnoreCase
                ? IndexOfIgnoreCase(input[index..])
                : _exactAnchors.Anchor2 > 0
                    ? IndexOfExactPrepared(input[index..])
                    : AsciiSearch.IndexOfExact(input[index..], Needle);
            if (found < 0)
            {
                return count;
            }

            count++;
            index += found + Length;
        }

        return count;
    }

    internal static int CountExactSequence(ReadOnlySpan<byte> input, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty) throw new InvalidOperationException("Exact sequence counting requires a nonempty needle.");
        var count = 0;
        while (input.Length >= needle.Length)
        {
            var found = input.IndexOf(needle);
            if (found < 0) break;
            count++;
            input = input[(found + needle.Length)..];
        }
        return count;
    }

    private static PreparedExactSearchTier DetermineExactTier(int length)
    {
        return length switch
        {
            <= 2 => PreparedExactSearchTier.None,
            3 => PreparedExactSearchTier.SpanIndexOf,
            <= 8 => PreparedExactSearchTier.ShortFirstByte,
            <= 16 => PreparedExactSearchTier.MediumLastByte,
            _ => PreparedExactSearchTier.SpanIndexOf,
        };
    }

    private int IndexOfExactPrepared(ReadOnlySpan<byte> input)
    {
        if (_exactAnchors.Anchor2 > 0)
        {
            return IndexOfExactAnchored(input);
        }

        return _exactTier switch
        {
            PreparedExactSearchTier.ShortFirstByte => IndexOfExactFirstByteThenTail(input),
            PreparedExactSearchTier.MediumLastByte => IndexOfExactLastByteThenHead(input),
            PreparedExactSearchTier.SpanIndexOf => input.IndexOf(Needle),
            _ => AsciiSearch.IndexOfExact(input, Needle),
        };
    }

    private int LastIndexOfExactPrepared(ReadOnlySpan<byte> input)
    {
        if (_exactAnchors.Anchor2 > 0)
        {
            return LastIndexOfExactAnchored(input);
        }

        return _exactTier switch
        {
            PreparedExactSearchTier.ShortFirstByte => LastIndexOfExactFirstByteThenTail(input),
            PreparedExactSearchTier.MediumLastByte => LastIndexOfExactLastByteThenHead(input),
            PreparedExactSearchTier.SpanIndexOf => input.LastIndexOf(Needle),
            _ => AsciiSearch.LastIndexOfExact(input, Needle),
        };
    }

    private int IndexOfExactAnchored(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var anchor2 = _exactAnchors.Anchor2;
        if (Needle.Length > 16)
        {
            // Every complete match contains this prefix. After the first false
            // candidate, retain the ordinary BCL search for the remainder.
            var prefixLength = anchor2 + 1;
            var candidate = input[..(input.Length - Needle.Length + prefixLength)]
                .IndexOf(Needle.AsSpan(0, prefixLength));
            if (candidate < 0 || input.Slice(candidate, Needle.Length).SequenceEqual(Needle)) return candidate;
            var next = candidate + 1;
            var relative = input[next..].IndexOf(Needle);
            return relative < 0 ? -1 : next + relative;
        }
        var anchor2Byte = Needle[anchor2];
        var anchor3 = _exactAnchors.Anchor3;
        var maxStart = input.Length - Needle.Length;
        var searchFrom = anchor2;

        while (searchFrom < input.Length)
        {
            var relative = input[searchFrom..].IndexOf(anchor2Byte);
            if (relative < 0)
            {
                return -1;
            }

            var anchorPosition = searchFrom + relative;
            var candidate = anchorPosition - anchor2;
            searchFrom = anchorPosition + 1;

            if ((uint)candidate > (uint)maxStart)
            {
                continue;
            }

            if (anchor3 > 0 && input[candidate + anchor3] != Needle[anchor3])
            {
                continue;
            }

            if (input.Slice(candidate, Needle.Length).SequenceEqual(Needle))
            {
                return candidate;
            }
        }

        return -1;
    }

    private int LastIndexOfExactAnchored(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var anchor2 = _exactAnchors.Anchor2;
        if (Needle.Length > 16)
        {
            var prefixLength = anchor2 + 1;
            var candidate = input[..(input.Length - Needle.Length + prefixLength)]
                .LastIndexOf(Needle.AsSpan(0, prefixLength));
            if (candidate < 0 || input.Slice(candidate, Needle.Length).SequenceEqual(Needle)) return candidate;
            return input[..(candidate + Needle.Length - 1)].LastIndexOf(Needle);
        }
        var anchor2Byte = Needle[anchor2];
        var anchor3 = _exactAnchors.Anchor3;
        var maxStart = input.Length - Needle.Length;
        var maxAnchorPosition = maxStart + anchor2;
        var endExclusive = maxAnchorPosition + 1;

        while (endExclusive > anchor2)
        {
            var anchorPosition = input[..endExclusive].LastIndexOf(anchor2Byte);
            if (anchorPosition < 0)
            {
                return -1;
            }

            var candidate = anchorPosition - anchor2;
            endExclusive = anchorPosition;

            if ((uint)candidate > (uint)maxStart)
            {
                continue;
            }

            if (anchor3 > 0 && input[candidate + anchor3] != Needle[anchor3])
            {
                continue;
            }

            if (input.Slice(candidate, Needle.Length).SequenceEqual(Needle))
            {
                return candidate;
            }
        }

        return -1;
    }

    private int IndexOfExactFirstByteThenTail(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var searchFrom = 0;
        var firstByte = Needle[0];
        while (searchFrom <= input.Length - Needle.Length)
        {
            var relative = input[searchFrom..].IndexOf(firstByte);
            if (relative < 0)
            {
                return -1;
            }

            var candidate = searchFrom + relative;
            if (candidate <= input.Length - Needle.Length &&
                input.Slice(candidate, Needle.Length).SequenceEqual(Needle))
            {
                return candidate;
            }

            searchFrom = candidate + 1;
        }

        return -1;
    }

    private int IndexOfExactLastByteThenHead(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var lastOffset = Needle.Length - 1;
        var lastByte = Needle[lastOffset];
        var searchFrom = lastOffset;
        while (searchFrom < input.Length)
        {
            var relative = input[searchFrom..].IndexOf(lastByte);
            if (relative < 0)
            {
                return -1;
            }

            var candidateEnd = searchFrom + relative;
            var candidateStart = candidateEnd - lastOffset;
            if (input.Slice(candidateStart, Needle.Length).SequenceEqual(Needle))
            {
                return candidateStart;
            }

            searchFrom = candidateEnd + 1;
        }

        return -1;
    }

    private int LastIndexOfExactFirstByteThenTail(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var firstByte = Needle[0];
        var endExclusive = input.Length - Needle.Length + 1;
        while (endExclusive > 0)
        {
            var relative = input[..endExclusive].LastIndexOf(firstByte);
            if (relative < 0)
            {
                return -1;
            }

            if (input.Slice(relative, Needle.Length).SequenceEqual(Needle))
            {
                return relative;
            }

            endExclusive = relative;
        }

        return -1;
    }

    private int LastIndexOfExactLastByteThenHead(ReadOnlySpan<byte> input)
    {
        if (input.Length < Needle.Length)
        {
            return -1;
        }

        var lastOffset = Needle.Length - 1;
        var lastByte = Needle[lastOffset];
        var endExclusive = input.Length;
        while (endExclusive >= Needle.Length)
        {
            var relative = input[..endExclusive].LastIndexOf(lastByte);
            if (relative < 0)
            {
                return -1;
            }

            var candidateStart = relative - lastOffset;
            if (candidateStart >= 0 &&
                input.Slice(candidateStart, Needle.Length).SequenceEqual(Needle))
            {
                return candidateStart;
            }

            endExclusive = relative;
        }

        return -1;
    }

    private int IndexOfIgnoreCase(ReadOnlySpan<byte> input)
    {
        if (Needle.Length == 0)
        {
            return 0;
        }

        if (Needle.Length <= 8)
        {
            return AsciiSearch.IndexOfIgnoreCase(input, Needle);
        }

        // Every longer ignore-case needle leaves construction with folded bytes,
        // a shift table and a preferred index strictly inside the needle.
        var foldedNeedle = _foldedNeedle!;
        if (TryIndexOfIgnoreCaseFirstLastVector(input, foldedNeedle, _ignoreCasePreferredCompareIndex, out var vectorIndex))
        {
            return vectorIndex;
        }

        return IndexOfIgnoreCaseHorspool(input, foldedNeedle, _ignoreCaseShiftTable!);
    }

    private static bool TryIndexOfIgnoreCaseFirstLastVector(ReadOnlySpan<byte> input, ReadOnlySpan<byte> foldedNeedle, int preferredCompareIndex, out int index)
    {
        index = -1;

#if NET
        var needleLength = foldedNeedle.Length;
        if (needleLength > input.Length)
        {
            return true;
        }

        var lastIndex = needleLength - 1;
        var firstFolded = foldedNeedle[0];
        var compareFolded = foldedNeedle[preferredCompareIndex];
        if (firstFolded > 0x7f || compareFolded > 0x7f)
        {
            return false;
        }
        if (Vector512.IsHardwareAccelerated && input.Length - lastIndex >= Vector512<byte>.Count)
        {
            index = ScanFoldedVector512(input, foldedNeedle, preferredCompareIndex, firstOnly: true);
            return true;
        }

        var maxCandidateStart = input.Length - needleLength;
        // Only letters fold. Punctuation anchors must retain exact byte equality:
        // setting their case bit would also admit aliases such as NUL for space.
        var firstCaseMask = firstFolded is >= (byte)'a' and <= (byte)'z' ? (byte)0x20 : (byte)0;
        var compareCaseMask = compareFolded is >= (byte)'a' and <= (byte)'z' ? (byte)0x20 : (byte)0;
        if (Vector256.IsHardwareAccelerated && input.Length - lastIndex >= Vector256<byte>.Count)
        {
            var firstMask = Vector256.Create(firstCaseMask);
            var compareMask = Vector256.Create(compareCaseMask);
            var firstVector = Vector256.Create(firstFolded);
            var compareVector = Vector256.Create(compareFolded);
            nint offset = 0;
            var searchLimit = input.Length - preferredCompareIndex;
            var finalVectorOffset = searchLimit - Vector256<byte>.Count;

            while (offset <= finalVectorOffset)
            {
                var firstCompare = Vector256.Equals(
                    firstVector,
                    Vector256.BitwiseOr(MemoryMarshal.Read<Vector256<byte>>(input[(int)offset..]), firstMask));
                var preferredCompare = Vector256.Equals(
                    compareVector,
                    Vector256.BitwiseOr(MemoryMarshal.Read<Vector256<byte>>(input[((int)offset + preferredCompareIndex)..]), compareMask));
                var candidates = (firstCompare & preferredCompare).ExtractMostSignificantBits();
                while (candidates != 0)
                {
                    var candidateOffset = BitOperations.TrailingZeroCount(candidates);
                    var candidate = (int)(offset + candidateOffset);
                    if (candidate <= maxCandidateStart &&
                        MatchesFoldedTailPreferred(input, candidate, foldedNeedle, preferredCompareIndex))
                    {
                        index = candidate;
                        return true;
                    }

                    candidates &= candidates - 1;
                }

                offset += Vector256<byte>.Count;
                if (offset > finalVectorOffset && offset < searchLimit)
                {
                    offset = finalVectorOffset;
                }
            }

            return true;
        }

        if (Vector128.IsHardwareAccelerated && input.Length - lastIndex >= Vector128<byte>.Count)
        {
            var firstMask = Vector128.Create(firstCaseMask);
            var compareMask = Vector128.Create(compareCaseMask);
            var firstVector = Vector128.Create(firstFolded);
            var compareVector = Vector128.Create(compareFolded);
            nint offset = 0;
            var searchLimit = input.Length - preferredCompareIndex;
            var finalVectorOffset = searchLimit - Vector128<byte>.Count;

            while (offset <= finalVectorOffset)
            {
                var firstCompare = Vector128.Equals(
                    firstVector,
                    Vector128.BitwiseOr(MemoryMarshal.Read<Vector128<byte>>(input[(int)offset..]), firstMask));
                var preferredCompare = Vector128.Equals(
                    compareVector,
                    Vector128.BitwiseOr(MemoryMarshal.Read<Vector128<byte>>(input[((int)offset + preferredCompareIndex)..]), compareMask));
                uint candidates = (firstCompare & preferredCompare).ExtractMostSignificantBits();
                while (candidates != 0)
                {
                    var candidateOffset = BitOperations.TrailingZeroCount(candidates);
                    var candidate = (int)(offset + candidateOffset);
                    if (candidate <= maxCandidateStart &&
                        MatchesFoldedTailPreferred(input, candidate, foldedNeedle, preferredCompareIndex))
                    {
                        index = candidate;
                        return true;
                    }

                    candidates &= candidates - 1;
                }

                offset += Vector128<byte>.Count;
                if (offset > finalVectorOffset && offset < searchLimit)
                {
                    offset = finalVectorOffset;
                }
            }

            return true;
        }
#endif

        return false;
    }

#if NET
    private static int ScanFoldedVector512(ReadOnlySpan<byte> input, ReadOnlySpan<byte> foldedNeedle,
        int preferredCompareIndex, bool firstOnly)
    {
        var firstFolded = foldedNeedle[0];
        var compareFolded = foldedNeedle[preferredCompareIndex];
        var firstMask = Vector512.Create(firstFolded is >= (byte)'a' and <= (byte)'z' ? (byte)0x20 : (byte)0);
        var compareMask = Vector512.Create(compareFolded is >= (byte)'a' and <= (byte)'z' ? (byte)0x20 : (byte)0);
        var firstVector = Vector512.Create(firstFolded);
        var compareVector = Vector512.Create(compareFolded);
        var preferredInput = input[preferredCompareIndex..];
        var preferredBlocks = MemoryMarshal.Cast<byte, Vector512<byte>>(preferredInput);
        var firstBlocks = MemoryMarshal.Cast<byte, Vector512<byte>>(input)[..preferredBlocks.Length];
        var nextStart = 0;
        var result = firstOnly ? -1 : 0;

        for (var block = 0; block < preferredBlocks.Length; block++)
        {
            var firstCompare = Vector512.Equals(firstVector, firstBlocks[block] | firstMask);
            var preferredCompare = Vector512.Equals(compareVector, preferredBlocks[block] | compareMask);
            var candidates = (firstCompare & preferredCompare).ExtractMostSignificantBits();
            if (candidates != 0 && ConfirmFoldedCandidates(input, foldedNeedle, preferredCompareIndex,
                block * Vector512<byte>.Count, candidates, firstOnly, ref nextStart, ref result)) return result;
        }

        if (preferredInput.Length % Vector512<byte>.Count != 0)
        {
            // Borrow the last complete windows to cover the remaining starts.
            // Skip the lanes that belong to previous blocks and any counted match.
            var offset = preferredInput.Length - Vector512<byte>.Count;
            var first = MemoryMarshal.Read<Vector512<byte>>(input[offset..]);
            var preferred = MemoryMarshal.Read<Vector512<byte>>(preferredInput[offset..]);
            var candidates = (Vector512.Equals(firstVector, first | firstMask) &
                Vector512.Equals(compareVector, preferred | compareMask)).ExtractMostSignificantBits();
            nextStart = Math.Max(nextStart, preferredBlocks.Length * Vector512<byte>.Count);
            ConfirmFoldedCandidates(input, foldedNeedle, preferredCompareIndex, offset, candidates,
                firstOnly, ref nextStart, ref result);
        }
        return result;
    }

    private static bool ConfirmFoldedCandidates(ReadOnlySpan<byte> input, ReadOnlySpan<byte> foldedNeedle,
        int preferredCompareIndex, int offset, ulong candidates, bool firstOnly, ref int nextStart, ref int result)
    {
        while (candidates != 0)
        {
            var candidate = offset + BitOperations.TrailingZeroCount(candidates);
            if (candidate >= nextStart && candidate <= input.Length - foldedNeedle.Length &&
                MatchesFoldedTailPreferred(input, candidate, foldedNeedle, preferredCompareIndex))
            {
                if (firstOnly)
                {
                    result = candidate;
                    return true;
                }
                result++;
                nextStart = candidate + foldedNeedle.Length;
            }
            candidates &= candidates - 1;
        }
        return false;
    }
#endif

    private static int IndexOfIgnoreCaseHorspool(ReadOnlySpan<byte> input, ReadOnlySpan<byte> foldedNeedle, int[] shiftTable)
    {
        var needleLength = foldedNeedle.Length;
        var lastIndex = needleLength - 1;
        var index = 0;
        while (index <= input.Length - needleLength)
        {
            var foldedTail = AsciiSearch.FoldCase(input[index + lastIndex]);
            if (foldedTail == foldedNeedle[lastIndex] &&
                AsciiSearch.MatchesFoldedIgnoreCase(input.Slice(index, needleLength), foldedNeedle))
            {
                return index;
            }

            index += shiftTable[foldedTail];
        }

        return -1;
    }

    private int LastIndexOfIgnoreCase(ReadOnlySpan<byte> input)
    {
        if (Needle.Length == 0)
        {
            return input.Length;
        }

        if (Needle.Length == 1)
        {
            return AsciiSearch.LastIndexOfIgnoreCase(input, Needle);
        }

        var foldedNeedle = _foldedNeedle!;
        if (!AsciiSearch.TryGetCaseVariants(Needle[0], out var firstLower, out var firstUpper))
        {
            for (var end = input.Length - Needle.Length + 1; end > 0;)
            {
                var relative = input[..end].LastIndexOf(firstLower);
                if (relative < 0)
                {
                    return -1;
                }

                if (MatchesFoldedTail(input, relative, foldedNeedle))
                {
                    return relative;
                }

                end = relative;
            }

            return -1;
        }

        for (var end = input.Length - Needle.Length + 1; end > 0;)
        {
            var relative = input[..end].LastIndexOfAny(firstLower, firstUpper);
            if (relative < 0)
            {
                return -1;
            }

            if (MatchesFoldedTail(input, relative, foldedNeedle))
            {
                return relative;
            }

            end = relative;
        }

        return -1;
    }

    private static bool MatchesFoldedTail(ReadOnlySpan<byte> input, int index, ReadOnlySpan<byte> foldedNeedle)
    {
        if (index + foldedNeedle.Length > input.Length)
        {
            return false;
        }

        if (foldedNeedle.Length is >= 9 and <= 16)
        {
            return AsciiSearch.MatchesFoldedIgnoreCaseLength9To16(input.Slice(index, foldedNeedle.Length), foldedNeedle);
        }

        for (var i = 1; i < foldedNeedle.Length; i++)
        {
            if (AsciiSearch.FoldCase(input[index + i]) != foldedNeedle[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesFoldedTailPreferred(ReadOnlySpan<byte> input, int index, ReadOnlySpan<byte> foldedNeedle, int preferredIndex)
    {
        if (index + foldedNeedle.Length > input.Length)
        {
            return false;
        }

        if (foldedNeedle.Length is >= 9 and <= 16)
        {
            return AsciiSearch.MatchesFoldedIgnoreCaseLength9To16(input.Slice(index, foldedNeedle.Length), foldedNeedle);
        }

        var suffixIndex = preferredIndex + 1;
        if (suffixIndex < foldedNeedle.Length &&
            !AsciiSearch.MatchesFoldedIgnoreCase(
                input.Slice(index + suffixIndex, foldedNeedle.Length - suffixIndex),
                foldedNeedle[suffixIndex..]))
        {
            return false;
        }

        if (preferredIndex > 1 &&
            !AsciiSearch.MatchesFoldedIgnoreCase(
                input.Slice(index + 1, preferredIndex - 1),
                foldedNeedle[1..preferredIndex]))
        {
            return false;
        }

        return true;
    }

    private static int GetPreferredCompareIndex(ReadOnlySpan<byte> foldedNeedle, byte firstFolded, int lastIndex,
        Utf8ConstructionBudget owner)
    {
        owner.Checkpoint();
        if (AsciiSearch.TryGetDotNetLikeAsciiAnchorSelection(foldedNeedle, ignoreCase: true, out var anchors) &&
            anchors.Anchor2 > 0)
        {
            return anchors.Anchor2;
        }

        owner.Checkpoint();
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        owner.Checkpoint();
        for (var i = 0; i < foldedNeedle.Length; i++)
        {
            counts[foldedNeedle[i]]++;
        }

        var compareIndex = -1;
        var rarestCount = int.MaxValue;
        var bestRarityScore = int.MinValue;
        owner.Checkpoint();
        for (var i = 1; i < foldedNeedle.Length; i++)
        {
            if (foldedNeedle[i] == firstFolded)
            {
                continue;
            }

            var count = counts[foldedNeedle[i]];
            var rarityScore = GetStaticIgnoreCaseRarityScore(foldedNeedle[i]);
            if (count < rarestCount ||
                (count == rarestCount && rarityScore > bestRarityScore) ||
                (count == rarestCount && rarityScore == bestRarityScore && i > compareIndex))
            {
                rarestCount = count;
                bestRarityScore = rarityScore;
                compareIndex = i;
            }
        }

        return compareIndex >= 0 ? compareIndex : lastIndex;
    }

    private static int GetStaticIgnoreCaseRarityScore(byte folded)
    {
        return (int)(AsciiSearch.GetDotNetLikeAsciiFrequency(folded) * -1000f);
    }

}
