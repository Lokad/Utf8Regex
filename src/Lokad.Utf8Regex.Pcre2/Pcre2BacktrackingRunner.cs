using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Input;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Pcre2;

// backtracking execution state and runner, split from the compiler collection along the execution ownership boundary.
internal enum Pcre2BacktrackingResumeAction : byte
{
    None = 0,
    EnterRepeat = 1,
    ControlVerb = 2,
    RetreatScalarRepeat = 3,
}

// A control frame stores its THEN target in Instruction and its SKIP
// name in RepeatIdOrNameId. Its input offset is already the SKIP position.
// A lazy-repeat retry starts its next iteration at the saved input offset.
// A scalar-repeat frame stores the last tried endpoint in InputOffsetInBytes
// and the number of shorter choices in RepeatCount.
internal readonly record struct Pcre2BacktrackingFrame(
    int Instruction,
    int InputOffsetInBytes,
    int ReportedStartOffsetInBytes,
    int RepeatCheckpoint,
    int CaptureCheckpoint,
    (int Head, int Extent) CallCheckpoint,
    int AtomicCheckpoint,
    int MarkMutationCheckpoint,
    int MarkTrailCheckpoint,
    bool MatchBoundaryWasReset,
    Pcre2BacktrackingResumeAction ResumeAction = Pcre2BacktrackingResumeAction.None,
    Pcre2ControlVerbKind ControlVerb = default,
    int RepeatIdOrNameId = 0,
    int RepeatCount = 0);

internal readonly record struct Pcre2RepeatMutation(
    int RepeatId,
    int PreviousCount,
    int PreviousPosition);

// An unset start has owner -1. An open capture and its owner are set and
// cleared together, including when the journal restores an earlier state.
internal readonly record struct Pcre2CaptureState(
    int Start, int End, int OpenStart, int Owner, int OpenOwner)
{
    internal static int WordCount => Unsafe.SizeOf<Pcre2CaptureState>() / sizeof(int);
}

internal readonly record struct Pcre2CaptureMutation(int Slot, Pcre2CaptureState Previous);

internal readonly record struct Pcre2SubroutineCallFrame(
    int ReturnInstruction,
    int SubroutineSlot,
    int RepeatCheckpoint,
    int CaptureCheckpoint,
    int BacktrackingCheckpoint,
    int AtomicCheckpoint,
    int MarkTrailCheckpoint);

internal readonly record struct Pcre2AtomicCheckpoint(int BacktrackingCheckpoint, int MarkTrailCheckpoint);

internal readonly record struct Pcre2MarkMutation(int PreviousMarkId, int PreviousPosition);

internal readonly record struct Pcre2MarkTrailEntry(int MarkId, int Position);

internal enum Pcre2BacktrackingFailureKind : byte
{
    None = 0,
    Commit = 1,
    Prune = 2,
    Skip = 3,
}

internal readonly record struct Pcre2BacktrackingFailure(Pcre2BacktrackingFailureKind Kind, int SkipPosition);

internal readonly record struct Pcre2CaptureByteRange(bool Success, int StartOffsetInBytes, int EndOffsetInBytes);

internal readonly struct Pcre2BacktrackingCaptureResult
{
    private readonly object? _value;

    private Pcre2BacktrackingCaptureResult(object value) => _value = value;

    internal static Pcre2BacktrackingCaptureResult FromAssertionRanges(Pcre2CaptureByteRange[] captures) =>
        new(captures);

    internal static Pcre2BacktrackingCaptureResult FromProjectedGroups(Pcre2GroupData[] groups) =>
        new(groups);

    internal static Pcre2BacktrackingCaptureResult FromByteGroups(Utf8Pcre2CaptureRange[] groups) => new(groups);
    internal Utf8Pcre2CaptureRange[] ByteGroups => _value as Utf8Pcre2CaptureRange[] ?? [];

    internal Pcre2CaptureByteRange[] AssertionRanges => _value as Pcre2CaptureByteRange[] ?? [];

    internal Pcre2GroupData[] ProjectedGroups => _value as Pcre2GroupData[] ?? [];

    // The lexical publishing caller invokes this once, after VM scratch exits.
    // Final arrays are immutable external result storage and never pool leaves.
    internal void DetachProjectedWorking(ref Pcre2ResourceBudget budget)
    {
        if (_value is Pcre2GroupData[] groups)
            budget.ReleaseWorking(Utf8ConstructionBudget.ArrayBytes<Pcre2GroupData>(groups.Length));
    }
}

internal enum Pcre2CaptureMaterialization : byte
{
    None = 0,
    AssertionRanges = 1,
    ProjectedFinalSlots = 2,
    ByteFinalSlots = 3,
}

internal readonly record struct Pcre2BacktrackingMatch(
    bool Success,
    int StartOffsetInBytes,
    int EndOffsetInBytes,
    int ConsumedStartOffsetInBytes,
    int ConsumedEndOffsetInBytes,
    bool MatchBoundaryWasReset,
    Pcre2BacktrackingCaptureResult CaptureResult,
    string? Mark)
{
    internal Pcre2CharacterMatch ToCharacterMatch() => Success
        ? new Pcre2CharacterMatch(
            true,
            StartOffsetInBytes,
            EndOffsetInBytes,
            ConsumedStartOffsetInBytes,
            ConsumedEndOffsetInBytes,
            MatchBoundaryWasReset)
        : Pcre2CharacterMatch.NoMatch;
}

// A fragment is passed as a prefix so coordinates stay absolute. The read
// floor limits backward inspection, and a barrier is not the subject end.
internal readonly struct Pcre2FragmentBounds(int readFloor, bool endsAtBarrier)
{
    internal bool IsFragment { get; } = true;
    internal int ReadFloor { get; } = readFloor;
    internal bool EndsAtBarrier { get; } = endsAtBarrier;
}

// One extent for an unchanged subject. A new start still determines its own
// backward read floor, even when it lies inside the last scanned fragment.
internal struct Pcre2FragmentScan
{
    private int _start;
    private int _end;

    internal readonly int End => _end;

    internal bool TryGetEnd(int start, out int end)
    {
        end = _end;
        return start >= _start && start < end;
    }

    internal void SetExtent(int start, int end) => (_start, _end) = (start, end);
}

internal static class Pcre2BacktrackingRunner
{
    internal static Pcre2BacktrackingMatch Match(
        Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        Utf8BytePosition start,
        Pcre2MatchOptions matchOptions,
        ref Pcre2ResourceBudget budget)
        => MatchCore(
            program,
            candidateSearch,
            input,
            start,
            start,
            matchOptions,
            Pcre2CaptureMaterialization.None,
            ref budget);

    internal static Pcre2InvocationStateStack<Pcre2BacktrackingFrame> CreateFrames(
        scoped ref Pcre2ResourceBudget budget, int depthBase)
    {
        var limit = budget.Limits.DepthLimit == 0 ? int.MaxValue : (int)Math.Min(budget.Limits.DepthLimit, int.MaxValue);
        // Funded retry arrays cannot return to the shared pool. Start smaller
        // so shallow attempts can use less working storage without pool churn.
        return new(limit == int.MaxValue ? limit : Math.Max(0, limit - depthBase), budget.CollectsDiagnostics,
            initialCapacity: budget.CanRetainWorkspace ? 16 : 8);
    }

    internal static Pcre2CharacterMatch Match(
        Pcre2BacktrackingProgram program, in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input, Utf8BytePosition searchStart, Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions matchOptions, ref Pcre2ResourceBudget budget,
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        scoped ref Pcre2BacktrackingWorkspace workspace)
        => MatchCore(program, candidateSearch, input, searchStart, firstMatchingPosition,
            matchOptions, Pcre2CaptureMaterialization.None, ref budget, ref frames, ref repeatMutations, ref workspace).ToCharacterMatch();

    internal static Pcre2BacktrackingMatch MatchDetailed(
        Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        Utf8BytePosition start,
        Pcre2MatchOptions matchOptions,
        ref Pcre2ResourceBudget budget)
        => MatchCore(
            program,
            candidateSearch,
            input,
            start,
            start,
            matchOptions,
            Pcre2CaptureMaterialization.ProjectedFinalSlots,
            ref budget);

    internal static Pcre2BacktrackingMatch MatchDetailed(
        Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        Utf8BytePosition searchStart,
        Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        ref Pcre2ResourceBudget budget,
        Pcre2FragmentBounds fragment = default)
        => MatchCore(
            program,
            candidateSearch,
            input,
            searchStart,
            firstMatchingPosition,
            matchOptions,
            Pcre2CaptureMaterialization.ProjectedFinalSlots,
            ref budget, fragment: fragment);

    internal static Pcre2BacktrackingMatch MatchByteRanges(Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch, ReadOnlySpan<byte> input,
        Utf8BytePosition start, Utf8BytePosition firstMatchingPosition, Pcre2MatchOptions options,
        ref Pcre2ResourceBudget budget, scoped Span<Utf8Pcre2CaptureRange> destination = default)
        => MatchCore(program, candidateSearch, input, start, firstMatchingPosition,
            options, Pcre2CaptureMaterialization.ByteFinalSlots, ref budget, destination);

    internal static Pcre2BacktrackingMatch MatchInvalidUtf8(Pcre2BacktrackingProgram program,
        ReadOnlySpan<byte> input, Utf8BytePosition start, Pcre2MatchOptions options,
        Pcre2CaptureMaterialization materialization, ref Pcre2ResourceBudget budget,
        scoped Span<Utf8Pcre2CaptureRange> destination = default)
    {
        var scan = new Pcre2FragmentScan();
        return MatchInvalidUtf8(program, input, start, start, options, materialization, ref budget, ref scan, destination);
    }

    internal static Pcre2BacktrackingMatch MatchInvalidUtf8(Pcre2BacktrackingProgram program,
        ReadOnlySpan<byte> input, Utf8BytePosition start, Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions options, Pcre2CaptureMaterialization materialization, ref Pcre2ResourceBudget budget,
        ref Pcre2FragmentScan scan, scoped Span<Utf8Pcre2CaptureRange> destination = default)
    {
        var frames = CreateFrames(ref budget, 0);
        var repeatMutations = new Pcre2InvocationStateStack<Pcre2RepeatMutation>(int.MaxValue, budget.CollectsDiagnostics);
        var workspace = new Pcre2BacktrackingWorkspace();
        try
        {
            return MatchFragments(program, input, start, firstMatchingPosition, options,
                materialization, ref budget, ref frames, ref repeatMutations, ref workspace, ref scan, destination);
        }
        finally { workspace.Dispose(ref budget); repeatMutations.Dispose(ref budget); frames.Dispose(ref budget); }
    }

    private static Pcre2BacktrackingMatch MatchCore(
        Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        Utf8BytePosition start,
        Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        Pcre2CaptureMaterialization captureMaterialization,
        ref Pcre2ResourceBudget budget, scoped Span<Utf8Pcre2CaptureRange> destination = default,
        Pcre2FragmentBounds fragment = default)
    {
        if (program.Request.MatchesInvalidUtf8 && !fragment.IsFragment)
        {
            var scan = new Pcre2FragmentScan();
            return MatchInvalidUtf8(program, input, start, firstMatchingPosition, matchOptions,
                captureMaterialization, ref budget, ref scan, destination);
        }

        var frames = CreateFrames(ref budget, 0);
        var repeatMutations = new Pcre2InvocationStateStack<Pcre2RepeatMutation>(int.MaxValue, budget.CollectsDiagnostics);
        var workspace = new Pcre2BacktrackingWorkspace();
        try
        {
            return MatchCore(program, candidateSearch, input, start, firstMatchingPosition,
                matchOptions, captureMaterialization, ref budget, ref frames, ref repeatMutations, ref workspace, destination, fragment);
        }
        finally { workspace.Dispose(ref budget); repeatMutations.Dispose(ref budget); frames.Dispose(ref budget); }
    }

    internal static Pcre2BacktrackingMatch MatchFragments(
        Pcre2BacktrackingProgram program, ReadOnlySpan<byte> input,
        Utf8BytePosition start, Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions matchOptions, Pcre2CaptureMaterialization captureMaterialization,
        ref Pcre2ResourceBudget budget,
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        scoped ref Pcre2BacktrackingWorkspace workspace, ref Pcre2FragmentScan scan,
        scoped Span<Utf8Pcre2CaptureRange> destination)
    {
        budget.CheckWorkspace();
        _ = Utf8BytePosition.CreateChecked(input.Length, start.Value, "startOffsetInBytes");
        var candidate = SkipContinuations(input, start.Value, ref budget);
        var readFloor = candidate == start.Value ? 0 : candidate;
        Pcre2BacktrackingMatch last = default;
        for (var first = true; ; first = false)
        {
            if (!scan.TryGetEnd(candidate, out var end))
            {
                end = FindFragmentEnd(input, candidate, ref budget);
                scan.SetExtent(candidate, end);
            }
            var barrier = end < input.Length;
            // Native PCRE2 attempts the initial fragment even when it is
            // empty. Subsequent malformed runs do not create empty attempts.
            if (first || end > candidate)
            {
                var options = barrier ? matchOptions | Pcre2MatchOptions.NotEol : matchOptions;
                var attempt = MatchCore(program, default, input[..end], new Utf8BytePosition(candidate), firstMatchingPosition,
                    options, captureMaterialization, ref budget, ref frames, ref repeatMutations, ref workspace,
                    destination, new Pcre2FragmentBounds(readFloor, barrier));
                if (attempt.Success) return attempt;
                last = attempt.Mark is null ? attempt with { Mark = last.Mark } : attempt;
            }
            if (!barrier) return last;
            candidate = SkipContinuations(input, end + 1, ref budget);
            if (candidate == input.Length) return last;
            readFloor = candidate;
        }
    }

