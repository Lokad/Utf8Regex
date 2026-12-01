using System.Buffers;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Replacement;

namespace Lokad.Utf8Regex.Tests;

// The exact working pool is shared across operation families. Preserve this
// warmed allocation interval outside concurrent borrowers, with its original cap.
[Collection(Utf8RuntimeAllocationCollection.Name)]
public sealed class ReplacementInfrastructureTests
{
    [Fact]
    public void TryReplaceIsTransactionalForSmallExactAndOversizedDestinations()
    {
        var regex = new Utf8Regex("foo");
        var tooSmall = Enumerable.Repeat((byte)0xCC, 7).ToArray();

        var status = regex.TryReplace("foofoo"u8, "long"u8, tooSmall, out var bytesWritten);

        Assert.Equal(OperationStatus.DestinationTooSmall, status);
        Assert.Equal(0, bytesWritten);
        Assert.All(tooSmall, static value => Assert.Equal(0xCC, value));

        Span<byte> exact = stackalloc byte[8];
        status = regex.TryReplace("foofoo"u8, "long"u8, exact, out bytesWritten);
        Assert.Equal(OperationStatus.Done, status);
        Assert.Equal(8, bytesWritten);
        Assert.True(exact.SequenceEqual("longlong"u8));

        Span<byte> oversized = stackalloc byte[12];
        oversized.Fill(0xCC);
        status = regex.TryReplace("foofoo"u8, "x"u8, oversized, out bytesWritten);
        Assert.Equal(OperationStatus.Done, status);
        Assert.Equal(2, bytesWritten);
        Assert.True(oversized[..2].SequenceEqual("xx"u8));
        Assert.All(oversized[2..].ToArray(), static value => Assert.Equal(0xCC, value));
    }

    [Fact]
    public void DestinationReplacementHasBoundedWarmedAllocationIndependentOfMatchCount()
    {
        var regex = new Utf8Regex("foo");
        var input = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("foo-", 128)));
        var destination = new byte[input.Length];
        _ = regex.TryReplace(input, "bar"u8, destination, out _);

        var allSucceeded = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var status = regex.TryReplace(input, "bar"u8, destination, out var written);
            allSucceeded &= status == OperationStatus.Done && written == input.Length;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allSucceeded);
        Assert.InRange(allocated, 0, 128 * 100);
    }

    [Fact]
    public void RangeLedgerReturnsItsBufferWhenSizingThrowsAfterGrowth()
    {
        Assert.Throws<InvalidOperationException>(GrowLedgerAndThrow);
        var followup = new Utf8Regex("a").Replace("aaaa"u8, "b"u8);
        Assert.True(followup.AsSpan().SequenceEqual("bbbb"u8));
    }

    [Fact]
    public void CheckedOutputLengthRejectsOverflow()
    {
        var length = new Utf8ReplacementOutputLength(int.MaxValue);
        Assert.Throws<OverflowException>(() => length.ReplaceRange(0, 1));
    }

    [Fact]
    public void ReplacementPlanCacheIsBoundedUnderCallerControlledChurn()
    {
        var regex = new Utf8Regex("foo");
        for (var i = 0; i < 100; i++)
        {
            _ = regex.Replace("foo"u8, System.Text.Encoding.UTF8.GetBytes($"replacement-{i}-$&"));
        }

        Assert.InRange(regex.Inspection.DebugReplacementCacheEntryCount, 1, Utf8Regex.ReplacementCacheCapacity);
    }

    private static void GrowLedgerAndThrow()
    {
        var invocation = new Utf8SliceInvocation(Utf8ExecutionLimits.Unlimited,
            System.Text.RegularExpressions.Regex.InfiniteMatchTimeout, CancellationToken.None);
        var ledger = new Utf8ReplacementRangeLedger();
        try
        {
            for (var i = 0; i < 24; i++)
            {
                ledger.Add(new Utf8ReplacementRange(i, 1), new Utf8InvocationBufferControl(ref invocation));
            }

            throw new InvalidOperationException("injected");
        }
        finally
        {
            ledger.Dispose(new Utf8InvocationBufferControl(ref invocation));
        }
    }
}
