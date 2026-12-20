using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Posix;

// One exclusive call/cursor owns these admitted buffers. Scalar execution finds
// the earliest longest whole extent. Proven first-acceptance programs keep
// final offsets or a trace when capture parents need reconciliation.
// General captures select closed syntax intervals.
// State belongs to the synchronous stack/heap vector or the cursor's array.
// Pass this owner by reference; no borrowed span or result aliases its buffers.
internal partial struct PosixWorkspace
{
    private const int AsciiScanBlockSize = 64;

    private PosixProgram _program;
    private ulong _stateBytes;
    private int _openOffset;
    private int _lastOffset;
    private Utf8InvocationStateBuffer<Frame> _frames;
    private Utf8InvocationStateBuffer<Mutation> _undo;
    private Utf8InvocationStateBuffer<TagEvent> _trace;
    private Utf8InvocationStateBuffer<TagEvent> _winnerTrace;
    private Dictionary<ChartKey, int>? _chartMemo;
    private int _chartCapacity;
    private ulong _chartBytes;
    private Utf8InvocationStateBuffer<ChartFrame> _chartFrames;
    private bool _chartResult;

    private readonly record struct Frame(int Pc, int Position, int TraceCount, int UndoCount);
    private readonly record struct Mutation(int Index, int OldValue);
    private readonly record struct TagEvent(int Tag, int Position, int Opening);

    internal readonly int StateLength => _lastOffset + (_lastOffset - _openOffset);

    internal static void Initialize(out PosixWorkspace workspace, PosixProgram program,
        ref Utf8SliceInvocation invocation, bool captureHistory = true)
    {
        workspace = default;
        workspace._program = program;
        workspace._openOffset = program.DirectGreedyRuns ? 0 : checked(program.Scalar.RepeatCount * 2);
        var tags = program.Scalar.ReadsCaptures ? program.Parents.Length : captureHistory
            ? program.FirstAcceptanceIsLongest && !program.DirectGreedyRuns ? program.Parents.Length : program.CaptureTags.Length - 1
            : 0;
        workspace._lastOffset = checked(workspace._openOffset + tags);
        var count = checked(workspace._lastOffset + tags);
        // Check interruption once after validating the start and before
        // searching. Workspace admission already checks it before allocating.
        if (count == 0)
        {
            Finish(ref invocation);
            return;
        }
        var bytes = Utf8ConstructionBudget.ArrayBytes<int>(count);
        Check(invocation.TryReserveWorking(bytes), ref invocation);
        try
        {
            Checkpoint(ref invocation);
            workspace._stateBytes = bytes;
        }
        catch { invocation.Ledger.Release(bytes); throw; }
    }