    internal static int SkipContinuations(ReadOnlySpan<byte> input, int offset, ref Pcre2ResourceBudget budget)
    {
        if (offset >= input.Length || (input[offset] & 0xC0) != 0x80) return offset;
        do
        {
            budget.CheckWorkspace();
            // Return directly for the common one-continuation case.
            var start = offset++;
            if (offset == input.Length || (input[offset] & 0xC0) != 0x80) return offset;

            var end = start + Math.Min(2048, input.Length - start);
            var next = input[offset..end].IndexOfAnyExceptInRange((byte)0x80, (byte)0xBF);
            if (next >= 0) return offset + next;
            offset = end;
        } while (offset < input.Length && (input[offset] & 0xC0) == 0x80);
        return offset;
    }

    internal static int FindFragmentEnd(ReadOnlySpan<byte> input, int offset, ref Pcre2ResourceBudget budget)
    {
        while (offset < input.Length)
        {
            budget.CheckWorkspace();
            var end = offset + Math.Min(2048, input.Length - offset);
            if (end < input.Length && (input[end] & 0xC0) == 0x80)
            {
                // Defer a scalar crossing the block boundary to the next block.
                // Four consecutive continuation bytes cannot belong to one scalar.
                var boundary = end - 1;
                while (boundary > end - 3 && (input[boundary] & 0xC0) == 0x80) boundary--;
                if ((input[boundary] & 0xC0) != 0x80) end = boundary;
            }
            if (!Utf8Validation.TryValidateOnly(input[offset..end], out var errorOffset))
                return offset + errorOffset;
            offset = end;
        }
        return offset;
    }

    private static Pcre2BacktrackingMatch MatchCore(
        Pcre2BacktrackingProgram program,
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        Utf8BytePosition start,
        Utf8BytePosition firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        Pcre2CaptureMaterialization captureMaterialization,
        ref Pcre2ResourceBudget budget,
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        scoped ref Pcre2BacktrackingWorkspace workspace, scoped Span<Utf8Pcre2CaptureRange> destination = default,
        Pcre2FragmentBounds fragment = default)
    {
        var bytes = input;
        var (lastScalars, allowTrailingLf, canMatchEmpty) = program.AnchoredFinalAscii;
        if (lastScalars.HasValue && matchOptions == Pcre2MatchOptions.None &&
            lastScalars.ExcludesFinalScalar(bytes, allowTrailingLf, canMatchEmpty))
        {
            budget.ChargeCandidate();
            budget.CheckDeadline();
            return default;
        }
        var anchored = program.RestrictsSearchToInitialCandidate ||
            (program.Request.Options & Pcre2CompileOptions.Anchored) != 0 ||
            (matchOptions & Pcre2MatchOptions.Anchored) != 0;
        var candidate = start.Value;
        var maximumCandidate = program.MinimumByteLength > bytes.Length
            ? -1
            : bytes.Length - program.MinimumByteLength;
        var meterLiteralPrefix = candidateSearch.Kind == Pcre2CandidateSearchKind.BranchLeadingLiterals &&
            !budget.WorkingInvocation.IsUnmetered;
        var meterDelimiter = candidateSearch.Kind is (Pcre2CandidateSearchKind.LeadingRunThenLiteral or
            Pcre2CandidateSearchKind.BoundedLiteralWindow) &&
            !budget.WorkingInvocation.IsUnmetered;
        var useCandidateSearch = !anchored &&
            candidateSearch.HasValue &&
            matchOptions == Pcre2MatchOptions.None &&
            (candidate < maximumCandidate || candidateSearch.Kind != Pcre2CandidateSearchKind.BranchLeadingLiterals) &&
            (budget.IsUnmetered || meterLiteralPrefix || meterDelimiter || candidateSearch.MinimumWordRunLength > 0);
        var candidateState = new PreparedSearchScanState(
            candidate,
            new PreparedMultiLiteralScanState(candidate, candidate, 0));
        var nextWindowCandidate = -1;
        var lastWindowCandidate = -1;
        var windowCandidateEnd = -1;
        string? lastMark = null;
        var skipsCrLfContinuation = program.Request.SkipsCrLfContinuation;
        var stateless = captureMaterialization == Pcre2CaptureMaterialization.None && program.IsShortStateless;
        while (candidate <= maximumCandidate)
        {
            if (useCandidateSearch)
            {
                var found = meterLiteralPrefix
                    ? TryFindMeteredLiteral(candidateSearch, bytes,
                        maximumCandidate, ref candidateState, ref budget, out candidate)
                    : TryFindNextCandidate(
                        candidateSearch,
                        bytes,
                        start.Value,
                        meterDelimiter,
                        ref candidateState,
                        ref nextWindowCandidate,
                        ref lastWindowCandidate,
                        ref windowCandidateEnd,
                        ref budget,
                        out candidate);
                if (!found || candidate > maximumCandidate)
                {
                    break;
                }
            }

            if (Pcre2CharacterSemantics.IsSkippedCrLfCandidate(skipsCrLfContinuation, bytes, candidate, start.Value))
            {
                if (useCandidateSearch) continue;
                if (++candidate > maximumCandidate) break;
            }
            budget.ChargeCandidate();
            if (stateless)
            {
                if (MatchShortStateless(program, bytes, candidate, firstMatchingPosition.Value,
                        matchOptions, false, ref budget, out var end, fragment))
                    return new(true, candidate, end, candidate, end, false, default, null);
            }
            else
            {
                if (TryMatchAt(
                        program,
                        bytes,
                        input,
                        candidate,
                        firstMatchingPosition.Value,
                        matchOptions,
                        captureMaterialization,
                        default,
                        0,
                        false,
                        enclosingSubroutineSlot: -1,
                        ref budget,
                        ref frames,
                        ref repeatMutations,
                        ref workspace,
                        out var match,
                        out var failure, destination, fragment: fragment))
                {
                    return match;
                }

                lastMark = match.Mark ?? lastMark;

                if (failure.Kind == Pcre2BacktrackingFailureKind.Commit)
                {
                    break;
                }

                if (failure.Kind == Pcre2BacktrackingFailureKind.Skip && failure.SkipPosition > candidate)
                {
                    candidate = failure.SkipPosition;
                    continue;
                }
            }

            if (useCandidateSearch)
            {
                continue;
            }

            if (anchored || !Pcre2CharacterRunner.TryAdvanceCandidate(
                    program.Request,
                    program.LeadingAsciiByte,
                    input,
                    candidate,
                    ref budget,
                    out var nextCandidate))
            {
                break;
            }

            if (program.LeadingExtendedGraphemeCluster &&
                (program.Request.Options & Pcre2CompileOptions.FirstLine) == 0 &&
                Pcre2GraphemeClusterSemantics.TryGetWidth(bytes, candidate, ref budget, out var graphemeWidth,
                    fragment.ReadFloor))
            {
                candidate += graphemeWidth;
            }
            else
            {
                candidate = nextCandidate;
            }
        }

        return new Pcre2BacktrackingMatch(false, 0, 0, 0, 0, false, default, lastMark);
    }

    private static bool TryFindMeteredLiteral(
        in Pcre2CandidateSearchProgram search,
        ReadOnlySpan<byte> input,
        int maximumStart,
        ref PreparedSearchScanState state,
        ref Pcre2ResourceBudget budget,
        out int candidate)
    {
        try
        {
            if (search.Searcher.ExactMultiLiterals is { } prefixes)
            {
                var end = maximumStart + Math.Min(search.MaximumBranchPrefixLength, input.Length - maximumStart);
                Pcre2SliceDriver.ThrowIfSliceBreached(Utf8SearchExecutor.TryFindLiteralFamilyCandidate(prefixes, false,
                    input, state.NextStart, end, false, ref budget.WorkingInvocation, out var match, out var found));
                candidate = found ? match.Index : -1;
            }
            else if (search.Searcher.MultiLiteralSearch.Kind == PreparedMultiLiteralKind.AsciiIgnoreCase)
            {
                var end = maximumStart + Math.Min(search.MaximumBranchPrefixLength, input.Length - maximumStart);
                Pcre2SliceDriver.ThrowIfSliceBreached(Utf8SearchExecutor.FindPreparedFoldedFamily(search.Searcher.MultiLiteralSearch,
                    input, state.NextStart, end, search.MaximumBranchPrefixLength - 1,
                    ref budget.WorkingInvocation, out var match, out var found));
                candidate = found ? match.Index : -1;
            }
            else
            {
                var literal = search.Searcher.LiteralSearch;
                Pcre2SliceDriver.ThrowIfSliceBreached(Utf8SearchExecutor.TryFindLiteralCandidate(literal,
                    input, state.NextStart, Math.Min(maximumStart, input.Length - literal.Length),
                    false, ref budget.WorkingInvocation, out candidate));
            }
        }
        catch (Utf8ExecutionDeadlineExpiredException)
        {
            throw new Pcre2MatchException("The PCRE2 match deadline expired.", Pcre2ErrorKind.Timeout);
        }

        if (candidate < 0) return false;
        // A failed verification may have consumed an overlapping prefix.
        state = new PreparedSearchScanState(candidate + 1, default);
        return true;
    }

    private static bool TryFindNextCandidate(
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        int lowerBound,
        bool meterDelimiter,
        ref PreparedSearchScanState state,
        ref int nextWindowCandidate,
        ref int lastWindowCandidate,
        ref int windowCandidateEnd,
        ref Pcre2ResourceBudget budget,
        out int candidate)
    {
        if (candidateSearch.Kind is Pcre2CandidateSearchKind.LeadingAsciiWordBoundaryRun or Pcre2CandidateSearchKind.LeadingAsciiWordRun)
        {
            return TryFindNextLeadingAsciiWordRun(
                input,
                lowerBound,
                candidateSearch.MinimumWordRunLength,
                candidateSearch.Kind == Pcre2CandidateSearchKind.LeadingAsciiWordBoundaryRun,
                ref nextWindowCandidate,
                ref windowCandidateEnd,
                ref lastWindowCandidate,
                ref budget,
                out candidate);
        }

        if (candidateSearch.Kind == Pcre2CandidateSearchKind.BoundedLiteralWindow)
        {
            return TryFindNextBoundedWindowCandidate(
                candidateSearch,
                input,
                lowerBound,
                meterDelimiter,
                ref state,
                ref nextWindowCandidate,
                ref lastWindowCandidate,
                ref windowCandidateEnd,
                ref budget,
                out candidate);
        }

        while (true)
        {
            int literalStart;
            if (meterDelimiter)
            {
                // A delimiter can occur beyond the last possible match start.
                if (!TryFindMeteredLiteral(candidateSearch, input, input.Length, ref state, ref budget, out literalStart)) break;
            }
            else
            {
                if (!candidateSearch.TryFindNextOverlappingStart(input, ref state, out literalStart)) break;
            }
            if (candidateSearch.Kind is Pcre2CandidateSearchKind.BranchLeadingLiterals or
                Pcre2CandidateSearchKind.LeadingAsciiSet or
                Pcre2CandidateSearchKind.LeadingAsciiSetWithWindow)
            {
                if (candidateSearch.Kind == Pcre2CandidateSearchKind.LeadingAsciiSetWithWindow &&
                    !MatchesCandidateWindow(input, literalStart, candidateSearch.WindowConstraint))
                {
                    continue;
                }

                candidate = literalStart;
                return true;
            }

            if (candidateSearch.Kind != Pcre2CandidateSearchKind.LeadingRunThenLiteral)
            {
                break;
            }

            var rewind = input[lowerBound..literalStart];
            var valid = true;
            var rewindSteps = 0;
            // The compiler admits exact literals and character classes with default options.
            for (var i = candidateSearch.LeadingRunTokens.Length - 1; i >= 0; i--)
            {
                ref readonly var token = ref candidateSearch.LeadingRunTokens[i];
                var consumed = false;
                while (!rewind.IsEmpty)
                {
                    if (meterDelimiter && (rewindSteps++ & 63) == 0) budget.CheckWorkspace();
                    if (Rune.DecodeLastFromUtf8(rewind, out var scalar, out var width) != OperationStatus.Done ||
                        !(token.Kind == Pcre2CharacterTokenKind.Literal ? scalar == token.Literal :
                            token.CharacterClass.Matches(scalar, ucp: false, Pcre2CharacterOptions.None))) break;
                    rewind = rewind[..^width];
                    consumed = true;
                }

                if (!consumed)
                {
                    valid = false;
                    break;
                }
            }

            if (valid)
            {
                candidate = lowerBound + rewind.Length;
                return true;
            }
        }

        candidate = -1;
        return false;
    }

