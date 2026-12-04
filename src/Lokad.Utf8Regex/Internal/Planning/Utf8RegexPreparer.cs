using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Internal.Planning;

internal static class Utf8RegexPreparer
{
    internal static Utf8PreparedRegex PrepareSettledRoot(string pattern, Utf8OwnedTreeParser.SettledRootSequence root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var leading = pattern.AsSpan(0, root.LeadingLength);
            var trailing = pattern.AsSpan(root.TrailingOffset, pattern.Length - root.TrailingOffset - (root.WordBoundaries ? 2 : 0));
            var program = Utf8SliceLowerer.LowerSettledRoot(leading, root, trailing, proofCompilation, budget);

            // A class-led sequence uses the final literal for both searches.
            // A fixed prefix stays the candidate; the longest literal is required.
            var required = trailing.Length > leading.Length ? budget.EncodeUtf8(trailing, trailing.Length) :
                budget.EncodeUtf8(leading, leading.Length);
            var candidate = leading.IsEmpty || leading.Length >= trailing.Length
                ? required : budget.EncodeUtf8(leading, leading.Length);
            var kind = leading.IsEmpty ? Utf8SearchKind.ExactAsciiLiteral : Utf8SearchKind.FixedDistanceAsciiLiteral;
            var boundary = root.WordBoundaries ? Utf8BoundaryRequirement.Boundary : Utf8BoundaryRequirement.None;
            var searchPlan = Utf8SearchPlan.Prepare(new(kind)
            {
                LiteralUtf8 = candidate,
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = leading.Length + root.RepeatCount + trailing.Length,
                LeadingBoundary = boundary,
                TrailingBoundary = boundary,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, false, HasUnboundedRepeat: true),
                NativeExecutionKind.FallbackRegex, program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledClassWindow(string pattern, Utf8OwnedTreeParser.SettledClassWindow root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var literal = pattern.AsSpan(root.LiteralOffset, root.LiteralLength);
            var program = Utf8SliceLowerer.LowerSettledClassWindow(root, literal, proofCompilation, budget);
            var required = budget.EncodeUtf8(literal, literal.Length);
            var searchPlan = Utf8SearchPlan.Prepare(new(root.Captures ? Utf8SearchKind.None : Utf8SearchKind.ExactAsciiLiteral)
            {
                LiteralUtf8 = root.Captures ? null : required,
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = root.Minimum + literal.Length + 2,
                MaxPossibleLength = root.Maximum + literal.Length + 8,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, root.Captures), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledCapturePair(string pattern, Utf8OwnedTreeParser.SettledCapturePair root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var separator = pattern.AsSpan(5, pattern.Length - 10);
            var program = Utf8SliceLowerer.LowerSettledCapturePair(root, separator, proofCompilation, budget);
            var required = budget.EncodeUtf8(separator, separator.Length);
            var searchPlan = Utf8SearchPlan.Prepare(new(Utf8SearchKind.ExactAsciiLiteral)
            {
                LiteralUtf8 = required,
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = separator.Length + 2,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, true, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledCapturedAlternatives(string pattern,
        Utf8OwnedTreeParser.SettledCapturedAlternatives alternatives, Utf8BoundedProgramEmitter.Compilation proofCompilation,
        Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var first = pattern.AsSpan(alternatives.FirstOffset, alternatives.FirstLength);
            var second = pattern.AsSpan()[(alternatives.FirstOffset + alternatives.FirstLength + 1)..^1];
            var program = Utf8SliceLowerer.LowerSettledCapturedAlternatives(first, second, proofCompilation, budget);
            var required = budget.AllocateArray<byte[]>(2, false);
            var firstBytes = budget.EncodeUtf8(first, first.Length);
            var secondBytes = budget.EncodeUtf8(second, second.Length);
            // Only the required family is sorted. The program keeps source order.
            if (first[0] < second[0])
            {
                required[0] = firstBytes;
                required[1] = secondBytes;
            }
            else
            {
                required[0] = secondBytes;
                required[1] = firstBytes;
            }
            var searchPlan = Utf8SearchPlan.Prepare(new Utf8SearchFacts
            {
                RequiredPrefilterAlternateLiteralsUtf8 = required,
                MinRequiredLength = 2 + Math.Min(first.Length, second.Length),
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, true, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledOptionalDecimalTail(char separator,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var program = Utf8SliceLowerer.LowerSettledOptionalDecimalTail(separator, proofCompilation, budget);
            var searchPlan = Utf8SearchPlan.Prepare(new Utf8SearchFacts { MinRequiredLength = 1 }, program, budget);
            return Utf8PreparedRegex.Create(new(false, false, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledMixedAlternation(ReadOnlySpan<char> arms,
        Utf8OwnedTreeParser.SettledMixedAlternation root, Utf8BoundedProgramEmitter.Compilation proofCompilation,
        Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var left = arms[..root.Split];
            var right = arms[(root.Split + 1)..];
            var sequence = root.SequenceFirst ? left : right;
            var literal = root.SequenceFirst ? right : left;
            var leading = sequence[..root.Sequence.LeadingLength];
            var trailing = sequence[root.Sequence.TrailingOffset..];
            var program = Utf8SliceLowerer.LowerSettledMixedAlternation(leading, root, trailing, literal, proofCompilation, budget);
            var prefixes = budget.AllocateArray<byte[]>(2, false);
            prefixes[root.SequenceFirst ? 0 : 1] = budget.EncodeUtf8(leading, leading.Length);
            prefixes[root.SequenceFirst ? 1 : 0] = budget.EncodeUtf8(literal, literal.Length);
            var searchPlan = Utf8SearchPlan.Prepare(new(Utf8SearchKind.ExactAsciiLiterals)
            {
                AlternateLiteralsUtf8 = prefixes,
                CanGuideFallbackStarts = true,
                MinRequiredLength = Math.Min(leading.Length + root.Sequence.RepeatCount + trailing.Length, literal.Length),
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, false, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledUtf8MultilineLabel(char delimiter,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var program = Utf8SliceLowerer.LowerSettledMultilineLabel(delimiter, proofCompilation, budget);
            var required = budget.AllocateArray<byte>(1, false);
            required[0] = (byte)delimiter;
            var searchPlan = Utf8SearchPlan.Prepare(new Utf8SearchFacts
            {
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = 2,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(true, false, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledDecimalChain(Utf8OwnedTreeParser.SettledDecimalChain root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var program = Utf8SliceLowerer.LowerSettledDecimalChain(root, proofCompilation, budget);
            var searchPlan = Utf8SearchPlan.Prepare(new Utf8SearchFacts
            {
                MinRequiredLength = root.Copies * (root.Minimum + 1) + root.LastMinimum,
                MaxPossibleLength = root.Copies * (4 * root.Maximum + 1) + 4 * root.LastMaximum,
                LeadingBoundary = Utf8BoundaryRequirement.Boundary,
                TrailingBoundary = Utf8BoundaryRequirement.Boundary,
            }, program, budget);
            return Utf8PreparedRegex.Create(default, NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledDelimitedClasses(string pattern, Utf8OwnedTreeParser.SettledDelimitedClasses root,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var prefix = pattern.AsSpan(0, root.PrefixLength);
            var separator = pattern.AsSpan(root.PrefixLength + 2, root.SeparatorLength);
            var program = Utf8SliceLowerer.LowerSettledDelimitedClasses(prefix, pattern[root.PrefixLength], separator,
                root, proofCompilation, budget);
            var required = budget.EncodeUtf8(prefix, prefix.Length);
            var searchPlan = Utf8SearchPlan.Prepare(new(Utf8SearchKind.FixedDistanceAsciiLiteral)
            {
                LiteralUtf8 = required,
                RequiredPrefilterLiteralUtf8 = required,
                MinRequiredLength = prefix.Length + separator.Length + 1,
            }, program, budget);
            return Utf8PreparedRegex.Create(new(false, false, HasUnboundedRepeat: true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex PrepareSettledCapturedScalarReference(Utf8ScalarAsciiProjector.Shorthand shorthand,
        Utf8BoundedProgramEmitter.Compilation proofCompilation, Utf8ConstructionBudget budget)
    {
        budget.EnterDepth();
        try
        {
            var program = Utf8SliceLowerer.LowerSettledCapturedScalarReference(shorthand, proofCompilation, budget);
            var searchPlan = Utf8SearchPlan.Prepare(new Utf8SearchFacts { MinRequiredLength = 1 }, program, budget);
            return Utf8PreparedRegex.Create(new(false, true), NativeExecutionKind.FallbackRegex,
                program, searchPlan, null, default, budget);
        }
        finally { budget.LeaveDepth(); }
    }

    internal static Utf8PreparedRegex Prepare(in Utf8RegexAnalysis analyzedRegex, RegexOptions scalarOptions,
        Utf8BoundedProgramEmitter.Compilation proofCompilation = default, Utf8ConstructionBudget? budget = null)
    {
        // Front-end compilation rolls back the analysis and preparation together.
        // Standalone preparation owns its rollback so the analysis stays usable.
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        budget.EnterDepth();
        try
        {
            var tree = analyzedRegex.SemanticRegex.RuntimeTree;
            var searchOptions = analyzedRegex.SemanticRegex.ExecutionOptions;
            var byteFacts = analyzedRegex.NeedsFallbackSearchFacts
                ? new Utf8OwnedFindOptimizations.ByteFacts(!Utf8FrontEndSearchAnalyzer.UsesInvariantIgnoreCase(searchOptions)) : default;
            var scalarProgram = Utf8SliceParser.TryParse(scalarOptions, tree, ref byteFacts, proofCompilation, budget)
                ?? throw new InvalidOperationException("Owned preparation must produce a scalar program.");
            var anchoredLiteral = analyzedRegex.Features.HasUnboundedRepeat
                ? default : Utf8AnchoredLiteralClassifier.Classify(tree);
            // These complete roots need only a minimum width from search
            // analysis. The decimal fraction and its separator are optional.
            var terminal = scalarProgram.TerminalRoot;
            // Adapters borrow candidate hints from the UTF-8 delimited form.
            var usesTerminalSearch = terminal is Utf8SliceTerminalRootKind.LazyDotLiteral or
                Utf8SliceTerminalRootKind.DecimalWithOptionalFraction ||
                terminal == Utf8SliceTerminalRootKind.DelimitedClassRepeat && analyzedRegex.SemanticRegex.Pattern is not null;
            Utf8SearchPlan searchPlan;
            if (terminal == Utf8SliceTerminalRootKind.MultilineSeparatedClasses && byteFacts.Enabled &&
                searchOptions == (RegexOptions.CultureInvariant | RegexOptions.Multiline) &&
                analyzedRegex.SemanticRegex.Pattern is not null && !budget.HasActiveCheckpoint && !budget.HasMemoryAllowance &&
                budget.Maximum == Utf8ConstructionScope.DefaultInstructionCapacity &&
                budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
                budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth)
            {
                // The terminal shape has two class runs and one exact interior
                // delimiter. The emitted width and that byte are the search facts.
                var delimiter = budget.AllocateArray<byte>(1, false);
                delimiter[0] = (byte)scalarProgram.Instructions[9].A;
                searchPlan = Utf8SearchPlan.Prepare(new(Utf8SearchKind.ExactAsciiLiteral)
                {
                    LiteralUtf8 = delimiter,
                    RequiredPrefilterLiteralUtf8 = delimiter,
                    MinRequiredLength = byteFacts.Width.Minimum,
                }, scalarProgram, budget);
            }
            else
            {
                searchPlan = usesTerminalSearch && !budget.HasActiveCheckpoint
                    ? Utf8SearchPlan.Prepare(new Utf8SearchFacts
                        { MinRequiredLength = terminal == Utf8SliceTerminalRootKind.DelimitedClassRepeat ? 2 : 1 }, scalarProgram, budget)
                    : byteFacts.Enabled
                    ? Utf8SearchPlan.Prepare(Utf8FrontEndSearchAnalyzer.AnalyzeTree(
                        tree!, searchOptions, budget, byteFacts.Width, byteFacts.FixedLiteral, byteFacts.RequiredLiteral, scalarProgram),
                        scalarProgram, budget)
                    : Utf8SearchPlan.Prepare(analyzedRegex.SearchFacts, scalarProgram, budget, analyzedRegex.ExecutionKind);
            }
            var result = Utf8PreparedRegex.Create(
                analyzedRegex.Features,
                analyzedRegex.ExecutionKind,
                scalarProgram,
                searchPlan,
                analyzedRegex.LiteralUtf8,
                anchoredLiteral,
                budget);
            scope?.Complete();
            return result;
        }
        finally { budget.LeaveDepth(); }
    }
}
