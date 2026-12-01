using System.Text;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex.Internal.Execution;

internal ref partial struct Utf8OperationMatchCursor
{
    // An anchored literal can yield one range at the selected edge.
    internal Utf8OperationMatchCursor(ReadOnlySpan<byte> input, byte[] literal, Utf8ExecutionDeadline deadline, Utf8AnchoredLiteralKind kind)
        : this(input, literal, in s_emptySearchPlan, AnchoredMode(kind),
            new Utf8SliceInvocation(Utf8ExecutionLimits.Unlimited, deadline, default))
    {
        _hasAnchoredLiteralInvocation = !deadline.IsInfinite;
    }

    internal Utf8OperationMatchCursor(ReadOnlySpan<byte> input, byte[] literal, Utf8AnchoredLiteralKind kind, Utf8SliceInvocation invocation)
        : this(input, literal, in s_emptySearchPlan, AnchoredMode(kind), invocation)
    {
        _hasAnchoredLiteralInvocation = true;
    }

    private static EnumeratorMode AnchoredMode(Utf8AnchoredLiteralKind kind) => kind switch
    {
        Utf8AnchoredLiteralKind.AnchoredAsciiLiteralPrefix => EnumeratorMode.AnchoredAsciiLiteralPrefix,
        Utf8AnchoredLiteralKind.AnchoredAsciiLiteralSuffixStrictEnd => EnumeratorMode.AnchoredAsciiLiteralSuffixStrictEnd,
        Utf8AnchoredLiteralKind.AnchoredAsciiLiteralSuffix => EnumeratorMode.AnchoredAsciiLiteralSuffix,
        Utf8AnchoredLiteralKind.AnchoredFoldedAsciiLiteralPrefix => EnumeratorMode.AnchoredFoldedAsciiLiteralPrefix,
        Utf8AnchoredLiteralKind.AnchoredFoldedAsciiLiteralSuffix => EnumeratorMode.AnchoredFoldedAsciiLiteralSuffix,
        Utf8AnchoredLiteralKind.AnchoredFoldedAsciiLiteralSuffixStrictEnd => EnumeratorMode.AnchoredFoldedAsciiLiteralSuffixStrictEnd,
        _ => EnumeratorMode.Exhausted
    };

    private bool IsFoldedAnchoredLiteral => _mode is EnumeratorMode.AnchoredFoldedAsciiLiteralPrefix or
        EnumeratorMode.AnchoredFoldedAsciiLiteralSuffix or EnumeratorMode.AnchoredFoldedAsciiLiteralSuffixStrictEnd;

    private int AnchoredLiteralEnd(int literalLength)
    {
        if (_mode is EnumeratorMode.AnchoredAsciiLiteralPrefix or EnumeratorMode.AnchoredFoldedAsciiLiteralPrefix)
            return literalLength;
        var end = _input.Length;
        if (_mode is EnumeratorMode.AnchoredAsciiLiteralSuffix or EnumeratorMode.AnchoredFoldedAsciiLiteralSuffix &&
            end > literalLength && _input[end - 1] == (byte)'\n') end--;
        return end;
    }

    private bool MoveNextUnmeteredAnchoredLiteral()
    {
        if (_consumed != 0) return false;
        _consumed = 1;
        if (_literal is not { Length: > 0 } literal || literal.Length > _input.Length) return false;

        var end = AnchoredLiteralEnd(literal.Length);
        var start = end - literal.Length;
        var candidate = _input.Slice(start, literal.Length);
        // The classifier admits only complete ASCII case fibers for folding.
        if (!(IsFoldedAnchoredLiteral ? Ascii.EqualsIgnoreCase(candidate, literal) : candidate.SequenceEqual(literal)))
            return false;
        _current = new Utf8CaptureRange(start, end);
        return true;
    }

    // Full-subject anchors retain their original context at a nonzero floor.
    // Candidate verification and publication commit with the range only
    // after the final invocation checkpoint; denied moves retain all progress.
    internal Utf8ExecutionLimitKind TryMoveNextAnchoredLiteral(out bool found)
    {
        found = false;
        var breach = _sliceInvocation.CheckInput();
        if (breach != Utf8ExecutionLimitKind.None) return breach;
        _sliceInvocation.Budget.ThrowIfCancellationRequested();
        if (_anchoredExhausted) return Utf8ExecutionLimitKind.None;
        var literal = _literal ?? throw new InvalidOperationException("An anchored cursor needs its literal.");
        var end = AnchoredLiteralEnd(literal.Length);
        var start = end - literal.Length;
        var equal = false;
        if (start >= _consumed && end <= _input.Length)
        {
            var candidate = _input.Slice(start, literal.Length);
            breach = IsFoldedAnchoredLiteral
                ? TryCompareAnchoredFoldedLiteral(candidate, literal, out equal)
                : Utf8SearchExecutor.TryCompareLiteral(candidate, literal, false, ref _sliceInvocation, out equal);
            if (breach != Utf8ExecutionLimitKind.None) return breach;
        }
        if (!equal)
        {
            breach = _sliceInvocation.CheckInput();
            if (breach != Utf8ExecutionLimitKind.None) return breach;
            _sliceInvocation.Budget.ThrowIfCancellationRequested();
            _anchoredExhausted = true;
            return Utf8ExecutionLimitKind.None;
        }
        var consumed = (start) + (literal.Length);
        breach = Utf8SliceBufferWork.TryCreateMatchRange(start, (start) + (literal.Length), ref _sliceInvocation, out var projected);
        if (breach != Utf8ExecutionLimitKind.None) return breach;
        breach = _sliceInvocation.CheckInput();
        if (breach != Utf8ExecutionLimitKind.None) return breach;
        _sliceInvocation.Budget.ThrowIfCancellationRequested();
        _current = projected;
        _consumed = consumed;
        _anchoredExhausted = true;
        found = true;
        return Utf8ExecutionLimitKind.None;
    }

    private Utf8ExecutionLimitKind TryCompareAnchoredFoldedLiteral(
        ReadOnlySpan<byte> candidate, ReadOnlySpan<byte> literal, out bool equal)
    {
        // The anchored plan proves every needle byte is ASCII with a complete case fiber.
        equal = false;
        for (var offset = 0; offset < literal.Length;)
        {
            var breach = _sliceInvocation.CheckInput();
            if (breach != Utf8ExecutionLimitKind.None) return breach;
            var count = Math.Min(Utf8SearchExecutor.LiteralComparisonWindowBytes, literal.Length - offset);
            if (!Ascii.EqualsIgnoreCase(candidate.Slice(offset, count), literal.Slice(offset, count)))
                return Utf8ExecutionLimitKind.None;
            offset += count;
        }
        equal = true;
        return Utf8ExecutionLimitKind.None;
    }
}
