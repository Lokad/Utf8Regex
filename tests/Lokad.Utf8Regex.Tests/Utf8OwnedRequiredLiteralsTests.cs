using System.Text.RegularExpressions;
using System.Text;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

// Owned required-literal families: the pinned battery checks the owned best
// family against hardcoded expectations across the probed shape catalog.
public sealed class Utf8OwnedRequiredLiteralsTests
{
    [Theory]
    [InlineData(@"Sherlock\s+Holmes", true)]
    [InlineData(@"e\s+x", true)]
    [InlineData(@"longer\s{2}x", true)]
    [InlineData(@"\slonger\s{2}x", true)]
    [InlineData(@"\b\w+ly\b", true)]
    [InlineData(@"\s[a-zA-Z]{0,12}ing\s", true)]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)\s", true)]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)\swords", true)]
    [InlineData(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", true)]
    [InlineData(@"\d+(?:\.\d+)?", true)]
    [InlineData(@"\d+(?:\.\d+)??", true)]
    [InlineData(@"leading(?:foo|bar)?end", true)]
    [InlineData(@"leading(?:foo|bar)?\s{2}later", true)]
    [InlineData(@"leading(?<label>foo)?\s{2}later", false)]
    [InlineData(@"longer(\s{2}later)\w", true)]
    [InlineData(@"\sΩ😀\s", true)]
    [InlineData(@"Ω😀\s+text", true)]
    [InlineData(@"\s+a?", true)]
    [InlineData(@"(?i:Sherlock)\s+Holmes", true)]
    [InlineData(@"(\w+)\s+(Holmes|Watson)", true)]
    [InlineData(@"\w(?:red|yellow)\s{2}later", true)]
    [InlineData(@"extremelylongliteral\s+(Holmes|Watson)", true)]
    [InlineData(@"(\w+)\s+(é|œ)", false)]
    public void StreamedSelectionKeepsTheFullCollectorsResult(string pattern, bool selectsDuringEmission)
    {
        const RegexOptions options = RegexOptions.CultureInvariant;
        foreach (var tree in new[] { Utf8OwnedTreeParser.TryParse(pattern, options),
                     Utf8OwnedTreeParser.TryParse(Encoding.UTF8.GetBytes(pattern), options, out _) })
        {
            Assert.NotNull(tree);
            using var construction = Utf8ConstructionScope.Enter();
            var facts = new Utf8OwnedFindOptimizations.ByteFacts(selectFixedLiteral: true);
            Assert.NotNull(Utf8SliceParser.TryParse(options, tree, ref facts, budget: construction.Budget));
            Assert.Equal(selectsDuringEmission, facts.RequiredLiteral.HasValue);
            if (facts.RequiredLiteral is { NoLongestText: true })
                Assert.Null(Utf8OwnedFindOptimizations.TryExtractLongestLiteral(tree.Root));
            var selected = Utf8FrontEndSearchAnalyzer.AnalyzeTree(tree, options, construction.Budget,
                facts.Width, facts.FixedLiteral, facts.RequiredLiteral);
            var staged = Utf8FrontEndSearchAnalyzer.AnalyzeTree(tree, options, construction.Budget,
                facts.Width, facts.FixedLiteral);
            Assert.Equal(staged.RequiredPrefilterLiteralUtf8, selected.RequiredPrefilterLiteralUtf8);
            Assert.Equal(staged.RequiredPrefilterAlternateLiteralsUtf8?.Select(static bytes => Convert.ToHexString(bytes)),
                selected.RequiredPrefilterAlternateLiteralsUtf8?.Select(static bytes => Convert.ToHexString(bytes)));
            Assert.Equal(staged.Kind, selected.Kind);
            Assert.Equal(staged.LiteralUtf8, selected.LiteralUtf8);
            Assert.Equal(staged.CanGuideFallbackStarts, selected.CanGuideFallbackStarts);
        }
    }

    [Fact]
    public void RequiredFamiliesPreserveDisjunctionsAndExactScalarCaseProofs()
    {
        foreach (var row in new (string Pattern, string[]? Family)[]
        {
            ("[ab](foo|bar)|[cd](foo|baz)", null),
            ("[ab](foo|bar)|[cd](foo|bar)", ["bar", "foo"]),
            ("[ab](foo|bar)|[cd]foo", ["bar", "foo"]),
            ("[ab]foo|[cd](foo|bar)", null),
            (@"[a-z]+ing|[a-z]+ed|[a-z]+ly", null),
            (@"[ab]+end|[cd]+end|[ef]+end", ["end"]),
            (@"[ab]+end|[cd]+end|[ef]+later", null),
            (@"[ab]+tail|[cd]+diff(?=tail)", ["tail"]),
            (@"[ab]+foo|[cd]+foo(?:A|B)", ["foo"]),
            ("(?i:ab)|cd", null),
            ("😀|🙏", ["😀", "🙏"]),
            ("(?i:😀)x", ["x"]),
        })
        foreach (var options in new[] { RegexOptions.CultureInvariant, RegexOptions.CultureInvariant | RegexOptions.RightToLeft })
        {
            foreach (var tree in new[] { Utf8OwnedTreeParser.TryParse(row.Pattern, options),
                         Utf8OwnedTreeParser.TryParse(Encoding.UTF8.GetBytes(row.Pattern), options, out _) })
            {
                Assert.NotNull(tree);
                AssertSelection(row.Family, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree.Root));
            }
        }
        foreach (var text in new[] { "\ud800", "a\udfff", "ab", "K", "😀" })
        {
            var node = Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.IgnoreCase, text);
            Assert.Equal(default, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(node));
        }
        var invalid = Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, '\ud800');
        Assert.Equal(default, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(invalid));
        var identity = Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.IgnoreCase, "123!");
        AssertSelection(["123!"], Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(identity));
    }

    [Fact]
    public void RequiredFamiliesCoverIndependentScalarVmMatches()
    {
        var cases = RequiredCases().Select(row => (Pattern: Assert.IsType<string>(row[0]), Options: Assert.IsType<RegexOptions>(row[1])))
            .Concat(new (string Pattern, RegexOptions Options)[]
            {
                ("[ab](foo|bar)|[cd](foo|baz)", RegexOptions.CultureInvariant),
                ("[ab](foo|bar)|[cd](foo|bar)", RegexOptions.CultureInvariant),
                ("[ab]foo|[cd](foo|bar)", RegexOptions.CultureInvariant),
                ("(?i:ab)|cd", RegexOptions.CultureInvariant),
                ("(?i:😀)x", RegexOptions.CultureInvariant),
                ("😀|🙏", RegexOptions.CultureInvariant),
                (@"\p{L}+(?=r)", RegexOptions.CultureInvariant),
                (@"(?<=foo)\p{L}+", RegexOptions.CultureInvariant),
            });
        var subjects = new[] { "", "a", "b", "ab", "abc", "cd", "abcd", "ef", "abcde", "abab", "ababcd", "abababcdcd",
            "abXcd", "ac", "ad", "bd", "bc", "def", "foobar", "abar", "bbar", "cfoo", "dbar", "dbaz", "AB", "Abcd",
            "😀", "🙏", "😀x", "🙏x", "x😀y", "longliteralrun", "import \"x\"", "a\nb", "fooxbar", "!!xbar" }
            .Select(Encoding.UTF8.GetBytes).ToArray();
        var observed = 0;
        foreach (var row in cases)
        foreach (var rtl in new[] { RegexOptions.None, RegexOptions.RightToLeft })
        foreach (var native in new[] { false, true })
        {
            var options = row.Options | rtl;
            var tree = native ? Utf8OwnedTreeParser.TryParse(Encoding.UTF8.GetBytes(row.Pattern), options, out _)
                : Utf8OwnedTreeParser.TryParse(row.Pattern, options);
            Assert.NotNull(tree);
            var (literal, alternatives) = Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree.Root);
            if (literal is null && alternatives is null) continue;
            if (literal is not null) Assert.NotEmpty(literal);
            else Assert.True(alternatives is { Length: > 1 });
            var program = Utf8OwnedTreeSliceLowerer.TryLower(tree, options);
            Assert.NotNull(program);
            var starts = new int[program.GroupCount];
            var ends = new int[program.GroupCount];
            foreach (var input in subjects)
            for (var boundary = 0; boundary <= input.Length; boundary++)
            {
                if (boundary < input.Length && (input[boundary] & 0xc0) == 0x80) continue;
                var invocation = new Utf8SliceInvocation(new Utf8ExecutionLimits(0, 0), Regex.InfiniteMatchTimeout, CancellationToken.None);
                // Probe scalar VM positions directly, bypassing every search fact.
                var match = Utf8SliceRunner.TryMatchAt(program, input, boundary, starts, ends, true, ref invocation);
                Assert.Equal(Utf8ExecutionLimitKind.None, match.Breach);
                if (!match.IsMatch) continue;
                observed++;
                // An assertion can read context outside the consumed range.
                var value = program.SawLookaround ? input.AsSpan() :
                    input.AsSpan(Math.Min(boundary, match.EndIndex), Math.Abs(boundary - match.EndIndex));
                var covered = literal is not null && value.IndexOf(literal) >= 0;
                if (alternatives is not null)
                    foreach (var member in alternatives) if (value.IndexOf(member) >= 0) { covered = true; break; }
                Assert.True(covered, $"Uncovered required family: {row.Pattern} / {options}: {Encoding.UTF8.GetString(value)}");
            }
        }
        Assert.True(observed > 100);
    }

    [Fact]
    public void PublicRequiredAndWindowSearchKeepScalarAlternativesAndScopedCase()
    {
        foreach (var row in new (string Pattern, string Subject)[]
        {
            ("[ab](foo|bar)|[cd](foo|baz)", "abar"),
            ("[ab](foo|bar)|[cd](foo|baz)", "dbaz"),
            ("[ab](foo|bar)|[cd](foo|bar)", "dbar"),
            ("[ab]foo|[cd](foo|bar)", "dbar"),
            ("(?i:ab)|cd", "AB"),
            ("(?:foo|!!).{0,2}bar", "!!xbar"),
            ("(?:foo|!!).{0,2}bar", "fooxbar"),
            ("foo.{0,2}(?i:bar)", "foo😀BAR"),
            ("(?i:foo).{0,2}bar", "FOO😀bar"),
            ("😀(foo|bar)|🙏(foo|baz)", "🙏baz"),
            ("(foo\\s+bar).{0,2}baz", "foo            barbaz"),
            ("(?:foo\\s+bar|!!).{0,2}baz", "foo\tbarbaz"),
            ("(?:foo\\s+bar|!!).{0,2}baz", "foo\u00a0barbaz"),
            ("((foo)(bar))(baz)?", "foobar"),
        })
        foreach (var mode in new[] { RegexOptions.None, RegexOptions.Compiled, RegexOptions.RightToLeft,
            RegexOptions.Compiled | RegexOptions.RightToLeft })
        {
            var input = Encoding.UTF8.GetBytes(row.Subject);
            var regex = new Utf8Regex(row.Pattern, options: RegexOptions.CultureInvariant | mode);
            Assert.True(regex.IsMatch(input), $"{row.Pattern} / {mode}: {row.Subject}");
            Assert.Equal(1, regex.Count(input));
            var first = regex.Match(input);
            Assert.True(first.Success);
                Assert.Equal((0, input.Length), (first.StartOffsetInBytes, (first.EndOffsetInBytes - first.StartOffsetInBytes)));
                var matches = new List<(int, int)>();
                foreach (var match in regex.EnumerateMatches(input)) matches.Add((match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
                Assert.Equal([(0, input.Length)], matches);
        }
    }

    public static IEnumerable<object?[]> RequiredCases()
    {
        yield return new object?[] { "abc", RegexOptions.CultureInvariant, new string[] { "abc" } };
        yield return new object?[] { "a", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "ab|cd", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "a|b|c", RegexOptions.CultureInvariant, new string[] { "a", "b", "c" } };
        yield return new object?[] { "(a|bc|def)", RegexOptions.CultureInvariant, new string[] { "a", "bc", "def" } };
        yield return new object?[] { "(a|)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "ab|ab", RegexOptions.CultureInvariant, new string[] { "ab", "ab" } };
        yield return new object?[] { "a|ab", RegexOptions.CultureInvariant, new string[] { "a", "ab" } };
        yield return new object?[] { "(a|b)(c|d)", RegexOptions.CultureInvariant, new string[] { "a", "b" } };
        yield return new object?[] { "(ab|cd)ef", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "(ab|cd)e", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "a(b|c)d", RegexOptions.CultureInvariant, new string[] { "b", "c" } };
        yield return new object?[] { "(a)(b)(c)", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "(ab)", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "((ab))", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(?:ab)cd", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(?>ab)cd", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(?<x>ab)cd", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "a*", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "a+", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "ab+", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "ab*", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "(ab)+", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(ab)*c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "a{2}b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "(ab){2}c", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "a{2,4}b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "^ab", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "ab$", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "\u005Cbab\u005CB", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(?=ab)cd", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(?!ab)cd", RegexOptions.CultureInvariant, new string[] { "cd" } };
        yield return new object?[] { "(a)\u005C1", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "[ab]cd", RegexOptions.CultureInvariant, new string[] { "cd" } };
        yield return new object?[] { "ab[cd]", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "\u005Cdab", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { ".ab", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "ab.*cd", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { ".*ab", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "x[yz]", RegexOptions.CultureInvariant, new string[] { "x" } };
        yield return new object?[] { "(a|b)*c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "(ab|cd)?ef", RegexOptions.CultureInvariant, new string[] { "ef" } };
        yield return new object?[] { "(a|bc)(d|ef)g", RegexOptions.CultureInvariant, new string[] { "a", "bc" } };
        yield return new object?[] { "abc|def|ghi", RegexOptions.CultureInvariant, new string[] { "abc", "def", "ghi" } };
        yield return new object?[] { "ab|abc|abcd", RegexOptions.CultureInvariant, new string[] { "ab", "abc", "abcd" } };
        yield return new object?[] { "abcd|abc|ab", RegexOptions.CultureInvariant, new string[] { "ab", "abc", "abcd" } };
        yield return new object?[] { "(ab|ab)", RegexOptions.CultureInvariant, new string[] { "ab", "ab" } };
        yield return new object?[] { "(a|(b|c))", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "a(b|c)?d", RegexOptions.CultureInvariant, new string[] { "d" } };
        yield return new object?[] { "a(bc|d)e", RegexOptions.CultureInvariant, new string[] { "bc", "d" } };
        yield return new object?[] { "(a.bc|def)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(ab|a)", RegexOptions.CultureInvariant, new string[] { "a", "ab" } };
        yield return new object?[] { "(a|ab)", RegexOptions.CultureInvariant, new string[] { "a", "ab" } };
        yield return new object?[] { "^(ab|cd)", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "(ab|cd)$", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "(ab|cd)+", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "((ab|cd))", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "(?:ab|cd)", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "ab", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, null };
        yield return new object?[] { "(?i:ab)cd", RegexOptions.CultureInvariant, new string[] { "cd" } };
        yield return new object?[] { "ab|cd", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, null };
        yield return new object?[] { "abc", RegexOptions.CultureInvariant | RegexOptions.RightToLeft, new string[] { "abc" } };
        yield return new object?[] { "ab|cd", RegexOptions.CultureInvariant | RegexOptions.RightToLeft, new string[] { "ab", "cd" } };
        yield return new object?[] { "^", RegexOptions.CultureInvariant | RegexOptions.Multiline, null };
        yield return new object?[] { "a\u005Cbb", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "\u005CAab\u005Cz", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(ab)\u005C1c", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "x{0}y", RegexOptions.CultureInvariant, new string[] { "y" } };
        yield return new object?[] { "(?:a|)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "longliteralrun", RegexOptions.CultureInvariant, new string[] { "longliteralrun" } };
        yield return new object?[] { "a(bcdef|gh)", RegexOptions.CultureInvariant, new string[] { "bcdef", "gh" } };
        yield return new object?[] { "(ab|cd|ef|gh)", RegexOptions.CultureInvariant, new string[] { "ab", "cd", "ef", "gh" } };
        yield return new object?[] { "pre(ab|cd)post", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "pre(a|bc)post", RegexOptions.CultureInvariant, new string[] { "post" } };
        yield return new object?[] { "(ab)?cd", RegexOptions.CultureInvariant, new string[] { "cd" } };
        yield return new object?[] { "ab(cd)?ef", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(ab|cd){2}", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "[a-z]+x", RegexOptions.CultureInvariant, new string[] { "x" } };
        yield return new object?[] { "x\u005Cd+y", RegexOptions.CultureInvariant, new string[] { "x" } };
        yield return new object?[] { "(ab.cd|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(a[bc]|def)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((a|b)c|d)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(a|b|c|d)", RegexOptions.CultureInvariant, new string[] { "a", "b", "c", "d" } };
        yield return new object?[] { "(abcd|abc|ab)", RegexOptions.CultureInvariant, new string[] { "ab", "abc", "abcd" } };
        yield return new object?[] { "ab|a", RegexOptions.CultureInvariant, new string[] { "a", "ab" } };
        yield return new object?[] { "cd|ab", RegexOptions.CultureInvariant, new string[] { "ab", "cd" } };
        yield return new object?[] { "(a|b)?c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "(a|b)+c", RegexOptions.CultureInvariant, new string[] { "a", "b" } };
        yield return new object?[] { "(ab){0}", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "a[b-d]e", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "(?i:a)b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "1a", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, new string[] { "1" } };
        yield return new object?[] { "ab(c|d)", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "(ab|cd){0}", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(ab|cd){0,1}", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(a)(b)|cd", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(ab)(cd)|ef", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(ab|cd)|ef", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "x(a|b)y", RegexOptions.CultureInvariant, new string[] { "a", "b" } };
        yield return new object?[] { "a{0,2}b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "a{2,}b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "[ab]{2}c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "a{2}bc", RegexOptions.CultureInvariant, new string[] { "bc" } };
        yield return new object?[] { "a{2}b{3}c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "(ab){0}c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { "ab?", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "ab??", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "ab+?", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "ab*?", RegexOptions.CultureInvariant, new string[] { "a" } };
        yield return new object?[] { "a{1}b", RegexOptions.CultureInvariant, new string[] { "ab" } };
        yield return new object?[] { "a{0}b", RegexOptions.CultureInvariant, new string[] { "b" } };
        yield return new object?[] { "[ab]?c", RegexOptions.CultureInvariant, new string[] { "c" } };
        yield return new object?[] { ".[ab]", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "[ab][cd]", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "x[ab]", RegexOptions.CultureInvariant, new string[] { "x" } };
        yield return new object?[] { "[ab](cd)", RegexOptions.CultureInvariant, new string[] { "cd" } };
        yield return new object?[] { "(?:foo((?:ASIA|AKIA|AROA|AIDA)[A-Z0-7]{16}).*?[a-zA-Z0-9+/]{40}|[a-zA-Z0-9+/]{40}.*?bar((?:ASIA|AKIA|AROA|AIDA)[A-Z0-7]{16}))", RegexOptions.CultureInvariant, new string[] { "AIDA", "AKIA", "AROA", "ASIA" } };
        yield return new object?[] { "^import\\s+(?<shared>shared\\s+)?\"(?<path>(\\.|[^\\\\\"]*))\".*$", RegexOptions.Multiline, new string[] { "import" } };
        yield return new object?[] { "(foo(ab|cd)|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(x(ab|cd)|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((ab|cd)ef|gh)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(a|bcdef|gh)", RegexOptions.CultureInvariant, new string[] { "a", "bcdef", "gh" } };
        yield return new object?[] { "(x(ab|cd)y{2}|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(x(ab|cd)y|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(x(ab|cd).*|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((ab|cd){2}|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((ab|cd)+|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((ab|cd)*|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "(x(ab|cd)[yz]|ef)", RegexOptions.CultureInvariant, null };
        yield return new object?[] { "((ab|cd)y|ef)", RegexOptions.CultureInvariant, null };
    }

    [Theory]
    [MemberData(nameof(RequiredCases))]
    public void OwnedRequiredFamilyMatchesPinnedFacts(string pattern, RegexOptions options, string[]? expected)
    {
        var parsed = Utf8OwnedTreeParser.TryParse(pattern, options);
        Assert.NotNull(parsed);
        AssertSelection(expected, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(parsed.Root));
    }

    private static void AssertSelection(string[]? expected, (byte[]? Literal, byte[][]? Alternatives) selection)
    {
        Assert.Equal(expected is [var literal] ? Encoding.UTF8.GetBytes(literal) : null, selection.Literal);
        Assert.Equal(expected is { Length: > 1 } ? expected.Select(Encoding.UTF8.GetBytes).ToArray() : null,
            selection.Alternatives);
    }
}
