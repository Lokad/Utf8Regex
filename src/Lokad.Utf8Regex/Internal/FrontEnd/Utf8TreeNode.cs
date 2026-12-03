namespace Lokad.Utf8Regex.Internal.FrontEnd;

// Owned regex parse-tree node: kind, options, payloads, and children.
// The parser and scalar/native preparation consumers borrow this
// representation; it carries grammar and lexical payloads, not BCL execution
// or per-node runtime parity facts.
internal sealed class Utf8TreeNode
{
    [Flags]
    private enum Traits : byte
    {
        None = 0,
        MatchCaseInsensitive = 1,
        CompactFoldedUtf8Run = 2,
        SourceAsciiLiteral = 4,
        UnboundedRepeat = 8,
        LiteralClassRepeatSequence = 16,
    }

    private readonly record struct ConstructionState(object? Children,
        Utf8TreeNodeKind Kind, RegexOptions Options, Traits NodeTraits, object? Payload, char Ch, int M, int N);

    public object? Children;

    private Utf8TreeNode(in ConstructionState state)
    {
        Children = state.Children;
        Kind = state.Kind;
        Options = state.Options;
        _traits = state.NodeTraits;
        _payload = state.Payload;
        Ch = state.Ch;
        M = state.M;
        N = state.N;
    }

    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options) =>
        CreatePayload(kind, options, '\0', null, 0, 0, null, LexicalTraits(options));

    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options, char ch) =>
        CreatePayload(kind, options, ch, null, 0, 0, null, LexicalTraits(options));

    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options, string? str) =>
        CreatePayload(kind, options, '\0', str, 0, 0, null, LexicalTraits(options));

    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options, Utf8ScalarClass scalarClass) =>
        CreatePayload(kind, options, '\0', scalarClass.Payload, 0, 0, null, LexicalTraits(options));

    internal static Utf8TreeNode CreateUtf8Literal(RegexOptions options, byte[] literal, bool isCompactFoldedUtf8Run = false) =>
        CreatePayload(Utf8TreeNodeKind.Multi, options & ~RegexOptions.IgnoreCase, '\0', literal, 0, 0, null,
            LexicalTraits(options) | (isCompactFoldedUtf8Run ? Traits.CompactFoldedUtf8Run : Traits.None));

    // The parser already checked this entire ASCII run. Reuse the two
    // otherwise unused operands of Multi to address the immutable source.
    internal static Utf8TreeNode CreateSourceAsciiLiteral(RegexOptions options, string source, int start, int length) =>
        CreatePayload(Utf8TreeNodeKind.Multi, options, '\0', source, start, length, null, Traits.SourceAsciiLiteral);

    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options, int m, int n) =>
        CreatePayload(kind, options, '\0', null, m, n, null, LexicalTraits(options));

    internal static Utf8TreeNode CreateLiteralClassRepeatSequence(RegexOptions options, Utf8TreeNode[] children) =>
        CreatePayload(Utf8TreeNodeKind.Concatenate, options, '\0', null, 0, 0, children,
            LexicalTraits(options) | Traits.LiteralClassRepeatSequence);

    private static Traits LexicalTraits(RegexOptions options) =>
        (options & RegexOptions.IgnoreCase) != 0 ? Traits.MatchCaseInsensitive : Traits.None;

    // Strings and children are borrowed here; their separate acquisition loans
    // are charged by their producers. The complete node and its retaining root
    // are admitted before the only constructor can run.
    internal static Utf8TreeNode Create(Utf8TreeNodeKind kind, RegexOptions options, char ch,
        string? str, int m, int n, object? children, bool matchCaseInsensitive)
        => CreatePayload(kind, options, ch, str, m, n, children,
            matchCaseInsensitive ? Traits.MatchCaseInsensitive : Traits.None);

    private static Utf8TreeNode CreatePayload(Utf8TreeNodeKind kind, RegexOptions options, char ch,
        object? payload, int m, int n, object? children, Traits traits)
    {
        if (n == int.MaxValue) traits |= Traits.UnboundedRepeat;
        var state = new ConstructionState(children, kind, options, traits, payload, ch, m, n);
        var budget = Utf8ConstructionScope.ActiveBudget;
        return budget is null ? CreateStandalone(in state) : Allocate(budget, in state);
    }

    private static Utf8TreeNode CreateStandalone(in ConstructionState state)
    {
        using var scope = Utf8ConstructionScope.Enter();
        var node = Allocate(scope.Budget, in state);
        scope.Complete();
        return node;
    }

    private static Utf8TreeNode Allocate(Utf8ConstructionBudget budget, in ConstructionState state)
    {
        // The caller's construction owns tree rollback. Refund a failed
        // individual acquisition before returning to that scope.
        var bytes = Math.Max(128ul, Utf8ConstructionBudget.ObjectBytes<ConstructionState>());
        budget.CheckBytes(bytes);
        budget.Checkpoint();
        budget.ReserveBytes(bytes);
        try { return new Utf8TreeNode(in state); }
        catch { budget.ReleaseBytes(bytes); throw; }
    }

    public Utf8TreeNodeKind Kind { get; set; }

    public RegexOptions Options { get; }

    private Traits _traits;

    // Execution retains the lexical fold flag even when structural analysis
    // consumes a partially expanded set and clears IgnoreCase on that node.
    internal bool MatchCaseInsensitive
    {
        get => (_traits & Traits.MatchCaseInsensitive) != 0;
        set => _traits = value ? _traits | Traits.MatchCaseInsensitive : _traits & ~Traits.MatchCaseInsensitive;
    }

    internal bool IsCompactFoldedUtf8Run => (_traits & Traits.CompactFoldedUtf8Run) != 0;
    internal bool IsSourceAsciiLiteral => (_traits & Traits.SourceAsciiLiteral) != 0;
    internal bool IsLiteralClassRepeatSequence => (_traits & Traits.LiteralClassRepeatSequence) != 0;

    private object? _payload;
    // Only unresolved numeric references and their repeat wrappers need an
    // upward link. They use themselves as the marker until attached.
    internal Utf8TreeNode? FixupParent => ReferenceEquals(_payload, this) ? null : _payload as Utf8TreeNode;

    internal void ExpectFixupParent()
    {
        System.Diagnostics.Debug.Assert(_payload is null);
        _payload = this;
    }

    internal void SetFixupParent(Utf8TreeNode parent)
    {
        if (_payload is Utf8TreeNode)
            _payload = parent;
    }

    internal void ClearFixupParent()
    {
        if (_payload is Utf8TreeNode)
            _payload = null;
    }

    internal Utf8ScalarClass? ScalarClass => Utf8ScalarClass.FromPayload(_payload);
    internal byte[]? LiteralUtf8 => _payload as byte[];
    internal bool HasLiteralText => _payload is string;
    internal ReadOnlyMemory<char> LiteralText => _payload is string text
        ? IsSourceAsciiLiteral ? text.AsMemory(M, N) : text.AsMemory()
        : default;
    public string? Str
    {
        get => IsSourceAsciiLiteral ? null : _payload as string;
        set => _payload = value;
    }

    public char Ch { get; set; }

    public int M { get; set; }

    public int N { get; set; }

    // Bound-only factories retain their internal int.MaxValue convention. The
    // parser records the actual grammar distinction before publishing a repeat;
    // numeric/octal fixups must copy this fact along with M/N.
    internal bool IsUnboundedRepeat
    {
        get => (_traits & Traits.UnboundedRepeat) != 0;
        set => _traits = value ? _traits | Traits.UnboundedRepeat : _traits & ~Traits.UnboundedRepeat;
    }

    public int ChildCount => Children switch
    {
        null => 0,
        Utf8TreeNode => 1,
        Utf8TreeNode[] nodes => nodes.Length,
        Utf8ConstructionBuffer<Utf8TreeNode> scratch => scratch.Count,
        _ => throw new InvalidOperationException("Unexpected child storage."),
    };

    public Utf8TreeNode Child(int index)
    {
        return Children switch
        {
            Utf8TreeNode child when index == 0 => child,
            Utf8TreeNode[] nodes => nodes[index],
            Utf8ConstructionBuffer<Utf8TreeNode> scratch => scratch[index],
            null => throw new ArgumentOutOfRangeException(nameof(index)),
            _ => throw new InvalidOperationException("Unexpected child storage."),
        };
    }

}
