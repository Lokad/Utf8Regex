using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;
using System.Text;
namespace Lokad.Utf8Regex.Internal.FrontEnd;


internal static class Utf8NativeExecutionAnalyzer
{
    private const int LiteralClassificationBlock = 2048;
    public static bool TryAnalyze(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, out Utf8RegexAnalysis analyzedRegex)
    {
        // The native classifiers admit exact literals, finite expansion and
        // literal tail assertions. Search hints for unbounded repeats are
        // derived separately when the scalar program is prepared.
        if (features.HasUnboundedRepeat)
        {
            analyzedRegex = default;
            return false;
        }
        var executionOptions = semanticRegex.ExecutionOptions;
        if (semanticRegex.RuntimeTree is { UsesIgnoreCase: true } foldedTree &&
            Utf8SliceCaseEquivalences.GetBehavior(foldedTree.Culture, executionOptions) != Utf8ScalarCaseBehavior.Invariant)
        {
            // Native invariant byte folds cannot stand in for construction-
            // culture scalar equivalence, including scoped inline options.
            analyzedRegex = default;
            return false;
        }
        var (hasImpossibleAtom, supportsFiniteLiteral) = semanticRegex.RuntimeTree?.LiteralEligibility ?? default;
        if (hasImpossibleAtom)
        {
            // Native byte plans must never encode an impossible literal as
            // U+FFFD. The owned scalar lowerer emits failure for these atoms,
            // including under zero repetition and alternative/assertion bodies.
            analyzedRegex = default;
            return false;
        }
        // Tentative literal analysis shares the caller's authority. A
        // rejected candidate returns its numeric reservations before the
        // finite-literal or owned scalar route prepares its own program.
        using var scope = Utf8ConstructionScope.IsActive ? null : Utf8ConstructionScope.Enter();
        var budget = Utf8ConstructionScope.CurrentBudget;
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var depth = budget.Depth;
        var accepted = false;
        budget.EnterDepth();
        try { accepted = TryAnalyzeLiteralTree(semanticRegex, features, executionOptions, budget, out analyzedRegex); }
        finally
        {
            budget.LeaveDepth();
            if (!accepted) budget.Rollback(slots, bytes, depth);
        }
        if (accepted ||
            supportsFiniteLiteral && TryAnalyzeFiniteLiteralTree(semanticRegex, features, executionOptions, out analyzedRegex))
        {
            scope?.Complete();
            return true;
        }

        analyzedRegex = default;
        return false;
    }

    private static bool TryAnalyzeLiteralTree(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, RegexOptions executionOptions,
        Utf8ConstructionBudget owner, out Utf8RegexAnalysis analyzedRegex)
    {
        if (!SupportsNativeLiteralOptions(executionOptions))
        {
            analyzedRegex = default;
            return false;
        }

        var body = semanticRegex.RuntimeTree?.Root;
        // A terminal backreference reads a matched capture, so the complete
        // sequence cannot use any of the literal or literal-assertion plans.
        if (body is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8TreeNode[] children } &&
            children is [.., { Kind: Utf8TreeNodeKind.Backreference }] && !owner.HasActiveCheckpoint)
        {
            analyzedRegex = default;
            return false;
        }

        // An unfolded leading class or boundary requires regex syntax.
        // Boundary wrapping takes at most three terms. A longer sequence
        // can only enter this literal lane with a tail assertion.
        if ((executionOptions & RegexOptions.IgnoreCase) == 0 &&
            body is { Kind: Utf8TreeNodeKind.Concatenate, ChildCount: >= 4 } &&
            body.Child(0) is { MatchCaseInsensitive: false, Kind: Utf8TreeNodeKind.Set or
                Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy or
                Utf8TreeNodeKind.Boundary or Utf8TreeNodeKind.NonBoundary } &&
            body.Child(body.ChildCount - 1).Kind != Utf8TreeNodeKind.PositiveLookaround)
        {
            owner.Checkpoint();
            analyzedRegex = default;
            return false;
        }

        var freeSpacing = (executionOptions & RegexOptions.IgnorePatternWhitespace) != 0;
        var hasExecutionPattern = semanticRegex.Pattern is not null;
        var executionPattern = semanticRegex.ExecutionPattern;
        if (hasExecutionPattern && IsPlainLiteral(executionPattern, freeSpacing))
        {
            return TryCreateLiteralAnalyzedRegex(semanticRegex, features, executionPattern, executionOptions, out analyzedRegex);
        }

