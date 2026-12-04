using System.Text;
using Lokad.Utf8Regex.Internal.Planning;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Internal.Execution;

internal sealed partial class Utf8LiteralCompiledEngineRuntime
{
    // One field per acquired runtime field. Borrowed referenced payloads keep
    // their parent's admission; the wrapper has its own conservative charge.
    private readonly record struct ConstructionState(
        Utf8PreparedRegex RegexPlan, bool UsesRightToLeft,
        Utf8SearchOperationPlan Search, Utf8EmittedLiteralFamilyCounter? EmittedCounter,
        byte[][]? SmallFamily, PreparedByteSearch FirstBytes,
        PreparedMultiLiteralCandidatePrefilter LeadingPrefilter,
        PreparedMultiLiteralAutomatonSearch LeadingAutomaton, PreparedSmallAsciiLiteralFamilySearch? Primitive,
        bool AllowsSmallAsciiFamilyOutput, PreparedShortAsciiLiteralFamilyCounter ShortCounter, bool HasThreeByteLiteralFamily,
        CompositeTrailingLiteralSearch? CompositeSearch);

    internal static Utf8LiteralCompiledEngineRuntime Create(Utf8CompiledEngineKind compiledEngineKind,
        Utf8PreparedRegex regexPlan, RegexOptions options)
    {
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        var usesRightToLeft = (options & RegexOptions.RightToLeft) != 0;
        budget.EnterDepth();
        try
        {
            if (compiledEngineKind is not (Utf8CompiledEngineKind.ExactLiteral or Utf8CompiledEngineKind.LiteralFamily))
                throw new ArgumentOutOfRangeException(nameof(compiledEngineKind), "Only literal engines have a separate runtime.");
            ref readonly var plan = ref regexPlan.SearchPlan;
            var search = plan.SearchOperation;
            var hasSmallAsciiFamily = TryCreateSmallAsciiLiteralFamily(regexPlan, usesRightToLeft, out var small, out var firstBytes);
            // Ordinary direct families can verify their common prefix using
            // the prepared searcher. Reserve eager emission for Compiled or
            // a confirmation-aware family.
            var usesPreparedPrefix = (options & RegexOptions.Compiled) == 0 &&
                search.Kind == Utf8SearchOperationKind.DirectSearch &&
                plan.AlternateLiteralSearch.Strategy == PreparedLiteralSetStrategy.SingleBucketPrefix;
            // The distinct-head ASCII route handles Count, IsMatch and Match
            // before any emitted delegate. Boundary families keep their emitter.
            // Emitted buffers and final managed copies retain their independent
            // construction admission; opaque CLR/JIT metadata stays excluded.
            var emitted = !hasSmallAsciiFamily && !usesPreparedPrefix && compiledEngineKind == Utf8CompiledEngineKind.LiteralFamily &&
                search.Kind != Utf8SearchOperationKind.HybridSearch &&
                Utf8EmittedLiteralFamilyCounter.TryCreate(plan, search, out var counter)
                ? counter : null;
            _ = TryCreateLeadingUtf8SegmentLiteralFamily(regexPlan, usesRightToLeft, out var prefilter, out var automaton);
            var threeByteFamily = !prefilter.HasValue && HasThreeByteLiteralFamily(regexPlan, usesRightToLeft, budget);
            var primitive = TryCreateSmallAsciiLiteralFamilyPrimitive(regexPlan, usesRightToLeft, out var prepared)
                ? (PreparedSmallAsciiLiteralFamilySearch?)prepared : null;
            var semantic = regexPlan.SemanticRegex;
            var allowsSmallAsciiFamilyOutput = primitive.HasValue && semantic.Pattern is not null &&
                HasUngroupedPattern(semantic.ExecutionPattern, budget);
            _ = TryCreateShortAsciiLiteralFamilyCounter(regexPlan, usesRightToLeft, out var shortCounter);
            var composite = CreateCompositeTrailingLiteralSearch(regexPlan, usesRightToLeft);
            var result = budget.AllocateObject(new ConstructionState(regexPlan, usesRightToLeft,
                search, emitted, small, firstBytes, prefilter, automaton,
                primitive, allowsSmallAsciiFamilyOutput, shortCounter, threeByteFamily, composite),
                static state => new Utf8LiteralCompiledEngineRuntime(state));
            budget.Checkpoint(); // Check the original interruption authority before publication.
            scope.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }

    private static bool TryCreateSmallAsciiLiteralFamily(Utf8PreparedRegex regexPlan, bool usesRightToLeft,
        out byte[][]? literals, out PreparedByteSearch firstBytes)
    {
        literals = null; firstBytes = default;
        if (usesRightToLeft || regexPlan.ExecutionKind != NativeExecutionKind.ExactUtf8Literals ||
            regexPlan.SearchPlan.HasBoundaryRequirements || regexPlan.SearchPlan.HasTrailingLiteralRequirement ||
            regexPlan.SearchPlan.AlternateLiteralsUtf8 is not { Length: >= 2 and <= 8 } candidates) return false;
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            Span<byte> values = stackalloc byte[8];
            Span<int> order = stackalloc int[8];
            var alreadyOrdered = true;
            for (var index = 0; index < candidates.Length; index++)
            {
                budget.Checkpoint();
                var literal = candidates[index];
                if (literal.Length == 0) return false;
                budget.Checkpoint();
                if (!Ascii.IsValid(literal)) return false;
                budget.Checkpoint();
                if (values[..index].Contains(literal[0])) return false;
                values[index] = literal[0]; order[index] = index;
                if (index > 0 && values[index - 1] > values[index]) alreadyOrdered = false;
            }
            // At most eight entries: paired insertion sorting needs no comparer
            // or candidate vector. Distinct first bytes make its order unique.
            for (var index = 1; index < candidates.Length; index++)
            {
                budget.Checkpoint();
                var value = values[index]; var ordinal = order[index]; var position = index;
                while (position > 0)
                {
                    budget.Checkpoint();
                    if (values[position - 1] < value) break;
                    budget.Checkpoint();
                    values[position] = values[position - 1]; order[position] = order[position - 1]; position--;
                }
                budget.Checkpoint(); values[position] = value; order[position] = ordinal;
            }
            var sorted = candidates;
            if (!alreadyOrdered)
            {
                sorted = budget.AllocateArray<byte[]>(candidates.Length, false);
                budget.Checkpoint();
                for (var index = 0; index < sorted.Length; index++) sorted[index] = candidates[order[index]];
            }
            firstBytes = PreparedByteSearch.Create(values[..candidates.Length]);
            literals = sorted;
            scope.Complete(); return true;
        }
        finally { budget.LeaveDepth(); }
    }

