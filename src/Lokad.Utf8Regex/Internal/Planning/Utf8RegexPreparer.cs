using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Internal.Planning;

internal static class Utf8RegexPreparer
{
    internal static Utf8PreparedRegex Prepare(in Utf8RegexAnalysis analyzedRegex, RegexOptions scalarOptions,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default, Utf8ConstructionBudget? budget = null)
    {
        // Front-end compilation rolls back the analysis and preparation together.
        // Standalone preparation owns its rollback so the analysis stays usable.
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            var tree = analyzedRegex.SemanticRegex.RuntimeTree;
            var searchOptions = analyzedRegex.SemanticRegex.ExecutionOptions;
            var byteFacts = analyzedRegex.NeedsFallbackSearchFacts
                ? new Utf8OwnedFindOptimizations.ByteFacts(!Utf8FrontEndSearchAnalyzer.UsesInvariantIgnoreCase(searchOptions)) : default;
            var scalarProgram = Utf8SliceParser.TryParse(scalarOptions, tree, ref byteFacts, proofCompilation, budget)
                ?? throw new InvalidOperationException("Owned preparation must produce a scalar program.");
            var anchoredLiteral = analyzedRegex.Features.HasUnboundedRepeat
                ? default : Utf8AnchoredLiteralClassifier.Classify(tree);
            var searchPlan = byteFacts.Enabled
                ? Utf8SearchPlan.Prepare(Utf8FrontEndSearchAnalyzer.AnalyzeTree(
                    tree!, searchOptions, budget, byteFacts.Width, byteFacts.FixedLiteral, byteFacts.RequiredLiteral, scalarProgram),
                    scalarProgram, budget)
                : Utf8SearchPlan.Prepare(analyzedRegex.SearchFacts, scalarProgram, budget, analyzedRegex.ExecutionKind);
            var result = Utf8PreparedRegex.Create(
                new Utf8PreparedSemanticRegex(analyzedRegex.SemanticRegex.Pattern, analyzedRegex.SemanticRegex.Options,
                    analyzedRegex.SemanticRegex.ExecutionPatternOffset, analyzedRegex.SemanticRegex.ExecutionOptions,
                    tree?.CaptureCatalog),
                analyzedRegex.Features,
                analyzedRegex.ExecutionKind,
                scalarProgram,
                searchPlan,
                analyzedRegex.LiteralUtf8,
                anchoredLiteral,
                budget);
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }
}
