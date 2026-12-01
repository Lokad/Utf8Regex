using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Diagnostics;
using Lokad.Utf8Regex.Internal.Input;

namespace Lokad.Utf8Regex.Tests;

public sealed class Utf8InvariantFoldedCountTests
{
    private const RegexOptions Invariant = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FoldedPrefixCountKeepsKelvinAndUnicodeWhitespace(bool bytePattern)
    {
        const string pattern = @"Sherlock\s+Holmes";
        ReadOnlySpan<byte> subject = "😀 Sherloc! Holmes SherlocK\u2003HoLmEs Sherlock Nope SHERLOCK  HOLMES"u8;
        using var regex = bytePattern
            ? Utf8Regex.Compile("Sherlock\\s+Holmes"u8, Invariant)
            : new Utf8Regex(pattern, Invariant);
        using var cancellation = new CancellationTokenSource();

        Assert.Equal(2, regex.Count(subject));
        Assert.Equal(2, regex.Count(subject, cancellation.Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WideFoldedAlternationKeepsBranchOrderWithKelvin(bool longerFirst, bool bytePattern)
    {
        var prefix = new string('a', 64);
        var shortArm = prefix + "k";
        var longArm = shortArm + "9";
        var pattern = longerFirst ? longArm + "|" + shortArm : shortArm + "|" + longArm;
        var subject = Encoding.UTF8.GetBytes("😀" + prefix.ToUpperInvariant() + "K9");

        foreach (var limits in new[] { default(Utf8ResourcePolicy), new Utf8ResourcePolicy { MaxDepth = 32 } })
        {
            var policy = new Utf8RegexPolicy { ResourcePolicy = limits };
            using var regex = bytePattern
                ? Utf8Regex.Compile(Encoding.UTF8.GetBytes(pattern), Invariant, policy)
                : new Utf8Regex(pattern, Invariant, policy);

            var match = regex.Match(subject);
            Assert.True(match.Success);
            Assert.Equal(4, match.StartOffsetInBytes);
            Assert.Equal(4 + prefix.Length + 3 + (longerFirst ? 1 : 0), match.EndOffsetInBytes);
            Assert.Equal(1, regex.Count(subject));
        }
    }

    [Theory]
    [InlineData("kit")] [InlineData("k")]
    [InlineData("Sherlock Holmes")] [InlineData("John Watson")]
    public void MixedTextFoldedLiteralPublicResultsKeepScalarByteAndInteropCoordinates(string pattern)
    {
        foreach (var mode in new[] { RegexOptions.None, RegexOptions.Compiled, RegexOptions.RightToLeft, RegexOptions.NonBacktracking })
        foreach (var tail in new[] { "", " KIT" })
        {
            var text = "\0é😀 ſ Iİı KIT kit Sherlock HOLMES JOHN WATSON é" + tail;
            var bytes = Encoding.UTF8.GetBytes(text);
            var options = Invariant | mode;
            var reference = new Regex(pattern, options);
                var regex = new Utf8Regex(pattern, options: options);
                Assert.Equal(reference.IsMatch(text), regex.IsMatch(bytes));
            Assert.Equal(reference.Count(text), regex.Count(bytes));
                    var expected = reference.Matches(text).Select(m => (
                        Encoding.UTF8.GetByteCount(text.AsSpan(0, m.Index)), Encoding.UTF8.GetByteCount(m.Value))).ToArray();
                    var actual = new List<(int, int)>();
                    foreach (var match in regex.EnumerateMatches(bytes))
                        actual.Add((match.StartOffsetInBytes, (match.EndOffsetInBytes - match.StartOffsetInBytes)));
                    Assert.Equal(expected, actual);
            var first = regex.Match(bytes);
                    Assert.Equal(expected[0], (first.StartOffsetInBytes, (first.EndOffsetInBytes - first.StartOffsetInBytes)));
                    Assert.Equal(reference.Replace(text, "$0:X"), Encoding.UTF8.GetString(regex.Replace(bytes, "$0:X"u8)));
            Assert.Equal(reference.Replace(text, "X"), Encoding.UTF8.GetString(regex.Replace(bytes, "X"u8)));
            if (mode != RegexOptions.RightToLeft)
            {
                var parts = new List<string>();
                foreach (var part in regex.EnumerateSplits(bytes)) parts.Add(Encoding.UTF8.GetString(part.GetValueBytes()));
                Assert.Equal(reference.Split(text), parts);
            }
        }
    }

    [Fact]
    public void KelvinIsTheOnlyInvariantNonAsciiAliasOfAnAsciiNeedle()
    {
        var aliases = new HashSet<char>();
        for (var value = 0; value < 128; value++)
        {
            foreach (var equivalent in Utf8SliceCaseEquivalences.GetEquivalents(
                (char)value, Utf8ScalarCaseBehavior.Invariant))
                if (equivalent >= 128) aliases.Add(equivalent);
        }
        Assert.Equal(new[] { '\u212A' }, aliases.Order().ToArray());

        // The owned matcher compares supplementary scalars through Rune upper
        // casing. A future supplementary-to-ASCII alias must close this route.
        for (var value = 0x10000; value <= 0x10FFFF; value++)
            Assert.False(Rune.ToUpperInvariant(new Rune(value)).IsAscii);
    }

    [Theory]
    [InlineData("Sherlock Holmes|John Watson|Irene Adler|Inspector Lestrade|Professor Moriarty", "é sherlock holmes 😀 JOHN WATSON İrene Adler")]
    [InlineData("foo|bar|baz", "é FOO K BAR 😀 BAZ ſ")]
    [InlineData("k|kit|ki|s|i", "é Kit Kİ ı İ s ſ i 😀")]
    [InlineData("kit|k|ki", "é Kit KIT Kİ 🦄")]
    [InlineData("i", "é I i İ ı 😀")]
    [InlineData("k", "é K k K 😀")]
    [InlineData("s", "é S s ſ 😀")]
    [InlineData("(?<n>k|s)", "é K K s ſ 😀")]
    [InlineData(@"\b(?:k|s)\b", "éK K s ſ 😀")]
    [InlineData("(?<10>k)|(?<10>s)", "é K K s 😀")]
    public void ScalarAliasesPriorityAndBorrowedBoundsKeepTheirResults(string pattern, string text)
    {
        foreach (var compiled in new[] { false, true })
        foreach (var rtl in new[] { false, true })
        {
            var options = Invariant | (compiled ? RegexOptions.Compiled : 0) | (rtl ? RegexOptions.RightToLeft : 0);
            var expected = new Regex(pattern, options).Count(text);
            var regex = new Utf8Regex(pattern, options: options);
                var trusted = new Utf8Regex(pattern, options: options);
                var bytes = Encoding.UTF8.GetBytes(text);
            for (var offset = 0; offset < 4; offset++)
            {
                var padded = new byte[offset + bytes.Length + 3];
                bytes.CopyTo(padded, offset);
                Assert.Equal(expected, regex.Count(padded.AsSpan(offset, bytes.Length)));
                Assert.Equal(expected, trusted.Count(padded.AsSpan(offset, bytes.Length)));
            }
        }
    }

    [Theory]
    [InlineData("kit")] [InlineData(@"\bkit\b")]
    [InlineData("kit|k")] [InlineData("Sherlock Holmes")]
    public void FoldedCountsAgreeAcrossOffsetsAndKelvinTails(string pattern)
    {
        foreach (var length in new[] { 0, 63, 64, 2047, 2048, 4096 })
        foreach (var tail in new[] { "", " KIT" })
        {
            var text = new string('x', length) + " KIT kit Kİ ı Sherlock HOLMES é😀 " + tail;
            var bytes = Encoding.UTF8.GetBytes(text);
            var options = Invariant | RegexOptions.Compiled;
            var expected = new Regex(pattern, options).Count(text);
            Assert.Equal(expected, new Utf8Regex(pattern, options: options).Count(bytes));
        }
    }

    [Fact]
    public void EmptyAlternativesAdvanceOverWholeScalars()
    {
        var input = Encoding.UTF8.GetBytes("é K K 😀");
        foreach (var option in new[] { RegexOptions.None, RegexOptions.Compiled,
            RegexOptions.RightToLeft, RegexOptions.RightToLeft | RegexOptions.Compiled })
            Assert.Equal(8, new Utf8Regex("k|", options: Invariant | option).Count(input));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void NonInvariantConstructionKeepsItsCulture(string name)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            var oracle = new Regex("I|i|kit|s", RegexOptions.IgnoreCase);
            var regex = new Utf8Regex("I|i|kit|s", options: RegexOptions.IgnoreCase);
            var text = "é I i İ ı Kit ſ";
            Assert.Equal(oracle.Count(text), regex.Count(Encoding.UTF8.GetBytes(text)));
            Assert.Equal(oracle.Count(text), new Utf8Regex("I|i|kit|s", options: RegexOptions.IgnoreCase).Count(Encoding.UTF8.GetBytes(text)));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinitePoliciesCancellationAndAbsoluteDeadlineKeepTheirAuthority(bool compiled)
    {
        var options = Invariant | (compiled ? RegexOptions.Compiled : 0);
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("é Sherlock Holmes John Watson ", 256)));
        var policy = new Utf8ResourcePolicy { MaxDepth = 1024, MaxWorkingBytes = 1 << 20, MaxResultBytes = 1 << 20 };
        var finite = new Utf8Regex("Sherlock Holmes|John Watson", options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = policy
        });
        Assert.Equal(512, finite.Count(input));
        var tiny = new Utf8Regex("Sherlock Holmes|John Watson", options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = policy with
            {
                MaxWorkingBytes = 1,
                MaxDepth = 1,
                MaxResultBytes = 1
            }
        });
        Assert.Equal(512, tiny.Count(input));
        // The lowered ASCII prefixes rule out the other fork arm without a
        // frame. The owned path can still verify the wider Kelvin spelling.
        var withKelvin = input.Concat(" SherlocK Holmes "u8.ToArray()).ToArray();
        Assert.Equal(513, tiny.Count(withKelvin));
        using var tokens = new CancellationTokenSource();
        tokens.Cancel();
        var ordinary = new Utf8Regex("Sherlock Holmes|John Watson", options: options);
        Assert.Throws<OperationCanceledException>(() => ordinary.Count(input, tokens.Token));
        Assert.Equal(tokens.Token, Assert.Throws<OperationCanceledException>(() => finite.Count(input, tokens.Token)).CancellationToken);

        var clockReads = 0;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() => clockReads++ == 0 ? 0 : 25);
        var timed = new Utf8Regex("Sherlock Holmes|John Watson", options: options, policy: new Utf8RegexPolicy
        {
            MatchTimeout = TimeSpan.FromMilliseconds(20)
        });
        Assert.Throws<RegexMatchTimeoutException>(() => timed.Count(input));
    }

    [Theory]
    [InlineData(2046)] [InlineData(2047)] [InlineData(2048)] [InlineData(2049)]
    public void KelvinScreeningHandlesWindowEdgesAndRetainsFallback(int offset)
    {
        var text = new string('x', offset) + "K K k";
        var policy = new Utf8ResourcePolicy { MaxDepth = 1024, MaxWorkingBytes = 1 << 20, MaxResultBytes = 1 };
        var regex = new Utf8Regex("k|kit", options: Invariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = policy
        });
        Assert.Equal(3, regex.Count(Encoding.UTF8.GetBytes(text)));
        Assert.Throws<Utf8ResourceLimitExceededException>(() => new Utf8Regex(            "k|kit", options: Invariant, policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = policy with
            {
                MaxWorkingBytes = 1
            }
        }).Count(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void PostValidationCancellationKeepsTheOriginalTokenAndWork(bool compiled)
    {
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("é Kit k ", 512)));
        using var tokens = new CancellationTokenSource();
        var policy = new Utf8ResourcePolicy { MaxDepth = 1, MaxWorkingBytes = 1, MaxResultBytes = 1 };
        var regex = new Utf8Regex("kit|k", options: Invariant | (compiled ? RegexOptions.Compiled : 0), policy: new Utf8RegexPolicy
        {
            MatchTimeout = Regex.InfiniteMatchTimeout,
            ResourcePolicy = policy
        });
        ulong stoppedAt = 0;
        var session = Utf8SearchDiagnosticsSession.Start(step =>
        {
            stoppedAt = step; tokens.Cancel();
        });
        try
        {
            var failure = Assert.Throws<OperationCanceledException>(() => regex.Count(input, tokens.Token));
            Assert.Equal(tokens.Token, failure.CancellationToken);
            Assert.True(stoppedAt > 0);
        }
        finally { session.Complete(); }
    }

    [Theory]
    [InlineData("John|Jack|Irene|Inspector|Professor", 2047)]
    [InlineData("John|Jack|Irene|Inspector|Professor", 2048)]
    [InlineData(@"ab|abc|B|!|\?|@", 2047)]
    [InlineData(@"ab|abc|B|!|\?|@", 2048)]
    public void FoldedFamiliesKeepBranchPriorityAcrossCandidateWindows(string pattern, int padding)
    {
        var text = new string('j', padding) + "é JOHN ABC ! ? @ 😀 inspector ab B professor";
        var expected = new Regex(pattern, Invariant).Count(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        var policy = new Utf8ResourcePolicy { MaxDepth = 1024, MaxWorkingBytes = 1 << 20, MaxResultBytes = 1 };
        foreach (var compiled in new[] { false, true })
        {
            var options = Invariant | (compiled ? RegexOptions.Compiled : 0);
            var ordinary = new Utf8Regex(pattern, options: options);
            var finite = new Utf8Regex(pattern, options: options, policy: new Utf8RegexPolicy
            {
                MatchTimeout = Regex.InfiniteMatchTimeout,
                ResourcePolicy = policy
            });
            for (var offset = 0; offset < 3; offset++)
            {
                var padded = new byte[offset + bytes.Length + 2];
                bytes.CopyTo(padded, offset);
                Assert.Equal(expected, ordinary.Count(padded.AsSpan(offset, bytes.Length)));
                Assert.Equal(expected, finite.Count(padded.AsSpan(offset, bytes.Length)));
            }
        }
    }
}
