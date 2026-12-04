using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

/// <summary>
/// Owns the directional core compilation flow: parse, analyze, then prepare.
/// Subject bytes and invocation runtimes are outside this layer.
/// </summary>
internal static class Utf8FrontEnd
{
    public static Utf8PreparedRegex Compile(string pattern, RegexOptions options)
        => Compile(pattern, options, options);

    internal static Utf8PreparedRegex Compile(string pattern, RegexOptions options, RegexOptions scalarOptions)
        => Compile(new Utf8ConstructionPattern(pattern), options, scalarOptions, out _, out _);

    internal static Utf8PreparedRegex Compile(Utf8ConstructionPattern pattern, RegexOptions options,
        RegexOptions scalarOptions, out Utf8TreeNode? root, out int executionPatternOffset,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default,
        Utf8ConstructionBudget? budget = null)
    {
        using var owner = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= owner!.Budget;
        if (!pattern.IsUtf8 && options == RegexOptions.CultureInvariant && scalarOptions == options &&
            !budget.HasActiveCheckpoint &&
            Utf8OwnedTreeParser.ReadSettledRoot(pattern.Text) is
                { First: not Utf8ScalarAsciiProjector.Shorthand.None } settledRoot &&
            !budget.HasMemoryAllowance &&
            budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
            budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
            budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth)
        {
            root = null;
            executionPatternOffset = 0;
            var prepared = Utf8RegexPreparer.PrepareSettledRoot(pattern.Text, settledRoot, proofCompilation, budget);
            owner?.Complete();
            return prepared;
        }
        if (!pattern.IsUtf8 && pattern.Text.Length >= 11 && pattern.Text[0] == '\\' && pattern.Text[1] == 's' &&
            options == RegexOptions.CultureInvariant && scalarOptions == options && !budget.HasActiveCheckpoint &&
            !budget.HasMemoryAllowance && budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
            budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes && budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth &&
            Utf8OwnedTreeParser.ReadSettledClassWindow(pattern) is { LiteralLength: > 0 } settledWindow)
        {
            root = null;
            executionPatternOffset = 0;
            var prepared = Utf8RegexPreparer.PrepareSettledClassWindow(pattern.Text, settledWindow, proofCompilation, budget);
            owner?.Complete();
            return prepared;
        }
        var analysis = Analyze(pattern, options, budget, deferFallbackSearch: true);
        var result = Utf8RegexPreparer.Prepare(analysis, scalarOptions, proofCompilation, budget);
        // The caller may read the root while deriving literal capture facts.
        // Published preparation holds only the results of those analyses.
        root = analysis.SemanticRegex.RuntimeTree?.Root;
        executionPatternOffset = analysis.SemanticRegex.ExecutionPatternOffset;
        owner?.Complete();
        return result;
    }

    internal static Utf8RegexAnalysis Analyze(string pattern, RegexOptions options)
    {
        using var owner = Utf8ConstructionScope.Enter();
        var analysis = Analyze(new Utf8ConstructionPattern(pattern), options, owner.Budget);
        owner.Complete();
        return analysis;
    }

    private static Utf8RegexAnalysis Analyze(Utf8ConstructionPattern pattern, RegexOptions options,
        Utf8ConstructionBudget budget, bool deferFallbackSearch = false)
    {
        budget.Checkpoint();
        var runtimeTree = Utf8OwnedTreeParser.TryParse(pattern, options, out var diagnostic, out var leadingOptions, budget);
        if (diagnostic.IsSyntaxError) throw diagnostic.ToException();
        if ((options & RegexOptions.NonBacktracking) != 0 && runtimeTree is not null &&
            Utf8NonBacktrackingGrammar.FindUnsupportedConstruct(runtimeTree.Root) is { } unsupported)
            throw new NotSupportedException($"NonBacktracking does not support {unsupported}.");
        var semanticRegex = new Utf8SemanticRegex(
            pattern.IsUtf8 ? null : pattern.Text,
            options,
            pattern.IsUtf8 ? 0 : leadingOptions.Offset,
            leadingOptions.Options,
            runtimeTree);
        return Utf8FrontEndAnalyzer.Analyze(semanticRegex, budget, deferFallbackSearch);
    }
}
