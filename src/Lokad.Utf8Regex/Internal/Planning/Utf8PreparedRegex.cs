using System.Runtime.CompilerServices;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Internal.Planning;

/// <summary>
/// Immutable output of core regex preparation. Construction is deliberately inert:
/// every executable artifact is supplied by <see cref="Utf8RegexPreparer"/>.
/// </summary>
internal sealed class Utf8PreparedRegex
{
    private readonly Utf8AnchoredLiteralPlan _anchoredLiteral;
    private readonly Utf8SearchPlan _searchPlan;

    // Keep the conservative allowance for the rest of the owner and charge
    // the actual inline plan extent. Referenced payloads have separate loans.
    private const ulong BytesOutsideSearchPlan = 960;
    internal static ulong ObjectBytes => BytesOutsideSearchPlan +
        (((ulong)Unsafe.SizeOf<Utf8SearchPlan>() + 15) & ~15UL);

    private Utf8PreparedRegex(
        Utf8AnchoredLiteralPlan anchoredLiteral, in Utf8SearchPlan searchPlan,
        Utf8RegexFeatures features,
        NativeExecutionKind executionKind, Utf8SliceProgram scalarProgram, byte[]? literalUtf8,
        bool requiredLiteralProvesMatch, int requiredLiteralContinuation, byte[]? requiredLiteralTerminalSuffix,
        int requiredLiteralOptionalRun, (int SuffixStart, int SuffixLength, byte SequenceHead) whitespaceAlternative)
    {
        _anchoredLiteral = anchoredLiteral;
        _searchPlan = searchPlan;
        Features = features;
        ExecutionKind = executionKind;
        ScalarProgram = scalarProgram;
        LiteralUtf8 = literalUtf8;
        RequiredLiteralProvesMatch = requiredLiteralProvesMatch;
        RequiredLiteralContinuation = requiredLiteralContinuation;
        RequiredLiteralTerminalSuffix = requiredLiteralTerminalSuffix;
        RequiredLiteralOptionalRun = requiredLiteralOptionalRun;
        WhitespaceAlternative = whitespaceAlternative;
    }

    internal static Utf8PreparedRegex Create(
        Utf8RegexFeatures features,
        NativeExecutionKind executionKind, Utf8SliceProgram scalarProgram, in Utf8SearchPlan searchPlan,
        byte[]? literalUtf8, Utf8AnchoredLiteralPlan anchoredLiteral, Utf8ConstructionBudget budget)
    {
        budget.CheckBytes(ObjectBytes);
        budget.Checkpoint();
        ref readonly var prefilter = ref searchPlan.RequiredLiteralSearcher;
        var requiredLiteralProvesMatch = false;
        var requiredLiteralContinuation = 0;
        byte[]? requiredLiteralTerminalSuffix = null;
        var requiredLiteralOptionalRun = 0;
        if (scalarProgram is { RightToLeft: false, HasContiguousAnchor: false } &&
            !features.HasAbsoluteStartAnchor && !searchPlan.CanGuideFallbackStarts &&
            prefilter.Kind == PreparedSearcherKind.ExactLiteral)
        {
            var needle = prefilter.LiteralSearch.Needle;
            // Only a repeat at the root can skip its body and witness the literal.
            requiredLiteralProvesMatch = scalarProgram.Instructions[0].Kind is
                (Utf8SliceInstructionKind.RepeatGreedy or Utf8SliceInstructionKind.RepeatLazy) &&
                Utf8SliceRunner.PrepareRequiredLiteralWitness(scalarProgram, needle, budget);
            if (!requiredLiteralProvesMatch)
            {
                (requiredLiteralContinuation, requiredLiteralOptionalRun) =
                    Utf8SliceRunner.PrepareRequiredLiteralContinuation(scalarProgram, needle, budget);
                if (requiredLiteralContinuation == needle.Length && needle.Length is >= 3 and <= 16)
                    requiredLiteralTerminalSuffix = Utf8SliceRunner.PrepareRequiredLiteralTerminalSuffix(
                        scalarProgram, requiredLiteralContinuation, budget);
            }
        }
        budget.ReserveBytes(ObjectBytes);
        var whitespaceAlternative = searchPlan is { Kind: Utf8SearchKind.ExactAsciiLiterals, CanGuideFallbackStarts: true,
            AlternateLiteralsUtf8: [ { Length: > 0 }, { Length: > 0 } ] and var prefixes }
            ? Utf8SliceRunner.PrepareWhitespaceAlternative(scalarProgram, prefixes) : default;
        return new Utf8PreparedRegex(
            anchoredLiteral, searchPlan, features,
            executionKind, scalarProgram, literalUtf8, requiredLiteralProvesMatch,
            requiredLiteralContinuation, requiredLiteralTerminalSuffix, requiredLiteralOptionalRun, whitespaceAlternative);
    }

    public Utf8RegexFeatures Features { get; }


    public NativeExecutionKind ExecutionKind { get; }

    public bool HasLiteralPlan => ExecutionKind != NativeExecutionKind.FallbackRegex;

    internal bool RequiredLiteralProvesMatch { get; }
    internal int RequiredLiteralContinuation { get; }
    internal byte[]? RequiredLiteralTerminalSuffix { get; }
    internal int RequiredLiteralOptionalRun { get; }
    internal (int SuffixStart, int SuffixLength, byte SequenceHead) WhitespaceAlternative { get; }

    public Utf8SliceProgram ScalarProgram { get; }

    public ref readonly Utf8SearchPlan SearchPlan => ref _searchPlan;

    public byte[]? LiteralUtf8 { get; }


    public ref readonly Utf8AnchoredLiteralPlan AnchoredLiteral => ref _anchoredLiteral;
}