    // The caller checks interruption at its publication boundary, after
    // writing captures or advancing the count or cursor.
    internal bool Find(ReadOnlySpan<byte> input, scoped Span<int> state, int fromByte, bool existenceOnly,
        ref Utf8SliceInvocation invocation, out int start, out int end, bool captureHistory = true)
    {
        captureHistory &= !existenceOnly && _program.CaptureTags.Length > 1;
        var readsCaptures = _program.Scalar.ReadsCaptures;
        var generalCaptures = captureHistory && !_program.FirstAcceptanceIsLongest && !readsCaptures;
        var firstAtomIndex = _program.FirstRequiredRunAtom;
        var firstAtom = firstAtomIndex >= 0 ? _program.Scalar.Instructions[firstAtomIndex] : default;
        var lastCandidate = _program.StartsAtInputStart ? 0 : input.Length;
        var negatedStarter = firstAtom is { Kind: Utf8SliceInstructionKind.CategorySet, B: 1 };
        var canSkipAscii = firstAtomIndex >= 0 && (firstAtom.B == 0 || negatedStarter) && lastCandidate - fromByte >= AsciiScanBlockSize &&
            (firstAtom.Kind == Utf8SliceInstructionKind.Literal || PreparedByteSetState.CanScanAsciiMask);
        // A mask proves ASCII membership only. Always resume scalar discovery
        // at a wide lead, including one just beyond a block of rejected starts.
        ReadOnlySpan<byte> starterMask = canSkipAscii && firstAtom.Kind == Utf8SliceInstructionKind.CategorySet
            ? _program.Scalar.SetMasks[firstAtom.A] : default;
        var rejectedAsciiStarts = 0;
        for (var candidate = fromByte; candidate <= lastCandidate;)
        {
            Checkpoint(ref invocation);
            // A proved starter can be consumed without decoding it again.
            // A failed initial run can sometimes skip more than one scalar.
            var candidateStep = 0;
            var possible = firstAtomIndex < 0;
            if (canSkipAscii && candidate < input.Length && input[candidate] < 128)
            {
                var firstByte = input[candidate];
                candidateStep = 1;
                possible = starterMask.IsEmpty ? firstByte == firstAtom.A :
                    ((starterMask[firstByte >> 3] & (1 << (firstByte & 7))) != 0) != negatedStarter;
            }
            else if (!possible && Rune.DecodeFromUtf8(input[candidate..], out var firstScalar, out var width) == OperationStatus.Done)
            {
                candidateStep = width;
                possible = firstAtom.Kind == Utf8SliceInstructionKind.Literal ? MatchesLiteral(firstScalar, firstAtom.A) :
                    MatchesClass(firstScalar, firstAtom, ref invocation);
            }
            if (canSkipAscii)
            {
                if (possible || candidateStep != 1) rejectedAsciiStarts = 0;
                else if (++rejectedAsciiStarts == 4 && lastCandidate - candidate > AsciiScanBlockSize)
                {
                    // Dense starts use scalar discovery. After several rejected
                    // ASCII starts, search from the next untested boundary.
                    var literal = starterMask.IsEmpty ? firstAtom.A : -1;
                    candidate += 1 + ScanAsciiRun(input[(candidate + 1)..], literal, starterMask,
                        ref invocation, negated: !negatedStarter);
                    rejectedAsciiStarts = 0;
                    continue;
                }
            }
            if (possible && MatchAt(input, state, candidate, ref candidateStep, existenceOnly, captureHistory && !generalCaptures, ref invocation, out end))
            {
                start = candidate;
                if (generalCaptures)
                {
                    // The closed whole winner needs no pending scalar choice or
                    // undo state. Refund those capacities before chart growth.
                    _frames.Release(ref invocation); _undo.Release(ref invocation);
                    SelectChart(input, state, candidate, end, ref invocation);
                }
                else if (captureHistory && !_program.UseCaptureOffsets)
                {
                    var trace = readsCaptures ? _winnerTrace.WrittenItems : _trace.WrittenItems;
                    if (readsCaptures) ResetState(state[_lastOffset..], ref invocation);
                    for (var index = 0; index < trace.Length; index++)
                    {
                        if ((index & 63) == 0) Checkpoint(ref invocation);
                        if (trace[index].Opening >= 0) state[_lastOffset + trace[index].Tag] = index;
                    }
                }
                return true;
            }
            if (candidate == lastCandidate) break;
            candidate = candidateStep == 0 ? Utf8SliceRunner.AdvancePastScalar(input, candidate, false) : candidate + candidateStep;
        }
        start = end = -1;
        return false;
    }

