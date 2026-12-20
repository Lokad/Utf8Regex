using System.Security.Cryptography;
using System.Text;
using static Lokad.Utf8Regex.Posix.PosixCompileOptions;

namespace Lokad.Utf8Regex.Posix.Tests;

public sealed class PosixGnuEscapeTests
{
    // GNU grep 3.12 / glibc 2.42, LC_ALL=C.UTF-8, grep -aEzx over NUL-separated
    // scalar records (U+0000 checked separately). Pack bit n for scalar n, low bit first.
    [Theory]
    [InlineData(@"\w+", @"[[:alnum:]_]\+", "02B8E16B2D21E4D9D80BFF300ADA248648E2F265F5EF45F107B77BF58DF5597D")]
    [InlineData(@"\s+", @"[[:space:]]\+", "E6B1301CFA53C9EF0624A9E38DD1216B9F05AE87C83A74DBE93155A673AF526C")]
    public void WholeScalarAlphabetAgreesWithGnuGrep(string escape, string bracket, string expected)
    {
        var input = new byte[0x110000 * 4];
        var length = 0;
        for (var value = 0; value < 0x110000; value++)
            if (Rune.TryCreate(value, out var scalar)) length += scalar.EncodeToUtf8(input.AsSpan(length));
        foreach (var (pattern, options) in new[] { (escape, GnuExtended), (bracket, GnuBasic | IgnoreCase) })
        {
            using var regex = new Utf8PosixRegex(pattern, options);
            using var cursor = regex.CreateMatchCursor(input.AsMemory(0, length));
            var bitmap = new byte[0x110000 / 8];
            while (cursor.MoveNext(out var match))
            {
                var bytes = input.AsSpan(match.StartOffsetInBytes, match.EndOffsetInBytes - match.StartOffsetInBytes);
                while (!bytes.IsEmpty)
                {
                    if (Rune.DecodeFromUtf8(bytes, out var scalar, out var width) != System.Buffers.OperationStatus.Done)
                        Assert.Fail("Match split a scalar.");
                    bitmap[scalar.Value >> 3] |= (byte)(1 << (scalar.Value & 7));
                    bytes = bytes[width..];
                }
            }
            Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(bitmap)));
        }
    }

    [Theory]
    [InlineData(@"\w", "éⅠ١_\u0345Ⓐ𐐀", "²\u0301\u203f\u200c\0\n")]
    [InlineData(@"\s", "\t\r\n\u2003\u2029", "\u0085\u00a0\u2007\u202f\0")]
    public void ComplementsConsumeExactlyOneScalarEvenWithNewline(string pattern, string positive, string negative)
    {
        foreach (var dialect in new[] { GnuBasic, GnuExtended })
        foreach (var flags in new[] { None, Newline, IgnoreCase, IgnoreCase | Newline })
        {
            using var yes = new Utf8PosixRegex(pattern, dialect | flags);
            using var no = new Utf8PosixRegex(pattern.ToUpperInvariant(), dialect | flags);
            foreach (var scalar in (positive + negative).EnumerateRunes())
            {
                var input = Encoding.UTF8.GetBytes(scalar.ToString());
                var hit = new Utf8CaptureRange(0, input.Length);
                var accepted = positive.Contains(scalar.ToString(), StringComparison.Ordinal);
                Assert.Equal(accepted ? hit : default, yes.Match(input));
                Assert.Equal(accepted ? default : hit, no.Match(input));
            }
        }
    }

    [Theory]
    [InlineData(GnuBasic)]
    [InlineData(GnuExtended)]
    public void BracketsAndEscapedBackslashesKeepTheirGrammar(PosixCompileOptions dialect)
    {
        using var literal = new Utf8PosixRegex(@"[\w]", dialect);
        Assert.Equal(2, literal.Count(@"\waé"u8));
        using var escaped = new Utf8PosixRegex(@"\\s", dialect);
        Assert.Equal(new Utf8CaptureRange(1, 3), escaped.Match(@" \s"u8));
        using var mixed = new Utf8PosixRegex("[[:alnum:][:space:]😀]", dialect | IgnoreCase);
        Assert.Equal(3, mixed.Count("é_\u2003😀!"u8));
        using var negated = new Utf8PosixRegex("[^[:alnum:]_]", dialect | Newline);
        Assert.Equal(1, negated.Count("é_\n²"u8));
        using var strict = new Utf8PosixRegex("[[:alnum:][:space:]]");
        Assert.False(strict.IsMatch("é\u2003"u8));
        foreach (var escape in "wWsSbB<>`'")
            Assert.Throws<PosixUnsupportedSyntaxException>(() => new Utf8PosixRegex("\\" + escape));
        Assert.Throws<PosixUnsupportedSyntaxException>(() => new Utf8PosixRegex(@"\d", dialect));
        if (dialect == GnuExtended)
            Assert.Throws<ArgumentException>(() => new Utf8PosixRegex(@"\b**", dialect));
    }

    [Theory]
    [InlineData(GnuBasic)]
    [InlineData(GnuExtended)]
    public void EdgesReferToTheEntireOriginalSubject(PosixCompileOptions dialect)
    {
        foreach (var pattern in new[] { @"\bcat\b", @"\<cat\>" })
        {
            using var word = new Utf8PosixRegex(pattern, dialect);
            Assert.Equal(new Utf8CaptureRange(0, 3), word.Match("cat!"u8));
            Assert.Equal(new Utf8CaptureRange(0, 3), word.Match("cat²"u8));
            Assert.False(word.IsMatch("caté"u8));
            Assert.False(word.IsMatch("_cat"u8));
            Assert.False(word.Match("écat"u8, 2).Success);
            Assert.Equal(0, word.Count("𐐀cat"u8, 4));
        }
        using var inside = new Utf8PosixRegex(@"\Bcat", dialect);
        Assert.Equal(new Utf8CaptureRange(2, 5), inside.Match("écat"u8, 2));
        using var start = new Utf8PosixRegex(@"\`cat", dialect | Newline);
        using var end = new Utf8PosixRegex(@"cat\'", dialect | Newline);
        Assert.Equal(new Utf8CaptureRange(0, 3), start.Match("cat\ncat"u8));
        Assert.False(start.Match("cat\ncat"u8, 4).Success);
        Assert.Equal(new Utf8CaptureRange(4, 7), end.Match("cat\ncat"u8));
        Assert.False(end.IsMatch("cat\n"u8));
    }

    [Theory]
    [InlineData(@"\b", "éa😀_!", 0, 0, 3, 7, 8)]
    [InlineData(@"\B", "éa😀_!", 2, 2, 9)]
    [InlineData(@"\<", "aé!", 0, 0)]
    [InlineData(@"\>", "aé!", 0, 3)]
    [InlineData(@"\B", "", 0, 0)]
    [InlineData(@"\b", "", 0)]
    [InlineData(@"\`", "\na\n", 1)]
    [InlineData(@"\'", "\na\n", 1, 3)]
    public void CursorAliasesAdvanceByScalarAndEmitEndOnce(string pattern, string text, int floor, params int[] positions)
    {
        var input = Encoding.UTF8.GetBytes(text);
        foreach (var dialect in new[] { GnuBasic, GnuExtended })
        {
            using var regex = new Utf8PosixRegex(pattern, dialect | Newline | IgnoreCase);
            Assert.Equal(positions.Length, regex.Count(input, floor));
            using var cursor = regex.CreateMatchCursor(input, floor);
            var alias = cursor;
            foreach (var at in positions)
            {
                Assert.True(alias.MoveNext(out var match));
                Assert.Equal(new Utf8CaptureRange(at, at), match);
            }
            Assert.False(cursor.MoveNext(out _));
            Assert.False(alias.MoveNext(out _));
        }
    }

    [Theory]
    [InlineData(@"cat\b*", GnuBasic, 4)]
    [InlineData(@"cat\b*", GnuExtended, 3)]
    [InlineData(@"cat\b\+", GnuBasic, 4)]
    [InlineData(@"cat\b+", GnuExtended, 3)]
    [InlineData(@"cat\b\?", GnuBasic, 4)]
    [InlineData(@"cat\b?", GnuExtended, 3)]
    public void OperatorAfterAssertionDependsOnDialect(string pattern, PosixCompileOptions dialect, int end)
    {
        using var regex = new Utf8PosixRegex(pattern, dialect);
        Assert.Equal(new Utf8CaptureRange(0, end), regex.Match(Encoding.UTF8.GetBytes("cat" + pattern[^1])));
        Assert.False(regex.IsMatch("catx"u8));
    }

    [Theory]
    [InlineData(@"\b(\w|\w\w)(\w*)\b", GnuExtended)]
    [InlineData(@"\b\(\w\|\w\w\)\(\w*\)\b", GnuBasic)]
    public void ChartRanksCapturesWithWordEdges(string pattern, PosixCompileOptions dialect)
    {
        using var regex = new Utf8PosixRegex(pattern, dialect);
        var slots = new Utf8CaptureRange[3];
        Assert.Equal(2, regex.GroupCount);
        Assert.Equal(new Utf8CaptureRange(1, 5), regex.Match("!éab!"u8, captures: slots));
        Assert.Equal(new Utf8CaptureRange(1, 4), slots[1]);
        Assert.Equal(new Utf8CaptureRange(4, 5), slots[2]);
    }

    [Theory]
    [InlineData(@"\<(\w|\w\w)\s\1\>", GnuExtended)]
    [InlineData(@"\<\(\w\|\w\w\)\s\1\>", GnuBasic)]
    public void ReferencesRetainOriginalWidthsAndGroupNumbers(string pattern, PosixCompileOptions dialect)
    {
        using var regex = new Utf8PosixRegex(pattern, dialect | IgnoreCase);
        var input = "!KK kK!"u8.ToArray();
        var slots = new Utf8CaptureRange[2];
        Assert.Equal(1, regex.GroupCount);
        Assert.True(regex.IsMatch(input));
        Assert.Equal(1, regex.Count(input));
        using var cursor = regex.CreateMatchCursor(input);
        Assert.True(cursor.MoveNext(out var match, slots));
        Assert.Equal(new Utf8CaptureRange(1, 10), match);
        Assert.Equal(new Utf8CaptureRange(1, 5), slots[1]);
        Assert.False(cursor.MoveNext(out _));
    }
}
