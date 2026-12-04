using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

// Owned parse-tree container: root plus capture accounting, options, and scalar case behavior.
// Nodes are owned throughout; the owned parser builds them directly, so the
// parsed container passes directly to analysis with no provider conversion.
internal sealed class Utf8OwnedRegexTree
{
    private readonly record struct ConstructionState(Utf8TreeNode Root, RegexOptions Options, Utf8ScalarCaseBehavior CaseBehavior,
        Utf8CaptureCatalog? CaptureCatalog, bool UsesLiteralClassBracketSyntax, bool UsesIgnoreCase,
        Utf8RegexFeatures Features, (bool HasImpossibleAtom, bool SupportsFiniteLiteral) LiteralEligibility);

    internal static Utf8OwnedRegexTree Create(
        Utf8TreeNode root,
        RegexOptions options,
        Utf8ScalarCaseBehavior caseBehavior,
        Utf8CaptureCatalog? captureCatalog,
        bool usesLiteralClassBracketSyntax,
        bool usesIgnoreCase,
        Utf8RegexFeatures features,
        (bool HasImpossibleAtom, bool SupportsFiniteLiteral) literalEligibility)
    {
        using var scope = Utf8ConstructionScope.IsActive ? null : Utf8ConstructionScope.Enter();
        var tree = Utf8ConstructionScope.CurrentBudget.AllocateObject(new ConstructionState(root, options, caseBehavior, captureCatalog,
            usesLiteralClassBracketSyntax, usesIgnoreCase, features, literalEligibility), static state => new Utf8OwnedRegexTree(state));
        scope?.Complete();
        return tree;
    }

    private Utf8OwnedRegexTree(ConstructionState state)
    {
        Root = state.Root;
        Options = state.Options;
        CaseBehavior = state.CaseBehavior;
        CaptureCatalog = state.CaptureCatalog;
        UsesLiteralClassBracketSyntax = state.UsesLiteralClassBracketSyntax;
        UsesIgnoreCase = state.UsesIgnoreCase;
        Features = state.Features;
        LiteralEligibility = state.LiteralEligibility;
    }

    // The catalog represents the whole-match slot. The tree starts at the
    // actual pattern, so its capture nodes represent written captures.
    public Utf8TreeNode Root { get; }

    public RegexOptions Options { get; }

    internal Utf8ScalarCaseBehavior CaseBehavior { get; }

    internal Utf8CaptureCatalog? CaptureCatalog { get; }

    // PCRE2-INTEGRATION-POINT: retain parsed grammar facts for profile routing.
    internal bool UsesLiteralClassBracketSyntax { get; }

    internal bool UsesIgnoreCase { get; }

    internal Utf8RegexFeatures Features { get; }

    internal (bool HasImpossibleAtom, bool SupportsFiniteLiteral) LiteralEligibility { get; }
}