        if (!hasExecutionPattern && semanticRegex.RuntimeTree is { } nativeTree &&
            TryGetNativeLiteralBranch(nativeTree.Root, executionOptions, out var nativeLiteral))
        {
            return TryCreateLiteralAnalyzedRegex(semanticRegex, features, nativeLiteral, executionOptions, out analyzedRegex);
        }

        // Named capture wrappers retain the same literal discovery. The
        // NonBacktracking admission proof separately excludes shared declarations
        // and scoped folding; offsets/results retain the owned scalar program.
        if ((executionOptions & RegexOptions.NonBacktracking) != 0 &&
            (executionOptions & RegexOptions.IgnoreCase) == 0 &&
            semanticRegex.RuntimeTree is { } literalTree &&
            TryGetLiteralBranchUtf8(literalTree.Root, owner, out var wrappedLiteral))
        {
            return TryCreateLiteralAnalyzedRegex(semanticRegex, features, wrappedLiteral, executionOptions, out analyzedRegex);
        }

        var leadingBoundary = Utf8BoundaryRequirement.None;
        var trailingBoundary = Utf8BoundaryRequirement.None;
        var boundaryAtom = body is { Kind: Utf8TreeNodeKind.Concatenate }
            ? GetBoundaryWrappedAtom(body, out leadingBoundary, out trailingBoundary)
            : null;
        if (TryExtractBoundaryWrappedLiteralTree(semanticRegex, boundaryAtom, out var boundaryLiteral))
        {
            return TryCreateLiteralAnalyzedRegex(
                semanticRegex,
                features,
                boundaryLiteral,
                executionOptions,
                out analyzedRegex,
                leadingBoundary: leadingBoundary,
                trailingBoundary: trailingBoundary);
        }

        if ((executionOptions & (RegexOptions.RightToLeft | RegexOptions.IgnoreCase)) == 0 &&
            TryExtractLiteralWithPositiveLiteralLookaheadTree(semanticRegex, out var lookaheadLiteral, out var trailingLiteralUtf8))
        {
            return TryCreateLiteralAnalyzedRegex(semanticRegex, features, lookaheadLiteral, executionOptions, out analyzedRegex, trailingLiteralUtf8: trailingLiteralUtf8);
        }

        if (hasExecutionPattern && TryExtractSingleCapturedLiteralPattern(executionPattern, freeSpacing, out var capturedLiteral))
        {
            return TryCreateLiteralAnalyzedRegex(semanticRegex, features, capturedLiteral, executionOptions, out analyzedRegex);
        }

        if ((executionOptions & (RegexOptions.RightToLeft | RegexOptions.IgnoreCase)) == 0 &&
            TryExtractLiteralAlternationWithPositiveLiteralLookaheadTree(semanticRegex, out var lookaheadAlternates, out var alternationTrailingLiteralUtf8, out var lookaheadAlternationSearchKind))
        {
            analyzedRegex = Utf8RegexAnalysis.Create(
                semanticRegex,
                features,
                new(lookaheadAlternationSearchKind)
                {
                    AlternateLiteralsUtf8 = lookaheadAlternates,
                    TrailingLiteralUtf8 = alternationTrailingLiteralUtf8,
                },
                NativeExecutionKind.ExactUtf8Literals);
            return true;
        }

        if ((executionOptions & RegexOptions.RightToLeft) == 0 &&
            (executionOptions & RegexOptions.IgnoreCase) != 0 &&
            hasExecutionPattern &&
            TryExtractPlainAsciiLiteralAlternationPattern(executionPattern, freeSpacing, out var ignoreCaseAlternateLiterals))
        {
            analyzedRegex = Utf8RegexAnalysis.Create(
                semanticRegex,
                features,
                new(Utf8SearchKind.AsciiFoldedByteLiterals) { AlternateLiteralsUtf8 = ignoreCaseAlternateLiterals },
                NativeExecutionKind.AsciiLiteralIgnoreCaseLiterals);
            return true;
        }

