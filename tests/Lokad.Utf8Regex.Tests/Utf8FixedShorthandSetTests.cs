using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8FixedShorthandSetTests
{
    [Theory]
    [InlineData('w')]
    [InlineData('d')]
    public void CompleteShorthandsShareTheirPayloadAndKeepTheirInstructionFlags(char shorthand)
    {
        var catalog = Utf8OwnedTreeParser.TryParse("x", RegexOptions.None)!.CaptureCatalog!;
        using var owner = Utf8ConstructionScope.Enter();
        using var arena = new Utf8ConstructionArena(owner.Budget);
        foreach (var categoryNegated in new[] { false, true })
        foreach (var negated in new[] { false, true })
        foreach (var foldCase in new[] { false, true })
        {
            var data = Utf8ScalarClass.GetUnicodeShorthand(categoryNegated ? char.ToUpperInvariant(shorthand) : shorthand)!.Value.Data.ToArray();
            data[0] = negated ? 1 : 0;
            var options = foldCase ? RegexOptions.IgnoreCase : RegexOptions.None;
            var node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, options, Utf8ScalarClass.Create(data));
            var first = Convert();
            var second = Convert();
            Assert.Same(first, second);
            Assert.Equal(negated, first.Negated);
            Assert.Equal(foldCase, first.FoldCase);
            Assert.Equal(categoryNegated, Assert.Single(first.Categories).Negated);

            var program = Utf8SliceLowerer.Lower(first, ["0"], false, foldCase, false)!;
            var atom = program.Instructions[0];
            var positiveDigit = !negated && !categoryNegated && shorthand == 'd';
            Assert.Equal(Utf8SliceInstructionKind.CategorySet, atom.Kind);
            Assert.Equal(negated, (atom.B & 1) != 0);
            Assert.Equal(foldCase && !positiveDigit, (atom.B & 2) != 0);
            Assert.Equal(positiveDigit, atom.IsDecimalDigitSet);
            Assert.Same(first.Categories, program.CategorySetMembers[atom.D]);
            Assert.Same(first.Mask16, program.SetMasks[atom.A]);

            var complete = !negated && !categoryNegated && (!foldCase || positiveDigit);
            for (var value = 0; value < 128; value++)
            {
                var member = shorthand == 'w' ? Utf8AsciiBytePredicates.IsWord((byte)value) : Utf8AsciiBytePredicates.IsDigit((byte)value);
                Assert.Equal(complete && member, (program.SetMasks[atom.A][value >> 3] & (1 << (value & 7))) != 0);
            }

            Utf8SliceNode.CategorySetNode Convert()
            {
                var balancing = false;
                var lazy = false;
                return Assert.IsType<Utf8SliceNode.CategorySetNode>(Utf8OwnedTreeSliceLowerer.TryConvertRoot(node,
                    catalog, arena, Utf8ScalarCaseBehavior.Invariant, ref balancing, ref lazy));
            }
        }
    }
}