    private bool MatchAt(ReadOnlySpan<byte> input, scoped Span<int> state, int start, ref int candidateStep, bool existenceOnly, bool captureHistory,
        ref Utf8SliceInvocation invocation, out int end)
    {
        var directGreedyRuns = _program.DirectGreedyRuns;
        // Direct runs have no retries or counters. Every public capture is
        // outside the repeat bodies and is written on each successful attempt.
        if (!directGreedyRuns) Reset(state, ref invocation);
        var code = _program.Scalar.Instructions;
        var readsCaptures = _program.Scalar.ReadsCaptures;
        var rememberCaptures = captureHistory || readsCaptures;
        var useCaptureOffsets = _program.UseCaptureOffsets || !captureHistory;
        var pc = 0; var at = start; end = -1;
        var maximumEnd = input.Length;
        while (true)
        {
            Checkpoint(ref invocation);
            var instruction = code[pc];
            var failed = false;
            switch (instruction.Kind)
            {
                case Utf8SliceInstructionKind.Literal:
                case Utf8SliceInstructionKind.Dot:
                case Utf8SliceInstructionKind.Set:
                case Utf8SliceInstructionKind.CategorySet:
                    var hit = TryConsumeAtom(input[at..], instruction, ref invocation, out var width);
                    if (hit) { at += width; pc++; } else failed = true;
                    break;
                case Utf8SliceInstructionKind.Anchor:
                    hit = MatchesAnchor(input, at, (Utf8SliceAnchorKind)instruction.A, instruction.B != 0);
                    if (hit) pc++; else failed = true;
                    break;
                case Utf8SliceInstructionKind.Fork:
                    if (instruction.B != 0) throw new InvalidOperationException("Unsupported POSIX fork.");
                    if (instruction.C == PosixProgram.ForkSelectSingleLiteral)
                    {
                        pc = Rune.DecodeFromUtf8(input[at..], out var first, out _) == OperationStatus.Done &&
                            MatchesLiteral(first, instruction.D) ? pc + 1 : instruction.A;
                        break;
                    }
                    var targetFirst = instruction.C == PosixProgram.ForkTargetFirst;
                    PushFrame(new(targetFirst ? pc + 1 : instruction.A, at, _trace.Count, _undo.Count), ref invocation);
                    pc = targetFirst ? instruction.A : pc + 1;
                    break;
                case Utf8SliceInstructionKind.Jump: pc = instruction.A; break;
                case Utf8SliceInstructionKind.RepeatGreedy:
                    if (directGreedyRuns)
                    {
                        // The compiler proves greedy endpoints for these runs:
                        // required successors are disjoint, overlapping ones are
                        // nullable, and terminal assertions select local exits. No
                        // alternative exit/counter undo can improve selection.
                        // Keep ordinary public capture events around each run.
                        // A single proved private wrapper has no public observer.
                        var atomIndex = pc + (code[pc + 1].Kind == Utf8SliceInstructionKind.CaptureStart ? 2 : 1);
                        var atom = code[atomIndex];
                        var literal = atom.Kind == Utf8SliceInstructionKind.Literal ? atom.A : -1;
                        var mask = literal < 0 ? _program.Scalar.SetMasks[atom.A] : Array.Empty<byte>();
                        var limit = (int)Math.Min(input.Length - (long)at, instruction.RepeatMaximum);
                        var runMinimum = instruction.RepeatMinimum;
                        var trackLineEnd = pc == _program.TerminalLineEndRepeat;
                        var lastLineEnd = -1;
                        var consumed = 0;
                        var wide = literal < 0 && _program.Scalar.CategorySetMembers[atom.D].Length != 0;
                        if (wide)
                        {
                            var isFirstRun = atomIndex == _program.FirstRequiredRunAtom;
                            if (isFirstRun)
                            {
                                at += candidateStep;
                                consumed = 1;
                            }
                            consumed += ScanWideRun(input, ref at, limit - consumed, atom, mask, ref invocation);
                            // A later start inside the first mandatory unbounded
                            // run can only remove possible exits. On failure skip
                            // the whole run, even if a terminal assertion rewinds.
                            if (isFirstRun && instruction.RepeatMaximum == long.MaxValue)
                                candidateStep = at - start;
                        }
                        else if (atom.B == 0 && !trackLineEnd)
                        {
                            consumed = ScanAsciiRun(input.Slice(at, limit), literal, mask, ref invocation);
                            at += consumed;
                        }
                        else if (atom.B == 0)
                        {
                            var runStart = at;
                            var endLimit = at + limit;
                            while (at < endLimit)
                            {
                                Checkpoint(ref invocation);
                                var value = input[at];
                                if (value >= 128 || (literal >= 0 ? value != literal :
                                    (mask[value >> 3] & (1 << (value & 7))) == 0)) break;
                                if (value == '\n' && at - runStart >= runMinimum) lastLineEnd = at;
                                at++;
                            }
                            consumed = at - runStart;
                        }
                        else
                        {
                            // The candidate step proved this scalar against
                            // the same required atom at the original start.
                            // Its run minimum precludes an earlier line exit.
                            if (candidateStep != 0 && at == start && atomIndex == _program.FirstRequiredRunAtom)
                            {
                                at += candidateStep;
                                consumed = 1;
                            }
                            while (consumed < limit && at < input.Length)
                            {
                                Checkpoint(ref invocation);
                                if (Rune.DecodeFromUtf8(input[at..], out var rune, out var size) != OperationStatus.Done ||
                                    !(literal >= 0 ? MatchesLiteral(rune, literal) :
                                        Utf8SliceScalarClasses.MatchesMask(rune, mask, true, _program.Scalar.CaseBehavior))) break;
                                if (trackLineEnd && rune.Value == '\n' && consumed >= runMinimum) lastLineEnd = at;
                                at += size;
                                consumed++;
                            }
                        }
                        if (consumed < runMinimum) { failed = true; break; }
                        var exit = code[instruction.A];
                        if (exit.B == PosixProgram.RepeatExitAtWordAssertion || wide && trackLineEnd)
                        {
                            var kind = trackLineEnd ? Utf8SliceAnchorKind.End : (Utf8SliceAnchorKind)exit.C;
                            while (!MatchesAnchor(input, at, kind, trackLineEnd))
                            {
                                if (consumed == runMinimum) { failed = true; break; }
                                Checkpoint(ref invocation);
                                at = Utf8SliceRunner.AdvancePastScalar(input, at, true);
                                consumed--;
                            }
                            if (failed) break;
                        }
                        else if (trackLineEnd && at != input.Length && input[at] != '\n')
                        {
                            if (lastLineEnd < 0) { failed = true; break; }
                            at = lastLineEnd;
                        }
                        pc = instruction.A + 1; // Skip the unused counter reset.
                        break;
                    }
                    if (code[instruction.A].B == PosixProgram.RepeatExitWithoutRewind)
                    {
                        // This scalar run has no competing endpoint. Its count
                        // is local, so an enclosing choice only restores its own state.
                        var atom = code[pc + 1];
                        var consumed = 0;
                        var limit = instruction.RepeatMaximum;
                        while (consumed < limit && at < input.Length)
                        {
                            Checkpoint(ref invocation);
                            if (!TryConsumeAtom(input[at..], atom, ref invocation, out var size)) break;
                            at += size;
                            consumed++;
                        }
                        if (consumed < instruction.RepeatMinimum) failed = true;
                        else pc = instruction.A + 1;
                        break;
                    }
                    var slot = instruction.B * 2;
                    var count = state[slot];
                    if (count < 0) { count = 0; SetState(state, slot, 0, ref invocation); }
                    var minimum = instruction.RepeatMinimum;
                    var maximum = instruction.RepeatMaximum;
                    // A finite dependent repeat may establish different empty
                    // captures in separate iterations at the same byte.
                    var stopWithoutProgress = !readsCaptures || maximum == long.MaxValue;
                    if (count < minimum)
                    {
                        SetState(state, slot, count + 1, ref invocation);
                        SetState(state, slot + 1, at, ref invocation);
                        pc++;
                    }
                    else if (count >= maximum || stopWithoutProgress && count > 0 && state[slot + 1] == at)
                    {
                        // The saved optional exit has the same endpoint and
                        // earlier occurrences. A redundant empty body loses to
                        // its shorter history before descendants can break ties.
                        // Keep first/mandatory empties; saturated min0 counts
                        // cannot establish a prior occurrence and remain1.
                        if (stopWithoutProgress && count > 1 && count > minimum && state[slot + 1] == at) failed = true;
                        else pc = instruction.A;
                    }
                    else
                    {
                        PushFrame(new(instruction.A, at, _trace.Count, _undo.Count), ref invocation);
                        SetState(state, slot, maximum == long.MaxValue ? (int)minimum + 1 : count + 1, ref invocation);
                        SetState(state, slot + 1, at, ref invocation);
                        pc++;
                    }
                    break;
                case Utf8SliceInstructionKind.RepeatEnd: pc = instruction.A; break;
                case Utf8SliceInstructionKind.RepeatExit:
                    SetState(state, instruction.A * 2, -1, ref invocation);
                    SetState(state, instruction.A * 2 + 1, -1, ref invocation);
                    pc++;
                    break;
                case Utf8SliceInstructionKind.CaptureStart:
                    if (rememberCaptures)
                    {
                        if (useCaptureOffsets)
                            SetState(state, _openOffset + instruction.A, at, ref invocation);
                        else
                        {
                            SetState(state, _openOffset + instruction.A, _trace.Count, ref invocation);
                            Check(_trace.TryPush(new(instruction.A, at, -1), ref invocation), ref invocation);
                        }
                    }
                    pc++;
                    break;
                case Utf8SliceInstructionKind.CaptureEnd:
                    if (rememberCaptures)
                    {
                        if (useCaptureOffsets)
                            SetState(state, _lastOffset + instruction.A, at, ref invocation);
                        else
                        {
                            if (readsCaptures)
                                SetState(state, _lastOffset + instruction.A, _trace.Count, ref invocation);
                            Check(_trace.TryPush(new(instruction.A, at, state[_openOffset + instruction.A]), ref invocation), ref invocation);
                        }
                    }
                    pc++;
                    break;
                case Utf8SliceInstructionKind.Backref:
                    var close = state[_lastOffset + instruction.A];
                    if (close < 0) { failed = true; break; }
                    var captureStart = useCaptureOffsets ? state[_openOffset + instruction.A] : _trace[_trace[close].Opening].Position;
                    var captureEnd = useCaptureOffsets ? close : _trace[close].Position;
                    if (TryMatchReference(input, captureStart, captureEnd, instruction.B != 0, ref at, ref invocation)) pc++;
                    else failed = true;
                    break;
                case Utf8SliceInstructionKind.Accept:
                    if (!readsCaptures && !existenceOnly && !_program.FirstAcceptanceIsLongest &&
                        (end < 0 || at > end && maximumEnd == input.Length))
                    {
                        if (at < input.Length) maximumEnd = FindBoundaryCeiling(input, start, at, ref invocation);
                    }
                    // Without requested captures, the ceiling proves the longest whole
                    // match regardless of the histories on other pending paths.
                    if (existenceOnly || !captureHistory && at == maximumEnd || _program.FirstAcceptanceIsLongest)
                    { end = at; return true; }
                    if (readsCaptures && captureHistory &&
                        (at > end || at == end && BetterHistory(ref invocation)))
                        SaveWinningHistory(ref invocation);
                    end = Math.Max(end, at);
                    failed = true;
                    break;
                default: throw new InvalidOperationException($"Unsupported POSIX instruction {instruction.Kind}.");
            }
            if (failed && !Backtrack(state, ref pc, ref at, ref invocation)) return end >= 0;
        }
    }