        if ((executionOptions & RegexOptions.RightToLeft) == 0 &&
            TryExtractUtf8LiteralAlternationTree(body is { Kind: Utf8TreeNodeKind.Concatenate } ? boundaryAtom : body,
                out var alternateLiterals))
        {
            var ignoreCase = (executionOptions & RegexOptions.IgnoreCase) != 0;
            var hasNonAscii = false;
            foreach (var literal in alternateLiterals)
            {
                owner.Checkpoint();
                hasNonAscii |= ContainsNonAscii(literal);
            }
            if (ignoreCase && hasNonAscii)
            {
                analyzedRegex = default;
                return false;
            }

            var searchKind = ignoreCase
                ? Utf8SearchKind.AsciiFoldedByteLiterals
                : !hasNonAscii
                    ? Utf8SearchKind.ExactAsciiLiterals
                    : Utf8SearchKind.ExactUtf8Literals;
            var executionKind = ignoreCase
                ? NativeExecutionKind.AsciiLiteralIgnoreCaseLiterals
                : NativeExecutionKind.ExactUtf8Literals;
            analyzedRegex = Utf8RegexAnalysis.Create(
                semanticRegex,
                features,
                new(searchKind)
                {
                    AlternateLiteralsUtf8 = alternateLiterals,
                    LeadingBoundary = leadingBoundary,
                    TrailingBoundary = trailingBoundary,
                },
                executionKind);
            return true;
        }

