using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Internal;

/// <summary>Aggregate admission for pattern decoding and scalar-lowering capacity. Charges
/// actual array strides, decoded string text plus its terminator and acquired
/// conservative helper charges with a 128-byte floor or larger rounded field
/// state. Arrays/text use a 32-byte header and 16-byte payload rounding.
/// Shared empties and borrowed payloads are excluded. Dead helpers are not rooted
/// merely for accounting; their charges persist until scope completion/rollback.
/// This is covered capacity, not RSS or arbitrary GC allocation traffic.</summary>
internal sealed class Utf8ConstructionBudget
{
    private static readonly UTF8Encoding s_strictUtf8 = new(false, true);
    private readonly IUtf8MemoryAllowance? _memoryAllowance;
    private readonly bool _observeCheckpoints;
    private bool _checkpointRequired;
    private Utf8ExecutionDeadline _deadline = Utf8ExecutionDeadline.Infinite;
    private CancellationToken _cancellationToken;
    private Action? _checkpointHook;

    internal Utf8ConstructionBudget(ulong maximum, ulong maximumBytes, ulong maximumDepth = Utf8ConstructionScope.DefaultDepth,
        IUtf8MemoryAllowance? memoryAllowance = null)
    {
        Maximum = maximum;
        MaximumBytes = maximumBytes;
        MaximumDepth = maximumDepth;
        _memoryAllowance = memoryAllowance;
        _observeCheckpoints = Utf8SearchDiagnosticsSession.Current is not null;
        _checkpointRequired = _observeCheckpoints;
    }

    internal ulong Maximum { get; }
    internal bool HasMemoryAllowance => _memoryAllowance is not null;
    internal bool HasActiveCheckpoint => _checkpointRequired;
    internal ulong MaximumBytes { get; private set; }
    internal ulong Reserved { get; private set; }
    internal ulong Peak { get; private set; }
    internal ulong ReservedBytes { get; private set; }
    internal ulong PeakBytes { get; private set; }
    internal ulong MaximumDepth { get; }
    internal ulong Depth { get; private set; }
    internal ulong PeakDepth { get; private set; }
    // Optional authority belongs to this shared owner, so nested optimizers
    // inherit it. Constructors use no construction token/infinite timeout;
    // explicit Compile factories install the original token/deadline. Invocation
    // limits are independent of this construction owner.
    internal Utf8ExecutionDeadline Deadline
    {
        get => _deadline;
        set { _deadline = value; UpdateCheckpointRequirement(); }
    }

    internal CancellationToken CancellationToken
    {
        get => _cancellationToken;
        set { _cancellationToken = value; UpdateCheckpointRequirement(); }
    }

    internal Action? CheckpointHook
    {
        get => _checkpointHook;
        set { _checkpointHook = value; UpdateCheckpointRequirement(); }
    }

    internal ulong DiagnosticCheckpoints { get; private set; }

