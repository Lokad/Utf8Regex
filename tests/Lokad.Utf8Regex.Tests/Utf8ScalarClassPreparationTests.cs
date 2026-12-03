using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8ScalarClassPreparationTests
{
    private static Utf8ScalarClass Class(string pattern)
    {
        var tree = Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant);
        Assert.NotNull(tree);
        var node = tree.Root;
        while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group) node = node.Child(0);
        return Assert.NotNull(node.ScalarClass);
    }
    [Theory]
    [InlineData(@"[a-z]")] [InlineData(@"[^a]")] [InlineData(@"[\s-[\t]]")] [InlineData(@"[\s-[\s]]")]
    [InlineData(@"[^\S-[\t]]")] [InlineData(@"[\s-[\t-[\r]]]")] [InlineData(@"[^a-[^b]]")] [InlineData(@"[\p{L}-[A-Z]]")]
    [InlineData(@"\s")] [InlineData(@"\S")] [InlineData(@"[\S\t]")] [InlineData(@"[\s\S]")]
    [InlineData(@"[\s/?#]")] [InlineData(@"[^\s/?#]")] [InlineData(@"[^\S \t]")]
    [InlineData(@"\p{Lu}")] [InlineData(@"\P{Ll}")] [InlineData(@"[\p{L}\p{N}]")] [InlineData(@"[^\p{L}\p{N}]")]
    [InlineData(@"\p{IsBasicLatin}")] [InlineData(@"\P{IsBasicLatin}")] [InlineData(@"[\P{IsGreek}0-9]")] [InlineData(@"\p{Cs}")]
    [InlineData(@"[\p{L}-[A-Z-[M]]]")] [InlineData(@"[\P{L}-[^a-[b]]]")] [InlineData(@"[\s-[\S]]")]
    public void ScalarClassesAgreeWithDotNetOnSharedScalarInputs(string pattern)
    {
        var comparator = new Regex(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant);
        using var regex = new Utf8Regex(@"\A(" + pattern + @")\z", RegexOptions.CultureInvariant);
        Span<byte> input = stackalloc byte[1];
        for (var value = 0; value < 128; value++)
        {
            input[0] = (byte)value;
            var expected = comparator.IsMatch(((char)value).ToString());
            Assert.Equal(expected, regex.IsMatch(input));
        }
        foreach (var text in new[] { "\u0085", "\u2003", "é" })
            Assert.Equal(comparator.IsMatch(text), regex.IsMatch(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData(@"[\u0000-\u007f]", true, 128)]
    [InlineData(@"[\u003f-\u0040]", true, 2)]
    [InlineData(@"[\u0040-\u007f]", true, 64)]
    [InlineData(@"[\u007f-\u0100]", false, 1)]
    [InlineData(@"[\u0080-\u0100]", false, 0)]
    public void RangeProjectionPreservesCompleteAsciiDefinitions(string pattern, bool complete, int asciiCount)
    {
        var scalarClass = Class(pattern);
        Assert.Equal(complete, Utf8ScalarAsciiProjector.TryProjectPositiveAsciiDefinition(scalarClass, out var definition));
        Assert.Equal(complete, Utf8ScalarAsciiProjector.TryCreateToken(scalarClass, out var token));
        if (complete)
            Assert.Equal(definition, token.CharClass);
        var oracle = new Regex(@"\A" + pattern + @"\z", RegexOptions.CultureInvariant);
        using var regex = new Utf8Regex(@"\A" + pattern + @"\z");
        Span<byte> input = stackalloc byte[1];
        var matches = 0;
        for (var value = 0; value < 128; value++)
        {
            input[0] = (byte)value;
            var expected = oracle.IsMatch(((char)value).ToString());
            if (complete) Assert.Equal(expected, definition.Contains(input[0]));
            Assert.Equal(expected, regex.IsMatch(input));
            if (expected) matches++;
        }
        Assert.Equal(asciiCount, matches);
        Assert.Equal(oracle.IsMatch("\u0080"), regex.IsMatch("\u0080"u8));
    }

    [Fact]
    public void FoldedClassPayloadIsAdmittedOnceAndOwnsItsCopy()
    {
        int[] definition = [0, 4, 0, 'A', 'B', 'a', 'b'];
        var arrayBytes = Utf8ConstructionBudget.ArrayBytes<int>(definition.Length);
        using (var denied = new Utf8ConstructionScope(0, arrayBytes - 1))
        {
            var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8ScalarClass.Create(definition));
            Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
            Assert.Equal(arrayBytes, failure.Requested);
            Assert.Equal(0ul, denied.Budget.PeakBytes);
            Assert.Equal(0ul, denied.Budget.ReservedBytes);
        }
        using var owner = new Utf8ConstructionScope(0, arrayBytes);
        var retained = Utf8ScalarClass.Create(definition);
        Array.Clear(definition);
        Assert.Equal([0, 4, 0, 'A', 'B', 'a', 'b'], retained.Data.ToArray());
        Assert.Equal(arrayBytes, owner.Budget.ReservedBytes);
        Assert.Equal(arrayBytes, owner.Budget.PeakBytes);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(16)]
    public void TransferredClassPayloadIsRefundedWhenPublicationIsCanceled(int capacity)
    {
        int[] definition = [0, 2, 0, 'a', 'b'];
        var parentBytes = Utf8ConstructionBudget.ArrayBytes<byte>(1);
        using var source = new CancellationTokenSource();
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue);
        var parent = owner.Budget.AllocateArray<byte>(1, false);
        parent[0] = 37;
        using var data = new Utf8ConstructionBuffer<int>(owner.Budget);
        data.EnsureCapacity(capacity);
        data.AddRange(definition);
        owner.Budget.CancellationToken = source.Token;
        owner.Budget.CheckpointHook = () => { if (data.Count == 0) source.Cancel(); };

        var failure = Assert.Throws<OperationCanceledException>(() => Utf8ScalarClass.Create(data));

        Assert.Equal(source.Token, failure.CancellationToken);
        Assert.Equal(0, data.Count);
        Assert.Equal(parentBytes, owner.Budget.ReservedBytes);
        Assert.Equal(37, parent[0]);
    }

    [Theory]
    [InlineData(RegexOptions.CultureInvariant)] [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    [InlineData(RegexOptions.CultureInvariant | RegexOptions.RightToLeft)] [InlineData(RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.RightToLeft)]
    public void StructuralSuffixesKeepOwnedScalarByteOperations(RegexOptions options)
    {
        foreach (var row in new[]
        {
            (Pattern: @"(?:call|invoke)[ \t]+([A-Z][a-z]*)[ \t]*=[ \t]*await", First: "call Name = await", Second: "invoke Other = await"),
            (Pattern: @"(?:using|await)[ \t]+([A-Z][a-z]*)[ \t]*\([ \t]*\)", First: "using Name()", Second: "await Other ( )"),
        })
        {
            var regex = new Utf8Regex(row.Pattern, options: options);
            var input = Encoding.UTF8.GetBytes("😀" + row.First + "中" + row.Second + "😀");
            Assert.True(regex.IsMatch(input)); Assert.Equal(2, regex.Count(input));
            var rtl = (options & RegexOptions.RightToLeft) != 0; var match = regex.Match(input);
            Assert.True(match.Success); Assert.Equal(rtl ? 7 + row.First.Length : 4, match.StartOffsetInBytes);
            Assert.Equal(rtl ? row.Second.Length : row.First.Length, (match.EndOffsetInBytes - match.StartOffsetInBytes));
            var detailed = Utf8MatchSequence.First(regex.CreateMatchCursor(input)); Assert.Equal(match.StartOffsetInBytes, detailed.Value.StartOffsetInBytes);
            Assert.Equal(rtl ? "Other" : "Name", System.Text.Encoding.UTF8.GetString(detailed.GetGroupMemory(1).Span));
            var count = 0; foreach (var item in regex.EnumerateMatches(input)) { Assert.True((item.EndOffsetInBytes - item.StartOffsetInBytes) > 0); count++; }
            Assert.Equal(2, count); Assert.Equal("😀X中X😀", Encoding.UTF8.GetString(regex.Replace(input, "X"u8)));
            Assert.True(regex.Inspection.PreparedRegex.ScalarProgram is not null); Assert.True(ReferenceEquals(regex.Inspection.PreparedRegex.SemanticRegex.CaptureCatalog, regex.Inspection.PreparedRegex.ScalarProgram!.CaptureCatalog));
        }
    }
}