        analyzedRegex = default;
        return false;
    }

    private static bool TryGetNativeLiteralBranch(Utf8TreeNode node, RegexOptions options, out byte[] literal)
    {
        while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group && node.ChildCount == 1)
        {
            Utf8ConstructionScope.Checkpoint();
            node = node.Child(0);
        }
        if (node.Kind == Utf8TreeNodeKind.Empty || node.Kind == Utf8TreeNodeKind.Concatenate && node.ChildCount == 0)
        { literal = []; return true; }
        if (node.Kind == Utf8TreeNodeKind.Multi && node.LiteralUtf8 is { } bytes &&
            node.MatchCaseInsensitive == ((options & RegexOptions.IgnoreCase) != 0))
        {
            literal = bytes;
            return true;
        }
        literal = [];
        return false;
    }

    private static bool TryCreateLiteralAnalyzedRegex(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, byte[] literalUtf8, RegexOptions options,
        out Utf8RegexAnalysis analyzedRegex, byte[]? trailingLiteralUtf8 = null)
    {
        var ascii = IsPlainAsciiLiteral(literalUtf8);
        var folded = (options & RegexOptions.IgnoreCase) != 0;
        if (folded && !ascii) { analyzedRegex = default; return false; }
        var kind = folded ? NativeExecutionKind.AsciiLiteralIgnoreCase :
            ascii ? NativeExecutionKind.ExactAsciiLiteral : NativeExecutionKind.ExactUtf8Literal;
        analyzedRegex = Utf8RegexAnalysis.CreateLiteral(semanticRegex,
            features, Utf8FrontEndSearchAnalyzer.AnalyzeLiteral(literalUtf8, kind, trailingLiteralUtf8 ?? [],
                Utf8BoundaryRequirement.None, Utf8BoundaryRequirement.None), kind, literalUtf8);
        return true;
    }

    private static bool IsPlainAsciiLiteral(ReadOnlySpan<byte> bytes)
    {
        Utf8ConstructionScope.Checkpoint();
        for (var offset = 0; offset < bytes.Length;)
        {
            if (offset != 0) Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(LiteralClassificationBlock, bytes.Length - offset);
            foreach (var value in bytes.Slice(offset, length))
                if (value > 0x7f || Utf8RegexSyntax.IsRegexMetaCharacter((char)value)) return false;
            offset += length;
        }
        return true;
    }

    private static bool ContainsNonAscii(ReadOnlySpan<byte> bytes)
    {
        // Callers already check interruption before the first block.
        for (var offset = 0; offset < bytes.Length;)
        {
            if (offset != 0) Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(LiteralClassificationBlock, bytes.Length - offset);
            if (!Ascii.IsValid(bytes.Slice(offset, length))) return true;
            offset += length;
        }
        return false;
    }

    private static bool TryCreateLiteralAnalyzedRegex(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, ReadOnlySpan<char> literalPattern, RegexOptions executionOptions,
        out Utf8RegexAnalysis analyzedRegex, byte[]? trailingLiteralUtf8 = null,
        Utf8BoundaryRequirement leadingBoundary = Utf8BoundaryRequirement.None,
        Utf8BoundaryRequirement trailingBoundary = Utf8BoundaryRequirement.None)
    {
        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget; owner.EnterDepth();
        try
        {
            if ((executionOptions & RegexOptions.IgnoreCase) != 0 &&
                !IsPlainAsciiLiteral(literalPattern))
            {
                analyzedRegex = default;
                return false;
            }

            var literalUtf8 = owner.EncodeUtf8(literalPattern);
            var executionKind = (executionOptions & RegexOptions.IgnoreCase) != 0
                ? NativeExecutionKind.AsciiLiteralIgnoreCase
                : IsPlainAsciiLiteral(literalPattern)
                    ? NativeExecutionKind.ExactAsciiLiteral
                    : NativeExecutionKind.ExactUtf8Literal;

            analyzedRegex = Utf8RegexAnalysis.CreateLiteral(
                semanticRegex,
                features,
                Utf8FrontEndSearchAnalyzer.AnalyzeLiteral(literalUtf8, executionKind, trailingLiteralUtf8 ?? [], leadingBoundary, trailingBoundary),
                executionKind,
                literalUtf8);
            construction.Complete();
            return true;
        }
        finally { owner.LeaveDepth(); }
    }

    private static bool TryAnalyzeFiniteLiteralTree(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, RegexOptions executionOptions, out Utf8RegexAnalysis analyzedRegex)
    {
        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget; owner.EnterDepth();
        try
        {
            if (!SupportsNativeOptions(executionOptions) || semanticRegex.Pattern is not null && IsPlainLiteral(semanticRegex.ExecutionPattern))
            {
                analyzedRegex = default;
                return false;
            }

            if (Utf8FiniteLiteralLowerer.TryCreateLiteralBranches(semanticRegex, executionOptions, out var literalBranches))
            {
                if (literalBranches.Length == 1)
                {
                    var bytes = literalBranches[0];
                    var plainAscii = IsPlainAsciiLiteral(bytes);
                    var folded = (executionOptions & RegexOptions.IgnoreCase) != 0;
                    if (folded && !plainAscii) { analyzedRegex = default; return false; }
                    var kind = folded ? NativeExecutionKind.AsciiLiteralIgnoreCase :
                        plainAscii ? NativeExecutionKind.ExactAsciiLiteral : NativeExecutionKind.ExactUtf8Literal;
                    analyzedRegex = Utf8RegexAnalysis.CreateLiteral(semanticRegex, features,
                        Utf8FrontEndSearchAnalyzer.AnalyzeLiteral(bytes, kind), kind, bytes);
                    owner.ReleaseArray(literalBranches, false);
                    construction.Complete(); return true;
                }

                // Scalar regex alternatives preserve ordered repetition. A longest-
                // match automaton cannot substitute for mixed-length ordered choices
                // (e.g. (a|ab){2,3} on abab). Keep those on owned ordered execution;
                // uniform sets and small direct sets preserve the same selection.
                if (literalBranches.Length >= Search.PreparedMultiLiteralSearch.AutomatonThreshold)
                {
                    var firstBranchLength = literalBranches[0].Length;
                    for (var branchIndex = 1; branchIndex < literalBranches.Length; branchIndex++)
                    {
                        owner.Checkpoint();
                        if (literalBranches[branchIndex].Length != firstBranchLength)
                        {
                            analyzedRegex = default;
                            return false;
                        }
                    }
                }

                var ignoreCase = (executionOptions & RegexOptions.IgnoreCase) != 0;
                analyzedRegex = Utf8RegexAnalysis.Create(
                    semanticRegex,
                    features,
                    new(ignoreCase ? Utf8SearchKind.AsciiFoldedByteLiterals : Utf8SearchKind.ExactAsciiLiterals)
                    { AlternateLiteralsUtf8 = literalBranches },
                    ignoreCase ? NativeExecutionKind.AsciiLiteralIgnoreCaseLiterals : NativeExecutionKind.ExactUtf8Literals);
                construction.Complete();
                return true;
            }

            analyzedRegex = default;
            return false;
        }
        finally { owner.LeaveDepth(); }
    }

    private static bool SupportsNativeOptions(RegexOptions options)
    {
        var allowedOptions =
            RegexOptions.CultureInvariant |
            RegexOptions.IgnoreCase |
            RegexOptions.Multiline |
            RegexOptions.Singleline |
            RegexOptions.ExplicitCapture |
            RegexOptions.IgnorePatternWhitespace;
        if ((options & ~allowedOptions) != 0)
        {
            return false;
        }

        return (options & RegexOptions.IgnoreCase) == 0 || (options & RegexOptions.CultureInvariant) != 0;
    }

    private static bool TryExtractLiteralWithPositiveLiteralLookaheadTree(
        Utf8SemanticRegex semanticRegex, out byte[] literal, out byte[] trailingLiteralUtf8)
    {
        literal = []; trailingLiteralUtf8 = [];
        if (semanticRegex.RuntimeTree?.Root is not { } body || GetPositiveTailLookahead(body) is not { } lookahead)
            return false;

        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget;
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.Checkpoint();
        if (!TryGetNativeLookaheadLiteralUtf8(lookahead, out var trailingLiteral)) return false;
        owner.LeaveDepth();
        using var bytes = Utf8ConstructionBuffer<byte>.Create(owner);
        for (var index = 0; index < body.ChildCount - 1; index++)
        {
            owner.Checkpoint();
            if (!TryGetNativeLookaheadLiteralUtf8(body.Child(index), out var part))
                return false;
            bytes.AddRange(part);
        }
        literal = bytes.Take();
        if (literal.Length == 0) return false;
        owner.LeaveDepth();
        if (!IsNativeLiteralExecutionPattern(semanticRegex) || trailingLiteral.Length == 0) return false;
        trailingLiteralUtf8 = trailingLiteral;
        owner.LeaveDepth();
        construction.Complete(); return true;
    }

    private static bool TryExtractLiteralAlternationWithPositiveLiteralLookaheadTree(
        Utf8SemanticRegex semanticRegex, out byte[][] alternateLiteralsUtf8, out byte[] trailingLiteralUtf8, out Utf8SearchKind searchKind)
    {
        alternateLiteralsUtf8 = []; trailingLiteralUtf8 = []; searchKind = default;
        if (semanticRegex.RuntimeTree?.Root is not { ChildCount: 2 } body || GetPositiveTailLookahead(body) is not { } lookahead)
            return false;

        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget;
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.Checkpoint();
        if (!TryGetNativeLookaheadLiteralUtf8(lookahead, out var trailingLiteral)) return false;
        owner.LeaveDepth();
        owner.LeaveDepth();
        if (!TryUnwrapLiteralAlternation(body.Child(0), owner, out var literalTexts) ||
            literalTexts.Length <= 1 || !IsNativeLiteralExecutionPattern(semanticRegex)) return false;
        var hasNonAscii = false;
        for (var index = 0; index < literalTexts.Length; index++)
        {
            owner.Checkpoint();
            var bytes = literalTexts[index];
            if (bytes.Length == 0) return false;
            owner.Checkpoint();
            hasNonAscii |= ContainsNonAscii(bytes);
        }
        trailingLiteralUtf8 = trailingLiteral;
        if (trailingLiteralUtf8.Length == 0) return false;
        searchKind = hasNonAscii ? Utf8SearchKind.ExactUtf8Literals : Utf8SearchKind.ExactAsciiLiterals;
        alternateLiteralsUtf8 = literalTexts;
        owner.LeaveDepth();
        construction.Complete(); return true;
    }

    private static Utf8TreeNode? GetPositiveTailLookahead(Utf8TreeNode body)
    {
        if (body.Kind != Utf8TreeNodeKind.Concatenate || body.ChildCount < 2) return null;
        var lookahead = body.Child(body.ChildCount - 1);
        return lookahead is { Kind: Utf8TreeNodeKind.PositiveLookaround, ChildCount: 1 } &&
            (lookahead.Options & RegexOptions.RightToLeft) == 0 ? lookahead.Child(0) : null;
    }

    private static bool TryGetNativeLookaheadLiteralUtf8(Utf8TreeNode node, out byte[] literal)
    {
        if (node.Kind == Utf8TreeNodeKind.Multi && node.LiteralUtf8 is { } bytes)
        { literal = bytes; return true; }
        if (node.Kind == Utf8TreeNodeKind.Multi && node.HasLiteralText)
        {
            // Text already belongs to the tree. Preserve the literal visit's
            // depth and poll before encoding into the enclosing proof's owner.
            var owner = Utf8ConstructionScope.CurrentBudget;
            owner.EnterDepth();
            try { owner.Checkpoint(); }
            finally { owner.LeaveDepth(); }
            var borrowed = node.LiteralText.Span;
            literal = node.IsSourceAsciiLiteral ? owner.EncodeUtf8(borrowed, borrowed.Length) : owner.EncodeUtf8(borrowed);
            return true;
        }
        using var construction = Utf8ConstructionScope.Enter();
        if (!TryGetLiteralText(node, out var text))
        { literal = []; return false; }
        literal = construction.Budget.EncodeUtf8(text);
        construction.Complete(); return true;
    }

    private static bool SupportsNativeLiteralOptions(RegexOptions options)
    {
        var allowedOptions =
            RegexOptions.CultureInvariant |
            RegexOptions.IgnoreCase |
            RegexOptions.IgnorePatternWhitespace |
            RegexOptions.RightToLeft |
            // Literal discovery has no backtracking choices or repeated capture
            // history. The same native result therefore serves NonBacktracking;
            // unsupported syntax/option combinations retain constructor validation.
            RegexOptions.NonBacktracking;
        if ((options & ~allowedOptions) != 0)
        {
            return false;
        }

        return (options & RegexOptions.IgnoreCase) == 0 || (options & RegexOptions.CultureInvariant) != 0;
    }

    private static bool IsPlainAsciiLiteral(ReadOnlySpan<char> pattern)
    {
        Utf8ConstructionScope.Checkpoint();
        for (var offset = 0; offset < pattern.Length;)
        {
            if (offset != 0) Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(LiteralClassificationBlock, pattern.Length - offset);
            foreach (var ch in pattern.Slice(offset, length))
                if (ch > 0x7F || Utf8RegexSyntax.IsRegexMetaCharacter(ch)) return false;
            offset += length;
        }

        return true;
    }

    private static bool IsPlainLiteral(ReadOnlySpan<char> pattern, bool freeSpacing = false)
    {
        Utf8ConstructionScope.Checkpoint();
        for (var offset = 0; offset < pattern.Length;)
        {
            if (offset != 0) Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(LiteralClassificationBlock, pattern.Length - offset);
            foreach (var ch in pattern.Slice(offset, length))
                if (Utf8RegexSyntax.IsRegexMetaCharacter(ch) || freeSpacing && IsFreeSpacingSyntax(ch)) return false;
            offset += length;
        }

        return true;
    }

    internal static bool TryExtractSingleCapturedLiteralPattern(ReadOnlySpan<char> pattern, bool freeSpacing, out ReadOnlySpan<char> literal)
    {
        literal = default;
        var owner = Utf8ConstructionScope.CurrentBudget;
        owner.EnterDepth();
        try
        {
            owner.Checkpoint();
            if (pattern.Length < 3 || pattern[0] != '(' || pattern[^1] != ')') return false;
            var inner = pattern[1..^1];
            if (!IsPlainLiteral(inner, freeSpacing)) return false;
            literal = inner;
            return true;
        }
        finally { owner.LeaveDepth(); }
    }

    private static bool TryExtractUtf8LiteralAlternationTree(
        Utf8TreeNode? atom, out byte[][] alternateLiteralsUtf8)
    {
        alternateLiteralsUtf8 = [];
        if (atom is null || atom.Kind is not (Utf8TreeNodeKind.Alternate or Utf8TreeNodeKind.Set or Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group))
            return false;

        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget;
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.Checkpoint();
        if (!TryUnwrapLiteralAlternation(atom, owner, out var literals) || literals.Length <= 1) return false;
        owner.LeaveDepth();
        for (var index = 0; index < literals.Length; index++)
        {
            owner.Checkpoint();
            if (literals[index].Length == 0) return false;
        }
        alternateLiteralsUtf8 = literals;
        owner.LeaveDepth();
        construction.Complete();
        return true;
    }

    internal static bool TryExtractPlainAsciiLiteralAlternationPattern(ReadOnlySpan<char> pattern, bool freeSpacing, out byte[][] alternateLiteralsUtf8)
    {
        alternateLiteralsUtf8 = [];
        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget; owner.EnterDepth();
        try
        {
            owner.Checkpoint();
            if (pattern.Length == 0 || pattern[0] == '|' || pattern[^1] == '|') return false;
            var count = 1; var length = 0;
            for (var offset = 0; offset < pattern.Length;)
            {
                if (offset != 0) owner.Checkpoint();
                var blockLength = Math.Min(LiteralClassificationBlock, pattern.Length - offset);
                foreach (var value in pattern.Slice(offset, blockLength))
                {
                    if (value == '|')
                    { if (length == 0) return false; count++; length = 0; }
                    else
                    {
                        if (value > 0x7f || Utf8RegexSyntax.IsRegexMetaCharacter(value) || freeSpacing && IsFreeSpacingSyntax(value))
                            return false;
                        length++;
                    }
                }
                offset += blockLength;
            }
            if (count <= 1) return false;
            var result = owner.AllocateArray<byte[]>(count, false);
            var start = 0; var index = 0;
            for (var offset = 0; offset <= pattern.Length; offset++)
            {
                owner.Checkpoint();
                if (offset < pattern.Length && pattern[offset] != '|') continue;
                result[index++] = owner.EncodeUtf8(pattern[start..offset]);
                start = offset + 1;
            }
            alternateLiteralsUtf8 = result; construction.Complete(); return true;
        }
        finally { owner.LeaveDepth(); }
    }

    private static bool TryUnwrapLiteralAlternation(Utf8TreeNode node, Utf8ConstructionBudget owner, out byte[][] literals)
    {
        literals = [];
        var depth = owner.Depth;
        owner.EnterDepth();
        try
        {
            while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group && node.ChildCount == 1)
            {
                owner.Checkpoint();
                node = node.Child(0);
                owner.EnterDepth();
            }
            owner.Checkpoint();
            // Two unfolded scalar members are a complete UTF-8 literal pair.
            // ASCII classes keep their existing lowering.
            if (!(node.Kind == Utf8TreeNodeKind.Set && !node.MatchCaseInsensitive &&
                TryGetScalarClassLiteralPair(node.ScalarClass, owner, out literals)))
            {
                if (node.Kind != Utf8TreeNodeKind.Alternate) return false;
                var result = owner.AllocateArray<byte[]>(node.ChildCount, false);
                for (var index = 0; index < result.Length; index++)
                {
                    owner.Checkpoint();
                    if (!TryGetLiteralBranchUtf8(node.Child(index), owner, out result[index])) return false;
                }
                literals = result;
            }
            return true;
        }
        // The enclosing proof owns the result and releases loans on failure.
        finally { owner.Rollback(owner.Reserved, owner.ReservedBytes, depth); }
    }

    private static bool TryGetScalarClassLiteralPair(Utf8ScalarClass? scalarClass, Utf8ConstructionBudget owner, out byte[][] literals)
    {
        literals = [];
        if (scalarClass is not { } definition) return false;
        var data = definition.Data;
        // Canonical positive ranges only: no negation, predicates or subtraction.
        if (data.Length < 5 || data[0] != 0 || data[2] != 0 ||
            data[1] is not (2 or 4) || data.Length != 3 + data[1]) return false;
        Span<int> scalars = stackalloc int[2];
        var count = 0;
        for (var index = 3; index < data.Length; index += 2)
        {
            for (var scalar = data[index]; scalar < data[index + 1]; scalar++)
            {
                owner.Checkpoint();
                if (count == scalars.Length || !Rune.IsValid(scalar)) return false;
                scalars[count++] = scalar;
            }
        }
        if (count != 2 || scalars[0] < 128 && scalars[1] < 128) return false;
        var result = owner.AllocateArray<byte[]>(2, false);
        for (var index = 0; index < result.Length; index++)
        {
            var rune = new Rune(scalars[index]);
            var bytes = owner.AllocateArray<byte>(rune.Utf8SequenceLength, false);
            rune.EncodeToUtf8(bytes);
            result[index] = bytes;
        }
        literals = result;
        return true;
    }

    private static bool TryGetLiteralBranchUtf8(Utf8TreeNode node, Utf8ConstructionBudget owner, out byte[] literal)
    {
        literal = [];
        // The unwrap only borrows tree nodes. Encoding owns its failure
        // cleanup, and the alternation owns rollback of completed branches.
        var depth = owner.Depth;
        owner.EnterDepth();
        try
        {
            while (node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group && node.ChildCount == 1)
            {
                owner.Checkpoint();
                node = node.Child(0);
                owner.EnterDepth();
            }
            owner.Checkpoint();
            return (node.Kind is Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi) &&
                TryGetNativeLookaheadLiteralUtf8(node, out literal);
        }
        finally { owner.Rollback(owner.Reserved, owner.ReservedBytes, depth); }
    }

    private static bool TryExtractBoundaryWrappedLiteralTree(
        Utf8SemanticRegex semanticRegex, Utf8TreeNode? atom, out string literal)
    {
        literal = string.Empty;
        if (atom is not ({ Kind: Utf8TreeNodeKind.One } or { Kind: Utf8TreeNodeKind.Multi, HasLiteralText: true }))
            return false;

        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget;
        owner.EnterDepth();
        owner.Checkpoint();
        owner.EnterDepth();
        owner.EnterDepth();
        owner.Checkpoint();
        if (!TryGetLiteralText(atom, out var matchedLiteral) || matchedLiteral.Length == 0) return false;
        owner.LeaveDepth();
        if (!IsNativeLiteralExecutionPattern(semanticRegex)) return false;
        owner.LeaveDepth();
        owner.LeaveDepth();
        literal = matchedLiteral;
        construction.Complete();
        return true;
    }

    private static Utf8TreeNode? GetBoundaryWrappedAtom(
        Utf8TreeNode body, out Utf8BoundaryRequirement leading, out Utf8BoundaryRequirement trailing)
    {
        leading = trailing = Utf8BoundaryRequirement.None;
        if (body.ChildCount is not (2 or 3)) return null;

        var first = body.Child(0);
        if (TryGetBoundaryRequirement(first.Kind, out leading))
        {
            if (body.ChildCount == 3 && !TryGetBoundaryRequirement(body.Child(2).Kind, out trailing)) return null;
            return body.Child(1);
        }
        return body.ChildCount == 2 && TryGetBoundaryRequirement(body.Child(1).Kind, out trailing) ? first : null;
    }

    private static bool TryGetBoundaryRequirement(Utf8TreeNodeKind kind, out Utf8BoundaryRequirement requirement)
    {
        requirement = kind switch
        {
            Utf8TreeNodeKind.Boundary => Utf8BoundaryRequirement.Boundary,
            Utf8TreeNodeKind.NonBoundary => Utf8BoundaryRequirement.NonBoundary,
            _ => Utf8BoundaryRequirement.None
        };

        return requirement != Utf8BoundaryRequirement.None;
    }



    private static bool TryGetLiteralText(Utf8TreeNode node, out string literal)
    {
        using var construction = Utf8ConstructionScope.Enter();
        var owner = construction.Budget; owner.EnterDepth();
        try
        {
            owner.Checkpoint();
            switch (node.Kind)
            {
                case Utf8TreeNodeKind.One:
                    literal = owner.CopyText([node.Ch]); construction.Complete(); return true;
                case Utf8TreeNodeKind.Multi when node.HasLiteralText:
                    literal = node.Str ?? owner.CopyText(node.LiteralText.Span);
                    construction.Complete(); return true;
                default:
                    literal = string.Empty; return false;
            }
        }
        finally { owner.LeaveDepth(); }
    }

    private static bool IsNativeLiteralExecutionPattern(Utf8SemanticRegex semanticRegex)
    {
        // Native literals have already been resolved by the authoritative tree;
        // no source text is needed for this conservative raw-text eligibility check.
        if (semanticRegex.Pattern is null) return true;
        var executionPattern = semanticRegex.ExecutionPattern;
        Utf8ConstructionScope.Checkpoint();
        if ((semanticRegex.ExecutionOptions & RegexOptions.IgnorePatternWhitespace) == 0)
        {
            return true;
        }

        for (var offset = 0; offset < executionPattern.Length;)
        {
            if (offset != 0) Utf8ConstructionScope.Checkpoint();
            var length = Math.Min(LiteralClassificationBlock, executionPattern.Length - offset);
            foreach (var ch in executionPattern.Slice(offset, length))
                if (IsFreeSpacingSyntax(ch)) return false;
            offset += length;
        }

        return true;
    }

    private static bool IsFreeSpacingSyntax(char ch) => char.IsWhiteSpace(ch) || ch == '#';
}
