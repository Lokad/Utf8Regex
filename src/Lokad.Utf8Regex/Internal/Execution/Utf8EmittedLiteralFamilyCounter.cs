using Lokad.Utf8Regex.Internal.Planning;
using Lokad.Utf8Regex.Internal.Search;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Lokad.Utf8Regex.Internal.Execution;

internal sealed class Utf8EmittedLiteralFamilyCounter
{
    internal delegate int CountDelegate(Utf8EmittedLiteralFamilyCounter counter, ReadOnlySpan<byte> input);
    internal delegate bool IsMatchDelegate(Utf8EmittedLiteralFamilyCounter counter, ReadOnlySpan<byte> input);
    internal delegate bool TryMatchDelegate(
        Utf8EmittedLiteralFamilyCounter counter,
        ReadOnlySpan<byte> input,
        out int index,
        out int matchedLength);

    private static readonly MethodInfo s_confirmMethod =
        typeof(Utf8EmittedLiteralFamilyCounter).GetMethod(nameof(Confirm), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Utf8EmittedLiteralFamilyCounter).FullName, nameof(Confirm));

    private static readonly MethodInfo s_confirmScalarBoundaryOnlyMethod =
        typeof(Utf8EmittedLiteralFamilyCounter).GetMethod(nameof(ConfirmScalarBoundaryOnly), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Utf8EmittedLiteralFamilyCounter).FullName, nameof(ConfirmScalarBoundaryOnly));

    private static readonly MethodInfo s_findNextCandidate2Method =
        typeof(Utf8EmittedLiteralFamilyCounter).GetMethod(nameof(FindNextCandidate2), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Utf8EmittedLiteralFamilyCounter).FullName, nameof(FindNextCandidate2));

    private static readonly MethodInfo s_findNextCandidate3Method =
        typeof(Utf8EmittedLiteralFamilyCounter).GetMethod(nameof(FindNextCandidate3), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Utf8EmittedLiteralFamilyCounter).FullName, nameof(FindNextCandidate3));

    private static readonly MethodInfo s_findNextCandidate1Method =
        typeof(Utf8EmittedLiteralFamilyCounter).GetMethod(nameof(FindNextCandidate1), BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Utf8EmittedLiteralFamilyCounter).FullName, nameof(FindNextCandidate1));

    private static readonly MethodInfo s_spanLengthMethod =
        typeof(ReadOnlySpan<byte>).GetProperty(nameof(ReadOnlySpan<byte>.Length))?.GetMethod
        ?? throw new MissingMethodException(typeof(ReadOnlySpan<byte>).FullName, "get_Length");

    private static readonly MethodInfo s_spanItemMethod =
        typeof(ReadOnlySpan<byte>).GetProperty("Item")?.GetMethod
        ?? throw new MissingMethodException(typeof(ReadOnlySpan<byte>).FullName, "get_Item");

    private readonly CountDelegate _count;
    private readonly IsMatchDelegate? _isMatch;
    private readonly TryMatchDelegate? _tryMatch;
    private readonly Utf8SearchPlan _plan;
    private readonly Utf8ConfirmationPlan _confirmation;
    private readonly Utf8BoundaryRequirement _leadingBoundary;
    private readonly Utf8BoundaryRequirement _trailingBoundary;

    private readonly record struct ConstructionState(Utf8SearchPlan Plan,
        Utf8ConfirmationPlan Confirmation,
        Utf8BoundaryRequirement LeadingBoundary, Utf8BoundaryRequirement TrailingBoundary,
        CountDelegate Count, IsMatchDelegate? IsMatch, TryMatchDelegate? TryMatch);

    private Utf8EmittedLiteralFamilyCounter(ConstructionState state)
    {
        _plan = state.Plan; _confirmation = state.Confirmation;
        _leadingBoundary = state.LeadingBoundary; _trailingBoundary = state.TrailingBoundary;
        _count = state.Count;
        _isMatch = state.IsMatch; _tryMatch = state.TryMatch;
    }

    private static bool CanCreate(in Utf8SearchPlan plan, in Utf8SearchOperationPlan search)
    {
        return RuntimeFeature.IsDynamicCodeSupported && plan.HasPreparedSearcher &&
            plan.Kind is (Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals) &&
            plan.PreparedSearcher.Kind == PreparedSearcherKind.MultiLiteral &&
            !plan.HasTrailingLiteralRequirement &&
            (!plan.HasAlternateLiteralPrefixOverlap || !search.Confirmation.HasValue) &&
            search.HasValue;
    }

    internal static bool TryCreate(
        Utf8SearchPlan plan,
        in Utf8SearchOperationPlan search,
        out Utf8EmittedLiteralFamilyCounter? counter)
    {
        counter = null;
        if (!CanCreate(plan, search)) return false;

        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        byte[][]? singleLiteralBuckets = null;
        try
        {
            var canUseFastConfirmation = CanUseScalarBoundaryOnlyConfirmation(plan, search.Confirmation);
            // Boundary families use the prepared cursor for existence and ranges.
            var emitMatchOperations = !plan.HasBoundaryRequirements;
            CountDelegate count;
            IsMatchDelegate? isMatch = null;
            TryMatchDelegate? tryMatch = null;
            if (TryGetSmallSingleLiteralBuckets(plan, out var loweredLiterals))
            {
                singleLiteralBuckets = loweredLiterals;
                count = CompileSingleLiteralBucketCount(canUseFastConfirmation, loweredLiterals).Callback;
                if (emitMatchOperations)
                {
                    isMatch = CompileSingleLiteralBucketIsMatch(canUseFastConfirmation, loweredLiterals).Callback;
                    tryMatch = CompileSingleLiteralBucketTryMatch(canUseFastConfirmation, loweredLiterals).Callback;
                }
            }
            else if (TryGetSmallSingleBucketPrefixFamily(plan, out var commonPrefix, out var prefixLiterals))
            {
                count = CompileSingleBucketPrefixCount(canUseFastConfirmation, commonPrefix, prefixLiterals).Callback;
                if (emitMatchOperations)
                {
                    isMatch = CompileSingleBucketPrefixIsMatch(canUseFastConfirmation, commonPrefix, prefixLiterals).Callback;
                    tryMatch = CompileSingleBucketPrefixTryMatch(canUseFastConfirmation, commonPrefix, prefixLiterals).Callback;
                }
            }
            else return false;

            counter = budget.AllocateObject(new ConstructionState(
                plan,
                search.Confirmation,
                plan.LeadingBoundary,
                plan.TrailingBoundary,
                count, isMatch, tryMatch), static state => new Utf8EmittedLiteralFamilyCounter(state));
            scope.Complete();
            return true;
        }
        finally
        {
            if (singleLiteralBuckets is not null) budget.ReleaseArray(singleLiteralBuckets, false);
            budget.LeaveDepth();
        }
    }

    internal int Count(ReadOnlySpan<byte> input) => _count(this, input);

    internal bool IsMatch(ReadOnlySpan<byte> input)
    {
        var match = _isMatch ?? throw new InvalidOperationException("The prepared boundary cursor handles existence.");
        return match(this, input);
    }

    internal bool TryMatch(ReadOnlySpan<byte> input, out int index, out int matchedLength)
    {
        var match = _tryMatch ?? throw new InvalidOperationException("The prepared boundary cursor handles ranges.");
        return match(this, input, out index, out matchedLength);
    }

    private static bool Confirm(Utf8EmittedLiteralFamilyCounter counter, ReadOnlySpan<byte> input, int index, int matchedLength)
    {
        return Utf8ConfirmationExecutor.IsMatch(counter._plan, counter._confirmation, input, index, matchedLength);
    }

    private static bool ConfirmScalarBoundaryOnly(Utf8EmittedLiteralFamilyCounter counter, ReadOnlySpan<byte> input, int index, int matchedLength) =>
        Utf8ScalarWordBoundary.MatchesRequirement(counter._leadingBoundary, input, index) &&
        Utf8ScalarWordBoundary.MatchesRequirement(counter._trailingBoundary, input, index + matchedLength);

    private static int FindNextCandidate2(ReadOnlySpan<byte> input, int startIndex, byte firstByte0, byte firstByte1)
    {
        if ((uint)startIndex >= (uint)input.Length)
        {
            return -1;
        }

        var relative = input[startIndex..].IndexOfAny(firstByte0, firstByte1);
        return relative < 0 ? -1 : startIndex + relative;
    }

    private static int FindNextCandidate3(ReadOnlySpan<byte> input, int startIndex, byte firstByte0, byte firstByte1, byte firstByte2)
    {
        if ((uint)startIndex >= (uint)input.Length)
        {
            return -1;
        }

        var relative = input[startIndex..].IndexOfAny(firstByte0, firstByte1, firstByte2);
        return relative < 0 ? -1 : startIndex + relative;
    }

    private static int FindNextCandidate1(ReadOnlySpan<byte> input, int startIndex, byte firstByte0)
    {
        if ((uint)startIndex >= (uint)input.Length)
        {
            return -1;
        }

        var relative = input[startIndex..].IndexOf(firstByte0);
        return relative < 0 ? -1 : startIndex + relative;
    }

    private static bool CanUseScalarBoundaryOnlyConfirmation(
        in Utf8SearchPlan plan, Utf8ConfirmationPlan confirmation)
    {
        return plan.HasBoundaryRequirements &&
            !plan.HasTrailingLiteralRequirement &&
            confirmation.Kind == Utf8ConfirmationKind.BoundaryRequirements;
    }

    private static bool TryGetSmallSingleLiteralBuckets(Utf8SearchPlan plan, out byte[][] literals)
    {
        using var scope = Utf8ConstructionScope.Enter();
        var budget = scope.Budget;
        budget.EnterDepth();
        try
        {
            literals = [];

            if (plan.Kind is not (Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals) ||
                !plan.AlternateLiteralSearch.HasValue ||
                plan.MultiLiteralSearch.Kind is not (PreparedMultiLiteralKind.ExactDirect or PreparedMultiLiteralKind.ExactEarliest))
            {
                return false;
            }

            ref readonly var search = ref plan.AlternateLiteralSearch;
            if (search.Strategy != PreparedLiteralSetStrategy.SingleLiteralBuckets)
            {
                return false;
            }

            var buckets = search.SearchData.Buckets;
            if (buckets.Length is < 2 or > 3)
            {
                return false;
            }

            foreach (var bucket in buckets)
            {
                budget.Checkpoint();
                if (bucket.Literals.Length != 1) return false;
            }
            literals = budget.AllocateArray<byte[]>(buckets.Length, false);
            for (var i = 0; i < buckets.Length; i++)
            {
                budget.Checkpoint();
                literals[i] = buckets[i].Literals[0];
            }

            scope.Complete();
            return true;
        }
        finally
        {
            budget.LeaveDepth();
        }
    }

    private static bool TryGetSmallSingleBucketPrefixFamily(Utf8SearchPlan plan, out byte[] commonPrefix, out byte[][] literals)
    {
        commonPrefix = [];
        literals = [];

        if (plan.Kind is not (Utf8SearchKind.ExactAsciiLiterals or Utf8SearchKind.ExactUtf8Literals) ||
            !plan.AlternateLiteralSearch.HasValue)
        {
            return false;
        }

        ref readonly var search = ref plan.AlternateLiteralSearch;
        if (search.Strategy != PreparedLiteralSetStrategy.SingleBucketPrefix)
        {
            return false;
        }

        var buckets = search.SearchData.Buckets;
        if (buckets.Length != 1)
        {
            return false;
        }

        var bucket = buckets[0];
        if (bucket.CommonPrefix.Length < 2 || !bucket.PrefixDiscriminator.HasValue || bucket.Literals.Length is < 2 or > 6)
        {
            return false;
        }

        commonPrefix = bucket.CommonPrefix;
        literals = search.SearchData.LiteralsInBucketOrder;
        return true;
    }

    internal static Utf8EmittedDelegate<CountDelegate> CompileSingleLiteralBucketCount(bool useScalarBoundaryOnlyConfirmation, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyBucketCount", typeof(int), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>));

        var il = dynamicMethod;
        var e = new Utf8IlEmitter(il, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleLiteralBucketBody(
            e,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: false,
            countMatches: true,
            storeMatchResult: false);
        return dynamicMethod.CreateDelegate<CountDelegate>();
    }

    private static Utf8EmittedDelegate<IsMatchDelegate> CompileSingleLiteralBucketIsMatch(bool useScalarBoundaryOnlyConfirmation, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyBucketIsMatch", typeof(bool), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>));

        var il = dynamicMethod;
        var e = new Utf8IlEmitter(il, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleLiteralBucketBody(
            e,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: true,
            countMatches: false,
            storeMatchResult: false);
        return dynamicMethod.CreateDelegate<IsMatchDelegate>();
    }

    private static Utf8EmittedDelegate<TryMatchDelegate> CompileSingleLiteralBucketTryMatch(bool useScalarBoundaryOnlyConfirmation, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyBucketTryMatch", typeof(bool), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>), typeof(int).MakeByRefType(), typeof(int).MakeByRefType());

        var il = dynamicMethod;
        var e = new Utf8IlEmitter(il, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleLiteralBucketBody(
            e,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: true,
            countMatches: false,
            storeMatchResult: true);
        return dynamicMethod.CreateDelegate<TryMatchDelegate>();
    }

    private static Utf8EmittedDelegate<CountDelegate> CompileSingleBucketPrefixCount(bool useScalarBoundaryOnlyConfirmation, byte[] commonPrefix, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyPrefixCount", typeof(int), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>));

        var e = new Utf8IlEmitter(dynamicMethod, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleBucketPrefixBody(
            e,
            commonPrefix,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: false,
            countMatches: true,
            storeMatchResult: false);
        return dynamicMethod.CreateDelegate<CountDelegate>();
    }

    private static Utf8EmittedDelegate<IsMatchDelegate> CompileSingleBucketPrefixIsMatch(bool useScalarBoundaryOnlyConfirmation, byte[] commonPrefix, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyPrefixIsMatch", typeof(bool), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>));

        var e = new Utf8IlEmitter(dynamicMethod, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleBucketPrefixBody(
            e,
            commonPrefix,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: true,
            countMatches: false,
            storeMatchResult: false);
        return dynamicMethod.CreateDelegate<IsMatchDelegate>();
    }

    private static Utf8EmittedDelegate<TryMatchDelegate> CompileSingleBucketPrefixTryMatch(bool useScalarBoundaryOnlyConfirmation, byte[] commonPrefix, byte[][] literals)
    {
        using var dynamicMethod = Utf8DynamicIlBuilder.Create("Utf8Regex_EmitLiteralFamilyPrefixTryMatch", typeof(bool), typeof(Utf8EmittedLiteralFamilyCounter), typeof(Utf8EmittedLiteralFamilyCounter), typeof(ReadOnlySpan<byte>), typeof(int).MakeByRefType(), typeof(int).MakeByRefType());

        var e = new Utf8IlEmitter(dynamicMethod, s_spanLengthMethod, s_spanItemMethod);
        EmitSingleBucketPrefixBody(
            e,
            commonPrefix,
            literals,
            useScalarBoundaryOnlyConfirmation ? s_confirmScalarBoundaryOnlyMethod : s_confirmMethod,
            returnOnFirstMatch: true,
            countMatches: false,
            storeMatchResult: true);
        return dynamicMethod.CreateDelegate<TryMatchDelegate>();
    }

    private static void EmitSingleLiteralBucketBody(
        Utf8IlEmitter e,
        byte[][] literals,
        MethodInfo confirmMethod,
        bool returnOnFirstMatch,
        bool countMatches,
        bool storeMatchResult)
    {
        var searchFromLocal = e.DeclareLocal<int>();
        var inputLengthLocal = e.DeclareLocal<int>();
        var candidateLocal = e.DeclareLocal<int>();
        var currentByteLocal = e.DeclareLocal<int>();
        Utf8IlLocal? countLocal = countMatches ? e.DeclareLocal<int>() : null;

        e.LoadInputLength();
        e.StoreLocal(inputLengthLocal);
        e.LdcI4(0);
        e.StoreLocal(searchFromLocal);
        if (countMatches)
        {
            e.LdcI4(0);
            e.StoreLocal(RequireCountLocal(countLocal));
        }

        var loopLabel = e.DefineLabel();
        var returnLabel = e.DefineLabel();
        var retryLabel = e.DefineLabel();
        var successLabel = e.DefineLabel();
        var failureReturnLabel = e.DefineLabel();
        var nextCandidateLabel = e.DefineLabel();
        var perLiteralLabels = e.AllocateScratch<Utf8IlLabel>(literals.Length);
        var confirmLabels = e.AllocateScratch<Utf8IlLabel>(literals.Length);
        for (var i = 0; i < perLiteralLabels.Length; i++)
        {
            perLiteralLabels[i] = e.DefineLabel();
            confirmLabels[i] = e.DefineLabel();
        }

        e.MarkLabel(loopLabel);
        e.LoadArg(1);
        e.LoadLocal(searchFromLocal);
        e.LdcI4(literals[0][0]);
        e.LdcI4(literals[1][0]);
        if (literals.Length == 2)
        {
            e.Emit(OpCodes.Call, s_findNextCandidate2Method);
        }
        else
        {
            e.LdcI4(literals[2][0]);
            e.Emit(OpCodes.Call, s_findNextCandidate3Method);
        }

        e.StoreLocal(candidateLocal);
        e.LoadLocal(candidateLocal);
        e.LdcI4(0);
        e.Emit(OpCodes.Blt, returnLabel);

        e.LoadInputByte(candidateLocal);
        e.StoreLocal(currentByteLocal);
        var firstBytes = e.AllocateScratch<byte>(literals.Length);
        for (var index = 0; index < literals.Length; index++)
        {
            e.Checkpoint();
            firstBytes[index] = literals[index][0];
        }
        e.EmitByteDispatch(currentByteLocal, firstBytes, perLiteralLabels, retryLabel);

        for (var i = 0; i < literals.Length; i++)
        {
            var literal = literals[i];
            var literalMatchedLabel = e.DefineLabel();
            e.MarkLabel(perLiteralLabels[i]);

            e.EmitEnsureAvailable(candidateLocal, inputLengthLocal, literal.Length, literalMatchedLabel, retryLabel);
            e.MarkLabel(literalMatchedLabel);
            e.EmitSpanLiteralEquals(candidateLocal, literal, 1, successLabel, retryLabel);
        }

        e.MarkLabel(retryLabel);
        e.LoadLocal(candidateLocal);
        e.LdcI4(1);
        e.Emit(OpCodes.Add);
        e.StoreLocal(searchFromLocal);
        e.Emit(OpCodes.Br, nextCandidateLabel);

        e.MarkLabel(successLabel);
        EmitMatchedLengthDispatch(e, literals, candidateLocal, currentByteLocal, confirmMethod, returnOnFirstMatch, countMatches, storeMatchResult, countLocal, searchFromLocal, retryLabel, failureReturnLabel, nextCandidateLabel);

        e.MarkLabel(nextCandidateLabel);
        e.Emit(OpCodes.Br, loopLabel);

        e.MarkLabel(failureReturnLabel);
        if (storeMatchResult)
        {
            e.LoadArg(2);
            e.LdcI4(-1);
            e.Emit(OpCodes.Stind_I4);
            e.LoadArg(3);
            e.LdcI4(0);
            e.Emit(OpCodes.Stind_I4);
        }

        e.LdcI4(0);
        e.Emit(OpCodes.Ret);

        e.MarkLabel(returnLabel);
        if (countMatches)
        {
            e.LoadLocal(RequireCountLocal(countLocal));
            e.Emit(OpCodes.Ret);
        }

        if (returnOnFirstMatch)
        {
            if (storeMatchResult)
            {
                e.LoadArg(2);
                e.LdcI4(-1);
                e.Emit(OpCodes.Stind_I4);
                e.LoadArg(3);
                e.LdcI4(0);
                e.Emit(OpCodes.Stind_I4);
            }

            e.LdcI4(0);
            e.Emit(OpCodes.Ret);
        }
    }

    private static void EmitMatchedLengthDispatch(
        Utf8IlEmitter e,
        byte[][] literals,
        Utf8IlLocal candidateLocal,
        Utf8IlLocal currentByteLocal,
        MethodInfo confirmMethod,
        bool returnOnFirstMatch,
        bool countMatches,
        bool storeMatchResult,
        Utf8IlLocal? countLocal,
        Utf8IlLocal searchFromLocal,
        Utf8IlLabel retryLabel,
        Utf8IlLabel failureReturnLabel,
        Utf8IlLabel continueLabel)
    {
        var confirmedLabels = e.AllocateScratch<Utf8IlLabel>(literals.Length);
        for (var i = 0; i < confirmedLabels.Length; i++)
        {
            confirmedLabels[i] = e.DefineLabel();
            e.EmitEqualityBranch(currentByteLocal, literals[i][0], confirmedLabels[i]);
        }

        e.Emit(OpCodes.Br, retryLabel);

        for (var i = 0; i < literals.Length; i++)
        {
            var literal = literals[i];
            e.MarkLabel(confirmedLabels[i]);
            e.LoadArg(0);
            e.LoadArg(1);
            e.LoadLocal(candidateLocal);
            e.LdcI4(literal.Length);
            e.Emit(OpCodes.Call, confirmMethod);
            e.Emit(OpCodes.Brfalse, retryLabel);
            if (countMatches)
            {
                e.LoadLocal(RequireCountLocal(countLocal));
                e.LdcI4(1);
                e.Emit(OpCodes.Add);
                e.StoreLocal(RequireCountLocal(countLocal));
                e.LoadLocal(candidateLocal);
                e.LdcI4(literal.Length);
                e.Emit(OpCodes.Add);
                e.StoreLocal(searchFromLocal);
                e.Emit(OpCodes.Br, continueLabel);
            }

            if (returnOnFirstMatch)
            {
                if (!storeMatchResult)
                {
                    e.LdcI4(1);
                    e.Emit(OpCodes.Ret);
                }
                else
                {
                    e.LoadArg(2);
                    e.LoadLocal(candidateLocal);
                    e.Emit(OpCodes.Stind_I4);
                    e.LoadArg(3);
                    e.LdcI4(literal.Length);
                    e.Emit(OpCodes.Stind_I4);
                    e.LdcI4(1);
                    e.Emit(OpCodes.Ret);
                }
            }

            e.Emit(OpCodes.Br, failureReturnLabel);
        }
    }

    private static void EmitSingleBucketPrefixBody(
        Utf8IlEmitter e,
        byte[] commonPrefix,
        byte[][] literals,
        MethodInfo confirmMethod,
        bool returnOnFirstMatch,
        bool countMatches,
        bool storeMatchResult)
    {
        var searchFromLocal = e.DeclareLocal<int>();
        var inputLengthLocal = e.DeclareLocal<int>();
        var candidateLocal = e.DeclareLocal<int>();
        var currentByteLocal = e.DeclareLocal<int>();
        Utf8IlLocal? countLocal = countMatches ? e.DeclareLocal<int>() : null;

        e.LoadInputLength();
        e.StoreLocal(inputLengthLocal);
        e.LdcI4(0);
        e.StoreLocal(searchFromLocal);
        if (countMatches)
        {
            e.LdcI4(0);
            e.StoreLocal(RequireCountLocal(countLocal));
        }

        var loopLabel = e.DefineLabel();
        var returnLabel = e.DefineLabel();
        var retryLabel = e.DefineLabel();
        var prefixMatchedLabel = e.DefineLabel();
        var successLabel = e.DefineLabel();
        var failureReturnLabel = e.DefineLabel();
        var perLiteralLabels = e.AllocateScratch<Utf8IlLabel>(literals.Length);
        var confirmLabels = e.AllocateScratch<Utf8IlLabel>(literals.Length);
        for (var i = 0; i < perLiteralLabels.Length; i++)
        {
            perLiteralLabels[i] = e.DefineLabel();
            confirmLabels[i] = e.DefineLabel();
        }

        e.MarkLabel(loopLabel);
        e.LoadArg(1);
        e.LoadLocal(searchFromLocal);
        e.LdcI4(commonPrefix[0]);
        e.Emit(OpCodes.Call, s_findNextCandidate1Method);
        e.StoreLocal(candidateLocal);
        e.LoadLocal(candidateLocal);
        e.LdcI4(0);
        e.Emit(OpCodes.Blt, returnLabel);

        e.EmitEnsureAvailable(candidateLocal, inputLengthLocal, commonPrefix.Length + 1, prefixMatchedLabel, retryLabel);
        e.MarkLabel(prefixMatchedLabel);
        e.EmitSpanLiteralEquals(candidateLocal, commonPrefix, 1, successLabel, retryLabel);

        e.MarkLabel(successLabel);
        e.LoadInputByte(candidateLocal, commonPrefix.Length);
        e.StoreLocal(currentByteLocal);
        EmitPrefixDiscriminatorDispatch(e, commonPrefix, literals, currentByteLocal, perLiteralLabels, retryLabel);

        for (var i = 0; i < literals.Length; i++)
        {
            var literal = literals[i];
            var literalMatchedLabel = e.DefineLabel();
            e.MarkLabel(perLiteralLabels[i]);
            e.EmitEnsureAvailable(candidateLocal, inputLengthLocal, literal.Length, literalMatchedLabel, retryLabel);
            e.MarkLabel(literalMatchedLabel);
            e.EmitSpanLiteralEquals(candidateLocal, literal, commonPrefix.Length + 1, successLabel: confirmLabels[i], failureLabel: retryLabel);

            e.MarkLabel(confirmLabels[i]);
            e.LoadArg(0);
            e.LoadArg(1);
            e.LoadLocal(candidateLocal);
            e.LdcI4(literal.Length);
            e.Emit(OpCodes.Call, confirmMethod);
            e.Emit(OpCodes.Brfalse, retryLabel);

            if (countMatches)
            {
                e.LoadLocal(RequireCountLocal(countLocal));
                e.LdcI4(1);
                e.Emit(OpCodes.Add);
                e.StoreLocal(RequireCountLocal(countLocal));
                e.LoadLocal(candidateLocal);
                e.LdcI4(literal.Length);
                e.Emit(OpCodes.Add);
                e.StoreLocal(searchFromLocal);
                e.Emit(OpCodes.Br, loopLabel);
            }

            if (!storeMatchResult)
            {
                e.LdcI4(1);
                e.Emit(OpCodes.Ret);
            }

            e.LoadArg(2);
            e.LoadLocal(candidateLocal);
            e.Emit(OpCodes.Stind_I4);
            e.LoadArg(3);
            e.LdcI4(literal.Length);
            e.Emit(OpCodes.Stind_I4);
            e.LdcI4(1);
            e.Emit(OpCodes.Ret);
        }

        e.MarkLabel(retryLabel);
        e.LoadLocal(candidateLocal);
        e.LdcI4(1);
        e.Emit(OpCodes.Add);
        e.StoreLocal(searchFromLocal);
        e.Emit(OpCodes.Br, loopLabel);

        e.MarkLabel(failureReturnLabel);
        if (storeMatchResult)
        {
            e.LoadArg(2);
            e.LdcI4(-1);
            e.Emit(OpCodes.Stind_I4);
            e.LoadArg(3);
            e.LdcI4(0);
            e.Emit(OpCodes.Stind_I4);
        }

        e.LdcI4(0);
        e.Emit(OpCodes.Ret);

        e.MarkLabel(returnLabel);
        if (countMatches)
        {
            e.LoadLocal(RequireCountLocal(countLocal));
            e.Emit(OpCodes.Ret);
            return;
        }

        if (returnOnFirstMatch)
        {
            if (storeMatchResult)
            {
                e.LoadArg(2);
                e.LdcI4(-1);
                e.Emit(OpCodes.Stind_I4);
                e.LoadArg(3);
                e.LdcI4(0);
                e.Emit(OpCodes.Stind_I4);
            }

            e.LdcI4(0);
            e.Emit(OpCodes.Ret);
            return;
        }

        e.Emit(OpCodes.Br, failureReturnLabel);
    }

    private static Utf8IlLocal RequireCountLocal(Utf8IlLocal? countLocal)
    {
        return countLocal ?? throw new InvalidOperationException("A count program requires a count local.");
    }

    private static void EmitPrefixDiscriminatorDispatch(
        Utf8IlEmitter e,
        byte[] commonPrefix,
        byte[][] literals,
        Utf8IlLocal currentByteLocal,
        ReadOnlySpan<Utf8IlLabel> labels,
        Utf8IlLabel retryLabel)
    {
        for (var i = 0; i < literals.Length; i++)
        {
            if (literals[i].Length <= commonPrefix.Length)
            {
                continue;
            }

            e.EmitEqualityBranch(currentByteLocal, literals[i][commonPrefix.Length], labels[i]);
        }

        e.Emit(OpCodes.Br, retryLabel);
    }
}
