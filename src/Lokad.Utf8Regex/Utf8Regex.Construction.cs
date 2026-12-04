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
        Utf8ConstructionPattern pattern, RegexOptions options, Utf8ConstructionBudget budget, bool prepareRuntime,
        bool infiniteTimeout, out Utf8TreeNode? root, out bool hasScalarBoundaryLiterals,
        Utf8BoundedProgramEmitter.Compilation proofCompilation)
    {
        budget.EnterDepth();
        try
        {
            var effectiveOptions = Utf8RegexSyntax.NormalizeNonSemanticOptions(options);
            var prepared = Utf8FrontEnd.Compile(pattern, effectiveOptions, options, out root, out var executionPatternOffset,
                proofCompilation, budget);
            var kind = Utf8CompiledEngineSelector.Select(prepared);
            var program = prepared.ScalarProgram;
            hasScalarBoundaryLiterals = prepared.HasLiteralPlan && HasScalarBoundaryLiteralSearch(prepared, program, options);
            // The installed counter and its exact verifier cover discovery and
            // Count. Controlled operations still have the owned scalar program.
            var packedBoundaryOnly = infiniteTimeout && hasScalarBoundaryLiterals &&
                prepared.SearchPlan.BoundaryFamilyCounter is not null &&
                program is { GroupCount: 0, IsNonBacktracking: false };
            // The scalar program owns any compiled anchored verifier. Fixed
            // numeric policies can use it without a separate literal runtime.
            var runtime = prepareRuntime && kind != Utf8CompiledEngineKind.FallbackRegex && !packedBoundaryOnly
                ? Utf8LiteralCompiledEngineRuntime.Create(kind, prepared, options,
                    pattern.IsUtf8 ? null : pattern.Text, executionPatternOffset) : null;
            var captures = program.CaptureCatalog ??
                throw new InvalidOperationException("Owned preparation must produce capture metadata.");
            budget.Checkpoint();
            return (prepared, kind, runtime, captures);
        }
        finally { budget.LeaveDepth(); }
    }
}
