using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Planning;
using System.Text.RegularExpressions;

namespace Lokad.Utf8Regex;

/// <summary>Retains one invocation through owned offset entry and enumeration.</summary>
public sealed partial class Utf8Regex
{
    private Utf8ValueMatchEnumerator CreateOwnedByteOffsetEnumerator(ReadOnlySpan<byte> input, int startOffsetInBytes, CancellationToken token)
    {
        var program = _ownedSliceProgram;
        var invocation = new Utf8SliceInvocation(InvocationLimits, MatchTimeout, token);
        try
        {
            Utf8SliceBufferWork.Checkpoint(ref invocation);
            if (!Utf8BytePosition.IsScalarBoundary(input, startOffsetInBytes))
                throw new ArgumentOutOfRangeException(nameof(startOffsetInBytes));
            Utf8OperationMatchCursor cursor;
            var anchored = false;
            if (HasFiniteExecutionLimits
                ? CanUseControlledScalarBoundaryLiteralSearch(program)
                : CanUseNativeOffsetCursor(ref invocation, out anchored))
            {
                cursor = anchored
                    ? new Utf8OperationMatchCursor(input, _anchoredLiteral.LiteralUtf8 ?? throw new InvalidOperationException("An anchored plan needs its literal."), _anchoredLiteral.Kind, invocation).WithLiteralStartFloor(startOffsetInBytes)
                    : Utf8CompiledOperationCursorFactory.CreateInvocationMatchCursor(_preparedRegex, input, invocation, startOffsetInBytes);
            }
            else
            {
                invocation.ShareStorageForCursor();
                cursor = new Utf8OperationMatchCursor(program, input, invocation, startOffsetInBytes);
            }
            return new Utf8ValueMatchEnumerator(cursor).WithTimeoutMapping(input, this);
        }
        catch (InvalidOperationException error) when (error is not Utf8ResourceLimitExceededException && invocation.Budget.LimitBreach != Utf8ExecutionLimitKind.None)
        {
            throw CreateExecutionResourceFailure(ref invocation);
        }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(input); }
    }

    private bool CanUseNativeOffsetCursor(ref Utf8SliceInvocation invocation, out bool anchored)
    {
        anchored = false;
        if (!CanUseNativeOffsetPlan()) return false;
        anchored = HasNativeAnchoredOffsetLiteral();
        var native = !_ownedSliceProgram.IgnoreCase &&
            Utf8CompiledOperationCursorFactory.CanCreateInvocationMatchCursor(_preparedRegex, ref invocation);
        return anchored || native;
    }

    private bool CanUseNativeOffsetPlan() => !UsesRightToLeft() &&
        (Options & RegexOptions.NonBacktracking) == 0 && !_requiresKelvinSignFallback &&
        !_ownedSliceProgram.HasBalancing && !_ownedSliceProgram.HasSharedCaptureDeclarations &&
        !_ownedSliceProgram.HasExplicitCaptureNumbers && !_ownedSliceProgram.HasContiguousAnchor;

    // The folded anchor proves a complete ASCII case fiber. Other parts of
    // the subject may contain Unicode.
    private bool HasNativeAnchoredOffsetLiteral() =>
        _anchoredLiteral.HasValue && _anchoredLiteral.LiteralUtf8.Length > 0 &&
        (_anchoredLiteral.IsExact || (Options & RegexOptions.CultureInvariant) != 0);
}
