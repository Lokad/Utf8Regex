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
        if ((!pattern.IsUtf8 || pattern.Length is (12 or 13) &&
                (pattern[0] == '\\' && pattern[1] == 'd' || pattern[0] == '(' && pattern[1] == '?' && pattern[2] == 'm')) &&
            options == RegexOptions.CultureInvariant && scalarOptions == options &&
            !budget.HasActiveCheckpoint && !budget.HasMemoryAllowance &&
            budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
            budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
            budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth &&
            TryPrepareSettledSource(pattern, proofCompilation, budget) is { } prepared)
        {
            root = null;
            executionPatternOffset = 0;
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

    private static Utf8PreparedRegex? TryPrepareSettledSource(in Utf8ConstructionPattern pattern,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        if (pattern.IsUtf8)
        {
            if (pattern[0] == '(')
                return Utf8OwnedTreeParser.ReadSettledMultilineLabelDelimiter(pattern) is not '\0' and var delimiter
                    ? Utf8RegexPreparer.PrepareSettledUtf8MultilineLabel(delimiter, proofCompilation, budget)
                    : null;
            return Utf8OwnedTreeParser.ReadSettledOptionalDecimalSeparator(pattern) is not '\0' and var separator
                ? Utf8RegexPreparer.PrepareSettledOptionalDecimalTail(separator, proofCompilation, budget)
                : null;
        }
        var text = pattern.Text;
        if (text.Length < 5) return null;
        if (text[0] == '(')
        {
            if (text[1] == '?' && text[2] == ':' && text[^1] == ')')
                return Utf8OwnedTreeParser.ReadSettledMixedAlternation(text.AsSpan()[3..^1]) is { Split: > 0 } mixed
                    ? Utf8RegexPreparer.PrepareSettledMixedAlternation(text.AsSpan()[3..^1], mixed, proofCompilation, budget)
                    : null;
            if (text.Length == 6 && Utf8OwnedTreeParser.ReadSettledCapturedScalarReference(text) is
                not Utf8ScalarAsciiProjector.Shorthand.None and var shorthand)
                return Utf8RegexPreparer.PrepareSettledCapturedScalarReference(shorthand, proofCompilation, budget);
            if (Utf8OwnedTreeParser.ReadSettledCapturePair(text) is { First: not Utf8ScalarAsciiProjector.Shorthand.None } pair)
                return Utf8RegexPreparer.PrepareSettledCapturePair(text, pair, proofCompilation, budget);
            return Utf8OwnedTreeParser.ReadSettledCapturedAlternatives(text) is { FirstLength: > 0 } alternatives
                ? Utf8RegexPreparer.PrepareSettledCapturedAlternatives(text, alternatives, proofCompilation, budget)
                : null;
        }
        if (text[0] == '\\' && text[1] == 's' && text[2] is '[' or '(')
            return Utf8OwnedTreeParser.ReadSettledClassWindow(pattern) is { LiteralLength: > 0 } classWindow
                ? Utf8RegexPreparer.PrepareSettledClassWindow(text, classWindow, proofCompilation, budget)
                : null;
        if (text[0] == '\\' && text[1] == 'b' && text[2] == '(')
            return Utf8OwnedTreeParser.ReadSettledDecimalChain(pattern) is { Copies: > 0 } chain
                ? Utf8RegexPreparer.PrepareSettledDecimalChain(chain, proofCompilation, budget)
                : null;
        if (text[0] == '\\' && text[1] == 'd' && text[^1] == '?' &&
            Utf8OwnedTreeParser.ReadSettledOptionalDecimalSeparator(pattern) is not '\0' and var decimalSeparator)
            return Utf8RegexPreparer.PrepareSettledOptionalDecimalTail(decimalSeparator, proofCompilation, budget);
        if (char.IsAsciiLetterOrDigit(text[0]) && text.AsSpan().EndsWith("]*)?", StringComparison.Ordinal))
            return Utf8OwnedTreeParser.ReadSettledDelimitedClasses(pattern) is { PrefixLength: > 0 } classes
                ? Utf8RegexPreparer.PrepareSettledDelimitedClasses(text, classes, proofCompilation, budget)
                : null;
        return Utf8OwnedTreeParser.ReadSettledRoot(text) is
            { First: not Utf8ScalarAsciiProjector.Shorthand.None } sequence
            ? Utf8RegexPreparer.PrepareSettledRoot(text, sequence, proofCompilation, budget)
            : null;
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
