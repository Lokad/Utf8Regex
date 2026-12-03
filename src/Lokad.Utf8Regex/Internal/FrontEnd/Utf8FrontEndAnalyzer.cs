using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal static class Utf8FrontEndAnalyzer
{
    public static Utf8RegexAnalysis Analyze(Utf8SemanticRegex semanticRegex, Utf8ConstructionBudget budget,
        bool deferFallbackSearch)
    {
        var executionOptions = semanticRegex.ExecutionOptions;
        var features = semanticRegex.RuntimeTree?.Features ?? default;
        // Native literal plans require a flat graph. A known unbounded repeat
        // rules out that shape without walking the NonBacktracking tree.
        if ((executionOptions & RegexOptions.NonBacktracking) != 0 &&
            !features.HasUnboundedRepeat &&
            Lokad.Utf8Regex.Internal.Execution.Utf8SliceParser.IsNonBacktrackingFlatGraph(semanticRegex.RuntimeTree) &&
            Utf8NativeExecutionAnalyzer.TryAnalyze(semanticRegex, features, out var nativeNonBacktracking) &&
            (semanticRegex.RuntimeTree is { UsesIgnoreCase: true } || (executionOptions & RegexOptions.IgnoreCase) != 0) ==
                ((executionOptions & RegexOptions.IgnoreCase) != 0))
        {
            return nativeNonBacktracking;
        }
        if (Utf8RegexSyntax.SupportsNativeOptions(executionOptions) &&
            Utf8NativeExecutionAnalyzer.TryAnalyze(semanticRegex, features, out var analyzedRegex))
        {
            return analyzedRegex;
        }

        if (deferFallbackSearch) return Utf8RegexAnalysis.DeferFallback(semanticRegex, features);

        var searchFacts = Utf8FrontEndSearchAnalyzer.Analyze(semanticRegex, budget);
        return Utf8RegexAnalysis.Create(
            semanticRegex,
            features,
            searchFacts,
            NativeExecutionKind.FallbackRegex);
    }
}