    private static bool TryFindNextLeadingAsciiWordRun(
        ReadOnlySpan<byte> input,
        int lowerBound,
        int minimumWordRunLength,
        bool requiresBoundary,
        ref int scanOffset,
        ref int confirmedWordEnd,
        ref int admittedEnd,
        ref Pcre2ResourceBudget budget,
        out int candidate)
    {
        var offset = Math.Max(lowerBound, scanOffset);
        if (admittedEnd < 0)
        {
            if (budget.IsUnmetered) admittedEnd = input.Length;
            else
            {
                budget.ReserveWorking(0);
                admittedEnd = offset;
            }
        }
        var lastStart = input.Length - minimumWordRunLength;
        while (offset <= lastStart)
        {
            // A rejected byte excludes all starts through that byte. When
            // the VM needs another start in the same word, read only the
            // additional byte needed to prove its minimum.
            var requiredEnd = offset + minimumWordRunLength;
            var next = ScanAsciiWord(input, Math.Max(offset, confirmedWordEnd), requiredEnd, ref admittedEnd, ref budget);
            if (next < requiredEnd)
            {
                offset = next + 1;
                continue;
            }

            if (!requiresBoundary || offset == 0 || !Utf8AsciiBytePredicates.IsWord(input[offset - 1]))
            {
                confirmedWordEnd = requiredEnd;
                scanOffset = requiresBoundary ? requiredEnd : offset + 1;
                candidate = offset;
                return true;
            }

            // An interior offset cannot begin a boundary-qualified match.
            offset = ScanAsciiWord(input, requiredEnd, input.Length, ref admittedEnd, ref budget);
        }

        scanOffset = input.Length;
        candidate = -1;
        return false;
    }

    private static int ScanAsciiWord(ReadOnlySpan<byte> input, int offset, int end,
        ref int admittedEnd, ref Pcre2ResourceBudget budget)
    {
        while (offset < end)
        {
            if (offset >= admittedEnd)
            {
                budget.CheckWorkspace();
                admittedEnd = offset + Math.Min(2048, input.Length - offset);
            }
            var blockEnd = Math.Min(end, admittedEnd);
            while (offset < blockEnd && Utf8AsciiBytePredicates.IsWord(input[offset]))
                offset++;
            if (offset < blockEnd) break;
        }
        return offset;
    }

    private static bool TryFindNextBoundedWindowCandidate(
        in Pcre2CandidateSearchProgram candidateSearch,
        ReadOnlySpan<byte> input,
        int lowerBound,
        bool meterDelimiter,
        ref PreparedSearchScanState state,
        ref int nextWindowCandidate,
        ref int lastWindowCandidate,
        ref int windowCandidateEnd,
        ref Pcre2ResourceBudget budget,
        out int candidate)
    {
        while (true)
        {
            while (nextWindowCandidate <= windowCandidateEnd)
            {
                var current = nextWindowCandidate++;
                if (current > lastWindowCandidate &&
                    (current == input.Length || (input[current] & 0xC0) != 0x80))
                {
                    lastWindowCandidate = current;
                    if (candidateSearch.RequiresLeadingWordBoundary &&
                        !Pcre2CharacterSemantics.IsWordBoundary(input, current, ucp: false))
                        continue;
                    candidate = current;
                    return true;
                }
            }

            int literalStart;
            if (meterDelimiter)
            {
                // The required literal can begin after the last candidate.
                if (!TryFindMeteredLiteral(candidateSearch, input, input.Length, ref state, ref budget, out literalStart)) break;
            }
            else
            {
                if (!candidateSearch.Searcher.TryFindNextOverlappingMatch(input, ref state, out var requiredLiteral)) break;
                literalStart = requiredLiteral.Index;
            }

            nextWindowCandidate = Math.Max(
                Math.Max(lowerBound, lastWindowCandidate + 1),
                literalStart - candidateSearch.WindowConstraint.MaximumOffset);
            windowCandidateEnd = literalStart - candidateSearch.WindowConstraint.MinimumOffset;
        }

        candidate = -1;
        return false;
    }

