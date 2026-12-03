using System.Globalization;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

// Owned parser balance stage: the BCL-oracled battery pins balancing-group
// pops with BCL metadata (pop nodes carry the resolved slot,
// definitions keep their numbers), plus decline agreement on pops of
// undefined groups and named pops under top-level ExplicitCapture.
public sealed class Utf8OwnedTreeParserBalanceTests
{
    public static IEnumerable<object?[]> BalanceAcceptCases()
    {
        yield return new object?[] { "(?<a>x)(?<-a>y)", 512 };
        yield return new object?[] { "((?<a>x)(?<-a>y))", 512 };
    }

    public static IEnumerable<object?[]> BalanceDeclineCases()
    {
        yield return new object?[] { "(?<a-b>x)", 512, RegexParseError.UndefinedNamedReference, 6 };
        yield return new object?[] { "(?'a-b'x)", 512, RegexParseError.UndefinedNamedReference, 6 };
        yield return new object?[] { "(?'a'x)(?-'a'y)", 512, RegexParseError.InvalidGroupingConstruct, 11 };
    }

    public static TheoryData<string, RegexOptions> BalanceExplicitCaptureCases => new()
    {
        { "(?<a>x)(?<-a>y)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture },
    };

    [Theory]
    [MemberData(nameof(BalanceAcceptCases))]
    public void OwnedBalanceServesWithBclMetadata(string pattern, int options)
    {
        var actual = Utf8OwnedTreeParser.TryParse(pattern, (RegexOptions)options);
        Assert.NotNull(actual);
        var oracle = new Regex(pattern, (RegexOptions)options);
        Assert.Equal(oracle.GetGroupNumbers().Length, actual.CaptureCatalog!.GroupNumbers.Length);
        Assert.Equal(oracle.GetGroupNames(), actual.CaptureCatalog!.GroupNames);
        Assert.Equal((RegexOptions)options, actual.Options);
        Assert.Equal(CultureInfo.InvariantCulture.Name, actual.Culture?.Name);
    }

    [Theory]
    [MemberData(nameof(BalanceDeclineCases))]
    public void OwnedBalanceDeclinesUnsupported(string pattern, int options, RegexParseError error, int offset)
    {
        Assert.Null(Utf8OwnedTreeParser.TryParse(pattern, (RegexOptions)options));
        var thrown = Assert.Throws<RegexParseException>(() => new Regex(pattern, (RegexOptions)options));
        Assert.Equal(error, thrown.Error);
        Assert.Equal(offset, thrown.Offset);
    }

    [Theory]
    [MemberData(nameof(BalanceExplicitCaptureCases))]
    public void OwnedBalanceServesTopLevelExplicitCapture(string pattern, RegexOptions options)
    {
        Assert.NotNull(Utf8OwnedTreeParser.TryParse(pattern, options));
        var oracle = new Regex(pattern, options);
        Assert.Equal(new[] { 0, 1 }, oracle.GetGroupNumbers());
        Assert.Equal(new[] { "0", "a" }, oracle.GetGroupNames());
    }
}
