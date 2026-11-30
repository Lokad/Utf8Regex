using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Replacement;
using Lokad.Utf8Regex.Internal;
using System.Buffers;
using System.Text.RegularExpressions;

namespace Lokad.Utf8Regex;

public sealed partial class Utf8Regex
{
    private OperationStatus TryReplaceFunded(ReadOnlySpan<byte> input, ReadOnlySpan<byte> replacementUtf8,
        Span<byte> destination, out int bytesWritten, CancellationToken token, IUtf8MemoryAllowance? working)
    {
        var programMemory = _programMemory;
        programMemory?.AcquireUse();
        bytesWritten = 0;
        Utf8SliceInvocation invocation = default;
        try
        {
            Utf8SliceReplacementResult result;
            try
            {
                invocation = new Utf8SliceInvocation(InvocationLimits, MatchTimeout, token, working ?? programMemory!.Allowance);
                using var construction = Utf8ConstructionScope.Enter(
                    new() { MaxBytes = Utf8ConstructionScope.DefaultBufferBytes }, Timeout.InfiniteTimeSpan,
                    token, invocation.BorrowWorkingMemoryAllowance());
                var deadline = invocation.Budget.Deadline;
                construction.Budget.Deadline = deadline;
                var control = new ReplacementPreparationControl(deadline, token);
                ValidateReplacementTemplateUtf8(replacementUtf8, control);
                var replacement = GetParsedReplacement(replacementUtf8, control);
                // Keep the template loans through output and refund them before reporting its status.
                result = OwnedSliceReplace(input, _ownedSliceProgram, replacement,
                    Utf8SliceReplacementResultKind.Destination, destination, invocation);
                construction.Complete();
            }
            finally { ReleaseFundedInvocation(ref invocation, programMemory); }
            FinishFundedInvocation(ref invocation);
            bytesWritten = result.BytesWritten;
            return result.Status;
        }
        catch (InvalidOperationException error) when (error is not Utf8ResourceLimitExceededException &&
            invocation.Budget.LimitBreach != Utf8ExecutionLimitKind.None)
        { throw CreateExecutionResourceFailure(ref invocation); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(ReadOnlySpan<byte>.Empty); }
    }

    /// <summary>Tests for a match with optional shared admission for temporary matching storage.</summary>
    /// <remarks>Null allowance inherits program funding when present, otherwise numeric limits only. An explicit allowance overrides working funding, separate from compilation and borrowed input. Numeric limits, original token and deadline still apply. Covered loans refund synchronously; refusal is terminal.</remarks>
    public bool IsMatch(ReadOnlySpan<byte> input, CancellationToken cancellationToken = default,
        IUtf8MemoryAllowance? workingMemoryAllowance = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (workingMemoryAllowance is not null || _programMemory is not null)
            return IsMatchFunded(input, cancellationToken, workingMemoryAllowance);

        try { return IsMatchCore(input, cancellationToken); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(input); }
    }

    private bool IsMatchFunded(ReadOnlySpan<byte> input, CancellationToken cancellationToken,
        IUtf8MemoryAllowance? workingMemoryAllowance)
    {
        var programMemory = _programMemory;
        programMemory?.AcquireUse();
        Utf8SliceInvocation invocation = default;
        try
        {
            bool result;
            try
            {
                Utf8SliceInvocation.InitializeExclusive(out invocation, InvocationLimits, MatchTimeout,
                    cancellationToken, workingMemoryAllowance ?? programMemory!.Allowance);
                result = OwnedSliceIsMatchFromByte(input, _ownedSliceProgram,
                    _ownedSliceProgram.RightToLeft ? input.Length : 0, ref invocation);
            }
            finally { ReleaseFundedInvocation(ref invocation, programMemory); }
            FinishFundedInvocation(ref invocation);
            return result;
        }
        catch (InvalidOperationException error) when (error is not Utf8ResourceLimitExceededException && invocation.Budget.LimitBreach != Utf8ExecutionLimitKind.None)
        { throw CreateExecutionResourceFailure(ref invocation); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(ReadOnlySpan<byte>.Empty); }
    }

    /// <summary>Counts matches with optional shared admission for temporary matching storage.</summary>
    /// <remarks>Null allowance inherits program funding when present, otherwise numeric limits only. An explicit allowance overrides working funding, separate from compilation and borrowed input. Covered loans refund synchronously on success, failure and interruption. Refusal is terminal.</remarks>
    public int Count(ReadOnlySpan<byte> input, CancellationToken cancellationToken = default,
        IUtf8MemoryAllowance? workingMemoryAllowance = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (workingMemoryAllowance is not null || _programMemory is not null)
            return CountFunded(input, cancellationToken, workingMemoryAllowance);

        try { return CountCore(input, cancellationToken); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(input); }
    }

    private int CountFunded(ReadOnlySpan<byte> input, CancellationToken cancellationToken,
        IUtf8MemoryAllowance? workingMemoryAllowance)
    {
        var programMemory = _programMemory;
        programMemory?.AcquireUse();
        Utf8SliceInvocation invocation = default;
        try
        {
            int result;
            try
            {
                invocation = Utf8SliceInvocation.CreateExclusive(InvocationLimits, MatchTimeout,
                    cancellationToken, workingMemoryAllowance ?? programMemory!.Allowance);
                Utf8SliceBufferWork.Checkpoint(ref invocation);
                result = OwnedSliceCountFromByte(input, _ownedSliceProgram,
                    _ownedSliceProgram.RightToLeft ? input.Length : 0, ref invocation);
            }
            finally { ReleaseFundedInvocation(ref invocation, programMemory); }
            FinishFundedInvocation(ref invocation);
            return result;
        }
        catch (InvalidOperationException error) when (error is not Utf8ResourceLimitExceededException &&
            invocation.Budget.LimitBreach != Utf8ExecutionLimitKind.None)
        { throw CreateExecutionResourceFailure(ref invocation); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(ReadOnlySpan<byte>.Empty); }
    }

    private static void ReleaseFundedInvocation(ref Utf8SliceInvocation invocation, Utf8FundedStorage? programMemory)
    {
        try { invocation.Ledger.Release(invocation.Ledger.ReservedBytes); }
        finally { programMemory?.ReleaseUse(); }
    }

    private void CheckAfterRefunds(Utf8ExecutionDeadline deadline, CancellationToken token)
    {
        try { deadline.CheckNow(token); }
        catch (Utf8ExecutionDeadlineExpiredException) { throw CreateMatchTimeoutException(ReadOnlySpan<byte>.Empty); }
    }

    private void FinishFundedInvocation(ref Utf8SliceInvocation invocation)
    {
        var breach = invocation.CheckInput();
        invocation.Budget.ThrowIfCancellationRequested();
        if (breach != Utf8ExecutionLimitKind.None) throw CreateExecutionResourceFailure(ref invocation);
    }
}
