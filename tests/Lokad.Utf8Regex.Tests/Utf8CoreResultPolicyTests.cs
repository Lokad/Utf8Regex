using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Input;
using static Lokad.Utf8Regex.Tests.Utf8CoreOperationTests;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8CoreResultPolicyTests
{
    [Fact]
    public void ByteBoundedTimeoutDoesNotDecodeTheSubjectForDiagnostics()
    {
        var input = Enumerable.Repeat((byte)'x', 200_000).ToArray();
        var regex = new Utf8Regex("z", options: RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromMilliseconds(1),
            ResourcePolicy = new()
            {
                MaxResultBytes = 1
            }
        });
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks++ * 1000);
        var error = Assert.Throws<RegexMatchTimeoutException>(() => regex.Count(input));
        Assert.Empty(error.Input);
        Assert.Equal("z", error.Pattern);
        Assert.Equal(TimeSpan.FromMilliseconds(1), error.MatchTimeout);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("capture")]
    [InlineData("matches")]
    [InlineData("split")]
    [InlineData("replace")]
    public void ByteLimitsOmitTimeoutInputAcrossFailureOwners(string operation)
    {
        var input = Enumerable.Repeat((byte)'x', 200_000).ToArray();
        foreach (var kind in new[] { 0, 1, 2 })
        {
            var policy = new Utf8ResourcePolicy
            {
                MaxWorkingBytes = kind != 1 ? 1_048_576ul : null,
                MaxResultBytes = kind != 0 ? 1_048_576ul : null
            };
            var regex = new Utf8Regex("z", options: RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
            {
                MatchTimeout = TimeSpan.FromMilliseconds(1),
                ResourcePolicy = policy
            });
            long ticks = 0;
            using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks++ * 1000);
            var error = Assert.Throws<RegexMatchTimeoutException>(() => Run(regex, operation, input, default));
            Assert.Empty(error.Input);
            Assert.Equal("z", error.Pattern);
            Assert.Equal(TimeSpan.FromMilliseconds(1), error.MatchTimeout);
        }
    }

    [Fact]
    public void DepthLimitedTimeoutOmitsTheSubject()
    {
        var regex = new Utf8Regex("z", options: RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromMilliseconds(1),
            ResourcePolicy = new()
            {
                MaxDepth = 4096
            }
        });
        var input = "xxxxxxxx"u8.ToArray();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks++ * 1000);
        var error = Assert.Throws<RegexMatchTimeoutException>(() => regex.Count(input));
        Assert.Empty(error.Input);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpanAndMemoryCursorsOmitInputAfterAnInterveningWait(bool finite)
    {
        var regex = new Utf8Regex(".", options: RegexOptions.CultureInvariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromMilliseconds(200),
            ResourcePolicy = new()
            {
                MaxWorkingBytes = finite ? 1_048_576UL : null,
                MaxResultBytes = finite ? 1_048_576UL : null
            }
        });
        var input = new byte[4 * 1_048_576];
        input.AsSpan().Fill((byte)'a');
        "😀"u8.CopyTo(input);
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        var cursor = regex.EnumerateMatches(input);
        Assert.True(cursor.MoveNext());
        var retained = cursor.Current;
        var alias = cursor;
        ticks = 250;
        try { _ = cursor.MoveNext(); Assert.Fail("Cursor deadline must expire."); }
        catch (RegexMatchTimeoutException error) { Assert.Empty(error.Input); Assert.Equal(".", error.Pattern); }
        try { _ = alias.MoveNext(); Assert.Fail("A copy must keep the same deadline."); }
        catch (RegexMatchTimeoutException error) { Assert.Empty(error.Input); }
        Assert.Equal((0, 4), (retained.StartOffsetInBytes, (retained.EndOffsetInBytes - retained.StartOffsetInBytes)));
        Assert.Equal("😀"u8.ToArray(), input[..4]);

        ticks = 0;
        var split = regex.EnumerateSplits(input);
        ticks = 250;
        try { _ = split.MoveNext(); Assert.Fail("Split deadline must expire."); }
        catch (RegexMatchTimeoutException error) { Assert.Empty(error.Input); Assert.Equal(".", error.Pattern); }

        ticks = 0;
        using var memory = regex.CreateMatchCursor(input);
        Assert.True(memory.MoveNext(out _));
        ticks = 250;
        var timeout = Assert.Throws<RegexMatchTimeoutException>(() => memory.MoveNext(out _));
        Assert.Empty(timeout.Input);
        Assert.Equal(".", timeout.Pattern);
        Assert.Equal(TimeSpan.FromMilliseconds(200), timeout.MatchTimeout);
    }

    private static Utf8Regex Create(string pattern, ulong result, RegexOptions options = RegexOptions.CultureInvariant,
TimeSpan? timeout = null) => new(pattern, options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = timeout ?? Regex.InfiniteMatchTimeout,
            ResourcePolicy = new Utf8ResourcePolicy
            {
                MaxResultBytes = result
            }
        });

    [Theory]
    [MemberData(nameof(OperationModes), MemberType = typeof(Utf8CoreOperationTests))]
    public void EveryAcceptedOperationPreservesResultsAndEnforcesItsDeclaredCapacityScope(string operation, bool compiled, bool live)
    {
        var options = RegexOptions.CultureInvariant | (compiled ? RegexOptions.Compiled : 0);
        using var source = new CancellationTokenSource();
        var token = live ? source.Token : default;
        var input = Encoding.UTF8.GetBytes("é😀 ab😀 ab");
        const string pattern = "😀|(?<x>ab)";
        var expected = Run(new Utf8Regex(pattern, options: options), operation, input, token);
        Assert.Equal(expected, Run(Create(pattern, 1000000, options), operation, input, token));
        Assert.Equal(expected, Run(Create(pattern, ulong.MaxValue, options), operation, input, token));
        if (operation is "is" or "count" or "match" or "slot-match" or "matches" or "matches-offset" or "split" or "split-count")
            Assert.Equal(expected, Run(Create(pattern, 1, options), operation, input, token));
        else AssertResultFailure(() => Run(Create(pattern, 1, options), operation, input, token), 1);
        source.Cancel();
        var canceled = Assert.Throws<OperationCanceledException>(() => Run(Create(pattern, 1, options), operation, input, source.Token));
        Assert.Equal(source.Token, canceled.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(OperationModes), MemberType = typeof(Utf8CoreOperationTests))]
    public void ExactAndOneUnderCapacityAndAllSmallCapsHaveDefinedOutcomes(string operation, bool compiled, bool live)
    {
        var options = RegexOptions.CultureInvariant | (compiled ? RegexOptions.Compiled : 0);
        using var source = new CancellationTokenSource();
        var token = live ? source.Token : default;
        var input = Encoding.UTF8.GetBytes("éab ab");
        var expected = Run(Create("ab", 1000000, options), operation, input, token);
        ulong first = 1, last = 1000000;
        while (first < last)
        {
            var cap = first + (last - first) / 2;
            try { Assert.Equal(expected, Run(Create("ab", cap, options), operation, input, token)); last = cap; }
            catch (Utf8ResourceLimitExceededException error) { CheckResultFailure(error, cap); first = cap + 1; }
        }
        Assert.Equal(expected, Run(Create("ab", first, options), operation, input, token));
        if (first > 1) AssertResultFailure(() => Run(Create("ab", first - 1, options), operation, input, token), first - 1);
        for (ulong cap = 1; cap <= 64; cap++)
        {
            if (cap >= first) Assert.Equal(expected, Run(Create("ab", cap, options), operation, input, token));
            else AssertResultFailure(() => Run(Create("ab", cap, options), operation, input, token), cap);
        }
    }

    [Theory]
    [InlineData("^abc", "abc")]
    [InlineData("abc$", "xxabc")]
    [InlineData("[0-9]{4}-[0-9]{2}-[0-9]{2}", "2026-10-11")]
    [InlineData("(?:get|set)[A-Z][A-Za-z0-9_]*", "getAlpha setBeta")]
    public void NativeEligibleMaterializingOperationsDoNotBypassThePolicy(string pattern, string text)
    {
        var input = Encoding.UTF8.GetBytes(text);
        foreach (var options in new[] { RegexOptions.CultureInvariant, RegexOptions.CultureInvariant | RegexOptions.Compiled })
        foreach (var operation in new[] { "capture", "replace", "destination" })
        {
            Assert.Equal(Run(new Utf8Regex(pattern, options: options), operation, input, default),
                Run(Create(pattern, 1000000, options), operation, input, default));
            AssertResultFailure(() => Run(Create(pattern, 1, options), operation, input, default), 1);
        }
    }

    [Theory]
    [InlineData("(?<x>😀)+\\k<x>", false)]
    [InlineData("(?<x>😀)+\\k<x>", true)]
    [InlineData("(?'x'a)+(?'-x'b)+", false)]
    [InlineData("(?=(.))", false)]
    [InlineData("", false)]
    [InlineData("", true)]
    public void HistoryRollbackScalarBoundariesAndRtlOutputTablesKeepTheirSemantics(string pattern, bool rtl)
    {
        var options = RegexOptions.CultureInvariant | (rtl ? RegexOptions.RightToLeft : 0);
        var input = Encoding.UTF8.GetBytes("é😀😀 aaabb 😀");
        foreach (var operation in new[] { "capture", "capture-offset", "matches", "split", "replace" })
            Assert.Equal(Run(new Utf8Regex(pattern, options: options), operation, input, default),
                Run(Create(pattern, 1000000, options), operation, input, default));
        var dot = Create(".", 1, options);
        Assert.Equal(4, (dot.Match("😀"u8).EndOffsetInBytes - dot.Match("😀"u8).StartOffsetInBytes));
    }

    [Fact]
    public void NonBacktrackingResultHistoriesAreAdmittedAndPreserveLastCaptureSemantics()
    {
        var input = Encoding.UTF8.GetBytes("é😀中");
        var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        var regex = Create("(?<x>.)+", 1000000, options);
        var context = Utf8MatchSequence.First(regex.CreateMatchCursor(input));
        Assert.Equal(1, context.GetCaptures(regex.GroupNumberFromUtf8Name("x"u8)).Length);
        Assert.Equal("中", System.Text.Encoding.UTF8.GetString(context.GetGroupMemory(regex.GroupNumberFromUtf8Name("x"u8)).Span));
        AssertResultFailure(() => Utf8MatchSequence.First(Create("(?<x>.)+", 1, options).CreateMatchCursor(input)), 1);
    }

    [Fact]
    public void ResultHistoryFailureReturnsNoPublicationAndReleasesWorkingState()
    {
        var program = Create("(?<x>a)+", 1000000).Inspection.PreparedRegex.ScalarProgram!;
        var invocation = new Utf8SliceInvocation(new(0, 0, 1), Regex.InfiniteMatchTimeout, default);
        Assert.True(invocation.Ledger.TryReserve(7));
        var slots = Utf8SliceRunner.RentSlots(program.GroupCount, ref invocation);
        var borrowed = invocation.Ledger.ReservedBytes;
        var workspace = new Utf8SliceRunner.AttemptWorkspace();
        var results = new Utf8InvocationResultLedger();
        var input = "aaaa"u8.ToArray();
        try
        {
            var outcome = Utf8SliceRunner.TryFindFirst(program, input, 0, slots.Starts, slots.Ends, true,
                ref workspace, ref invocation);
            Assert.True(outcome.Found);
            var held = invocation.Ledger.ReservedBytes;
            Assert.Throws<InvalidOperationException>(() => workspace.Stacks.SnapshotHistory(input,
                program.GroupNumbers, outcome.StartByte, outcome.EndByte, ref results, ref invocation));
            Assert.Equal(Utf8ExecutionLimitKind.ResultBytes, invocation.Budget.LimitBreach);
            Assert.Equal(held, invocation.Ledger.ReservedBytes);
        }
        finally
        {
            results.Release(ref invocation);
            workspace.Release(ref invocation);
            Assert.Equal(borrowed, invocation.Ledger.ReservedBytes);
            Utf8SliceRunner.ReleaseSlots(slots, ref invocation);
        }
        Assert.Equal(7UL, invocation.Ledger.ReservedBytes);
    }

    [Fact]
    public void ResultTrafficIsSharedAcrossInvocationCopiesAndNeverRefundedByRelease()
    {
        var program = new Utf8Regex("(?<x>a)+").Inspection.AvailableOwnedSliceProgram!;
        var probe = new Utf8SliceInvocation(new(0, 0, ulong.MaxValue), Regex.InfiniteMatchTimeout, default);
        var first = Collect(ref probe);
        var bytes = probe.Budget.ResultBytes;
        Assert.True(bytes > 0);
        var invocation = new Utf8SliceInvocation(new(0, 0, bytes), Regex.InfiniteMatchTimeout, default);
        var retained = Collect(ref invocation);
        var alias = invocation;
        Assert.Equal(bytes, alias.Budget.ResultBytes);
        Assert.Throws<InvalidOperationException>(() => Collect(ref alias));
        Assert.Equal(Utf8ExecutionLimitKind.ResultBytes, alias.Budget.LimitBreach);
        Assert.Equal(alias.Budget.ResultBytes, invocation.Budget.ResultBytes);
        Assert.Equal(0UL, invocation.Ledger.ReservedBytes);
        Assert.Equal(Utf8SliceHistoryAdmissionTests.CaptureEdges(first, 1), Utf8SliceHistoryAdmissionTests.CaptureEdges(retained, 1));

        Utf8RangeMatch Collect(ref Utf8SliceInvocation state)
        {
            var slots = Utf8SliceRunner.RentSlots(program.GroupCount, ref state);
            var workspace = new Utf8SliceRunner.AttemptWorkspace();
            var results = new Utf8InvocationResultLedger();
            var input = "aa"u8.ToArray();
            try
            {
                var outcome = Utf8SliceRunner.TryFindFirst(program, input, 0, slots.Starts, slots.Ends, true,
                    ref workspace, ref state);
                Assert.True(outcome.Found);
                return workspace.Stacks.SnapshotHistory(input, program.GroupNumbers, outcome.StartByte, outcome.EndByte,
                    ref results, ref state);
            }
            finally
            {
                results.Release(ref state);
                workspace.Release(ref state);
                Utf8SliceRunner.ReleaseSlots(slots, ref state);
            }
        }
    }

    [Fact]
    public void CopiedPublicByteRangesAndSplitViewsNeedNoResultPayloadCapacity()
    {
        var input = Encoding.UTF8.GetBytes("é😀 ab ab");
        var regex = Create("ab", 1);
        var cursor = regex.EnumerateMatches(input);
        var copy = cursor;
        Assert.True(cursor.MoveNext());
        var retained = cursor.Current;
        Assert.True(copy.MoveNext());
        Assert.Equal(retained.StartOffsetInBytes, copy.Current.StartOffsetInBytes);
        Assert.True(cursor.MoveNext());
        Assert.False(cursor.MoveNext());
        Assert.True(copy.MoveNext());
        Assert.False(copy.MoveNext());
        Assert.Equal("ab", Encoding.UTF8.GetString(input.AsSpan(retained.StartOffsetInBytes, (retained.EndOffsetInBytes - retained.StartOffsetInBytes))));
        var splits = regex.EnumerateSplits(input);
        Assert.True(splits.MoveNext());
        var view = splits.Current;
        while (splits.MoveNext()) { }
        Assert.Equal("é😀 ", Encoding.UTF8.GetString(view.GetValueBytes()));
    }

    [Fact]
    public void LargeOutputGrowthIsDeniedBeforeAcquisition()
    {
        var bytes = new byte[1000000];
        var invocation = new Utf8SliceInvocation(new(0, 0, 512), Regex.InfiniteMatchTimeout, default);
        Assert.True(invocation.Ledger.TryReserve(7));
        var output = Utf8SliceByteOutputBuffer.Create(invocation);
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                output.Append(bytes);
                Assert.Fail("Output growth must deny before acquiring a large buffer.");
            }
            catch (InvalidOperationException) { Assert.Equal(Utf8ExecutionLimitKind.ResultBytes, invocation.Budget.LimitBreach); }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 16384, $"Denied output allocated {allocated} bytes.");
        }
        finally { output.Release(); }
        Assert.Equal(7UL, invocation.Ledger.ReservedBytes);
        Assert.True(invocation.Budget.ResultBytes > 512);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAndDeadlinePrecedeResultDenial(bool deadline)
    {
        using var clock = Utf8DeadlineTestClock.Start();
        using var source = new CancellationTokenSource();
        var invocation = new Utf8SliceInvocation(new(0, 0, 1), deadline ? TimeSpan.FromMilliseconds(200) : Regex.InfiniteMatchTimeout, source.Token);
        if (deadline) clock.Advance(250); else source.Cancel();
        try { invocation.Budget.TryChargeResultBytes(2); Assert.Fail("Interruption must precede result admission."); }
        catch (Utf8ExecutionDeadlineExpiredException) { Assert.True(deadline); }
        catch (OperationCanceledException error) { Assert.False(deadline); Assert.Equal(source.Token, error.CancellationToken); }
        Assert.Equal(Utf8ExecutionLimitKind.None, invocation.Budget.LimitBreach);
        var canceled = Assert.Throws<OperationCanceledException>(() =>
        {
            using var already = new CancellationTokenSource(); already.Cancel();
            Encoding.UTF8.GetString(Create("ab", 1).Replace("ab"u8, "Z"u8, already.Token));
        });
        Assert.True(canceled.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public void RetainedResultsStandaloneGettersAndDestinationSizingKeepTheirScope()
    {
        var input = "é😀ab"u8.ToArray();
        var regex = Create("ab", 1000000);
        var context = Utf8MatchSequence.First(regex.CreateMatchCursor(input));
        AssertResultFailure(() => Encoding.UTF8.GetString(Create("ab", 1).Replace(input, "Z"u8)), 1);
        Assert.Equal("ab", System.Text.Encoding.UTF8.GetString(context.GetValueMemory().Span));
        var destination = new byte[] { 0x7f };
        Assert.Equal(OperationStatus.DestinationTooSmall, regex.TryReplace(input, "longer"u8, destination, out var written));
        Assert.Equal(0, written);
        Assert.Equal(new byte[] { 0x7f }, destination);
        Assert.Equal(5, (int)Utf8ResourceLimitKind.ExecutionResultBytes);
    }

    private static void AssertResultFailure(Action action, ulong cap) => CheckResultFailure(Assert.Throws<Utf8ResourceLimitExceededException>(action), cap);
    private static void CheckResultFailure(Utf8ResourceLimitExceededException error, ulong cap)
    {
        Assert.Equal(Utf8ResourceLimitKind.ExecutionResultBytes, error.ResourceKind);
        Assert.Equal(cap, error.Limit);
        Assert.True(error.Requested > cap || cap == ulong.MaxValue && error.Requested == cap);
    }
}