    private int FindBoundaryCeiling(ReadOnlySpan<byte> input, int start, int acceptedEnd, ref Utf8SliceInvocation invocation)
    {
        var code = _program.Scalar.Instructions;
        // Global exclusion needs no bitset. Keep the 64-instruction cap only in
        // the reachable-state proof; this walk retains its bounded work polls.
        Checkpoint(ref invocation);
        if (Rune.DecodeFromUtf8(input[acceptedEnd..], out var boundary, out _) != OperationStatus.Done)
            return input.Length;
        // Every path beyond this acceptance must cross its next scalar. Use
        // the normal predicates, including Unicode classes and negation, rather
        // than constructing a coarse alphabet and searching the remaining input.
        for (var pc = 0; pc < code.Length; pc++)
        {
            if ((pc & 31) == 0) Checkpoint(ref invocation);
            var instruction = code[pc];
            switch (instruction.Kind)
            {
                case Utf8SliceInstructionKind.Literal:
                    if (MatchesLiteral(boundary, instruction.A))
                        return FindReachableBoundaryCeiling(input, start, acceptedEnd, boundary, 0, code.Length - 1, ref invocation);
                    break;
                case Utf8SliceInstructionKind.Dot:
                    if (instruction.A != 0 || boundary.Value != '\n')
                        return FindReachableBoundaryCeiling(input, start, acceptedEnd, boundary, 0, code.Length - 1, ref invocation);
                    break;
                case Utf8SliceInstructionKind.Set:
                case Utf8SliceInstructionKind.CategorySet:
                    if (MatchesClass(boundary, instruction, ref invocation))
                        return FindReachableBoundaryCeiling(input, start, acceptedEnd, boundary, 0, code.Length - 1, ref invocation);
                    break;
                case Utf8SliceInstructionKind.CaptureStart or Utf8SliceInstructionKind.CaptureEnd or
                    Utf8SliceInstructionKind.Fork or Utf8SliceInstructionKind.Jump or Utf8SliceInstructionKind.RepeatGreedy or
                    Utf8SliceInstructionKind.RepeatEnd or Utf8SliceInstructionKind.RepeatExit or Utf8SliceInstructionKind.Anchor or
                    Utf8SliceInstructionKind.Accept:
                    break;
                default: return input.Length;
            }
        }
        return acceptedEnd;
    }

