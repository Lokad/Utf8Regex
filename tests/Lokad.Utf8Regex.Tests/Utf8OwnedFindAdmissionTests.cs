using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8OwnedFindAdmissionTests
{
    private sealed class ParentValue(int value) { internal readonly int Value = value; }

    private static Utf8TreeNode Wrap(Utf8TreeNode node, int depth)
    {
        for (var index = 0; index < depth; index++)
        {
            var parent = Utf8TreeNode.Create(Utf8TreeNodeKind.Group, RegexOptions.None);
            parent.WithChild(node);
            node = parent;
        }
        return node;
    }

    private static Utf8TreeNode Input(int route, int depth) => Wrap(route == 0
        ? Utf8TreeNode.Create(Utf8TreeNodeKind.End, RegexOptions.None)
        : Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'a'), depth);

    private static object? Prepare(int route, Utf8TreeNode node) => route switch
    {
        0 => Utf8OwnedFindOptimizations.FindTrailingAnchor(node),
        1 => Utf8OwnedFindOptimizations.TryExtractLeadingLiteral(node)?.ToString(),
        _ => Utf8OwnedFindOptimizations.TryExtractLongestLiteral(node)?.ToString(),
    };

    private static void AssertResult(int route, object? result)
    {
        if (route == 0) Assert.Equal(Utf8TreeNodeKind.End, Assert.IsType<Utf8TreeNodeKind>(result));
        else Assert.Equal("a", Assert.IsType<string>(result));
    }

    public static IEnumerable<object[]> RootDenials()
    {
        for (var route = 0; route < 3; route++)
        for (var denial = route == 0 ? 1 : 0; denial < 2; denial++) yield return [route, denial];
    }

    [Theory]
    [MemberData(nameof(RootDenials))]
    public void RootAdmissionPrecedesPayloadAcquisition(int route, int denial)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Input(route, 0);
        using var owner = new Utf8ConstructionScope(0, denial == 0 ? 128ul : ulong.MaxValue,
            denial == 1 ? 0ul : ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var work = owner.Budget.DiagnosticCheckpoints;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Prepare(route, input));
        Assert.Equal(denial switch { 0 => Utf8ResourceLimitKind.ConstructionBytes,
            1 => Utf8ResourceLimitKind.ConstructionDepth}, failure.ResourceKind);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(128ul, owner.Budget.PeakBytes);
        Assert.Equal(0ul, owner.Budget.Reserved);
        Assert.Equal(0ul, owner.Budget.Depth);
        if (denial != 0) Assert.Equal(work, owner.Budget.DiagnosticCheckpoints);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void ChildDepthDenialRestoresParentAndAllowsRecovery(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Input(route, 32);
        var shallow = Input(route, 0);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, 8);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Prepare(route, input));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionDepth, failure.ResourceKind);
        Assert.Equal(9ul, failure.Requested);
        Assert.Equal(8ul, owner.Budget.PeakDepth);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        var work = owner.Budget.DiagnosticCheckpoints;
        using (var child = Utf8ConstructionScope.Enter()) AssertResult(route, Prepare(route, shallow));
        Assert.True(owner.Budget.DiagnosticCheckpoints > work);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Reserved);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Fact]
    public void LongestLiteralAncestorGrowthDenialReleasesScratchAndText()
    {
        var input = Utf8TreeNode.Create(Utf8TreeNodeKind.Alternate, RegexOptions.None);
        input.WithChild(Input(2, 0));
        input.WithChild(Input(2, 128));
        using var owner = new Utf8ConstructionScope(0, 2048, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedFindOptimizations.TryExtractLongestLiteral(input)?.ToString());
        Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        Assert.True(failure.Requested > 2048);
        Assert.InRange(owner.Budget.PeakBytes, 113ul, 2048ul);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Fact]
    public void LongestLiteralConcatenationSkipsUnusedChildFacts()
    {
        var input = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, RegexOptions.None);
        input.WithChild(Input(2, 128));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "tail"));

        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, 1);
        Assert.Equal("tail", Utf8OwnedFindOptimizations.TryExtractLongestLiteral(input)?.ToString());
        Assert.Equal(1ul, owner.Budget.PeakDepth);
        Assert.Equal(0ul, owner.Budget.Depth);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void EveryWorkCutoffRestoresParentWithoutRefundingWork(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Input(route, 3);
        ulong work;
        using (var measure = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            AssertResult(route, Prepare(route, input));
            work = measure.Budget.DiagnosticCheckpoints;
        }
        Assert.InRange(work, 1ul, 10000ul);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void EveryByteCutoffIncludesTransferredLiteralText(int route)
    {
        var input = Input(route, 3);
        ulong peak;
        using (var measure = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            AssertResult(route, Prepare(route, input));
            peak = measure.Budget.PeakBytes;
        }
        Assert.InRange(peak, 1ul, 10000ul);
        for (var allowance = 0ul; allowance <= peak; allowance++)
        {
            using var owner = new Utf8ConstructionScope(0, 128 + allowance, ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var checkpoint = owner.Budget.ReservedBytes;
            Exception? failure;
            using (var child = Utf8ConstructionScope.Enter()) failure = Record.Exception(() => AssertResult(route, Prepare(route, input)));
            if (allowance == peak) Assert.Null(failure);
            else Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, Assert.IsType<Utf8ResourceLimitExceededException>(failure).ResourceKind);
            Assert.True(owner.Budget.PeakBytes <= 128 + allowance);
            Assert.Equal(128ul, owner.Budget.ReservedBytes);
            Assert.Equal(0ul, owner.Budget.Reserved);
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
            Assert.Equal(17, parent.Value);
        }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void LiteralRunByteCutoffsRestoreEarlierAcquisitions(int route)
    {
        var input = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, RegexOptions.None);
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'a'));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "😀"));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.End, RegexOptions.None));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "long"));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'e'));
        input.WithChild(Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "st"));
        var expected = route == 1 ? "a😀" : "longest";
        ulong peak;
        using (var measure = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            Assert.Equal(expected, Prepare(route, input));
            peak = measure.Budget.PeakBytes;
        }
        Assert.InRange(peak, 1ul, 10000ul);
        for (var allowance = 0ul; allowance <= peak; allowance++)
        {
            using var owner = new Utf8ConstructionScope(0, 128 + allowance,
                ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var checkpoint = owner.Budget.ReservedBytes;
            Exception? failure;
            using (var child = Utf8ConstructionScope.Enter()) failure = Record.Exception(() => Assert.Equal(expected, Prepare(route, input)));
            if (allowance == peak) Assert.Null(failure);
            else Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes,
                Assert.IsType<Utf8ResourceLimitExceededException>(failure).ResourceKind);
            Assert.Equal(128ul, owner.Budget.ReservedBytes);
            Assert.Equal(0ul, owner.Budget.Reserved);
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
            Assert.Equal(17, parent.Value);
        }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void ReturnedLiteralLoansRemainOwnedUntilEnclosingScopeCloses(int route)
    {
        var input = Input(route, 3);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        using (var child = Utf8ConstructionScope.Enter())
        {
            AssertResult(route, Prepare(route, input));
            Assert.True(owner.Budget.ReservedBytes > 128);
            Assert.True(owner.Budget.ReservedBytes > checkpoint);
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(0ul, owner.Budget.Reserved);
        }
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void DeclinedLiteralAndPureAnchorReturnReleaseAllScratch(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Wrap(Utf8TreeNode.Create(Utf8TreeNodeKind.Nothing, RegexOptions.None), 65);
        var anchor = Input(0, 65);
        using var owner = new Utf8ConstructionScope(0, 128, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        if (route == 0)
        {
            Assert.Equal(Utf8TreeNodeKind.Unknown, Prepare(route, input));
            Assert.Equal(Utf8TreeNodeKind.End, Prepare(route, anchor));
        }
        else Assert.Null(Prepare(route, input));
        Assert.Equal(checkpoint, owner.Budget.PeakBytes);
        Assert.True(owner.Budget.DiagnosticCheckpoints > 2);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void ConcatenatedSupplementaryPatternTextPreservesBorrowedChildren(int route)
    {
        var input = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, RegexOptions.None);
        var first = Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "😀");
        var last = Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'a');
        input.WithChild(first); input.WithChild(last);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        Assert.Equal("😀a", Prepare(route, input));
        Assert.Same(first, input.Child(0));
        Assert.Same(last, input.Child(1));
        Assert.True(owner.Budget.ReservedBytes > 0);
        Assert.Equal(0ul, owner.Budget.Depth);
    }
}
