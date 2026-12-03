using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Tests;

// literal search plans dropped leading and middle lookarounds of
// either direction and miscompiled trailing lookbehind as a forward guard,
// while MatchDetailed on the same inputs was already correct. Every row below
// failed on at least one value API before the direction-aware admission fix
// and now agrees with the .NET oracle on all of them.
public sealed class Utf8LookaroundRegressionTests
{
    [Theory]
    [InlineData(@"(?<=\s)[A-Z][a-z]+(?=\s)", 7, 11)]
    [InlineData(@"(?<!\s)[A-Z][a-z]+(?=\s)", 17, 21)]
    public void StreamedClassLookbehindReadsOnePrecedingScalar(string pattern, int start, int end)
    {
        using var regex = new Utf8Regex(pattern);
        var program = regex.Inspection.AvailableOwnedSliceProgram;
        var lookbehind = Assert.Single(program.Assertions);
        Assert.Null(lookbehind.Body);
        Assert.True(lookbehind.IsLookbehind);
        Assert.Equal(Utf8SliceInstructionKind.Hybrid, lookbehind.InlineClass.Kind);

        ReadOnlySpan<byte> subject = "😀\u2003Word\u00a0😀Catx "u8;
        Assert.Equal(new Utf8CaptureRange(start, end), regex.Match(subject));
        Assert.Equal(1, regex.Count(subject));
    }

    [Theory]
    [InlineData("(?=x)foo", "xfoo", false, 0, 0)]
    [InlineData("(?<=x)foo", "foo", false, 0, 0)]
    [InlineData("(?<=x)foo", "xfoo", true, 1, 4)]
    [InlineData("a(?=y)x", "ax", false, 0, 0)]
    [InlineData("a(?<=x)foo", "afoo", false, 0, 0)]
    [InlineData("a(?<=a)foo", "afoo", true, 0, 4)]
    [InlineData("foo(?=o)", "fooo", true, 0, 3)]
    [InlineData("foo(?=x)", "foo", false, 0, 0)]
    [InlineData("foo(?<=o)", "foo", true, 0, 3)]
    [InlineData("foo(?<=x)", "foo", false, 0, 0)]
    [InlineData("(?<!x)foo", "foo", true, 0, 3)]
    [InlineData("ab(?<=x)cd", "abcd", false, 0, 0)]
    [InlineData("ab(?=x)cd", "abcd", false, 0, 0)]
    [InlineData("ab(?<=b)cd", "abcd", true, 0, 4)]
    [InlineData("ab(?=c)cd", "abcd", true, 0, 4)]
    public void LookaroundPositionsAgreeWithOracle(string pattern, string input, bool expectedSuccess, int expectedStart, int expectedEnd)
    {
        var regex = new Utf8Regex(pattern, options: RegexOptions.None);
        var oracle = new Regex(pattern, RegexOptions.None, Regex.InfiniteMatchTimeout);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes(input);
        var oracleMatch = oracle.Match(input);

        Assert.Equal(expectedSuccess, oracleMatch.Success);
        Assert.Equal(expectedSuccess, regex.IsMatch(inputBytes));

        var match = regex.Match(inputBytes);
        Assert.Equal(oracleMatch.Success, match.Success);
        Assert.Equal(oracle.Matches(input).Count, regex.Count(inputBytes));

        var detailed = Utf8MatchSequence.First(regex.CreateMatchCursor(inputBytes));
        Assert.Equal(oracleMatch.Success, detailed.Success);

        var enumerated = 0;
        foreach (var _ in regex.EnumerateMatches(inputBytes))
        {
            enumerated++;
        }

        Assert.Equal(oracle.Matches(input).Count, enumerated);

        if (expectedSuccess)
        {
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(input.AsSpan(0, expectedStart)), match.StartOffsetInBytes);
            Assert.Equal(expectedEnd, match.StartOffsetInBytes + (match.EndOffsetInBytes - match.StartOffsetInBytes));
            Assert.Equal(input.Substring(expectedStart, expectedEnd - expectedStart), System.Text.Encoding.UTF8.GetString(inputBytes.AsSpan(match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes))));
            Assert.Equal(oracleMatch.Value, System.Text.Encoding.UTF8.GetString(inputBytes.AsSpan(match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes))));
        }
    }
}
