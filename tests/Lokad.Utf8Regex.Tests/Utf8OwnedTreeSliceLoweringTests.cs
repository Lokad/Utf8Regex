using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8OwnedTreeSliceLoweringTests
{
    private static readonly string[] Patterns =
    [
        "(?x: a + b )", "(?x)a + # tail\nb", "(?x:a+ # lazy\n ? b)",
        "(?x: ( a | b ) + )(?-x: c )", "(?x)(?<12> a + )(?-x: b )\\k<12>",
        "(?x: a { 2 } )", "(?x:a{2, 3})", "(?x:a{2 ,3})", "(?x:a{2} ?b)",
        "(?x:a\vb)", "(?x:a\u00a0b)", "(?x:a\u1680b)", "(?x:a\u0085b)",
        "(?x:a\u2028b)", "(?x:a# comment\rb\nc)", "(?x:[ a#b]+)",
        @"(?x:a\ b\#c)", "(?x:(?<x> a )(?i: k )(?-i: k )(?-x: b ))",
        "(?x:(?= (?<x> a + ))\\k<x> b)", "(?x:(?<= (?<x> a + )) b)",
        "(?x:(?> a | ab ) b)", "(?x:(?<x> a )(?<y-x> b )(?(x)c|d))",
        @"(?i:(?<x>\p{Lu}+))(?-i:\k<x>)", @"(?i:[\p{IsBasicLatin}]+)",
        @"(?x:[a-z-[aeiou]] + )", @"(?x:[\d\s]+)", @"(?x:[\s\S]{2,5})",
        @"(?x:[\P{Lu}\P{Lu}]+)", @"(?x:[\P{Lu}\p{Ll}\P{Lu}]+)",
        @"(?x:[\P{L}\p{Lu}\P{N}]+)", @"(?x:(?(a)a|b)+)", @"(?x:[\--0]+)",
        @"(?i:\265+)", @"(?i:\2658+)",
        "(?i:K)", "(?i:ϴ)", "(?i)k",
    ];
    private static readonly string[] Texts =
    [
        "", "a", "aab", "abb", "abbd", "ac", "abc", "a{2}", "a{2,3}",
        " a#b ", "a b#c", " a b aa ", "a\vb", "a\u00a0b", "a\u1680b",
        "a\u0085b", "a\u2028b", "akK b ", "aKk b ", "1\u00a0٢",
        "\U0001f600ab\U0001f600", "x\nac\nab\naab", "µμΜ µ88μ8Μ8", "K kK Θθϴ",
    ];

    public static IEnumerable<object[]> Cases()
    {
        foreach (var pattern in Patterns)
        foreach (var compiled in new[] { false, true })
        foreach (var rtl in new[] { false, true })
        foreach (var verbose in new[] { false, true })
            yield return [pattern, RegexOptions.CultureInvariant |
                (compiled ? RegexOptions.Compiled : RegexOptions.None) |
                (rtl ? RegexOptions.RightToLeft : RegexOptions.None) |
                (verbose ? RegexOptions.IgnorePatternWhitespace : RegexOptions.None)];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ScopedLexingAndResolvedTreeKeepAllPublicOperations(string pattern, RegexOptions options)
    {
        var tree = Utf8OwnedTreeParser.TryParse(pattern, options);
        Assert.NotNull(tree);
        Assert.NotNull(Utf8OwnedTreeSliceLowerer.TryLower(tree, options));
        var scalarUniversalClass = pattern == @"(?x:[\s\S]{2,5})";
        // The BCL comparator overlaps on BMP here. On the supplementary control
        // it counts surrogate halves; the scalar contract consumes all four Runes.
        var comparisonTexts = scalarUniversalClass
            ? Texts.Where(static text => !text.Any(char.IsSurrogate)).ToArray() : Texts;
        // .NET 11 strips vertical tab in verbose mode; our grammar keeps it.
        var oraclePattern = pattern.Replace("\v", @"\v", StringComparison.Ordinal);
        Utf8SliceSparseGroupTests.AssertOwnedOperations(pattern, options, comparisonTexts, oraclePattern, options);
        if (scalarUniversalClass)
        {
            var regex = new Utf8Regex(pattern, options: options);
            var input = "\U0001f600ab\U0001f600"u8.ToArray();
            Assert.True(regex.IsMatch(input));
            Assert.Equal(1, regex.Count(input));
            Assert.Equal((0, 10), (regex.Match(input).StartOffsetInBytes, (regex.Match(input).EndOffsetInBytes - regex.Match(input).StartOffsetInBytes)));
            var detailed = Utf8MatchSequence.First(regex.CreateMatchCursor(input));
            Assert.Equal("\U0001f600ab\U0001f600", System.Text.Encoding.UTF8.GetString(detailed.GetValueMemory().Span));
            Assert.Equal("<\U0001f600ab\U0001f600>", Encoding.UTF8.GetString(regex.Replace(input, "<$&>"u8)));
            var positions = new List<(int, int)>();
            foreach (var match in regex.EnumerateMatches(input)) positions.Add((match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
            Assert.Equal(new[] { (0, 10) }, positions);
            var splits = new List<string>();
            foreach (var split in regex.EnumerateSplits(input)) splits.Add(Encoding.UTF8.GetString(split.GetValueBytes()));
            Assert.Equal(new[] { "", "" }, splits);
            Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null);
        }
    }

    [Theory]
    [InlineData(@"Sherlock\s+Holmes")]
    [InlineData(@"\w+\s+\w+\s+Holmes")]
    [InlineData(@"\s*a?")]
    [InlineData(@"Ω😀\s+你好")]
    [InlineData(@"[^a]+[^ab]+")]
    [InlineData(@"[a-z]+ing|[a-z]+ed|[a-z]+ly")]
    [InlineData(@"a*\s*|Ω+😀")]
    [InlineData(@"\A[a-z]+|(?m:^\w+:)")]
    [InlineData(@"(\w+)\s+(Holmes|Watson)")]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)\s")]
    [InlineData(@"[a-z](?<part>foo|foo-bar)(?<part>quux|xyz)")]
    [InlineData(@"(?<head>a*)\s+(?<value>Ω|😀)")]
    [InlineData(@"\b(?:the|and|that|have|for)\b")]
    [InlineData(@"(?i:Kelvin)\s+literal")]
    [InlineData(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    [InlineData(@"A(?<part>\d{1,3}?x){3}B")]
    [InlineData(@"A(?:[a-z]{0,1}x){2}B")]
    [InlineData(@"\d+(?:\.\d+)?")]
    [InlineData(@"\d+(?:\.\d+)??")]
    [InlineData(@"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?")]
    [InlineData(@"A(?<part>Ω[0-9]{1,2}){2}B")]
    [InlineData(@"A(?:foo|b😀){3}B")]
    [InlineData(@"(?<=\s)[A-Z][a-z]+(?=\s)")]
    [InlineData(@"(?<!\s)[A-Z]+(?!\s)")]
    [InlineData(@"(?i:(?<=\s)[a-z]+(?=\s))")]
    [InlineData(@"[A-Z]+(?![ab])(?=\s)")]
    [InlineData(@"A(?=(?i:[ab]))[A-Za-z](?![^ab])")]
    [InlineData(@"(?<!\p{Lu})a(?!b)")]
    [InlineData(@"(\w)\1")]
    [InlineData(@"(?<word>\w+):\k<word>(?=\s)")]
    public void StreamedBodiesKeepTheStagedProgramAndByteFacts(string pattern)
    {
        const RegexOptions options = RegexOptions.CultureInvariant;
        foreach (var tree in new[] { Utf8OwnedTreeParser.TryParse(pattern, options),
                     Utf8OwnedTreeParser.TryParse(Encoding.UTF8.GetBytes(pattern), options, out _) })
        {
            Assert.NotNull(tree);
            var catalog = Assert.IsType<Utf8CaptureCatalog>(tree.CaptureCatalog);
            using var scope = Utf8ConstructionScope.Enter();
            var actualFacts = new Utf8OwnedFindOptimizations.ByteFacts(selectFixedLiteral: true);
            var actual = Assert.IsType<Utf8SliceProgram>(Utf8SliceParser.TryParse(options, tree, ref actualFacts, budget: scope.Budget));
            using var arena = new Utf8ConstructionArena(scope.Budget);
            var balancing = false;
            var lazy = false;
            var staged = Utf8OwnedTreeSliceLowerer.TryConvertRoot(tree.Root, catalog, arena,
                Utf8ScalarCaseBehavior.Invariant, ref balancing, ref lazy);
            Assert.NotNull(staged);
            var expected = Utf8SliceLowerer.Lower(staged, catalog.GroupNames, balancing, tree.UsesIgnoreCase,
                false, catalog, false, tree.UsesLiteralClassBracketSyntax, Utf8ScalarCaseBehavior.Invariant,
                false, prepareUnbranchedSearch: true);

            Assert.NotNull(expected);
            Assert.Equal(expected.Instructions.Length, actual.Instructions.Length);
            var stagedMasks = expected.SetMasks.Select(Convert.ToHexString).ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < expected.Instructions.Length; index++)
            {
                var stagedInstruction = expected.Instructions[index];
                var streamedInstruction = actual.Instructions[index];
                Assert.Equal(stagedInstruction.Kind, streamedInstruction.Kind);
                if (stagedInstruction.Kind is Utf8SliceInstructionKind.Set or Utf8SliceInstructionKind.Hybrid or
                    Utf8SliceInstructionKind.CategorySet)
                {
                    // The streamed program can share equal masks. Resolve
                    // the referenced payload before comparing other operands.
                    Assert.Equal(expected.SetMasks[stagedInstruction.A], actual.SetMasks[streamedInstruction.A]);
                    streamedInstruction = new(streamedInstruction.Kind, stagedInstruction.A,
                        streamedInstruction.B, streamedInstruction.C, streamedInstruction.D,
                        streamedInstruction.IsLiteralChoice, streamedInstruction.IsDecimalDigitSet)
                        { HasSingleAtomBody = streamedInstruction.HasSingleAtomBody };
                }
                else if (stagedInstruction.Kind == Utf8SliceInstructionKind.Lookbehind &&
                    actual.Assertions[streamedInstruction.A] is { Body: null } inline)
                {
                    var stagedAssertion = expected.Assertions[stagedInstruction.A];
                    var body = Assert.IsType<Utf8SliceProgram>(stagedAssertion.Body);
                    Assert.True(body.RightToLeft);
                    Assert.Equal(stagedAssertion.ForwardScalarCount, inline.ForwardScalarCount);
                    Assert.Equal((stagedAssertion.MinLengthBytes, stagedAssertion.MaxLengthBytes),
                        (inline.MinLengthBytes, inline.MaxLengthBytes));
                    var stagedAtom = body.Instructions[0];
                    var inlineAtom = inline.InlineClass;
                    Assert.Equal((stagedAtom.Kind, stagedAtom.B, stagedAtom.C, stagedAtom.D),
                        (inlineAtom.Kind, inlineAtom.B, inlineAtom.C, inlineAtom.D));
                    var mask = body.SetMasks[stagedAtom.A];
                    Assert.Equal(mask, actual.SetMasks[inlineAtom.A]);
                    stagedMasks.Add(Convert.ToHexString(mask));
                }
                Assert.Equal(stagedInstruction, streamedInstruction);
            }
            Assert.Equal(expected.CanMatchEmpty, actual.CanMatchEmpty);
            Assert.Equal(stagedMasks.Order(StringComparer.Ordinal),
                actual.SetMasks.Select(Convert.ToHexString).Distinct().Order(StringComparer.Ordinal));
            var stagedFacts = Utf8OwnedFindOptimizations.MeasureByteFacts(tree.Root, selectFixedLiteral: true);
            Assert.Equal(stagedFacts.Width, actualFacts.Width);
            Assert.Equal(stagedFacts.FixedLiteral, actualFacts.FixedLiteral);
        }
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(2048)]
    [InlineData(2049)]
    public void StreamedAsciiInstructionsKeepTheTailAndNextAtom(int length) =>
        StreamedBodiesKeepTheStagedProgramAndByteFacts(new string('a', length - 1) + @"b\d");

    [Theory]
    [InlineData("(?< n>a)")]
    [InlineData("(?<n >a)")]
    [InlineData(@"(?<n>a)\k< n>")]
    [InlineData(@"\p{ L}")]
    [InlineData(@"\p{L }")]
    [InlineData("(?x:a# comment\rb)")]
    public void RawLexemesAndCommentClosersKeepConstructionErrors(string pattern)
    {
        Utf8SliceSparseGroupTests.AssertOwnedOperations(pattern, RegexOptions.CultureInvariant |
            RegexOptions.IgnorePatternWhitespace, Texts, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    }
}
