using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using static Lokad.Utf8Regex.Posix.PosixCompileOptions;

namespace Lokad.Utf8Regex.Posix.Tests;

public sealed class PosixGnuRunTests
{
    private static readonly Utf8RegexPolicy SmallWorkspace = new()
    {
        ResourcePolicy = new() { MaxDepth = 1, MaxWorkingBytes = 256, MaxResultBytes = 1 }
    };

    [Theory]
    [InlineData(@"\w+", "a𐐀éⅠ١_")]
    [InlineData(@"\W+", "!\n²😀")]
    [InlineData(@"\s+", " \t\u2003\n")]
    [InlineData(@"\S+", "é𐐀\u00a0!")]
    [InlineData(@"\b\w+\b", "éⅠ١_𐐀")]
    [InlineData(@"^\w*$", "aK_𐐀")]
    [InlineData(@"\<([[:alnum:]_]+)\>", "aK_")]
    [InlineData(@"\<\(\w\+\)\>", "aK_", GnuBasic)]
    [InlineData(@"[[:space:]]\+", "\r\u3000", GnuBasic)]
    public void LongRunsStayWithinFixedWorkspace(string pattern, string unit, PosixCompileOptions dialect = GnuExtended)
    {
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(unit, 8192)));
        using var regex = new Utf8PosixRegex(pattern, dialect | IgnoreCase | Newline, SmallWorkspace);
        var slots = new Utf8CaptureRange[regex.GroupCount + 1];
        var whole = new Utf8CaptureRange(0, input.Length);
        Assert.True(regex.IsMatch(input));
        Assert.Equal(1, regex.Count(input));
        Assert.Equal(whole, regex.Match(input, captures: slots));
        Assert.All(slots, slot => Assert.Equal(whole, slot));
        using var cursor = regex.CreateMatchCursor(input);
        Assert.True(cursor.MoveNext(out var match, slots));
        Assert.Equal(whole, match);
        Assert.All(slots, slot => Assert.Equal(whole, slot));
        Assert.False(cursor.MoveNext(out _));
    }

    [Fact]
    public void RequiredSeparatorsKeepLongCapturedWordsInFixedSpace()
    {
        using var regex = new Utf8PosixRegex(@"\<(\w+)\s+(\w+)\>", GnuExtended, SmallWorkspace);
        var input = Encoding.UTF8.GetBytes(new string('é', 4096) + "\u2003" + new string('b', 8192));
        var groups = new Utf8CaptureRange[3];
        Assert.Equal(new Utf8CaptureRange(0, input.Length), regex.Match(input, captures: groups));
        Assert.Equal(new Utf8CaptureRange(0, 8192), groups[1]);
        Assert.Equal(new Utf8CaptureRange(8195, input.Length), groups[2]);
    }

    [Theory]
    [InlineData(@"\w+", '!', "é", "a", "!")]
    [InlineData(@"\W+", 'k', "😀", "!", "k")]
    [InlineData(@"\s+", '!', "\u2003", "\t", "!")]
    [InlineData(@"\S+", ' ', "é", "k", " ")]
    public void AsciiScansResumeAtWideLeadsAndRespectScalarBounds(string pattern, char miss, string wide, string ascii, string stop)
    {
        foreach (var size in new[] { 15, 16, 63, 64, 65, 128 })
        {
            var prefix = new string(miss, 1024 + size);
            var run = wide + new string(ascii[0], size) + wide;
            var input = Encoding.UTF8.GetBytes(prefix + run + stop);
            using var regex = new Utf8PosixRegex(pattern, GnuExtended, SmallWorkspace);
            var end = prefix.Length + Encoding.UTF8.GetByteCount(run);
            Assert.Equal(new Utf8CaptureRange(prefix.Length, end), regex.Match(input));
            using var bounded = new Utf8PosixRegex(pattern[..2] + "{1," + (size + 1) + "}", GnuExtended, SmallWorkspace);
            Assert.Equal(new Utf8CaptureRange(prefix.Length, end - Encoding.UTF8.GetByteCount(wide)), bounded.Match(input));
        }
    }

    [Theory]
    [InlineData(@"\b(\w+)\b")]
    [InlineData(@"(\w+)\B")]
    [InlineData(@"(\W+)\<")]
    [InlineData(@"(\S+)\>")]
    [InlineData(@"([a-z]+)\B")]
    [InlineData(@"(\w{1,3})\b")]
    [InlineData(@"(\w+)(\s+)")]
    [InlineData(@"\<(\w+)\s+(\w+)\>")]
    [InlineData(@"(\s+)\S+(\s+)$")]
    [InlineData(@"(\w+)\W+(\w+)\B")]
    [InlineData(@"([[:alnum:]]+)\b")]
    [InlineData(@"([[:alnum:]!]+)\b")]
    [InlineData(@"(\s+)$")]
    [InlineData(@"(\w+)\B\w")]
    [InlineData(@"(\w+)(\S+)")]
    [InlineData(@"(\w*)\b")]
    [InlineData(@"(\W*)\B")]
    [InlineData(@"\b(\w+)|\B(\W+)")]
    public void RunSelectionAndRewindAgreeWithGeneralExecution(string pattern)
    {
        // The extra branch cannot consume a scalar at absolute end. It keeps
        // all public groups but forces the ordinary search and capture chart.
        const PosixCompileOptions options = GnuExtended | IgnoreCase | Newline;
        using var regex = new Utf8PosixRegex(pattern, options);
        using var general = new Utf8PosixRegex(pattern + @"|\'.", options);
        foreach (var text in new[] { "", "abc!", "abcé", "KKK!", "é\u2003\n\t!", "😀!éa𐐀!", "a\n \nb", "  ", "\n\n", "_é!a a", "éaéa!!" })
        {
            var input = Encoding.UTF8.GetBytes(text);
            Assert.Equal(general.IsMatch(input), regex.IsMatch(input));
            var actual = new Utf8CaptureRange[regex.GroupCount + 1];
            var expected = new Utf8CaptureRange[actual.Length];
            for (var start = 0; start <= input.Length; start++)
            {
                if (start < input.Length && (input[start] & 0xc0) == 0x80) continue;
                Assert.Equal(general.Match(input, start, expected), regex.Match(input, start, actual));
                Assert.Equal(expected, actual);
                Assert.Equal(general.Count(input, start), regex.Count(input, start));
            }
        }
    }

    [Fact]
    public void FailedUnboundedRunsDoNotRescanTheirInterior()
    {
        using var regex = new Utf8PosixRegex(@"\w+!", GnuExtended, new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromSeconds(1),
            ResourcePolicy = SmallWorkspace.ResourcePolicy
        });
        var input = Encoding.UTF8.GetBytes(new string('a', 8192) + "é?ab!");
        var polls = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ++polls < 1024 ? 0 : 2000);
        Assert.Equal(new Utf8CaptureRange(input.Length - 3, input.Length), regex.Match(input));
    }

    [Theory]
    [InlineData(@"\w+", "a")]
    [InlineData(@"\s+", "\u2003")]
    [InlineData(@"\W+", "a")]
    [InlineData(@"\b", "😀")]
    public void LongScansHonorTheInvocationTokenAndDeadline(string pattern, string unit)
    {
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(unit, 131072)));
        using var regex = new Utf8PosixRegex(pattern, GnuExtended, new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromMilliseconds(20),
            ResourcePolicy = SmallWorkspace.ResourcePolicy
        });
        foreach (var timeout in new[] { false, true })
        {
            using var token = new CancellationTokenSource();
            var polls = 0;
            using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
            {
                if (++polls < 30) return 0;
                if (timeout) return 50;
                token.Cancel();
                return 0;
            });
            if (timeout) Assert.Throws<RegexMatchTimeoutException>(() => regex.Count(input));
            else Assert.Equal(token.Token, Assert.Throws<OperationCanceledException>(() =>
                regex.Count(input, cancellationToken: token.Token)).CancellationToken);
        }
    }
}
