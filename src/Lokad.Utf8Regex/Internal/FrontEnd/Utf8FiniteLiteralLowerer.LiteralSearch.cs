using System.Numerics;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal static partial class Utf8FiniteLiteralLowerer
{
    internal static bool TryExpandLiteralBranches(AsciiPatternToken[][] branches, bool ignoreCase, out byte[][] literals)
    {
        literals = [];
        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget;
        owner.EnterDepth();
        try
        {
            owner.Checkpoint();
            if (branches.Length is 0 or > MaxExpandedBranches) return false;
            Span<int> branchCounts = stackalloc int[MaxExpandedBranches];
            var total = 0;
            for (var index = 0; index < branches.Length; index++)
            {
                var count = 1;
                foreach (var token in branches[index])
                {
                    owner.Checkpoint();
                    if (token.Kind == AsciiPatternTokenKind.Literal) continue;
                    if (token.Kind != AsciiPatternTokenKind.CharClass || token.CharClass.Negated) return false;
                    var (low, high) = GetLiteralClassMasks(token.CharClass, ignoreCase);
                    var choices = BitOperations.PopCount(low) + BitOperations.PopCount(high);
                    if (choices is 0 or > MaxLiteralCharClassExpansion) return false;
                    count *= choices;
                    if (count > MaxExpandedBranches - total) return false;
                }
                if (count > MaxExpandedBranches - total) return false;
                branchCounts[index] = count;
                total += count;
            }

            var expanded = owner.AllocateArray<byte[]>(total, false);
            var start = 0;
            for (var index = 0; index < branches.Length; index++)
            {
                var rows = expanded.AsSpan(start, branchCounts[index]);
                FillLiteralBranch(branches[index], rows, ignoreCase, owner);
                start += rows.Length;
            }
            owner.Checkpoint();
            literals = expanded;
            construction.Complete();
            return true;
        }
        finally { owner.LeaveDepth(); }
    }

    private static void FillLiteralBranch(ReadOnlySpan<AsciiPatternToken> tokens, Span<byte[]> rows,
        bool ignoreCase, Utf8ConstructionBudget owner)
    {
        for (var row = 0; row < rows.Length; row++) rows[row] = owner.AllocateArray<byte>(tokens.Length, false);

        Span<byte> choices = stackalloc byte[MaxLiteralCharClassExpansion];
        var stride = rows.Length;
        for (var column = 0; column < tokens.Length; column++)
        {
            owner.Checkpoint();
            var token = tokens[column];
            if (token.Kind == AsciiPatternTokenKind.Literal)
            {
                foreach (var row in rows) row[column] = token.Literal;
                continue;
            }

            var (low, high) = GetLiteralClassMasks(token.CharClass, ignoreCase);
            var count = 0;
            while (low != 0)
            {
                choices[count++] = (byte)BitOperations.TrailingZeroCount(low);
                low &= low - 1;
            }
            while (high != 0)
            {
                choices[count++] = (byte)(64 + BitOperations.TrailingZeroCount(high));
                high &= high - 1;
            }
            // Earlier tokens vary more slowly, so rows keep prefix-major order.
            stride /= count;
            for (var row = 0; row < rows.Length; row++) rows[row][column] = choices[(row / stride) % count];
        }
    }

    private static (ulong Low, ulong High) GetLiteralClassMasks(AsciiCharClass charClass, bool ignoreCase)
    {
        var high = charClass.PositiveHighMask;
        if (ignoreCase)
        {
            const ulong uppercaseMask = ((1UL << ('Z' - 'A' + 1)) - 1) << ('A' - 64);
            high = (high & ~uppercaseMask) | ((high & uppercaseMask) << ('a' - 'A'));
        }
        return (charClass.PositiveLowMask, high);
    }

    private static void NormalizeBranchesForIgnoreCase(AsciiPatternToken[][] branches)
    {
        foreach (var tokens in branches)
        {
            Utf8ConstructionScope.Checkpoint();
            for (var i = 0; i < tokens.Length; i++)
            {
                Utf8ConstructionScope.Checkpoint();
                var token = tokens[i];
                switch (token.Kind)
                {
                    case AsciiPatternTokenKind.Literal:
                        tokens[i] = new AsciiPatternToken(Internal.Search.AsciiSearch.FoldCase(token.Literal));
                        break;

                    case AsciiPatternTokenKind.CharClass when !token.CharClass.IsEmpty:
                        tokens[i] = new AsciiPatternToken(token.CharClass.ToIgnoreCaseInvariant());
                        break;
                }
            }
        }
    }

}
