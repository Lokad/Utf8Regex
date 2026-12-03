using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Lokad.Utf8Regex.Internal.Search;

// Immutable value kernel shared by fixed executor constants and independently
// admitted pattern-dependent byte-set objects. Fixed constants retain no heap
// program buffer; their bounded value fields use the same SIMD implementation.
internal readonly struct PreparedByteSetState(
    ulong mask0, ulong mask1, ulong mask2, ulong mask3,
    Vector128<byte> lower, Vector128<byte> upper, byte minimum, byte maximum, bool range, bool asciiOnly)
{
    internal readonly ulong Mask0 = mask0, Mask1 = mask1, Mask2 = mask2, Mask3 = mask3;
    internal readonly Vector128<byte> Lower = lower, Upper = upper;
    internal readonly byte Minimum = minimum, Maximum = maximum;
    internal readonly bool Range = range;
    internal readonly bool AsciiOnly = asciiOnly;

    internal static PreparedByteSetState FromValues(ReadOnlySpan<byte> values)
    {
        ulong a = 0, b = 0, c = 0, d = 0;
        foreach (var value in values)
        {
            var bit = 1ul << (value & 63);
            switch (value >> 6)
            {
                case 0: a |= bit; break;
                case 1: b |= bit; break;
                case 2: c |= bit; break;
                default: d |= bit; break;
            }
        }
        return FromMasks(a, b, c, d);
    }

    internal static PreparedByteSetState FromMasks(ulong a, ulong b, ulong c, ulong d)
    {
        // A byte is (high nibble, low nibble). Each lookup column stores eight
        // high-nibble membership bits; the two tables cover all sixteen rows.
        // Derive this fixed matrix from the membership masks, not runtime internals.
        Span<byte> lower = stackalloc byte[16];
        Span<byte> upper = stackalloc byte[16];
        lower.Clear(); upper.Clear();
        byte minimum = 0, maximum = byte.MaxValue;
        var count = 0;
        for (var block = 0; block < 4; block++)
        {
            var mask = block switch { 0 => a, 1 => b, 2 => c, _ => d };
            if (mask == 0) continue;
            var start = block * 64;
            if (count == 0) minimum = (byte)(start + BitOperations.TrailingZeroCount(mask));
            maximum = (byte)(start + BitOperations.Log2(mask));
            count += BitOperations.PopCount(mask);
            var half = block < 2 ? lower : upper;
            var rowStart = (block & 1) * 4;
            for (var bits = mask; bits != 0; bits &= bits - 1)
            {
                var member = BitOperations.TrailingZeroCount(bits);
                half[member & 15] |= (byte)(1 << (rowStart + (member >> 4)));
            }
        }
        return new(a, b, c, d, MemoryMarshal.Read<Vector128<byte>>(lower),
            MemoryMarshal.Read<Vector128<byte>>(upper), minimum, maximum,
            count > 0 && maximum - minimum + 1 == count, (c | d) == 0);
    }

    private static readonly Vector128<byte> s_bits = Vector128.Create(
        (byte)1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128);

    internal static bool CanScanAsciiMask => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported;

    internal static int ScanAsciiMaskPrefix(ReadOnlySpan<byte> input, ReadOnlySpan<byte> mask, bool negated = false)
    {
        var membership = MemoryMarshal.Read<Vector128<byte>>(mask);
        if (negated) membership = ~membership;
        var last = input.Length - Vector128<byte>.Count;
        var position = 0;
        while (true)
        {
            var bytes = MemoryMarshal.Read<Vector128<byte>>(input[position..]);
            // The sixteen bitset bytes are the lookup table. Wider input
            // bytes produce out-of-range buckets, which Shuffle maps to zero.
            var buckets = Vector128.ShiftRightLogical(bytes, 3);
            var bits = Vector128.Shuffle(s_bits, bytes & Vector128.Create((byte)7));
            var hits = Vector128.Shuffle(membership, buckets) & bits;
            var misses = Vector128.ExtractMostSignificantBits(Vector128.Equals(hits, Vector128<byte>.Zero));
            if (misses != 0) return position + BitOperations.TrailingZeroCount(misses);
            if (position == last) return input.Length;
            // The final vector stays inside the span and overlaps only bytes
            // already accepted, so it returns the same first stop.
            position = Math.Min(last, position + Vector128<byte>.Count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Contains(byte value)
    {
        var mask = (value >> 6) switch
        { 0 => Mask0, 1 => Mask1, 2 => Mask2, _ => Mask3 };
        return (mask & (1ul << (value & 63))) != 0;
    }

    internal int IndexOf(ReadOnlySpan<byte> input) => Find(input, false, false);
    internal int LastIndexOf(ReadOnlySpan<byte> input) => Find(input, true, false);
    internal int IndexOfAnyExcept(ReadOnlySpan<byte> input) => Find(input, false, true);
    internal int LastIndexOfAnyExcept(ReadOnlySpan<byte> input) => Find(input, true, true);

    private int Find(ReadOnlySpan<byte> input, bool reverse, bool except)
    {
        if (Range)
            return reverse
                ? except ? input.LastIndexOfAnyExceptInRange(Minimum, Maximum)
                    : input.LastIndexOfAnyInRange(Minimum, Maximum)
                : except ? input.IndexOfAnyExceptInRange(Minimum, Maximum)
                    : input.IndexOfAnyInRange(Minimum, Maximum);
        var width = input.Length >= 32 && Avx2.IsSupported ? 32
            : input.Length >= 16 && Vector128.IsHardwareAccelerated ? 16 : 0;
        if (width != 0)
        {
            var all = width == 32 ? uint.MaxValue : 0xffffu;
            var last = input.Length - width;
            var position = reverse ? last : 0;
            while (true)
            {
                var mask = width == 32 ? Misses256(input, position) : Misses128(input, position);
                if (!except) mask ^= all;
                if (mask != 0) return position + (reverse ? BitOperations.Log2(mask) : BitOperations.TrailingZeroCount(mask));
                // Misses128/256 use checked reads under this loop's
                // [0, input.Length - width] invariant.
                // The final overlapping vector stays inside the span. Its
                // overlap was already proved empty, so it cannot reorder a hit.
                if (reverse ? position == 0 : position == last) return -1;
                position = reverse ? Math.Max(0, position - width) : Math.Min(last, position + width);
            }
        }
        if (reverse)
        {
            for (var index = input.Length - 1; index >= 0; index--)
                if (Contains(input[index]) != except) return index;
        }
        else
            for (var index = 0; index < input.Length; index++) if (Contains(input[index]) != except) return index;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Misses128(ReadOnlySpan<byte> input, int position)
    {
        var values = MemoryMarshal.Read<Vector128<byte>>(input[position..]);
        var low = Vector128.BitwiseAnd(values, Vector128.Create(AsciiOnly ? (byte)143 : (byte)15));
        var high = Vector128.BitwiseAnd(Vector128.ShiftRightLogical(values, 4), Vector128.Create((byte)15));
        var lower = Vector128.Shuffle(Lower, low);
        var table = lower;
        if (!AsciiOnly)
        {
            var upper = Vector128.Shuffle(Upper, low);
            table = Vector128.ConditionalSelect(Vector128.LessThan(values.AsSByte(), Vector128<sbyte>.Zero).AsByte(), upper, lower);
        }
        var bit = Vector128.Shuffle(s_bits, high);
        return Vector128.ExtractMostSignificantBits(Vector128.Equals(Vector128.BitwiseAnd(table, bit), Vector128<byte>.Zero));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Misses256(ReadOnlySpan<byte> input, int position)
    {
        var values = MemoryMarshal.Read<Vector256<byte>>(input[position..]);
        // PSHUFB itself clears high-bit byte indices for the ASCII-only table.
        var low = AsciiOnly ? values : Avx2.And(values, Vector256.Create((byte)15));
        var high = Avx2.And(Avx2.ShiftRightLogical(values.AsUInt16(), 4).AsByte(), Vector256.Create((byte)15));
        var lower = Avx2.Shuffle(Vector256.Create(Lower, Lower), low);
        var table = lower;
        if (!AsciiOnly)
        {
            var upper = Avx2.Shuffle(Vector256.Create(Upper, Upper), low);
            table = Avx2.BlendVariable(lower, upper, values);
        }
        var bit = Avx2.Shuffle(Vector256.Create(s_bits, s_bits), high);
        return (uint)Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(table, bit), Vector256<byte>.Zero));
    }
}

// PCRE2-INTEGRATION-POINT: the removable adapter borrows this flavor-neutral
// immutable mask kernel and its shared construction admission.
internal sealed class PreparedByteSet(PreparedByteSetState state)
{
    private readonly PreparedByteSetState _state = state;
    internal static readonly PreparedByteSet Empty = new(default);

    internal static PreparedByteSet CreateOwned(ReadOnlySpan<byte> values, Utf8ConstructionBudget? budget = null)
    {
        if (values.IsEmpty) return Empty;
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            budget.Checkpoint();
            var result = budget.AllocateObject(PreparedByteSetState.FromValues(values), static value => new PreparedByteSet(value));
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    internal static PreparedByteSet CreateOwned(ulong mask0, ulong mask1, ulong mask2, ulong mask3,
        Utf8ConstructionBudget? budget = null)
    {
        if ((mask0 | mask1 | mask2 | mask3) == 0) return Empty;
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            budget.Checkpoint();
            var result = budget.AllocateObject(PreparedByteSetState.FromMasks(mask0, mask1, mask2, mask3), static value => new PreparedByteSet(value));
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Contains(byte value) => _state.Contains(value);
    internal int IndexOf(ReadOnlySpan<byte> input) => _state.IndexOf(input);
    internal int LastIndexOf(ReadOnlySpan<byte> input) => _state.LastIndexOf(input);
    internal int IndexOfAnyExcept(ReadOnlySpan<byte> input) => _state.IndexOfAnyExcept(input);
    internal int LastIndexOfAnyExcept(ReadOnlySpan<byte> input) => _state.LastIndexOfAnyExcept(input);
}
