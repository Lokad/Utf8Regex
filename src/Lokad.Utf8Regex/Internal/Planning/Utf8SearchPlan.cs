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
        PreparedSubstringSearch? literalSearch = literalUtf8 is not null
            ? new PreparedSubstringSearch(literalUtf8, kind == Utf8SearchKind.AsciiFoldedByteLiteral)
            : null;
        if (scalarProgram is { RightToLeft: false, IsNonBacktracking: false, IgnoreCase: false,
                HasContiguousAnchor: false, RepeatCount: > 0, LeadingByteCandidate.First: < 0 or >= 128,
                Instructions: [{ Kind: Utf8SliceInstructionKind.RepeatGreedy or Utf8SliceInstructionKind.Boundary or
                    Utf8SliceInstructionKind.CaptureStart or Utf8SliceInstructionKind.CaptureEnd }, ..] } &&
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
        PreparedSearcher = kind switch
        {
            Utf8SearchKind.ExactAsciiLiteral or Utf8SearchKind.FixedDistanceAsciiLiteral when literalSearch is { } exact
                => new PreparedSearcher(exact, ignoreCase: false),
            Utf8SearchKind.AsciiFoldedByteLiteral when literalSearch is { } folded
                => new PreparedSearcher(folded, ignoreCase: true),
            Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals or Utf8SearchKind.AsciiFoldedByteLiterals
                when alternateLiteralsUtf8 is { } family
                => CreateFamilySearcher(kind, family, executionKind == NativeExecutionKind.ExactUtf8Literals
                    ? BoundaryFamilyCounter : null, budget),
            _ => default,
        };
        ref readonly var multiLiteralSearch = ref PreparedSearcher.MultiLiteralSearch;
        if (kind is Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals &&
            alternateLiteralsUtf8 is { Length: > 1 } &&
            (leadingBoundary != Utf8BoundaryRequirement.None ||
             trailingBoundary != Utf8BoundaryRequirement.None ||
             trailingLiteralUtf8 is not null))
        {
            AlternateLiteralOverlap = GetLiteralOverlap(alternateLiteralsUtf8, multiLiteralSearch.ExactSearch.SearchData, budget);
        }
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

    private static PreparedSearcher CreateFamilySearcher(
        Utf8SearchKind kind, byte[][] literals, Utf8PackedNibbleLiteralFamilyCountStrategy? boundaryCounter,
        Utf8ConstructionBudget budget)
    {
        // Keep the family value off the stack of single-literal and empty
        // plans. A packed boundary counter only needs the exact verifier.
        var family = boundaryCounter is not null
            ? PreparedMultiLiteralSearch.PrepareDirectExact(literals, boundaryCounter.ExactFamilyFacts, budget)
            : kind == Utf8SearchKind.AsciiFoldedByteLiterals
                ? new PreparedMultiLiteralSearch(literals, ignoreCase: true)
                : PreparedMultiLiteralSearch.PrepareWithExactVerifier(literals);
        return family.HasValue ? new PreparedSearcher(family) : default;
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

    internal static Utf8AlternateLiteralOverlapKind GetLiteralOverlap(byte[][] literals,
        in AsciiExactLiteralSearchData data, Utf8ConstructionBudget budget)
    {
        const Utf8AlternateLiteralOverlapKind both = Utf8AlternateLiteralOverlapKind.SameStartPrefix |
            Utf8AlternateLiteralOverlapKind.ProperStart;
        budget.Checkpoint();
        var overlap = Utf8AlternateLiteralOverlapKind.None;
        if (literals.Length < 2) return overlap;
        if (data.ShortestLength == 0)
        {
            // Exact search canonicalizes the unconditional family to one
            // empty bucket. The caller still has the original alternatives.
            foreach (var literal in literals)
            {
                budget.Checkpoint();
                if (literal.Length > 1) return both;
                if (literal.Length == 1) overlap = Utf8AlternateLiteralOverlapKind.SameStartPrefix;
            }
            return overlap;
        }

        // A complete one-byte suffix needs only its existing head bucket.
        foreach (var literal in literals)
        {
            budget.Checkpoint();
            if (literal.Length > 1 && data.FindBucket(literal[^1]) >= 0)
            {
                overlap = Utf8AlternateLiteralOverlapKind.ProperStart;
                break;
            }
        }
        if (overlap == Utf8AlternateLiteralOverlapKind.ProperStart && data.Buckets.Length == literals.Length)
            return overlap;

        foreach (var bucket in data.Buckets)
        {
            budget.Checkpoint();
            var group = bucket.Literals;
            for (var index = 0; index < group.Length; index++)
            {
                budget.Checkpoint();
                var literal = group[index];
                if ((overlap & Utf8AlternateLiteralOverlapKind.SameStartPrefix) == 0)
                {
                    for (var next = index + 1; next < group.Length; next++)
                    {
                        budget.Checkpoint();
                        var alternate = group[next];
                        if (literal.Length == alternate.Length || !AsciiSearch.HaveCommonLiteralPrefix(literal, alternate, budget)) continue;
                        overlap |= Utf8AlternateLiteralOverlapKind.SameStartPrefix;
                        break;
                    }
                }
                if ((overlap & Utf8AlternateLiteralOverlapKind.ProperStart) == 0 && literal.Length > 2 &&
                    HasProperStartOverlap(literal, data, budget))
                    overlap |= Utf8AlternateLiteralOverlapKind.ProperStart;
                if (overlap == both) return overlap;
            }
        }

        return overlap;
    }

    private static bool HasProperStartOverlap(ReadOnlySpan<byte> literal,
        in AsciiExactLiteralSearchData data, Utf8ConstructionBudget budget)
    {
        var firstBytes = data.FirstByteSearch;
        var interior = literal[1..^1];
        var offset = 0;
        while (offset < interior.Length)
        {
            budget.Checkpoint();
            var length = Math.Min(2048, interior.Length - offset);
            var relative = firstBytes.IndexOf(interior.Slice(offset, length));
            if (relative < 0)
            {
                offset += length;
                continue;
            }

            offset += relative;
            var bucket = data.Buckets[data.FindBucket(interior[offset])];
            var suffix = literal[(offset + 1)..];
            foreach (var alternate in bucket.Literals)
            {
                budget.Checkpoint();
                if (AsciiSearch.HaveCommonLiteralPrefix(suffix, alternate, budget)) return true;
            }
            offset++;
        }
        return false;
    }

}

[Flags]
internal enum Utf8AlternateLiteralOverlapKind : byte
{
    None = 0,
    SameStartPrefix = 1,
    ProperStart = 2,
}
