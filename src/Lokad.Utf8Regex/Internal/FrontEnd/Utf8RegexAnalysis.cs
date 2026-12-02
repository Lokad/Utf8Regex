using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Planning;
namespace Lokad.Utf8Regex.Internal.FrontEnd;

internal readonly struct Utf8RegexAnalysis
{
    private Utf8RegexAnalysis(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, in Utf8SearchFacts searchFacts,
        NativeExecutionKind executionKind, byte[]? literalUtf8, bool needsFallbackSearchFacts = false)
    {
        SemanticRegex = semanticRegex;
        Features = features;
        SearchFacts = searchFacts;
        ExecutionKind = executionKind;
        LiteralUtf8 = literalUtf8;
        NeedsFallbackSearchFacts = needsFallbackSearchFacts;
    }

    public Utf8SemanticRegex SemanticRegex { get; }


    public Utf8RegexFeatures Features { get; }

    public readonly Utf8SearchFacts SearchFacts;

    public NativeExecutionKind ExecutionKind { get; }

    public byte[]? LiteralUtf8 { get; }
    internal bool NeedsFallbackSearchFacts { get; }

    internal static Utf8RegexAnalysis DeferFallback(Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features) =>
        new(semanticRegex, features, default, NativeExecutionKind.FallbackRegex, null, needsFallbackSearchFacts: true);

    public static Utf8RegexAnalysis Create(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, in Utf8SearchFacts searchFacts, NativeExecutionKind executionKind)
        => new(semanticRegex, features, searchFacts, executionKind, null);

    public static Utf8RegexAnalysis CreateLiteral(
        Utf8SemanticRegex semanticRegex, Utf8RegexFeatures features, in Utf8SearchFacts searchFacts, NativeExecutionKind executionKind, byte[] literalUtf8)
        => new(semanticRegex, features, searchFacts, executionKind, literalUtf8);
}
