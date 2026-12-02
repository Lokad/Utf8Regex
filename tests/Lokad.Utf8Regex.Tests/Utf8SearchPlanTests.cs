using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Planning;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8SearchPlanTests
{

    [Fact]
    public void ConstructorCreatesExactLiteralSearchPlanForPlainAsciiLiteral()
    {
        var regex = new Utf8Regex("needle", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactAsciiLiteral, regex.Inspection.SearchPlan.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasLiteral);
        Assert.True(regex.Inspection.SearchPlan.HasPreparedSearcher);
        Assert.Equal(PreparedSearcherKind.ExactLiteral, regex.Inspection.SearchPlan.PreparedSearcher.Kind);
        Assert.Equal(regex.Inspection.SearchPlan.PreparedSearcher.Kind, regex.Inspection.SearchPlan.PreparedSearcher.Kind);
    }

    [Fact]
    public void ConstructorCreatesIgnoreCaseSearchPlanForInvariantIgnoreCaseLiteral()
    {
        var regex = new Utf8Regex("needle", options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.AsciiFoldedByteLiteral, regex.Inspection.SearchPlan.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasLiteral);
        Assert.Equal(PreparedSearcherKind.IgnoreCaseLiteral, regex.Inspection.SearchPlan.PreparedSearcher.Kind);
    }

    [Fact]
    public void ConstructorCreatesIgnoreCaseSearchPlanForInvariantIgnoreCaseLiteralAlternation()
    {
        var regex = new Utf8Regex("needle|thread|fiber", options: RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.AsciiFoldedByteLiterals, regex.Inspection.SearchPlan.Kind);
        Assert.Equal(NativeExecutionKind.AsciiLiteralIgnoreCaseLiterals, regex.Inspection.ExecutionKind);
        Assert.Equal(Utf8SearchPortfolioKind.AsciiIgnoreCaseFamily, regex.Inspection.SearchPortfolioKind);
        Assert.True(regex.Inspection.SearchPlan.HasAlternateLiterals);
        Assert.True(regex.Inspection.SearchPlan.AlternateIgnoreCaseLiteralSearch.HasValue);
        Assert.False(regex.Inspection.SearchPlan.AlternateLiteralSearch.HasValue);
        Assert.Equal(PreparedSearcherKind.MultiLiteral, regex.Inspection.SearchPlan.PreparedSearcher.Kind);

        var alternate = regex.Inspection.SearchPlan.AlternateIgnoreCaseLiteralSearch.Value;
        var prepared = regex.Inspection.SearchPlan.MultiLiteralSearch.IgnoreCaseSearch;
        // The value search shares its owned byte array and byte-set object.
        Assert.Equal(alternate.FirstByteSearch, prepared.FirstByteSearch);
        Assert.Same(alternate.Buckets, prepared.Buckets);
        Assert.Same(alternate.BucketIndexMap, prepared.BucketIndexMap);
    }

    [Fact]
    public void ScalarFallbackRetainsSearchFactsAndWholeScalarMatch()
    {
        var regex = new Utf8Regex("a.*b", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactAsciiLiteral, regex.Inspection.SearchPlan.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasLiteral);
        Assert.True(regex.Inspection.SearchPlan.PreparedSearcher.HasValue);
        Assert.Equal(1, regex.Count("a😀b"u8));
        Assert.Equal(6, (regex.Match("a😀b"u8).EndOffsetInBytes - regex.Match("a😀b"u8).StartOffsetInBytes));
    }

    [Theory]
    [InlineData(@"\b(\w+)\s+(Holmes|Watson)", RegexOptions.None)]
    [InlineData(@"\b(\w+)\s+(Holmes|Watson)", RegexOptions.RightToLeft)]
    [InlineData(@"(?<x>é😀)(?(x)[ab]{1,3}|c)", RegexOptions.None)]
    [InlineData(@"(?i:Kelvin)[\p{Lu}\p{Nd}]+", RegexOptions.None)]
    [InlineData(@"(?<!é)(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?!😀)", RegexOptions.None)]
    public void FallbackCompilationPreservesStandaloneSearchFacts(string pattern, RegexOptions options)
    {
        options |= RegexOptions.CultureInvariant;
        var standalone = Utf8RegexPreparer.Prepare(Utf8FrontEnd.Analyze(pattern, options), options);
        var compiled = Utf8FrontEnd.Compile(pattern, options);
        Assert.Equal(NativeExecutionKind.FallbackRegex, compiled.ExecutionKind);

        ref readonly var expected = ref standalone.SearchPlan;
        ref readonly var actual = ref compiled.SearchPlan;
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal(expected.MinRequiredLength, actual.MinRequiredLength);
        Assert.Equal(expected.ExactRequiredLength, actual.ExactRequiredLength);
        Assert.Equal(expected.MaxPossibleLength, actual.MaxPossibleLength);
        Assert.Equal(expected.CanGuideFallbackStarts, actual.CanGuideFallbackStarts);
        Assert.Equal(expected.LiteralUtf8, actual.LiteralUtf8);
        Assert.Equal(expected.LeadingBoundary, actual.LeadingBoundary);
        Assert.Equal(expected.TrailingBoundary, actual.TrailingBoundary);
    }

    [Fact]
    public void ConstructorCanCreateAlternationPrefixSearchPlanForAsciiAlternation()
    {
        var regex = new Utf8Regex("cat|horse", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactAsciiLiterals, regex.Inspection.SearchPlan.Kind);
        Assert.Equal(NativeExecutionKind.ExactUtf8Literals, regex.Inspection.ExecutionKind);
        Assert.NotEqual(Utf8SearchPortfolioKind.None, regex.Inspection.SearchPortfolioKind);
        Assert.True(regex.Inspection.SearchPlan.HasAlternateLiterals);
        Assert.True(regex.Inspection.SearchPlan.AlternateLiteralSearch.HasValue);
        Assert.Equal(PreparedSearcherKind.MultiLiteral, regex.Inspection.SearchPlan.PreparedSearcher.Kind);
        Assert.Equal(["cat", "horse"], regex.Inspection.SearchPlan.AlternateLiteralsUtf8!.Select(Encoding.UTF8.GetString));
    }

    [Fact]
    public void ConstructorCanCreateAlternationSearchPlanForUtf8Alternation()
    {
        var regex = new Utf8Regex("café|niño", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactUtf8Literals, regex.Inspection.SearchPlan.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasAlternateLiterals);
        Assert.True(regex.Inspection.SearchPlan.AlternateLiteralSearch.HasValue);
        Assert.Equal(["café", "niño"], regex.Inspection.SearchPlan.AlternateLiteralsUtf8!.Select(Encoding.UTF8.GetString));
    }

    [Fact]
    public void ConstructorCanCreateBoundaryWrappedAlternationSearchPlanForUtf8Alternation()
    {
        var regex = new Utf8Regex(@"\b(?:café|niño)\b", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactUtf8Literals, regex.Inspection.SearchPlan.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasAlternateLiterals);
        Assert.True(regex.Inspection.SearchPlan.AlternateLiteralSearch.HasValue);
        Assert.Equal(Utf8BoundaryRequirement.Boundary, regex.Inspection.SearchPlan.LeadingBoundary);
        Assert.Equal(Utf8BoundaryRequirement.Boundary, regex.Inspection.SearchPlan.TrailingBoundary);
        Assert.Equal(["café", "niño"], regex.Inspection.SearchPlan.AlternateLiteralsUtf8!.Select(Encoding.UTF8.GetString));
    }

    [Fact]
    public void ConstructorCanSelectEarliestPortfolioForTinyLongUtf8Alternation()
    {
        var regex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.ExactAsciiLiterals, regex.Inspection.SearchPlan.Kind);
        Assert.Equal(Utf8SearchPortfolioKind.ExactEarliestFamily, regex.Inspection.SearchPortfolioKind);
        Assert.Equal(PreparedMultiLiteralKind.ExactEarliest, regex.Inspection.SearchPlan.MultiLiteralSearch.Kind);
    }

    [Fact]
    public void ConstructorCanCreateRequiredLiteralPrefilterForComplexFallbackPattern()
    {
        const string pattern = "(?:foo((?:ASIA|AKIA|AROA|AIDA)[A-Z0-7]{16}).*?[a-zA-Z0-9+/]{40}|[a-zA-Z0-9+/]{40}.*?bar((?:ASIA|AKIA|AROA|AIDA)[A-Z0-7]{16}))";
        var analysis = Utf8FrontEnd.Analyze(pattern, RegexOptions.CultureInvariant);
        var family = Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(analysis.SemanticRegex.RuntimeTree!.Root);
        Assert.True(family.Alternatives is { Length: > 1 }, DumpNode(analysis.SemanticRegex.RuntimeTree.Root));

        var regex = new Utf8Regex(pattern, options: RegexOptions.CultureInvariant);

        // Neither foo nor bar is mandatory across both branches. The shared
        // covering credential family remains the required prefilter.
        Assert.Equal(Utf8SearchKind.None, regex.Inspection.SearchPlan.Kind);
        Assert.Equal(PreparedSearcherKind.MultiLiteral, regex.Inspection.SearchPlan.RequiredPrefilterSearcher.Kind);
        Assert.True(regex.Inspection.SearchPlan.HasRequiredPrefilter);
        Assert.Equal(["AIDA", "AKIA", "AROA", "ASIA"], regex.Inspection.SearchPlan.RequiredPrefilterSearcher.ExactMultiLiterals!.Select(Encoding.UTF8.GetString));
        foreach (var subject in new[] { "fooASIA" + new string('A', 56), new string('A', 40) + "barASIA" + new string('A', 16) })
        {
            var input = Encoding.UTF8.GetBytes(subject);
            Assert.True(regex.IsMatch(input));
            Assert.Equal(1, regex.Count(input));
            var match = regex.Match(input);
            Assert.True(match.Success);
            Assert.Equal((0, input.Length), (match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
        }
    }

    [Fact]
    public void NativeSearchPlanUsesPreparedSearcherForExactLiteral()
    {
        var regex = new Utf8Regex("abc", options: RegexOptions.CultureInvariant);

        Assert.Equal(PreparedSearcherKind.ExactLiteral, regex.Inspection.SearchPlan.PreparedSearcher.Kind);
        Assert.Equal(Utf8SearchOperationKind.DirectSearch, regex.Inspection.SearchPlan.SearchOperation.Kind);
    }

    [Fact]
    public void SearchPlanCarriesHybridStrategyForLargeAutomatonLiteralFamilies()
    {
        var regex = new Utf8Regex("Sherlock Holmes|John Watson|Irene Adler|Inspector Lestrade|Professor Moriarty", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchOperationKind.HybridSearch, regex.Inspection.SearchPlan.SearchOperation.Kind);
        Assert.Equal(Utf8SearchObservabilityKind.Effectiveness, regex.Inspection.SearchPlan.SearchOperation.ObservabilityKind);
    }

    [Theory]
    [InlineData("[ab]{5}", RegexOptions.CultureInvariant)]
    [InlineData("[ab]{6}", RegexOptions.CultureInvariant)]
    [InlineData("[ab]{6}", RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    public void UniformLiteralFamilyCountsInOrderWithRootSeeking(string pattern, RegexOptions options)
    {
        using var regex = new Utf8Regex(pattern, options);
        var comparator = new Regex(pattern, options);
        string[] subjects = ["é abbabbab ababab aabba", new string('x', 8192) + "中 ababab", new string('x', 8192) + "aaaaax"];
        foreach (var text in subjects)
        {
            var input = Encoding.UTF8.GetBytes(text);
            using var diagnostics = Utf8SearchDiagnosticsSession.Start();
            Assert.Equal(comparator.Count(text), regex.Count(input));
            Assert.Equal(Utf8ExecutionRoute.LiteralFamilyPreparedNonOverlapping, diagnostics.ExecutionRoute);
        }
    }

    [Fact]
    public void SearchPlanCarriesConfirmationAndProjectionPlans()
    {
        var boundaryRegex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);
        var fallbackRegex = new Utf8Regex("a.*b", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8ConfirmationKind.BoundaryRequirements, boundaryRegex.Inspection.SearchPlan.ConfirmationPlan.Kind);
        Assert.Equal(Utf8ConfirmationKind.None, fallbackRegex.Inspection.SearchPlan.ConfirmationPlan.Kind);
    }

    [Fact]
    public void SearchPlanCarriesExecutablePipelines()
    {
        var regex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);
        var fallbackRegex = new Utf8Regex("a.*b", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchOperationKind.SearchThenConfirm, regex.Inspection.SearchPlan.SearchOperation.Kind);
        Assert.Equal(Utf8ConfirmationKind.BoundaryRequirements, regex.Inspection.SearchPlan.SearchOperation.Confirmation.Kind);

        Assert.Equal(Utf8SearchOperationKind.PrefilterThenSearch, fallbackRegex.Inspection.SearchPlan.SearchOperation.Kind);
        Assert.Equal(Utf8ConfirmationKind.None, fallbackRegex.Inspection.SearchPlan.SearchOperation.Confirmation.Kind);
    }

    [Fact]
    public void CompiledFamiliesUseSelectedRuntimesAndNativeKernels()
    {
        const RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        var literal = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: options);
        var fallback = new Utf8Regex("a.*b", options: options);
        var identifier = new Utf8Regex(@"\b(?:record|struct|class)\s+[A-Z][A-Za-z0-9_]+", options: options);
        var window = new Utf8Regex(@"\bpublic\s+async\b", options: options);

        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, literal.Inspection.CompiledEngineKind);
        Assert.Equal(Utf8CompiledEngineKind.FallbackRegex, fallback.Inspection.CompiledEngineKind);
        Assert.Equal(1, literal.Count("Task"u8));
        Assert.Equal(1, fallback.Count("axb"u8));
        Assert.Equal(1, identifier.Count("class Bravo"u8));
        Assert.Equal(1, window.Count("public async"u8));
    }

    [Fact]
    public void RegexPlanCarriesExplicitPrimaryExecutionEngineKinds()
    {
        var literalFamily = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);
        var fallback = Utf8FrontEnd.Compile("a.*b", RegexOptions.CultureInvariant);

        Assert.True(literalFamily.Inspection.SearchPlan.HasPreparedSearcher);
        Assert.True(fallback.SearchPlan.HasPreparedSearcher);
        Assert.Equal(Utf8CompiledEngineKind.LiteralFamily, Utf8CompiledEngineSelector.Select(literalFamily.Inspection.PreparedRegex));
        Assert.Equal(Utf8CompiledEngineKind.FallbackRegex, Utf8CompiledEngineSelector.Select(fallback));
    }

    [Fact]
    public void EmittedLiteralFamilyCounterMatchesInstructionExecutor()
    {
        var regex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);
        var input = Encoding.UTF8.GetBytes("Task task ValueTask IAsyncEnumerableX IAsyncEnumerable");

        Assert.True(Utf8EmittedLiteralFamilyCounter.TryCreate(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, out var counter));
        Assert.NotNull(counter);
        Assert.Equal(
            Utf8BackendInstructionExecutor.CountLiteralFamily(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, input, budget: Utf8ExecutionDeadline.Infinite),
            counter!.Count(input));
    }

    [Fact]
    public void EmittedLiteralFamilyCounterSupportsSharedPrefixBoundaries()
    {
        var regex = new Utf8Regex(@"\b(?:LogTrace|LogDebug|LogInformation|LogWarning|LogError)\b", options: RegexOptions.CultureInvariant);
        var plan = regex.Inspection.SearchPlan;
        var input = Encoding.UTF8.GetBytes("LogTrace xLogError LogWarning_ LogDebug");

        Assert.Equal(Utf8SearchKind.ExactAsciiLiterals, plan.Kind);
        Assert.True(Utf8EmittedLiteralFamilyCounter.TryCreate(plan, plan.SearchOperation, out var counter));
        Assert.NotNull(counter);
        Assert.Equal(2, counter!.Count(input));
    }

    [Fact]
    public void EmittedLiteralFamilyCounterMatchesInstructionExecutorForIsMatch()
    {
        using var regex = new Utf8Regex("redder|redbird", options: RegexOptions.CultureInvariant);
        var hit = "é red redbirdX redder"u8;
        var miss = "é reddish redbi"u8;

        Assert.True(Utf8EmittedLiteralFamilyCounter.TryCreate(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, out var counter));
        Assert.NotNull(counter);
        Assert.Equal(
            Utf8BackendInstructionExecutor.IsMatchLiteralFamily(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, hit, budget: Utf8ExecutionDeadline.Infinite, rightToLeft: false),
            counter!.IsMatch(hit));
        Assert.Equal(
            Utf8BackendInstructionExecutor.IsMatchLiteralFamily(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, miss, budget: Utf8ExecutionDeadline.Infinite, rightToLeft: false),
            counter.IsMatch(miss));
    }

    [Fact]
    public void EmittedLiteralFamilyCounterMatchesInstructionExecutorForFirstMatch()
    {
        using var regex = new Utf8Regex("redder|redbird", options: RegexOptions.CultureInvariant);
        var hit = "é red redbirdX redder"u8;
        var miss = "é reddish redbi"u8;

        Assert.True(Utf8EmittedLiteralFamilyCounter.TryCreate(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, out var counter));
        Assert.NotNull(counter);

        Assert.True(counter!.TryMatch(hit, out var emittedIndex, out var emittedLength));
        var interpreted = Utf8BackendInstructionExecutor.MatchLiteralFamily(regex.Inspection.SearchPlan, regex.Inspection.SearchPlan.SearchOperation, hit, budget: Utf8ExecutionDeadline.Infinite, rightToLeft: false);
        Assert.True(interpreted.Success);
        Assert.Equal(interpreted.StartOffsetInBytes, emittedIndex);
        Assert.Equal((interpreted.EndOffsetInBytes - interpreted.StartOffsetInBytes), emittedLength);

        Assert.False(counter.TryMatch(miss, out emittedIndex, out emittedLength));
        Assert.Equal(-1, emittedIndex);
        Assert.Equal(0, emittedLength);
    }

    [Fact]
    public void UnconstrainedExactLiteralFamilyFindsByteRangesInMixedText()
    {
        using var regex = new Utf8Regex("alpha|bravo|charlie|delta|echo", options: RegexOptions.CultureInvariant);
        var input = "é ALPHA alpha bravo CHARLIE delta echo 😀"u8;

        Assert.Equal(4, regex.Count(input));
        Assert.True(regex.IsMatch(input));
        Assert.Equal(new Utf8CaptureRange(9, 14), regex.Match(input));
    }

    [Fact]
    public void UnconstrainedIgnoreCaseLiteralFamilyUsesPreparedInstructionLoop()
    {
        var regex = new Utf8Regex(            "Sherlock Holmes|John Watson|Irene Adler|Inspector Lestrade|Professor Moriarty", options:             RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var plan = regex.Inspection.SearchPlan;

        Assert.Equal(Utf8ConfirmationKind.None, plan.SearchOperation.Confirmation.Kind);
        Assert.NotNull(regex.Inspection.CompiledRuntime);
        Assert.False(regex.Inspection.HasEmittedLiteralFamily);
        Assert.False(Utf8EmittedLiteralFamilyCounter.TryCreate(plan, plan.SearchOperation, out _));
    }

    [Fact]
    public void SearchGuidedOwnedRuntimeMatchesTheOriginalHitAndMissSubjects()
    {
        var regex = new Utf8Regex("a.*b", options: RegexOptions.CultureInvariant);
        var analysis = Utf8FrontEnd.Compile("a.*b", RegexOptions.CultureInvariant);
        var hit = Encoding.UTF8.GetBytes("zzza123bzzz");
        var miss = Encoding.UTF8.GetBytes("zzza123czzz");
        Assert.True(regex.IsMatch(hit));
        Assert.Equal(1, regex.Count(hit));
        Assert.False(regex.IsMatch(miss));
        Assert.Equal(0, regex.Count(miss));
    }

    [Fact]
    public void ProductionSearchCanCountAndMatchLiteralFamilies()
    {
        var regex = new Utf8Regex(@"\b(?:Task|ValueTask|IAsyncEnumerable)\b", options: RegexOptions.CultureInvariant);
        var input = Encoding.UTF8.GetBytes("Task task ValueTask IAsyncEnumerableX IAsyncEnumerable");

        var plan = regex.Inspection.SearchPlan;
        Assert.Equal(3, Utf8BackendInstructionExecutor.CountLiteralFamily(plan, plan.SearchOperation,
            input, budget: Utf8ExecutionDeadline.Infinite));
        Assert.True(Utf8BackendInstructionExecutor.IsMatchLiteralFamily(plan, plan.SearchOperation,
            input, budget: Utf8ExecutionDeadline.Infinite, rightToLeft: false));
    }

    [Fact]
    public void QuotedRelationsCanCountRepeatedForwardWindows()
    {
        const string pattern = "(('|\")((?:ASIA|AKIA|AROA|AIDA)([A-Z0-7]{16}))('|\").*?(\\n^.*?){0,4}(('|\")[a-zA-Z0-9+/]{40}('|\"))+|('|\")[a-zA-Z0-9+/]{40}('|\").*?(\\n^.*?){0,3}('|\")((?:ASIA|AKIA|AROA|AIDA)([A-Z0-7]{16}))('|\"))+";
        const string input = "\"AIDAABCDEFGHIJKLMNOP\"\nctx = 1\nctx = 2\n\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"\n\n\"AIDAABCDEFGHIJKLMNOP\"\nctx = 3\nctx = 4\n\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"\n";
        var regex = new Utf8Regex(pattern, options: RegexOptions.Multiline);
        var bytes = Encoding.UTF8.GetBytes(input);
        Assert.Equal(2, regex.Count(bytes));

        var match = regex.Match(bytes);
        Assert.True(match.Success);
        Assert.Equal(0, match.StartOffsetInBytes);
    }

    [Fact]
    public void VariableGapRequiredLiteralRetainsSearchFacts()
    {
        const string pattern = "[A-Za-z]{10}\\s+[\\s\\S]{0,100}Result[\\s\\S]{0,100}\\s+[A-Za-z]{10}";
        var analysis = Utf8FrontEnd.Compile(pattern, RegexOptions.None);
        Assert.Equal(Utf8SearchKind.ExactAsciiLiteral, analysis.SearchPlan.Kind);
    }

    [Fact]
    public void NoqaMatchesAsciiAndUnicodeWhitespaceInBothDirections()
    {
        const string pattern = "(\\s*)((?:# [Nn][Oo][Qq][Aa])(?::\\s?(([A-Z]+[0-9]+(?:[,\\s]+)?)+))?)";
        var asciiPattern = pattern.Replace("\\s", "[\\t-\\r ]", StringComparison.Ordinal);
        foreach (var (regexPattern, subject) in new[]
        {
            (asciiPattern, "   # NOQA: ABC123"), (pattern, "   # NOQA: ABC123"),
            (pattern, "\u00a0# NOQA: ABC123"), (pattern, "\u2003# NOQA: ABC123"),
        })
        foreach (var mode in new[] { RegexOptions.None, RegexOptions.Compiled, RegexOptions.RightToLeft, RegexOptions.Compiled | RegexOptions.RightToLeft })
        {
            using var regex = new Utf8Regex(regexPattern, options: mode);
            var bytes = Encoding.UTF8.GetBytes(subject);
            Assert.True(regex.IsMatch(bytes));
            Assert.Equal(1, regex.Count(bytes));
            var match = regex.Match(bytes);
            Assert.Equal((0, bytes.Length), (match.StartOffsetInBytes, match.EndOffsetInBytes));
            var detailed = Utf8MatchSequence.First(regex.CreateMatchCursor(bytes));
            Assert.Equal((0, bytes.Length), (detailed.Value.StartOffsetInBytes, detailed.Value.EndOffsetInBytes));
        }
    }

    [Fact]
    public void ExactLengthFallbackSliceVerificationRequiresFullCandidateCoverage()
    {
        var regex = new Utf8Regex("(foo)\\1", options: RegexOptions.CultureInvariant);

        Assert.True(regex.IsMatch(Encoding.UTF8.GetBytes("xxfoofooyy")));
        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes("xxfooxxxyy")));
    }

    [Theory]
    [InlineData("^ab", "xxab")]
    [InlineData("^ab", "xxabxxab")]
    [InlineData("^a", "xa")]
    [InlineData("\\Aab", "xab")]
    [InlineData("^ab", "abxx")]
    [InlineData("\\Aab", "abxx")]
    [InlineData("(?m:^ab)", "ab")]
    [InlineData("(?m:^ab)", "x\nab")]
    public void StartAnchoredCandidatesVerifyAgainstTheTrueStringStart(string pattern, string inputText)
    {
        // Bounded slices rebase ^ and \\A to the slice start; verification must use
        // the full-tail anchored mode so misses away from the string start stay misses.
        var input = Encoding.UTF8.GetBytes(inputText);
        var oracle = new Regex(pattern, RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);
        var regex = new Utf8Regex(pattern, options: RegexOptions.CultureInvariant);

        Assert.Equal(oracle.IsMatch(inputText), regex.IsMatch(input));
        Assert.Equal(oracle.Matches(inputText).Count, regex.Count(input));
        var expected = oracle.Match(inputText);
        var actual = regex.Match(input);
        Assert.Equal(expected.Success, actual.Success);
        if (expected.Success)
        {
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(inputText.AsSpan(0, expected.Index)), actual.StartOffsetInBytes);
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(inputText.AsSpan(expected.Index, expected.Length)), (actual.EndOffsetInBytes - actual.StartOffsetInBytes));
        }

        var expectedDetailed = oracle.Match(inputText);
        var actualDetailed = Utf8MatchSequence.First(regex.CreateMatchCursor(input));
        Assert.Equal(expectedDetailed.Success, actualDetailed.Success);
    }

    [Fact]
    public void OffsetMatchingReusesOnePreparedUnicodeProgram()
    {
        var input = Encoding.UTF8.GetBytes("éfoofooéfoofoo");
        var regex = new Utf8Regex("(foo)\\1", options: RegexOptions.CultureInvariant);
        var first = regex.Match(input);
        var second = regex.Match(input, first.StartOffsetInBytes + (first.EndOffsetInBytes - first.StartOffsetInBytes), []);
        Assert.Equal((2, 6), (first.StartOffsetInBytes, (first.EndOffsetInBytes - first.StartOffsetInBytes)));
        Assert.Equal((10, 6), (second.StartOffsetInBytes, (second.EndOffsetInBytes - second.StartOffsetInBytes)));
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant, 25, 48)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.RightToLeft, 49, 64)]
    public void BoundedLiteralAlternativesUseStartCandidatesForPublicMatches(
        RegexOptions options, int expectedStart, int expectedEnd)
    {
        using var regex = new Utf8Regex(@"(?:using var|await using var)[A-Z]{1,3}await", options);
        var input = "😀using varABCDawait / await using varABCawait using varZawait"u8;
        Assert.Equal(2, regex.Count(input));
        var match = regex.Match(input);
        Assert.True(match.Success);
        Assert.Equal((expectedStart, expectedEnd), (match.StartOffsetInBytes, match.EndOffsetInBytes));
    }

    private static string DumpNode(Utf8TreeNode node, int depth = 0)
    {
        var indent = new string(' ', depth * 2);
        var line = $"{indent}{node.Kind} ch={node.Ch} str={node.Str ?? "<null>"} m={node.M} n={node.N} children={node.ChildCount}";
        if (node.ChildCount == 0)
        {
            return line;
        }

        return line + Environment.NewLine + string.Join(Environment.NewLine,
            Enumerable.Range(0, node.ChildCount).Select(index => DumpNode(node.Child(index), depth + 1)));
    }

    [Fact]
    public void ConstructorCanCreateTrailingFixedLengthAnchorSearchPlan()
    {
        var regex = new Utf8Regex(@"abc\z", options: RegexOptions.CultureInvariant);

        Assert.Equal(Utf8SearchKind.TrailingAnchorFixedLengthEnd, regex.Inspection.SearchPlan.Kind);
        Assert.Equal(3, regex.Inspection.SearchPlan.MinRequiredLength);
    }

    [Fact]
    public void ExactLiteralKernelSupportsSharedFirstByteFamilies()
    {
        var search = new PreparedLiteralSetSearch(
        [
            Encoding.UTF8.GetBytes("amber"),
            Encoding.UTF8.GetBytes("atlas"),
            Encoding.UTF8.GetBytes("axiom"),
            Encoding.UTF8.GetBytes("adore"),
        ]);
        var input = Encoding.UTF8.GetBytes("scan:aqqqq;scan:amber;scan:aqqqq;scan:axiom;");

        Assert.Equal(PreparedLiteralSetStrategy.Bucketed, search.Strategy);
        var first = search.IndexOf(input);
        var last = search.LastIndexOf(input);

        Assert.Equal("amber", Encoding.UTF8.GetString(input.AsSpan(first, 5)));
        Assert.Equal("axiom", Encoding.UTF8.GetString(input.AsSpan(last, 5)));
    }

    [Fact]
    public void ExactLiteralKernelSupportsMixedBucketsWithSharedFirstByteFamilies()
    {
        var search = new PreparedLiteralSetSearch(
        [
            Encoding.UTF8.GetBytes("amber"),
            Encoding.UTF8.GetBytes("atlas"),
            Encoding.UTF8.GetBytes("axiom"),
            Encoding.UTF8.GetBytes("adore"),
            Encoding.UTF8.GetBytes("needle"),
        ]);
        var input = Encoding.UTF8.GetBytes("scan:aqqqq;scan:needle;scan:aqqqq;scan:amber;");

        Assert.Equal(PreparedLiteralSetStrategy.UniqueAnchorByte, search.Strategy);
        var first = search.IndexOf(input);
        var last = search.LastIndexOf(input);

        Assert.Equal("needle", Encoding.UTF8.GetString(input.AsSpan(first, 6)));
        Assert.Equal("amber", Encoding.UTF8.GetString(input.AsSpan(last, 5)));
    }

    [Fact]
    public void ExactLiteralKernelUsesSingleLiteralBucketStrategyWhenBucketsAreUnique()
    {
        var search = new PreparedLiteralSetSearch(
        [
            Encoding.UTF8.GetBytes("abc"),
            Encoding.UTF8.GetBytes("dbc"),
            Encoding.UTF8.GetBytes("ebc"),
            Encoding.UTF8.GetBytes("fbc"),
        ]);
        var input = Encoding.UTF8.GetBytes("scan:zebra;scan:ebc;scan:fbc;");

        Assert.Equal(PreparedLiteralSetStrategy.SingleLiteralBuckets, search.Strategy);
        Assert.Equal(16, search.IndexOf(input));
    }

    [Fact]
    public void ExactLiteralKernelUsesSingleLiteralBucketsWhenFirstBytesAlreadyDisambiguateLiterals()
    {
        var search = new PreparedLiteralSetSearch(
        [
            Encoding.UTF8.GetBytes("cab"),
            Encoding.UTF8.GetBytes("dad"),
            Encoding.UTF8.GetBytes("eaf"),
        ]);
        var input = Encoding.UTF8.GetBytes("xxeafxx");

        Assert.Equal(PreparedLiteralSetStrategy.SingleLiteralBuckets, search.Strategy);
        Assert.Equal(2, search.IndexOf(input));
    }

    [Fact]
    public void ExactLiteralKernelUsesPreparedTrieForLargerLiteralFamilies()
    {
        var search = new PreparedLiteralSetSearch(
        [
            Encoding.UTF8.GetBytes("abacus"),
            Encoding.UTF8.GetBytes("absorb"),
            Encoding.UTF8.GetBytes("accord"),
            Encoding.UTF8.GetBytes("acumen"),
            Encoding.UTF8.GetBytes("anchor"),
            Encoding.UTF8.GetBytes("anthem"),
            Encoding.UTF8.GetBytes("aspire"),
            Encoding.UTF8.GetBytes("aviate"),
            Encoding.UTF8.GetBytes("beacon"),
            Encoding.UTF8.GetBytes("binary"),
            Encoding.UTF8.GetBytes("bronze"),
            Encoding.UTF8.GetBytes("candid"),
            Encoding.UTF8.GetBytes("cobble"),
            Encoding.UTF8.GetBytes("cortex"),
            Encoding.UTF8.GetBytes("dynamo"),
            Encoding.UTF8.GetBytes("needle"),
        ]);
        var input = Encoding.UTF8.GetBytes("scan:haystack;scan:beacon;scan:needle;");

        Assert.Equal(PreparedLiteralSetStrategy.MultiLiteralTrie, search.Strategy);
        var first = search.IndexOf(input);
        var last = search.LastIndexOf(input);

        Assert.Equal("beacon", Encoding.UTF8.GetString(input.AsSpan(first, 6)));
        Assert.Equal("needle", Encoding.UTF8.GetString(input.AsSpan(last, 6)));
        Assert.True(search.TryGetMatchedLiteralLength(input, first, out var matchedLength));
        Assert.Equal(6, matchedLength);
    }
}
