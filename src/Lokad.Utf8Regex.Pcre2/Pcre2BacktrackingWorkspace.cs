using System.Numerics;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Pcre2;

// One lexical owner acquires the fixed VM storage on the first candidate, then
// lends it to later attempts. Nested assertions own separate storage while the
// parent stays live. Acquisition and release use the owner's actual budget.
internal ref struct Pcre2BacktrackingWorkspace
{
    private bool _retain;
    private ulong _reservedBytes;
    private int[]? _words;

    internal bool EnsureInitialized(int wordCount, scoped ref Pcre2ResourceBudget budget)
    {
        if (_reservedBytes != 0 || wordCount == 0)
        {
            budget.ReserveWorking(0);
            return false;
        }
        ArgumentOutOfRangeException.ThrowIfNegative(wordCount);
        _retain = budget.CanRetainWorkspace;
        var capacity = wordCount <= 256 ? (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, wordCount)) : wordCount;
        var bytes = Utf8ConstructionBudget.ArrayBytes<int>(capacity);
        budget.ReserveWorking(bytes);
        _reservedBytes = bytes;
        budget.CheckWorkspace();
        _words = Utf8ExactStatePool<int>.Rent(capacity, _retain);
        return true;
    }

    internal readonly Span<int> Words => _words;

    internal void Dispose(scoped ref Pcre2ResourceBudget budget)
    {
        if (_words is { } words) Utf8ExactStatePool<int>.Return(words, _retain);
        _words = null;
        budget.ReleaseWorking(_reservedBytes);
        _reservedBytes = 0;
    }
}
