using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.PythonRe;

public sealed partial class Utf8PythonRegex : IDisposable
{
    private Utf8FundedStorage? _programMemory;

    private Utf8FundedStorage.Use? EnterProgramUse() => _programMemory?.Enter();

    private Utf8SliceInvocation CreateInvocation(CancellationToken token, IUtf8MemoryAllowance? workingMemoryAllowance = null)
    {
        InitializeInvocation(out var invocation, token, workingMemoryAllowance);
        return invocation;
    }

    private void InitializeInvocation(out Utf8SliceInvocation invocation, CancellationToken token,
        IUtf8MemoryAllowance? workingMemoryAllowance = null)
        => Utf8SliceInvocation.InitializeExclusive(out invocation, InvocationLimits, MatchTimeout, token,
            workingMemoryAllowance ?? _programMemory?.Allowance);

    // A successful synchronous call publishes only after its host refunds finish.
    private void CheckAfterRefunds(Utf8ExecutionDeadline deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (deadline.IsInfinite) return;
        try { deadline.CheckNow(); }
        catch (Utf8ExecutionDeadlineExpiredException)
        { throw new RegexMatchTimeoutException(string.Empty, Pattern, MatchTimeout); }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Closes caller-funded program/cache storage after its last active users finish.</summary>
    /// <remarks>New matching uses of a funded expression fail after disposal. In-flight uses retain their funding and complete under their original controls; disposal neither waits nor starts background work. Existing snapshots remain valid. Disposal is a no-op for expressions compiled without a caller-owned program allowance.</remarks>
    public void Dispose()
    {
        if (_programMemory is not { } memory) return;
        // Stop retention before clearing. Active substitutions can finish
        // uncached; entry uses keep evicted plans funded until done.
        _replacementPlanCache.Capacity = 0;
        _replacementPlanCache.Clear();
        memory.Close();
    }
}
