using System.Text;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;
namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal static class Utf8FrontEndSearchAnalyzer
{
    private const int AsciiBlockSize = 2048;

    public static Utf8SearchFacts Analyze(Utf8SemanticRegex semanticRegex, Utf8ConstructionBudget? budget = null)
    {
        if (semanticRegex.RuntimeTree is not { } tree)
            return default;

        // Front-end compilation rolls back the full analysis together.
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        var options = semanticRegex.ExecutionOptions;
        var (width, fixedLiteral) = Utf8OwnedFindOptimizations.MeasureByteFacts(tree.Root, !UsesInvariantIgnoreCase(options));
        var result = AnalyzeTree(tree, options, budget, width, fixedLiteral);
        scope?.Complete();
        return result;
    }

    internal static Utf8SearchFacts AnalyzeTree(Utf8OwnedRegexTree tree, RegexOptions options, Utf8ConstructionBudget budget,
        Utf8OwnedFindOptimizations.ByteWidth width, (Utf8TreeNode Node, int Distance)? fixedLiteral,
        (Utf8TreeNode? Literal, int Length, bool IsLongestTextLiteral, bool NoLongestText)? requiredLeaf = null,
        Utf8SliceProgram? program = null)
    {
        var root = tree.Root;
        var invariantIgnoreCase = UsesInvariantIgnoreCase(options);
        (byte[]? requiredLiteral, byte[][]? requiredAlternatives) = requiredLeaf is { } leaf
            ? Utf8OwnedRequiredLiterals.MaterializeSelection(leaf.Literal, leaf.Length, budget)
            : Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(root, budget);
        TrySelectBoundaryRequirements(root, out var leadingBoundary, out var trailingBoundary);
        var facts = new Utf8SearchFacts
        {
            RequiredPrefilterLiteralUtf8 = requiredLiteral,
            RequiredPrefilterAlternateLiteralsUtf8 = requiredAlternatives,
            MinRequiredLength = width.Minimum,
            ExactRequiredLength = width.IsFixed ? width.Minimum : null,
            MaxPossibleLength = width.IsFixed ? null : width.Maximum,
            LeadingBoundary = leadingBoundary,
            TrailingBoundary = trailingBoundary,
        };

        // Keep search priority and prepare each candidate only when it can be used.
        if (TrySelectTrailingFixedLengthAnchor(root, width, out var trailingKind))
            return facts with { Kind = trailingKind };

        if (fixedLiteral is { Node.LiteralText: { Length: > 1 } fixedText } &&
            PrepareAsciiLiteral(fixedText, requiredLiteral, budget) is { Length: > 0 } fixedBytes)
            return facts with { Kind = Utf8SearchKind.FixedDistanceAsciiLiteral, LiteralUtf8 = fixedBytes };

        var prefixes = Utf8OwnedFindOptimizations.FindAlternatePrefixes(root, tree.Options, budget);
        if (!invariantIgnoreCase && prefixes is { Length: > 1 })
        {
            var kind = prefixes.Any(static literal => literal.Any(static b => b > 0x7F))
                ? Utf8SearchKind.ExactUtf8Literals
                : Utf8SearchKind.ExactAsciiLiterals;
            return facts with { Kind = kind, AlternateLiteralsUtf8 = prefixes, CanGuideFallbackStarts = CanGuideFallbackStarts(options) };
        }

        var leadingLiteral = Utf8OwnedFindOptimizations.TryExtractLeadingLiteral(root, budget);
        var candidate = PrepareAsciiLiteral(leadingLiteral, requiredLiteral, budget);
        var hasAsciiLeadingLiteral = candidate.Length != 0;
        // A choice at instruction zero cannot start a linear class window or
        // a repeat-prefix proof. Without a leading search or a single required
        // needle to share, there is no consumer for an interior literal.
        if (!hasAsciiLeadingLiteral && prefixes is null && requiredLiteral is null &&
            program is { RightToLeft: false, IsNonBacktracking: false,
                Instructions: [{ Kind: Utf8SliceInstructionKind.Fork, B: 0 }, ..] })
            return facts;
        if (!hasAsciiLeadingLiteral)
        {
            if (prefixes is [{ Length: > 0 } prefix])
                candidate = IsAscii(prefix, budget) ? prefix : [];
            else if (requiredLeaf is { IsLongestTextLiteral: true } && requiredLiteral is { } longestLiteral)
            {
                // Emission already identified the leaf the interior run
                // search would select. Borrow its admitted literal bytes.
                candidate = IsAscii(longestLiteral, budget) ? longestLiteral : [];
            }
            else if (requiredLeaf is not { NoLongestText: true })
                candidate = PrepareAsciiLiteral(Utf8OwnedFindOptimizations.TryExtractLongestLiteral(root, budget), requiredLiteral, budget);
        }
        if (candidate.Length != 0)
        {
            var kind = invariantIgnoreCase ? Utf8SearchKind.AsciiFoldedByteLiteral : Utf8SearchKind.ExactAsciiLiteral;
            return facts with
            {
                Kind = kind,
                LiteralUtf8 = candidate,
                CanGuideFallbackStarts = hasAsciiLeadingLiteral && CanGuideFallbackStarts(options),
            };
        }

        return facts;
    }

    public static Utf8SearchFacts AnalyzeLiteral(
        byte[] literalUtf8,
        NativeExecutionKind executionKind) =>
        AnalyzeLiteral(
            literalUtf8,
            executionKind,
            [],
            Utf8BoundaryRequirement.None,
            Utf8BoundaryRequirement.None);

    public static Utf8SearchFacts AnalyzeLiteral(
        byte[] literalUtf8,
        NativeExecutionKind executionKind,
        byte[]? trailingLiteralUtf8,
        Utf8BoundaryRequirement leadingBoundary,
        Utf8BoundaryRequirement trailingBoundary)
    {
        var searchKind = executionKind == NativeExecutionKind.AsciiLiteralIgnoreCase
            ? Utf8SearchKind.AsciiFoldedByteLiteral
            : Utf8SearchKind.ExactAsciiLiteral;

        return new(searchKind)
        {
            // This is the complete leading literal, not an interior anchor.
            CanGuideFallbackStarts = literalUtf8.Length > 0 && executionKind != NativeExecutionKind.AsciiLiteralIgnoreCase,
            LiteralUtf8 = literalUtf8,
            TrailingLiteralUtf8 = trailingLiteralUtf8,
            LeadingBoundary = leadingBoundary,
            TrailingBoundary = trailingBoundary,
        };
    }

    private static byte[] PrepareAsciiLiteral(ReadOnlyMemory<char>? literal, byte[]? requiredLiteral, Utf8ConstructionBudget budget)
    {
        if (literal is not { Length: > 0 } source) return [];
        var text = source.Span;
        if (requiredLiteral is not null && requiredLiteral.Length == text.Length && text.Length <= AsciiBlockSize)
        {
            budget.Checkpoint();
            if (Ascii.Equals(requiredLiteral, text)) return requiredLiteral;
        }

        for (var offset = 0; offset < text.Length;)
        {
            budget.Checkpoint();
            var length = Math.Min(AsciiBlockSize, text.Length - offset);
            if (!Ascii.IsValid(text.Slice(offset, length))) return [];
            offset += length;
        }
        return budget.EncodeUtf8(text, text.Length);
    }

    internal static bool UsesInvariantIgnoreCase(RegexOptions options)
    {
        return (options & RegexOptions.IgnoreCase) != 0 &&
            (options & RegexOptions.CultureInvariant) != 0;
    }

    private static bool CanGuideFallbackStarts(RegexOptions options)
    {
        return (options & RegexOptions.IgnoreCase) == 0 || UsesInvariantIgnoreCase(options);
    }

    private static void TrySelectBoundaryRequirements(
        Utf8TreeNode root,
        out Utf8BoundaryRequirement leadingBoundary,
        out Utf8BoundaryRequirement trailingBoundary)
    {
        leadingBoundary = Utf8BoundaryRequirement.None;
        trailingBoundary = Utf8BoundaryRequirement.None;

        var body = UnwrapStructuralNode(root);
        if (TryGetBoundaryRequirement(body.Kind, out var wholeBoundary))
        {
            leadingBoundary = wholeBoundary;
            trailingBoundary = wholeBoundary;
            return;
        }

        if (body.Kind != Utf8TreeNodeKind.Concatenate || body.ChildCount == 0)
        {
            return;
        }

        var startIndex = FindLeadingBoundaryChildIndex(body);
        var endIndex = FindTrailingBoundaryChildIndex(body);
        if (startIndex < 0 || endIndex < startIndex)
        {
            return;
        }

        if (TryGetBoundaryRequirement(body.Child(startIndex).Kind, out var startBoundary))
        {
            leadingBoundary = startBoundary;
        }

        if (TryGetBoundaryRequirement(body.Child(endIndex).Kind, out var endBoundary))
        {
            trailingBoundary = endBoundary;
        }
    }

    private static bool TryGetBoundaryRequirement(Utf8TreeNodeKind kind, out Utf8BoundaryRequirement requirement)
    {
        requirement = kind switch
        {
            Utf8TreeNodeKind.Boundary => Utf8BoundaryRequirement.Boundary,
            Utf8TreeNodeKind.NonBoundary => Utf8BoundaryRequirement.NonBoundary,
            _ => Utf8BoundaryRequirement.None,
        };

        return requirement != Utf8BoundaryRequirement.None;
    }

    private static int FindLeadingBoundaryChildIndex(Utf8TreeNode node)
    {
        for (var i = 0; i < node.ChildCount; i++)
        {
            var kind = node.Child(i).Kind;
            if (kind is Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary)
            {
                return i;
            }

            if (kind is not Utf8TreeNodeKind.Bol and
                not Utf8TreeNodeKind.Eol and
                not Utf8TreeNodeKind.Beginning and
                not Utf8TreeNodeKind.Start)
            {
                break;
            }
        }

        return -1;
    }

    private static int FindTrailingBoundaryChildIndex(Utf8TreeNode node)
    {
        for (var i = node.ChildCount - 1; i >= 0; i--)
        {
            var kind = node.Child(i).Kind;
            if (kind is Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary)
            {
                return i;
            }

            if (kind is not Utf8TreeNodeKind.Bol and
                not Utf8TreeNodeKind.Eol and
                not Utf8TreeNodeKind.End and
                not Utf8TreeNodeKind.EndZ)
            {
                break;
            }
        }

        return -1;
    }

    private static bool TrySelectTrailingFixedLengthAnchor(Utf8TreeNode root,
        Utf8OwnedFindOptimizations.ByteWidth width, out Utf8SearchKind kind)
    {
        kind = Utf8SearchKind.None;
        if (!width.IsFixed || width.Minimum == 0) return false;

        kind = Utf8OwnedFindOptimizations.FindTrailingAnchor(root) switch
        {
            Utf8TreeNodeKind.End => Utf8SearchKind.TrailingAnchorFixedLengthEnd,
            Utf8TreeNodeKind.EndZ => Utf8SearchKind.TrailingAnchorFixedLengthEndZ,
            _ => Utf8SearchKind.None,
        };
        return kind != Utf8SearchKind.None;
    }

    private static Utf8TreeNode UnwrapStructuralNode(Utf8TreeNode node)
    {
        while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic &&
               node.ChildCount == 1)
        {
            Utf8ConstructionScope.Checkpoint();
            node = node.Child(0);
        }

        return node;
    }


    private static bool IsAscii(byte[] value, Utf8ConstructionBudget budget)
    {
        for (var offset = 0; offset < value.Length;)
        {
            budget.Checkpoint();
            var length = Math.Min(AsciiBlockSize, value.Length - offset);
            if (!Ascii.IsValid(value.AsSpan(offset, length))) return false;
            offset += length;
        }
        return true;
    }

}