    private int FindReachableBoundaryCeiling(ReadOnlySpan<byte> input, int start, int acceptedEnd,
        Rune boundary, int firstPc, int terminalPc, ref Utf8SliceInvocation invocation)
    {
        var code = _program.Scalar.Instructions;
        if (code.Length is < 1 or > 64 || (uint)terminalPc >= (uint)code.Length ||
            (uint)firstPc > (uint)terminalPc ||
            code[terminalPc].Kind is not (Utf8SliceInstructionKind.Accept or Utf8SliceInstructionKind.CaptureEnd) ||
            (uint)(acceptedEnd - start) > 2048) return input.Length;
        // Capture events do not affect ERE acceptance. Let every repeat take
        // either edge, relaxing its counters/progress guards. The reachable
        // instruction set therefore contains every concrete path at this byte.
        // Stop at the proved scope's terminal, never its following suffix. No
        // reachable consumer across the boundary proves that scope's ceiling;
        // this analysis never selects captures or publishes a match.
        ulong frontier = 1UL << firstPc;
        var at = start;
        while (true)
        {
            var scalar = boundary;
            var width = 0;
            if (at != acceptedEnd &&
                (Rune.DecodeFromUtf8(input[at..], out scalar, out width) != OperationStatus.Done ||
                 width > acceptedEnd - at)) return input.Length;
            ulong pending = frontier, visited = 0, next = 0;
            while (pending != 0)
            {
                var pc = BitOperations.TrailingZeroCount(pending);
                var bit = 1UL << pc;
                pending &= ~bit;
                if ((visited & bit) != 0) continue;
                visited |= bit;
                Checkpoint(ref invocation);
                if (pc == terminalPc) continue;
                var instruction = code[pc];
                var following = bit << 1; // A non-terminal remains inside the scope.
                switch (instruction.Kind)
                {
                    case Utf8SliceInstructionKind.Literal:
                    case Utf8SliceInstructionKind.Dot:
                    case Utf8SliceInstructionKind.Set:
                    case Utf8SliceInstructionKind.CategorySet:
                        var hit = instruction.Kind switch
                        {
                            Utf8SliceInstructionKind.Literal => MatchesLiteral(scalar, instruction.A),
                            Utf8SliceInstructionKind.Dot => instruction.A != 0 || scalar.Value != '\n',
                            _ => MatchesClass(scalar, instruction, ref invocation),
                        };
                        if (hit)
                        {
                            if (at == acceptedEnd) return input.Length;
                            next |= following;
                        }
                        break;
                    case Utf8SliceInstructionKind.CaptureStart:
                    case Utf8SliceInstructionKind.CaptureEnd:
                    case Utf8SliceInstructionKind.RepeatExit:
                        pending |= following;
                        break;
                    case Utf8SliceInstructionKind.Jump:
                    case Utf8SliceInstructionKind.RepeatEnd:
                        if (instruction.A < firstPc || instruction.A > terminalPc) return input.Length;
                        pending |= 1UL << instruction.A;
                        break;
                    case Utf8SliceInstructionKind.Fork:
                    case Utf8SliceInstructionKind.RepeatGreedy:
                        if (instruction.A < firstPc || instruction.A > terminalPc ||
                            instruction.Kind == Utf8SliceInstructionKind.Fork && instruction.B != 0) return input.Length;
                        pending |= following | (1UL << instruction.A);
                        break;
                    case Utf8SliceInstructionKind.Anchor:
                        if (MatchesAnchor(input, at, (Utf8SliceAnchorKind)instruction.A, instruction.B != 0))
                            pending |= following;
                        break;
                    default: return input.Length;
                }
            }
            if (at == acceptedEnd) return acceptedEnd;
            if (next == 0) return input.Length;
            frontier = next;
            at += width;
        }
    }

