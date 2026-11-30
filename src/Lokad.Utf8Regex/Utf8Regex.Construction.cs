using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Planning;

namespace Lokad.Utf8Regex;

/// <summary>Coarse admission for fixed construction metadata.</summary>
public sealed partial class Utf8Regex
{
    // One conservative allowance covers the regex's fixed metadata and
    // the four literal-sized frontend arrays; no per-helper collector is needed.
    internal const ulong ProgramFixedMetadataBytes = 16 * 1024;

    private static (Utf8PreparedRegex Prepared, Utf8CompiledEngineKind Kind,
        Utf8LiteralCompiledEngineRuntime? Runtime, Utf8CaptureCatalog Captures) CompileProgram(
        Utf8ConstructionPattern pattern, RegexOptions options, bool prepareRuntime,
        out Utf8TreeNode? root, Utf8BoundedProgramEmitter.Compilation proofCompilation)
    {
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            var effectiveOptions = Utf8RegexSyntax.NormalizeNonSemanticOptions(options);
            var prepared = Utf8FrontEnd.Compile(pattern, effectiveOptions, options, out root, proofCompilation);
            var kind = Utf8CompiledEngineSelector.Select(prepared);
            // The scalar program owns any compiled anchored verifier. Fixed
            // numeric policies can use it without a separate literal runtime.
            var runtime = prepareRuntime && kind != Utf8CompiledEngineKind.FallbackRegex
                ? Utf8LiteralCompiledEngineRuntime.Create(kind, prepared, (options & RegexOptions.RightToLeft) != 0) : null;
            var captures = prepared.SemanticRegex.CaptureCatalog ??
                throw new InvalidOperationException("Owned preparation must produce capture metadata.");
            budget.Checkpoint();
            scope.Complete();
            return (prepared, kind, runtime, captures);
        }
        finally { budget.LeaveDepth(); }
    }
}
