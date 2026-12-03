using System.Reflection;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8ScalarIrAdmissionTests
{
    [Theory]
    [InlineData("(?:ab|c*)", true)]
    [InlineData(@"\A(?:ab|c*)\z", true)]
    [InlineData("(?:a+b|c+d)", false)]
    [InlineData("(?:ab|(c?x|d)+)", false)]
    [InlineData("(?:(?:ab|c?)*)", true)]
    public void ScalarNullabilityCoversShallowBranchesAndCompoundRepeatFallbacks(string pattern, bool nullable)
    {
        foreach (var options in new[] { RegexOptions.None, RegexOptions.NonBacktracking })
        {
            var program = Utf8SliceParser.TryParse(pattern, options);
            Assert.NotNull(program);
            Assert.Equal(nullable, program.CanMatchEmpty);
            using var regex = new Utf8Regex(pattern, options);
            Assert.Equal(nullable, regex.IsMatch(""u8));
            Assert.Equal(new Regex(pattern, options).Count("abcccxd"), regex.Count("abcccxd"u8));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShallowBranchProofRespectsTheParentStorageAndCancellation(bool cancel)
    {
        Utf8SliceNode body = new Utf8SliceNode.AlternationNode([
            new Utf8SliceNode.LiteralNode('a', false),
            new Utf8SliceNode.RepeatNode(new Utf8SliceNode.LiteralNode('b', false), 0, 3, false),
        ]);
        var maximumBytes = Utf8ConstructionBudget.ArrayBytes<byte>(1);
        using var owner = new Utf8ConstructionScope(ulong.MaxValue, maximumBytes);
        var parent = owner.Budget.AllocateArray<byte>(1, false);
        parent[0] = 37;
        using var cancellation = new CancellationTokenSource();
        if (cancel)
        {
            owner.Budget.CancellationToken = cancellation.Token;
            owner.Budget.CheckpointHook = cancellation.Cancel;
            var error = Assert.Throws<OperationCanceledException>(() => Lower());
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else
        {
            var error = Assert.Throws<Utf8ResourceLimitExceededException>(() => Lower());
            Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, error.ResourceKind);
        }
        Assert.Equal(maximumBytes, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Reserved);
        Assert.Equal(0ul, owner.Budget.Depth);
        Assert.Equal(37, parent[0]);

        Utf8SliceProgram? Lower() => Utf8SliceLowerer.Lower(body, ["0"], false, false, false);
    }

    [Fact]
    public void ParsedClassPayloadsRemainAdmittedAfterLoweringScratchReleases()
    {
        var tree = Utf8OwnedTreeParser.TryParse("[abc][def]", RegexOptions.None);
        Assert.NotNull(tree);
        using var scope = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity);
        var program = Utf8OwnedTreeSliceLowerer.TryLower(tree, RegexOptions.None);
        Assert.NotNull(program);
        Assert.Equal(2, program.SetMasks.Length);
        Assert.True(scope.Budget.ReservedBytes >= CountOwnedGraphArrays(program) + 128ul);
    }

    [Theory]
    [InlineData("[a-z]+ing|[a-z]+ed|[a-z]+ly")]
    [InlineData(@"[\w.-]+ing|[\w.-]+ed|[\w.-]+ly")]
    public void StreamedAsciiSetsReuseTheLastIdenticalMask(string pattern)
    {
        const RegexOptions options = RegexOptions.CultureInvariant;
        var text = Utf8OwnedTreeParser.TryParse(pattern, options);
        var bytes = Utf8OwnedTreeParser.TryParse(System.Text.Encoding.UTF8.GetBytes(pattern), options, out _);
        foreach (var tree in new[] { text, bytes })
        {
            Assert.NotNull(tree);
            var program = Utf8OwnedTreeSliceLowerer.TryLower(tree, options);
            Assert.NotNull(program);
            Assert.Single(program.SetMasks);
            var sets = program.Instructions.Where(static instruction =>
                instruction.Kind is Utf8SliceInstructionKind.Set or Utf8SliceInstructionKind.CategorySet).ToArray();
            Assert.Equal(3, sets.Length);
            Assert.All(sets, static instruction => Assert.Equal(0, instruction.A));
        }
    }

    [Theory]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public void WideLiteralRunIsDeniedBeforeAllocationOrEmission(bool rtl, bool supplementary)
    {
        var pattern = supplementary ? string.Concat(Enumerable.Repeat("😀", 16384)) : new string('a', 32768);
        foreach (var compiled in new[] { false, true })
        {
            var options = RegexOptions.CultureInvariant | (rtl ? RegexOptions.RightToLeft : 0) | (compiled ? RegexOptions.Compiled : 0);
            var tree = Utf8OwnedTreeParser.TryParse(pattern, options);
            var recoveryTree = Utf8OwnedTreeParser.TryParse("", options);
            Assert.NotNull(tree);
            Assert.NotNull(recoveryTree);
            using var scope = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity, 4096);
            var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedTreeSliceLowerer.TryLower(tree, options));
            Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
            Assert.Equal(4096ul, failure.Limit);
            // Borrowing the literal removes the scalar staging array. The
            // first large request is now the admitted instruction buffer.
            var extent = Utf8ConstructionBudget.ArrayBytes<Utf8SliceInstruction>(supplementary ? 16384 : 32768);
            Assert.InRange(failure.Requested, extent, extent + 4096);
            Assert.True(scope.Budget.PeakBytes <= 4096);
            Assert.Equal(0ul, scope.Budget.Peak); // No VM instruction emission occurred.
            Assert.Equal(0ul, scope.Budget.ReservedBytes);
            Assert.Equal(0ul, scope.Budget.Reserved);
            Assert.NotNull(Utf8OwnedTreeSliceLowerer.TryLower(recoveryTree, options));
        }
    }

    [Theory]
    [InlineData("\u0000\u0002\u0000abx", false)]
    [InlineData("\u0000\u0002\u0000ab\u0000\u0000\u0001\u7fff", false)]
    [InlineData("\u0000\u0002\u0000abx", true)]
    public void DeclinedClassConversionReleasesPayloadsAndKeepsParentLoan(string wire, bool enclosed)
    {
        var tree = Utf8OwnedTreeParser.TryParse("a", RegexOptions.None);
        Assert.NotNull(tree);
        Assert.NotNull(tree.CaptureCatalog);
        using var parent = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity);
        var held = parent.Budget.AllocateArray<byte>(16, false);
        var before = parent.Budget.ReservedBytes;
        using (var child = Utf8ConstructionScope.Enter())
        using (var arena = new Utf8ConstructionArena(child.Budget))
        {
            var balancing = false;
            var lazy = false;
            // Keep the two historical row identities, now using malformed
            // canonical data: an incomplete segment or an invalid predicate.
            using var data = Utf8ConstructionBuffer<int>.Create(child.Budget);
            data.AddRange(wire.EndsWith('x') ? [0, 2, 0, 'a', 'b', 'x'] : [0, 2, 0, 'a', 'b', 0, 0, 1, 0x7fff]);
            var node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, RegexOptions.None, Utf8ScalarClass.Create(data));
            if (enclosed)
            {
                var group = Utf8TreeNode.Create(Utf8TreeNodeKind.Group, RegexOptions.None);
                group.Children = node;
                node = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, RegexOptions.None);
                node.Children = new[] { Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'a'), group };
            }
            Assert.Null(Utf8OwnedTreeSliceLowerer.TryConvertRoot(node, tree.CaptureCatalog, arena,
                Utf8ScalarCaseBehavior.Invariant, ref balancing, ref lazy));
            Assert.True(parent.Budget.ReservedBytes > before);
        }
        Assert.Equal(before, parent.Budget.ReservedBytes);
        Assert.Equal(0ul, parent.Budget.Reserved);
        Assert.NotNull(Utf8SliceParser.TryParse("[a-z-[aeiou]]", RegexOptions.None));
        parent.Budget.ReleaseArray(held, false);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void ScalarConversionAdmitsContinuationStorageAtTheThirdCompoundNode(int groups, bool needsBuffer)
    {
        var catalog = Utf8OwnedTreeParser.TryParse("x", RegexOptions.None)!.CaptureCatalog!;
        var node = Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'x');
        for (var index = 0; index < groups; index++)
        {
            var group = Utf8TreeNode.Create(Utf8TreeNodeKind.Group, RegexOptions.None);
            group.Children = node;
            node = group;
        }

        using var owner = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity, 0);
        if (needsBuffer)
        {
            var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Convert());
            Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        }
        else Assert.Equal(new Utf8SliceNode.LiteralNode('x', false), Convert());

        Assert.Equal(0ul, owner.Budget.PeakBytes);
        Assert.Equal(0ul, owner.Budget.ReservedBytes);
        Assert.Equal(0ul, owner.Budget.Depth);

        Utf8SliceNode? Convert()
        {
            using var arena = new Utf8ConstructionArena(owner.Budget);
            var balancing = false;
            var lazy = false;
            return Utf8OwnedTreeSliceLowerer.TryConvertRoot(node, catalog, arena,
                Utf8ScalarCaseBehavior.Invariant, ref balancing, ref lazy);
        }
    }

    [Theory]
    [InlineData(0ul)] [InlineData(48ul)]
    public void RejectedCompositePreparationFrameAcquiresNoStorage(ulong maximumBytes)
    {
        var root = Utf8OwnedTreeParser.TryParse("((ab(?:cd|efgh)ijk))", RegexOptions.None)!.Root;
        using var scope = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity, maximumBytes);
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedFindOptimizations.MeasureByteFacts(root, selectFixedLiteral: false).Width);
        Assert.Equal(Utf8ResourceLimitKind.ConstructionBytes, failure.ResourceKind);
        Assert.Equal(0ul, scope.Budget.ReservedBytes);
        Assert.True(scope.Budget.PeakBytes <= maximumBytes);
        Assert.Equal(0ul, scope.Budget.Depth);
    }


    // Inspect all reachable arrays, including private subtraction segments,
    // to detect omitted retained payloads and IR loans that should have released.
    // The capture catalog's preexisting name/number arrays are borrowed here.
    internal static ulong CountOwnedGraphArrays(Utf8SliceProgram program)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (program.CaptureCatalog is { } catalog)
        {
            seen.Add(catalog.GroupNames);
            seen.Add(catalog.GroupNumbers);
        }
        var pending = new Stack<object>();
        pending.Push(program);
        ulong bytes = 0;
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current)) continue;
            if (current is Array array)
            {
                bytes += array switch
                {
                    Utf8SliceInstruction[] values => Utf8ConstructionBudget.ArrayBytes<Utf8SliceInstruction>(values.Length),
                    byte[] values => Utf8ConstructionBudget.ArrayBytes<byte>(values.Length),
                    int[] values => Utf8ConstructionBudget.ArrayBytes<int>(values.Length),
                    Utf8SliceShorthand[] values => Utf8ConstructionBudget.ArrayBytes<Utf8SliceShorthand>(values.Length),
                    _ when !array.GetType().GetElementType().IsValueType => Utf8ConstructionBudget.ArrayBytes<object>(array.Length),
                    _ => CountInlineArray(array),
                };
                var element = array.GetType().GetElementType();
                // Inline scalar class segments also retain arrays and category
                // holders. Inspect those fields without charging the test's boxes.
                if (!element.IsValueType || !element.IsPrimitive && !element.IsEnum && element != typeof(Utf8SliceInstruction))
                    foreach (var value in array) if (value is not null) pending.Push(value);
            }
            else if (current.GetType().Namespace == typeof(Utf8SliceProgram).Namespace)
            {
                foreach (var field in current.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (field.GetValue(current) is { } value && (value is Array || value.GetType().Namespace == typeof(Utf8SliceProgram).Namespace))
                        pending.Push(value);
            }
        }
        return bytes;
    }

    private static ulong CountInlineArray(Array array)
    {
        var method = typeof(Utf8ConstructionBudget).GetMethod(nameof(Utf8ConstructionBudget.ArrayBytes),
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<ulong>(method.MakeGenericMethod(array.GetType().GetElementType()).Invoke(null, [array.Length]));
    }

}