    private static bool MatchesCandidateWindow(
        ReadOnlySpan<byte> input,
        int candidate,
        Pcre2CandidateWindowConstraint constraint)
    {
        var latest = Math.Min(constraint.MaximumOffset, input.Length - candidate - constraint.Literal.Length);
        for (var offset = constraint.MinimumOffset; offset <= latest; offset++)
        {
            if (input.Slice(candidate + offset, constraint.Literal.Length).SequenceEqual(constraint.Literal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchAt(
        Pcre2BacktrackingProgram program,
        ReadOnlySpan<byte> input,
        ReadOnlySpan<byte> projectionInput,
        int candidate,
        int firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        Pcre2CaptureMaterialization captureMaterialization,
        ReadOnlySpan<Pcre2CaptureState> initialCaptures,
        int depthBase,
        bool isAssertion,
        int enclosingSubroutineSlot,
        ref Pcre2ResourceBudget budget,
        out Pcre2BacktrackingMatch match,
        out Pcre2BacktrackingFailure failure,
        int requiredEnd = -1, Pcre2FragmentBounds fragment = default)
    {
        var frames = CreateFrames(ref budget, depthBase);
        var repeatMutations = new Pcre2InvocationStateStack<Pcre2RepeatMutation>(int.MaxValue, budget.CollectsDiagnostics);
        var workspace = new Pcre2BacktrackingWorkspace();
        try
        {
            return TryMatchAt(program, input, projectionInput, candidate, firstMatchingPosition,
                matchOptions, captureMaterialization, initialCaptures,
                depthBase, isAssertion, enclosingSubroutineSlot, ref budget,
                ref frames, ref repeatMutations, ref workspace, out match, out failure,
                requiredEnd: requiredEnd, fragment: fragment);
        }
        finally { workspace.Dispose(ref budget); repeatMutations.Dispose(ref budget); frames.Dispose(ref budget); }
    }

    private static bool TryMatchAt(
        Pcre2BacktrackingProgram program,
        ReadOnlySpan<byte> input,
        ReadOnlySpan<byte> projectionInput,
        int candidate,
        int firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        Pcre2CaptureMaterialization captureMaterialization,
        ReadOnlySpan<Pcre2CaptureState> initialCaptures,
        int depthBase,
        bool isAssertion,
        int enclosingSubroutineSlot,
        ref Pcre2ResourceBudget budget,
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        scoped ref Pcre2BacktrackingWorkspace workspace,
        out Pcre2BacktrackingMatch match,
        out Pcre2BacktrackingFailure failure, scoped Span<Utf8Pcre2CaptureRange> destination = default,
        int requiredEnd = -1, Pcre2FragmentBounds fragment = default)
    {
        var configuredFrameLimit = budget.Limits.DepthLimit == 0
            ? int.MaxValue
            : (int)Math.Min(budget.Limits.DepthLimit, int.MaxValue);
        var frameLimit = configuredFrameLimit == int.MaxValue
            ? int.MaxValue
            : Math.Max(0, configuredFrameLimit - depthBase);
        var initialFrameRents = frames.RentCount;
        var initialRepeatRents = repeatMutations.RentCount;
        var collectsDiagnostics = budget.CollectsDiagnostics;
        var retainCaptures = captureMaterialization != Pcre2CaptureMaterialization.None || !initialCaptures.IsEmpty;
        // Smaller finite journals help shallow Boolean reads. Capture output
        // and inherited capture state can need more writes before growing.
        var captureMutations = new Pcre2InvocationStateStack<Pcre2CaptureMutation>(int.MaxValue, collectsDiagnostics,
            initialCapacity: retainCaptures || budget.CanRetainWorkspace ? 16 : 8);
        var subroutineCalls = new Pcre2SubroutineCalls(frameLimit, collectsDiagnostics, enclosingSubroutineSlot);
        var atomicCheckpoints = new Pcre2InvocationStateStack<Pcre2AtomicCheckpoint>(frameLimit, collectsDiagnostics);
        var markMutations = new Pcre2InvocationStateStack<Pcre2MarkMutation>(int.MaxValue, collectsDiagnostics);
        var markTrail = new Pcre2InvocationStateStack<Pcre2MarkTrailEntry>(int.MaxValue, collectsDiagnostics);
        var greedyOptionalTail = !isAssertion && matchOptions == Pcre2MatchOptions.None
            ? program.GreedyOptionalTail : int.MaxValue;
        var needsCaptureState = program.CaptureReadSlot != 0 || retainCaptures;
        // Without output or an assertion boundary, a write to another slot
        // cannot be seen by the sole reader, even across calls and retries.
        var onlyCaptureSlot = !retainCaptures && !isAssertion && program.AssertionPrograms.Length == 0 &&
            program.CaptureReadSlot > 0 ? program.CaptureReadSlot : 0;
        var repeatSlots = program.RepeatCount;
        var captureSlots = needsCaptureState && program.CaptureSlotCount > 1 ? program.CaptureSlotCount : 0;
        // Retain the original slot index. Later slots are unobservable in
        // the same single-reader case that skips their capture writes.
        if (onlyCaptureSlot != 0) captureSlots = onlyCaptureSlot + 1;
        var restoresSubroutines = program.HasSubroutineCalls;
        // Slot zero belongs to the match result, outside the capture journal.
        var restoresMultipleCaptures = restoresSubroutines && captureSlots > 2 && onlyCaptureSlot == 0;
        var repeatWords = checked(repeatSlots * 2);
        var captureWords = checked(captureSlots * Pcre2CaptureState.WordCount);
        var repeatGenerationOffset = checked(repeatWords + captureWords);
        var captureGenerationOffset = checked(repeatGenerationOffset + (restoresSubroutines ? repeatSlots : 0));
        var wordCount = checked(captureGenerationOffset + (restoresMultipleCaptures ? captureSlots : 0));
        var acquiredWorkspace = workspace.EnsureInitialized(wordCount, ref budget);
        var fixedWords = workspace.Words;
        Span<int> counts = default, positions = default, repeatRestoreGenerations = default;
        if (repeatSlots != 0)
        {
            var repeatState = fixedWords[..repeatWords];
            repeatState.Fill(-1);
            counts = repeatState[..repeatSlots];
            positions = repeatState[repeatSlots..];
            if (restoresSubroutines)
            {
                repeatRestoreGenerations = fixedWords.Slice(repeatGenerationOffset, repeatSlots);
                repeatRestoreGenerations.Clear();
            }
        }

        Span<Pcre2CaptureState> captureState = default;
        Span<int> captureRestoreGenerations = default;
        if (captureSlots != 0)
        {
            var words = fixedWords.Slice(repeatWords, captureWords);
            words.Fill(-1);
            captureState = MemoryMarshal.Cast<int, Pcre2CaptureState>(words);
            if (restoresMultipleCaptures)
            {
                captureRestoreGenerations = fixedWords.Slice(captureGenerationOffset, captureSlots);
                captureRestoreGenerations.Clear();
            }
        }
        // Assertions inherit closed ranges. Open captures and ownership stay local.
        for (var slot = 0; slot < initialCaptures.Length; slot++)
        {
            var previous = initialCaptures[slot];
            captureState[slot] = new(previous.Start, previous.End, -1, slot != 0 && previous.Start >= 0 ? 0 : -1, -1);
        }


        try
        {
            var instructionIndex = 0;
            var inputIndex = candidate;
            var reportedStartOffsetInBytes = candidate;
            var matchBoundaryWasReset = false;
            var subroutineRestoreGeneration = 0;
            var currentMarkId = -1;
            var currentMarkPosition = -1;
            var lastEncounteredMarkId = -1;
            while (true)
            {
                ref readonly var instruction = ref program.Instructions[instructionIndex];
                budget.ChargeBacktracking(in instruction);
                switch (instruction.Kind)
                {
                    case Pcre2BacktrackingInstructionKind.Token:
                        if (Pcre2CharacterRunner.TryMatchToken(
                                instruction.Token,
                                program.Request,
                                input,
                                inputIndex,
                                firstMatchingPosition,
                                matchOptions,
                                ref budget,
                                out inputIndex,
                                fragment))
                        {
                            instructionIndex++;
                            continue;
                        }
                        break;

                    case Pcre2BacktrackingInstructionKind.Split:
                        if (instructionIndex >= greedyOptionalTail)
                        {
                            var literal = program.Instructions[instruction.PrimaryTarget].Token.Literal.Value;
                            instructionIndex = inputIndex < input.Length && input[inputIndex] == literal
                                ? instruction.PrimaryTarget : instruction.SecondaryTarget;
                            continue;
                        }
                        if (inputIndex == input.Length)
                        {
                            ref readonly var primary = ref program.Instructions[instruction.PrimaryTarget];
                            if (primary.Kind is Pcre2BacktrackingInstructionKind.Token or Pcre2BacktrackingInstructionKind.CaptureToken &&
                                Pcre2BacktrackingAnalysis.ConsumesInput(primary.Token.Kind))
                            {
                                // A consuming token fails at EOF. A captured token
                                // writes only after its predicate succeeds.
                                instructionIndex = instruction.SecondaryTarget;
                                continue;
                            }
                        }
                        PushFrame(
                            ref frames,
                            new Pcre2BacktrackingFrame(
                                instruction.SecondaryTarget,
                                inputIndex,
                                reportedStartOffsetInBytes,
                                repeatMutations.Count,
                                captureMutations.Count,
                                subroutineCalls.Checkpoint,
                                atomicCheckpoints.Count,
                                markMutations.Count,
                                markTrail.Count,
                                matchBoundaryWasReset),
                            depthBase,
                            subroutineCalls.Count,
                            ref budget);
                        instructionIndex = instruction.PrimaryTarget;
                        continue;

                    case Pcre2BacktrackingInstructionKind.Jump:
                        instructionIndex = instruction.PrimaryTarget;
                        continue;

                    case Pcre2BacktrackingInstructionKind.Repeat:
                        var repeatId = instruction.RepeatId;
                        var count = counts[repeatId];
                        if (count < 0)
                        {
                            SetRepeat(repeatId, 0, -1, counts, positions, ref repeatMutations, ref budget);
                            count = 0;
                        }

                        var madeNoProgress = count > 0 && positions[repeatId] == inputIndex;
                        if (count < instruction.Minimum || !madeNoProgress && count < instruction.Maximum)
                        {
                            if (count >= instruction.Minimum)
                            {
                                if (instruction.Preference == Pcre2RepeatPreference.Greedy)
                                {
                                    PushFrame(
                                        ref frames,
                                        new Pcre2BacktrackingFrame(
                                            instruction.SecondaryTarget,
                                            inputIndex,
                                            reportedStartOffsetInBytes,
                                            repeatMutations.Count,
                                            captureMutations.Count,
                                            subroutineCalls.Checkpoint,
                                            atomicCheckpoints.Count,
                                            markMutations.Count,
                                            markTrail.Count,
                                            matchBoundaryWasReset),
                                        depthBase,
                                        subroutineCalls.Count,
                                        ref budget);
                                }
                                else
                                {
                                    PushFrame(
                                        ref frames,
                                        new Pcre2BacktrackingFrame(
                                            instruction.PrimaryTarget,
                                            inputIndex,
                                            reportedStartOffsetInBytes,
                                            repeatMutations.Count,
                                            captureMutations.Count,
                                            subroutineCalls.Checkpoint,
                                            atomicCheckpoints.Count,
                                            markMutations.Count,
                                            markTrail.Count,
                                            matchBoundaryWasReset,
                                            Pcre2BacktrackingResumeAction.EnterRepeat,
                                            RepeatIdOrNameId: repeatId,
                                            RepeatCount: count + 1),
                                        depthBase,
                                        subroutineCalls.Count,
                                        ref budget);
                                    instructionIndex = instruction.SecondaryTarget;
                                    continue;
                                }
                            }

                            SetRepeat(repeatId, count + 1, inputIndex, counts, positions, ref repeatMutations, ref budget);
                            instructionIndex = instruction.PrimaryTarget;
                            continue;
                        }

                        instructionIndex = instruction.SecondaryTarget;
                        continue;

                    case Pcre2BacktrackingInstructionKind.RepeatEnd:
                        instructionIndex = instruction.PrimaryTarget;
                        continue;

                    case Pcre2BacktrackingInstructionKind.RepeatExit:
                        SetRepeat(instruction.RepeatId, -1, -1, counts, positions, ref repeatMutations, ref budget);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.PossessiveTokenRepeat:
                    case Pcre2BacktrackingInstructionKind.GreedyScalarRepeat:
                        var canRetryRun = instruction.Kind == Pcre2BacktrackingInstructionKind.GreedyScalarRepeat;
                        // The subject (or the current fragment) is valid UTF-8. A
                        // preceding code-unit token can still leave us inside a scalar.
                        if (!canRetryRun && !collectsDiagnostics && instruction.Maximum == int.MaxValue &&
                            instruction.Minimum <= 1 &&
                            Pcre2CharacterSemantics.TryGetDotRunMode(instruction.Token, program.Request.Settings.Newline, out var stopsAtLineFeed) &&
                            (inputIndex == input.Length || (input[inputIndex] & 0xC0) != 0x80))
                        {
                            var dotEnd = FindDotRunEnd(input, inputIndex, stopsAtLineFeed, ref budget);
                            if (dotEnd == inputIndex && instruction.Minimum != 0) break;
                            inputIndex = dotEnd;
                            instructionIndex++;
                            continue;
                        }
                        var runCount = 0;
                        var meterRun = !budget.IsUnmetered;
                        var asciiByteSet =
                            instruction.Token.Kind == Pcre2CharacterTokenKind.CharacterClass &&
                            (instruction.Token.Options & Pcre2CharacterOptions.Caseless) == 0
                                ? instruction.Token.CharacterClass.AsciiByteSet
                                : null;
                        while (runCount < instruction.Maximum)
                        {
                            if (meterRun) budget.CheckWorkspace();
                            if (asciiByteSet is not null && inputIndex < input.Length)
                            {
                                var remainingMaximum = instruction.Maximum - runCount;
                                var remainingLength = Math.Min(remainingMaximum, input.Length - inputIndex);
                                if (meterRun) remainingLength = Math.Min(remainingLength, 2048);
                                var stop = asciiByteSet.IndexOfAnyExcept(input.Slice(inputIndex, remainingLength));
                                var asciiCount = stop < 0 ? remainingLength : stop;
                                inputIndex += asciiCount;
                                runCount += asciiCount;
                                if (runCount >= instruction.Maximum || inputIndex >= input.Length)
                                {
                                    break;
                                }
                                if (stop < 0) continue;
                            }

                            if (!Pcre2CharacterRunner.TryMatchToken(
                                    instruction.Token,
                                    program.Request,
                                    input,
                                    inputIndex,
                                    firstMatchingPosition,
                                    matchOptions,
                                    ref budget,
                                    out var runEnd,
                                    fragment))
                            {
                                break;
                            }

                            inputIndex = runEnd;
                            runCount++;
                        }
                        if (!canRetryRun && budget.CollectsDiagnostics)
                        {
                            budget.RecordPossessiveTokenScanCharacters((ulong)runCount);
                        }

                        if (runCount < instruction.Minimum) break;
                        // Retain the visited endpoint and the number of shorter
                        // choices. A terminal lookbehind run needs no retry
                        // when shortening cannot reach its required end.
                        if (canRetryRun && runCount > instruction.Minimum && instructionIndex + 1 < greedyOptionalTail &&
                            (inputIndex > requiredEnd || program.Instructions.AsSpan(instructionIndex + 1) is not
                                ([{ Kind: Pcre2BacktrackingInstructionKind.Accept }] or
                                 [{ Kind: Pcre2BacktrackingInstructionKind.CaptureEnd }, { Kind: Pcre2BacktrackingInstructionKind.Accept }])) &&
                            (instructionIndex + 2 != greedyOptionalTail ||
                             !CanEnterRequiredClass(program.Instructions[instructionIndex + 1], input, inputIndex)))
                        {
                            PushFrame(
                                ref frames,
                                new Pcre2BacktrackingFrame(
                                    instructionIndex + 1,
                                    inputIndex,
                                    reportedStartOffsetInBytes,
                                    repeatMutations.Count,
                                    captureMutations.Count,
                                    subroutineCalls.Checkpoint,
                                    atomicCheckpoints.Count,
                                    markMutations.Count,
                                    markTrail.Count,
                                    matchBoundaryWasReset,
                                    Pcre2BacktrackingResumeAction.RetreatScalarRepeat,
                                    RepeatCount: runCount - instruction.Minimum),
                                depthBase,
                                subroutineCalls.Count,
                                ref budget);
                        }

                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.CaptureToken:
                        var tokenStart = inputIndex;
                        if (!Pcre2CharacterRunner.TryMatchToken(instruction.Token, program.Request, input,
                                inputIndex, firstMatchingPosition, matchOptions, ref budget, out inputIndex, fragment))
                            break;
                        var tokenCaptureSlot = instruction.CaptureSlot;
                        if (!captureState.IsEmpty && (onlyCaptureSlot == 0 || tokenCaptureSlot == onlyCaptureSlot))
                        {
                            var slot = tokenCaptureSlot;
                            var depth = subroutineCalls.Count;
                            var recordRollback = frames.Count != 0 || depth != 0;
                            ref var current = ref captureState[slot];
                            if (current.Owner > depth || current.OpenOwner > depth)
                            {
                                // The normal open would be blocked by a deeper
                                // owner. Only an opening at this depth can close.
                                if (current.OpenOwner != depth)
                                {
                                    instructionIndex++;
                                    continue;
                                }
                                tokenStart = current.OpenStart;
                                recordRollback = NeedsCaptureRollback(slot, depth, in frames,
                                    in subroutineCalls, in captureMutations);
                            }

                            SetCapture(slot, ref current, new(tokenStart, inputIndex, -1, depth, -1),
                                ref captureMutations, ref budget, recordRollback);
                        }
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.CaptureStart:
                        var startCaptureSlot = instruction.CaptureSlot;
                        if (captureState.IsEmpty || onlyCaptureSlot != 0 && startCaptureSlot != onlyCaptureSlot)
                        {
                            instructionIndex++;
                            continue;
                        }

                        var currentCallDepth = subroutineCalls.Count;
                        ref var opening = ref captureState[startCaptureSlot];
                        if (opening.Owner > currentCallDepth || opening.OpenOwner > currentCallDepth)
                        {
                            instructionIndex++;
                            continue;
                        }

                        SetCapture(
                            startCaptureSlot,
                            ref opening,
                            new(opening.Start, opening.End, inputIndex, opening.Owner, currentCallDepth),
                            ref captureMutations,
                            ref budget,
                            recordRollback: frames.Count != 0 || currentCallDepth != 0);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.CaptureEnd:
                        var endCaptureSlot = instruction.CaptureSlot;
                        if (captureState.IsEmpty || onlyCaptureSlot != 0 && endCaptureSlot != onlyCaptureSlot)
                        {
                            instructionIndex++;
                            continue;
                        }

                        var endCallDepth = subroutineCalls.Count;
                        ref var closing = ref captureState[endCaptureSlot];
                        if (closing.OpenOwner != endCallDepth)
                        {
                            instructionIndex++;
                            continue;
                        }

                        var recordClose = NeedsCaptureRollback(endCaptureSlot, endCallDepth, in frames,
                            in subroutineCalls, in captureMutations);
                        SetCapture(
                            endCaptureSlot,
                            ref closing,
                            new(closing.OpenStart, inputIndex, -1, endCallDepth, -1),
                            ref captureMutations,
                            ref budget,
                            recordRollback: recordClose);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.Backreference:
                        ref readonly var referencedCapture = ref captureState[instruction.CaptureSlot];
                        if (referencedCapture.Start >= 0 && referencedCapture.End >= referencedCapture.Start &&
                            TryMatchBackreference(
                                input,
                                referencedCapture.Start,
                                referencedCapture.End,
                                inputIndex,
                                instruction.BackreferenceOptions,
                                ref budget,
                                out inputIndex))
                        {
                            instructionIndex++;
                            continue;
                        }
                        break;

                    case Pcre2BacktrackingInstructionKind.BackreferenceSlotSet:
                        var duplicateSlots = program.BackreferenceSlotSets[instruction.BackreferenceSlotSetId].Slots;
                        var selectedSlot = FindFirstParticipatingCapture(duplicateSlots, captureState, ref budget);

                        if (selectedSlot != 0 && TryMatchBackreference(
                                input,
                                captureState[selectedSlot].Start,
                                captureState[selectedSlot].End,
                                inputIndex,
                                instruction.BackreferenceOptions,
                                ref budget,
                                out inputIndex))
                        {
                            instructionIndex++;
                            continue;
                        }
                        break;

                    case Pcre2BacktrackingInstructionKind.Assertion:
                        Pcre2CaptureByteRange[] assertionCaptures = [];
                        try
                        {
                            if (TryEvaluateAssertion(
                                    program.AssertionPrograms[instruction.AssertionProgramId],
                                    instruction.AssertionKind,
                                    input,
                                    projectionInput,
                                    inputIndex,
                                    firstMatchingPosition,
                                    matchOptions,
                                    fragment,
                                    captureState,
                                    depthBase + frames.Count + subroutineCalls.Count + 1,
                                    subroutineCalls.CurrentSlot,
                                    ref budget,
                                    out assertionCaptures,
                                    out var assertionMark,
                                    out var assertionReportedStart))
                            {
                                if (assertionReportedStart >= 0)
                                {
                                    reportedStartOffsetInBytes = assertionReportedStart;
                                    matchBoundaryWasReset = true;
                                }

                                MergeAssertionCaptures(
                                    assertionCaptures,
                                    subroutineCalls.Count,
                                    captureState,
                                    ref captureMutations,
                                    ref budget);
                                MergeAssertionMark(
                                    program,
                                    assertionMark,
                                    inputIndex,
                                    ref currentMarkId,
                                    ref currentMarkPosition,
                                    ref lastEncounteredMarkId,
                                    ref markMutations,
                                    ref markTrail,
                                    ref budget);

                                instructionIndex++;
                                continue;
                            }
                            break;

                        }
                        finally { ReleaseAssertionCaptures(assertionCaptures, ref budget); }

                    case Pcre2BacktrackingInstructionKind.SubroutineCall:
                        if (program.CanScreenSubroutineBackreference && input.Length - inputIndex <= 16 &&
                            program.Instructions[instructionIndex + 1] is { Kind: Pcre2BacktrackingInstructionKind.Backreference } next &&
                            (next.BackreferenceOptions & Pcre2CharacterOptions.Caseless) == 0)
                        {
                            // A return restores the caller's capture. The exact
                            // reference cannot start before the callee's minimum.
                            ref readonly var referenced = ref captureState[next.CaptureSlot];
                            if (referenced.Start >= 0 && referenced.End > referenced.Start)
                            {
                                var length = referenced.End - referenced.Start;
                                var minimum = instruction.SubroutineMinimumBytes;
                                if (length > input.Length - inputIndex - minimum) break;
                                var suffix = input[(inputIndex + minimum)..];
                                if (length == 1 ? !suffix.Contains(input[referenced.Start]) :
                                    suffix.IndexOf(input.Slice(referenced.Start, length)) < 0) break;
                            }
                        }
                        subroutineCalls.Push(
                            new Pcre2SubroutineCallFrame(
                                instructionIndex + 1,
                                instruction.SubroutineSlot,
                                repeatMutations.Count,
                                captureMutations.Count,
                                frames.Count,
                                atomicCheckpoints.Count,
                                markTrail.Count),
                            checked(depthBase + frames.Count),
                            ref budget);
                        for (var resetStart = 0; resetStart < counts.Length;)
                        {
                            // The call's instruction step admits the first
                            // block. Even unused repeat slots cost scan work.
                            if (resetStart != 0) budget.CheckWorkspace();
                            var block = counts.Slice(resetStart, Math.Min(64, counts.Length - resetStart));
                            var firstUsed = block.IndexOfAnyExcept(-1);
                            for (var offset = firstUsed; offset >= 0 && offset < block.Length; offset++)
                            {
                                if (block[offset] < 0) continue;
                                var activeRepeatId = resetStart + offset;
                                SetRepeat(
                                    activeRepeatId,
                                    -1,
                                    -1,
                                    counts,
                                    positions,
                                    ref repeatMutations,
                                    ref budget);
                            }
                            resetStart += block.Length;
                        }
                        instructionIndex = instruction.PrimaryTarget;
                        continue;

                    case Pcre2BacktrackingInstructionKind.SubroutineReturn:
                        if (subroutineCalls.Count == 0)
                        {
                            break;
                        }

                        instructionIndex = ReturnFromSubroutine(
                            subroutineCalls.Current,
                            in frames,
                            ref subroutineCalls,
                            counts,
                            positions,
                            captureState,
                            repeatRestoreGenerations,
                            captureRestoreGenerations,
                            ref subroutineRestoreGeneration,
                            ref repeatMutations,
                            ref captureMutations,
                            ref budget);
                        continue;

                    case Pcre2BacktrackingInstructionKind.Conditional:
                        var condition = program.Conditions[instruction.ConditionId];
                        var conditionMet = condition.Kind switch
                        {
                            Pcre2BacktrackingConditionKind.CaptureSet =>
                                FindFirstParticipatingCapture(condition.Slots, captureState, ref budget) != 0,
                            Pcre2BacktrackingConditionKind.RecursionAny => subroutineCalls.CurrentSlot >= 0,
                            Pcre2BacktrackingConditionKind.RecursionSlot =>
                                subroutineCalls.MatchesCurrentSlot(condition.Slots, ref budget),
                            _ => false,
                        };
                        Pcre2CaptureByteRange[] conditionalCaptures = [];
                        try
                        {
                            if (condition.Kind == Pcre2BacktrackingConditionKind.Assertion)
                            {
                                conditionMet = TryEvaluateAssertion(
                                    program.AssertionPrograms[condition.AssertionProgramId],
                                    condition.AssertionKind,
                                    input,
                                    projectionInput,
                                    inputIndex,
                                    firstMatchingPosition,
                                    matchOptions,
                                    fragment,
                                    captureState,
                                    depthBase + frames.Count + subroutineCalls.Count + 1,
                                    subroutineCalls.CurrentSlot,
                                    ref budget,
                                    out conditionalCaptures,
                                    out var conditionalMark,
                                    out var conditionalReportedStart);
                                if (conditionalReportedStart >= 0)
                                {
                                    reportedStartOffsetInBytes = conditionalReportedStart;
                                    matchBoundaryWasReset = true;
                                }
                                MergeAssertionMark(
                                    program,
                                    conditionalMark,
                                    inputIndex,
                                    ref currentMarkId,
                                    ref currentMarkPosition,
                                    ref lastEncounteredMarkId,
                                    ref markMutations,
                                    ref markTrail,
                                    ref budget);
                            }

                            MergeAssertionCaptures(
                                conditionalCaptures,
                                subroutineCalls.Count,
                                captureState,
                                ref captureMutations,
                                ref budget);

                            instructionIndex = conditionMet
                                ? instruction.PrimaryTarget
                                : instruction.SecondaryTarget;
                            continue;

                        }
                        finally { ReleaseAssertionCaptures(conditionalCaptures, ref budget); }

                    case Pcre2BacktrackingInstructionKind.AtomicStart:
                        var nextAtomicDepth = checked(depthBase + subroutineCalls.Count + atomicCheckpoints.Count + 1);
                        budget.ChargeFrame((uint)nextAtomicDepth);
                        if (!atomicCheckpoints.TryPush(new Pcre2AtomicCheckpoint(frames.Count, markTrail.Count), ref budget))
                        {
                            throw new Pcre2MatchException("The PCRE2 depth limit was exceeded.", Pcre2ErrorKind.DepthLimit);
                        }
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.AtomicEnd:
                        if (atomicCheckpoints.Count == 0)
                        {
                            break;
                        }

                        var atomic = atomicCheckpoints.Pop();
                        frames.Truncate(atomic.BacktrackingCheckpoint);
                        subroutineCalls.Trim(RetainedCallExtent(in frames));
                        markTrail.Truncate(atomic.MarkTrailCheckpoint);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.ControlMark:
                        SetMark(
                            instruction.ControlNameId,
                            inputIndex,
                            true,
                            ref currentMarkId,
                            ref currentMarkPosition,
                            ref lastEncounteredMarkId,
                            ref markMutations,
                            ref markTrail,
                            ref budget);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.ControlAccept:
                        SetMark(
                            instruction.ControlNameId,
                            inputIndex,
                            false,
                            ref currentMarkId,
                            ref currentMarkPosition,
                            ref lastEncounteredMarkId,
                            ref markMutations,
                            ref markTrail,
                            ref budget);
                        CloseOpenCaptures(
                            inputIndex,
                            subroutineCalls.Count,
                            onlyCaptureSlot,
                            captureState,
                            ref captureMutations,
                            ref budget);
                        if (subroutineCalls.Count != 0)
                        {
                            var acceptedCall = subroutineCalls.Current;
                            frames.Truncate(acceptedCall.BacktrackingCheckpoint);
                            atomicCheckpoints.Truncate(acceptedCall.AtomicCheckpoint);
                            markTrail.Truncate(acceptedCall.MarkTrailCheckpoint);
                            instructionIndex = ReturnFromSubroutine(
                                acceptedCall,
                                in frames,
                                ref subroutineCalls,
                                counts,
                                positions,
                                captureState,
                                repeatRestoreGenerations,
                                captureRestoreGenerations,
                                ref subroutineRestoreGeneration,
                                ref repeatMutations,
                                ref captureMutations,
                                ref budget);
                            continue;
                        }

                        var acceptEmptyDisallowed = IsEmptyDisallowed(matchOptions, fragment, candidate,
                            firstMatchingPosition, reportedStartOffsetInBytes, inputIndex);
                        if (!acceptEmptyDisallowed) goto PublishMatch;
                        break;

                    case Pcre2BacktrackingInstructionKind.ControlFail:
                        SetMark(
                            instruction.ControlNameId,
                            inputIndex,
                            false,
                            ref currentMarkId,
                            ref currentMarkPosition,
                            ref lastEncounteredMarkId,
                            ref markMutations,
                            ref markTrail,
                            ref budget);
                        break;

                    case Pcre2BacktrackingInstructionKind.ControlDeferred:
                        if (instruction.ControlVerb != Pcre2ControlVerbKind.Skip)
                        {
                            SetMark(
                                instruction.ControlNameId,
                                inputIndex,
                                false,
                                ref currentMarkId,
                                ref currentMarkPosition,
                                ref lastEncounteredMarkId,
                                ref markMutations,
                                ref markTrail,
                                ref budget);
                        }
                        PushFrame(
                            ref frames,
                            new Pcre2BacktrackingFrame(
                                instruction.PrimaryTarget,
                                inputIndex,
                                reportedStartOffsetInBytes,
                                repeatMutations.Count,
                                captureMutations.Count,
                                subroutineCalls.Checkpoint,
                                atomicCheckpoints.Count,
                                markMutations.Count,
                                markTrail.Count,
                                matchBoundaryWasReset,
                                Pcre2BacktrackingResumeAction.ControlVerb,
                                instruction.ControlVerb,
                                RepeatIdOrNameId: instruction.ControlNameId),
                            depthBase,
                            subroutineCalls.Count,
                            ref budget);
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.MatchBoundaryReset:
                        reportedStartOffsetInBytes = inputIndex;
                        matchBoundaryWasReset = true;
                        instructionIndex++;
                        continue;

                    case Pcre2BacktrackingInstructionKind.Accept:
                        var endAnchored = !isAssertion && (program.Request.Options & Pcre2CompileOptions.EndAnchored) != 0 ||
                            (matchOptions & Pcre2MatchOptions.EndAnchored) != 0;
                        var emptyDisallowed = IsEmptyDisallowed(matchOptions, fragment, candidate,
                            firstMatchingPosition, reportedStartOffsetInBytes, inputIndex);
                        if ((!endAnchored || inputIndex == (requiredEnd < 0 ? input.Length : requiredEnd)) &&
                            !emptyDisallowed) goto PublishMatch;
                        break;

                    default:
                        break;
                }

                if (!TryResume(
                        input,
                        ref frames,
                        ref repeatMutations,
                        ref captureMutations,
                        ref subroutineCalls,
                        ref atomicCheckpoints,
                        ref markMutations,
                        ref markTrail,
                        counts,
                        positions,
                        captureState,
                        ref reportedStartOffsetInBytes,
                        ref matchBoundaryWasReset,
                        ref currentMarkId,
                        ref currentMarkPosition,
                        ref budget,
                        out instructionIndex,
                        out inputIndex,
                        out failure))
                {
                    match = new Pcre2BacktrackingMatch(
                        false,
                        0,
                        0,
                        0,
                        0,
                        false,
                        default,
                        GetMark(program, lastEncounteredMarkId));
                    return false;
                }
            }

        PublishMatch:
            ThrowIfDisallowedNonMonotoneLookaroundReset(
                program,
                isAssertion,
                matchBoundaryWasReset,
                reportedStartOffsetInBytes,
                candidate,
                inputIndex);
            var captures = MaterializeCaptureResult(
                captureMaterialization,
                program.CaptureSlotCount,
                reportedStartOffsetInBytes,
                inputIndex,
                captureState,
                projectionInput, ref budget, destination);
            match = new Pcre2BacktrackingMatch(
                true,
                reportedStartOffsetInBytes,
                inputIndex,
                candidate,
                inputIndex,
                matchBoundaryWasReset,
                captures,
                GetMark(program, currentMarkId));
            failure = default;
            return true;
        }
        finally
        {
            if (collectsDiagnostics)
            {
                var frameRents = frames.RentCount - initialFrameRents;
                var frameGrowths = initialFrameRents == 0 ? Math.Max(0, frameRents - 1) : frameRents;
                var repeatRents = repeatMutations.RentCount - initialRepeatRents;
                var repeatGrowths = initialRepeatRents == 0 ? Math.Max(0, repeatRents - 1) : repeatRents;
                var controlRents = subroutineCalls.RentCount + atomicCheckpoints.RentCount +
                    markMutations.RentCount + markTrail.RentCount;
                var stackGrowths = frameGrowths +
                    repeatGrowths +
                    Math.Max(0, captureMutations.RentCount - 1) +
                    Math.Max(0, subroutineCalls.RentCount - 1) +
                    Math.Max(0, atomicCheckpoints.RentCount - 1) +
                    Math.Max(0, markMutations.RentCount - 1) +
                    Math.Max(0, markTrail.RentCount - 1);
                budget.RecordWorkspacePoolTraffic(acquiredWorkspace ? 1UL : 0UL, (ulong)frameRents, (ulong)repeatRents,
                    (ulong)captureMutations.RentCount, (ulong)controlRents, (ulong)stackGrowths);
            }
            markTrail.Dispose(ref budget);
            markMutations.Dispose(ref budget);
            atomicCheckpoints.Dispose(ref budget);
            subroutineCalls.Dispose(ref budget);
            captureMutations.Dispose(ref budget);
            // The caller owns both capacities across top-level attempts. No
            // logical rollback state survives; nested assertions own separate stacks.
            repeatMutations.Truncate(0);
            frames.Truncate(0);

        }
    }

    private static bool TryEvaluateAssertion(
        Pcre2BacktrackingProgram assertionProgram,
        Pcre2AssertionKind assertionKind,
        ReadOnlySpan<byte> input,
        ReadOnlySpan<byte> projectionInput,
        int inputIndex,
        int outerFirstMatchingPosition,
        Pcre2MatchOptions outerMatchOptions,
        Pcre2FragmentBounds fragment,
        ReadOnlySpan<Pcre2CaptureState> captureState,
        int depth,
        int enclosingSubroutineSlot,
        ref Pcre2ResourceBudget budget,
        out Pcre2CaptureByteRange[] captures,
        out string? mark,
        out int reportedStartOffsetInBytes)
    {
        budget.ChargeFrame((uint)depth);
        var isNegative = assertionKind is Pcre2AssertionKind.NegativeLookahead or Pcre2AssertionKind.NegativeLookbehind;
        var isLookbehind = assertionKind is Pcre2AssertionKind.PositiveLookbehind or Pcre2AssertionKind.NegativeLookbehind;
        var nestedOptions = outerMatchOptions & (Pcre2MatchOptions.NotBol | Pcre2MatchOptions.NotEol);
        nestedOptions |= Pcre2MatchOptions.Anchored;
        var captureMaterialization = !captureState.IsEmpty && assertionProgram.HasCaptureWrites
            ? Pcre2CaptureMaterialization.AssertionRanges
            : Pcre2CaptureMaterialization.None;

        if (!isLookbehind)
        {
            budget.ChargeCandidate();
            if (captureState.IsEmpty && assertionProgram.IsShortStateless)
            {
                captures = [];
                mark = null;
                reportedStartOffsetInBytes = -1;
                return isNegative != MatchShortStateless(assertionProgram, input, inputIndex,
                    outerFirstMatchingPosition, nestedOptions, true, ref budget, out _, fragment);
            }

            var matched = TryMatchAt(
                assertionProgram,
                input,
                projectionInput,
                inputIndex,
                outerFirstMatchingPosition,
                nestedOptions,
                captureMaterialization,
                captureState,
                depth,
                true,
                enclosingSubroutineSlot,
                ref budget,
                out var assertionMatch,
                out _,
                fragment: fragment);
            captures = matched ? assertionMatch.CaptureResult.AssertionRanges : [];
            mark = matched ? assertionMatch.Mark : null;
            reportedStartOffsetInBytes = matched && !isNegative && assertionMatch.MatchBoundaryWasReset
                ? assertionMatch.StartOffsetInBytes
                : -1;
            return isNegative ? !matched : matched;
        }

        nestedOptions |= Pcre2MatchOptions.EndAnchored;
        var earliest = inputIndex;
        var (minimumLength, maximumLength) = assertionProgram.LookbehindScalarBounds;
        var latest = minimumLength == 0 ? inputIndex : -1;
        for (var scalarCount = 0; scalarCount < maximumLength && earliest > fragment.ReadFloor; scalarCount++)
        {
            // The assertion step admits the first group of scalar retreats.
            if (scalarCount != 0 && (scalarCount & 63) == 0) budget.CheckWorkspace();
            if (!TryRetreatScalar(input, earliest, out earliest)) break;
            if (scalarCount + 1 == minimumLength) latest = earliest;
        }

        var candidate = earliest;
        // Every candidate here executes the same program at the same depth.
        // Keep one admitted workspace, separate from the live parent, while
        // each attempt restarts its repeat, capture and retry state.
        var frames = CreateFrames(ref budget, depth);
        var repeatMutations = new Pcre2InvocationStateStack<Pcre2RepeatMutation>(int.MaxValue, budget.CollectsDiagnostics);
        var workspace = new Pcre2BacktrackingWorkspace();
        try
        {
            while (candidate <= latest)
            {
                budget.ChargeCandidate();
                // Nested lookaheads can inspect the real subject beyond the
                // required finish of this lookbehind.
                if (TryMatchAt(assertionProgram, input, projectionInput, candidate,
                    outerFirstMatchingPosition, nestedOptions, captureMaterialization, captureState,
                    depth, true, enclosingSubroutineSlot, ref budget, ref frames, ref repeatMutations,
                    ref workspace, out var assertionMatch, out _, requiredEnd: inputIndex, fragment: fragment))
                {
                    captures = assertionMatch.CaptureResult.AssertionRanges;
                    mark = assertionMatch.Mark;
                    reportedStartOffsetInBytes = !isNegative && assertionMatch.MatchBoundaryWasReset
                        ? assertionMatch.StartOffsetInBytes
                        : -1;
                    return !isNegative;
                }

                if (candidate == latest ||
                    Rune.DecodeFromUtf8(input[candidate..latest], out _, out var width) != OperationStatus.Done)
                {
                    break;
                }

                candidate += width;
            }
        }
        finally
        {
            workspace.Dispose(ref budget);
            repeatMutations.Dispose(ref budget);
            frames.Dispose(ref budget);
        }

        captures = [];
        mark = null;
        reportedStartOffsetInBytes = -1;
        return isNegative;
    }

    private static int FindDotRunEnd(ReadOnlySpan<byte> input, int start, bool stopsAtLineFeed, ref Pcre2ResourceBudget budget)
    {
        budget.CheckWorkspace();
        if (!stopsAtLineFeed) return input.Length;
        if (budget.IsUnmetered)
        {
            var relative = input[start..].IndexOf((byte)'\n');
            return relative < 0 ? input.Length : start + relative;
        }

        for (var position = start; position < input.Length;)
        {
            var length = Math.Min(2048, input.Length - position);
            var relative = input.Slice(position, length).IndexOf((byte)'\n');
            if (relative >= 0) return position + relative;
            position += length;
            budget.CheckWorkspace();
        }
        return input.Length;
    }

    private static bool CanEnterRequiredClass(in Pcre2BacktrackingInstruction next, ReadOnlySpan<byte> input, int position)
        => next is { Kind: Pcre2BacktrackingInstructionKind.GreedyScalarRepeat, Token.Kind: Pcre2CharacterTokenKind.CharacterClass,
                Minimum: 1, Maximum: > 0 } &&
            (next.Token.Options & Pcre2CharacterOptions.Caseless) == 0 && position < input.Length &&
            next.Token.CharacterClass.AsciiByteSet is { } ascii && ascii.Contains(input[position]);

    private static bool MatchShortStateless(
        Pcre2BacktrackingProgram program,
        ReadOnlySpan<byte> input,
        int position,
        int firstMatchingPosition,
        Pcre2MatchOptions options,
        bool isAssertion,
        ref Pcre2ResourceBudget budget,
        out int end,
        Pcre2FragmentBounds fragment = default)
    {
        // Keep the zero-byte admission checkpoint and charge the same reached
        // instructions as the general VM. A stateless attempt has no open
        // captures to close on ACCEPT and cannot publish a mark or reset.
        budget.ReserveWorking(0);
        end = position;
        foreach (ref readonly var instruction in program.Instructions.AsSpan())
        {
            budget.ChargeBacktracking(in instruction);
            switch (instruction.Kind)
            {
                case Pcre2BacktrackingInstructionKind.Token:
                case Pcre2BacktrackingInstructionKind.CaptureToken:
                    if (!Pcre2CharacterRunner.TryMatchToken(instruction.Token, program.Request, input,
                            end, firstMatchingPosition, options, ref budget, out end, fragment))
                        return false;
                    break;
                case Pcre2BacktrackingInstructionKind.Accept:
                    var endAnchored = (options & Pcre2MatchOptions.EndAnchored) != 0 ||
                        !isAssertion && (program.Request.Options & Pcre2CompileOptions.EndAnchored) != 0;
                    if (endAnchored && end != input.Length) return false;
                    goto case Pcre2BacktrackingInstructionKind.ControlAccept;
                case Pcre2BacktrackingInstructionKind.ControlAccept:
                    return end != position || (options & Pcre2MatchOptions.NotEmpty) == 0 &&
                        ((options & Pcre2MatchOptions.NotEmptyAtStart) == 0 || position != firstMatchingPosition);
            }
        }
        return false;
    }

    private static bool IsEmptyDisallowed(Pcre2MatchOptions options, Pcre2FragmentBounds fragment,
        int candidate, int firstMatchingPosition, int reportedStart, int end) => end == reportedStart &&
        ((options & Pcre2MatchOptions.NotEmpty) != 0 ||
         (options & Pcre2MatchOptions.NotEmptyAtStart) != 0 &&
         (fragment.IsFragment ? reportedStart : candidate) == firstMatchingPosition);

    private static void ThrowIfDisallowedNonMonotoneLookaroundReset(
        Pcre2BacktrackingProgram program,
        bool isAssertion,
        bool matchBoundaryWasReset,
        int reportedStartOffsetInBytes,
        int consumedStartOffsetInBytes,
        int consumedEndOffsetInBytes)
    {
        if (!isAssertion && matchBoundaryWasReset &&
            (reportedStartOffsetInBytes < consumedStartOffsetInBytes ||
             reportedStartOffsetInBytes > consumedEndOffsetInBytes) &&
            !program.Request.Settings.AllowLookaroundBackslashK)
        {
            throw new Pcre2MatchException(
                "disallowed use of \\K in lookaround",
                Pcre2ErrorKind.DisallowedLookaroundBackslashK);
        }
    }

    private static int FindFirstParticipatingCapture(
        ReadOnlySpan<int> slots,
        ReadOnlySpan<Pcre2CaptureState> captureState,
        ref Pcre2ResourceBudget budget)
    {
        // The instruction charge admits the first block. Backreferences
        // compare only the first participating capture in declaration order.
        for (var offset = 0; offset < slots.Length;)
        {
            if (offset != 0) budget.CheckWorkspace();
            var block = slots.Slice(offset, Math.Min(64, slots.Length - offset));
            foreach (var slot in block)
            {
                if ((uint)slot >= (uint)captureState.Length) continue;
                ref readonly var capture = ref captureState[slot];
                if (capture.Start >= 0 && capture.End >= capture.Start) return slot;
            }
            offset += block.Length;
        }

        return 0;
    }

    private static int RetainedCallExtent(scoped in Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames)
        => frames.Count == 0 ? 0 : frames[frames.Count - 1].CallCheckpoint.Extent;

    private static void MergeAssertionCaptures(
        ReadOnlySpan<Pcre2CaptureByteRange> assertionCaptures,
        int callDepth,
        Span<Pcre2CaptureState> captureState,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> captureMutations,
        ref Pcre2ResourceBudget budget)
    {
        for (var slot = 1; slot < assertionCaptures.Length; slot++)
        {
            if ((slot & 63) == 0) budget.CheckWorkspace();
            var capture = assertionCaptures[slot];
            if (!capture.Success)
            {
                continue;
            }

            SetCapture(
                slot,
                ref captureState[slot],
                new(capture.StartOffsetInBytes, capture.EndOffsetInBytes, -1, callDepth, -1),
                ref captureMutations,
                ref budget, recordRollback: true);
        }
    }

    private static void MergeAssertionMark(
        Pcre2BacktrackingProgram program,
        string? assertionMark,
        int inputIndex,
        ref int currentMarkId,
        ref int currentMarkPosition,
        ref int lastEncounteredMarkId,
        ref Pcre2InvocationStateStack<Pcre2MarkMutation> markMutations,
        ref Pcre2InvocationStateStack<Pcre2MarkTrailEntry> markTrail,
        ref Pcre2ResourceBudget budget)
    {
        if (assertionMark is null)
        {
            return;
        }

        var markId = Array.IndexOf(program.MarkNames, assertionMark);
        SetMark(
            markId,
            inputIndex,
            false,
            ref currentMarkId,
            ref currentMarkPosition,
            ref lastEncounteredMarkId,
            ref markMutations,
            ref markTrail,
            ref budget);
    }

    private static void CloseOpenCaptures(
        int inputIndex,
        int callDepth,
        int onlyCaptureSlot,
        Span<Pcre2CaptureState> captureState,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> captureMutations,
        ref Pcre2ResourceBudget budget)
    {
        // The same proof that skips other capture writes also excludes
        // their open states. The ACCEPT instruction admits the first block.
        var first = onlyCaptureSlot == 0 ? 1 : onlyCaptureSlot;
        var end = onlyCaptureSlot == 0 ? captureState.Length : onlyCaptureSlot + 1;
        for (var firstInBlock = first; firstInBlock < end;)
        {
            if (firstInBlock != first) budget.CheckWorkspace();
            var blockEnd = firstInBlock + Math.Min(64, end - firstInBlock);
            for (var slot = firstInBlock; slot < blockEnd; slot++)
            {
                ref var current = ref captureState[slot];
                if (current.OpenOwner != callDepth) continue;

                SetCapture(
                    slot,
                    ref current,
                    new(current.OpenStart, inputIndex, -1, callDepth, -1),
                    ref captureMutations,
                    ref budget, recordRollback: true);
            }
            firstInBlock = blockEnd;
        }
    }

    private static bool TryRetreatScalar(ReadOnlySpan<byte> input, int position, out int previous)
    {
        if (position == 0 ||
            Rune.DecodeLastFromUtf8(input[..position], out _, out var width) != OperationStatus.Done)
        {
            previous = position;
            return false;
        }

        previous = position - width;
        return true;
    }

    private static void PushFrame(
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        Pcre2BacktrackingFrame frame,
        int depthBase,
        int callCount,
        ref Pcre2ResourceBudget budget)
    {
        var nextDepth = checked(depthBase + callCount + frames.Count + 1);
        budget.ChargeFrame((uint)nextDepth);
        if (!frames.TryPush(frame, ref budget))
        {
            throw new Pcre2MatchException("The PCRE2 depth limit was exceeded.", Pcre2ErrorKind.DepthLimit);
        }
    }

    private static bool TryResume(
        ReadOnlySpan<byte> input,
        scoped ref Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> captureMutations,
        ref Pcre2SubroutineCalls subroutineCalls,
        ref Pcre2InvocationStateStack<Pcre2AtomicCheckpoint> atomicCheckpoints,
        ref Pcre2InvocationStateStack<Pcre2MarkMutation> markMutations,
        ref Pcre2InvocationStateStack<Pcre2MarkTrailEntry> markTrail,
        Span<int> counts,
        Span<int> positions,
        Span<Pcre2CaptureState> captureState,
        ref int reportedStartOffsetInBytes,
        ref bool matchBoundaryWasReset,
        ref int currentMarkId,
        ref int currentMarkPosition,
        ref Pcre2ResourceBudget budget,
        out int instructionIndex,
        out int inputIndex,
        out Pcre2BacktrackingFailure failure)
    {
        // Verb retries can discard several frames in one VM step. The
        // frame scan and each journal rewind check the same invocation.
        var scannedFrames = 0;
        while (frames.Count != 0)
        {
            if ((++scannedFrames & 63) == 0) budget.CheckWorkspace();
            var frame = frames.Pop();
            RollbackRepeats(frame.RepeatCheckpoint, ref repeatMutations, counts, positions, ref budget);
            RollbackCaptures(
                frame.CaptureCheckpoint,
                ref captureMutations,
                captureState,
                ref budget);
            subroutineCalls.Restore(frame.CallCheckpoint);
            atomicCheckpoints.Truncate(frame.AtomicCheckpoint);
            RollbackMarks(
                frame.MarkMutationCheckpoint,
                frame.MarkTrailCheckpoint,
                ref markMutations,
                ref markTrail,
                ref currentMarkId,
                ref currentMarkPosition,
                ref budget);
            reportedStartOffsetInBytes = frame.ReportedStartOffsetInBytes;
            matchBoundaryWasReset = frame.MatchBoundaryWasReset;
            var resumeOffset = frame.InputOffsetInBytes;
            if (frame.ResumeAction == Pcre2BacktrackingResumeAction.EnterRepeat)
            {
                SetRepeat(
                    frame.RepeatIdOrNameId,
                    frame.RepeatCount,
                    resumeOffset,
                    counts,
                    positions,
                    ref repeatMutations,
                    ref budget);
            }
            else if (frame.ResumeAction == Pcre2BacktrackingResumeAction.RetreatScalarRepeat)
            {
                budget.CheckWorkspace();
                if (!TryRetreatScalar(input, resumeOffset, out resumeOffset))
                    throw new InvalidOperationException("A PCRE2 scalar-repeat endpoint must follow a consumed scalar.");

                // The next retry uses the capacity and depth just vacated by
                // this frame, with the restored checkpoints still in force.
                if (frame.RepeatCount > 1 && !frames.TryPush(frame with
                    { InputOffsetInBytes = resumeOffset, RepeatCount = frame.RepeatCount - 1 }, ref budget))
                    throw new InvalidOperationException("The PCRE2 scalar-repeat frame lost its admitted capacity.");
            }

            if (frame.ResumeAction != Pcre2BacktrackingResumeAction.ControlVerb)
            {
                subroutineCalls.Trim(RetainedCallExtent(in frames));
                instructionIndex = frame.Instruction;
                inputIndex = resumeOffset;
                failure = default;
                return true;
            }

            if (subroutineCalls.Count != 0)
            {
                var call = subroutineCalls.Current;
                frames.Truncate(Math.Min(frames.Count, call.BacktrackingCheckpoint));
                continue;
            }

            if (frame.ControlVerb == Pcre2ControlVerbKind.Then && frame.Instruction >= 0)
            {
                var targetFrame = -1;
                var lastFrame = frames.Count - 1;
                for (var index = lastFrame; index >= 0; index--)
                {
                    if (((lastFrame - index) & 63) == 63) budget.CheckWorkspace();
                    if (frames[index].Instruction == frame.Instruction &&
                        frames[index].ResumeAction == Pcre2BacktrackingResumeAction.None)
                    {
                        targetFrame = index;
                        break;
                    }
                }

                if (targetFrame >= 0)
                {
                    frames.Truncate(targetFrame + 1);
                    continue;
                }
            }

            if (frame.ControlVerb == Pcre2ControlVerbKind.Skip && frame.RepeatIdOrNameId >= 0)
            {
                var namedSkipPosition = FindMarkPosition(frame.RepeatIdOrNameId, markTrail, ref budget);
                if (namedSkipPosition < 0)
                {
                    continue;
                }

                instructionIndex = 0;
                inputIndex = 0;
                failure = new Pcre2BacktrackingFailure(
                    Pcre2BacktrackingFailureKind.Skip,
                    namedSkipPosition);
                return false;
            }

            instructionIndex = 0;
            inputIndex = 0;
            failure = frame.ControlVerb switch
            {
                Pcre2ControlVerbKind.Commit => new Pcre2BacktrackingFailure(
                    Pcre2BacktrackingFailureKind.Commit,
                    0),
                Pcre2ControlVerbKind.Skip => new Pcre2BacktrackingFailure(
                    Pcre2BacktrackingFailureKind.Skip,
                    frame.InputOffsetInBytes),
                _ => new Pcre2BacktrackingFailure(
                    Pcre2BacktrackingFailureKind.Prune,
                    0),
            };
            return false;
        }

        instructionIndex = 0;
        inputIndex = 0;
        failure = default;
        return false;
    }

    private static int ReturnFromSubroutine(
        Pcre2SubroutineCallFrame call,
        scoped in Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped ref Pcre2SubroutineCalls calls,
        Span<int> counts,
        Span<int> positions,
        Span<Pcre2CaptureState> captureState,
        Span<int> repeatRestoreGenerations,
        Span<int> captureRestoreGenerations,
        ref int restoreGeneration,
        ref Pcre2InvocationStateStack<Pcre2RepeatMutation> repeatMutations,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> captureMutations,
        ref Pcre2ResourceBudget budget)
    {
        var retainedExtent = RetainedCallExtent(in frames);
        // Checkpoints below this call's record precede its journal entries.
        // Only a retry saved during the call can need their inverse writes.
        var retainMutations = retainedExtent >= calls.Checkpoint.Head;

        restoreGeneration++;
        if (restoreGeneration <= 0)
        {
            repeatRestoreGenerations.Clear();
            captureRestoreGenerations.Clear();
            restoreGeneration = 1;
        }

        var generation = restoreGeneration;

        // The first mutation of each slot records its value at call entry.
        // Freeze the journal ends so inverse entries appended during restoration
        // are available for backtracking but never visited by this return.
        var repeatMutationCount = repeatMutations.Count;
        for (var index = call.RepeatCheckpoint; index < repeatMutationCount; index++)
        {
            if (((index - call.RepeatCheckpoint) & 63) == 63) budget.CheckWorkspace();
            var mutation = repeatMutations[index];
            var repeatId = mutation.RepeatId;
            if (repeatRestoreGenerations[repeatId] == generation)
            {
                continue;
            }

            repeatRestoreGenerations[repeatId] = generation;
            if (retainMutations)
                SetRepeat(repeatId, mutation.PreviousCount, mutation.PreviousPosition,
                    counts, positions, ref repeatMutations, ref budget);
            else
            {
                counts[repeatId] = mutation.PreviousCount;
                positions[repeatId] = mutation.PreviousPosition;
            }
        }

        var captureMutationCount = captureMutations.Count;
        // With at most one writable slot, the first entry is its call-entry
        // value.
        var tracksMultipleCaptures = !captureRestoreGenerations.IsEmpty;
        if (!tracksMultipleCaptures && call.CaptureCheckpoint < captureMutationCount)
            captureMutationCount = call.CaptureCheckpoint + 1;

        for (var index = call.CaptureCheckpoint; index < captureMutationCount; index++)
        {
            if (((index - call.CaptureCheckpoint) & 63) == 63) budget.CheckWorkspace();
            var mutation = captureMutations[index];
            if (tracksMultipleCaptures)
            {
                if (captureRestoreGenerations[mutation.Slot] == generation) continue;
                captureRestoreGenerations[mutation.Slot] = generation;
            }

            SetCapture(
                mutation.Slot,
                ref captureState[mutation.Slot],
                mutation.Previous,
                ref captureMutations,
                ref budget, recordRollback: retainMutations && NeedsCaptureRollback(mutation.Slot, calls.Count,
                    in frames, in calls, in captureMutations));
        }

        if (!retainMutations)
        {
            if (repeatMutationCount != call.RepeatCheckpoint)
                repeatMutations.Truncate(call.RepeatCheckpoint);
            captureMutations.Truncate(call.CaptureCheckpoint);
        }
        calls.Return(retainedExtent);
        return call.ReturnInstruction;
    }

    private static void SetMark(
        int markId,
        int position,
        bool addToTrail,
        ref int currentMarkId,
        ref int currentMarkPosition,
        ref int lastEncounteredMarkId,
        ref Pcre2InvocationStateStack<Pcre2MarkMutation> mutations,
        ref Pcre2InvocationStateStack<Pcre2MarkTrailEntry> trail,
        ref Pcre2ResourceBudget budget)
    {
        if (markId < 0)
        {
            return;
        }

        if (!mutations.TryPush(new Pcre2MarkMutation(currentMarkId, currentMarkPosition), ref budget))
        {
            throw new Pcre2MatchException("The PCRE2 heap limit was exceeded.", Pcre2ErrorKind.HeapLimit);
        }

        if (addToTrail && !trail.TryPush(new Pcre2MarkTrailEntry(markId, position), ref budget))
        {
            throw new Pcre2MatchException("The PCRE2 heap limit was exceeded.", Pcre2ErrorKind.HeapLimit);
        }

        currentMarkId = markId;
        currentMarkPosition = position;
        lastEncounteredMarkId = markId;
    }

    private static void RollbackMarks(
        int mutationCheckpoint,
        int trailCheckpoint,
        ref Pcre2InvocationStateStack<Pcre2MarkMutation> mutations,
        ref Pcre2InvocationStateStack<Pcre2MarkTrailEntry> trail,
        ref int currentMarkId,
        ref int currentMarkPosition,
        ref Pcre2ResourceBudget budget)
    {
        for (var remaining = mutations.Count - mutationCheckpoint; remaining > 0; remaining--)
        {
            if ((remaining & 63) == 0) budget.CheckWorkspace();
            var mutation = mutations.Pop();
            currentMarkId = mutation.PreviousMarkId;
            currentMarkPosition = mutation.PreviousPosition;
        }

        trail.Truncate(trailCheckpoint);
    }

    private static int FindMarkPosition(
        int markId,
        Pcre2InvocationStateStack<Pcre2MarkTrailEntry> trail,
        ref Pcre2ResourceBudget budget)
    {
        var last = trail.Count - 1;
        for (var index = last; index >= 0; index--)
        {
            if (((last - index) & 63) == 63) budget.CheckWorkspace();
            var mark = trail[index];
            if (mark.MarkId == markId)
            {
                return mark.Position;
            }
        }

        return -1;
    }

    private static string? GetMark(Pcre2BacktrackingProgram program, int markId) =>
        (uint)markId < (uint)program.MarkNames.Length ? program.MarkNames[markId] : null;

    private static void SetRepeat(
        int repeatId,
        int count,
        int position,
        Span<int> counts,
        Span<int> positions,
        ref Pcre2InvocationStateStack<Pcre2RepeatMutation> mutations,
        ref Pcre2ResourceBudget budget)
    {
        if (!mutations.TryPush(new Pcre2RepeatMutation(repeatId, counts[repeatId], positions[repeatId]), ref budget))
        {
            throw new Pcre2MatchException("The PCRE2 heap limit was exceeded.", Pcre2ErrorKind.HeapLimit);
        }

        counts[repeatId] = count;
        positions[repeatId] = position;
    }

    private static void RollbackRepeats(
        int checkpoint,
        ref Pcre2InvocationStateStack<Pcre2RepeatMutation> mutations,
        Span<int> counts,
        Span<int> positions,
        ref Pcre2ResourceBudget budget)
    {
        for (var remaining = mutations.Count - checkpoint; remaining > 0; remaining--)
        {
            if ((remaining & 63) == 0) budget.CheckWorkspace();
            var mutation = mutations.Pop();
            counts[mutation.RepeatId] = mutation.PreviousCount;
            positions[mutation.RepeatId] = mutation.PreviousPosition;
        }
    }

    private static bool NeedsCaptureRollback(int slot, int depth,
        scoped in Pcre2InvocationStateStack<Pcre2BacktrackingFrame> frames,
        scoped in Pcre2SubroutineCalls calls,
        scoped in Pcre2InvocationStateStack<Pcre2CaptureMutation> mutations)
    {
        // An existing mutation covers this write when no live retry or
        // return needs the value between that write and this one.
        var count = mutations.Count;
        return (frames.Count != 0 || depth != 0) && (count == 0 ||
            (frames.Count != 0 && frames[frames.Count - 1].CaptureCheckpoint >= count) ||
            (depth != 0 && calls.Current.CaptureCheckpoint >= count) ||
            mutations[count - 1].Slot != slot);
    }

    private static void SetCapture(
        int slot,
        scoped ref Pcre2CaptureState current,
        Pcre2CaptureState value,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> mutations,
        ref Pcre2ResourceBudget budget,
        bool recordRollback)
    {
        // Future frames checkpoint the current capture values. Only existing
        // backtracking frames or subroutine returns need an earlier value.
        if (recordRollback && !mutations.TryPush(new(slot, current), ref budget))
        {
            throw new Pcre2MatchException("The PCRE2 heap limit was exceeded.", Pcre2ErrorKind.HeapLimit);
        }

        current = value;
    }

    internal static void RollbackCaptures(
        int checkpoint,
        ref Pcre2InvocationStateStack<Pcre2CaptureMutation> mutations,
        Span<Pcre2CaptureState> captureState,
        ref Pcre2ResourceBudget budget)
    {
        for (var remaining = mutations.Count - checkpoint; remaining > 0; remaining--)
        {
            if ((remaining & 63) == 0) budget.CheckWorkspace();
            var mutation = mutations.Pop();
            captureState[mutation.Slot] = mutation.Previous;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMatchBackreference(
        ReadOnlySpan<byte> input,
        int captureStart,
        int captureEnd,
        int subjectStart,
        Pcre2CharacterOptions options,
        ref Pcre2ResourceBudget budget,
        out int subjectEnd)
    {
        if ((options & Pcre2CharacterOptions.Caseless) != 0 || captureEnd - captureStart != 1)
            return TryMatchBackreferenceSequence(input, captureStart, captureEnd, subjectStart, options, ref budget, out subjectEnd);

        subjectEnd = subjectStart;
        if ((uint)subjectStart >= (uint)input.Length || input[subjectStart] != input[captureStart]) return false;
        subjectEnd = subjectStart + 1;
        return true;
    }

    private static bool TryMatchBackreferenceSequence(
        ReadOnlySpan<byte> input,
        int captureStart,
        int captureEnd,
        int subjectStart,
        Pcre2CharacterOptions options,
        ref Pcre2ResourceBudget budget,
        out int subjectEnd)
    {
        subjectEnd = subjectStart;
        var capture = input[captureStart..captureEnd];
        if ((options & Pcre2CharacterOptions.Caseless) == 0)
        {
            const int blockBytes = 2048;
            if (subjectStart > input.Length - capture.Length) return false;
            var subject = input.Slice(subjectStart, capture.Length);
            if (capture.Length <= blockBytes || budget.IsUnmetered)
            {
                if (!subject.SequenceEqual(capture)) return false;
            }
            else
            {
                // The backreference instruction admits the first block.
                for (var offset = 0; offset < capture.Length;)
                {
                    if (offset != 0) budget.CheckWorkspace();
                    var length = Math.Min(blockBytes, capture.Length - offset);
                    if (!subject.Slice(offset, length).SequenceEqual(capture.Slice(offset, length))) return false;
                    offset += length;
                }
            }
            subjectEnd = subjectStart + capture.Length;
            return true;
        }

        const int blockScalars = 64;
        var captureIndex = captureStart;
        var subjectIndex = subjectStart;
        while (captureIndex < captureEnd)
        {
            if (captureIndex != captureStart) budget.CheckWorkspace();
            var bytes = Math.Min(blockScalars, captureEnd - captureIndex);
            if (input.Length - subjectIndex >= bytes)
            {
                var capturedBlock = input.Slice(captureIndex, bytes);
                var subjectBlock = input.Slice(subjectIndex, bytes);
                if (Ascii.EqualsIgnoreCase(capturedBlock, subjectBlock))
                {
                    captureIndex += bytes;
                    subjectIndex += bytes;
                    continue;
                }
                if (Ascii.IsValid(capturedBlock) && Ascii.IsValid(subjectBlock)) return false;
            }
            // An ASCII comparison can decline wider equivalent scalars.
            for (var compared = 0; compared < blockScalars && captureIndex < captureEnd; compared++)
            {
                if (subjectIndex >= input.Length ||
                    Rune.DecodeFromUtf8(input[captureIndex..captureEnd], out var capturedRune, out var capturedWidth) != OperationStatus.Done ||
                    Rune.DecodeFromUtf8(input[subjectIndex..], out var subjectRune, out var subjectWidth) != OperationStatus.Done ||
                    !Pcre2CharacterSemantics.Equals(capturedRune, subjectRune, options))
                    return false;
                captureIndex += capturedWidth;
                subjectIndex += subjectWidth;
            }
        }

        subjectEnd = subjectIndex;
        return true;
    }

    private static Pcre2CaptureByteRange[] MaterializeCaptures(
        int captureSlotCount, int matchStart, int matchEnd,
        ReadOnlySpan<Pcre2CaptureState> captureState,
        ref Pcre2ResourceBudget budget)
    {
        var bytes = Utf8ConstructionBudget.ArrayBytes<Pcre2CaptureByteRange>(captureSlotCount);
        budget.ReserveWorking(bytes);
        Pcre2CaptureByteRange[]? captures = null;
        try
        {
            budget.CheckWorkspace();
            captures = Utf8ExactStatePool<Pcre2CaptureByteRange>.Rent(captureSlotCount, budget.CanRetainWorkspace);
            captures[0] = new Pcre2CaptureByteRange(true, matchStart, matchEnd);
            for (var slot = 1; slot < captureSlotCount; slot++)
            {
                if ((slot & 63) == 0) budget.CheckWorkspace();
                var start = captureState[slot].Start;
                var end = captureState[slot].End;
                captures[slot] = start >= 0 && end >= start
                    ? new Pcre2CaptureByteRange(true, start, end)
                    : new Pcre2CaptureByteRange(false, 0, 0);
            }
            return captures;
        }
        catch
        {
            if (captures is not null) Utf8ExactStatePool<Pcre2CaptureByteRange>.Return(captures, budget.CanRetainWorkspace);
            budget.ReleaseWorking(bytes);
            throw;
        }
    }

    private static void ReleaseAssertionCaptures(Pcre2CaptureByteRange[] captures, ref Pcre2ResourceBudget budget)
    {
        Utf8ExactStatePool<Pcre2CaptureByteRange>.Return(captures, budget.CanRetainWorkspace);
        budget.ReleaseWorking(Utf8ConstructionBudget.ArrayBytes<Pcre2CaptureByteRange>(captures.Length));
    }

    private static Pcre2BacktrackingCaptureResult MaterializeCaptureResult(
        Pcre2CaptureMaterialization materialization,
        int captureSlotCount,
        int matchStart,
        int matchEnd,
        ReadOnlySpan<Pcre2CaptureState> captureState,
        ReadOnlySpan<byte> input, ref Pcre2ResourceBudget budget,
        scoped Span<Utf8Pcre2CaptureRange> destination = default)
    {
        if (materialization == Pcre2CaptureMaterialization.ByteFinalSlots && !destination.IsEmpty)
        {
            WriteByteGroups(destination, matchStart, matchEnd, new(captureState), input, ref budget);
            return default;
        }
        return materialization switch
        {
            Pcre2CaptureMaterialization.AssertionRanges =>
                Pcre2BacktrackingCaptureResult.FromAssertionRanges(
                    MaterializeCaptures(captureSlotCount, matchStart, matchEnd, captureState, ref budget)),
            Pcre2CaptureMaterialization.ProjectedFinalSlots =>
                Pcre2BacktrackingCaptureResult.FromProjectedGroups(
                    Pcre2Runner.PublishCaptures(
                        captureSlotCount,
                        matchStart,
                        matchEnd,
                        new(captureState),
                        input, ref budget)),
            Pcre2CaptureMaterialization.ByteFinalSlots =>
                Pcre2BacktrackingCaptureResult.FromByteGroups(MaterializeByteGroups(captureSlotCount,
                    matchStart, matchEnd, new(captureState), input, ref budget)),
            _ => default,
        };
    }

    internal static Utf8Pcre2CaptureRange[] MaterializeByteGroups(int count, int matchStart, int matchEnd,
        scoped Pcre2CaptureRanges captureRanges, ReadOnlySpan<byte> input,
        ref Pcre2ResourceBudget budget, bool scalarRanges = false)
    {
        var bytes = Utf8ConstructionBudget.ArrayBytes<Utf8Pcre2CaptureRange>(count);
        var control = new Pcre2ResultControl(ref budget);
        control.TryChargeResultBytes(bytes);
        control.ReserveWorking(bytes);
        try
        {
            control.CheckWorkspace();
            var groups = new Utf8Pcre2CaptureRange[count];
            WriteByteGroups(groups, matchStart, matchEnd, captureRanges, input, ref budget, scalarRanges);
            return groups;
        }
        catch { control.ReleaseWorking(bytes); throw; }
    }

    // Caller-owned ranges and immutable arrays share the same publication work.
    // A caller destination is not producer-owned result storage.
    internal static void WriteByteGroups(scoped Span<Utf8Pcre2CaptureRange> destination, int matchStart, int matchEnd,
        scoped Pcre2CaptureRanges captureRanges, ReadOnlySpan<byte> input,
        ref Pcre2ResourceBudget budget, bool scalarRanges = false)
    {
        var control = new Pcre2ResultControl(ref budget);
        for (var slot = 0; slot < destination.Length; slot++)
        {
            if ((slot & 63) == 0) control.CheckWorkspace();
            var success = captureRanges.TryGetEdges(slot, matchStart, matchEnd, scalarRanges, out var start, out var end);
            var wellFormed = success && Pcre2CaptureRanges.IsWellFormed(input, start, end, scalarRanges);
            destination[slot] = new(slot, success, success ? start : 0, success ? end : 0, wellFormed);
        }
    }
}
