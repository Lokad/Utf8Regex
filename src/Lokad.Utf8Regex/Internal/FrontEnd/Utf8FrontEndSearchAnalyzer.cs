using System.Text;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;
namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal static class Utf8FrontEndSearchAnalyzer
{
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
        (Utf8TreeNode? Literal, int Length)? requiredLeaf = null, Utf8SliceProgram? program = null)
    {
        var root = tree.Root;
        var invariantIgnoreCase = UsesInvariantIgnoreCase(options);
        (byte[]? requiredLiteral, byte[][]? requiredAlternatives) = requiredLeaf is { } leaf
            ? (Utf8OwnedRequiredLiterals.EncodeLiteral(leaf.Literal, leaf.Length, budget), null)
            : Utf8OwnedRequiredLiterals.FindBestRequiredLiterals(root);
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

        if (fixedLiteral is { Node.Str: { Length: > 1 } fixedText })
        {
            // Share the bytes when both selections agree. Bound the comparison
            // to one construction block before the next checkpoint.
            if (requiredLiteral is { Length: <= 2048 } && Ascii.Equals(requiredLiteral, fixedText))
            {
                budget.Checkpoint();
                return facts with { Kind = Utf8SearchKind.FixedDistanceAsciiLiteral, LiteralUtf8 = requiredLiteral };
            }
            if (IsAscii(fixedText))
                return facts with { Kind = Utf8SearchKind.FixedDistanceAsciiLiteral, LiteralUtf8 = budget.EncodeUtf8(fixedText) };
        }

        var prefixes = Utf8OwnedFindOptimizations.FindAlternatePrefixes(root, tree.Options);
        if (!invariantIgnoreCase && prefixes is { Length: > 1 })
        {
            var kind = prefixes.Any(static literal => literal.Any(static b => b > 0x7F))
                ? Utf8SearchKind.ExactUtf8Literals
                : Utf8SearchKind.ExactAsciiLiterals;
            return facts with { Kind = kind, AlternateLiteralsUtf8 = prefixes, CanGuideFallbackStarts = CanGuideFallbackStarts(options) };
        }

        var leadingLiteral = Utf8OwnedFindOptimizations.TryExtractLeadingLiteral(root, budget);
        var hasAsciiLeadingLiteral = leadingLiteral is { Length: > 0 } && IsAscii(leadingLiteral);
        // A choice at instruction zero cannot start a linear class window or
        // a repeat-prefix proof. Without a leading search or a single required
        // needle to share, there is no consumer for an interior literal.
        if (!hasAsciiLeadingLiteral && prefixes is null && requiredLiteral is null &&
            program is { RightToLeft: false, IsNonBacktracking: false,
                Instructions: [{ Kind: Utf8SliceInstructionKind.Fork, B: 0 }, ..] })
            return facts;
        var candidate = hasAsciiLeadingLiteral ? budget.EncodeUtf8(leadingLiteral!)
            : SelectAsciiCandidateLiteral(root, prefixes, budget);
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

    private static byte[] SelectAsciiCandidateLiteral(Utf8TreeNode root, byte[][]? alternatePrefixes, Utf8ConstructionBudget budget)
    {
        if (alternatePrefixes is [{ Length: > 0 } prefix])
            return IsAscii(prefix) ? prefix : [];

        // Leading literals were already screened. Check the interior fragment
        // before allocating UTF-8 for an ASCII-only candidate.
        return Utf8OwnedFindOptimizations.TryExtractLongestLiteral(root, budget) is { Length: > 0 } literal && IsAscii(literal)
            ? budget.EncodeUtf8(literal)
            : [];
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


    private static bool IsAscii(byte[] value)
    {
        foreach (var item in value)
        {
            Utf8ConstructionScope.Checkpoint();
            if (item > 0x7f) return false;
        }
        return true;
    }

    private static bool IsAscii(string value)
    {
        foreach (var ch in value)
        {
            Utf8ConstructionScope.Checkpoint();
            if (ch > 0x7F)
            {
                return false;
            }
        }

        return true;
    }

}
