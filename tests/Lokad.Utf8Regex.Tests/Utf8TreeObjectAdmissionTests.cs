using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8TreeObjectAdmissionTests
{
    private sealed class ParentValue(int value) { internal readonly int Value = value; }

    public static IEnumerable<object[]> NodeLimits()
    {
        for (var route = 0; route < 8; route++)
            foreach (var kind in new[] { Utf8ResourceLimitKind.ConstructionBytes})
                yield return [route, kind];
    }

    [Theory]
    [MemberData(nameof(NodeLimits))]
    public void EveryNodeFactoryAdmitsBeforeAcquisitionAndPreservesBorrowedPayloads(int route, Utf8ResourceLimitKind kind)
    {
        var borrowed = Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.None, 'x');
        var text = "😀";
        var bytes = Enumerable.Repeat((byte)'a', 64).ToArray();
        Utf8TreeNode Create() => route switch
        {
            0 => Utf8TreeNode.Create(Utf8TreeNodeKind.Empty, RegexOptions.IgnoreCase),
            1 => Utf8TreeNode.Create(Utf8TreeNodeKind.One, RegexOptions.IgnoreCase, 'é'),
            2 => Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.IgnoreCase, text),
            3 => Utf8TreeNode.Create(Utf8TreeNodeKind.Loop, RegexOptions.IgnoreCase, 2, 7),
            4 => Utf8TreeNode.Create(Utf8TreeNodeKind.Capture, RegexOptions.IgnoreCase, 9, 0),
            5 => Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, RegexOptions.None, 'é', text, 2, 7, borrowed, true),
            6 => Utf8TreeNode.CreateUtf8Literal(RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, bytes,
                isCompactFoldedUtf8Run: true),
            _ => Utf8TreeNode.CreateSourceAsciiLiteral(RegexOptions.CultureInvariant, "xword!", 1, 4)
        };
        var loan = CompleteLoan(typeof(Utf8TreeNode), 8);
        Assert.Equal(128ul, loan);
        var maximum = kind == Utf8ResourceLimitKind.ConstructionBytes ? loan : 2;
        foreach (var cutoff in new[] { 0ul, 1ul, maximum - 1, maximum, maximum + 1 }.Distinct())
        {
            using var owner = new Utf8ConstructionScope(ulong.MaxValue,
                kind == Utf8ResourceLimitKind.ConstructionBytes ? 128 + cutoff : ulong.MaxValue,
                ulong.MaxValue);
            var parent = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var checkpoint = owner.Budget.ReservedBytes;
            Utf8TreeNode? node = null;
            var failure = Record.Exception(() => node = Create());
            Assert.Equal(0ul, owner.Budget.Depth);
            Assert.Equal(0ul, owner.Budget.Reserved);
            if (cutoff < maximum)
            {
                var limit = Assert.IsType<Utf8ResourceLimitExceededException>(failure);
                Assert.Equal(kind, limit.ResourceKind);
                Assert.True(limit.Requested > limit.Limit);
                Assert.Equal(128ul, owner.Budget.PeakBytes);
                Assert.Equal(128ul, owner.Budget.ReservedBytes);
                Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
                Assert.NotNull(parent);
            }
            else
            {
                Assert.Null(failure);
                Assert.NotNull(node);
                Assert.Equal(128 + loan, owner.Budget.ReservedBytes);
                Assert.Equal(route != 7, node.MatchCaseInsensitive);
                Assert.Equal(route == 6, node.IsCompactFoldedUtf8Run);
                Assert.Equal(route == 7, node.IsSourceAsciiLiteral);
                if (route is 2 or 5) Assert.Same(text, node.Str);
                if (route == 6) Assert.Same(bytes, node.LiteralUtf8);
                if (route == 5)
                {
                    Assert.Same(borrowed, node.Children);
                    Assert.Equal('é', node.Ch);
                    Assert.Equal(2, node.M);
                    Assert.Equal(7, node.N);
                }
                if (route == 7)
                {
                    Assert.True(MemoryMarshal.TryGetString(node.LiteralText, out var source, out var start, out var length));
                    Assert.Same("xword!", source);
                    Assert.Equal(1, start);
                    Assert.Equal(4, length);
                    Assert.Null(node.Str);
                }
            }
        }
    }

    [Theory]
    [InlineData(false, Utf8ResourceLimitKind.ConstructionBytes)]
    [InlineData(true, Utf8ResourceLimitKind.ConstructionBytes)]
    public void TreeAdmissionSharesTheParentAndBorrowsItsCanonicalCatalog(bool full, Utf8ResourceLimitKind kind)
    {
        var seed = Utf8OwnedTreeParser.TryParse("(?<9>😀)(?<x>b)", RegexOptions.CultureInvariant)!;
        var loan = CompleteLoan(typeof(Utf8OwnedRegexTree), 8);
        var maximum = kind == Utf8ResourceLimitKind.ConstructionBytes ? loan : 2;
        foreach (var cutoff in new[] { 0ul, 1ul, maximum - 1, maximum, maximum + 1 }.Distinct())
        {
            using var owner = new Utf8ConstructionScope(ulong.MaxValue,
                kind == Utf8ResourceLimitKind.ConstructionBytes ? 128 + cutoff : ulong.MaxValue,
                ulong.MaxValue);
            _ = owner.Budget.AllocateObject(17, static value => new ParentValue(value));
            var checkpoint = owner.Budget.ReservedBytes;
            Utf8OwnedRegexTree? result = null;
            var failure = Record.Exception(() => result = full
                ? Utf8OwnedRegexTree.Create(seed.Root, seed.Options, seed.Culture, seed.CaptureCatalog,
                    true, true, seed.Features, seed.LiteralEligibility)
                : Utf8OwnedRegexTree.Create(seed.Root, seed.Options, seed.Culture, null,
                    false, false, seed.Features, seed.LiteralEligibility));
            Assert.Equal(0ul, owner.Budget.Depth);
            if (cutoff < maximum)
            {
                Assert.Equal(kind, Assert.IsType<Utf8ResourceLimitExceededException>(failure).ResourceKind);
                Assert.Equal(checkpoint, owner.Budget.ReservedBytes);
                Assert.Equal(128ul, owner.Budget.ReservedBytes);
            }
            else
            {
                Assert.Null(failure);
                Assert.NotNull(result);
                Assert.Equal(128 + loan, owner.Budget.ReservedBytes);
                Assert.Same(seed.Root, result.Root);
                Assert.Same(CultureInfo.InvariantCulture, result.Culture);
                Assert.Equal(full, result.UsesLiteralClassBracketSyntax);
                Assert.Equal(full, result.UsesIgnoreCase);
                Assert.Equal(seed.Features, result.Features);
                Assert.Equal(seed.LiteralEligibility, result.LiteralEligibility);
                if (full) Assert.Same(seed.CaptureCatalog, result.CaptureCatalog);
                else Assert.Null(result.CaptureCatalog);
            }
        }
    }

    [Theory]
    [InlineData("", 3, Utf8ResourceLimitKind.ConstructionBytes)]
    [InlineData("a|😀", 4, Utf8ResourceLimitKind.ConstructionBytes)]
    public void ParserBoundaryFailureRestoresCapacityAndKeepsCreationWorkSpent(string pattern, int minimumNodes, Utf8ResourceLimitKind kind)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        ulong bytes, work;
        using (var measured = Utf8ConstructionScope.Enter())
        {
            var tree = Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.None)!;
            Assert.NotNull(tree.Root);
            Assert.True(measured.Budget.ReservedBytes >= (ulong)minimumNodes * 128ul);
            bytes = measured.Budget.ReservedBytes;
            work = measured.Budget.DiagnosticCheckpoints;
        }
        using var denied = new Utf8ConstructionScope(ulong.MaxValue,
            kind == Utf8ResourceLimitKind.ConstructionBytes ? bytes - 1 : ulong.MaxValue,
            ulong.MaxValue);
        var failure = Assert.Throws<Utf8ResourceLimitExceededException>(() => Utf8OwnedTreeParser.TryParse(pattern, RegexOptions.None));
        Assert.Equal(kind, failure.ResourceKind);
        Assert.True(failure.Requested > failure.Limit);
        Assert.Equal(0ul, denied.Budget.ReservedBytes);
        Assert.Equal(0ul, denied.Budget.Depth);
    }

    private static ulong CompleteLoan(Type type, int fieldCount)
    {
        var constructor = Assert.Single(type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
        Assert.True(constructor.IsPrivate);
        Assert.Empty(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public));
        var state = Assert.Single(constructor.GetParameters()).ParameterType;
        if (state.IsByRef) state = state.GetElementType()!;
        var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var stateFields = state.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.Equal(fieldCount, fields.Length);
        Assert.Equal(fields.Select(static field => field.FieldType), stateFields.Select(static field => field.FieldType));
        var method = typeof(Utf8ConstructionBudget).GetMethod("ObjectBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        return Math.Max(128ul, (ulong)method.MakeGenericMethod(state).Invoke(null, null)!);
    }
}
