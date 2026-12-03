using System.Text;
using System.Text.RegularExpressions;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8NativeLiteralPreparationTests
{
    [Theory]
    [InlineData("(?:ab|cd)(?=!)", RegexOptions.IgnoreCase)]
    [InlineData("(?i)(?:ab|cd)(?=!)", RegexOptions.None)]
    public void FoldedTailLookaheadRetainsScalarMatching(string pattern, RegexOptions options)
    {
        using var regex = new Utf8Regex(pattern, options | RegexOptions.CultureInvariant);

        Assert.False(regex.Inspection.PreparedRegex.HasLiteralPlan);
        Assert.Equal(2, regex.Count("éAB!cd?CD!"u8));
        Assert.Equal(2, regex.Match("éAB!cd?CD!"u8).StartOffsetInBytes);
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.RightToLeft)]
    public void NegatedAndSubtractedClassesKeepOwnedScalarOperations(RegexOptions options)
    {
        foreach (var pattern in new[] { "([^a])", "([^a])(?=!)", "([aA-[a]])" })
        {
            var regex = new Utf8Regex(pattern, options: options);
            var subtracted = pattern == "([aA-[a]])";
            // Folding [aA] before subtracting folded [a] yields an empty class.
            var input = Encoding.UTF8.GetBytes(subtracted ? "Aa" : "A😀!");
            var expected = subtracted ? 0 : pattern.Contains("(?=", StringComparison.Ordinal) ? 1 : 2;
            Assert.Equal(expected != 0, regex.IsMatch(input));
            Assert.Equal(expected, regex.Count(input));
            var match = regex.Match(input);
            Assert.Equal(expected != 0, match.Success);
            var detailed = Utf8MatchSequence.First(regex.CreateMatchCursor(input));
            Assert.Equal(match.Success, detailed.Success);
            if (expected != 0)
            {
                var last = expected == 2 && (options & RegexOptions.RightToLeft) != 0;
                Assert.Equal(last ? 5 : 1, match.StartOffsetInBytes);
                Assert.Equal(last ? 1 : 4, (match.EndOffsetInBytes - match.StartOffsetInBytes));
                Assert.Equal(match.StartOffsetInBytes, (detailed.TryGetGroup(1, out var range1) ? range1.StartOffsetInBytes : default));
                Assert.Equal((match.EndOffsetInBytes - match.StartOffsetInBytes), ((detailed.TryGetGroup(1, out var range2) ? range2.EndOffsetInBytes : default) - (detailed.TryGetGroup(1, out var range3) ? range3.StartOffsetInBytes : default)));
            }
            var count = 0;
            foreach (var item in regex.EnumerateMatches(input)) { Assert.True((item.EndOffsetInBytes - item.StartOffsetInBytes) is 1 or 4); count++; }
            Assert.Equal(expected, count);
            Assert.Equal(subtracted ? "Aa" : expected == 1 ? "AX!" : "AXX", Encoding.UTF8.GetString(regex.Replace(input, "X"u8)));
            Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null);
            Assert.True(ReferenceEquals(regex.Inspection.PreparedRegex.SemanticRegex.CaptureCatalog, regex.Inspection.PreparedRegex.ScalarProgram!.CaptureCatalog));
        }
    }
}
