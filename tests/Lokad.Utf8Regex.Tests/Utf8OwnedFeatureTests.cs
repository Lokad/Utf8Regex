using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

// The grammar catalog pins parsed node order and capture metadata.
public sealed class Utf8OwnedFeatureTests
{
    public static IEnumerable<object[]> Cases()
    {
        yield return ["", 512, "Concatenate"];
        yield return ["abc", 512, "Multi"];
        yield return ["(?x)abc [a-z]+ xyz # trailer", 512, "Concatenate,Multi,Setloop,Multi"];
        yield return ["a|b", 512, "Alternate,One,One"];
        yield return ["(a|b)", 512, "Capture,Alternate,One,One"];
        yield return ["(a|b|c)", 512, "Capture,Alternate,One,One,One"];
        yield return [@"\11|b", 512, "Alternate,One,One"];
        yield return ["a|b{0}|c", 512, "Alternate,One,Empty,One"];
        yield return ["a(b|c)d", 512, "Concatenate,One,Capture,Alternate,One,One,One"];
        yield return ["(ab|cd)(ef|gh)", 512, "Concatenate,Capture,Alternate,Multi,Multi,Capture,Alternate,Multi,Multi"];
        yield return ["(a)", 512, "Capture,One"];
        yield return ["(a)(b)", 512, "Concatenate,Capture,One,Capture,One"];
        yield return ["((a))", 512, "Capture,Capture,One"];
        yield return ["(?<n>a)", 512, "Capture,One"];
        yield return ["(?'n'a)", 512, "Capture,One"];
        yield return ["(?<a>x)(?<b>y)", 512, "Concatenate,Capture,One,Capture,One"];
        yield return ["(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)", 512, "Concatenate,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One,Capture,One"];
        yield return ["(a)(?(1)b|c)", 512, "Concatenate,Capture,One,BackreferenceConditional,One,One"];
        yield return ["(?<a>x)(?(a)b|c)", 512, "Concatenate,Capture,One,BackreferenceConditional,One,One"];
        yield return ["(a)(?(1)b|)", 512, "Concatenate,Capture,One,BackreferenceConditional,One,Concatenate"];
        yield return ["a*", 512, "Oneloop"];
        yield return ["a+", 512, "Oneloop"];
        yield return ["a?", 512, "Oneloop"];
        yield return ["a{2}", 512, "Oneloop"];
        yield return ["a{2,}", 512, "Oneloop"];
        yield return ["a{2,4}", 512, "Oneloop"];
        yield return ["a*?", 512, "Onelazy"];
        yield return ["a{0}", 512, "Empty"];
        yield return ["a{0,1}", 512, "Oneloop"];
        yield return ["(ab)*", 512, "Loop,Capture,Multi"];
        yield return ["(ab)+", 512, "Loop,Capture,Multi"];
        yield return ["(a|b)*", 512, "Loop,Capture,Alternate,One,One"];
        yield return ["(a|b)+", 512, "Loop,Capture,Alternate,One,One"];
        yield return ["(a*)*", 512, "Loop,Capture,Oneloop"];
        yield return ["(a+)+", 512, "Loop,Capture,Oneloop"];
        yield return ["((a)*)*", 512, "Loop,Capture,Loop,Capture,One"];
        yield return ["(a*)+?", 512, "Lazyloop,Capture,Oneloop"];
        yield return ["(?>a)", 512, "Atomic,One"];
        yield return ["(?>a|b)", 512, "Atomic,Alternate,One,One"];
        yield return ["(?>a+)", 512, "Atomic,Oneloop"];
        yield return ["(?>a)+", 512, "Loop,Atomic,One"];
        yield return ["(?=a)", 512, "PositiveLookaround,One"];
        yield return ["(?!a)", 512, "NegativeLookaround,One"];
        yield return ["(?<=a)", 512, "PositiveLookaround,One"];
        yield return ["(?<!a)", 512, "NegativeLookaround,One"];
        yield return ["(?=(a))", 512, "PositiveLookaround,Capture,One"];
        yield return ["(?!(a|b))", 512, "NegativeLookaround,Capture,Alternate,One,One"];
        yield return ["(?<=a+)b", 512, "Concatenate,PositiveLookaround,Oneloop,One"];
        yield return ["(?>(a))(b)", 512, "Concatenate,Atomic,Capture,One,Capture,One"];
        yield return ["(?=a+)a", 512, "Concatenate,PositiveLookaround,Oneloop,One"];
        yield return ["(?!a+)a", 512, "Concatenate,NegativeLookaround,Oneloop,One"];
        yield return ["(a)\\1", 512, "Concatenate,Capture,One,Backreference"];
        yield return ["(a)(b)\\2", 512, "Concatenate,Capture,One,Capture,One,Backreference"];
        yield return ["(?<n>a)\\k<n>", 512, "Concatenate,Capture,One,Backreference"];
        yield return ["^a", 512, "Concatenate,Beginning,One"];
        yield return ["a$", 512, "Concatenate,One,EndZ"];
        yield return ["\\Aa", 512, "Concatenate,Beginning,One"];
        yield return ["a\\z", 512, "Concatenate,One,End"];
        yield return ["a\\Z", 512, "Concatenate,One,EndZ"];
        yield return ["\\Ga", 512, "Concatenate,Start,One"];
        yield return ["\\ba\\b", 512, "Concatenate,Boundary,One,Boundary"];
        yield return ["\\B", 512, "NonBoundary"];
        yield return ["[ab]", 512, "Set"];
        yield return ["[^ab]", 512, "Set"];
        yield return [".", 512, "Set"];
        yield return ["\\d", 512, "Set"];
        yield return ["\\w", 512, "Set"];
        yield return ["\\s", 512, "Set"];
        yield return ["\\D", 512, "Set"];
        yield return ["\\p{L}", 512, "Set"];
        yield return ["\\P{L}", 512, "Set"];
        yield return ["(?i:ab)", 512, "Group,Concatenate,Set,Set"];
        yield return ["(?m:^a)", 512, "Group,Concatenate,Bol,One"];
        yield return ["(?s:a.b)", 512, "Group,Concatenate,One,Set,One"];
        yield return ["(?i:(a))", 512, "Group,Capture,Set"];
        yield return ["a(?i:b)c", 512, "Concatenate,One,Group,Set,One"];
        yield return ["ab", 513, "Concatenate,Set,Set"];
        yield return ["ab", 576, "Multi"];
        yield return ["ab", 514, "Multi"];
        yield return ["ab", 528, "Multi"];
        yield return ["(a)b", 513, "Concatenate,Capture,Set,Set"];
        yield return ["(?<=a)b", 576, "Concatenate,PositiveLookaround,One,One"];
        yield return ["(?-i:a)b", 513, "Concatenate,Group,One,Set"];
        yield return ["a|b|c|d|e", 512, "Alternate,One,One,One,One,One"];
        yield return ["(a(b(c)))", 512, "Capture,Concatenate,One,Capture,Concatenate,One,Capture,One"];
        yield return ["(a(b))(c(d))", 512, "Concatenate,Capture,Concatenate,One,Capture,One,Capture,Concatenate,One,Capture,One"];
        yield return ["(?:a)", 512, "Group,One"];
        yield return ["(?:a|b)*c", 512, "Concatenate,Loop,Group,Alternate,One,One,One"];
        yield return ["\\A(?:a|b)+$", 512, "Concatenate,Beginning,Loop,Group,Alternate,One,One,EndZ"];
        yield return ["(a|ab|abc)", 512, "Capture,Alternate,One,Multi,Multi"];
        yield return ["(abc|ab|a)", 512, "Capture,Alternate,Multi,Multi,One"];
        yield return ["(a|b)(c|d)(e|f)", 512, "Concatenate,Capture,Alternate,One,One,Capture,Alternate,One,One,Capture,Alternate,One,One"];
        yield return ["(ab)*cd", 512, "Concatenate,Loop,Capture,Multi,Multi"];
        yield return ["ab(cd)*", 512, "Concatenate,Multi,Loop,Capture,Multi"];
        yield return ["(ab|cd)+ef", 512, "Concatenate,Loop,Capture,Alternate,Multi,Multi,Multi"];
        yield return ["(ab|cd)+?ef", 512, "Concatenate,Lazyloop,Capture,Alternate,Multi,Multi,Multi"];
        yield return ["((((((a))))))", 512, "Capture,Capture,Capture,Capture,Capture,Capture,One"];
        yield return ["(a|b|c|d|e|f|g)+", 512, "Loop,Capture,Alternate,One,One,One,One,One,One,One"];
        yield return ["([ab]+|[cd]+)*", 512, "Loop,Capture,Alternate,Setloop,Setloop"];
        yield return ["[ab]+", 512, "Setloop"];
        yield return ["\\d+", 512, "Setloop"];
        yield return ["a+?", 512, "Onelazy"];
        yield return ["(a)(b|c)(d)", 512, "Concatenate,Capture,One,Capture,Alternate,One,One,Capture,One"];
        yield return ["(?=(a)(b))c", 512, "Concatenate,PositiveLookaround,Concatenate,Capture,One,Capture,One,One"];
        yield return ["(a)(?!(b))c", 512, "Concatenate,Capture,One,NegativeLookaround,Capture,One,One"];
        yield return ["((a)|(b)|(c))d", 512, "Concatenate,Capture,Alternate,Capture,One,Capture,One,Capture,One,One"];
        yield return ["a{3}b{2}c", 512, "Concatenate,Oneloop,Oneloop,One"];
        yield return ["(a{2}b{3})+", 512, "Loop,Capture,Concatenate,Oneloop,Oneloop"];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void KeepsPinnedGrammarAndCaptureMetadata(string pattern, int options, string expectedKinds)
    {
        var tree = Utf8OwnedTreeParser.TryParse(pattern, (RegexOptions)options);
        Assert.NotNull(tree);
        var kinds = new List<string>();
        var pending = new Stack<Utf8TreeNode>();
        pending.Push(tree.Root);
        while (pending.TryPop(out var node))
        {
            kinds.Add(node.Kind.ToString());
            for (var index = node.ChildCount - 1; index >= 0; index--)
            {
                pending.Push(node.Child(index));
            }
        }
        Assert.Equal(expectedKinds, string.Join(',', kinds));
        // Capture declarations overlap the comparator's grammar; no subject or
        // code-unit matching is involved in this metadata check.
        var oracle = new Regex(pattern, (RegexOptions)options & ~RegexOptions.Compiled);
        Assert.Equal(oracle.GetGroupNumbers().Length, tree.CaptureCatalog!.GroupNumbers.Length);
        Assert.Equal(oracle.GetGroupNames().Any(static name => !int.TryParse(name, out _)), tree.CaptureCatalog!.NameToNumber is { Count: > 0 });
    }

    [Theory]
    [InlineData(@"^a", true, false)]
    [InlineData(@"(?m:^a)", true, false)]
    [InlineData(@"((a))$", false, true)]
    [InlineData(@"(?<x>a){0}b", false, false)]
    [InlineData(@"(?:^){0}b", false, false)]
    [InlineData(@"^(?<x>a)", true, true)]
    public void PublishesOnlyLiveAnchorsAndCaptureNodes(string pattern, bool hasStartAnchor, bool hasCapture)
    {
        var tree = Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant);
        Assert.NotNull(tree);
        Assert.Equal(new Utf8RegexFeatures(hasStartAnchor, hasCapture), tree.Features);
    }

    [Theory]
    [InlineData(@"a*?", true)]
    [InlineData(@"(?<x>a)+", true)]
    [InlineData(@"(?=a+)b", true)]
    [InlineData(@"(?:a+){0}b", false)]
    [InlineData(@"a{2,4}", false)]
    public void ReportsOnlySurvivingUnboundedRepeats(string pattern, bool expected)
    {
        var tree = Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant);
        Assert.NotNull(tree);
        Assert.Equal(expected, tree.Features.HasUnboundedRepeat);
    }
}
