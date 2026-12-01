using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8CancellationTests
{
    private static readonly byte[] s_input = Encoding.UTF8.GetBytes("cat horse cat");

    private static CancellationToken CanceledToken()
    {
        var source = new CancellationTokenSource();
        source.Cancel();
        return source.Token;
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeIsMatch()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.IsMatch(s_input, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeCount()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.Count(s_input, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ControlledExpandedRepeatObservesMidCountInterruption(bool expire)
    {
        using var token = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        using var regex = new Utf8Regex("[ab]{6}", policy: new()
        {
            MatchTimeout = expire ? TimeSpan.FromMilliseconds(100) : Regex.InfiniteMatchTimeout,
        });
        var input = Encoding.UTF8.GetBytes("é" + new string('a', 8192));
        var caller = expire ? CancellationToken.None : token.Token;
        Assert.Equal(8192 / 6, regex.Count(input, caller));
        var reached = false;
        using var observation = Utf8SearchDiagnosticsSession.Start(_ =>
        {
            reached = true;
            if (expire) ticks = 200;
            else token.Cancel();
        });
        if (expire) Assert.Throws<RegexMatchTimeoutException>(() => regex.Count(input, caller));
        else Assert.Equal(caller, Assert.Throws<OperationCanceledException>(() => regex.Count(input, caller)).CancellationToken);
        Assert.True(reached);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeMatch()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.Match(s_input, cancellationToken: token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeMatchFromOffset()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.Match(s_input, 4, [], token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeMatchDetailed()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => Utf8MatchSequence.First(regex.CreateMatchCursor(s_input, cancellationToken: token)));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeMatchDetailedFromOffset()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => Utf8MatchSequence.First(regex.CreateMatchCursor(s_input, 4, token)));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeEnumerateMatches()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.EnumerateMatches(s_input, cancellationToken: token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeEnumerateMatchesFromOffset()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.EnumerateMatches(s_input, 4, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeEnumerateSplits()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.EnumerateSplits(s_input, cancellationToken: token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeEnumerateSplitsWithCount()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.EnumerateSplits(s_input, 2, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeReplace()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var exception = Assert.Throws<OperationCanceledException>(() => regex.Replace(s_input, "pet"u8, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void PreCanceledTokenThrowsBeforeTryReplace()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CanceledToken();
        var destination = new byte[64];
        var exception = Assert.Throws<OperationCanceledException>(() => regex.TryReplace(s_input, "pet"u8, destination, out _, token));
        Assert.Equal(token, exception.CancellationToken);
    }

    [Fact]
    public void UncanceledTokenMatchesTokenlessResults()
    {
        var regex = new Utf8Regex("cat|horse");
        var token = CancellationToken.None;
        Assert.Equal(regex.IsMatch(s_input), regex.IsMatch(s_input, token));
        Assert.Equal(regex.Count(s_input), regex.Count(s_input, token));
        Assert.Equal((regex.Match(s_input).StartOffsetInBytes, (regex.Match(s_input).EndOffsetInBytes - regex.Match(s_input).StartOffsetInBytes)), (regex.Match(s_input, cancellationToken: token).StartOffsetInBytes, (regex.Match(s_input, cancellationToken: token).EndOffsetInBytes - regex.Match(s_input, cancellationToken: token).StartOffsetInBytes)));
        Assert.Equal(Encoding.UTF8.GetString(regex.Replace(s_input, "pet"u8)), Encoding.UTF8.GetString(regex.Replace(s_input, "pet"u8, token)));
    }

}