    private static int ScanAsciiRun(ReadOnlySpan<byte> input, int literal, ReadOnlySpan<byte> mask,
        ref Utf8SliceInvocation invocation, bool negated = false)
    {
        var consumed = 0;
        while (consumed < input.Length)
        {
            // Admit a bounded input block and check its deadline before searching.
            Check(invocation.CheckInput(), ref invocation);
            var block = input.Slice(consumed, Math.Min(AsciiScanBlockSize, input.Length - consumed));
            if (literal >= 0)
            {
                // An exact ASCII starter cannot occur inside a wide scalar.
                var stop = negated ? block.IndexOf((byte)literal) : block.IndexOfAnyExcept((byte)literal);
                if (stop >= 0) return consumed + stop;
            }
            else if (block.Length >= 16 && PreparedByteSetState.CanScanAsciiMask)
            {
                var accepted = PreparedByteSetState.ScanAsciiMaskPrefix(block, mask, negated);
                if (accepted < block.Length) return consumed + accepted;
            }
            else
            {
                for (var index = 0; index < block.Length; index++)
                {
                    var value = block[index];
                    if (value >= 128 || ((mask[value >> 3] & (1 << (value & 7))) != 0) == negated)
                        return consumed + index;
                }
            }
            consumed += block.Length;
        }
        return consumed;
    }

