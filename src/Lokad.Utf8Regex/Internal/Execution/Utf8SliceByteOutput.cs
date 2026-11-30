namespace Lokad.Utf8Regex.Internal.Execution;

/// <summary>Owns byte-template output and its invocation. Admission covers
/// control storage, byte capacity and growth overlap before allocation.
/// Reverse replacement records piece lengths and validates the assembled output.</summary>
internal sealed class Utf8SliceByteOutputBuffer
{
    internal const ulong ControlBytes = 256;
    internal Utf8SliceInvocation Invocation;

    private Utf8SliceByteOutputBuffer(Utf8SliceInvocation invocation) => Invocation = invocation;

    internal static Utf8SliceByteOutputBuffer Create(Utf8SliceInvocation invocation)
    {
        if (invocation.TryReserveWorking(ControlBytes) != Utf8ExecutionLimitKind.None)
            throw invocation.Budget.CreateResourceFailure();
        try
        {
            if (invocation.Budget.TryChargeResultBytes(ControlBytes) != Utf8ExecutionLimitKind.None)
                throw invocation.Budget.CreateResourceFailure();
            Utf8SliceBufferWork.Checkpoint(ref invocation);
            return new(invocation);
        }
        catch { invocation.Ledger.Release(ControlBytes); throw; }
    }

    private byte[]? _buffer;
    private int _length;
    private int[]? _pieces;
    private int _pieceCount;
    private int _pieceStart;
    private ulong _reservedBytes;
    private ulong _reservedPieces;
    private bool _released;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        CheckLive();
        Utf8SliceBufferWork.Checkpoint(ref Invocation);
        if (bytes.IsEmpty) return;
        var buffer = EnsureCapacity((long)_length + bytes.Length);
        Utf8SliceBufferWork.Copy(bytes, buffer.AsSpan(_length), ref Invocation);
        _length += bytes.Length;
    }

    private byte[] EnsureCapacity(long needed)
    {
        if (needed > Array.MaxLength) throw new InvalidOperationException("Owned byte output is too large.");
        var buffer = _buffer;
        if (buffer is not null && needed <= buffer.Length) return buffer;
        var capacity = (int)Math.Max(needed, Math.Min(Array.MaxLength, Math.Max(16L, (long)(buffer?.Length ?? 0) * 2)));
        var reservation = Utf8ConstructionBudget.ArrayBytes<byte>(capacity);
        Utf8SliceBufferWork.ChargeResultBytes(reservation, ref Invocation);
        if (new Utf8InvocationBufferControl(ref Invocation).TryReserveWorking(reservation) != Utf8ExecutionLimitKind.None)
            throw new InvalidOperationException("Owned byte output exceeded the invocation storage budget.");
        try
        {
            Utf8SliceBufferWork.Checkpoint(ref Invocation);
            var next = new byte[capacity];
            if (buffer is not null) Utf8SliceBufferWork.Copy(buffer.AsSpan(0, _length), next, ref Invocation);
            Invocation.Ledger.Release(_reservedBytes);
            _reservedBytes = reservation;
            return _buffer = next;
        }
        catch { Invocation.Ledger.Release(reservation); throw; }
    }

    internal void MarkPiece()
    {
        CheckLive();
        var pieces = _pieces;
        if (pieces is null || _pieceCount == pieces.Length)
        {
            var capacity = Math.Min(Array.MaxLength, Math.Max(16L, (long)(pieces?.Length ?? 0) * 2));
            if (_pieceCount >= capacity) throw new InvalidOperationException("Owned byte output has too many pieces.");
            var reservation = Utf8ConstructionBudget.ArrayBytes<int>((int)capacity);
            Utf8SliceBufferWork.ChargeResultBytes(reservation, ref Invocation);
            if (new Utf8InvocationBufferControl(ref Invocation).TryReserveWorking(reservation) != Utf8ExecutionLimitKind.None)
                throw new InvalidOperationException("Owned byte pieces exceeded the invocation storage budget.");
            try
            {
                Utf8SliceBufferWork.Checkpoint(ref Invocation);
                var next = new int[(int)capacity];
                if (pieces is not null)
                {
                    for (var offset = 0; offset < _pieceCount;)
                    {
                        Utf8SliceBufferWork.Checkpoint(ref Invocation);
                        var count = Math.Min(1024, _pieceCount - offset);
                        pieces.AsSpan(offset, count).CopyTo(next.AsSpan(offset, count));
                        offset += count;
                    }
                }
                Invocation.Ledger.Release(_reservedPieces);
                _reservedPieces = reservation;
                _pieces = pieces = next;
            }
            catch { Invocation.Ledger.Release(reservation); throw; }
        }
        pieces[_pieceCount++] = _length - _pieceStart;
        _pieceStart = _length;
    }

    internal void ReversePieces()
    {
        CheckLive();
        if (_buffer is not { } buffer || _pieces is not { } pieces) return;
        Reverse(buffer.AsSpan(0, _length));
        var offset = 0;
        for (var piece = _pieceCount - 1; piece >= 0; piece--)
        {
            if ((piece & 1023) == 0) Utf8SliceBufferWork.Checkpoint(ref Invocation);
            Reverse(buffer.AsSpan(offset, pieces[piece]));
            offset += pieces[piece];
        }
    }

    private void Reverse(Span<byte> bytes)
    {
        for (var left = 0; left < bytes.Length / 2; left++)
        {
            if ((left & 2047) == 0) Utf8SliceBufferWork.Checkpoint(ref Invocation);
            var right = bytes.Length - left - 1;
            (bytes[left], bytes[right]) = (bytes[right], bytes[left]);
        }
    }

    internal ReadOnlySpan<byte> GetValidatedBytes()
    {
        CheckLive();
        var bytes = _buffer is null ? ReadOnlySpan<byte>.Empty : _buffer.AsSpan(0, _length);
        Utf8SliceBufferWork.ValidateUtf8(bytes, ref Invocation);
        return bytes;
    }

    internal byte[] ToArray()
    {
        var bytes = GetValidatedBytes();
        var reservation = Utf8ConstructionBudget.ArrayBytes<byte>(bytes.Length);
        Utf8SliceBufferWork.ChargeResultBytes(reservation, ref Invocation);
        if (new Utf8InvocationBufferControl(ref Invocation).TryReserveWorking(reservation) != Utf8ExecutionLimitKind.None)
            throw new InvalidOperationException("Owned byte result exceeded the invocation storage budget.");
        try
        {
            var result = bytes.IsEmpty ? [] : new byte[bytes.Length];
            Utf8SliceBufferWork.Copy(bytes, result, ref Invocation);
            return result;
        }
        finally { Invocation.Ledger.Release(reservation); }
    }

    internal System.Buffers.OperationStatus CopyUtf8(Span<byte> destination, out int written)
    {
        written = 0;
        var bytes = GetValidatedBytes();
        if (destination.Length < bytes.Length) return System.Buffers.OperationStatus.DestinationTooSmall;
        // The assembled buffer already owns the bytes. Retain it throughout the
        // bounded copy; destination sizing needs no second encoded allocation.
        Utf8SliceBufferWork.Copy(bytes, destination, ref Invocation);
        written = bytes.Length;
        return System.Buffers.OperationStatus.Done;
    }

    internal void Release()
    {
        if (_released) return;
        _released = true;
        Invocation.Ledger.Release(_reservedBytes);
        Invocation.Ledger.Release(_reservedPieces);
        Invocation.Ledger.Release(ControlBytes);
        _buffer = null;
        _pieces = null;
    }

    private void CheckLive()
    {
        if (_released) throw new InvalidOperationException("The replacement output buffer has ended.");
    }
}
