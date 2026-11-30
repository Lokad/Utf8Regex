using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.PythonRe;

// split entry points, split from the Python facade along the split ownership boundary.
/// <summary>Split entry points for <see cref="Utf8PythonRegex"/>.</summary>
public sealed partial class Utf8PythonRegex
{

    /// <summary>Splits a UTF-8 suffix into byte ranges under the original invocation controls.</summary>
    /// <remarks>Zero maxSplit is unlimited; negative performs no splits. Captured separators have positive numbers. No captured text or whole-subject coordinate map is materialized.</remarks>
    public Utf8PythonCaptureRange[] SplitRanges(ReadOnlySpan<byte> input, int maxSplit = 0, int startOffsetInBytes = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var programMemory = _programMemory;
        programMemory?.AcquireUse();
        Utf8PythonCaptureRange[] result;
        Utf8ExecutionDeadline deadline;
        try { result = SplitRangesScalar(input, maxSplit, startOffsetInBytes, cancellationToken, out deadline); }
        finally { programMemory?.ReleaseUse(); }
        if (programMemory is not null) CheckAfterRefunds(deadline, cancellationToken);
        return result;
    }


}
