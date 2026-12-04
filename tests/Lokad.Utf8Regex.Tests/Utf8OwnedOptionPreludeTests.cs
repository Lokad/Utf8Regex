using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8OwnedOptionPreludeTests
{
    [Theory]
    [MemberData(nameof(NormalizeCases))]
    [InlineData("(?i)😀é", 512, "😀é", 513)]
    [InlineData("(?m)(?-i)é\0😀", 513, "é\0😀", 514)]
    public void ParserPublishesTheNativePrefixInSourceCoordinates(string pattern, int initial, string suffix, int expected)
    {
        var input = Encoding.UTF8.GetBytes(pattern);
        var options = (RegexOptions)initial;
        Assert.NotNull(Utf8OwnedTreeParser.TryParse(new Utf8ConstructionPattern(pattern), options,
            out _, out var text));
        Assert.True(pattern.AsSpan(text.Offset).SequenceEqual(suffix));
        Assert.Equal((RegexOptions)expected, text.Options);

        Assert.NotNull(Utf8OwnedTreeParser.TryParse(new Utf8ConstructionPattern(input), options,
            out _, out var bytes));
        Assert.Equal(Encoding.UTF8.GetBytes(suffix), input.AsSpan(bytes.Offset).ToArray());
        Assert.Equal(text.Options, bytes.Options);
    }

    public static IEnumerable<object?[]> NormalizeCases()
    {
        yield return new object?[] { "", 512, "", 512 };
        yield return new object?[] { "a", 512, "a", 512 };
        yield return new object?[] { "(?i)", 512, "", 513 };
        yield return new object?[] { "(?i)a", 512, "a", 513 };
        yield return new object?[] { "(?i-m)a", 512, "a", 513 };
        yield return new object?[] { "(?i)(?m)x", 512, "x", 515 };
        yield return new object?[] { "(?i)(?-m)x", 512, "x", 513 };
        yield return new object?[] { "x(?i)", 512, "x(?i)", 512 };
        yield return new object?[] { "(?i--m)a", 512, "a", 513 };
        yield return new object?[] { "(?I)a", 512, "(?I)a", 512 };
        yield return new object?[] { "(?+i)a", 512, "(?+i)a", 512 };
        yield return new object?[] { "(?i)(?M)(?s)A.", 512, "(?M)(?s)A.", 513 };
        yield return new object?[] { "(?i)(?#comment)(?m)a", 512, "(?#comment)(?m)a", 513 };
        yield return new object?[] { "(?i-m:s)a", 512, "(?i-m:s)a", 512 };
        yield return new object?[] { "(?im-sx:ab)", 512, "(?im-sx:ab)", 512 };
        yield return new object?[] { "(?n)ab", 512, "ab", 516 };
        yield return new object?[] { "(?x) a", 512, " a", 544 };
        yield return new object?[] { "(?s)(?m)ab", 512, "ab", 530 };
        yield return new object?[] { "(?m-i)(?s)x", 512, "x", 530 };
        yield return new object?[] { "((?i))", 512, "((?i))", 512 };
        yield return new object?[] { "(?:(?i))", 512, "(?:(?i))", 512 };
        yield return new object?[] { "(?i)a{2}", 512, "a{2}", 513 };
        yield return new object?[] { "(?-i)a", 512, "a", 512 };
        yield return new object?[] { "(?-)", 512, "(?-)", 512 };
        yield return new object?[] { "(?i)(?i)a", 512, "a", 513 };
        yield return new object?[] { "(?m)(?-i)a", 512, "a", 514 };
        yield return new object?[] { "(?x)(?x)#c", 512, "#c", 544 };
        yield return new object?[] { "(?i)ab(?m)cd", 512, "ab(?m)cd", 513 };
        yield return new object?[] { "(?i)ab", 512, "ab", 513 };
        yield return new object?[] { "(?n)(?m)ab", 512, "ab", 518 };
        yield return new object?[] { "(?-n)a", 512, "a", 512 };
        yield return new object?[] { "(?s-i-m)x", 512, "x", 528 };
        yield return new object?[] { "(?i)(?-)", 512, "(?-)", 513 };
        yield return new object?[] { "(?m-i-x)s", 512, "s", 514 };
        yield return new object?[] { "(abc)", 512, "(abc)", 512 };
        yield return new object?[] { "(?i)(-m)", 512, "(-m)", 513 };
        yield return new object?[] { "(?i-m-)a", 512, "a", 513 };
        yield return new object?[] { "(?<n>a)", 512, "(?<n>a)", 512 };
        yield return new object?[] { "(?i)", 0, "", 1 };
        yield return new object?[] { "(?i-m)a", 0, "a", 1 };
        yield return new object?[] { "(?i-m)a", 1, "a", 1 };
        yield return new object?[] { "(?n)ab", 0, "ab", 4 };
        yield return new object?[] { "(?i)(?m)x", 8, "x", 11 };
    }

    [Theory]
    [InlineData("tr-TR", RegexOptions.None, (byte)Utf8ScalarCaseBehavior.Turkic)]
    [InlineData("en-US", RegexOptions.None, (byte)Utf8ScalarCaseBehavior.NonTurkic)]
    [InlineData("tr-TR", RegexOptions.CultureInvariant, (byte)Utf8ScalarCaseBehavior.Invariant)]
    [InlineData("", RegexOptions.None, (byte)Utf8ScalarCaseBehavior.Invariant)]
    public void ParserUsesTheConstructionCulture(string culture, RegexOptions options, byte expected)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var tree = Utf8OwnedTreeParser.TryParse("(?i)a", options);
            Assert.NotNull(tree);
            Assert.Equal(expected, (byte)tree.CaseBehavior);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }
}