    private static bool TryCreateLeadingUtf8SegmentLiteralFamily(Utf8PreparedRegex regexPlan, bool usesRightToLeft,
        out PreparedMultiLiteralCandidatePrefilter prefilter, out PreparedMultiLiteralAutomatonSearch automaton)
    {
        prefilter = default; automaton = default;
        if (usesRightToLeft || regexPlan.ExecutionKind != NativeExecutionKind.ExactUtf8Literals ||
            regexPlan.SearchPlan.HasBoundaryRequirements || regexPlan.SearchPlan.HasTrailingLiteralRequirement ||
            regexPlan.SearchPlan.AlternateLiteralsUtf8 is not { Length: > 1 } literals) return false;
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            foreach (var literal in literals)
            {
                budget.Checkpoint(); // Admit the literal header check.
                if (!HasLeadingThreeByteScalarAndTail(literal)) return false;
            }
            var prepared = PreparedMultiLiteralCandidatePrefilter.CreateLeadingUtf8Segment(literals);
            if (!prepared.HasValue) return false;
            // The portfolio automaton uses the same literal order and transitions.
            var search = regexPlan.SearchPlan.MultiLiteralSearch;
            automaton = search.Kind == PreparedMultiLiteralKind.ExactAutomaton
                ? search.AutomatonSearch : PreparedMultiLiteralAutomatonSearch.Create(literals);
            prefilter = prepared;
            scope.Complete(); return true;
        }
        finally { budget.LeaveDepth(); }
    }

    private static bool HasThreeByteLiteralFamily(Utf8PreparedRegex regexPlan, bool usesRightToLeft,
        Utf8ConstructionBudget budget)
    {
        if (usesRightToLeft || regexPlan.ExecutionKind != NativeExecutionKind.ExactUtf8Literals ||
            regexPlan.SearchPlan.HasBoundaryRequirements || regexPlan.SearchPlan.HasTrailingLiteralRequirement ||
            regexPlan.SearchPlan.AlternateLiteralsUtf8 is not { Length: > 0 } literals) return false;
        foreach (var literal in literals)
        {
            budget.Checkpoint();
            if (literal.Length < 3 || literal[0] is < 0xE0 or >= 0xF0) return false;
        }
        return true;
    }

    private static bool TryCreateSmallAsciiLiteralFamilyPrimitive(Utf8PreparedRegex regexPlan, bool usesRightToLeft,
        out PreparedSmallAsciiLiteralFamilySearch primitive)
    {
        primitive = default;
        ref readonly var plan = ref regexPlan.SearchPlan;
        if (usesRightToLeft || regexPlan.ExecutionKind != NativeExecutionKind.ExactUtf8Literals ||
            plan.HasBoundaryRequirements || plan.HasTrailingLiteralRequirement ||
            plan.AlternateLiteralsUtf8 is not { Length: >= 3 and <= 6 } literals) return false;

        ref readonly var exact = ref plan.AlternateLiteralSearch;
        return exact.SearchData.ShortestLength >= 5 &&
            PreparedSmallAsciiLiteralFamilySearch.TryCreate(literals, out primitive, in exact.SearchData);
    }

    private static bool TryCreateShortAsciiLiteralFamilyCounter(Utf8PreparedRegex regexPlan, bool usesRightToLeft,
        out PreparedShortAsciiLiteralFamilyCounter counter)
    {
        counter = default;
        return !usesRightToLeft && regexPlan.ExecutionKind == NativeExecutionKind.ExactUtf8Literals &&
            !regexPlan.SearchPlan.HasBoundaryRequirements && !regexPlan.SearchPlan.HasTrailingLiteralRequirement &&
            regexPlan.SearchPlan.AlternateLiteralsUtf8 is { Length: >= 2 and <= 4 } literals &&
            PreparedShortAsciiLiteralFamilyCounter.TryCreate(literals, out counter);
    }

    private static bool HasUngroupedPattern(ReadOnlySpan<char> pattern, Utf8ConstructionBudget budget)
    {
        // Split and replacement use the existing conservative source-text guard.
        for (var offset = 0; offset < pattern.Length;)
        {
            var length = Math.Min(2048, pattern.Length - offset);
            budget.Checkpoint();
            if (pattern.Slice(offset, length).Contains('(')) return false;
            offset += length;
        }
        return true;
    }

    private static CompositeTrailingLiteralSearch? CreateCompositeTrailingLiteralSearch(Utf8PreparedRegex regexPlan,
        bool usesRightToLeft)
    {
        if (usesRightToLeft || regexPlan.SearchPlan.HasBoundaryRequirements || regexPlan.ExecutionKind is not
            (NativeExecutionKind.ExactAsciiLiteral or NativeExecutionKind.ExactUtf8Literal) ||
            regexPlan.LiteralUtf8 is not { Length: > 0 } leading ||
            regexPlan.SearchPlan.TrailingLiteralUtf8 is not { Length: > 0 } trailing) return null;
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            var bytes = budget.AllocateArray<byte>(checked(leading.Length + trailing.Length), false);
            budget.Checkpoint();
            leading.CopyTo(bytes, 0); trailing.CopyTo(bytes, leading.Length);
            budget.Checkpoint();
            var state = new CompositeConstructionState(new PreparedSubstringSearch(bytes, false),
                leading.Length);
            var result = budget.AllocateObject(state, static value => new CompositeTrailingLiteralSearch(
                value.Search, value.MatchLengthInBytes));
            scope.Complete(); return result;
        }
        finally { budget.LeaveDepth(); }
    }

    private readonly record struct CompositeConstructionState(PreparedSubstringSearch Search,
        int MatchLengthInBytes);
}