    private void UpdateCheckpointRequirement() =>
        _checkpointRequired = _observeCheckpoints || _checkpointHook is not null ||
            _cancellationToken.CanBeCanceled || !_deadline.IsInfinite;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Checkpoint()
    {
        if (_checkpointRequired) CheckAuthority();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckAuthority()
    {
        var hook = _checkpointHook;
        hook?.Invoke();
        _cancellationToken.ThrowIfCancellationRequested();
        _deadline.CheckNow();
        if (_observeCheckpoints) DiagnosticCheckpoints++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterDepth()
    {
        var depth = Depth;
        if (depth >= MaximumDepth) ThrowDepthAdmission(depth);
        Depth = ++depth;
        if (depth > PeakDepth) PeakDepth = depth;
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowDepthAdmission(ulong depth) =>
        throw new Utf8ResourceLimitExceededException(Utf8ResourceLimitKind.ConstructionDepth, MaximumDepth,
            depth == ulong.MaxValue ? ulong.MaxValue : depth + 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void LeaveDepth()
    {
        var depth = Depth;
        if (depth == 0) ThrowDepthRelease();
        Depth = depth - 1;
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDepthRelease() =>
        throw new InvalidOperationException("Construction depth release exceeds admitted frames.");

    internal static ulong ArrayBytes<T>(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return count == 0 ? 0 : 32 + (((ulong)Unsafe.SizeOf<T>() * (ulong)count + 15) & ~15ul);
    }

    // Decoded pattern text is retained by the regex. Include its terminator;
    // shared empty text and caller-owned strings require no acquisition.
    internal static ulong StringBytes(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return length == 0 ? 0 : 32 + ((2 * ((ulong)length + 1) + 15) & ~15ul);
    }

    // Larger acquisitions describe their instance fields, including initializers.
    // Small utility factories use constructor arguments under the 128-byte floor;
    // referenced strings/arrays have independent acquisition loans.
    internal static ulong ObjectBytes<TState>() => 32 + (((ulong)Unsafe.SizeOf<TState>() + 15) & ~15ul);

    internal T AllocateObject<TState, T>(TState state, Func<TState, T> factory) where T : class
    {
        var bytes = Math.Max(128ul, ObjectBytes<TState>());
        ReserveBytesAtCheckpoint(bytes);
        try
        {
            return factory(state);
        }
        catch { ReleaseBytes(bytes); throw; }
    }

    internal string CopyText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return string.Empty;
        var bytes = StringBytes(text.Length);
        ReserveBytesAtCheckpoint(bytes);
        try
        {
            var result = new string(text);
            return result;
        }
        catch { ReleaseBytes(bytes); throw; }
    }

    internal byte[] EncodeUtf8(ReadOnlySpan<char> input)
        => EncodeUtf8(input, GetUtf8ByteCount(input));

    internal int GetUtf8ByteCount(ReadOnlySpan<char> input)
    {
        if (!TryGetUtf8ByteCount(input, out var byteCount))
            throw new ArgumentException("A native literal must contain complete Unicode scalars.", nameof(input));
        return checked((int)byteCount);
    }

    internal bool TryGetUtf8ByteCount(ReadOnlySpan<char> input, out long byteCount)
    {
        // Pattern strings are interoperability input. Validate complete scalars
        // before acquiring bytes; an impossible surrogate atom must never become
        // a replacement-character literal in a native search plan.
        Checkpoint();
        byteCount = 0;
        for (var offset = 0; offset < input.Length;)
        {
            if (offset != 0) Checkpoint();
            var length = Utf16BlockLength(input[offset..]);
            try { byteCount += s_strictUtf8.GetByteCount(input.Slice(offset, length)); }
            catch (EncoderFallbackException) { byteCount = 0; return false; }
            offset += length;
        }
        return true;
    }

    // The byte count comes from the same immutable text via GetUtf8ByteCount.
    internal byte[] EncodeUtf8(ReadOnlySpan<char> input, int byteCount)
    {
        var result = AllocateArray<byte>(byteCount, false);
        try
        {
            Checkpoint();
            var position = 0;
            for (var offset = 0; offset < input.Length;)
            {
                if (offset != 0) Checkpoint();
                var length = Utf16BlockLength(input[offset..]);
                position += s_strictUtf8.GetBytes(input.Slice(offset, length), result.AsSpan(position));
                offset += length;
            }
            if (position != byteCount) throw new InvalidOperationException("The literal byte count changed before encoding.");
            return result;
        }
        catch { ReleaseArray(result, false); throw; }
    }

    private static int Utf16BlockLength(ReadOnlySpan<char> remaining)
    {
        var length = Math.Min(2048, remaining.Length);
        // A surrogate pair crossing the block edge belongs to one codec call.
        return length < remaining.Length && char.IsSurrogatePair(remaining[length - 1], remaining[length])
            ? length + 1 : length;
    }

    internal string DecodeUtf8(ReadOnlySpan<byte> input, Encoding encoding)
    {
        // Count/validate before allocating the output. Parsing starts only after
        // the decoded string has been admitted into the enclosing owner.
        Checkpoint();
        var charCount = 0;
        for (var offset = 0; offset < input.Length;)
        {
            if (offset != 0) Checkpoint();
            var count = Utf8SliceBufferWork.Utf8BlockLength(input[offset..]);
            try { charCount = checked(charCount + encoding.GetCharCount(input.Slice(offset, count))); }
            catch (DecoderFallbackException failure) when (offset != 0)
            {
                // Codec spans report chunk-relative indices. Keep the original
                // input coordinate and offending bytes for pattern diagnostics.
                var index = checked(offset + failure.Index);
                throw new DecoderFallbackException($"Invalid UTF-8 data at byte index {index}.", failure.BytesUnknown, index);
            }
            offset += count;
        }
        var bytes = StringBytes(charCount);
        ReserveBytes(bytes);
        try
        {
            Checkpoint();
            return string.Create(charCount, new ConstructionDecodeState(input, this, encoding), static (destination, state) =>
            {
                var written = 0;
                for (var offset = 0; offset < state.Input.Length;)
                {
                    if (offset != 0) state.Budget.Checkpoint();
                    var count = Utf8SliceBufferWork.Utf8BlockLength(state.Input[offset..]);
                    written += state.Encoding.GetChars(state.Input.Slice(offset, count), destination[written..]);
                    offset += count;
                }
            });
        }
        catch
        {
            ReleaseBytes(bytes);
            throw;
        }
    }

    // Synchronous string.Create state borrows the existing owner and bytes;
    // no intermediate buffer, retained owner or independent allowance.
    private readonly ref struct ConstructionDecodeState(ReadOnlySpan<byte> input, Utf8ConstructionBudget budget, Encoding encoding)
    {
        internal ReadOnlySpan<byte> Input { get; } = input;
        internal Utf8ConstructionBudget Budget { get; } = budget;
        internal Encoding Encoding { get; } = encoding;
    }

    internal int AvailableArrayCapacity<T>()
    {
        var available = MaximumBytes - ReservedBytes;
        if (available < 32) return 0;
        var payload = (available - 32) & ~15ul;
        return (int)Math.Min((ulong)Array.MaxLength, payload / (ulong)Unsafe.SizeOf<T>());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckSlots(ulong slots)
    {
        var reserved = Reserved;
        var requested = unchecked(reserved + slots);
        if (requested < reserved || requested > Maximum)
            ThrowCapacityExceeded(Utf8ResourceLimitKind.ConstructionInstructionCapacity, Maximum, reserved, requested);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckBytes(ulong bytes)
    {
        var reserved = ReservedBytes;
        var requested = unchecked(reserved + bytes);
        if (requested < reserved || requested > MaximumBytes)
            ThrowCapacityExceeded(Utf8ResourceLimitKind.ConstructionBytes, MaximumBytes, reserved, requested);
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCapacityExceeded(Utf8ResourceLimitKind kind, ulong limit, ulong reserved, ulong requested) =>
        throw new Utf8ResourceLimitExceededException(kind, limit, requested < reserved ? ulong.MaxValue : requested);

    internal void Reserve(ulong slots)
    {
        CheckSlots(slots);
        Reserved += slots;
        Peak = Math.Max(Peak, Reserved);
    }

    internal void ReserveBytes(ulong bytes)
    {
        CheckBytes(bytes);
        if (bytes != 0 && _memoryAllowance is not null && !_memoryAllowance.TryReserve(bytes))
            throw new Utf8MemoryAdmissionException(bytes);
        ReservedBytes += bytes;
        PeakBytes = Math.Max(PeakBytes, ReservedBytes);
    }

    internal void ReserveBytesAtCheckpoint(ulong bytes)
    {
        // Check before an observable checkpoint and recheck when reserving.
        // Without an active checkpoint the reservation is the only check.
        if (_checkpointRequired)
        {
            CheckBytes(bytes);
            CheckAuthority();
        }
        ReserveBytes(bytes);
    }

    // PCRE2-INTEGRATION-POINT: a synchronous preparation can borrow an
    // additional-capacity ceiling without resetting its parent's reservations.
    internal void RestrictAdditionalBytes(ulong additional)
    {
        var ceiling = additional > ulong.MaxValue - ReservedBytes ? ulong.MaxValue : ReservedBytes + additional;
        MaximumBytes = Math.Min(MaximumBytes, ceiling);
        PeakBytes = ReservedBytes;
    }

    internal void RestoreByteLimit(ulong maximum, ulong peak)
    {
        MaximumBytes = maximum;
        PeakBytes = Math.Max(PeakBytes, peak);
    }

    internal T[] AllocateArray<T>(int count, bool instructions)
    {
        var bytes = ArrayBytes<T>(count);
        if (instructions) CheckSlots((ulong)count);
        // Instruction arrays must also reject the byte cost before charging
        // any slots. Other arrays only need the early check at a checkpoint.
        if (instructions || _checkpointRequired)
        {
            CheckBytes(bytes);
            Checkpoint();
        }
        if (instructions) Reserve((ulong)count);
        ReserveBytes(bytes);
        try { return count == 0 ? [] : new T[count]; }
        catch
        {
            if (instructions) Release((ulong)count);
            ReleaseBytes(bytes);
            throw;
        }
    }

    internal void Release(ulong slots)
    {
        if (slots > Reserved) throw new InvalidOperationException("Construction release exceeds admitted instruction capacity.");
        Reserved -= slots;
    }

    internal void ReleaseBytes(ulong bytes)
    {
        if (bytes > ReservedBytes) throw new InvalidOperationException("Construction release exceeds admitted buffer capacity.");
        ReservedBytes -= bytes;
        if (bytes != 0) _memoryAllowance?.Release(bytes);
    }

    internal void ReleaseArray<T>(T[] array, bool instructions)
    {
        if (instructions) Release((ulong)array.Length);
        ReleaseBytes(ArrayBytes<T>(array.Length));
    }

    internal void CheckReplacementMinimum(ulong temporarySlots, ulong finalMinimum)
    {
        var retained = Reserved - temporarySlots;
        var requested = finalMinimum > ulong.MaxValue - retained ? ulong.MaxValue : retained + finalMinimum;
        if (finalMinimum > ulong.MaxValue - retained || requested > Maximum)
            throw new Utf8ResourceLimitExceededException(Utf8ResourceLimitKind.ConstructionInstructionCapacity, Maximum, requested);
    }

    internal void Rollback(ulong checkpoint, ulong byteCheckpoint, ulong depthCheckpoint)
    {
        if (checkpoint > Reserved || byteCheckpoint > ReservedBytes || depthCheckpoint > Depth)
            throw new InvalidOperationException("Construction rollback exceeds admitted capacity.");
        Reserved = checkpoint;
        ReleaseBytes(ReservedBytes - byteCheckpoint);
        Depth = depthCheckpoint;
    }

    // Successful publication transfers a covered completed-program charge to
    // its explicit lifetime. This is not the transient construction peak.
    internal ulong TransferFundedBytes()
    {
        if (_memoryAllowance is null) throw new InvalidOperationException("No caller-owned construction funding is active.");
        var bytes = ReservedBytes;
        ReservedBytes = 0;
        return bytes;
    }
}
