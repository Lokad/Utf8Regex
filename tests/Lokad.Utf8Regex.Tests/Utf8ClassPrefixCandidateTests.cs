using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Tests;

[Collection(Utf8RuntimeAllocationCollection.Name)]
public sealed class Utf8ClassPrefixCandidateTests
{
    [Theory]
    [InlineData(@"(?:Sherlock\s+Holmes|Watson)")]
    [InlineData(@"(?:Watson|Sherlock\s+Holmes)")]
    [InlineData(@"(?:Sherlock\s+Holmes|Holmes)")]
    public void MixedAlternationKeepsBothSourceArms(string pattern)
    {
        const string text = "é SherlockWatson; Sherlock\u0085Holmes; Sherlock\u00a0Holmes; Sherlock\u2003Holmes; Watson! Holmes";
        var input = Encoding.UTF8.GetBytes(text);
        var expected = new Regex(pattern, RegexOptions.CultureInvariant).Matches(text);
        using var tested = new Utf8Regex(pattern, RegexOptions.CultureInvariant);
        Assert.Equal(expected.Count, tested.Count(input));
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected[0].Index));
        Assert.Equal(new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(expected[0].ValueSpan)), tested.Match(input));
    }

    [Theory]
    [InlineData("A fly went by. Early and only cases end calmly near the orderly line.", 5)]
    [InlineData("ly fly flyly flyer fly_", 2)]
    [InlineData("ly_ly _ly 0ly fly", 4)]
    [InlineData("éfly\u200d fly\u200c\u2003fly \u0301fly", 2)]
    [InlineData("flyé ély a\u200dfly \u200cély !\u0301ly", 2)]
    public void ShortWordSuffixCountKeepsBothUnicodeBoundaries(string text, int expected)
    {
        const string pattern = @"\b\w+ly\b";
        var input = Encoding.UTF8.GetBytes(text);
        using var regex = new Utf8Regex(pattern, RegexOptions.CultureInvariant);
        using var bounded = new Utf8Regex(pattern, RegexOptions.CultureInvariant,
            new() { ResourcePolicy = new() { MaxDepth = 1024 } });
        Assert.Equal(expected, new Regex(pattern, RegexOptions.CultureInvariant).Count(text));
        Assert.Equal(expected, regex.Count(input));
        Assert.Equal(expected, bounded.Count(input));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal(cancellation.Token,
            Assert.Throws<OperationCanceledException>(() => regex.Count(input, cancellation.Token)).CancellationToken);
    }

    [Fact]
    public void ShortWordSuffixCountTreatsSupplementaryLettersAsScalars()
    {
        using var tested = new Utf8Regex(@"\b\w+ly\b", RegexOptions.CultureInvariant);
        Assert.Equal(2, tested.Count("𐐀ly😀 \u200d𐐀ly 𐐀ly𐐀 𐐀ly"u8));
    }

    [Fact]
    public void VerifiedCapturedClassWindowKeepsSlotsHistoryAndBackreferences()
    {
        const string pattern = @"(\w+): (\w+)";
        var prefix = "Ω " + string.Concat(Enumerable.Repeat("x:  /:; t: ! y: .; ", 64));
        var input = Encoding.UTF8.GetBytes(prefix + "clé: result");
        var start = Encoding.UTF8.GetByteCount(prefix);
        var key = new Utf8CaptureRange(start, start + 4);
        var value = new Utf8CaptureRange(start + 6, input.Length);
        using var source = new CancellationTokenSource();
        using var bounded = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = Funded
        });
        Assert.True(bounded.IsMatch(input, source.Token));
        Assert.Equal(new Utf8CaptureRange(start, input.Length), bounded.Match(input, cancellationToken: source.Token));
        Assert.False(bounded.IsMatch("Ω!: value clé: ."u8, source.Token));
        Assert.False(bounded.IsMatch("clé: "u8, source.Token));
        Assert.True(bounded.IsMatch("clé: . clé: β42"u8, source.Token));

        using var regex = new Utf8Regex(pattern);
        Assert.Equal(new Utf8CaptureRange(0, 8), regex.Match("foo: bar; baz: quux"u8));
        Assert.Equal(1, regex.Count(input, source.Token));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[3];
        Assert.Equal(new Utf8CaptureRange(start, input.Length), regex.Match(input, 0, slots, source.Token));
        Assert.Equal(key, slots[1]);
        Assert.Equal(value, slots[2]);
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: source.Token);
        Assert.True(cursor.MoveNext(out var captured));
        Assert.Equal(key, Assert.Single(captured.GetCaptures(1).ToArray()));
        Assert.Equal(value, Assert.Single(captured.GetCaptures(2).ToArray()));
        Assert.False(cursor.MoveNext(out _));

        using var backreference = new Utf8Regex(@"(\w+): \1\b");
        Assert.False(backreference.IsMatch(input, source.Token));
        Assert.Equal(0, backreference.Count(input, source.Token));
        Assert.True(backreference.IsMatch("clé: clé"u8, source.Token));
    }

    [Theory]
    [InlineData(@"(\w+): (\w+)", 128, false)]
    [InlineData(@"(\w+): (\w{2,4})", 128, false)]
    [InlineData(@"(\w+): (\w+)", 8, false)]
    [InlineData(@"(?<key>\w+): (\w+)", 128, true)]
    [InlineData(@"(?<slot>\w+): (?<slot>\w+)", 128, true)]
    public void CapturedClassWindowKeepsTheRequestedSlotAcrossRetryAndByteFloor(
        string pattern, int depth, bool suffixInFirstSlot)
    {
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded with { MaxDepth = (uint)depth } });
        using var token = new CancellationTokenSource();
        var input = "é: . Ω𐐀key: β42!"u8;
        var start = "é: . Ω"u8.Length;
        var delimiter = start + "𐐀key"u8.Length;
        var value = delimiter + ": "u8.Length;
        var end = value + "β42"u8.Length;
        var requested = suffixInFirstSlot ? new Utf8CaptureRange(value, end) : new Utf8CaptureRange(start, delimiter);
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[2];

        Assert.Equal(new Utf8CaptureRange(start - "Ω"u8.Length, end), regex.Match(input, 0, slots, token.Token));
        Assert.Equal(suffixInFirstSlot ? requested : new(start - "Ω"u8.Length, delimiter), slots[1]);
        Assert.Equal(new Utf8CaptureRange(start, end), regex.Match(input, start, slots, token.Token));
        Assert.Equal(requested, slots[1]);
        Assert.False(regex.Match(input, start, slots, token.Token, endOffsetInBytes: value).Success);
        Assert.False(slots[1].Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalCapturedValueKeepsOriginalInterruptionAndClearsSlots(bool expire)
    {
        var input = Encoding.UTF8.GetBytes("clé: " + new string('v', 1 << 18));
        using var token = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        using var regex = new Utf8Regex(@"(\w+): (\w+)", policy: new()
        {
            MatchTimeout = expire ? TimeSpan.FromMilliseconds(20) : Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        Utf8CaptureRange[] slots = [new(1, 2), new(1, 2), new(1, 2)];
        var session = Utf8SearchDiagnosticsSession.Start(steps =>
        {
            if (steps < 64) return;
            if (expire) ticks = 50; else token.Cancel();
        });
        try
        {
            var failure = Record.Exception(() => regex.Match(input, 0, slots, token.Token));
            if (expire) Assert.IsType<RegexMatchTimeoutException>(failure);
            else Assert.Equal(token.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
            Assert.All(slots, slot => Assert.False(slot.Success));
        }
        finally { session.Complete(); }
    }

    [Theory]
    [InlineData(": ")]
    [InlineData(":: ")]
    public void OrdinalBackreferenceWindowKeepsLaterStartsAndWideCaptures(string delimiter)
    {
        var pattern = @"(\w+)" + delimiter + @"\1\b";
        var prefix = new string('!', 2046) + "Ω " + string.Concat(Enumerable.Repeat($"key{delimiter}value; ", 64));
        var text = prefix + $"clékey{delimiter}key; clé{delimiter}clé; key{delimiter}";
        var expected = new Regex(pattern).Matches(text);
        Assert.Equal(2, expected.Count);
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes(prefix + "key" + delimiter), source.Token));
        Assert.True(regex.IsMatch(input, source.Token));
        Assert.Equal(expected.Count, regex.Count(input, source.Token));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[2];
        var first = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected[0].Index));
        Assert.Equal(new Utf8CaptureRange(first, first + expected[0].Length), regex.Match(input, 0, slots, source.Token));
        Assert.Equal(new Utf8CaptureRange(first, first + 3), slots[1]);
        using var cursor = regex.CreateMatchCursor(input, slots[0].EndOffsetInBytes, source.Token);
        Assert.True(cursor.MoveNext(out var wide));
        var second = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected[1].Index));
        Assert.Equal(new Utf8CaptureRange(second, second + Encoding.UTF8.GetByteCount(expected[1].Value)), wide.Value);
        Assert.Equal(new Utf8CaptureRange(second, second + 4), Assert.Single(wide.GetCaptures(1).ToArray()));
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(@"(\w+)\s+(Holmes|Watson)", RegexOptions.None)]
    [InlineData(@"(\w+)\s+(Holmes|Watson)", RegexOptions.CultureInvariant)]
    [InlineData(@"(\w+)\s+(Watson|Holmes)", RegexOptions.CultureInvariant)]
    public void RequiredFamilyKeepsStartsBeforeAnUnalignedFirstLiteral(string pattern, RegexOptions options)
    {
        var text = new string('a', 4096) + "!ΩHolmes\u2003Watson!é\u0085Holmes";
        var input = Encoding.UTF8.GetBytes(text);
        var expected = new Regex(pattern, options).Matches(text, 1);
        Assert.Equal(2, expected.Count);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, options, new() { ResourcePolicy = new() { MaxDepth = 4096 } });

        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[3];
        Assert.Equal(Range(expected[0]), regex.Match(input, 1, slots, source.Token));
        Assert.Equal(Range(expected[0].Groups[1]), slots[1]);
        Assert.Equal(Range(expected[0].Groups[2]), slots[2]);
        Assert.Equal(expected.Count, regex.Count(input, source.Token));
        using var cursor = regex.CreateMatchCursor(input, 1, source.Token);
        foreach (Match match in expected)
        {
            Assert.True(cursor.MoveNext(out var actual));
            Assert.Equal(Range(match), actual.Value);
            Assert.Equal(Range(match.Groups[1]), Assert.Single(actual.GetCaptures(1).ToArray()));
            Assert.Equal(Range(match.Groups[2]), Assert.Single(actual.GetCaptures(2).ToArray()));
        }
        Assert.False(cursor.MoveNext(out _));

        Utf8CaptureRange Range(Group group) => new(Encoding.UTF8.GetByteCount(text.AsSpan(0, group.Index)),
            Encoding.UTF8.GetByteCount(text.AsSpan(0, group.Index + group.Length)));
    }

    [Theory]
    [InlineData(0, " Jane Holmes! Watson then John Watson; no other ")]
    [InlineData(46, " Jane Holmes! Watson then John Watson; no other ")]
    [InlineData(0, "😀éΩHolmes! Watson then JohnWatson; no other")]
    [InlineData(0, "Watson! \u200dé\u2003Holmes; \u0301Watson! Bo Watson")]
    public void ShortAlignedFamilyKeepsFirstRangeAndNonoverlappingCount(int padding, string tail)
    {
        const string pattern = @"(\w+)\s+(Holmes|Watson)";
        var text = new string(' ', padding) + tail;
        var input = Encoding.UTF8.GetBytes(text);
        var expected = new Regex(pattern, RegexOptions.CultureInvariant).Matches(text);
        using var tested = new Utf8Regex(pattern, RegexOptions.CultureInvariant);
        var first = tested.Match(input);
        Assert.Equal(expected.Count, tested.Count(input));
        Assert.Equal(expected.Count != 0, first.Success);
        if (expected.Count != 0)
        {
            var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected[0].Index));
            Assert.Equal(new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(expected[0].ValueSpan)), first);
        }
    }

    [Theory]
    [InlineData("Holmes")]
    [InlineData("Holmesx")]
    [InlineData("Watson")]
    public void AlignedFamilyKeepsTheWinningAlternativeAndCaptureHistory(string suffix)
    {
        const string pattern = @"(\w+)\s+(Holmesx|Holmes|Watson)";
        var text = "aΩ\u2003" + suffix + "!" + new string('!', 256);
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Assert.True(regex.IsMatch(input, source.Token));
        Assert.True(regex.IsMatch(Encoding.UTF8.GetBytes("Holmes! " + text), source.Token));
        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes("Holmes!" + new string('!', 256)), source.Token));
        const int start = 1; // The first byte and UTF-16 code unit are both ASCII.
        var expected = new Regex(pattern, RegexOptions.CultureInvariant).Match(text, start);
        Assert.True(expected.Success);
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[3];
        Assert.Equal(Range(expected), regex.Match(input, start, slots, source.Token));
        Assert.Equal(Range(expected.Groups[1]), slots[1]);
        Assert.Equal(Range(expected.Groups[2]), slots[2]);
        using var cursor = regex.CreateMatchCursor(input, start, source.Token);
        Assert.True(cursor.MoveNext(out var captured));
        Assert.Equal(slots[1], Assert.Single(captured.GetCaptures(1).ToArray()));
        Assert.Equal(slots[2], Assert.Single(captured.GetCaptures(2).ToArray()));

        Utf8CaptureRange Range(Group group) => new(Encoding.UTF8.GetByteCount(text.AsSpan(0, group.Index)),
            Encoding.UTF8.GetByteCount(text.AsSpan(0, group.Index + group.Length)));
    }

    [Fact]
    public void ProvedClassPrefixKeepsTheCaptureAtASupplementaryByteFloor()
    {
        const string pattern = @"(\w+)\s+(Holmes|Watson)";
        using var regex = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = new() { MaxDepth = 128, MaxWorkingBytes = 4096 }
        });
        using var source = new CancellationTokenSource();
        var input = Encoding.UTF8.GetBytes(new string('!', 512) + "Ω𐐀\u2003Watson!" + new string('!', 320));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[3];
        var match = regex.Match(input, startOffsetInBytes: 514, captures: slots, cancellationToken: source.Token);
        Assert.Equal(new Utf8CaptureRange(514, 527), match);
        Assert.Equal(match, slots[0]);
        Assert.Equal(new Utf8CaptureRange(514, 518), slots[1]);
        Assert.Equal(new Utf8CaptureRange(521, 527), slots[2]);
    }

    [Fact]
    public void CountKeepsEarlierFamilyMatchesAcrossALongLaterPrefix()
    {
        const string pattern = @"(\w+)\s+(Holmes|Watson)";
        var block = new string('!', 96) + "é\u2003Holmes! Ω\u2028Watson!";
        var prefix = string.Concat(Enumerable.Repeat(block, 32));
        using var regex = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = Funded
        });
        using var source = new CancellationTokenSource();
        Assert.Equal(64, regex.Count(Encoding.UTF8.GetBytes(prefix), source.Token));
        // The second word extends past the short rewind.
        var tail = " Holmes!" + new string('é', 48) + " Watson!";
        Assert.Equal(65, regex.Count(Encoding.UTF8.GetBytes(prefix + tail), source.Token));
    }

    [Theory]
    [InlineData("Holmes")]
    [InlineData("Holmesx")]
    [InlineData("Watson")]
    public void LongAlignedFamilyKeepsTheLeftmostSplitAndCaptureHistory(string suffix)
    {
        const string pattern = @"(\w+)\s+(Holmesx|Holmes|Watson)";
        var decoy = new string(' ', 160) + "Watson! ";
        var word = new string('β', 48) + "Holmes" + new string('a', 65);
        var space = new string(' ', 96) + "\u0085\u2028\u2003";
        var text = decoy + word + space + suffix + "! Ω\u2003Watson";
        var input = Encoding.UTF8.GetBytes(text);
        var reference = new Regex(pattern, RegexOptions.CultureInvariant);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes(decoy), source.Token));
        Assert.Equal(2, regex.Count(input, source.Token));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[3];

        foreach (var floor in new[] { 0, decoy.Length + 7, decoy.Length + word.Length + 2 })
        {
            var expected = reference.Match(text, floor);
            Assert.True(expected.Success);
            Assert.Equal(Range(expected), regex.Match(input, Offset(floor), slots, source.Token));
            Assert.Equal(Range(expected.Groups[1]), slots[1]);
            Assert.Equal(Range(expected.Groups[2]), slots[2]);
        }

        using var cursor = regex.CreateMatchCursor(input, 0, source.Token);
        foreach (Match expected in reference.Matches(text))
        {
            Assert.True(cursor.MoveNext(out var actual));
            Assert.Equal(Range(expected), actual.Value);
            Assert.Equal(Range(expected.Groups[1]), Assert.Single(actual.GetCaptures(1).ToArray()));
            Assert.Equal(Range(expected.Groups[2]), Assert.Single(actual.GetCaptures(2).ToArray()));
        }
        Assert.False(cursor.MoveNext(out _));

        int Offset(int index) => Encoding.UTF8.GetByteCount(text.AsSpan(0, index));
        Utf8CaptureRange Range(Group group) => new(Offset(group.Index), Offset(group.Index + group.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedClassFamilyCandidatesObserveInterruption(bool expire)
    {
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Holmes!Watson! ", 128)));
        using var source = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        using var regex = new Utf8Regex(@"(\w+)\s+(Holmes|Watson)", policy: new()
        {
            MatchTimeout = expire ? TimeSpan.FromMilliseconds(20) : Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        var session = Utf8SearchDiagnosticsSession.Start(_ =>
        {
            if (expire) ticks = 50;
            else source.Cancel();
        });
        try
        {
            var failure = Record.Exception(() => regex.Count(input, source.Token));
            if (expire) Assert.IsType<RegexMatchTimeoutException>(failure);
            else Assert.Equal(source.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
        }
        finally { session.Complete(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualTerminalClassesRequireAScalarOnBothSidesOfTheDelimiter(bool captures)
    {
        var pattern = captures ? @"([\w.+-]+)@([\p{L}.]+)\.([\p{L}.]+)" : @"[\w.+-]+@[\p{L}.]+\.[\p{L}.]+";
        var reference = new Regex(pattern);
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        using var source = new CancellationTokenSource();
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[captures ? 4 : 1];
        foreach (var suffix in new[] { "a@.β", "a@β.", "a@β..", "a@β.γ", "a@β.γ.δ", "a@....",
            "a@" + new string('β', 48) + ".γ", "a@β." + new string('γ', 1200) + "." })
        {
            var text = new string('!', 260) + suffix;
            var input = Encoding.UTF8.GetBytes(text);
            var expected = reference.Match(text);
            Assert.Equal(expected.Success, regex.IsMatch(input, source.Token));
            var range = expected.Success
                ? new Utf8CaptureRange(Encoding.UTF8.GetByteCount(text.AsSpan(0, expected.Index)),
                    Encoding.UTF8.GetByteCount(text.AsSpan(0, expected.Index + expected.Length)))
                : default;
            Assert.Equal(range, regex.Match(input, cancellationToken: source.Token));
            Assert.Equal(reference.Count(text), regex.Count(input, source.Token));
            if (captures)
            {
                Assert.Equal(range, regex.Match(input, 0, slots, source.Token));
                if (!expected.Success)
                {
                    foreach (var slot in slots) Assert.False(slot.Success);
                    continue;
                }
                for (var group = 1; group < slots.Length; group++)
                {
                    var capture = expected.Groups[group];
                    Assert.Equal(new Utf8CaptureRange(Encoding.UTF8.GetByteCount(text.AsSpan(0, capture.Index)),
                        Encoding.UTF8.GetByteCount(text.AsSpan(0, capture.Index + capture.Length))), slots[group]);
                }
                var second = slots[2];
                Assert.Equal(range, regex.Match(input, 0, slots[..3], source.Token));
                Assert.Equal(second, slots[2]);

                // Clipping at the selected separator can leave an earlier dot
                // in the clipped subject. Compare all slots at that end too.
                var end = expected.Groups[2].Index + expected.Groups[2].Length;
                var clipped = reference.Match(text[..end]);
                var match = regex.Match(input, 0, slots, source.Token, endOffsetInBytes: second.EndOffsetInBytes);
                Assert.Equal(clipped.Success, match.Success);
                for (var group = 0; group < slots.Length; group++)
                {
                    var capture = clipped.Groups[group];
                    var expectedSlot = capture.Success
                        ? new Utf8CaptureRange(Encoding.UTF8.GetByteCount(text.AsSpan(0, capture.Index)),
                            Encoding.UTF8.GetByteCount(text.AsSpan(0, capture.Index + capture.Length)))
                        : default;
                    Assert.Equal(expectedSlot, slots[group]);
                }
            }
        }
    }

    [Fact]
    public void VerifiedClassDelimiterKeepsWorkBoundAndWideLabelEndpoints()
    {
        using var regex = new Utf8Regex(@"[\w.+-]+@[\w-]+\.[\w.-]+", policy: new()
        {
            ResourcePolicy = Funded
        });
        using var source = new CancellationTokenSource();
        var prefix = "Ω " + string.Concat(Enumerable.Repeat("a@label! x@.bar; t@p.; ", 64));
        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes(prefix), source.Token));
        var input = Encoding.UTF8.GetBytes(prefix + "u@b.example");
        Assert.True(regex.IsMatch(input, source.Token));
        Assert.Equal(new Utf8CaptureRange(Encoding.UTF8.GetByteCount(prefix), input.Length),
            regex.Match(input, cancellationToken: source.Token));
        Assert.Equal(1, regex.Count(input, source.Token));

        // The first wide scalar can begin before or after the proof's edge.
        foreach (var length in new[] { 88, 89, 90 })
        {
            var value = "u@" + new string('a', length) + "β.γ";
            var bytes = Encoding.UTF8.GetBytes("Ω " + value + new string('!', 256));
            Assert.True(regex.IsMatch(bytes, source.Token));
            Assert.Equal(new Utf8CaptureRange(3, 3 + Encoding.UTF8.GetByteCount(value)),
                regex.Match(bytes, cancellationToken: source.Token));
        }

        Assert.True(regex.IsMatch("é@@β! λ@b.cd"u8, source.Token));
    }

    [Fact]
    public void CountAcrossAlignedDelimitersKeepsCompleteNonOverlappingEndpoints()
    {
        const string pattern = @"[\w.+-]+@[\w-]+\.[\w.-]+";
        var prefix = new string('!', 260) + "Ω x@.bar; t@p. ";
        var text = prefix + "α@β.γ.δ@b.cd " + "q@" + new string('β', 90) + ".γ; λ@b?.cd";
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        var expected = new Regex(pattern).Matches(text);
        Assert.Equal(2, expected.Count);
        Assert.Equal(expected.Count, regex.Count(input, source.Token));
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: source.Token);
        foreach (Match match in expected)
        {
            Assert.True(cursor.MoveNext(out var observed));
            Utf8MatchSequence.AssertRange(observed.Value, text, match.Index, match.Length);
        }
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(100)]
    public void PreparedLabelRangeKeepsItsByteFloorAndGreedyEnd(int labelLength)
    {
        const string pattern = @"[\w.+-]+@[\w-]+\.[\w.-]+";
        const string before = "😀 pré";
        var throughLabel = before + ".fix@b." + new string('c', labelLength);
        var input = Encoding.UTF8.GetBytes(throughLabel + "é-δ ! gone@no; tail@d.e");
        var floor = Encoding.UTF8.GetByteCount(before);
        var end = Encoding.UTF8.GetByteCount(throughLabel);
        var first = new Utf8CaptureRange(floor, end + "é-δ"u8.Length);
        var captures = new[] { default(Utf8CaptureRange), new Utf8CaptureRange(0, 1) };
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        Assert.Equal(new Utf8CaptureRange(floor, end),
            regex.Match(input, floor, captures, token.Token, endOffsetInBytes: end));
        Assert.Equal(new Utf8CaptureRange(floor, end), captures[0]);
        Assert.Equal(new Utf8CaptureRange(0, 1), captures[1]);
        Assert.Equal(first, regex.Match(input, floor, captures, token.Token));
        using var cursor = regex.CreateMatchCursor(input, floor, token.Token);
        Assert.True(cursor.MoveNext(out var range));
        Assert.Equal(first, range.Value);
        Assert.True(cursor.MoveNext(out range));
        Assert.Equal(new Utf8CaptureRange(input.Length - "tail@d.e"u8.Length, input.Length), range.Value);
        Assert.False(cursor.MoveNext(out _));
    }

    [Fact]
    public void VerifiedPrefixKeepsWorkBoundAndWideRepeatEndpoints()
    {
        using var regex = new Utf8Regex(@"Sherlock\s+Holmes", policy: new()
        {
            ResourcePolicy = Funded
        });
        using var source = new CancellationTokenSource();
        var prefix = "Ω " + string.Concat(Enumerable.Repeat("Sherlock Holmer! ", 128));
        const string matchText = "Sherlock \nHolmes";
        var input = Encoding.UTF8.GetBytes(prefix + matchText);
        Assert.True(regex.IsMatch(input, source.Token));
        Assert.Equal(new Utf8CaptureRange(Encoding.UTF8.GetByteCount(prefix), input.Length),
            regex.Match(input, cancellationToken: source.Token));

        // Move a wider whitespace scalar across the bounded proof's edge.
        foreach (var spaces in new[] { 86, 87, 88 })
        {
            var value = "Sherlock" + new string(' ', spaces) + "\u2003Holmes";
            var bytes = Encoding.UTF8.GetBytes("Ω " + value + new string('!', 256));
            Assert.True(regex.IsMatch(bytes, source.Token));
            Assert.Equal(new Utf8CaptureRange(3, 3 + Encoding.UTF8.GetByteCount(value)),
                regex.Match(bytes, cancellationToken: source.Token));
        }
    }

    [Fact]
    public void RejectedPreparedPrefixKeepsAnOverlappingLiteral()
    {
        using var regex = new Utf8Regex(@"abab\s+end", policy: new() { ResourcePolicy = Funded });
        using var source = new CancellationTokenSource();
        Assert.True(regex.IsMatch("ababab end"u8, source.Token));
        Assert.False(regex.IsMatch("ababab en"u8, source.Token));
        Assert.Equal(1, regex.Count("ababab end"u8, source.Token));
        Assert.Equal(0, regex.Count("ababab en"u8, source.Token));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];
        Assert.Equal(new Utf8CaptureRange(2, 10), regex.Match("ababab end"u8, 0, slots, source.Token));
        Assert.False(regex.Match("ababab end"u8, 0, slots, source.Token, endOffsetInBytes: 9).Success);
        Assert.False(slots[0].Success);
        Assert.False(regex.Match("aba"u8, 0, slots, source.Token).Success);
    }

    [Theory]
    [InlineData("Sherlock Holmes", "Sherlock Holmes")]
    [InlineData("𐐀\u0085Holmesian", "𐐀\u0085Holmes")]
    [InlineData("Holmes! 😀Ω\u2003Holmesian", "Ω\u2003Holmes")]
    [InlineData("Holmes! 😀\u2003Holmesian", null)]
    [InlineData("word! Holmes", null)]
    public void TerminalRepeatKeepsRejectedHitsAndWideScalars(string text, string? value)
    {
        const string pattern = @"\w+\s+Holmes";
        using var regex = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = Funded with { MaxWorkingBytes = 1 }
        });
        using var token = new CancellationTokenSource();
        Assert.True(regex.SearchPlan.HasTerminalRepeatPrefix);
        var input = Encoding.UTF8.GetBytes(text);
        var start = value is null ? 0 : Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf(value, StringComparison.Ordinal)));
        var expected = value is null ? default : new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(value));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];
        Assert.Equal(value is not null, regex.IsMatch(input, token.Token));
        Assert.Equal(expected, regex.Match(input, 0, slots, token.Token));
        Assert.Equal(expected, slots[0]);
    }

    [Fact]
    public void TerminalRepeatKeepsAnUnresolvedFirstHitAtTheByteFloor()
    {
        const string beforeFloor = "Ω! Sherlock";
        var first = "shire" + new string(' ', 180) + "\u2003Holmes";
        var input = Encoding.UTF8.GetBytes(beforeFloor + first + "! Watson Holmes");
        var floor = Encoding.UTF8.GetByteCount(beforeFloor);
        var end = floor + Encoding.UTF8.GetByteCount(first);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(@"\w+\s+Holmes", policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.True(regex.SearchPlan.HasTerminalRepeatPrefix);
        Assert.Equal(new Utf8CaptureRange(floor, end), regex.Match(input, floor, slots, token.Token));
        Assert.Equal(new Utf8CaptureRange(floor, end), slots[0]);
        Assert.Equal(new Utf8CaptureRange(floor, end), regex.Match(input, floor, cancellationToken: token.Token));
        Assert.False(regex.Match(input, floor, slots, token.Token, endOffsetInBytes: end - 1).Success);
        Assert.False(slots[0].Success);
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    public void TerminalRepeatKeepsTheEarliestRangeAroundTheRewindLimit(int wordLength)
    {
        const string prefix = ": Holmes! - Holmes! ";
        var first = new string('a', wordLength) + "z Holmes";
        var input = Encoding.UTF8.GetBytes(prefix + first + "! Watson Holmes");
        using var tested = new Utf8Regex(@"\w+\s+Holmes", RegexOptions.CultureInvariant);
        Assert.Equal(new Utf8CaptureRange(prefix.Length, prefix.Length + first.Length), tested.Match(input));
        Assert.Equal(2, tested.Count(input));
    }

    [Fact]
    public void PreparedLeadingLiteralKeepsAnUnresolvedSuffixAtTheFirstHit()
    {
        const string prefix = "Sherlock Holmes! 😀 ";
        var first = "Sherlock" + new string(' ', 180) + "\u2003Holmes";
        const string later = "Sherlock Holmes";
        var text = prefix + first + "! " + later;
        var input = Encoding.UTF8.GetBytes(text);
        var floor = Encoding.UTF8.GetByteCount(prefix);
        var end = floor + Encoding.UTF8.GetByteCount(first);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(@"Sherlock\s+Holmes", policy: new() { ResourcePolicy = Funded });

        Assert.Equal(new Utf8CaptureRange(floor, end), regex.Match(input, floor, cancellationToken: token.Token));
        Assert.False(regex.Match(input, floor, cancellationToken: token.Token, endOffsetInBytes: end - 1).Success);
        using var cursor = regex.CreateMatchCursor(input, floor, token.Token);
        Assert.True(cursor.MoveNext(out var result));
        Assert.Equal(new Utf8CaptureRange(floor, end), result.Value);
        Assert.True(cursor.MoveNext(out result));
        Assert.Equal(new Utf8CaptureRange(input.Length - later.Length, input.Length), result.Value);
        Assert.False(cursor.MoveNext(out _));
        Assert.Equal(3, regex.Count(input, token.Token));
    }

    [Theory]
    [InlineData(2044)]
    [InlineData(2045)]
    [InlineData(2046)]
    public void PreparedRepeatCountKeepsOverlappingPrefixesAcrossSearchWindows(int position)
    {
        using var regex = new Utf8Regex(@"abab\s+end", policy: new() { ResourcePolicy = Funded });
        var text = "abab end!".PadRight(position, '!') + "ababab\u2003end!abab end";
        Assert.Equal(3, regex.Count(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedRepeatCountChecksInterruptionBeforeReturning(bool expire)
    {
        var reads = 0;
        var stopAt = int.MaxValue;
        using var source = new CancellationTokenSource();
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
        {
            if (++reads != stopAt) return 0;
            if (expire) return 50;
            source.Cancel();
            return 0;
        });
        using var regex = new Utf8Regex(@"Sherlock\s+Holmes", policy: new()
        {
            MatchTimeout = TimeSpan.FromMilliseconds(20),
            ResourcePolicy = Funded
        });
        var input = Encoding.UTF8.GetBytes("Sherlock Holmes " + new string('!', 4096) + "Sherlock\u2003Holmes");
        reads = 0;
        Assert.Equal(2, regex.Count(input, source.Token));
        stopAt = reads;
        Assert.True(stopAt > 1);
        reads = 0;

        var failure = Record.Exception(() => regex.Count(input, source.Token));
        if (expire) Assert.IsType<RegexMatchTimeoutException>(failure);
        else Assert.Equal(source.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
    }

    [Theory]
    [InlineData("http://?query", false)]
    [InlineData("http:", false)]
    [InlineData("https://", false)]
    [InlineData("http://a", true)]
    [InlineData("https://host/path?query", true)]
    [InlineData("http://😀/path", true)]
    [InlineData("http://?query https://Ω/δρομή", true)]
    [InlineData("http://\u2003?", false)]
    public void PreparedOptionalLiteralRequiresTheFirstMemberOfTheNonemptyRun(string text, bool found)
    {
        const string pattern = @"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?";
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Assert.Equal(found, regex.IsMatch(input, source.Token));
        var expected = Regex.Match(text, pattern);
        Assert.Equal(found, expected.Success);
        var actual = regex.Match(input, cancellationToken: source.Token);
        Assert.Equal(found, actual.Success);
        if (found) Utf8MatchSequence.AssertRange(actual, text, expected.Index, expected.Length);
    }

    [Theory]
    [InlineData("httpxyΩ", true)]
    [InlineData("httpxxyΩ", true)]
    [InlineData("httpxΩ", false)]
    public void PreparedOptionalLiteralKeepsAnOverlappingRequiredByte(string text, bool found)
    {
        using var regex = new Utf8Regex(@"httpx?xy[^\s?]+", policy: new() { ResourcePolicy = Funded });
        Assert.Equal(4, regex.RequiredLiteralContinuation);
        var input = Encoding.UTF8.GetBytes(text);
        Assert.Equal(found, regex.IsMatch(input));
        Assert.Equal(found ? new Utf8CaptureRange(0, input.Length) : default, regex.Match(input));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedNegatedRunsKeepGreedyEndpointsAndWideFallback(bool longFirstPath)
    {
        const string pattern = @"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?";
        var firstPath = longFirstPath ? new string('v', 150) : "path";
        var text = new string(' ', 260) + "http://?missing https://host/" + firstPath + "?first?second#stop " +
            "https://😀.test/path https://a/" + new string('v', 130) + "#tail";
        var input = Encoding.UTF8.GetBytes(text);
        var expected = new Regex(pattern).Matches(text);
        using var source = new CancellationTokenSource();
        using var uncompiled = new Utf8Regex(pattern, RegexOptions.CultureInvariant);
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.Equal(3, expected.Count);
        Assert.Equal(expected.Count, uncompiled.Count(input));
        Utf8MatchSequence.AssertRange(uncompiled.Match(input), text, expected[0].Index, expected[0].Length);
        Assert.Equal(expected.Count, regex.Count(input, source.Token));
        var first = regex.Match(input, 0, slots, source.Token);
        Utf8MatchSequence.AssertRange(first, text, expected[0].Index, expected[0].Length);
        Assert.Equal(first, slots[0]);
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: source.Token);
        foreach (Match match in expected)
        {
            Assert.True(cursor.MoveNext(out var result));
            Utf8MatchSequence.AssertRange(result.Value, text, match.Index, match.Length);
            var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, match.Index));
            var direct = regex.Match(input, start, slots, source.Token);
            Assert.Equal(result.Value, direct);
            Assert.Equal(direct, slots[0]);
        }
        Assert.False(cursor.MoveNext(out _));
    }

    [Fact]
    public void OptionalLiteralCountPreservesPrefixSeamsAndUnprovedRanges()
    {
        const string pattern = @"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?";
        const string rejected = "http?missing hhttp:://bad";
        // Four prefix bytes start at the final admitted start of the first window.
        var text = rejected + new string(' ', 2044 - rejected.Length) +
            "https://host?http://wrapped http://Ω/path?#stop http://final?";
        var input = Encoding.UTF8.GetBytes(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        Assert.Equal(4, regex.RequiredLiteralContinuation);
        Assert.Equal(3, Regex.Count(text, pattern));
        Assert.Equal(3, regex.Count(input, token.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalLiteralMatchChecksInterruptionAfterRejectedCandidates(bool expire)
    {
        var reads = 0;
        var stopAt = int.MaxValue;
        using var source = new CancellationTokenSource();
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
        {
            if (++reads != stopAt) return 0;
            if (expire) return 50;
            source.Cancel();
            return 0;
        });
        using var regex = new Utf8Regex(@"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?", RegexOptions.CultureInvariant,
            new() { MatchTimeout = TimeSpan.FromMilliseconds(20), ResourcePolicy = Funded });
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("http:///? httpss://bad http:// # ", 140)));
        reads = 0;
        Assert.False(regex.Match(input, cancellationToken: source.Token).Success);
        stopAt = reads;
        Assert.True(stopAt > 1);
        reads = 0;

        var failure = Record.Exception(() => regex.Match(input, cancellationToken: source.Token));
        if (expire) Assert.IsType<RegexMatchTimeoutException>(failure);
        else Assert.Equal(source.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
    }

    [Theory]
    [InlineData(@"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]*)?", true)]
    [InlineData(@"https?://[^\s/?#]+[^\s?#!]*(?:\?[^\s#]*)?", false)]
    [InlineData(@"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#!]*)?", false)]
    [InlineData(@"https?://[^\s/?#]+[^\s?#]*(?:\?[^\s#]+)?", false)]
    public void TerminalOptionalClassTailRequiresTheProvedAlphabets(string pattern, bool covered)
    {
        const string text = "☀ http:///missing http://a/path!more?q?!tail#stop";
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        var code = regex.Inspection.AvailableOwnedSliceProgram.Instructions;
        Assert.Equal(covered, code.Any(instruction => instruction.Kind == Utf8SliceInstructionKind.RepeatExit &&
            instruction.RepeatExitCoversOptionalTail));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        var query = text.IndexOf('?');
        foreach (var end in new[] { query, query + 1, text.Length })
        {
            var expected = Regex.Match(text[..end], pattern);
            Assert.True(expected.Success);
            var actual = regex.Match(input, 0, slots, source.Token, endOffsetInBytes: Encoding.UTF8.GetByteCount(text[..end]));
            Utf8MatchSequence.AssertRange(actual, text, expected.Index, expected.Length);
            Assert.Equal(actual, slots[0]);
            var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected.Index));
            Assert.Equal(actual, regex.Match(input, start, slots, source.Token, endOffsetInBytes: Encoding.UTF8.GetByteCount(text[..end])));
        }
    }

    [Theory]
    [InlineData(@"[a-z]+ing|[a-z]+ed|[a-z]+ly", 0)]
    [InlineData(@"[a-z]+ed|[a-z]+ing|[a-z]+ly", 0)]
    [InlineData(@"[a-z]+ing|[a-z]+ed|[a-z]+ly", 1845)] // The first run fills one block exactly.
    [InlineData(@"[a-z]+ing|[a-z]+ed|[a-z]+ly", 2038)]
    public void SharedAsciiSuffixAlternativesKeepPriorityAcrossRunsAndClippedRanges(string pattern, int padding)
    {
        var text = "é " + new string('a', 192) + "ing" + new string('x', padding) + "zzedzzly! walkinged";
        var input = Encoding.UTF8.GetBytes(text);
        var oracle = new Regex(pattern);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded with { MaxDepth = 1 } });
        var program = regex.Inspection.AvailableOwnedSliceProgram;
        Assert.Equal(Utf8SliceTerminalRootKind.AsciiSuffixAlternatives, program.TerminalRoot);
        Assert.Empty(program.NonBacktrackingOrderedClosures);
        Assert.Empty(program.NonBacktrackingEpsilonAncestors);
        Assert.Equal(oracle.IsMatch(text), regex.IsMatch(input, source.Token));
        Assert.Equal(oracle.Count(text), regex.Count(input, source.Token));
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: source.Token);
        foreach (Match expected in oracle.Matches(text))
        {
            Assert.True(cursor.MoveNext(out var selected));
            Utf8MatchSequence.AssertRange(selected.Value, text, expected.Index, expected.Length);
        }
        Assert.False(cursor.MoveNext(out _));

        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];
        var end = text.IndexOf('!');
        foreach (var start in new[] { 2, 194, 195 })
        {
            var expected = oracle.Match(text[..end], start);
            var range = regex.Match(input, Encoding.UTF8.GetByteCount(text.AsSpan(0, start)), slots, source.Token,
                endOffsetInBytes: Encoding.UTF8.GetByteCount(text.AsSpan(0, end)));
            Assert.True(expected.Success);
            Utf8MatchSequence.AssertRange(range, text, expected.Index, expected.Length);
            Assert.Equal(range, slots[0]);
        }
    }

    [Theory]
    [InlineData("[ab]+xaba|[ab]+ab|[ab]+bx", 0)]
    [InlineData("[ab]+ab|[ab]+xaba|[ab]+bx", 2045)]
    [InlineData("[ab]+bxaba|[ab]+ab|[ab]+x", 2046)]
    public void SharedAsciiSuffixAlternativesResumeAfterCrossingRuns(string pattern, int padding)
    {
        var text = "é 😀 aab" + new string('b', padding) + "xabababbx!bax!ab";
        var input = Encoding.UTF8.GetBytes(text);
        var oracle = new Regex(pattern, RegexOptions.Compiled);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Assert.Equal(Utf8SliceTerminalRootKind.AsciiSuffixAlternatives, regex.Inspection.AvailableOwnedSliceProgram.TerminalRoot);
        Assert.Equal(oracle.Count(text), regex.Count(input, source.Token));
        var cursor = regex.EnumerateMatches(input, cancellationToken: source.Token);
        foreach (Match expected in oracle.Matches(text))
        {
            Assert.True(cursor.MoveNext());
            Utf8MatchSequence.AssertRange(cursor.Current, text, expected.Index, expected.Length);
        }
        Assert.False(cursor.MoveNext());

        var firstOutside = text.IndexOf('x');
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];
        foreach (var end in new[] { firstOutside, firstOutside + 1, firstOutside + 3, firstOutside + 4, text.Length })
        foreach (var start in new[] { 0, text.IndexOf("aab", StringComparison.Ordinal), firstOutside - 1, firstOutside })
        {
            var expected = oracle.Match(text[..end], start);
            var actual = regex.Match(input, Encoding.UTF8.GetByteCount(text.AsSpan(0, start)), slots, source.Token,
                endOffsetInBytes: Encoding.UTF8.GetByteCount(text.AsSpan(0, end)));
            Assert.Equal(expected.Success, actual.Success);
            if (expected.Success) Utf8MatchSequence.AssertRange(actual, text, expected.Index, expected.Length);
            Assert.Equal(actual, slots[0]);
        }
    }

    [Theory]
    [InlineData("None !Word? Valid next", true)]
    [InlineData("None !Word? Valid!", false)]
    [InlineData("😀\u2003Valid next", true)]
    [InlineData("😀 Valid\u2003next", true)]
    public void BoundedLookaroundKeepsBothScalarGuards(string text, bool found)
    {
        const string pattern = @"(?<=\s)[A-Z][a-z]+(?=\s)";
        var input = Encoding.UTF8.GetBytes(text);
        using var source = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Assert.Equal(found, regex.IsMatch(input, source.Token));
        var expected = Regex.Match(text, pattern);
        Assert.Equal(found, expected.Success);
        var actual = regex.Match(input, cancellationToken: source.Token);
        Assert.Equal(found, actual.Success);
        if (found) Utf8MatchSequence.AssertRange(actual, text, expected.Index, expected.Length);
    }

    [Theory]
    [InlineData(" ", " ", 2)]
    [InlineData(" ", " ", 86)]
    [InlineData(" ", " ", 87)]
    [InlineData("\u2003", " ", 180)]
    [InlineData(" ", "\u00a0", 2)]
    public void GuardedRangeKeepsItsFirstUnresolvedCandidateAndRightContext(string left, string right, int count)
    {
        var prefix = "Wrong!Wrong work! 😀" + left;
        var value = "Valid" + new string('a', count);
        var input = Encoding.UTF8.GetBytes(prefix + value + right + " Later ");
        var start = Encoding.UTF8.GetByteCount(prefix);
        var end = start + value.Length;
        var expected = new Utf8CaptureRange(start, end);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(@"(?<=\s)[A-Z][a-z]+(?=\s)", policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.Equal(expected, regex.Match(input, 0, slots, token.Token));
        Assert.Equal(expected, slots[0]);
        Assert.Equal(expected, regex.Match(input, start, slots, token.Token));
        Assert.False(regex.Match(input, start, slots, token.Token, endOffsetInBytes: end).Success);
        Assert.False(slots[0].Success);
    }

    [Theory]
    [InlineData("\u2003", " ", 0)]
    [InlineData(" ", "\u3000", 0)]
    [InlineData(" ", " ", 160)]
    public void GuardedIterationKeepsProvedHitsWhenTheNextCandidateNeedsTheVerifier(string left, string right, int padding)
    {
        const string pattern = @"(?<=\s)[A-Z][a-z]+(?=\s)";
        const string prefix = "😀 ";
        var text = prefix + "First Bad!" + left + "Wide" + new string('a', padding) + right + "Last End!";
        var input = Encoding.UTF8.GetBytes(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        var expected = new Regex(pattern).Matches(text, prefix.Length);
        Assert.Equal(3, expected.Count);
        Assert.Equal(3, regex.Count(input, token.Token));

        using var ordinary = new Utf8Regex(pattern);
        var floor = Encoding.UTF8.GetByteCount(prefix);
        using var cursor = ordinary.CreateMatchCursor(input, floor);
        using var metered = regex.CreateMatchCursor(input, floor, token.Token);
        foreach (Match match in expected)
        {
            Assert.True(cursor.MoveNext(out var selected));
            Utf8MatchSequence.AssertRange(selected.Value, text, match.Index, match.Length);
            Assert.True(metered.MoveNext(out var funded));
            Assert.Equal(selected.Value, funded.Value);
        }
        Assert.False(cursor.MoveNext(out _));
        Assert.False(metered.MoveNext(out _));
    }

    [Fact]
    public void GuardedCursorKeepsItsWorkLimitAfterPublishingARange()
    {
        const string pattern = @"(?<=\s)[A-Z][a-z]+(?=\s)";
        var input = Encoding.UTF8.GetBytes(" First " + new string('!', 262144) + " Last ");
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = Funded
        });
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);

        Assert.True(cursor.MoveNext(out var first));
        Assert.Equal(new Utf8CaptureRange(1, 6), first.Value);
        Assert.Equal(new Utf8CaptureRange(1, 6), first.Value);
    }

    [Theory]
    [InlineData("aaaaa ab")]
    [InlineData("aaaaa\tab")]
    [InlineData("aaaaa\vab")]
    [InlineData("aaaa\u2003ab")]
    [InlineData(null)]
    public void PreparedPrefixCountKeepsOverlappingAndUnresolvedStarts(string? middle)
    {
        const string pattern = @"aaaa\s+ab";
        var text = "😀aaaa ab! " + (middle ?? "aaaa" + new string(' ', 180) + "ab") + "! aaaa ab";
        var input = Encoding.UTF8.GetBytes(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        Assert.Equal(4, regex.RequiredLiteralContinuation);
        Assert.Equal(3, Regex.Count(text, pattern));
        Assert.Equal(3, regex.Count(input, token.Token));
    }

    [Theory]
    [InlineData("ab", "b", "cd", 0, 4096)]
    [InlineData("ab", "abβ", "cδ", 0, 4096)]
    [InlineData("pé", "abc", "cd.e", 0, 4096)]
    [InlineData("pé", "β-記", "δ.東", 0, 4096)]
    [InlineData("p\U00010400é", "β-記", "δ.東", 0, 4096)]
    [InlineData("pé", "long", "end", 82, 4096)]
    [InlineData("pé", "long", "end", 160, 4096)]
    [InlineData("pé", "β-記", "δ.東", 0, 64)]
    public void SeparatedClassRunsKeepGreedyByteRanges(string label, string middle, string tail, int extra, int depth)
    {
        const string pattern = @"[\w.+-]+@[\w-]+\.[\w.-]+";
        const string prefix = "😀bad@.miss bad@empty. !";
        var value = label + "@" + middle + new string('r', extra) + "." + tail;
        var start = Encoding.UTF8.GetByteCount(prefix);
        var end = start + Encoding.UTF8.GetByteCount(value);
        var input = Encoding.UTF8.GetBytes(prefix + value + "!");
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded with { MaxDepth = (uint)depth } });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.True(regex.Inspection.AvailableOwnedSliceProgram.LeadingClassWindowProof.CanFinishTerminalRuns);
        Assert.Equal(new Utf8CaptureRange(start, end), regex.Match(input, 0, slots, token.Token));
        Assert.Equal(new Utf8CaptureRange(start, end), slots[0]);
        Assert.Equal(new Utf8CaptureRange(start + 1, end), regex.Match(input, start + 1, slots, token.Token));
        var tailStart = end - Encoding.UTF8.GetByteCount(tail);
        var clipped = tailStart + Rune.GetRuneAt(tail, 0).Utf8SequenceLength;
        Assert.Equal(new Utf8CaptureRange(start, clipped),
            regex.Match(input, start, slots, token.Token, endOffsetInBytes: clipped));
        Assert.Equal(new Utf8CaptureRange(start, clipped), slots[0]);
        Assert.False(regex.Match(input, start, slots, token.Token, endOffsetInBytes: tailStart).Success);
    }

    [Fact]
    public void SeparatedTerminalBooleanKeepsScalarMembershipAndGreedyRanges()
    {
        const string pattern = @"[\w.+-]+@[\w-]+\.[\w.-]+";
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        using var token = new CancellationTokenSource();
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        var text = "a@b.\U00010400" + new string('z', 512);
        var input = Encoding.UTF8.GetBytes(text + "!");
        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(new Utf8CaptureRange(0, input.Length - 1), regex.Match(input, 0, slots, token.Token));
        Assert.Equal(new Utf8CaptureRange(0, input.Length - 1), slots[0]);
        Assert.False(regex.IsMatch("a@b.😀rest"u8, token.Token));
        Assert.False(regex.IsMatch("a@b."u8, token.Token));
        Assert.True(regex.IsMatch("a@b.😀rest c@d.é"u8, token.Token));
        var invalidHeads = new string('!', 320) + "!@b.cd 😀@b.cd";
        Assert.False(regex.IsMatch(Encoding.UTF8.GetBytes(invalidHeads), token.Token));
        Assert.Equal(0, regex.Count(Encoding.UTF8.GetBytes(invalidHeads), token.Token));
        Assert.Equal(2, regex.Count(Encoding.UTF8.GetBytes(invalidHeads + " +@b.cd Ω@b.cd"), token.Token));
    }

    [Theory]
    [InlineData(@"[\w.+-]+@[\w.-]+\.[\w.-]+", false, false)]
    [InlineData(@"[\w.+-]+@[\w.-]+\.[\w.-]+", false, true)]
    [InlineData(@"([\w.+-]+)@([\w.-]+)\.([\w.-]+)", true, false)]
    [InlineData(@"([\w.+-]+)@([\w.-]+)\.([\w.-]+)", true, true)]
    public void SharedTerminalClassCountKeepsBlockSeamsAndTheFirstUnresolvedRun(string pattern, bool captured, bool atSeam)
    {
        const string first = "λ@β.γ.δ";
        var unresolved = "long@" + new string(atSeam ? 'β' : 'b', 128) + ".γ";
        const string last = "pé@hy-phen.end";
        // Exercise the first unresolved suffix both within a short subject and across a block seam.
        const string prefix = "@untouched.test bad@.edge bad@end.";
        var padding = atSeam ? new string('!', 2047 - Encoding.UTF8.GetByteCount(prefix + "λ")) : "!";
        var text = prefix + padding + first + " ! " + unresolved + " ! " + last;
        var input = Encoding.UTF8.GetBytes(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });

        var program = regex.Inspection.AvailableOwnedSliceProgram;
        Assert.Equal(captured ? Utf8SliceClassWindowCompletion.CapturedSharedRun : Utf8SliceClassWindowCompletion.TerminalRuns,
            program.LeadingClassWindowProof.Completion);
        Assert.Equal(program.LeadingClassDelimiter.LiteralIndex + 1, regex.RequiredLiteralContinuation);
        Assert.Equal(3, Regex.Count(text, pattern));
        Assert.Equal(3, regex.Count(input, token.Token));
        if (captured)
        {
            var firstStart = Encoding.UTF8.GetByteCount(prefix) + padding.Length;
            var firstEnd = firstStart + "λ@β.γ."u8.Length;
            var keyEnd = firstStart + "λ"u8.Length;
            var suffixStart = keyEnd + 1;
            var split = suffixStart + "β"u8.Length;
            using var tight = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded with { MaxWorkingBytes = 1 } });
            Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[4];
            Assert.Equal(new Utf8CaptureRange(firstStart, firstEnd),
                tight.Match(input, firstStart, slots, token.Token, endOffsetInBytes: firstEnd));
            Assert.Equal(new Utf8CaptureRange(firstStart, keyEnd), slots[1]);
            Assert.Equal(new Utf8CaptureRange(suffixStart, split), slots[2]);
            Assert.Equal(new Utf8CaptureRange(split + 1, firstEnd), slots[3]);
        }
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);
        foreach (var value in new[] { first, unresolved, last })
        {
            Assert.True(cursor.MoveNext(out var match));
            Assert.Equal(value, Encoding.UTF8.GetString(match.GetValueMemory().Span));
        }
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(": ", ": orphan")]
    [InlineData("#x#", "#x#x#overlap")]
    public void CapturedTerminalCountPreservesOverlappingDelimitersAndBlockSeams(string delimiter, string prefix)
    {
        var pattern = @"(\w+)" + Regex.Escape(delimiter) + @"(\w+)";
        // The successful delimiter starts at the last byte of the first block.
        var padding = new string('!', 2047 - Encoding.UTF8.GetByteCount(prefix + "λ"));
        var text = prefix + padding + "λ" + delimiter + "β ! long" + delimiter + new string('δ', 128) +
            " ! tail" + delimiter + "value";
        var input = Encoding.UTF8.GetBytes(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        var program = regex.Inspection.AvailableOwnedSliceProgram;
        Assert.Equal(Utf8SliceClassWindowCompletion.CapturedRepeat, program.LeadingClassWindowProof.Completion);
        Assert.Equal(program.LeadingClassDelimiter.LiteralIndex + delimiter.Length, regex.RequiredLiteralContinuation);

        var expected = Regex.Matches(text, pattern);
        Assert.Equal(delimiter == ": " ? 3 : 4, expected.Count);
        Assert.Equal(expected.Count, regex.Count(input, token.Token));
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);
        foreach (Match wanted in expected)
        {
            Assert.True(cursor.MoveNext(out var match));
            Assert.Equal(wanted.Value, Encoding.UTF8.GetString(match.GetValueMemory().Span));
            for (var group = 1; group <= 2; group++)
                Assert.Equal(wanted.Groups[group].Value, Encoding.UTF8.GetString(match.GetGroupMemory(group).Span));
        }
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(@"\s[a-z]{0,12}ing[\s.,;]", "\u2003inging;")]
    [InlineData(@"\s[a-z]{0,12}ing\s", " inging\u2028")]
    [InlineData(@"\s[a-z]{0,12}ing[\sx]", " ingxing ")]
    [InlineData(@"\s[ab]{0,12}ing[\s.;]", " abing;")]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)\s", "\u2003inging\u2028")]
    [InlineData(@"\s([a-z]{0,12}ing)[\sx]", " ingxing ")]
    public void WhitespaceWindowPreservesGreedySuffixesAndScalarFollowers(string pattern, string value)
    {
        var prefix = new string('!', 320) + "cing!";
        var text = prefix + value + "!";
        var input = Encoding.UTF8.GetBytes(text);
        var start = Encoding.UTF8.GetByteCount(prefix);
        var end = start + Encoding.UTF8.GetByteCount(value);
        var selected = new Utf8CaptureRange(start, end);
        using var token = new CancellationTokenSource();
        using var uncompiled = new Utf8Regex(pattern, RegexOptions.CultureInvariant);
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        var program = regex.Inspection.AvailableOwnedSliceProgram;
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[program.GroupCount + 1];

        Assert.Equal(selected, uncompiled.Match(input));
        Assert.Equal(1, uncompiled.Count(input));
        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(selected, regex.Match(input, 0, slots, token.Token));
        Assert.Equal(selected, slots[0]);
        Assert.Equal(1, regex.Count(input, token.Token));
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);
        Assert.True(cursor.MoveNext(out var match));
        Assert.Equal(selected, match.Value);
        if (program.GroupCount != 0)
        {
            Assert.True(program.LeadingClassWindowProof.CanFinishWhitespace);
            var captured = Encoding.UTF8.GetBytes(value[1..^1]);
            Assert.Equal(new Utf8CaptureRange(start + Encoding.UTF8.GetByteCount(value.AsSpan(0, 1)),
                end - Encoding.UTF8.GetByteCount(value.AsSpan(value.Length - 1))), slots[1]);
            Assert.True(match.GetGroupMemory(1).Span.SequenceEqual(captured));
        }
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(@"\s[a-z]{0,12}ing[\s.,;]", 0)]
    [InlineData(@"\s[a-z]{0,12}ing[\s.,;]", 320)]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)[\s.,;]", 0)]
    [InlineData(@"\s([a-zA-Z]{0,12}ing)[\s.,;]", 320)]
    public void CompleteWhitespaceWindowPublishesWithNoBacktrackingStorage(string pattern, int padding)
    {
        var prefix = new string('!', padding);
        var input = Encoding.UTF8.GetBytes(prefix + " walking,");
        using var regex = new Utf8Regex(pattern, policy: new()
        {
            ResourcePolicy = Funded with { MaxWorkingBytes = 1 }
        });

        Assert.Equal(1, regex.Count(input));
        if (regex.Inspection.AvailableOwnedSliceProgram.GroupCount == 0)
            Assert.True(regex.IsMatch(input));
        Assert.Equal(new Utf8CaptureRange(prefix.Length, input.Length), regex.Match(input));
        Assert.Equal(new Utf8CaptureRange(prefix.Length, input.Length), regex.Match(input, 0));
        Assert.False(regex.Match(input, 0, endOffsetInBytes: input.Length - 1).Success);
    }

    [Theory]
    [InlineData(@"(?:ab[0-9]|a[a-z][0-4]|a[a-z]?[0-9][0-9])\.OK", "éab2.X ab8.OK a22.OK")]
    [InlineData(@"(?:ab[0-9]|a[a-z][0-4]|a[a-z]??[0-9][0-9])\.OK", "😀ab2.X ab8.OK a22.OK")]
    [InlineData(@"(?:ab[0-9]|ab[0-9]\.[a-z])\.OK", "éab2.x.OK")]
    [InlineData(@"(?:ab[0-9]|ab[0-9][.]?)\.OK", "😀ab2..OK")]
    public void AlternativesCanRetryAtADifferentDelimiterOnlyWhenTheirAtomsAdmitIt(string pattern, string text)
    {
        var input = Encoding.UTF8.GetBytes(text);
        var expected = new Regex(pattern).Matches(text);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, RegexOptions.Compiled, new() { ResourcePolicy = Funded });

        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(expected.Count, regex.Count(input, token.Token));
        var match = regex.Match(input, cancellationToken: token.Token);
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, expected[0].Index));
        Assert.Equal(new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(expected[0].Value)), match);
    }

    [Theory]
    [InlineData("[A-Z]", 3)]
    [InlineData("[ A-Z]", 4)]
    public void CountAfterLiteralFamilyPreservesWideRunsAndOverlappingFollowers(string follower, int count)
    {
        var pattern = @"\b(?:record|struct|class)\s+" + follower + @"\w+";
        var text = new string('!', 2046) + "érecord Ab!record Ab!struct\u3000Cd!class" +
            new string(' ', 17) + "Ef!class  lower!classAb!";
        using var source = new CancellationTokenSource();
        using var regex = Utf8Regex.Compile(pattern, policy: new() { ResourcePolicy = Funded });

        Assert.Equal(count, regex.Count(Encoding.UTF8.GetBytes(text), source.Token));
    }

    [Theory]
    [InlineData("[α-ω]{2}", "Ͽ", "λω")]
    [InlineData("[ࠀ-ࠇ]{2}", "ࠈ", "ࠀࠇ")]
    [InlineData("[😀-😇]{2}", "😈", "😀😇")]
    [InlineData("[α-ω]{2}|[😀-😇]{2}", "😈", "λω")]
    [InlineData("βλ|[😀-😇]{2}", "😈", "😀😇")]
    [InlineData("β?[😀-😇]{2}", "😈", "β😀😇")]
    public void UnicodeCandidatesSkipOtherStartsAndVerifyTheCompleteScalar(string pattern, string near, string value)
    {
        var prefix = new string('!', 2047) + near + near + new string('!', 4094);
        var input = Encoding.UTF8.GetBytes(prefix + value + "#" + value + "#");
        var firstStart = Encoding.UTF8.GetByteCount(prefix);
        var length = Encoding.UTF8.GetByteCount(value);
        var secondStart = firstStart + length + 1;
        using var source = new CancellationTokenSource();
        using var regex = Utf8Regex.Compile($"(?<value>{pattern})(?![!?])", policy: new()
        {
            ResourcePolicy = Funded
        });

        Assert.True(regex.IsMatch(input, source.Token));
        Assert.Equal(2, regex.Count(input, source.Token));
        Span<Utf8CaptureRange> captures = stackalloc Utf8CaptureRange[2];
        var match = regex.Match(input, 0, captures, source.Token);
        Assert.Equal(new Utf8CaptureRange(firstStart, firstStart + length), match);
        Assert.Equal(match, captures[1]);

        using var cursor = regex.CreateMatchCursor(input, firstStart + length, source.Token);
        Assert.True(cursor.MoveNext(out var retained));
        Assert.Equal(new Utf8CaptureRange(secondStart, secondStart + length), retained.Value);
        Assert.False(cursor.MoveNext(out _));
        Assert.Equal(value, Encoding.UTF8.GetString(retained.GetGroupMemory(1).Span));
    }

    [Theory]
    [InlineData(63)] [InlineData(64)] [InlineData(65)]
    public void AlignedDelimiterRewindKeepsWideMembersAndTheRequestedFloor(int asciiLength)
    {
        const string prefix = "🚧junk://a ";
        var ascii = new string('s', asciiLength);
        var scheme = "a𐐀" + ascii;
        var input = Encoding.UTF8.GetBytes(prefix + scheme + "://é/");
        using var regex = Utf8Regex.Compile(@"(?<scheme>[\w]+)://[^/\s?#]+[^\s?#]+", policy: new() { ResourcePolicy = Funded });
        Assert.Equal(1, regex.Count(input));
        using var cursor = regex.CreateMatchCursor(input);
        Assert.True(cursor.MoveNext(out var retained));
        Assert.Equal(Encoding.UTF8.GetByteCount(prefix), retained.Value.StartOffsetInBytes);
        Assert.Equal(scheme, Encoding.UTF8.GetString(retained.GetGroupMemory(1).Span));

        var floor = Encoding.UTF8.GetByteCount(prefix + "a𐐀") + 1;
        Span<Utf8CaptureRange> captures = stackalloc Utf8CaptureRange[2];
        var selected = regex.Match(input, floor, captures);
        Assert.Equal((floor, input.Length), (selected.StartOffsetInBytes, selected.EndOffsetInBytes));
        Assert.Equal((floor, floor + asciiLength - 1), (captures[1].StartOffsetInBytes, captures[1].EndOffsetInBytes));
    }

    [Fact]
    public void DisprovedDelimiterSuffixesSpendNoWorkOnTheirLongPrefixes()
    {
        var prefix = string.Concat(Enumerable.Repeat(new string('s', 129) + "://a ", 16));
        const string scheme = "décor";
        var input = Encoding.UTF8.GetBytes(prefix + scheme + "://a𐐀/");
        using var regex = Utf8Regex.Compile(@"(?<scheme>[\w]+)://[^/\s?#]+[^\s?#]+", policy: new()
        {
            ResourcePolicy = Funded
        });
        Assert.True(regex.IsMatch(input));
        Assert.Equal(1, regex.Count(input));

        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[2];
        var found = regex.Match(input, startOffsetInBytes: 64, captures: slots);
        Assert.Equal((prefix.Length, input.Length), (found.StartOffsetInBytes, found.EndOffsetInBytes));
        Assert.Equal(scheme, Encoding.UTF8.GetString(input.AsSpan(slots[1].StartOffsetInBytes,
            slots[1].EndOffsetInBytes - slots[1].StartOffsetInBytes)));
    }

    [Theory]
    [InlineData(61)] [InlineData(62)] [InlineData(63)] [InlineData(64)]
    public void CaptureFreeRangeReusesItsRewoundUnicodePrefix(int asciiTailLength)
    {
        const string prefix = "😀 ";
        // Exercise a four-byte letter at and across the 64-byte block edge.
        var scheme = string.Concat(Enumerable.Repeat("élém", 1024)) + "𐐀" + new string('a', asciiTailLength);
        var input = Encoding.UTF8.GetBytes(prefix + scheme + "://é/lien?q=東#Ω");
        var start = Encoding.UTF8.GetByteCount(prefix);
        var floor = start + "é"u8.Length;
        using var live = new CancellationTokenSource();
        using var regex = Utf8Regex.Compile(@"[\w]+://[^/\s?#]+[^\s?#]+(?:\?[^\s#]*)?(?:#[^\s]*)?",
            policy: new() { ResourcePolicy = Funded });

        Assert.Equal(new Utf8CaptureRange(start, input.Length), regex.Match(input, cancellationToken: live.Token));
        using var cursor = regex.CreateMatchCursor(input, floor, live.Token);
        Assert.True(cursor.MoveNext(out var match));
        Assert.Equal(new Utf8CaptureRange(floor, input.Length), match.Value);
    }

    [Theory]
    [InlineData(1)] [InlineData(64)] [InlineData(65)]
    public void PreparedDelimiterSuffixUsesTheAlignedNeedleLength(int length)
    {
        var delimiter = new string('!', length);
        var prefix = "😀é" + delimiter + "a ";
        const string scheme = "décor";
        var input = Encoding.UTF8.GetBytes(prefix + scheme + delimiter + "é/");
        using var regex = Utf8Regex.Compile(@"(?<scheme>[\w]+)" + delimiter + @"[^/\s?#]+[^\s?#]+",
            policy: new() { ResourcePolicy = Funded });

        var start = Encoding.UTF8.GetByteCount(prefix);
        Assert.False(regex.IsMatch(input.AsSpan(0, start)));
        Assert.True(regex.IsMatch(input));
        Assert.Equal(1, regex.Count(input));
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[2];
        Assert.Equal(new Utf8CaptureRange(start, input.Length), regex.Match(input, captures: slots));
        Assert.Equal(new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(scheme)), slots[1]);
    }

    [Fact]
    public void RequiredDelimiterSkipsBroadAsciiStartsAndKeepsCaptures()
    {
        const string pattern = @"(?<local>[A-Za-z0-9._%+-]+)@[A-Za-z0-9.-]+\.[A-Za-z]{2,}";
        var prefix = "é😀 " + new string('q', 8192) + " a@b.c 😀 ";
        var input = Encoding.UTF8.GetBytes(prefix + "hunter@host.io aa@xx.io");
        var floor = Encoding.UTF8.GetByteCount("é😀 ") + 1;
        var first = Encoding.UTF8.GetByteCount(prefix);
        using var token = new CancellationTokenSource();
        using var regex = Utf8Regex.Compile(pattern, policy: new()
        {
            ResourcePolicy = Funded
        });

        using var cursor = regex.CreateMatchCursor(input, floor, token.Token);
        Assert.True(cursor.MoveNext(out var selected));
        Assert.Equal(new Utf8CaptureRange(first, first + "hunter@host.io".Length), selected.Value);
        Assert.True(selected.GetGroupMemory(1).Span.SequenceEqual("hunter"u8));
        Assert.True(cursor.MoveNext(out var later));
        Assert.True(later.GetGroupMemory(1).Span.SequenceEqual("aa"u8));
        Assert.False(cursor.MoveNext(out _));
        Assert.True(selected.GetGroupMemory(1).Span.SequenceEqual("hunter"u8));
    }

    [Theory]
    [InlineData(@"(?<value>\d+(?:\.\d+)?)", "", "𝟚.٣")]
    [InlineData(@"\b(?<value>(?:\d{1,3}\.){3}\d{1,3})\b", "é1.2.3.4,", "𝟘.١.2.３")]
    public void DecimalCandidatesPreserveScalarStartsCapturesAndBoundary(string pattern, string before, string value)
    {
        // The first wider scalar straddles a search block. It is a candidate
        // lead but not a digit. IP must also reject the ASCII digits after é.
        var prefix = new string('!', 2047) + "😀" + new string('!', 16_384) + before;
        var input = Encoding.UTF8.GetBytes(prefix + value + "!");
        var start = Encoding.UTF8.GetByteCount(prefix);
        var end = start + Encoding.UTF8.GetByteCount(value);
        using var source = new CancellationTokenSource();
        using var regex = Utf8Regex.Compile(pattern, policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        Assert.True(regex.IsMatch(input, source.Token));
        Span<Utf8CaptureRange> captures = stackalloc Utf8CaptureRange[2];
        var found = regex.Match(input, 0, captures, source.Token);
        Assert.Equal((start, end), (found.StartOffsetInBytes, found.EndOffsetInBytes));
        Assert.Equal((start, end), (captures[1].StartOffsetInBytes, captures[1].EndOffsetInBytes));

        using var cursor = regex.CreateMatchCursor(input, 2047, source.Token);
        Assert.True(cursor.MoveNext(out var retained));
        Assert.False(cursor.MoveNext(out _));
        Assert.Equal(value, Encoding.UTF8.GetString(retained.GetGroupMemory(1).Span));
    }

    [Fact]
    public void DecimalPrefixDoesNotSkipAnExplicitAsciiClassMember()
    {
        using var regex = Utf8Regex.Compile(@"[\dx]+(?:\.\d+)?");
        var input = Encoding.UTF8.GetBytes("!x.𝟙!");
        var result = regex.Match(input);
        Assert.Equal((1, input.Length - 1), (result.StartOffsetInBytes, result.EndOffsetInBytes));
    }

    [Theory]
    [InlineData("𝟚.٣", "𝟚.٣")]
    [InlineData("𝟚.😀", "𝟚")]
    [InlineData("𝟚.", "𝟚")]
    public void TerminalDecimalKeepsScalarRangesAndRequiresAFractionDigit(string initial, string expected)
    {
        const int start = 2047;
        var input = Encoding.UTF8.GetBytes(new string('!', start) + initial + "! ٤.5");
        var selectedEnd = start + Encoding.UTF8.GetByteCount(initial);
        var first = new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(expected));
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(@"\d+(?:\.\d+)?", policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(2, regex.Count(input, token.Token));
        Assert.Equal(first, regex.Match(input, 0, slots, token.Token, endOffsetInBytes: selectedEnd));
        Assert.Equal(first, slots[0]);
        Assert.Equal(new Utf8CaptureRange(start, start + "𝟚"u8.Length),
            regex.Match(input, start, slots, token.Token, endOffsetInBytes: start + "𝟚."u8.Length));
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);
        Assert.True(cursor.MoveNext(out var match));
        Assert.Equal(first, match.Value);
        Assert.True(cursor.MoveNext(out match));
        Assert.Equal(new Utf8CaptureRange(input.Length - "٤.5"u8.Length, input.Length), match.Value);
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecimalCandidateScanObservesTheOriginalTokenAndWorkLimit(bool count)
    {
        const string pattern = @"\d+(?:\.\d+)?";
        var input = new byte[2048 * 96];
        input.AsSpan().Fill((byte)'!');
        using var regex = Utf8Regex.Compile(pattern, policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });

        using var source = new CancellationTokenSource();
        using var interruptible = Utf8Regex.Compile(pattern, policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        var session = Utf8SearchDiagnosticsSession.Start(_ => source.Cancel());
        try
        {
            var canceled = Assert.Throws<OperationCanceledException>(() => Scan(interruptible, source.Token));
            Assert.Equal(source.Token, canceled.CancellationToken);
        }
        finally { session.Complete(); }

        int Scan(Utf8Regex engine, CancellationToken token = default)
            => count ? engine.Count(input, token) : engine.IsMatch(input, token) ? 1 : 0;
    }

    [Theory]
    [InlineData(@"\p{Lu}{2,4}\s+[\s\S]{0,8}result", " 😀result! ")]
    [InlineData(@"\p{Lu}+@", "é😀@! ")]
    public void RejectedWindowsAdvanceWithoutVmWorkspace(string pattern, string tail)
    {
        var input = Encoding.UTF8.GetBytes(new string('!', 260) + string.Concat(Enumerable.Repeat(tail, 64)));
        byte[] storage = [0xff, .. input, 0xff];
        var regex = new Utf8Regex(pattern, options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded with
            {
                MaxWorkingBytes = 1,
                MaxResultBytes = 1
            }
        });
        using var live = new CancellationTokenSource();
        Assert.Equal(0, regex.Count(storage.AsSpan(1, input.Length), live.Token));
    }

    [Theory]
    [InlineData(@"\p{Lu}{2,4}\s+[\s\S]{0,8}result", " 😀result! AB 😀result! ")]
    [InlineData(@"\p{Lu}+@", "é😀@! É@! ")]
    public void RejectedWindowsKeepLaterValidStarts(string pattern, string tail)
    {
        var input = Encoding.UTF8.GetBytes(new string('!', 260) + tail);
        var regex = new Utf8Regex(pattern, options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        var cursor = regex.EnumerateMatches(input);
        var expected = 0;
        while (cursor.MoveNext()) expected++;
        Assert.Equal(1, expected);
        Assert.Equal(expected, regex.Count(input));
        using var live = new CancellationTokenSource();
        Assert.Equal(expected, regex.Count(input, live.Token));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void RejectedWindowPrefixKeepsOriginalInterruptionWithoutVmAdmission(bool expire)
    {
        const int spaces = 200000;
        const string pattern = @"\p{Lu}+\s+result";
        var input = Encoding.UTF8.GetBytes("😀" + new string(' ', spaces) + "result");
        using var regex = new Utf8Regex(pattern, options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = expire ? TimeSpan.FromMilliseconds(20) : Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded with
            {
                MaxWorkingBytes = 1,
                MaxResultBytes = 1
            }
        });
        // The tiny cap rules out a VM attempt. Cancel or expire after the
        // delimiter search and the block-charged backwards whitespace scan.
        const ulong threshold = spaces / 2;
        using var token = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        var session = Utf8SearchDiagnosticsSession.Start(steps =>
        {
            if (steps < threshold) return;
            if (expire) ticks = 50; else token.Cancel();
        });
        try
        {
            if (expire) Assert.IsType<RegexMatchTimeoutException>(Record.Exception(() => regex.Count(input, token.Token)));
            else Assert.Equal(token.Token, Assert.Throws<OperationCanceledException>(() => regex.Count(input, token.Token)).CancellationToken);
        }
        finally { session.Complete(); }
    }

    [Theory]
    [InlineData(@"\w+\s+Holmes")]
    [InlineData(@"[\w]+\s*Holmes")]
    [InlineData(@"(?<w>\w+)\s+(?<h>Holmes)")]
    [InlineData(@"\w+\s+H(?<x>olmes)")]
    [InlineData(@"(?<w>\w+)\s+Holmes\k<w>")]
    [InlineData(@"\p{L}+\s+Holmes")]
    [InlineData(@"[aé😀]+\s+Holmes")]
    [InlineData(@".+\s+Holmes")]
    [InlineData(@"[a ]+\s+Holmes")]
    [InlineData(@"[^x]+\s+Holmes")]
    [InlineData(@"\w+\s+Holmes|x")]
    [InlineData(@"\w+@")]
    [InlineData(@"[aé😀]+@")]
    [InlineData(@"[^!]{1,4}@")]
    [InlineData(@"[\w@]+@")]
    [InlineData(@"[a ]+@")]
    [InlineData(@"(?<w>\w+)@\k<w>")]
    public void ByteStartEnumerationAgreesWithScalarOracleAtFloorsAndTails(string pattern)
    {
        foreach (var options in new[] { RegexOptions.None, RegexOptions.Compiled })
        {
            var regex = new Utf8Regex(pattern, options: options, policy: new Utf8RegexPolicy
            {
                MatchTimeout = Regex.InfiniteMatchTimeout,
                ResourcePolicy = Funded
            });
            var oracle = Utf8ScalarCaptureFixture.Project(new Regex(pattern, options));
            foreach (var tail in new[] { "", "Holmes", "ab Holmes", "ab Holmesb", "é\u0301\u2003Holmes",
                "𐐀\u00a0Holmes", "😀 Holmes", "aé😀\tHolmes", "aHolmes Holmes",
                "ab\nHolmes Holmes", "ab Holmesx cd Holmes", "ab H\né Holmes",
                "é@ word@", "ab@b", "😀é@ a@@a", "aa @ aaa@", "abcde@" })
            {
                var text = new string('!', 260) + tail + new string('!', 260);
                var input = Encoding.UTF8.GetBytes(text);
                var projected = new Utf8ScalarCaptureFixture.Subject(text);
                byte[] storage = [0xff, .. input, 0xff];
                using var live = new CancellationTokenSource();
                foreach (var start in new[] { 0, 1, 259, 260, char.IsLowSurrogate(text[261]) ? 262 : 261, text.Length })
                {
                    var expected = oracle.Count(projected.Projected, Array.IndexOf(projected.Units, start));
                    Assert.Equal(expected, Utf8MatchSequence.Count(regex.EnumerateMatches(storage.AsSpan(1, input.Length), Encoding.UTF8.GetByteCount(text.AsSpan(0, start)))));
                    Assert.Equal(expected, Utf8MatchSequence.Count(regex.EnumerateMatches(input, Encoding.UTF8.GetByteCount(text.AsSpan(0, start)), live.Token)));
                }
            }
        }
        // A later start inside the same class run wins after the first capture
        // makes the backreference fail. Rewinding is not match acceptance.
        var captured = new Utf8Regex(@"(?<w>\w+)\s+Holmes\k<w>");
        var witness = Encoding.UTF8.GetBytes(new string('!', 260) + "ab Holmesb");
        Assert.Equal(1, captured.Count(witness));
        Assert.Equal("b", System.Text.Encoding.UTF8.GetString(Utf8MatchSequence.First(captured.CreateMatchCursor(witness)).GetGroupMemory(captured.GroupNumberFromUtf8Name("w"u8)).Span));
    }

    [Fact]
    public void CandidateSearchPreservesBoundedWorkAndVmStorageAdmission()
    {
        var input = Encoding.UTF8.GetBytes(new string('!', 100000) + "é Holmes");
        var efficient = new Utf8Regex(@"\w+\s+Holmes", options: RegexOptions.Compiled, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        Assert.Equal(1, efficient.Count(input));
        using var live = new CancellationTokenSource();
        var match = efficient.Match(input, 0, [], live.Token);
        Assert.Equal((100000, input.Length), (match.StartOffsetInBytes, match.EndOffsetInBytes));
        using var cursor = efficient.CreateMatchCursor(input, 17, live.Token);
        Assert.True(cursor.MoveNext(out var current));
        Assert.True(current.GetValueMemory().Span.SequenceEqual("é Holmes"u8));
        Assert.False(cursor.MoveNext(out _));
        var tight = new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded with { MaxWorkingBytes = 1 }
        };
        // The disjoint word and whitespace runs can complete without rewind
        // storage. A dependent capture still needs the admitted VM workspace.
        Assert.Equal(1, new Utf8Regex(@"\w+\s+Holmes", options: RegexOptions.None, policy: tight).Count(input));
        var dependentInput = Encoding.UTF8.GetBytes(new string('!', 100000) + "é Holmesé");
        const string dependent = @"(?<word>\w+)\s+Holmes\k<word>";
        Assert.Equal(1, new Utf8Regex(dependent).Count(dependentInput));
        Assert.Equal(Utf8ResourceLimitKind.ExecutionWorkingBytes,
            Assert.Throws<Utf8ResourceLimitExceededException>(() =>
                new Utf8Regex(dependent, options: RegexOptions.None, policy: tight).Count(dependentInput)).ResourceKind);
    }

    [Fact]
    public void WhitespaceRewindCrossesBlockEdgesWithinWorkLimit()
    {
        const string prefix = "😀!";
        var text = prefix + "é\u0085" + new string(' ', 2046) + "\u3000" + new string(' ', 63) + "Holmes";
        var input = Encoding.UTF8.GetBytes(text);
        using var regex = new Utf8Regex(@"\w+\s+Holmes", policy: new()
        {
            ResourcePolicy = Funded
        });
        using var token = new CancellationTokenSource();
        var start = Encoding.UTF8.GetByteCount(prefix);
        using var cursor = regex.CreateMatchCursor(input, start, token.Token);
        Assert.True(cursor.MoveNext(out var match));
        var complete = match.GetCaptures(0)[0];
        Assert.Equal((start, input.Length), (complete.StartOffsetInBytes, complete.EndOffsetInBytes));
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(2045)]
    [InlineData(2046)]
    [InlineData(2047)]
    public void PreparedDelimiterKeepsByteFloorsAndLaterDependentCaptures(int delimiterOffset)
    {
        const string before = "ab://b 😀 ";
        var floor = Encoding.UTF8.GetByteCount(before);
        var delimiterStart = floor + delimiterOffset;
        var prefix = before + new string(':', delimiterOffset - "éab"u8.Length) + "éab";
        var input = Encoding.UTF8.GetBytes(prefix + "://b ! ok://ok :/");
        using var regex = Utf8Regex.Compile(@"(?<scheme>\w+)://\k<scheme>", policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        using var live = new CancellationTokenSource();
        Span<Utf8CaptureRange> captures = stackalloc Utf8CaptureRange[2];
        var result = regex.Match(input, floor, captures, live.Token);
        Assert.True(result.Success);
        Assert.Equal((delimiterStart - 1, delimiterStart + 4), (result.StartOffsetInBytes, result.EndOffsetInBytes));
        Assert.Equal((delimiterStart - 1, delimiterStart), (captures[1].StartOffsetInBytes, captures[1].EndOffsetInBytes));
        Assert.Equal(3, regex.Count(input, live.Token));

        using var cursor = regex.CreateMatchCursor(input, floor, live.Token);
        Assert.True(cursor.MoveNext(out var retained));
        Assert.True(cursor.MoveNext(out var next));
        Assert.False(cursor.MoveNext(out _));
        Assert.Equal("b", Encoding.UTF8.GetString(retained.GetGroupMemory(1).Span));
        Assert.Equal("ok://ok", Encoding.UTF8.GetString(next.GetValueMemory().Span));
    }

    [Theory]
    [InlineData("Holmes")]
    [InlineData("xHolmes")]
    public void RepeatedClassPrefixRetainsStartsBeforeAnEarlierLiteral(string precedingWord)
    {
        const string pattern = @"(?<first>\w+)\s+\w+\s+Holmes";
        var first = "é\u0085" + precedingWord + "\u2028Holmes";
        const string second = "Ω\u3000東\tHolmes";
        var prefix = new string('!', 100_000) + "😀";
        var input = Encoding.UTF8.GetBytes(prefix + first + "!" + second);
        using var regex = Utf8Regex.Compile(pattern, policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        using var source = new CancellationTokenSource();
        var match = regex.Match(input, 17, [], source.Token);
        Assert.Equal((Encoding.UTF8.GetByteCount(prefix), Encoding.UTF8.GetByteCount(prefix + first)),
            (match.StartOffsetInBytes, match.EndOffsetInBytes));
        Assert.Equal(2, regex.Count(input, source.Token));

        using var cursor = regex.CreateMatchCursor(input, 17, source.Token);
        Assert.True(cursor.MoveNext(out var initial));
        Assert.True(cursor.MoveNext(out var next));
        Assert.False(cursor.MoveNext(out _));
        Assert.True(initial.GetValueMemory().Span.SequenceEqual(Encoding.UTF8.GetBytes(first)));
        Assert.True(initial.GetGroupMemory(1).Span.SequenceEqual("é"u8));
        Assert.True(next.GetValueMemory().Span.SequenceEqual("Ω\u3000東\tHolmes"u8));
    }

    [Theory]
    [InlineData(2042)]
    [InlineData(2043)]
    [InlineData(2044)]
    public void RequiredLastRepeatRejectsAnInteriorDelimiterBeforeRewinding(int delimiterStart)
    {
        var miss = "a b " + new string('x', delimiterStart - 4) + "Holmes";
        const string hit = "é\u0085東\u3000Holmes";
        var input = Encoding.UTF8.GetBytes(miss + "! " + hit);
        using var regex = Utf8Regex.Compile(@"\w+\s+\w+\s+Holmes", policy: new()
        {
            ResourcePolicy = Funded
        });
        using var live = new CancellationTokenSource();
        Assert.False(regex.IsMatch(input.AsSpan(0, miss.Length), live.Token));
        Assert.Equal(0, regex.Count(input.AsSpan(0, miss.Length), live.Token));
        Assert.True(regex.IsMatch(input, live.Token));
        Assert.Equal(1, regex.Count(input, live.Token));
        var result = regex.Match(input, 0, [], live.Token);
        Assert.Equal((miss.Length + 2, input.Length), (result.StartOffsetInBytes, result.EndOffsetInBytes));
    }

    [Fact]
    public void OptionalLastRepeatCanMatchAnUnspacedDelimiter()
    {
        var input = Encoding.UTF8.GetBytes(new string('!', 256) + "é bHolmes");
        using var regex = Utf8Regex.Compile(@"\w+\s+\w+\s*Holmes", policy: new() { ResourcePolicy = Funded });
        Assert.Equal(1, regex.Count(input));
        var result = regex.Match(input, 0);
        Assert.Equal((256, input.Length), (result.StartOffsetInBytes, result.EndOffsetInBytes));
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(6, 6)]
    [InlineData(9, -1)]
    public void DisjointRunsNarrowTheFirstAttemptToTheRequestedFloor(int floor, int start)
    {
        var input = "é Ω 中 Sherlock Holmes"u8;
        using var regex = Utf8Regex.Compile(@"\w+\s+\w+\s+Holmes", policy: new()
        {
            ResourcePolicy = Funded
        });
        var result = regex.Match(input, floor);
        Assert.Equal(start >= 0, result.Success);
        if (start >= 0)
            Assert.Equal((start, input.Length), (result.StartOffsetInBytes, result.EndOffsetInBytes));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(160)]
    public void TerminalWhitespaceWindowKeepsTheScalarFloorAndFirstCompleteRun(int runLength)
    {
        var prefix = new string('!', 300) + "Holmes! ";
        var first = "𐐀" + new string('a', runLength) + "\u2003Holmes";
        const string second = "é Holmes";
        var input = Encoding.UTF8.GetBytes(prefix + first + "! " + second);
        var start = Encoding.UTF8.GetByteCount(prefix);
        var floor = start + "𐐀"u8.Length;
        var end = start + Encoding.UTF8.GetByteCount(first);
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(@"\w+\s+Holmes", policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(new Utf8CaptureRange(start, end), regex.Match(input, 0, slots, token.Token));
        Assert.Equal(new Utf8CaptureRange(floor, end), regex.Match(input, floor, slots, token.Token));
        using var cursor = regex.CreateMatchCursor(input, floor, token.Token);
        Assert.True(cursor.MoveNext(out var match));
        Assert.Equal(new Utf8CaptureRange(floor, end), match.Value);
        Assert.True(cursor.MoveNext(out match));
        Assert.Equal(new Utf8CaptureRange(input.Length - "é Holmes"u8.Length, input.Length), match.Value);
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(@"\w+\s+\w+\s+Holmes", "word Holmes! é Ω Holmes!", "é Ω Holmes")]
    [InlineData(@"\w+\s+\w{2,}\s+Holmes", "a b Holmes! a bc Holmes!", "a bc Holmes")]
    [InlineData("a+b+bbb", "!aabbbbbb!", "aabbbbbb")]
    public void TerminalRunRangeRequiresEveryMinimumAndTheGreedyEnd(string pattern, string text, string value)
    {
        var input = Encoding.UTF8.GetBytes(text);
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf(value, StringComparison.Ordinal)));
        var expected = new Utf8CaptureRange(start, start + Encoding.UTF8.GetByteCount(value));
        using var token = new CancellationTokenSource();
        using var regex = new Utf8Regex(pattern, policy: new() { ResourcePolicy = Funded });
        Span<Utf8CaptureRange> slots = stackalloc Utf8CaptureRange[1];

        Assert.True(regex.IsMatch(input, token.Token));
        Assert.Equal(expected, regex.Match(input, 0, slots, token.Token));
        Assert.Equal(expected, slots[0]);
        using var cursor = regex.CreateMatchCursor(input, cancellationToken: token.Token);
        Assert.True(cursor.MoveNext(out var match));
        Assert.Equal(expected, match.Value);
        Assert.False(cursor.MoveNext(out _));
    }

    [Theory]
    [InlineData(96)]
    [InlineData(512)]
    public void DisjointRunNeedsOnlyOneTailAttemptPerDelimiter(int runLength)
    {
        var input = Encoding.UTF8.GetBytes(new string('w', runLength) + "://x ! é://ab");
        var hit = input.Length - "é://ab"u8.Length;
        using var regex = Utf8Regex.Compile(@"\w+://[a-z][a-z]", policy: new()
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        using var live = new CancellationTokenSource();
        Assert.True(regex.IsMatch(input, live.Token));
        var found = regex.Match(input, 0, [], live.Token);
        Assert.Equal((hit, input.Length), (found.StartOffsetInBytes, found.EndOffsetInBytes));
        if (input.Length >= 256) Assert.Equal(1, regex.Count(input, live.Token));
        Assert.False(regex.IsMatch(input.AsSpan(0, hit), live.Token));
    }

    [Theory]
    [InlineData(@"(?<w>\w+)\s+Holmes\k<w>", "ab Holmesb")]
    [InlineData(@"\w+@", "é@")]
    [InlineData(@"(?<w>\w+)@\k<w>", "ab@b")]
    public void EveryWorkCutoffRetainsTheOriginalScratchLoan(string pattern, string tail)
    {
        using var checkpointObservation = global::Lokad.Utf8Regex.Internal.Diagnostics.Utf8SearchDiagnosticsSession.Start();
        var regex = new Utf8Regex(pattern);
        var program = regex.Inspection.AvailableOwnedSliceProgram!;
        var input = Encoding.UTF8.GetBytes(new string('!', 260) + tail);
        var plan = regex.Inspection.PreparedRegex.SearchPlan;
        var complete = new Utf8SliceInvocation(new(0, 0), Regex.InfiniteMatchTimeout, default);
        Assert.True(complete.Ledger.TryReserve(13));
        var result = Utf8SliceRunner.CountFromBytes(program, input, 0, new int[program.GroupCount],
            new int[program.GroupCount], ref complete, plan);
        Assert.Equal(Utf8ExecutionLimitKind.None, result.Breach);
        Assert.Equal(1, result.Count);
        Assert.Equal(13UL, complete.Ledger.ReservedBytes);
    }

    [Theory]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(2050)]
    public void SeparatedClassCountKeepsTheLeadAtAWindowSeamAndResumesWideFallback(int delimiterOffset)
    {
        const string first = "a@b.cd!";
        var text = first + new string('!', delimiterOffset - first.Length - "é"u8.Length) +
            "é@β.c! @q.r!a@q.!a@" + new string('β', 128) + ".γ!z@c.d";
        using var regex = new Utf8Regex(@"[\w.+-]+@[\w-]+\.[\w.-]+", policy: new() { ResourcePolicy = Funded });
        using var token = new CancellationTokenSource();
        Assert.Equal(4, regex.Count(Encoding.UTF8.GetBytes(text), token.Token));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public void OriginalInterruptionCoversSearchBothRewindsAndFailedCandidates(int phase, bool expire)
    {
        var text = phase switch
        {
            // Leave enough tail search to reach a checkpoint after a fast initial word match.
            0 => "word Holmes!" + new string('!', 1 << 20),
            1 => new string('x', 200000) + " Holmes",
            2 => "word" + new string(' ', 200000) + "Holmes",
            3 => string.Concat(Enumerable.Repeat("word Holmesx ", 16000)),
            4 => string.Concat(Enumerable.Repeat("élém", 2048)) + "://host/a",
            _ => string.Concat(Enumerable.Repeat("a@b.cd! t@b.!é@β.c!", 2048)),
        };
        var input = Encoding.UTF8.GetBytes(text);
        using var cancellation = new CancellationTokenSource();
        long ticks = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => ticks);
        var pattern = phase switch
        {
            3 => @"\w+\s+Holmes(?=!)",
            4 => @"[\w]+://[^/\s?#]+[^\s?#]+",
            5 => @"[\w.+-]+@[\w-]+\.[\w.-]+",
            _ => @"\w+\s+Holmes",
        };
        using var regex = new Utf8Regex(pattern, options: RegexOptions.Compiled, policy: new Utf8RegexPolicy
        {
            MatchTimeout = expire ? TimeSpan.FromMilliseconds(20) : Regex.InfiniteMatchTimeout,
            ResourcePolicy = Funded
        });
        var entered = false;
        var session = Utf8SearchDiagnosticsSession.Start(steps =>
        {
            if (steps < 128) return;
            entered = true;
            if (expire) ticks = 50; else cancellation.Cancel();
        });
        Exception? failure = null;
        try
        {
            if (phase == 4) regex.Match(input, cancellationToken: cancellation.Token);
            else regex.Count(input, cancellation.Token);
        }
        catch (Exception error) { failure = error; }
        finally { session.Complete(); }
        Assert.True(entered);
        if (expire) Assert.IsType<RegexMatchTimeoutException>(failure);
        else Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
    }

    [Fact]
    public void FinalFailedSearchCannotPublishAfterItsLastDeadlinePollCancelsTheToken()
    {
        var reads = 0;
        var cancelAt = int.MaxValue;
        using var cancellation = new CancellationTokenSource();
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
        {
            if (++reads == cancelAt) cancellation.Cancel();
            return 0;
        });
        var regex = new Utf8Regex(@"\w+\s+Holmes", options: RegexOptions.None, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromSeconds(1),
            ResourcePolicy = Funded
        });
        var input = Encoding.UTF8.GetBytes("word Holmes" + new string('!', 8192));
        Assert.Equal(1, regex.Count(input, cancellation.Token));
        Assert.True(reads > 1);
        cancelAt = reads;
        reads = 0;
        Assert.Equal(cancellation.Token,
            Assert.Throws<OperationCanceledException>(() => regex.Count(input, cancellation.Token)).CancellationToken);
        Assert.Equal(cancelAt, reads);
    }

    private static Utf8ResourcePolicy Funded => new() { MaxDepth = 4096, MaxWorkingBytes = 16 << 20, MaxResultBytes = 16 << 20 };
}
