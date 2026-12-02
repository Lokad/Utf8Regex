using System.Diagnostics.CodeAnalysis;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Search;
namespace Lokad.Utf8Regex.Internal.Planning;


internal readonly struct Utf8SearchPlan
{
    private sealed class PrefilterStorage(PreparedSearcher searcher)
    {
        internal readonly PreparedSearcher Searcher = searcher;
    }

    private static readonly PreparedSearcher s_emptyPrefilter;

    private Utf8SearchPlan(in Utf8SearchFacts facts, Utf8SliceProgram? scalarProgram, Utf8ConstructionBudget budget,
        NativeExecutionKind executionKind)
    {
        var kind = facts.Kind;
        var literalUtf8 = NullIfEmpty(facts.LiteralUtf8);
        var alternateLiteralsUtf8 = NullIfEmpty(facts.AlternateLiteralsUtf8);
        var canGuideFallbackStarts = facts.CanGuideFallbackStarts;
        var requiredPrefilterLiteralUtf8 = NullIfEmpty(facts.RequiredPrefilterLiteralUtf8);
        var requiredPrefilterAlternateLiteralsUtf8 = NullIfEmpty(facts.RequiredPrefilterAlternateLiteralsUtf8);
        var trailingLiteralUtf8 = NullIfEmpty(facts.TrailingLiteralUtf8);
        var minRequiredLength = facts.MinRequiredLength;
        var exactRequiredLength = facts.ExactRequiredLength;
        var maxPossibleLength = facts.MaxPossibleLength;
        var leadingBoundary = facts.LeadingBoundary;
        var trailingBoundary = facts.TrailingBoundary;
        Kind = kind;
        LiteralUtf8 = literalUtf8;
        CanGuideFallbackStarts = canGuideFallbackStarts;
        AlternateLiteralOverlap =
            kind is Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals &&
            (leadingBoundary != Utf8BoundaryRequirement.None ||
             trailingBoundary != Utf8BoundaryRequirement.None ||
             trailingLiteralUtf8 is not null)
            ? GetLiteralOverlap(alternateLiteralsUtf8)
            : Utf8AlternateLiteralOverlapKind.None;
        PreparedSubstringSearch? literalSearch = literalUtf8 is not null
            ? new PreparedSubstringSearch(literalUtf8, kind == Utf8SearchKind.AsciiFoldedByteLiteral)
            : null;
        if (scalarProgram is { RightToLeft: false, IsNonBacktracking: false, IgnoreCase: false,
                HasContiguousAnchor: false, RepeatCount: > 0, LeadingByteCandidate.First: < 0 or >= 128 } &&
            literalSearch is { IgnoreCase: false, Length: > 1 and <= 64 } prefixSearch)
        {
            _repeatPrefix = Utf8SliceRunner.PrepareRepeatPrefix(scalarProgram, prefixSearch.Needle, budget);
            if (_repeatPrefix.Any.HasValue) _repeatPrefixProgram = scalarProgram;
        }
        AlternateLiteralsUtf8 = alternateLiteralsUtf8;
        if (kind is Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals &&
            leadingBoundary == Utf8BoundaryRequirement.Boundary &&
            trailingBoundary == Utf8BoundaryRequirement.Boundary && trailingLiteralUtf8 is null &&
            alternateLiteralsUtf8 is { } boundaryLiterals)
        {
            BoundaryFamilyCounter = Utf8PackedNibbleLiteralFamilyCountStrategy.CreateBoundaryCounter(boundaryLiterals, budget);
        }
        // The packed boundary search handles long input. Its remaining routes
        // need only the exact verifier for priority, short input, and aliases.
        var multiLiteral = executionKind == NativeExecutionKind.ExactUtf8Literals && BoundaryFamilyCounter is { } boundaryCounter
            ? PreparedMultiLiteralSearch.PrepareDirectExact(alternateLiteralsUtf8!, boundaryCounter.ExactFamilyFacts, budget)
            : CreateMultiLiteralSearch(kind, alternateLiteralsUtf8);
        PreparedSearcher = CreatePreparedSearcher(kind, literalSearch, multiLiteral);
        ref readonly var multiLiteralSearch = ref PreparedSearcher.MultiLiteralSearch;
        PortfolioKind = DeterminePortfolioKind(kind, PreparedSearcher.Kind, multiLiteralSearch.Kind);
        // A short exact prefilter can share the same prepared needle as
        // candidate discovery. The runner can then reuse its first occurrence.
        _prefilterSharesCandidate = PreparedSearcher.Kind == PreparedSearcherKind.ExactLiteral &&
            requiredPrefilterLiteralUtf8 is { Length: <= 64 } &&
            PreparedSearcher.LiteralSearch.Needle.AsSpan().SequenceEqual(requiredPrefilterLiteralUtf8);
        if (!_prefilterSharesCandidate)
            _requiredPrefilter = CreateRequiredPrefilter(requiredPrefilterLiteralUtf8, requiredPrefilterAlternateLiteralsUtf8, budget);
        if (scalarProgram is not null && Utf8SliceRunner.PrepareAlignedDelimiterAlternatives(
            scalarProgram, RequiredPrefilterAlternatives, budget))
            AlignedClassDelimiterProgram = scalarProgram;
        TrailingLiteralUtf8 = trailingLiteralUtf8;
        MinRequiredLength = minRequiredLength;
        ExactRequiredLength = exactRequiredLength;
        MaxPossibleLength = maxPossibleLength;
        LeadingBoundary = leadingBoundary;
        TrailingBoundary = trailingBoundary;
    }

    public static Utf8SearchPlan Prepare(in Utf8SearchFacts facts, Utf8SliceProgram? scalarProgram = null,
        Utf8ConstructionBudget? budget = null, NativeExecutionKind executionKind = NativeExecutionKind.FallbackRegex)
    {
        // Standalone callers can recover without rolling back their search facts.
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            budget.Checkpoint();
            var plan = new Utf8SearchPlan(facts, scalarProgram, budget, executionKind);
            scope?.Complete();
            return plan;
        }
        finally { budget.LeaveDepth(); }
    }

    private static T[]? NullIfEmpty<T>(T[]? values) => values is { Length: > 0 } ? values : null;

    public Utf8SearchKind Kind { get; }

    public byte[]? LiteralUtf8 { get; }

    public bool CanGuideFallbackStarts { get; }

    private Utf8AlternateLiteralOverlapKind AlternateLiteralOverlap { get; }

    public PreparedSubstringSearch? LiteralSearch =>
        PreparedSearcher.Kind is PreparedSearcherKind.ExactLiteral or PreparedSearcherKind.IgnoreCaseLiteral
            ? PreparedSearcher.LiteralSearch : null;

    private readonly Utf8SliceProgram? _repeatPrefixProgram;
    private readonly (Utf8SearchAsciiSet Any, Utf8SearchAsciiSet Last, int DisjointEnd, bool Terminal) _repeatPrefix;

    internal bool HasTerminalRepeatPrefix => _repeatPrefix.Terminal;

    internal PreparedSubstringSearch? GetRepeatPrefixSearch(Utf8SliceProgram program,
        out (Utf8SearchAsciiSet Any, Utf8SearchAsciiSet Last, int DisjointEnd, bool Terminal) prefix)
    {
        // The alignment pairs this exact needle with these lowered instructions.
        if (ReferenceEquals(_repeatPrefixProgram, program))
        {
            prefix = _repeatPrefix;
            return LiteralSearch;
        }
        prefix = default;
        return null;
    }

    public byte[][]? AlternateLiteralsUtf8 { get; }

    internal Utf8PackedNibbleLiteralFamilyCountStrategy? BoundaryFamilyCounter { get; }

    [UnscopedRef]
    public ref readonly PreparedLiteralSetSearch AlternateLiteralSearch => ref MultiLiteralSearch.ExactSearch;

    public PreparedAsciiIgnoreCaseLiteralSetSearch? AlternateIgnoreCaseLiteralSearch =>
        MultiLiteralSearch.Kind == PreparedMultiLiteralKind.AsciiIgnoreCase ? MultiLiteralSearch.IgnoreCaseSearch : null;

    public readonly PreparedSearcher PreparedSearcher;

    // Borrow the same literal tables used by the selected searcher.
    [UnscopedRef]
    public ref readonly PreparedMultiLiteralSearch MultiLiteralSearch => ref PreparedSearcher.MultiLiteralSearch;

    public Utf8SearchPortfolioKind PortfolioKind { get; }

    // Either an independently prepared single needle or the already
    // admitted byte vectors of a required disjunction.
    private readonly object? _requiredPrefilter;
    private readonly bool _prefilterSharesCandidate;

    // The proof applies to these lowered instructions and this searcher's needles.
    internal Utf8SliceProgram? AlignedClassDelimiterProgram { get; }

    [UnscopedRef]
    public ref readonly PreparedSearcher RequiredLiteralSearcher
    {
        get
        {
            if (_prefilterSharesCandidate) return ref PreparedSearcher;
            if (_requiredPrefilter is PrefilterStorage prefilter) return ref prefilter.Searcher;
            return ref s_emptyPrefilter;
        }
    }

    internal byte[][]? RequiredPrefilterAlternatives => _requiredPrefilter as byte[][];
    internal PreparedSearcherKind RequiredPrefilterKind => RequiredPrefilterAlternatives is not null
        ? PreparedSearcherKind.MultiLiteral : RequiredLiteralSearcher.Kind;

    public Utf8ConfirmationPlan ConfirmationPlan => CreateConfirmationPlan();

    public Utf8SearchOperationPlan SearchOperation =>
        Utf8SearchStrategySelector.Create(this, ConfirmationPlan);

    public byte[]? TrailingLiteralUtf8 { get; }



    public int MinRequiredLength { get; }

    public int? ExactRequiredLength { get; }

    public int? MaxPossibleLength { get; }

    public Utf8BoundaryRequirement LeadingBoundary { get; }

    public Utf8BoundaryRequirement TrailingBoundary { get; }

    public bool HasLiteral => LiteralUtf8 is { Length: > 0 };

    public bool HasPreparedSearcher => PreparedSearcher.HasValue;


    public bool HasAlternateLiterals => AlternateLiteralsUtf8 is { Length: > 0 };

    public bool HasAlternateLiteralPrefixOverlap =>
        (AlternateLiteralOverlap & Utf8AlternateLiteralOverlapKind.SameStartPrefix) != 0;

    public bool HasAlternateLiteralProperStartOverlap =>
        (AlternateLiteralOverlap & Utf8AlternateLiteralOverlapKind.ProperStart) != 0;

    public bool HasTrailingLiteralRequirement => TrailingLiteralUtf8 is { Length: > 0 };

    public bool HasRequiredPrefilter => _prefilterSharesCandidate || _requiredPrefilter is not null;

    public bool HasBoundaryRequirements =>
        LeadingBoundary != Utf8BoundaryRequirement.None ||
        TrailingBoundary != Utf8BoundaryRequirement.None;

    private Utf8ConfirmationPlan CreateConfirmationPlan()
    {
        if (HasBoundaryRequirements && HasTrailingLiteralRequirement)
        {
            return new Utf8ConfirmationPlan(Utf8ConfirmationKind.BoundaryAndTrailingLiteral);
        }

        if (HasBoundaryRequirements || HasTrailingLiteralRequirement)
        {
            return new Utf8ConfirmationPlan(Utf8ConfirmationKind.BoundaryRequirements);
        }

        return default;
    }

    private static PreparedSearcher CreatePreparedSearcher(
        Utf8SearchKind kind, PreparedSubstringSearch? literalSearch, PreparedMultiLiteralSearch multiLiteralSearch)
    {
        return kind switch
        {
            Utf8SearchKind.ExactAsciiLiteral or Utf8SearchKind.FixedDistanceAsciiLiteral when literalSearch.HasValue
                => new PreparedSearcher(literalSearch.Value, ignoreCase: false),
            Utf8SearchKind.AsciiFoldedByteLiteral when literalSearch.HasValue
                => new PreparedSearcher(literalSearch.Value, ignoreCase: true),
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals or Utf8SearchKind.AsciiFoldedByteLiterals when multiLiteralSearch.HasValue
                => new PreparedSearcher(multiLiteralSearch),
            _ => default,
        };
    }

    private static Utf8SearchPortfolioKind DeterminePortfolioKind(
        Utf8SearchKind kind, PreparedSearcherKind searcherKind, PreparedMultiLiteralKind multiLiteralKind)
    {
        return kind switch
        {
            Utf8SearchKind.ExactAsciiLiteral
                when searcherKind == PreparedSearcherKind.ExactLiteral
                => Utf8SearchPortfolioKind.ExactLiteral,
            Utf8SearchKind.AsciiFoldedByteLiteral
                when searcherKind == PreparedSearcherKind.IgnoreCaseLiteral
                => Utf8SearchPortfolioKind.IgnoreCaseLiteral,
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals
                when multiLiteralKind == PreparedMultiLiteralKind.ExactDirect
                => Utf8SearchPortfolioKind.ExactDirectFamily,
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals
                when multiLiteralKind == PreparedMultiLiteralKind.ExactTrie
                => Utf8SearchPortfolioKind.ExactTrieFamily,
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals
                when multiLiteralKind == PreparedMultiLiteralKind.ExactAutomaton
                => Utf8SearchPortfolioKind.ExactAutomatonFamily,
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals
                when multiLiteralKind == PreparedMultiLiteralKind.ExactPacked
                => Utf8SearchPortfolioKind.ExactPackedFamily,
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals
                when multiLiteralKind == PreparedMultiLiteralKind.ExactEarliest
                => Utf8SearchPortfolioKind.ExactEarliestFamily,
            Utf8SearchKind.AsciiFoldedByteLiterals
                when multiLiteralKind == PreparedMultiLiteralKind.AsciiIgnoreCase
                => Utf8SearchPortfolioKind.AsciiIgnoreCaseFamily,
            _ => Utf8SearchPortfolioKind.None,
        };
    }

    private static PreparedMultiLiteralSearch CreateMultiLiteralSearch(
        Utf8SearchKind kind, byte[][]? alternateLiteralsUtf8)
    {
        return kind switch
        {
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals when alternateLiteralsUtf8 is { Length: > 0 }
                => PreparedMultiLiteralSearch.PrepareWithExactVerifier(alternateLiteralsUtf8),
            Utf8SearchKind.AsciiFoldedByteLiterals when alternateLiteralsUtf8 is { Length: > 0 }
                => new PreparedMultiLiteralSearch(alternateLiteralsUtf8, ignoreCase: true),
            _ => default,
        };
    }

    private static object? CreateRequiredPrefilter(byte[]? literal, byte[][]? literals, Utf8ConstructionBudget budget)
    {
        if (literal is not null)
        {
            var searcher = new PreparedSearcher(new PreparedSubstringSearch(literal, ignoreCase: false), ignoreCase: false);
            return budget.AllocateObject(searcher, static value => new PrefilterStorage(value));
        }
        if (literals is null) return null;
        // An empty member makes the entire disjunction unconditional.
        foreach (var needle in literals)
        {
            budget.Checkpoint();
            if (needle.Length == 0) return null;
        }
        return literals;
    }

    internal static Utf8AlternateLiteralOverlapKind GetLiteralOverlap(byte[][]? literals)
    {
        Utf8ConstructionScope.Checkpoint();
        if (literals is not { Length: > 1 })
        {
            return Utf8AlternateLiteralOverlapKind.None;
        }

        // A one-byte proper suffix already proves overlap if it is also a
        // branch starter. The same starter table screens the prefix pairs.
        Span<ulong> starts = stackalloc ulong[4];
        Span<ulong> ends = stackalloc ulong[4];
        starts.Clear();
        ends.Clear();
        var sharedStart = false;
        var hasEmpty = false;
        var hasNonempty = false;
        var hasInterior = false;
        foreach (var literal in literals)
        {
            Utf8ConstructionScope.Checkpoint();
            if (literal.Length == 0)
            {
                hasEmpty = true;
                continue;
            }
            hasNonempty = true;
            var first = literal[0];
            var bit = 1UL << (first & 63);
            sharedStart |= (starts[first >> 6] & bit) != 0;
            starts[first >> 6] |= bit;
            if (literal.Length > 1)
            {
                hasInterior = true;
                var last = literal[^1];
                ends[last >> 6] |= 1UL << (last & 63);
            }
        }

        var overlap = Utf8AlternateLiteralOverlapKind.None;
        if (hasEmpty)
        {
            if (hasNonempty) overlap |= Utf8AlternateLiteralOverlapKind.SameStartPrefix;
            if (hasInterior) overlap |= Utf8AlternateLiteralOverlapKind.ProperStart;
            return overlap;
        }
        var checkProperStart = hasInterior;
        for (var index = 0; index < starts.Length; index++)
        {
            if ((starts[index] & ends[index]) == 0) continue;
            overlap |= Utf8AlternateLiteralOverlapKind.ProperStart;
            checkProperStart = false;
            break;
        }

        var checkPrefix = sharedStart;
        for (var i = 0; i < literals.Length; i++)
        {
            if (!checkPrefix && !checkProperStart) return overlap;
            var candidate = literals[i];
            var checkInterior = checkProperStart && candidate.Length > 1;
            for (var j = checkInterior ? 0 : i + 1; j < literals.Length; j++)
            {
                Utf8ConstructionScope.Checkpoint();
                var alternate = literals[j];
                if (checkPrefix && i < j && candidate.Length != alternate.Length &&
                    candidate[0] == alternate[0] &&
                    AsciiSearch.HaveCommonLiteralPrefix(candidate, alternate))
                {
                    overlap |= Utf8AlternateLiteralOverlapKind.SameStartPrefix;
                    checkPrefix = false;
                }

                if (checkInterior && AsciiSearch.HasProperStartLiteralOverlap(candidate, alternate))
                {
                    overlap |= Utf8AlternateLiteralOverlapKind.ProperStart;
                    checkProperStart = checkInterior = false;
                }

                if (!checkPrefix && !checkInterior) break;
            }
        }

        return overlap;
    }

}

[Flags]
internal enum Utf8AlternateLiteralOverlapKind : byte
{
    None = 0,
    SameStartPrefix = 1,
    ProperStart = 2,
}
