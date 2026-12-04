using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Internal.Planning;

internal static class Utf8RegexPreparer
{
    internal static Utf8PreparedRegex PrepareSettledRoot(string pattern, Utf8OwnedTreeParser.SettledRootSequence root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var leading = pattern.AsSpan(0, root.LeadingLength);
            var trailing = pattern.AsSpan(root.TrailingOffset);
            var program = Utf8SliceLowerer.LowerSettledRoot(leading, root.Class, trailing, proofCompilation, budget);

            // The unbounded class ends the fixed prefix. Both literal runs
            // are mandatory and the longest supplies the required needle.
            var leadingBytes = budget.EncodeUtf8(leading, leading.Length);
            var required = trailing.Length > leading.Length
                ? budget.EncodeUtf8(trailing, trailing.Length) : leadingBytes;
            var searchPlan = Utf8SearchPlan.Prepare(new(Utf8SearchKind.FixedDistanceAsciiLiteral)
            {
                LiteralUtf8 = leadingBytes,
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = leading.Length + 1 + trailing.Length,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, false, HasUnboundedRepeat: true),
                NativeExecutionKind.FallbackRegex, program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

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
            // These complete roots need only a minimum width from search
            // analysis. The decimal fraction and its separator are optional.
            var terminal = scalarProgram.TerminalRoot;
            // Adapters borrow candidate hints from the UTF-8 delimited form.
            var usesTerminalSearch = terminal is Utf8SliceTerminalRootKind.LazyDotLiteral or
                Utf8SliceTerminalRootKind.DecimalWithOptionalFraction ||
                terminal == Utf8SliceTerminalRootKind.DelimitedClassRepeat && analyzedRegex.SemanticRegex.Pattern is not null;
            var searchPlan = usesTerminalSearch && !budget.HasActiveCheckpoint
                ? Utf8SearchPlan.Prepare(new Utf8SearchFacts
                    { MinRequiredLength = terminal == Utf8SliceTerminalRootKind.DelimitedClassRepeat ? 2 : 1 }, scalarProgram, budget)
                : byteFacts.Enabled
                ? Utf8SearchPlan.Prepare(Utf8FrontEndSearchAnalyzer.AnalyzeTree(
                    tree!, searchOptions, budget, byteFacts.Width, byteFacts.FixedLiteral, byteFacts.RequiredLiteral, scalarProgram),
                    scalarProgram, budget)
                : Utf8SearchPlan.Prepare(analyzedRegex.SearchFacts, scalarProgram, budget, analyzedRegex.ExecutionKind);
            var result = Utf8PreparedRegex.Create(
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
