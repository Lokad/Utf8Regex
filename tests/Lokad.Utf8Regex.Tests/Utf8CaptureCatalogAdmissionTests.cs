using Lokad.Utf8Regex.Internal.FrontEnd;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8CaptureCatalogAdmissionTests
{
    public static TheoryData<int> Cases => new(Enumerable.Range(0, 9));

    public static IEnumerable<object[]> Limits()
    {
        foreach (var index in Enumerable.Range(0, 9))
            foreach (var kind in new[] { Utf8ResourceLimitKind.ConstructionBytes, Utf8ResourceLimitKind.ConstructionDepth })
                yield return [index, kind];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void NumberingNamesAndReferencesSurviveClosedOwnersAndCallerArrayMutation(int index)
    {
        var seed = Seed(index);
        var catalog = Utf8CaptureCatalog.Create(seed.Unnamed, seed.Definitions, seed.References, out var assigned);
        Assert.Equal(seed.Numbers, catalog.GroupNumbers);
        Assert.Equal(seed.Names, catalog.GroupNames);
        Assert.Equal(seed.Assigned, assigned);
        Assert.Equal(seed.Shared, catalog.HasSharedCaptureDeclarations);
        Assert.Equal(seed.Explicit, catalog.HasExplicitCaptureNumbers);
        Assert.Equal(seed.Mixed, catalog.HasMixedNamedGroups);
        for (var ordinal = 0; ordinal < seed.Numbers.Length; ordinal++)
        {
            var number = seed.Numbers[ordinal];
            Assert.Equal(ordinal, catalog.OrdinalFromNumber(number));
            Assert.Equal(number, catalog.GroupNumberFromName(seed.Names[ordinal]));
        }
        Assert.Equal(-1, catalog.OrdinalFromNumber(-1));
        Assert.Equal(-1, catalog.GroupNumberFromName("missing"));
        Array.Fill(seed.Definitions, new("changed", 8, false, 0));
        Assert.Equal(seed.Assigned, assigned);
        Assert.Equal(seed.Names, catalog.GroupNames);
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public void EveryCutoffEitherAdmitsIdenticalMetadataOrRestoresTheFundedParent(int index, Utf8ResourceLimitKind kind)
    {
        var seed = Seed(index);
        ulong bytes;
        using (var funded = Utf8ConstructionScope.Enter())
        {
            _ = funded.Budget.AllocateObject(17, static value => new Parent(value));
            _ = Utf8CaptureCatalog.Create(seed.Unnamed, seed.Definitions, seed.References, out var assigned);
            funded.Budget.ReleaseArray(assigned, false);
            bytes = funded.Budget.PeakBytes - 128;
            Assert.Equal(0ul, funded.Budget.Depth);
        }
        var maximum = kind == Utf8ResourceLimitKind.ConstructionBytes ? bytes
            : 1;
        var rejected = 0;
        for (ulong cutoff = 0; cutoff <= maximum; cutoff++)
        {
            using var owner = new Utf8ConstructionScope(Utf8ConstructionScope.DefaultInstructionCapacity,
                kind == Utf8ResourceLimitKind.ConstructionBytes ? 128 + cutoff : Utf8ConstructionScope.DefaultBufferBytes,
                kind == Utf8ResourceLimitKind.ConstructionDepth ? cutoff : Utf8ConstructionScope.DefaultDepth);
            var budget = owner.Budget;
            var parent = budget.AllocateObject(17, static value => new Parent(value));
            var checkpoint = budget.ReservedBytes;
            Utf8CaptureCatalog? result = null;
            var failure = Record.Exception(() =>
            {
                result = Utf8CaptureCatalog.Create(seed.Unnamed, seed.Definitions, seed.References, out var assigned);
                budget.ReleaseArray(assigned, false);
            });
            Assert.Equal(0ul, budget.Depth);
            Assert.Equal(0ul, budget.Reserved);
            Assert.True(budget.PeakBytes <= budget.MaximumBytes);
            if (failure is null)
            {
                Assert.NotNull(result);
                Assert.Equal(seed.Numbers, result.GroupNumbers);
                Assert.Equal(seed.Names, result.GroupNames);
                Assert.Equal(seed.Mixed, result.HasMixedNamedGroups);
                if (bytes == 0) Assert.Equal(checkpoint, budget.ReservedBytes);
                else Assert.True(budget.ReservedBytes > checkpoint);
            }
            else
            {
                var limit = Assert.IsType<Utf8ResourceLimitExceededException>(failure);
                Assert.Equal(kind, limit.ResourceKind);
                Assert.True(limit.Requested > limit.Limit);
                Assert.Equal(128ul, budget.ReservedBytes);
                Assert.Equal(checkpoint, budget.ReservedBytes);
                Assert.NotNull(parent);
                rejected++;
            }
            if (cutoff == maximum) Assert.Null(failure);
            if (kind == Utf8ResourceLimitKind.ConstructionDepth && cutoff == 0)
            {
                Assert.Equal(0ul, budget.PeakDepth);
            }
        }
        Assert.Equal(kind == Utf8ResourceLimitKind.ConstructionDepth || bytes != 0, rejected > 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FixedCatalogsBorrowReadOnlyMetadataAcrossOwners(int unnamed)
    {
        Utf8CaptureCatalog catalog;
        using (var original = Utf8ConstructionScope.Enter())
        {
            catalog = Utf8CaptureCatalog.Create(unnamed, [], false, out _);
            Assert.Equal(0ul, original.Budget.ReservedBytes);
        }
        Assert.Equal(Enumerable.Range(0, unnamed + 1), catalog.GroupNumbers);
        Assert.Equal(Enumerable.Range(0, unnamed + 1).Select(slot => slot.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            catalog.GroupNames);
        Assert.False(catalog.HasSharedCaptureDeclarations);
        using var owner = Utf8ConstructionScope.Enter();
        Assert.Same(catalog, Utf8CaptureCatalog.Create(unnamed, [], false, out _));
        Assert.Equal(0ul, owner.Budget.ReservedBytes);
    }

    [Fact]
    public void RetainedLookupsSpendTheCurrentOwnerInsteadOfTheClosedProducer()
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        Utf8CaptureCatalog catalog;
        Utf8ConstructionBudget producer;
        using (var original = Utf8ConstructionScope.Enter())
        {
            producer = original.Budget;
            var seed = Seed(3);
            catalog = Utf8CaptureCatalog.Create(seed.Unnamed, seed.Definitions, false, out var assigned);
            original.Budget.ReleaseArray(assigned, false);
            original.Complete();
        }
        var spent = producer.DiagnosticCheckpoints;
        Assert.Equal(9, catalog.GroupNumberFromName("9"));
        Assert.Equal(spent, producer.DiagnosticCheckpoints);
        using var current = new Utf8ConstructionScope(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);
        Assert.Equal(spent, producer.DiagnosticCheckpoints);
    }

    private sealed class Parent(int value) { internal readonly int Value = value; }

    private sealed record CatalogSeed(int Unnamed, Utf8CaptureDefinition[] Definitions, bool References,
        int[] Assigned, int[] Numbers, string[] Names, bool Shared = false, bool Explicit = false, bool Mixed = false);

    private static CatalogSeed Seed(int index) => index switch
    {
        0 => new(0, [], false, [], [0], ["0"]),
        1 => new(3, [], false, [], [0, 1, 2, 3], ["0", "1", "2", "3"]),
        2 => new(1, [new("named", 0, true, 9)], false, [2], [0, 1, 2], ["0", "1", "named"], Mixed: true),
        3 => new(1, [new("9", 9, false, 1)], false, [9], [0, 1, 9], ["0", "1", "9"], Explicit: true),
        4 => new(1, [new("x", 0, true, 30), new("x", 0, true, 10), new("y", 0, true, 20), new("2", 2, false, 5)],
            false, [3, 3, 4, 2], [0, 1, 2, 3, 4], ["0", "1", "2", "x", "y"], Shared: true, Explicit: true, Mixed: true),
        5 => new(0, [new("2147483647", int.MaxValue, false, 1)], false, [int.MaxValue], [0, int.MaxValue], ["0", "2147483647"], Explicit: true),
        6 => new(0, [new("0", 0, false, 1)], false, [0], [0], ["0"], Shared: true),
        7 => new(0, [], true, [], [0], ["0"], Shared: true),
        8 => new(1, [], false, [], [0, 1], ["0", "1"]),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}
