using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Posix;

/// <summary>Exclusive incremental POSIX matching over borrowed unchanged memory.</summary>
/// <remarks>Use one reference at a time. Aliases share progress and disposal; returned coordinate values survive either. Dispose on early termination to refund covered workspace and any closed program funding.</remarks>
public sealed class Utf8PosixMatchCursor : IDisposable
{
    private Utf8PosixRegex? _regex;
    private ReadOnlyMemory<byte> _input;
    private Utf8SliceInvocation _invocation;
    private PosixWorkspace _workspace;
    private int[] _state = [];
    private int _position;
    private bool _completed;
    private Utf8FundedStorage.Use? _programUse;

    internal Utf8PosixMatchCursor(Utf8PosixRegex regex, ReadOnlyMemory<byte> input, int start,
        CancellationToken token, IUtf8MemoryAllowance? allowance, Utf8FundedStorage.Use? programUse = null)
    {
        _programUse = programUse;
        regex.InitializeInvocation(out _invocation, token, allowance);
        _regex = regex; _input = input; _position = start;
        try
        {
            Utf8PosixRegex.CheckStart(input.Span, start);
            regex.InitializeWorkspace(out _workspace, ref _invocation);
            if (_workspace.StateLength != 0) _state = new int[_workspace.StateLength];
        }
        catch (Utf8ExecutionDeadlineExpiredException) { Dispose(); throw regex.CreateTimeout(); }
        catch { Dispose(); throw; }
    }

    /// <summary>Advances and writes available capture slots zero onward, without changing selection for shorter output.</summary>
    /// <remarks>Excess slots stay untouched. No match clears the output window; failure clears partial publication and closes the cursor. Earlier retained values remain valid.</remarks>
    public bool MoveNext(out Utf8CaptureRange match, Span<Utf8CaptureRange> captures = default)
    {
        var regex = _regex ?? throw new ObjectDisposedException(nameof(Utf8PosixMatchCursor));
        var output = regex.OutputWindow(captures);
        match = default;
        try
        {
            PosixWorkspace.Finish(ref _invocation);
            if (_completed || !_workspace.Find(_input.Span, _state, _position, false, ref _invocation, out var start, out var end,
                captureHistory: output.Length > 1))
            {
                Utf8PosixRegex.ClearOutput(output, ref _invocation);
                Complete();
                PosixWorkspace.Finish(ref _invocation);
                return false;
            }
            match = regex.WriteCaptures(start, end, in _workspace, _state, output, ref _invocation);
            PosixWorkspace.Checkpoint(ref _invocation);
            if (start == end && end == _input.Length) Complete();
            else _position = start == end ? Utf8SliceRunner.AdvancePastScalar(_input.Span, end, false) : end;
            PosixWorkspace.Finish(ref _invocation);
            return true;
        }
        catch (Utf8ExecutionDeadlineExpiredException)
        { match = default; output.Clear(); Dispose(); throw regex.CreateTimeout(); }
        catch { match = default; output.Clear(); Dispose(); throw; }
    }

    private void Complete()
    {
        _completed = true;
        _workspace.Release(ref _invocation);
        _state = [];
        _input = default;
        var use = _programUse;
        _programUse = null;
        use?.Dispose();
    }

    /// <summary>Rejects further advances and synchronously releases covered storage; repeated disposal is harmless.</summary>
    public void Dispose()
    {
        Complete();
        _regex = null;
        _invocation = default;
    }
}
