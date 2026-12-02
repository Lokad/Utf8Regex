using System.Text.RegularExpressions;
using System.Text;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8RequiredLiteralAdmissionTests
{
    private sealed class ParentValue(int value) { internal readonly int Value = value; }

    private static Utf8TreeNode Node(Utf8TreeNodeKind kind, string text, params Utf8TreeNode[] children)
    {
        var node = Utf8TreeNode.Create(kind, RegexOptions.None, text);
        foreach (var child in children) node.WithChild(child);
        return node;
    }

    private static Utf8TreeNode Make(int route, int depth)
    {
        var first = Node(Utf8TreeNodeKind.Multi, "shared");
        var second = Node(Utf8TreeNodeKind.Multi, route == 2 ? "shared" : "other");
        for (var index = 0; index < depth; index++)
        {
            first = Node(Utf8TreeNodeKind.Group, "", first);
            second = Node(Utf8TreeNodeKind.Group, "", second);
        }
        return route switch
        {
            0 => first,
            1 => Node(Utf8TreeNodeKind.Alternate, "", first, second),
            2 => Node(Utf8TreeNodeKind.Alternate, "",
                Node(Utf8TreeNodeKind.Concatenate, "", first, Node(Utf8TreeNodeKind.Set, "opaque")),
                Node(Utf8TreeNodeKind.Concatenate, "", second, Node(Utf8TreeNodeKind.Set, "opaque"))),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    private static void AssertSelection(int route, (byte[]? Literal, byte[][]? Alternatives) selection)
    {
        if (route == 1)
        {
            Assert.Null(selection.Literal);
            Assert.Equal(new[] { "other"u8.ToArray(), "shared"u8.ToArray() }, selection.Alternatives);
        }
        else
        {
            Assert.Equal("shared"u8.ToArray(), selection.Literal);
            Assert.Null(selection.Alternatives);
        }
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(0, 1)]     [InlineData(1, 0)] [InlineData(1, 1)]     [InlineData(2, 0)] [InlineData(2, 1)]
    public void RootAdmissionPrecedesCollectorsAndPreservesParent(int route, int denial)
    {
        var input = Make(route, 0);
        using var owner = new Utf8ConstructionScope(0, denial == 0 ? 128ul : ulong.MaxValue,
            denial == 1 ? 0ul : ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input));
        Assert.Equal(denial switch
        {
            0 => Utf8ResourceLimitKind.ConstructionBytes,
            1 => Utf8ResourceLimitKind.ConstructionDepth,
        }, failure.ResourceKind);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(128ul, owner.Budget.PeakBytes);
        Assert.Equal(0ul, owner.Budget.Reserved);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void ChildDepthDenialAndRecoveryRestoreAllLoans(int route)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Make(route, 32);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, 8);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionDepth, failure.ResourceKind);
        Assert.Equal(9ul, failure.Requested);
        Assert.Equal(8ul, owner.Budget.PeakDepth);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        var work = owner.Budget.DiagnosticCheckpoints;
        using (var child = Utf8ConstructionScope.Enter())
            AssertSelection(route, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(Make(route, 0)));
        Assert.True(owner.Budget.DiagnosticCheckpoints > work);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Fact]
    public void TerminalLiteralInADirtyBranchStillRequiresItsOwnDepth()
    {
        var tree = Make(2, 6);
        using (var denied = new Utf8ConstructionScope(0, ulong.MaxValue, 7))
        {
            var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() =>
                Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree));
            Assert.Equal(Utf8ResourceLimitKind.ConstructionDepth, failure.ResourceKind);
            Assert.Equal(8ul, failure.Requested);
            Assert.Equal(0ul, denied.Budget.Depth);
            Assert.Equal(0ul, denied.Budget.ReservedBytes);
        }
        using var admitted = new Utf8ConstructionScope(0, ulong.MaxValue, 8);
        AssertSelection(2, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree));
        Assert.Equal(8ul, admitted.Budget.PeakDepth);
        Assert.Equal(0ul, admitted.Budget.Depth);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void ArrayGrowthDenialReleasesScratchAndPayloadAcquisitions(int route)
    {
        // A transparent root or a clean branch only needs an ancestor count.
        // Use branching continuations or actual candidate storage.
        var input = route switch
        {
            0 => Enumerable.Range(0, 128).Aggregate(Make(0, 0), (body, _) =>
                Node(Utf8TreeNodeKind.Concatenate, "", body, Node(Utf8TreeNodeKind.Set, "opaque"))),
            1 => Node(Utf8TreeNodeKind.Alternate, "",
                Enumerable.Range(0, 128).Select(index => Node(Utf8TreeNodeKind.Multi, $"member{index}")).ToArray()),
            _ => Make(route, 128)
        };
        using var owner = new Utf8ConstructionScope(0, 2048, ulong.MaxValue);
        var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
        var checkpoint = owner.Budget.ReservedBytes;
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input));
        Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        Assert.True(failure.Requested > 2048);
        Assert.InRange(owner.Budget.PeakBytes, 113ul, 2048ul);
        Assert.Equal(128ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
        Assert.Equal(17, parent.Value);
    }

    [Theory]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, false)]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)]
    public void CancellationDuringFamilyTraversalRestoresParentAndOriginalToken(int route, bool borrow)
    {
        var input = Make(route, 3);
        var checkpoints = 0;
        using (var measure = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            measure.Budget.CheckpointHook = () => checkpoints++;
            AssertSelection(route, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input, borrow ? measure.Budget : null));
        }

        Assert.True(checkpoints > 0);
        for (var stop = 1; stop <= checkpoints; stop++)
        {
            using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var retained = owner.Budget.ReservedBytes;
            using var cancellation = new CancellationTokenSource();
            var visits = 0;
            owner.Budget.CancellationToken = cancellation.Token;
            owner.Budget.CheckpointHook = () =>
            {
                if (++visits == stop) cancellation.Cancel();
            };

            var failure = Assert.Throws<OperationCanceledException>(() =>
                Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input, borrow ? owner.Budget : null));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.Equal(retained, owner.Budget.ReservedBytes);
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(17, parent.Value);
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void EveryByteCutoffAccountsForTemporaryAndReturnedStorage(int route)
    {
        var input = Make(route, 3);
        ulong peak;
        using (var measure = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue))
        {
            AssertSelection(route, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input));
            peak = measure.Budget.PeakBytes;
        }
        Assert.InRange(peak, 1ul, 20000ul);
        for (var allowance = 0ul; allowance <= peak; allowance++)
        {
            using var owner = new Utf8ConstructionScope(0, 128 + allowance, ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var checkpoint = owner.Budget.ReservedBytes;
            Exception? failure;
            using (var child = Utf8ConstructionScope.Enter())
                failure = Record.Exception(() => AssertSelection(route, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input)));
            if (allowance == peak) Assert.Null(failure);
            if (failure is not null) Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, Assert.IsType<Utf8ResourceLimitExceededException>(failure).ResourceKind);
            Assert.True(owner.Budget.PeakBytes <= 128 + allowance);
            Assert.Equal(128ul, owner.Budget.ReservedBytes);
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
            Assert.Equal(17, parent.Value);
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void OutputTransfersOwnedBytesAndBorrowsNativePayload(int kind)
    {
        var text = new string('x', 1000);
        var native = Encoding.UTF8.GetBytes(text);
        var input = kind == 0 ? Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'x')
            : kind == 1 ? Node(Utf8TreeNodeKind.Multi, text) : Utf8TreeNode.CreateUtf8Literal(RegexOptions.None, native);
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        var (literal, alternatives) = Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input);
        Assert.NotNull(literal);
        Assert.Null(alternatives);
        Assert.Equal(kind == 0 ? "x"u8.ToArray() : native, literal);
        if (kind == 2) Assert.Same(native, literal);
        else Assert.True(owner.Budget.ReservedBytes >= Utf8ConstructionBudget.ArrayBytes<byte>(literal.Length));
        Assert.Equal(0ul, owner.Budget.Reserved);
        Assert.Equal(0ul, owner.Budget.Depth);
    }

    [Fact]
    public void RequiredTextLiteralSelectionFitsWithoutEncodingLosingCandidates()
    {
        var pattern = string.Join(@"\s+", Enumerable.Range(0, 192).Select(index => $"lit{index:D3}")) + @"\s+longest";
        var tree = Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.CultureInvariant)!.Root;
        using var owner = new Utf8ConstructionScope(0, 512, ulong.MaxValue);

        var (literal, alternatives) = Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree);

        Assert.Equal("longest"u8.ToArray(), literal);
        Assert.Null(alternatives);
        Assert.Equal(0ul, owner.Budget.Depth);
    }

    [Fact]
    public void FlatRequiredLiteralSelectionBorrowsWinnerWithoutAdmittingScratch()
    {
        var winner = "Sherlock"u8.ToArray();
        var tree = Node(Utf8TreeNodeKind.Concatenate, "",
            Utf8TreeNode.CreateUtf8Literal(RegexOptions.None, winner),
            Node(Utf8TreeNodeKind.Set, "opaque"),
            Node(Utf8TreeNodeKind.Multi, "Holmes"));
        using var owner = new Utf8ConstructionScope(0, 0, 2);

        var (literal, alternatives) = Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(tree);

        Assert.Same(winner, literal);
        Assert.Null(alternatives);
        Assert.Equal(0ul, owner.Budget.PeakBytes);
        Assert.Equal(2ul, owner.Budget.PeakDepth);
        Assert.Equal(0ul, owner.Budget.Depth);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void DeclinedFamiliesReleaseScratch(bool borrow)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var input = Node(Utf8TreeNodeKind.Alternate, "", Node(Utf8TreeNodeKind.One, ""), Node(Utf8TreeNodeKind.Set, "opaque"));
        using var owner = new Utf8ConstructionScope(0, ulong.MaxValue, ulong.MaxValue);
        Assert.Equal(default, Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(input, borrow ? owner.Budget : null));
        Assert.Equal(0ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);

        Assert.True(owner.Budget.DiagnosticCheckpoints > 0);
    }
}
