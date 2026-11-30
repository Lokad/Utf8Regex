using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8OwnedReplacementInteropTests
{
    private static readonly string[] Texts = ["\u00e9", "a\u00e9b", "\u00e9b\u00e9b",
        "a\u00e9a\u00e9a", "\u00e9\u00e9", "\u00e9\u00e9a", "a\n\u00e9b", ""];

    [Theory]
    [MemberData(nameof(Utf8BmpGrammarPatternCatalog.Patterns), MemberType = typeof(Utf8BmpGrammarPatternCatalog))]
    public void TemplatesPreserveBmpGrammarAndEncodeStringBoundaries(string pattern, RegexOptions options)
    {
        var oracle = new Regex(pattern, options, TimeSpan.FromSeconds(30));
        var regex = new Utf8Regex(pattern, options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromSeconds(30)
        });
        using var source = new CancellationTokenSource();
        foreach (var text in Texts)
        foreach (var template in new[] { "", "Q", "$&", "<$1>|$2|$3", "$`|$&|$'|$_|$+", "$1$2$&",
            "\ud83d$1\ude00", "$&\ude00", "\ud83d$&", "$$${missing}" })
        {
            var expected = oracle.Replace(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(template)));
            var expectedBytes = Encoding.UTF8.GetBytes(expected);
            var input = Encoding.UTF8.GetBytes(text);
            Assert.Equal(expectedBytes, regex.Replace(input, Encoding.UTF8.GetBytes(template), source.Token));
            var destination = new byte[expectedBytes.Length + 3];
            Assert.Equal(OperationStatus.Done, regex.TryReplace(input, Encoding.UTF8.GetBytes(template), destination, out var written, source.Token));
            Assert.Equal(expectedBytes.Length, written);
            Assert.Equal(expectedBytes, destination.AsSpan(0, written).ToArray());
            if (expectedBytes.Length != 0)
            {
                var shortDestination = new byte[expectedBytes.Length - 1];
                Array.Fill(shortDestination, (byte)0xa5);
                Assert.Equal(OperationStatus.DestinationTooSmall,
                    regex.TryReplace(input, Encoding.UTF8.GetBytes(template), shortDestination, out written, source.Token));
                Assert.Equal(0, written);
                Assert.All(shortDestination, b => Assert.Equal((byte)0xa5, b));
            }
            var templateBytes = Encoding.UTF8.GetBytes(template);
            Assert.Equal(expectedBytes, regex.Replace(input, templateBytes, source.Token));
            Assert.Equal(OperationStatus.Done, regex.TryReplace(input, templateBytes, destination, out written, source.Token));
            Assert.Equal(expectedBytes.Length, written);
            Assert.Equal(expectedBytes, destination.AsSpan(0, written).ToArray());
        }
        AssertOwned(regex);
    }

    private static void AssertOwned(Utf8Regex regex)
    {
        Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null);
        Assert.True(ReferenceEquals(regex.Inspection.PreparedRegex.SemanticRegex.CaptureCatalog, regex.Inspection.PreparedRegex.ScalarProgram!.CaptureCatalog));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StringLiteralsEncodeIndependentlyAcrossNativeMatchesAndOriginalGaps(bool rtl)
    {
        var options = RegexOptions.CultureInvariant | (rtl ? RegexOptions.RightToLeft : RegexOptions.None);
        foreach (var pattern in new[] { "a", "(a)", "(?<x>a)", "a|b" })
        foreach (var text in new[] { "a\U0001f600a", "aa", "ba" })
        foreach (var template in new[] { "\ud83d", "\ude00", "\ud83d$&\ude00" })
        {
            var oracle = new Regex(pattern, options);
            var regex = new Utf8Regex(pattern, options: options);
            var input = Encoding.UTF8.GetBytes(text);
            var expected = oracle.Replace(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(template)));
            Assert.Equal(Encoding.UTF8.GetBytes(expected), regex.Replace(input, Encoding.UTF8.GetBytes(template)));
            AssertOwned(regex);
        }
    }

    [Fact]
    public void ReversePiecesPreserveCompleteScalars()
    {
        var writer = Utf8SliceByteOutputBuffer.Create(new Utf8SliceInvocation(Utf8ExecutionLimits.Unlimited, Regex.InfiniteMatchTimeout, CancellationToken.None));
        try
        {
            writer.Append("\U0001f600"u8);
            writer.MarkPiece();
            writer.Append("\u00e9"u8);
            writer.MarkPiece();
            writer.ReversePieces();
            Assert.Equal("é😀"u8.ToArray(), writer.ToArray());
        }
        finally { writer.Release(); }
        Assert.Equal(0UL, writer.Invocation.Ledger.ReservedBytes);
    }

    [Fact]
    public void DestinationCopyRetainsItsByteBufferAndChecksCancellationBetweenBlocks()
    {
        using var source = new CancellationTokenSource();
        var writer = Utf8SliceByteOutputBuffer.Create(new Utf8SliceInvocation(Utf8ExecutionLimits.Unlimited, Regex.InfiniteMatchTimeout, source.Token));
        var destination = new byte[300000];
        Array.Fill(destination, (byte)0xa5);
        var written = -1;
        try
        {
            writer.Append(Encoding.UTF8.GetBytes(new string('x', destination.Length)));
            var held = writer.Invocation.Ledger.ReservedBytes;
            var entered = false;
            // Cancel only after destination copying has begun, not during the
            // preceding validation; this does not pin an implementation trip count.
            writer.Invocation.CheckpointHook = _ =>
            {
                if (destination[0] != (byte)'x') return;
                entered = true;
                source.Cancel();
            };
            var exception = Assert.Throws<OperationCanceledException>(() => writer.CopyUtf8(destination, out written));
            Assert.True(entered);
            Assert.Equal(source.Token, exception.CancellationToken);
            Assert.Equal(0, written);
            Assert.Equal(held, writer.Invocation.Ledger.ReservedBytes);
            var copied = destination.AsSpan().IndexOf((byte)0xa5);
            Assert.InRange(copied, 4096, destination.Length - 1);
            Assert.Equal(0, copied % 4096);
            Assert.True(destination.AsSpan(0, copied).IndexOfAnyExcept((byte)'x') < 0);
            Assert.True(destination.AsSpan(copied).IndexOfAnyExcept((byte)0xa5) < 0);
        }
        finally { writer.Release(); }
        Assert.Equal(0UL, writer.Invocation.Ledger.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeTemplateOutputCanBeCanceledAfterShortMatchingHasFinished(bool destinationOutput)
    {
        foreach (var compiled in new[] { false, true })
        foreach (var rtl in new[] { false, true })
        {
            var options = RegexOptions.CultureInvariant | (compiled ? RegexOptions.Compiled : RegexOptions.None) |
                (rtl ? RegexOptions.RightToLeft : RegexOptions.None);
            var regex = new Utf8Regex("(.)", options: options);
            var input = "\U0001f600x"u8.ToArray();
            var templateBytes = new byte[500000];
            Array.Fill(templateBytes, (byte)'Q');
            var destination = new byte[1500000];
            Array.Fill(destination, (byte)0xa5);
            using var source = new CancellationTokenSource();
            var entered = false;
            var session = Utf8SearchDiagnosticsSession.Start(steps => { entered = true; source.Cancel(); });
            try
            {
                var exception = Assert.Throws<OperationCanceledException>(() =>
                {
                    if (destinationOutput)
                        _ = regex.TryReplace(input, templateBytes, destination, out _, source.Token);
                    else
                        _ = regex.Replace(input, templateBytes, source.Token);
                });
                Assert.True(entered);
                Assert.Equal(source.Token, exception.CancellationToken);
            }
            finally { session.Complete(); }
            if (destinationOutput)
            {
                var copied = destination.AsSpan().IndexOf((byte)0xa5);
                Assert.InRange(copied, 4096, templateBytes.Length - 1);
                Assert.Equal(0, copied % 4096);
                Assert.True(destination.AsSpan(0, copied).IndexOfAnyExcept((byte)'Q') < 0);
                Assert.True(destination.AsSpan(copied).IndexOfAnyExcept((byte)0xa5) < 0);
            }
            Assert.Equal("QQ", Encoding.UTF8.GetString(regex.Replace(input, "Q"u8)));
            AssertOwned(regex);
        }
    }

}
