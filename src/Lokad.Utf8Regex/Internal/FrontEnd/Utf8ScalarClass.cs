namespace Lokad.Utf8Regex.Internal.FrontEnd;

/// <summary>Owned scalar class data. Each subtraction segment has a negation,
/// range-endpoint count and predicate count followed by half-open scalar ranges
/// ordered by start, then predicates. Counts and endpoints are full integers.
/// U+110000 is the exclusive upper bound. No subject is interpreted as UTF-16 units.
/// </summary>
internal sealed class Utf8ScalarClass
{
    internal const int RangePredicateCode = 101;

    private readonly record struct ConstructionState(int[] Data);
    internal static ulong ObjectBytes => Utf8ConstructionBudget.ObjectBytes<ConstructionState>();
    private Utf8ScalarClass(ConstructionState state)
    {
        Data = state.Data;
    }

    internal int[] Data { get; }

    internal static Utf8ScalarClass Create(ReadOnlySpan<int> data)
    {
        var budget = Utf8ConstructionScope.CurrentBudget;
        var payload = budget.AllocateArray<int>(data.Length, false);
        try
        {
            budget.Checkpoint();
            data.CopyTo(payload);
            return budget.AllocateObject(new ConstructionState(payload), static state => new Utf8ScalarClass(state));
        }
        catch { budget.ReleaseArray(payload, false); throw; }
    }

    internal static Utf8ScalarClass Create(Utf8ConstructionBuffer<int> data)
    {
        // Take transfers the array's loan from the buffer. Refund that exact
        // extent if the class cannot be published.
        var budget = Utf8ConstructionScope.CurrentBudget;
        var payload = data.Take();
        try { return budget.AllocateObject(new ConstructionState(payload), static state => new Utf8ScalarClass(state)); }
        catch { budget.ReleaseArray(payload, false); throw; }
    }

}
