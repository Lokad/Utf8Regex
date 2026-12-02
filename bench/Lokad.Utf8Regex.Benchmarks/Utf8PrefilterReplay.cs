using Lokad.Utf8Regex.Internal.Planning;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Benchmarks;

internal static class Utf8PrefilterReplay
{
    public static bool Rejects(in Utf8SearchPlan plan, ReadOnlySpan<byte> input)
    {
        if (plan.RequiredPrefilterAlternatives is { } family)
        {
            foreach (var literal in family)
                if (AsciiSearch.IndexOfExact(input, literal) >= 0) return false;
            return true;
        }
        ref readonly var searcher = ref plan.RequiredLiteralSearcher;
        return searcher.HasValue && searcher.FindFirst(input) < 0;
    }
}
