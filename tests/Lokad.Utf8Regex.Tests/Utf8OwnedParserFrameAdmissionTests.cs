using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8OwnedParserFrameAdmissionTests
{
    private sealed class ParentValue(int value) { internal readonly int Value = value; }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void OrdinaryGroupsShareConstructionFramesWithTheirAlternations(bool utf8Pattern)
    {
        var pattern = new string('(', 48) + @"ab\s+end" + new string(')', 48);
        var policy = new Utf8RegexPolicy { ConstructionPolicy = new() { MaxDepth = 112 } };
        using var regex = utf8Pattern
            ? Utf8Regex.Compile(Encoding.UTF8.GetBytes(pattern), policy: policy)
            : Utf8Regex.Compile(pattern, policy: policy);
        var captures = new Utf8CaptureRange[49];
        var match = regex.Match("!ab end!"u8, 0, captures);
        Assert.True(match.Success);
        Assert.All(captures, capture => Assert.Equal(new Utf8CaptureRange(1, 7), capture));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void NestedOptionGroupsShareFramesAndRestoreOuterOptions(bool utf8Pattern)
    {
        var pattern = string.Concat(Enumerable.Repeat("(?i:", 24)) + @"ab\s+suffix" + new string(')', 24) + "End";
        var policy = new Utf8RegexPolicy { ConstructionPolicy = new() { MaxDepth = 64 } };
        using var regex = utf8Pattern
            ? Utf8Regex.Compile(Encoding.UTF8.GetBytes(pattern), policy: policy)
            : Utf8Regex.Compile(pattern, policy: policy);

        var match = regex.Match("!AB SUFFIXEnd!"u8);
        Assert.True(match.Success);
        Assert.Equal(1, match.StartOffsetInBytes);
        Assert.Equal(13, match.EndOffsetInBytes);
        Assert.False(regex.IsMatch("!AB SUFFIXEND!"u8));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void NestedNamedGroupsKeepCaptureHistoryAtReducedDepth(bool utf8Pattern)
    {
        var pattern = string.Concat(Enumerable.Repeat("(?<name>", 24)) + @"ab\s+suffix" + new string(')', 24) + "End";
        var policy = new Utf8RegexPolicy { ConstructionPolicy = new() { MaxDepth = 64 } };
        using var regex = utf8Pattern
            ? Utf8Regex.Compile(Encoding.UTF8.GetBytes(pattern), policy: policy)
            : Utf8Regex.Compile(pattern, policy: policy);

        var match = Utf8MatchSequence.First(regex.CreateMatchCursor("!ab suffixEnd!"u8.ToArray()));
        Assert.True(match.Success);
        var captures = match.GetCaptures(regex.GroupNumberFromUtf8Name("name"u8));
        Assert.Equal(24, captures.Length);
        foreach (var capture in captures) Assert.Equal(new Utf8CaptureRange(1, 10), capture);
    }

    [Fact]
    public void RawScalarPipelineDeclineRestoresTheCompletedParserLoan()
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, 65536, 128);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        Assert.Null(Utf8SliceParser.TryParse("(a)\\1", RegexOptions.NonBacktracking));
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.True(owner.Budget.DiagnosticCheckpoints > 2);
        Assert.Equal(17, parent.Value);
        using (var recovery = Utf8ConstructionScope.Enter())
            Assert.NotNull(Utf8SliceParser.TryParse("a", RegexOptions.None));
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public void RootDenialPrecedesParserStateAndFrameStorage(int denial)
    {
        using var owner = new Utf8ConstructionScope(ulong.MaxValue,
            denial == 0 ? 128ul : ulong.MaxValue,
            denial == 1 ? 0ul : ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() =>
            Utf8OwnedTreeParser.TryParse("(?<x>😀)\\k<x>", RegexOptions.CultureInvariant));
        Assert.Equal(denial switch
        {
            0 => Utf8ResourceLimitKind.ConstructionBytes,
            1 => Utf8ResourceLimitKind.ConstructionDepth,
        }, failure.ResourceKind);
        Assert.Equal(128ul, owner.Budget.PeakBytes);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("(?<x>", ")")]
    [InlineData("(?i:", ")")]
    [InlineData("(?>", ")")]
    [InlineData("(?<=", ")")]
    [InlineData("(?(?=a)", "|x)")]
    public void ChildFrameByteDenialRestoresParentAndTheSameOwnerRecovers(string open, string close)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var pattern = string.Concat(Enumerable.Repeat(open, 32)) + "a" + string.Concat(Enumerable.Repeat(close, 32));
        ulong recoveryPeak;
        using (var measured = Utf8ConstructionScope.Enter())
        {
            measured.Budget.AllocateObject(17, static value => new ParentValue(value));
            Assert.NotNull(Utf8OwnedTreeParser.TryParse("a", RegexOptions.CultureInvariant));
            recoveryPeak = measured.Budget.PeakBytes;
        }
        // Lexical storage is now admitted. Use the measured complete small
        // parser footprint, while dedicated lexical controls retain 1024-byte denials.
        var cap = Math.Max(1024ul, recoveryPeak);
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, cap, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() =>
            Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        Assert.Equal(cap, failure.Limit);
        Assert.True(failure.Requested > failure.Limit);
        Assert.InRange(owner.Budget.PeakBytes, 113ul, cap);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        var spent = owner.Budget.DiagnosticCheckpoints;
        Assert.True(spent > 2);
        using (var recovery = Utf8ConstructionScope.Enter())
        {
            Assert.NotNull(Utf8OwnedTreeParser.TryParse("a", RegexOptions.CultureInvariant));
            Assert.Equal(0ul, owner.Budget.Depth);
        }
        Assert.True(owner.Budget.DiagnosticCheckpoints > spent);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData("(")] [InlineData("(?<x>a")]
    [InlineData("(?(?=a)b|c")] [InlineData("(?<=a")]
    [InlineData("(?i:a")] [InlineData("(a)(?(1)b|c|d)")]
    public void PrivateGrammarDeclineRestoresParentAndDoesNotRefundWork(string pattern)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, 65536, 128);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        Assert.Null(Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant));
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        var spent = owner.Budget.DiagnosticCheckpoints;
        Assert.True(spent > 2);
        using (var recovery = Utf8ConstructionScope.Enter())
        {
            var tree = Utf8OwnedTreeParser.TryParse("(?<x>😀)\\k<x>", RegexOptions.CultureInvariant);
            Assert.NotNull(tree);
            Assert.Equal(new[] { "0", "x" }, tree.CaptureCatalog!.GroupNames);
        }
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.True(owner.Budget.DiagnosticCheckpoints > spent);
        Assert.Equal(17, parent.Value);
    }
}
