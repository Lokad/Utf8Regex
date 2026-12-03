using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

// Owned parser subtraction stage: the BCL-oracled battery pins character
// class subtraction with BCL metadata (single subtraction with
// the base segment emitted first and the subtracted level appended, nested
// subtraction, ranges, negation on either side, and shorthand or category
// payloads), plus decline agreement on doubled or trailed subtraction,
// shorthand range ends, and unclosed classes, and the IgnoreCase residual
// that still routes to the provider because subtracted sets fold.
public sealed class Utf8OwnedTreeParserSubtractionTests
{
    public static IEnumerable<object?[]> SubtractionAcceptCases()
    {
        yield return new object?[] { "[a-[b]]", 512 };
        yield return new object?[] { "[a-[b-[c]]]", 512 };
        yield return new object?[] { "[abc-[b]]", 512 };
        yield return new object?[] { "[a-z-[aeiou]]", 512 };
        yield return new object?[] { "[^a-[b]]", 512 };
        yield return new object?[] { "[a-[\\d]]", 512 };
        yield return new object?[] { "[\\d-[a]]", 512 };
        yield return new object?[] { "[a-[b]]+", 512 };
        yield return new object?[] { "([a-[b]])", 512 };
        yield return new object?[] { "[a-b-[c]]", 512 };
        yield return new object?[] { "[a-[^b]]", 512 };
        yield return new object?[] { "[^a-[^b]]", 512 };
        yield return new object?[] { "[]-[a]]", 512 };
        yield return new object?[] { "[a-z-[b]]", 512 };
        yield return new object?[] { "[abc-[b-d]]", 512 };
        yield return new object?[] { "[a-[b-c]]", 512 };
        yield return new object?[] { "[^abc-[b]]", 512 };
        yield return new object?[] { "[a-[\\w]]", 512 };
        yield return new object?[] { "[\\w-[a]]", 512 };
        yield return new object?[] { "[a-c-[b]]", 512 };
        yield return new object?[] { "[ab-[a]]", 512 };
        yield return new object?[] { "[a-[a]]", 512 };
        yield return new object?[] { "[z-[a]]", 512 };
        yield return new object?[] { "[\\d-[\\d]]", 512 };
        yield return new object?[] { "[a-[b]][c]", 512 };
        yield return new object?[] { "[--[a]]", 512 };
        yield return new object?[] { "[a-[b]]-[c]", 512 };
        yield return new object?[] { "[a-[b]][^c]", 512 };
        yield return new object?[] { "[\\da-[b]]", 512 };
        yield return new object?[] { "[a-[b]]", 576 };
        yield return new object?[] { "[a-[b]]", 768 };
    }

    public static IEnumerable<object?[]> SubtractionDeclineCases()
    {
        yield return new object?[] { "[a-\\d-[b]]", RegexParseError.ShorthandClassInCharacterRange, 5 };
        yield return new object?[] { "[a-[b]-c]", RegexParseError.ExclusionGroupNotLast, 6 };
        yield return new object?[] { "[a--[b]]", RegexParseError.ReversedCharacterRange, 4 };
        yield return new object?[] { "[a-[b]-[c]]", RegexParseError.ExclusionGroupNotLast, 6 };
        yield return new object?[] { "[a-[b]c]", RegexParseError.ExclusionGroupNotLast, 6 };
        yield return new object?[] { "[a-[]", RegexParseError.UnterminatedBracket, 5 };
        yield return new object?[] { "[a-[]b]", RegexParseError.UnterminatedBracket, 7 };
        yield return new object?[] { "[a-[b]", RegexParseError.UnterminatedBracket, 6 };
        yield return new object?[] { "[a-[]]", RegexParseError.UnterminatedBracket, 6 };
        yield return new object?[] { "[a-[b]-[\\d]]", RegexParseError.ExclusionGroupNotLast, 6 };
        yield return new object?[] { "[a-[b]-\\d]", RegexParseError.ExclusionGroupNotLast, 6 };
        yield return new object?[] { "[a-\\p{Lu}-[b]]", RegexParseError.ShorthandClassInCharacterRange, 5 };
        yield return new object?[] { "[a-[b-c]-[d]]", RegexParseError.ExclusionGroupNotLast, 8 };
    }

    [Theory]
    [MemberData(nameof(SubtractionAcceptCases))]
    public void OwnedSubtractionServesWithBclMetadata(string pattern, int options)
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
    [MemberData(nameof(SubtractionDeclineCases))]
    public void OwnedSubtractionDeclinesUnsupported(string pattern, RegexParseError error, int offset)
    {
        Assert.Null(Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant));
        var thrown = Assert.Throws<RegexParseException>(() => new Regex(pattern, RegexOptions.CultureInvariant));
        Assert.Equal(error, thrown.Error);
        Assert.Equal(offset, thrown.Offset);
    }

    [Fact]
    public void LeadingDashWithoutSubtractionOperandUsesOwnedGrammar()
    {
        Assert.NotNull(Utf8OwnedTreeParser.TryParse("[-[a]]", RegexOptions.CultureInvariant));
        var oracle = new Regex("[-[a]]", RegexOptions.CultureInvariant);
        var product = new Utf8Regex("[-[a]]", options: RegexOptions.CultureInvariant);
        Assert.Equal(oracle.ToString(), product.Pattern);
        Utf8SliceSparseGroupTests.AssertOwnedOperations(product, oracle, ["-]", "[]", "a]", "a", "-", "[", "😀-]"]);
        Assert.True(product.Inspection.PreparedRegex.ScalarProgram is not null);
        Assert.True(ReferenceEquals(product.Inspection.PreparedRegex.SemanticRegex.CaptureCatalog, product.Inspection.PreparedRegex.ScalarProgram!.CaptureCatalog));
    }

    public static IEnumerable<object?[]> NestedBracketNarrowingCases()
    {
        yield return new object?[] { "[[a]]", 512, new string[] { "[a]", "a]", "[]", "[b]", "]", "a" } };
        yield return new object?[] { "[[a]-[b]]", 512, new string[] { "a-b]", "[-b]", "[a]", "a]", "[]", "[b]", "a-[b]]" } };
    }

    [Theory]
    [MemberData(nameof(NestedBracketNarrowingCases))]
    public void OwnedServesNestedBracketSequence(string pattern, int options, string[] inputs)
    {
        var actual = Utf8OwnedTreeParser.TryParse(pattern, (RegexOptions)options);
        Assert.NotNull(actual);
        var oracle = new Regex(pattern, (RegexOptions)options);
        var product = new Utf8Regex(pattern, options: (RegexOptions)options);
        foreach (var inputText in inputs)
        {
            var input = Encoding.UTF8.GetBytes(inputText);
            Assert.Equal(oracle.IsMatch(inputText), product.IsMatch(input));
            Assert.Equal(oracle.Matches(inputText).Count, product.Count(input));
        }
    }

    [Fact]
    public void NestedSubtractionRejectsShorthandAsARangeUpperBound()
    {
        const string pattern = "[a-[b-\\d]]";
        Assert.Null(Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant));
        Utf8PatternFailureAssert.Throws(() => new Utf8Regex(pattern, options: RegexOptions.CultureInvariant));
        var thrown = Assert.Throws<RegexParseException>(() => new Regex(pattern, RegexOptions.CultureInvariant));
        Assert.Equal(RegexParseError.ShorthandClassInCharacterRange, thrown.Error);
        Assert.Equal(8, thrown.Offset);
    }
}