    private int ScanWideRun(ReadOnlySpan<byte> input, ref int at, int limit, Utf8SliceInstruction atom,
        ReadOnlySpan<byte> mask, ref Utf8SliceInvocation invocation)
    {
        var predicate = _program.Scalar.CategorySetMembers[atom.D][0].Table.ScalarPredicate!;
        var negated = atom.B != 0;
        var consumed = 0;
        while (consumed < limit && at < input.Length)
        {
            if (input[at] < 128)
            {
                var length = Math.Min(input.Length - at, limit - consumed);
                var ascii = ScanAsciiRun(input.Slice(at, length), -1, mask, ref invocation, negated);
                at += ascii;
                consumed += ascii;
                if (ascii == length || input[at] < 128) break;
            }
            Checkpoint(ref invocation);
            if (Rune.DecodeFromUtf8(input[at..], out var scalar, out var width) != OperationStatus.Done ||
                predicate(scalar.Value) == negated) break;
            at += width;
            consumed++;
        }
        return consumed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryConsumeAtom(ReadOnlySpan<byte> suffix, Utf8SliceInstruction instruction,
        ref Utf8SliceInvocation invocation, out int width)
    {
        if (Rune.DecodeFromUtf8(suffix, out var scalar, out width) != OperationStatus.Done) return false;
        return instruction.Kind switch
        {
            Utf8SliceInstructionKind.Literal => MatchesLiteral(scalar, instruction.A),
            Utf8SliceInstructionKind.Dot => instruction.A != 0 || scalar.Value != '\n',
            _ => MatchesClass(scalar, instruction, ref invocation),
        };
    }

    private static bool MatchesAnchor(ReadOnlySpan<byte> input, int at, Utf8SliceAnchorKind kind, bool multiline)
        => kind switch
        {
            Utf8SliceAnchorKind.Beginning => at == 0 || multiline && input[at - 1] == '\n',
            Utf8SliceAnchorKind.VeryEnd => at == input.Length,
            Utf8SliceAnchorKind.End => at == input.Length || multiline && input[at] == '\n',
            _ => PosixGnuClasses.AtWordEdge(input, at, kind),
        };

    private bool MatchesLiteral(Rune scalar, int value)
        => scalar.Value == value || _program.Scalar.IgnoreCase &&
            Utf8SliceCaseEquivalences.ScalarsEquivalent(scalar, new Rune(value), _program.Scalar.CaseBehavior);

    private bool MatchesClass(Rune scalar, Utf8SliceInstruction instruction, ref Utf8SliceInvocation invocation)
    {
        var program = _program.Scalar;
        if (instruction.Kind == Utf8SliceInstructionKind.Set)
            return Utf8SliceScalarClasses.MatchesMask(scalar, program.SetMasks[instruction.A],
                instruction.C != 0, program.CaseBehavior) != (instruction.B != 0);

        var fold = (instruction.B & 2) != 0;
        var hit = Utf8SliceScalarClasses.MatchesMask(scalar, program.SetMasks[instruction.A], fold, program.CaseBehavior) ||
            Utf8SliceScalarClasses.MatchesMembers(scalar, instruction.C);
        if (!hit)
        {
            hit = Utf8SliceScalarClasses.MatchesTables(scalar, program.CategorySetMembers[instruction.D],
                fold, program.CaseBehavior, ref invocation, out var breach);
            Check(breach, ref invocation);
        }
        return hit != ((instruction.B & 1) != 0);
    }

    private void PushFrame(Frame frame, ref Utf8SliceInvocation invocation)
    {
        Check(invocation.Budget.TryNoteDepth(checked((uint)_frames.Count + 1)), ref invocation);
        Check(_frames.TryPush(frame, ref invocation), ref invocation);
    }

    private void SetState(scoped Span<int> state, int index, int value, ref Utf8SliceInvocation invocation)
    {
        ref var entry = ref state[index];
        if (_frames.Count != 0)
        {
            var previous = entry;
            if (previous == value) return;
            Check(_undo.TryPush(new(index, previous), ref invocation), ref invocation);
        }
        entry = value;
    }

    private bool Backtrack(scoped Span<int> state, ref int pc, ref int at, ref Utf8SliceInvocation invocation)
    {
        if (_frames.Count == 0) return false;
        var frame = _frames[_frames.Count - 1]; _frames.Pop();
        for (var iteration = 0; _undo.Count > frame.UndoCount; iteration++)
        {
            if ((iteration & 63) == 0) Checkpoint(ref invocation);
            var mutation = _undo[_undo.Count - 1]; _undo.Pop(); state[mutation.Index] = mutation.OldValue;
        }
        while (_trace.Count > frame.TraceCount)
        {
            Checkpoint(ref invocation);
            _trace.Pop(Math.Min(64, _trace.Count - frame.TraceCount));
        }
        pc = frame.Pc; at = frame.Position;
        return true;
    }

    internal readonly bool GetCapture(scoped ReadOnlySpan<int> state, int slot, ref Utf8SliceInvocation invocation, out int start, out int end)
    {
        var readsCaptures = _program.Scalar.ReadsCaptures;
        if (!_program.FirstAcceptanceIsLongest && !readsCaptures)
        {
            start = state[_openOffset + slot - 1]; end = state[_lastOffset + slot - 1];
            return start >= 0;
        }
        var tag = _program.CaptureTags[slot];
        if (_program.UseCaptureOffsets)
        {
            start = state[_openOffset + tag]; end = state[_lastOffset + tag];
            return start >= 0 && end >= 0;
        }
        var close = state[_lastOffset + tag];
        start = end = -1;
        if (close < 0) return false;
        var trace = readsCaptures ? _winnerTrace.WrittenItems : _trace.WrittenItems;
        var open = trace[close].Opening;
        // Tag zero encloses the entire winning trace, including when it is a
        // public root capture. Only repeated inner parents can make a group's
        // last occurrence absent from its parent's final occurrence.
        for (var parent = _program.Parents[tag]; parent > 0; parent = _program.Parents[parent])
        {
            Checkpoint(ref invocation);
            var parentClose = state[_lastOffset + parent];
            if (parentClose < 0 || trace[parentClose].Opening > open || parentClose < close) return false;
        }
        start = trace[open].Position; end = trace[close].Position;
        return true;
    }

    private void Reset(scoped Span<int> state, ref Utf8SliceInvocation invocation)
    {
        Clear(ref _frames, ref invocation); Clear(ref _undo, ref invocation);
        Clear(ref _trace, ref invocation);
        Clear(ref _winnerTrace, ref invocation);
        ResetChart(ref invocation);
        ResetState(state, ref invocation);
    }

    private static void ResetState(scoped Span<int> state, ref Utf8SliceInvocation invocation)
    {
        for (var offset = 0; offset < state.Length;)
        {
            Checkpoint(ref invocation);
            var count = Math.Min(2048, state.Length - offset);
            state.Slice(offset, count).Fill(-1); offset += count;
        }
    }

    private static void Clear<T>(ref Utf8InvocationStateBuffer<T> buffer, ref Utf8SliceInvocation invocation)
    {
        while (buffer.Count != 0)
        {
            Checkpoint(ref invocation);
            buffer.Pop(Math.Min(64, buffer.Count));
        }
    }

    internal void Release(ref Utf8SliceInvocation invocation)
    {
        _frames.Release(ref invocation); _undo.Release(ref invocation);
        _trace.Release(ref invocation);
        _winnerTrace.Release(ref invocation);
        ReleaseChart(ref invocation);
        invocation.Ledger.Release(_stateBytes);
        this = default;
    }

    internal static void Checkpoint(ref Utf8SliceInvocation invocation)
        => Check(invocation.CheckProgress(), ref invocation);

    internal static void Finish(ref Utf8SliceInvocation invocation)
    { invocation.Budget.ThrowIfCancellationRequested(); invocation.Budget.CheckDeadline(); }

    private static void Check(Utf8ExecutionLimitKind breach, ref Utf8SliceInvocation invocation)
    { if (breach != Utf8ExecutionLimitKind.None) throw invocation.Budget.CreateResourceFailure(); }
}
