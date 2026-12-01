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
        var prefix = _mode is EnumeratorMode.AnchoredAsciiLiteralPrefix or EnumeratorMode.AnchoredFoldedAsciiLiteralPrefix;
        var folded = _mode is EnumeratorMode.AnchoredFoldedAsciiLiteralPrefix or
            EnumeratorMode.AnchoredFoldedAsciiLiteralSuffix or EnumeratorMode.AnchoredFoldedAsciiLiteralSuffixStrictEnd;
        var end = prefix ? literal.Length : _input.Length;
        if (_mode is EnumeratorMode.AnchoredAsciiLiteralSuffix or EnumeratorMode.AnchoredFoldedAsciiLiteralSuffix &&
            end > literal.Length && _input[end - 1] == (byte)'\n') end--;
        var start = end - literal.Length;
        var equal = false;
        if (start >= _consumed && end <= _input.Length)
        {
            var candidate = _input.Slice(start, literal.Length);
            breach = folded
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
