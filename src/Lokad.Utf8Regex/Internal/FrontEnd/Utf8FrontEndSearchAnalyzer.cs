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

        // A single captured category and its reference can supply a width
        // but no literal candidate. The complete scalar shape rules out
        // alternate prefixes and anchors before the tree walks.
        if (program is { ReadsCaptures: true, Instructions:
            [ { Kind: Utf8SliceInstructionKind.CaptureStart },
              { Kind: Utf8SliceInstructionKind.CategorySet or Utf8SliceInstructionKind.Shorthand },
              { Kind: Utf8SliceInstructionKind.CaptureEnd },
              { Kind: Utf8SliceInstructionKind.Backref },
              { Kind: Utf8SliceInstructionKind.Accept } ] } && !budget.HasActiveCheckpoint)
            return facts;

        // Keep search priority and prepare each candidate only when it can be used.
        if (TrySelectTrailingFixedLengthAnchor(root, width, out var trailingKind))
            return facts with { Kind = trailingKind };

        if (fixedLiteral is { Node.LiteralText: { Length: > 1 } fixedText } &&
            PrepareAsciiLiteral(fixedText, requiredLiteral, budget) is { Length: > 0 } fixedBytes)
            return facts with { Kind = Utf8SearchKind.FixedDistanceAsciiLiteral, LiteralUtf8 = fixedBytes };

        byte[][]? prefixes = null;
        byte[] candidate;
        if (!budget.HasActiveCheckpoint &&
            requiredLiteral is [< 0x80 and var firstByte] &&
            root is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8TreeNode[] children } &&
            children is [{ Kind: Utf8TreeNodeKind.One, MatchCaseInsensitive: false } first, var following, ..] &&
            first.Ch == firstByte && Utf8OwnedPrefixFamilies.IsStoppedClass(following))
        {
            // The class stops the leading run and the prefix family requires
            // two scalars. Keep the two admitted traversal depths and share
            // the already admitted byte instead of creating a temporary string.
            budget.EnterDepth();
            try
            {
                budget.EnterDepth();
                budget.LeaveDepth();
            }
            finally { budget.LeaveDepth(); }
            candidate = requiredLiteral;
        }
        else
        {
            prefixes = Utf8OwnedFindOptimizations.FindAlternatePrefixes(root, tree.Options, budget);
            if (!invariantIgnoreCase && prefixes is { Length: > 1 })
            {
                var kind = prefixes.Any(static literal => literal.Any(static b => b > 0x7F))
                    ? Utf8SearchKind.ExactUtf8Literals
                    : Utf8SearchKind.ExactAsciiLiterals;
                return facts with { Kind = kind, AlternateLiteralsUtf8 = prefixes, CanGuideFallbackStarts = CanGuideFallbackStarts(options) };
            }

            var leadingLiteral = Utf8OwnedFindOptimizations.TryExtractLeadingLiteral(root, budget);
            candidate = PrepareAsciiLiteral(leadingLiteral, requiredLiteral, budget);
        }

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
        var wholeBoundary = GetBoundaryRequirement(body.Kind);
        if (wholeBoundary != Utf8BoundaryRequirement.None)
        {
            leadingBoundary = wholeBoundary;
            trailingBoundary = wholeBoundary;
            return;
        }

        if (body.Kind != Utf8TreeNodeKind.Concatenate) return;
        var count = body.ChildCount;
        var start = 0;
        var firstBoundary = Utf8BoundaryRequirement.None;
        for (; start < count; start++)
        {
            var kind = body.Child(start).Kind;
            firstBoundary = GetBoundaryRequirement(kind);
            if (firstBoundary != Utf8BoundaryRequirement.None) break;
            if (kind is not Utf8TreeNodeKind.Bol and
                not Utf8TreeNodeKind.Eol and
                not Utf8TreeNodeKind.Beginning and
                not Utf8TreeNodeKind.Start)
            {
                return;
            }
        }

        for (var end = count - 1; end >= start; end--)
        {
            var kind = body.Child(end).Kind;
            var lastBoundary = GetBoundaryRequirement(kind);
            if (lastBoundary != Utf8BoundaryRequirement.None)
            {
                leadingBoundary = firstBoundary;
                trailingBoundary = lastBoundary;
                return;
            }
            if (kind is not Utf8TreeNodeKind.Bol and
                not Utf8TreeNodeKind.Eol and
                not Utf8TreeNodeKind.End and
                not Utf8TreeNodeKind.EndZ)
            {
                return;
            }
        }
    }

    private static Utf8BoundaryRequirement GetBoundaryRequirement(Utf8TreeNodeKind kind) => kind switch
    {
        Utf8TreeNodeKind.Boundary => Utf8BoundaryRequirement.Boundary,
        Utf8TreeNodeKind.NonBoundary => Utf8BoundaryRequirement.NonBoundary,
        _ => Utf8BoundaryRequirement.None,
    };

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
