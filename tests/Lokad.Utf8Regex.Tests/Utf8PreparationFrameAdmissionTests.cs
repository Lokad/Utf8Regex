using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8PreparationFrameAdmissionTests
{
    private sealed class ParentValue(int value) { internal readonly int Value = value; }

    private static Utf8TreeNode FindTree(int depth = 0)
    {
        var node = Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'a');
        for (var index = 0; index < depth; index++) node = Utf8TreeNode.Create(kind: Utf8TreeNodeKind.Group, options: RegexOptions.None,
            ch: '\0', str: null, m: 0, n: 0,
            children: node, parent: null, matchCaseInsensitive: (RegexOptions.None & RegexOptions.IgnoreCase) != 0);
        return node;
    }

    private static object? Prepare(int route, Utf8TreeNode find) => route switch
    {
        0 => Utf8OwnedFindOptimizations.MeasureByteFacts(find, selectFixedLiteral: false).Width,
        1 => Utf8OwnedFindOptimizations.TryExtractLongestLiteral(find),
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    public static IEnumerable<object[]> RootDenials()
    {
        foreach (var route in new[] { 0, 1 })
        for (var denial = 0; denial < 2; denial++) yield return [route, denial];
    }

    [Theory]
    [MemberData(nameof(RootDenials))]
    public void PreparationDenialRestoresTheEnclosingOwner(int route, int denial)
    {
        var find = FindTree(route == 0 && denial == 0 ? 5 : 0);
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, denial == 0 ? 128ul : ulong.MaxValue,
            denial == 1 ? 0ul : ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Prepare(route, find));
        Assert.Equal(denial switch { 0 => Utf8ResourceLimitKind.ConstructionBytes, 1 => Utf8ResourceLimitKind.ConstructionDepth}, failure.ResourceKind);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(128ul, owner.Budget.PeakBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public void DeepChildDenialRestoresParentAndAllowsSameOwnerRecovery(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var find = FindTree(32);
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, ulong.MaxValue, 8);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Prepare(route, find));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionDepth, failure.ResourceKind);
        Assert.Equal(9ul, failure.Requested);
        Assert.Equal(8ul, owner.Budget.PeakDepth);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        var spent = owner.Budget.DiagnosticCheckpoints;
        using (var recovery = Utf8ConstructionScope.Enter())
            Assert.NotNull(Prepare(route, FindTree()));
        Assert.True(owner.Budget.DiagnosticCheckpoints > spent);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Fact]
    public void WidthOfBorrowedLeafAdmitsDepthWithoutScratch()
    {
        var leaf = Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, "é😀");
        using var owner = new Utf8ConstructionScope(0, 0, 1);

        Assert.Equal(new Utf8OwnedFindOptimizations.ByteWidth(6, 6),
            Utf8OwnedFindOptimizations.MeasureByteFacts(leaf, selectFixedLiteral: false).Width);
        Assert.Equal(1ul, owner.Budget.PeakDepth);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(0ul, owner.Budget.PeakBytes);
    }

    [Fact]
    public void WidthReductionFitsShallowStorageForAWideTree()
    {
        var root = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, RegexOptions.CultureInvariant);
        root.Children = Enumerable.Range(0, 512).Select(_ =>
            Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.CultureInvariant, 'é')).ToArray();

        using var owner = new Utf8ConstructionScope(0, 0, 2);
        Assert.Equal(new Utf8OwnedFindOptimizations.ByteWidth(1024, 1024),
            Utf8OwnedFindOptimizations.MeasureByteFacts(root, selectFixedLiteral: false).Width);
        Assert.Equal(2ul, owner.Budget.PeakDepth);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(0ul, owner.Budget.ReservedBytes);
    }

    [Fact]
    public void WidthOfFlatCapturedSequenceAdmitsThreeLevelsWithoutScratch()
    {
        var root = Utf8OwnedTreeParser.TryParse(@"Sherlock\s+Holmes", RegexOptions.None)!.Root;
        using var owner = new Utf8ConstructionScope(0, 0, 3);

        var (width, fixedLiteral) = Utf8OwnedFindOptimizations.MeasureByteFacts(root);
        Assert.Equal(new Utf8OwnedFindOptimizations.ByteWidth(15, null), width);
        Assert.Equal(("Sherlock", 0), Utf8OwnedFindOptimizationsTests.ReadFixedLiteral(fixedLiteral));
        Assert.Equal(3ul, owner.Budget.PeakDepth);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(0ul, owner.Budget.PeakBytes);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public void EveryWorkCutoffRestoresBorrowedPreparation(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var find = FindTree(3);
        ulong work;
        using (var measure = new Utf8ConstructionScope(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue))
        {
            Assert.NotNull(Prepare(route, find));
            work = measure.Budget.DiagnosticCheckpoints;
        }
        Assert.InRange(work, 1ul, 10000ul);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public void SuccessfulPreparationKeepsRetainedPayloadLoansUntilOwnerCloses(int route)
    {
        var find = FindTree(5);
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        using (var child = Utf8ConstructionScope.Enter())
        {
            var result = Prepare(route, find);
            Assert.NotNull(result);
            Assert.True(owner.Budget.PeakBytes > 128);
            if (route == 1)
            {
                Assert.Equal("a", Assert.IsType<string>(result));
                Assert.True(owner.Budget.ReservedBytes > 128);
                Assert.True(owner.Budget.ReservedBytes > checkpoint);
            }
            else
            {
                Assert.Equal(128ul, owner.Budget.ReservedBytes);
                Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
            }
            Assert.Equal(0ul, owner.Budget.Depth);
        }
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public void ChildArrayGrowthDenialRestoresParentBytes(int route)
    {
        var find = FindTree(128);
        if (route == 1)
        {
            // The longest-literal proof needs frames when it must return to
            // the other branch. A wrapper chain on its own needs only depth.
            var alternate = Utf8TreeNode.Create(Utf8TreeNodeKind.Alternate, RegexOptions.None);
            alternate.Children = new[] { find, FindTree() };
            find = alternate;
        }
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, 2048, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Prepare(route, find));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        Assert.Equal(2048ul, failure.Limit);
        Assert.True(failure.Requested > failure.Limit);
        Assert.InRange(owner.Budget.PeakBytes, 113ul, 2048ul);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }
}
