using System.Globalization;
using System.Buffers;
using System.Text;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

// Authoritative owned grammar for planning and scalar UTF-8 VM lowering.
// Lexical options, class subtraction, captures and references are resolved
// once. The VM consumes this tree and its capture catalog without reparsing.
// Syntax failures return owned diagnostics. Class payloads use full scalar
// endpoints and integer extents, with admitted storage and no 16-bit length cap.
// Static local parsing routines share an explicit state record.
internal static class Utf8OwnedTreeParser
{
    private const int Infinite = 2147483647;
    private const int AsciiLiteralRunLength = 64;

    internal readonly record struct SettledClassWindow(int LiteralOffset, int LiteralLength, int Minimum, int Maximum,
        bool Captures, int FirstLow, int FirstEnd, int SecondLow, int SecondEnd, Utf8ScalarClass? Follower)
    {
        internal Utf8ScalarClass CreateClass() => CreatePlainAsciiClass(false, FirstLow, FirstEnd, SecondLow, SecondEnd);
    }

    internal static SettledClassWindow ReadSettledClassWindow(in Utf8ConstructionPattern pattern)
    {
        var text = pattern.Text.AsSpan();
        if (text.Length is < 11 or > AsciiLiteralRunLength + 24 || !text.StartsWith(@"\s", StringComparison.Ordinal))
            return default;

        var followerStart = text.Length - 2;
        var hasMixedFollower = !text.EndsWith(@"\s", StringComparison.Ordinal);
        if (hasMixedFollower)
        {
            if (text[^1] != ']') return default;
            followerStart = text.LastIndexOf('[');
            if (followerStart < 0 || !text[followerStart..].StartsWith(@"[\s", StringComparison.Ordinal) ||
                text[(followerStart + 3)..^1].Contains(']'))
                return default;
        }

        var captures = text[2] == '(';
        var position = captures ? 3 : 2;
        if (text[position++] != '[' || !TryReadPlainAsciiInterval(pattern, position, out var firstLow, out var firstEnd))
            return default;
        position += 3;
        var secondLow = 0;
        var secondEnd = 0;
        if (text[position] != ']')
        {
            if (!TryReadPlainAsciiInterval(pattern, position, out secondLow, out secondEnd)) return default;
            position += 3;
        }
        if (text[position++] != ']' || position >= text.Length || text[position] != '{' ||
            !ReadBrace(pattern, ref position, out var minimum, out var maximum, out _, out _) ||
            maximum <= minimum || maximum is < 2 or > 64)
            return default;

        var literalEnd = followerStart - (captures ? 1 : 0);
        if (position > literalEnd - 2 || captures && text[literalEnd] != ')') return default;
        var literal = text[position..literalEnd];
        if (literal.Length > AsciiLiteralRunLength || !IsAsciiAlphanumeric(literal)) return default;

        Utf8ScalarClass? follower = null;
        if (hasMixedFollower)
        {
            var end = followerStart + 1;
            follower = TryReadShortAsciiClass(pattern, RegexOptions.CultureInvariant, 0, 0, false, ref end);
            if (follower is null || end != text.Length - 1) return default;
        }

        return new(position, literal.Length, minimum, maximum, captures, firstLow, firstEnd, secondLow, secondEnd, follower);
    }

    private static Utf8ScalarClass? TryReadShortAsciiClass(in Utf8ConstructionPattern pattern, RegexOptions options,
        int firstLow, int firstEnd, bool negated, ref int end)
    {
        const int maxMembers = 8;
        const int maxPredicates = 10;
        const int rangeStart = 3;
        const int rangeLimit = rangeStart + maxMembers * 2;
        var sourceLength = pattern.Length;
        if (firstEnd != 0 && sourceLength - end >= 4 && pattern[end + 3] == ']' &&
            TryReadPlainAsciiInterval(pattern, end, out var secondLow, out var secondEnd))
        {
            end += 3;
            return CreatePlainAsciiClass(negated, firstLow, firstEnd, secondLow, secondEnd);
        }
        Span<int> data = stackalloc int[rangeLimit + maxPredicates];
        ReadOnlySpan<int> predicates = default;
        var rangeEnd = rangeStart;
        if (firstEnd != 0)
        {
            data[rangeEnd++] = firstLow;
            data[rangeEnd++] = firstEnd;
        }
        var cursor = end;
        while (cursor < sourceLength && pattern[cursor] != ']')
        {
            if (rangeEnd == rangeLimit) return null;
            int low = pattern[cursor++];
            var high = low;
            if (low >= 128) return null;
            if (low == '\\')
            {
                if (cursor >= sourceLength) return null;
                var escaped = pattern[cursor++];
                if (predicates.IsEmpty && (options & RegexOptions.ECMAScript) == 0 &&
                    Utf8ScalarClass.GetUnicodeShorthand(escaped) is { } shorthand)
                {
                    predicates = shorthand.Data[3..];
                    if (predicates.Length > maxPredicates) return null;
                    continue;
                }

                // The remaining candidates are two-unit literal escapes.
                // Other set escapes and encoded ranges stay with the
                // general scanner and its diagnostics.
                low = DecodeSimpleEscape(escaped, inClass: true);
                if (low < 0) return null;
                high = low;
                if (sourceLength - cursor >= 2 && pattern[cursor] == '-' && pattern[cursor + 1] != ']')
                    return null;
            }
            else if (low == '-')
            {
                if (cursor == sourceLength || pattern[cursor] != ']') return null;
            }
            else
            {
                if (!IsPlainClassEndpoint(low)) return null;
                if (sourceLength - cursor >= 2 && pattern[cursor] == '-' && pattern[cursor + 1] != ']')
                {
                    high = pattern[cursor + 1];
                    if (!IsPlainAsciiInterval(low, high)) return null;
                    cursor += 2;
                }
            }

            var position = rangeEnd;
            while (position > rangeStart && low < data[position - 2])
            {
                data[position] = data[position - 2];
                data[position + 1] = data[position - 1];
                position -= 2;
            }
            data[position] = low;
            data[position + 1] = high + 1;
            rangeEnd += 2;
        }
        if (rangeEnd == rangeStart && predicates.IsEmpty || cursor == pattern.Length) return null;

        data[0] = negated ? 1 : 0;
        data[2] = predicates.Length;
        var length = rangeStart;
        for (var position = rangeStart; position < rangeEnd; position += 2)
        {
            // The general class builder joins overlaps and keeps
            // adjacent intervals separate.
            var low = data[position];
            var high = data[position + 1];
            if (length > rangeStart && low < data[length - 1])
                data[length - 1] = Math.Max(data[length - 1], high);
            else
            {
                data[length++] = low;
                data[length++] = high;
            }
        }
        data[1] = length - rangeStart;
        Utf8ConstructionScope.Checkpoint();
        predicates.CopyTo(data[length..]);
        end = cursor;
        return Utf8ScalarClass.Create(data[..(length + predicates.Length)]);
    }

    private static int DecodeSimpleEscape(char escaped, bool inClass) => escaped switch
    {
        'a' => '\a',
        'b' when inClass => '\b',
        'e' => 27,
        'f' => '\f',
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        'v' => '\v',
        '.' or '$' or '^' or '{' or '}' or '[' or ']' or '(' or ')' or '|' or '*' or '+' or '?' or '\\' or '-' => escaped,
        _ => -1,
    };

    private static bool TryReadPlainAsciiInterval(in Utf8ConstructionPattern pattern, int start, out int low, out int end)
    {
        low = end = 0;
        if (pattern.Length - start < 4 || pattern[start + 1] != '-') return false;
        low = pattern[start];
        var high = pattern[start + 2];
        if (!IsPlainAsciiInterval(low, high)) return false;
        end = high + 1;
        return true;
    }

    private static bool IsPlainAsciiInterval(int low, int high) => low <= high && high < 128 &&
        IsPlainClassEndpoint(low) && IsPlainClassEndpoint(high);

    private static bool IsPlainClassEndpoint(int value) => value is not ('[' or ']' or '\\' or '-' or '^');

    private static Utf8ScalarClass CreatePlainAsciiClass(bool negated, int firstLow, int firstEnd,
        int secondLow = 0, int secondEnd = 0)
    {
        Utf8ConstructionScope.Checkpoint();
        var flag = negated ? 1 : 0;
        if (secondEnd == 0) return Utf8ScalarClass.Create([flag, 2, 0, firstLow, firstEnd]);
        if (secondLow < firstLow)
        {
            (firstLow, secondLow) = (secondLow, firstLow);
            (firstEnd, secondEnd) = (secondEnd, firstEnd);
        }
        // Keep adjacent intervals separate, as in the general class builder.
        return secondLow < firstEnd
            ? Utf8ScalarClass.Create([flag, 2, 0, firstLow, Math.Max(firstEnd, secondEnd)])
            : Utf8ScalarClass.Create([flag, 4, 0, firstLow, firstEnd, secondLow, secondEnd]);
    }

    internal readonly record struct SettledRootSequence(int LeadingLength, int TrailingOffset, bool WordBoundaries,
        Utf8ScalarAsciiProjector.Shorthand First, Utf8ScalarAsciiProjector.Shorthand Second,
        Utf8ScalarAsciiProjector.Shorthand Third, Utf8ScalarAsciiProjector.Shorthand Fourth)
    {
        internal int RepeatCount => Fourth != Utf8ScalarAsciiProjector.Shorthand.None ? 4 :
            Third != Utf8ScalarAsciiProjector.Shorthand.None ? 3 :
            Second != Utf8ScalarAsciiProjector.Shorthand.None ? 2 : 1;
    }

    internal readonly record struct SettledCapturePair(Utf8ScalarAsciiProjector.Shorthand First,
        Utf8ScalarAsciiProjector.Shorthand Second);

    internal static char ReadSettledMultilineLabelDelimiter(in Utf8ConstructionPattern pattern)
    {
        const string prefix = @"(?m)^\s*\w+";
        if (pattern.Length != prefix.Length + 1 || !pattern.StartsWithAscii(0, prefix)) return '\0';
        var delimiter = pattern[prefix.Length];
        return delimiter is >= '!' and <= '~' && !Utf8AsciiBytePredicates.IsWord((byte)delimiter) &&
            IsLiteralChar(delimiter) ? delimiter : '\0';
    }

    internal readonly record struct SettledMixedAlternation(int Split, bool SequenceFirst, SettledRootSequence Sequence);

    internal static SettledMixedAlternation ReadSettledMixedAlternation(ReadOnlySpan<char> arms)
    {
        if (arms.Length is < 9 or > 3 * AsciiLiteralRunLength + 4) return default;
        var split = arms.IndexOf('|');
        if (split < 2 || split >= arms.Length - 2) return default;

        var left = arms[..split];
        var right = arms[(split + 1)..];
        var literalFirst = IsAsciiAlphanumeric(left);
        var literal = literalFirst ? left : right;
        var sequence = literalFirst ? right : left;
        if (literal.Length > AsciiLiteralRunLength || !literalFirst && !IsAsciiAlphanumeric(literal)) return default;
        var proof = ReadSettledRoot(sequence);
        // Distinct heads preserve the branch order. The whitespace stops
        // the sequence's leading needle, and the arms share no required literal.
        if (proof is not { LeadingLength: > 1, First: Utf8ScalarAsciiProjector.Shorthand.Whitespace, RepeatCount: 1 } ||
            literal[0] == sequence[0] || literal.SequenceEqual(sequence[proof.TrailingOffset..])) return default;
        return new(split, !literalFirst, proof);
    }

    internal static char ReadSettledOptionalDecimalSeparator(in Utf8ConstructionPattern pattern)
    {
        const string prefix = @"\d+(?:";
        const string suffix = @"\d+)?";
        var length = pattern.Length;
        if (length is not (12 or 13) || !pattern.StartsWithAscii(0, prefix) ||
            !pattern.StartsWithAscii(length - suffix.Length, suffix)) return '\0';

        // An admitted source is entirely ASCII, including the separator.
        var separator = pattern[prefix.Length];
        if (length == 13) return separator == '\\' && pattern[prefix.Length + 1] == '.' ? '.' : '\0';
        return separator is >= ' ' and <= '~' && !char.IsAsciiDigit(separator) && IsLiteralChar(separator) ? separator : '\0';
    }

    internal readonly record struct SettledCapturedAlternatives(int FirstOffset, int FirstLength);

    internal static SettledCapturedAlternatives ReadSettledCapturedAlternatives(ReadOnlySpan<char> text)
    {
        const string opening = @"(\w+)\s+(";
        if (text.Length < opening.Length + 6 || text[^1] != ')' ||
            !text.StartsWith(opening, StringComparison.Ordinal)) return default;

        var alternatives = text[opening.Length..^1];
        if (alternatives.Length > 2 * AsciiLiteralRunLength + 1) return default;
        var separator = alternatives.IndexOf('|');
        if (separator is < 2 or > AsciiLiteralRunLength) return default;
        var first = alternatives[..separator];
        var second = alternatives[(separator + 1)..];
        // Distinct heads retain the original branch order without prefix factoring.
        if (second.Length is < 2 or > AsciiLiteralRunLength || first[0] == second[0] ||
            !IsAsciiAlphanumeric(first) || !IsAsciiAlphanumeric(second)) return default;
        return new(opening.Length, first.Length);
    }

    internal static Utf8ScalarAsciiProjector.Shorthand ReadSettledCapturedScalarReference(ReadOnlySpan<char> text)
    {
        // The entire pattern declares just slot one and then reads it.
        if (text is not ['(', '\\', var shorthand, ')', '\\', '1']) return Utf8ScalarAsciiProjector.Shorthand.None;
        return Utf8ScalarClass.GetUnicodeShorthand(shorthand)?.CanonicalPositiveShorthand
            ?? Utf8ScalarAsciiProjector.Shorthand.None;
    }

    internal readonly record struct SettledDelimitedClasses(int PrefixLength, int SeparatorLength,
        Utf8ScalarClass First, Utf8ScalarClass Second, Utf8ScalarClass Query);

    internal static SettledDelimitedClasses ReadSettledDelimitedClasses(in Utf8ConstructionPattern pattern)
    {
        var text = pattern.Text.AsSpan();
        if (text.Length is < 24 or > 96 || !text.EndsWith("]*)?", StringComparison.Ordinal)) return default;

        var optional = text.IndexOf('?');
        var firstStart = text.IndexOf('[');
        if (optional is < 3 or > 33 || firstStart <= optional + 2 || !IsAsciiAlphanumeric(text[..optional]))
            return default;
        var prefixLength = optional - 1;
        var separator = text[(optional + 1)..firstStart];
        // The longer fixed prefix remains the required needle. A distinct
        // separator head also leaves the optional atom's continuation intact.
        if (separator.Length >= prefixLength || text[prefixLength] == separator[0]) return default;
        foreach (var character in separator)
            if (!char.IsAscii(character) || !IsLiteralChar(character)) return default;

        var firstEnd = ReadClassEnd(text, firstStart);
        if (firstEnd < 0 || firstEnd >= text.Length || text[firstEnd] != '+') return default;
        var secondStart = firstEnd + 1;
        var secondEnd = ReadClassEnd(text, secondStart);
        if (secondEnd < 0 || !text[secondEnd..].StartsWith(@"*(?:\?", StringComparison.Ordinal)) return default;
        var queryStart = secondEnd + 6;
        var queryEnd = ReadClassEnd(text, queryStart);
        if (queryEnd < 0 || !text[queryEnd..].SequenceEqual("*)?")) return default;

        // The complete spelling is settled before acquiring class payloads.
        return new(prefixLength, separator.Length, ReadClass(pattern, firstStart),
            ReadClass(pattern, secondStart), ReadClass(pattern, queryStart));

        static int ReadClassEnd(ReadOnlySpan<char> source, int start)
        {
            if (!source[start..].StartsWith(@"[^\s", StringComparison.Ordinal)) return -1;
            var first = start + 4;
            for (var index = first; index < source.Length; index++)
            {
                var character = source[index];
                if (character == ']') return index == first ? -1 : index + 1;
                if (index - first == 8 || character is < '!' or > '~' || char.IsAsciiLetterOrDigit(character) ||
                    !IsPlainClassEndpoint(character))
                    break;
            }
            return -1;
        }

        static Utf8ScalarClass ReadClass(in Utf8ConstructionPattern pattern, int start)
        {
            var end = start + 2;
            return TryReadShortAsciiClass(pattern, RegexOptions.CultureInvariant, 0, 0, true, ref end)
                ?? throw new InvalidOperationException("The settled short class could not be read.");
        }
    }

    internal readonly record struct SettledDecimalChain(int Copies, int Minimum, int Maximum, int LastMinimum, int LastMaximum);

    internal static SettledDecimalChain ReadSettledDecimalChain(in Utf8ConstructionPattern pattern)
    {
        var text = pattern.Text.AsSpan();
        if (text.Length is < 27 or > 56 || !text.StartsWith(@"\b(?:\d{", StringComparison.Ordinal) ||
            !text.EndsWith(@"\b", StringComparison.Ordinal))
            return default;

        var position = 7;
        if (!ReadBrace(pattern, ref position, out var minimum, out var maximum, out _, out _) ||
            minimum == 0 || maximum <= minimum || maximum > 3 ||
            !text[position..].StartsWith(@"\.){", StringComparison.Ordinal))
            return default;
        position += 3;
        if (!ReadBrace(pattern, ref position, out var copies, out var lastCopy, out _, out _) ||
            copies is < 2 or > 3 || lastCopy != copies ||
            !text[position..].StartsWith(@"\d{", StringComparison.Ordinal))
            return default;
        position += 2;
        if (!ReadBrace(pattern, ref position, out var lastMinimum, out var lastMaximum, out _, out _) ||
            lastMinimum == 0 || lastMaximum <= lastMinimum || lastMaximum > 3 || position != text.Length - 2)
            return default;

        return new(copies, minimum, maximum, lastMinimum, lastMaximum);
    }

    internal static SettledCapturePair ReadSettledCapturePair(ReadOnlySpan<char> text)
    {
        // Each unnamed capture contains one canonical greedy plus. The
        // complete separator is an ordinary literal in the same grammar.
        if (text.Length is < 12 or > AsciiLiteralRunLength + 10 || text[0] != '(' || text[4] != ')' ||
            text[^5] != '(' || text[^1] != ')')
            return default;

        var firstOffset = 1;
        var first = ReadRepeat(text, ref firstOffset);
        if (first == Utf8ScalarAsciiProjector.Shorthand.None) return default;
        var secondOffset = text.Length - 4;
        var second = ReadRepeat(text, ref secondOffset);
        if (second == Utf8ScalarAsciiProjector.Shorthand.None) return default;

        foreach (var character in text[5..^5])
            if (!char.IsAscii(character) || !IsLiteralChar(character)) return default;
        return new(first, second);
    }

    internal static SettledRootSequence ReadSettledRoot(ReadOnlySpan<char> pattern)
    {
        // A settled root has up to four canonical greedy-plus terms and a
        // final alphanumeric run. An initial run fixes the candidate origin.
        // A class-led sequence can carry positive Unicode word boundaries.
        if (pattern.Length is < 5 or > 2 * AsciiLiteralRunLength + 16) return default;
        var boundaries = pattern.StartsWith(@"\b", StringComparison.Ordinal) &&
            pattern.EndsWith(@"\b", StringComparison.Ordinal);
        var body = boundaries ? pattern[2..^2] : pattern;
        var leadingLength = body.IndexOf('\\');
        if (leadingLength is < 0 or 1 or > AsciiLiteralRunLength ||
            boundaries && leadingLength != 0 ||
            !IsAsciiAlphanumeric(body[..leadingLength]))
            return default;

        var offset = leadingLength;
        var first = ReadRepeat(body, ref offset);
        if (first == Utf8ScalarAsciiProjector.Shorthand.None) return default;
        var second = ReadRepeat(body, ref offset);
        var third = second == Utf8ScalarAsciiProjector.Shorthand.None ? second : ReadRepeat(body, ref offset);
        var fourth = third == Utf8ScalarAsciiProjector.Shorthand.None ? third : ReadRepeat(body, ref offset);
        var trailing = body[offset..];
        if (trailing.Length is < 2 or > AsciiLiteralRunLength || !IsAsciiAlphanumeric(trailing)) return default;
        return new(leadingLength, boundaries ? offset + 2 : offset, boundaries, first, second, third, fourth);
    }

    private static Utf8ScalarAsciiProjector.Shorthand ReadRepeat(ReadOnlySpan<char> body, ref int offset)
    {
        if (body.Length - offset < 3 || body[offset] != '\\' || body[offset + 2] != '+' ||
            Utf8ScalarClass.GetUnicodeShorthand(body[offset + 1]) is not { } scalar ||
            scalar.CanonicalPositiveShorthand == Utf8ScalarAsciiProjector.Shorthand.None)
            return Utf8ScalarAsciiProjector.Shorthand.None;

        offset += 3;
        return scalar.CanonicalPositiveShorthand;
    }

    private static bool IsLiteralChar(char character) =>
        character is not ('\\' or '.' or '[' or '{' or '(' or ')' or '|' or '*' or '+' or '?' or '^' or '$');

    private static bool IsAsciiAlphanumeric(ReadOnlySpan<char> literal)
    {
        foreach (var character in literal)
            if (!char.IsAsciiLetterOrDigit(character)) return false;
        return true;
    }

    private static bool ReadBrace(in Utf8ConstructionPattern pattern, ref int position,
        out int minimum, out int maximum, out bool maximumInfinite, out bool invalid)
    {
        minimum = maximum = 0;
        maximumInfinite = invalid = false;
        var literalEnd = ++position;
        var overflow = false;
        if (TryReadRepeatBound(pattern, ref position, out var minimumValue, ref overflow))
        {
            var maximumValue = minimumValue;
            var hasBounds = true;
            if (position < pattern.Length && pattern[position] == ',')
            {
                position++;
                maximumInfinite = position < pattern.Length && pattern[position] == '}';
                hasBounds = maximumInfinite || TryReadRepeatBound(pattern, ref position, out maximumValue, ref overflow);
            }

            if (hasBounds && position < pattern.Length && pattern[position] == '}')
            {
                invalid = overflow || maximumValue < minimumValue;
                if (invalid) return false;
                minimum = minimumValue;
                maximum = maximumInfinite ? Infinite : maximumValue;
                position++;
                return true;
            }
        }

        position = literalEnd;
        return false;
    }

    private static bool TryReadRepeatBound(in Utf8ConstructionPattern pattern, ref int position, out int value, ref bool overflow)
    {
        value = 0;
        var start = position;
        while (position < pattern.Length)
        {
            var digit = pattern[position] - '0';
            if ((uint)digit > 9) break;
            Utf8ConstructionScope.Checkpoint();
            var next = value * 10L + digit;
            if (next > Infinite) overflow = true;
            else value = (int)next;
            position++;
        }
        return position != start;
    }

    public static Utf8OwnedRegexTree? TryParse(string pattern, RegexOptions options)
        => TryParse(pattern, options, out _);

    internal static Utf8OwnedRegexTree? TryParse(string pattern, RegexOptions options, out Utf8PatternDiagnostic diagnostic)
        => TryParse(new Utf8ConstructionPattern(pattern), options, out diagnostic);

    internal static Utf8OwnedRegexTree? TryParse(ReadOnlySpan<byte> pattern, RegexOptions options, out Utf8PatternDiagnostic diagnostic)
        => TryParse(new Utf8ConstructionPattern(pattern), options, out diagnostic);

    internal static Utf8OwnedRegexTree? TryParse(Utf8ConstructionPattern pattern, RegexOptions options,
        out Utf8PatternDiagnostic diagnostic, Utf8ConstructionBudget? budget = null)
        => TryParse(pattern, options, out diagnostic, out _, budget);

    internal static Utf8OwnedRegexTree? TryParse(Utf8ConstructionPattern pattern, RegexOptions options,
        out Utf8PatternDiagnostic diagnostic, out (int Offset, RegexOptions Options) leadingOptions,
        Utf8ConstructionBudget? budget = null)
    {
        diagnostic = default;
        leadingOptions = (0, options);
        // Front-end analysis aborts on a syntax failure. Standalone callers
        // can recover from a failed parse, so they keep their own rollback.
        using var construction = budget is null ? Utf8ConstructionScope.Enter() : null;
        pattern.ValidateUtf8();
        budget ??= construction!.Budget;
        using var storage = Utf8ConstructionSession.Create(budget);
        // Initialize the nested state in its final frame. Passing an initialized
        // state through the context constructor copies all of its parser fields.
        OwnedParseContext context = default;
        context.State.Initialize(pattern, options, storage);
        context.CompactFoldedAlternation = options == (RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            context.State.PatternLength >= AsciiLiteralRunLength + 2 &&
            HasWidePlainAsciiAlternation(pattern, budget);
        try
        {
            // The ordinary front end supplies its construction owner.
            // Standalone, tight and funded calls keep their existing admission.
            var localFrameCount = construction is null && !budget.HasMemoryAllowance &&
                budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
                budget.MaximumDepth == Utf8ConstructionScope.DefaultDepth ? 4 : 2;
            var alternation = new OwnedParseFrame(OwnedParseProduction.Alternation, 0)
                { EntryOptions = context.State.Options, Stage = 1 };
            var concatenation = new OwnedParseFrame(OwnedParseProduction.Concatenation, 0);
            OwnedParseFrame third = default;
            OwnedParseFrame fourth = default;
            Utf8ConstructionFrames<OwnedParseFrame>? overflow = null;
            var firstSpillCapacity = 0;
            budget.EnterDepth();
            var frameCount = 1;
            try
            {
                // The root alternation always opens a concatenation. Keep
                // both admission depths and the normal production checkpoints.
                budget.Checkpoint();
                Utf8ConstructionScope.Checkpoint();
                budget.EnterDepth();
                frameCount = 2;
                while (frameCount != 0 && !context.Failed)
                {
                    budget.Checkpoint();
                    // At end of input a sole root arm is already the parser's result.
                    if (frameCount == 1 && context.Node is not null && context.State.AtEnd &&
                        alternation.FirstNode is null && alternation.Nodes is null)
                    {
                        frameCount = 0;
                        budget.LeaveDepth();
                        break;
                    }
                    // Advance updates the current slot before the stack can grow or pop.
                    ref var frame = ref (frameCount <= localFrameCount
                        ? ref PeekLocal(frameCount, ref alternation, ref concatenation, ref third, ref fourth)
                        : ref overflow.GetValueOrDefault().Peek());
                    if (!Advance(ref context, ref frame, out var child))
                    {
                        if (frameCount-- > localFrameCount) overflow.GetValueOrDefault().Pop();
                        else
                        {
                            frame = default;
                            budget.LeaveDepth();
                        }
                        continue;
                    }
                    if (frameCount == 2 && firstSpillCapacity == 0)
                    {
                        // Keep the existing growth boundaries for deep
                        // ordinary groups if the local frames later spill.
                        var next = context.State.Position + 1;
                        firstSpillCapacity = child.Production == OwnedParseProduction.Group &&
                            next < pattern.Length && pattern[next] != '?' &&
                            !budget.HasMemoryAllowance && budget.MaximumBytes == Utf8ConstructionScope.DefaultBufferBytes &&
                            budget.MaximumDepth - budget.Depth >= 2 &&
                            budget.AvailableArrayCapacity<OwnedParseFrame>() >= 5
                            ? 7 - localFrameCount : localFrameCount;
                    }
                    if (frameCount < localFrameCount)
                    {
                        if (frame.ClosesGroup && child.Production == OwnedParseProduction.Concatenation &&
                            TryCompleteTerminalArm(ref context, budget)) continue;
                        budget.EnterDepth();
                        PeekLocal(frameCount + 1, ref alternation, ref concatenation, ref third, ref fourth) = child;
                    }
                    else if (overflow is { } frames)
                    {
                        // Retain the doubling boundaries of the total extent.
                        var capacity = frames.Count == frames.Capacity
                            ? (int)Math.Min(2L * frames.Capacity + localFrameCount, budget.AvailableArrayCapacity<OwnedParseFrame>())
                            : 0;
                        frames.Push(child, capacity);
                    }
                    else
                    {
                        overflow = Utf8ConstructionFrames<OwnedParseFrame>.Create(budget, child, firstSpillCapacity);
                    }
                    frameCount++;
                }
            }
            finally
            {
                context.Run.Dispose();
                context.Run = default;
                overflow?.Dispose();
                for (var index = Math.Min(frameCount, localFrameCount); index > 0; index--) budget.LeaveDepth();
            }
            ref var state = ref context.State;
            var root = context.Node;
            if (context.Failed || root is null || state.Position != pattern.Length)
            {
                diagnostic = state.Failure.Error != Utf8PatternError.None ? state.Failure
                    : new(state.Position < pattern.Length && pattern[state.Position] == ')'
                        ? Utf8PatternError.UnmatchedClosingParenthesis : Utf8PatternError.InvalidSyntax, state.Position);
                diagnostic = diagnostic with { IsUtf8 = pattern.IsUtf8 };
                return null;
            }

            if ((options & RegexOptions.IgnoreCase) == 0 &&
                state.LeadingContribution != RegexOptions.None &&
                (state.LeadingGroup is null || !ReferenceEquals(root, state.LeadingGroup)))
            {
                // A leading scope that does not cover the whole pattern must not leak
                // its options onto the top composite. Per-node lexical options
                // remain authoritative for scalar execution.
                state.TreeSeen &= ~state.LeadingContribution;
            }

            var treeOptions = options | state.TreeSeen;
            if (root.Options != treeOptions &&
                root.Kind is Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate)
            {
                var top = Utf8TreeNode.Create(root.Kind, treeOptions);
                top.Ch = root.Ch;
                top.Str = root.Str;
                top.M = root.M;
                top.N = root.N;
                top.Children = root.Children;
                root.Children = null;
                if (state.HasNumericFixups) AttachFixupParents(top, budget);

                root = top;
            }

            var captureCatalog = state.GroupDefinitions is null && state.RequiredSlots is null && state.BackrefFixups is null
                ? Utf8CaptureCatalog.BorrowSmallUnnamed(state.Groups, budget) : null;
            if (captureCatalog is null && !FinishNumbering(ref state, ref root, out captureCatalog))
            {
                diagnostic = state.Failure.Error != Utf8PatternError.None ? state.Failure
                    : new(Utf8PatternError.UndefinedCapture, state.Position);
                diagnostic = diagnostic with { IsUtf8 = pattern.IsUtf8 };
                return null;
            }

            Utf8RegexFeatures features;
            (bool HasImpossibleAtom, bool SupportsFiniteLiteral) literalEligibility;
            if (root.IsLiteralClassRepeatSequence && root.Child(1).IsUnboundedRepeat && !budget.HasActiveCheckpoint)
            {
                // Parsing already published these three terminal children.
                // Neither literal can set capture or anchor facts, and the
                // unbounded repeat rules out finite literal plans.
                features = new(false, false, HasUnboundedRepeat: true);
                literalEligibility = default;
            }
            else
            {
                var finalization = new FinalizationFrames(budget);
                try
                {
                    finalization.Push(root);
                    (root, features, literalEligibility) = FinalizeTree(storage, root, pattern.IsUtf8, ref finalization);
                }
                finally { finalization.Dispose(); }
            }
            var result = Utf8OwnedRegexTree.Create(root, treeOptions, state.CaseBehavior, captureCatalog,
                state.UsesLiteralClassBracketSyntax, state.UsesIgnoreCase, features, literalEligibility);
            leadingOptions = state.LeadingGlobalOptions;
            storage.Complete();
            construction?.Complete();
            return result;

        }
        finally
        {
            context.State.GroupDefinitions?.Dispose();
            context.State.BackrefFixups?.Dispose();
            context.State.RequiredSlots?.Dispose();
            context.State.CapturePositions?.Dispose();
        }

        static ref OwnedParseFrame PeekLocal(int count, ref OwnedParseFrame alternation, ref OwnedParseFrame concatenation,
            ref OwnedParseFrame third, ref OwnedParseFrame fourth)
        {
            if (count == 1) return ref alternation;
            if (count == 2) return ref concatenation;
            if (count == 3) return ref third;
            return ref fourth;
        }

        static bool Advance(ref OwnedParseContext context, ref OwnedParseFrame frame, out OwnedParseFrame child)
        {
            return frame.Production switch
            {
                OwnedParseProduction.Alternation => ParseAlternation(ref context, ref frame, out child),
                OwnedParseProduction.Concatenation => ParseConcatenation(ref context, ref frame, out child),
                OwnedParseProduction.Group => ParseGroup(ref context, ref frame, out child),
                OwnedParseProduction.Conditional => TryTakeConditional(ref context, ref frame, out child),
                _ => throw new InvalidOperationException("Unknown owned grammar frame."),
            };
        }

        static bool ParseAlternation(ref OwnedParseContext context, ref OwnedParseFrame frame, out OwnedParseFrame child)
        {
            child = default;
            ref var state = ref context.State;
            if (frame.Stage == 0)
            {
                frame.EntryOptions = state.Options;
            }
            else
            {
                var branch = context.Node;
                if (branch is null) { context.Fail(); return false; }
                if (state.AtEnd || state.Pattern[state.Position] != '|')
                {
                    if (frame.Nodes is { } branches)
                    {
                        branches.Add(branch);
                        branch = CreateComposite(Utf8TreeNodeKind.Alternate, frame.EntryOptions, branches, ref state);
                    }
                    else if (frame.FirstNode is { } first)
                    {
                        var second = frame.SecondNode;
                        var arms = state.Storage.Allocate<Utf8TreeNode>(second is null ? 2 : 3);
                        arms[0] = first;
                        if (second is not null) arms[1] = second;
                        arms[^1] = branch;
                        branch = CreateComposite(Utf8TreeNodeKind.Alternate, frame.EntryOptions, arms, ref state);
                    }
                    if (frame.ClosesGroup) CompleteGroup(ref context, ref frame, branch);
                    else context.Complete(branch);
                    return false;
                }
                // Keep the first two arms in the frame. The final arity is
                // known before an alternation of two or three arms is stored.
                if (frame.Nodes is { } existing) existing.Add(branch);
                else if (frame.FirstNode is null) frame.FirstNode = branch;
                else if (frame.SecondNode is null) frame.SecondNode = branch;
                else
                {
                    var wider = state.Storage.Buffer<Utf8TreeNode>();
                    wider.EnsureCapacity(4);
                    wider.Add(frame.FirstNode);
                    wider.Add(frame.SecondNode);
                    wider.Add(branch);
                    frame.Nodes = wider;
                }
                if (frame.Depth == 0) state.HasPreviousRootArm = true;
                state.Position++;
            }
            Utf8ConstructionScope.Checkpoint();
            frame.Stage = 1;
            child = new(OwnedParseProduction.Concatenation, frame.Depth);
            return true;
        }

        static bool ParseConcatenation(ref OwnedParseContext context, ref OwnedParseFrame frame, out OwnedParseFrame child)
        {
            child = default;
            ref var state = ref context.State;
            var depth = frame.Depth;
            if (frame.Stage == 0) frame.EntryOptions = state.Options;
            // Concatenations flush their literal run before suspending on a group.
            ref var run = ref context.Run;
            while (frame.Stage == 1 || !state.AtEnd)
            {
                Utf8TreeNode atom;
                if (frame.Stage == 1)
                {
                    frame.Stage = 0;
                    var group = context.Node;
                    if (group is null) { context.Fail(); return false; }
                    atom = group;
                }
                else
                {
                    Utf8ConstructionScope.Checkpoint();
                    var character = state.Pattern[state.Position];
                    if (character == '|' || character == ')')
                    {
                        break;
                    }

                    if ((state.Options & RegexOptions.IgnorePatternWhitespace) != 0)
                    {
                        if (character == '#')
                        {
                            while (!state.AtEnd && state.Pattern[state.Position] != (char)10)
                            {
                                Utf8ConstructionScope.Checkpoint();
                                state.Position++;
                            }

                            continue;
                        }

                        if (IsIgnoredWhitespace(character))
                        {
                            state.Position++;
                            continue;
                        }
                    }

                    state.UsesIgnoreCase |= (state.Options & RegexOptions.IgnoreCase) != 0;

                    if (character == '\\')
                    {
                        var head = state.Position + 1 < state.PatternLength ? state.Pattern[state.Position + 1] : '\0';
                        if (TryTakeEscapedAtom(ref state, head) is { } specialAtom)
                        {
                            FlushRun(state, ref frame, run);
                            if (!ParseQuantifier(ref state, ref specialAtom, out var decayedSpecial))
                            {
                                context.Fail();
                                return false;
                            }

                            if (decayedSpecial)
                            {
                                OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                            }

                            AddConcatenationChild(state.Storage, ref frame, specialAtom);
                            continue;
                        }

                        if (head is >= '1' and <= '9')
                        {
                            if (!AppendNumericReference(ref state, ref frame, ref run, head))
                            {
                                context.Fail();
                                return false;
                            }
                            continue;
                        }

                        if (head == 'k' && TryScanNamedBackref(ref state) is { } backrefName)
                        {
                            if (!AppendNamedReference(ref state, ref frame, ref run, backrefName))
                            {
                                context.Fail();
                                return false;
                            }
                            continue;
                        }

                        if (!AppendEscapedLiteral(ref state, ref frame, ref run))
                        {
                            context.Fail();
                            return false;
                        }
                        continue;
                    }

                    if (IsLiteralChar(character))
                    {
                        var asciiAlphanumeric = char.IsAsciiLetterOrDigit(character);
                        if (asciiAlphanumeric &&
                            ((state.Options & RegexOptions.IgnoreCase) == 0
                                ? state.Position + 1 < state.PatternLength &&
                                  char.IsAsciiLetterOrDigit(state.Pattern[state.Position + 1]) &&
                                  TryAppendAsciiRun(ref run, ref state, ref frame, 2)
                                : context.CompactFoldedAlternation &&
                                  (run.Length >= AsciiLiteralRunLength ||
                                   frame.FirstNode is null && frame.Nodes is null && run.Length == 0) &&
                                  TryAppendAsciiRun(ref run, ref state, ref frame,
                                      run.Length >= AsciiLiteralRunLength ? 1 : AsciiLiteralRunLength)))
                            continue;

                        if (!asciiAlphanumeric && char.IsAscii(character) && run.Length == 0 &&
                            TryBorrowAsciiPair(ref state, ref frame))
                            continue;

                        var nextPosition = state.Position;
                        var scalar = state.Pattern.ReadScalar(ref nextPosition);
                        if (scalar > 0xffff)
                        {
                            state.Position = nextPosition;
                            OwnedLiteralRun.ForAppend(ref run, state).AppendScalar(scalar);
                            continue;
                        }
                        character = (char)scalar;
                        if (char.IsSurrogate(character))
                        {
                            state.Position = nextPosition;
                            if (char.IsHighSurrogate(character) && TryTakeLowSurrogate(ref state, out var low))
                            {
                                OwnedLiteralRun.ForAppend(ref run, state).AppendScalar(char.ConvertToUtf32(character, low));
                                continue;
                            }
                            FlushRun(state, ref frame, run);
                            var impossible = Utf8TreeNode.Create(Utf8TreeNodeKind.Nothing, state.Options);
                            if (!ParseQuantifier(ref state, ref impossible, out _))
                            {
                                context.Fail();
                                return false;
                            }
                            AddConcatenationChild(state.Storage, ref frame, impossible);
                            continue;
                        }

                        if (FoldedSet(state.Options, character, state.CaseBehavior) is { } foldedAtom)
                        {
                            FlushRun(state, ref frame, run);
                            state.Position = nextPosition;
                            if (!ParseQuantifier(ref state, ref foldedAtom, out var decayedFolded))
                            {
                                context.Fail();
                                return false;
                            }

                            if (decayedFolded)
                            {
                                OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                            }

                            AddConcatenationChild(state.Storage, ref frame, foldedAtom);
                            continue;
                        }

                        AppendLiteral(state, ref frame, ref run, character, nextPosition);
                        state.Position = nextPosition;
                        continue;
                    }

                    if (IsQuantifierStart(character) && run.Length != 0)
                    {
                        Utf8TreeNode unit;
                        if (run.IsUtf8)
                        {
                            var scalar = run.TakeLastScalar();
                            if (scalar <= 0xffff) unit = One(state.Options, (char)scalar);
                            else
                            {
                                var bytes = state.Storage.Allocate<byte>(4);
                                new Rune(scalar).EncodeToUtf8(bytes);
                                unit = Utf8TreeNode.CreateUtf8Literal(state.Options, bytes);
                            }
                        }
                        else
                        {
                            // Text interoperability retains its original representation.
                            var lastWidth = run.Length >= 2 && char.IsHighSurrogate(run[run.Length - 2]) &&
                                char.IsLowSurrogate(run[run.Length - 1]) ? 2 : 1;
                            var last = run[run.Length - 1];
                            var supplementaryLiteral = lastWidth == 2 ? run.ToText(run.Length - 2, 2) : null;
                            run.Truncate(run.Length - lastWidth);
                            unit = supplementaryLiteral is not null ? Multi(state.Options, supplementaryLiteral) : One(state.Options, last);
                        }
                        FlushRun(state, ref frame, run);
                        if (!ParseQuantifier(ref state, ref unit, out var decayedUnit))
                        {
                            context.Fail();
                            return false;
                        }

                        if (decayedUnit)
                        {
                            OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                        }

                        AddConcatenationChild(state.Storage, ref frame, unit);
                        continue;
                    }

                    if (character == '(' && IsCommentAhead(state))
                    {
                        if (!SkipComment(ref state))
                        {
                            context.Fail();
                            return false;
                        }

                        continue;
                    }

                    if (character == '(' &&
                        state.Position + 2 < state.PatternLength &&
                        state.Pattern[state.Position + 1] == '?'
                        && (IsScopeFlag(state.Pattern[state.Position + 2]) || state.Pattern[state.Position + 2] is '-' or '+'))
                    {
                        if (state.ExpressionBranchDepth == depth)
                        {
                            context.Fail();
                            return false;
                        }
                        var toggleStart = state.Position;
                        FlushRun(state, ref frame, run);
                        if (TryTakeToggle(ref state, IsLeadingRootPosition(state, frame)))
                        {
                            continue;
                        }

                        state.Position = toggleStart;
                    }

                    FlushRun(state, ref frame, run);
                    if (character == '^')
                    {
                        var anchorKind = (state.Options & RegexOptions.Multiline) == 0 ?
                            Utf8TreeNodeKind.Beginning :
                            Utf8TreeNodeKind.Bol;
                        atom = Utf8TreeNode.Create(anchorKind, state.Options);
                        state.Position++;
                    }
                    else if (character == '$')
                    {
                        var anchorKind = (state.Options & RegexOptions.Multiline) == 0 ?
                            Utf8TreeNodeKind.EndZ :
                            Utf8TreeNodeKind.Eol;
                        atom = Utf8TreeNode.Create(anchorKind, state.Options);
                        state.Position++;
                    }
                    else if (character == '.')
                    {
                        atom = CreateDotNode(state.Options);
                        state.Position++;
                    }
                    else if (character == '[')
                    {
                        if (!ParseClass(ref state, ref context.PreviousShortClass, out var classNode) || classNode is null)
                        {
                            context.Fail();
                            return false;
                        }

                        atom = classNode;
                    }
                    else if (character == '{')
                    {
                        // A leading brace that cannot complete decays (BCL shapes like
                        // brace-a or brace-12); complete or invalid shapes still decline.
                        if (!ParseBrace(ref state, out _, out _, out _, out var decayedBrace) && decayedBrace)
                        {
                            OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                            continue;
                        }

                        state.Fail(Utf8PatternError.MissingQuantifierOperand);
                        context.Fail();
                        return false;
                    }
                    else if (character != '(')
                    {
                        state.Fail(IsQuantifierStart(character) ? Utf8PatternError.MissingQuantifierOperand : Utf8PatternError.InvalidSyntax);
                        context.Fail();
                        return false;
                    }
                    else
                    {
                        frame.Stage = 1;
                        child = new(OwnedParseProduction.Group, depth)
                            { IsLeadingRootGroup = IsLeadingRootPosition(state, frame) };
                        return true;
                    }
                }

                if (!ParseQuantifier(ref state, ref atom, out var decayedAtom))
                {
                    context.Fail();
                    return false;
                }

                if (decayedAtom)
                {
                    OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                }

                AddConcatenationChild(state.Storage, ref frame, atom);
            }

            FlushRun(state, ref frame, run, context.CompactFoldedAlternation, final: true);
            if (frame.SecondNode is { } second)
            {
                var first = frame.FirstNode!;
                var third = frame.ThirdNode;
                var fourth = frame.FourthNode;
                var fifth = frame.FifthNode;
                var sixth = frame.SixthNode;
                // A short sequence needs no growable builder when finalization
                // can rewrite its children without changing their extent.
                if (third is null && (IsSurvivingSetRepeat(first) && IsMergeableLiteral(second) ||
                        IsSurvivingSetRepeat(second) && IsMergeableLiteral(first)) ||
                    !state.HasNumericFixups && KeepsConcatenationSlot(first, null) && KeepsConcatenationSlot(second, first) &&
                    (third is null || KeepsConcatenationSlot(third, second)) &&
                    (fourth is null || KeepsConcatenationSlot(fourth, third)) &&
                    (fifth is null || KeepsConcatenationSlot(fifth, fourth)) &&
                    (sixth is null || KeepsConcatenationSlot(sixth, fifth)))
                {
                    var sequence = state.Storage.Allocate<Utf8TreeNode>(frame.ConcatenationCount);
                    sequence[0] = first;
                    sequence[1] = second;
                    if (third is not null) sequence[2] = third;
                    if (fourth is not null) sequence[3] = fourth;
                    if (fifth is not null) sequence[4] = fifth;
                    if (sixth is not null) sequence[5] = sixth;
                    context.Complete(CreateComposite(Utf8TreeNodeKind.Concatenate, frame.EntryOptions, sequence, ref state));
                    return false;
                }
                frame.Nodes = StartConcatenationChildren(state.Storage, ref frame, frame.ConcatenationCount);
            }
            var node = frame.Nodes is { } children
                ? CreateComposite(Utf8TreeNodeKind.Concatenate, frame.EntryOptions, children, ref state)
                : frame.FirstNode ?? Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, frame.EntryOptions);
            context.Complete(node);
            return false;

            static bool IsSurvivingSetRepeat(Utf8TreeNode node) =>
                node is { Kind: Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy, N: > 0 };

            static bool KeepsConcatenationSlot(Utf8TreeNode node, Utf8TreeNode? previous) =>
                node.Kind is not (Utf8TreeNodeKind.Empty or Utf8TreeNodeKind.Concatenate) && !IsDiscardedLoop(node) &&
                (previous is null || !IsMergeableLiteral(node) || !IsMergeableLiteral(previous));
        }

        static bool AppendNumericReference(ref ParserState state, ref OwnedParseFrame frame, ref OwnedLiteralRun run, char head)
        {
            var digits = ScanBackrefDigits(ref state, head, out var slot);
            FlushRun(state, ref frame, run);
            var reference = Utf8TreeNode.Create(Utf8TreeNodeKind.Backreference, state.Options, slot, -1);
            var atom = reference;
            if (!ParseQuantifier(ref state, ref atom, out var decayedBrace)) return false;
            if (decayedBrace) OwnedLiteralRun.ForAppend(ref run, state).Append('{');

            if (digits is not null)
            {
                if (atom.Kind == Utf8TreeNodeKind.Empty || ReferenceEquals(atom, reference))
                    state.AddBackrefFixup(new OwnedBackrefFixup(atom, digits, state.Position, null, false, false, null));
                else if (atom.Kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop && atom.ChildCount == 1 &&
                    ReferenceEquals(atom.Child(0), reference))
                    state.AddBackrefFixup(new OwnedBackrefFixup(reference, digits, state.Position, null, false, false, atom));
            }

            AddConcatenationChild(state.Storage, ref frame, atom);
            return true;
        }

        static bool AppendNamedReference(ref ParserState state, ref OwnedParseFrame frame, ref OwnedLiteralRun run, string name)
        {
            var referenceEnd = state.Position;
            FlushRun(state, ref frame, run);
            var reference = Utf8TreeNode.Create(Utf8TreeNodeKind.Backreference, state.Options, name);
            var atom = reference;
            if (!ParseQuantifier(ref state, ref atom, out var decayedBrace)) return false;
            if (decayedBrace) OwnedLiteralRun.ForAppend(ref run, state).Append('{');

            state.AddBackrefFixup(new OwnedBackrefFixup(atom.Kind == Utf8TreeNodeKind.Empty ? atom : reference,
                null, referenceEnd, name, false, false, null));
            AddConcatenationChild(state.Storage, ref frame, atom);
            return true;
        }

        static bool AppendEscapedLiteral(ref ParserState state, ref OwnedParseFrame frame, ref OwnedLiteralRun run)
        {
            if (!DecodeEscape(ref state, out var escaped)) return false;

            if (escaped > 0xffff)
            {
                OwnedLiteralRun.ForAppend(ref run, state).AppendScalar(escaped);
                return true;
            }
            if (escaped is >= 0xd800 and <= 0xdfff)
            {
                if (char.IsHighSurrogate((char)escaped) && TryTakeLowSurrogate(ref state, out var low))
                {
                    OwnedLiteralRun.ForAppend(ref run, state).AppendScalar(char.ConvertToUtf32((char)escaped, low));
                    return true;
                }
                FlushRun(state, ref frame, run);
                var impossible = Utf8TreeNode.Create(Utf8TreeNodeKind.Nothing, state.Options);
                if (!ParseQuantifier(ref state, ref impossible, out _)) return false;
                AddConcatenationChild(state.Storage, ref frame, impossible);
                return true;
            }
            if (FoldedSet(state.Options, (char)escaped, state.CaseBehavior) is { } escapedAtom)
            {
                FlushRun(state, ref frame, run);
                if (!ParseQuantifier(ref state, ref escapedAtom, out var decayedBrace)) return false;
                if (decayedBrace) OwnedLiteralRun.ForAppend(ref run, state).Append('{');
                AddConcatenationChild(state.Storage, ref frame, escapedAtom);
                return true;
            }

            AppendLiteral(state, ref frame, ref run, (char)escaped, state.Position);
            return true;
        }

        static void AddConcatenationChild(Utf8ConstructionSession storage, ref OwnedParseFrame frame, Utf8TreeNode child,
            bool final = false)
        {
            if (frame.Nodes is { } children)
            {
                children.Add(child);
                return;
            }
            if (frame.FirstNode is null)
            {
                frame.FirstNode = child;
                return;
            }

            if (frame.SecondNode is null)
            {
                frame.SecondNode = child;
                return;
            }

            // A completed literal, class repeat, literal sequence has no
            // adjacent runs to merge, empty child to remove, or reference to fix up.
            if (frame.ThirdNode is null && final &&
                frame.SecondNode is { Kind: Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy, N: > 0 }
                && IsMergeableLiteral(frame.FirstNode) && IsMergeableLiteral(child))
            {
                var finished = storage.Allocate<Utf8TreeNode>(3);
                finished[0] = frame.FirstNode;
                finished[1] = frame.SecondNode;
                finished[2] = child;
                frame.FirstNode = Utf8TreeNode.CreateLiteralClassRepeatSequence(frame.EntryOptions, finished);
                frame.SecondNode = null;
                return;
            }

            if (frame.ThirdNode is null)
            {
                frame.ThirdNode = child;
                return;
            }
            if (frame.FourthNode is null)
            {
                frame.FourthNode = child;
                return;
            }
            if (frame.FifthNode is null)
            {
                frame.FifthNode = child;
                return;
            }
            if (frame.SixthNode is null)
            {
                frame.SixthNode = child;
                return;
            }

            frame.Nodes = StartConcatenationChildren(storage, ref frame, final ? 7 : 8);
            frame.Nodes.Add(child);
        }

        static Utf8ConstructionBuffer<Utf8TreeNode> StartConcatenationChildren(Utf8ConstructionSession storage,
            ref OwnedParseFrame frame, int capacity)
        {
            var children = storage.Buffer<Utf8TreeNode>();
            children.EnsureCapacity(capacity);
            children.Add(frame.FirstNode!);
            children.Add(frame.SecondNode!);
            if (frame.ThirdNode is { } third) children.Add(third);
            if (frame.FourthNode is { } fourth) children.Add(fourth);
            if (frame.FifthNode is { } fifth) children.Add(fifth);
            if (frame.SixthNode is { } sixth) children.Add(sixth);
            frame.FirstNode = null;
            frame.SecondNode = null;
            frame.ThirdNode = null;
            frame.FourthNode = null;
            frame.FifthNode = null;
            frame.SixthNode = null;
            return children;
        }

        static bool TryAppendAsciiRun(ref OwnedLiteralRun run, ref ParserState state, ref OwnedParseFrame frame, int minimum)
        {
            // These units cannot open grammar or change lexical options. The
            // caller checked interruption and the first unit (two when minimum is 2).
            var start = state.Position;
            var limit = Math.Min(AsciiLiteralRunLength, state.PatternLength - start);
            if (limit < minimum) return false;
            var length = minimum == 2 ? 2 : 1;
            while (length < limit && char.IsAsciiLetterOrDigit(state.Pattern[start + length])) length++;
            if (length < minimum) return false;

            var end = start + length;
            if (minimum == 2 && run.Length == 0 && EndsAsciiRun(state.Pattern, end, out var final))
            {
                // This token would flush the run before any quantifier or
                // lexical transformation can change its source slice.
                var budget = state.Storage.Budget;
                budget.Checkpoint();
                var literal = CreateAsciiLiteral(ref state, start, length, budget);
                AddConcatenationChild(state.Storage, ref frame, literal, final);
                state.Position = end;
                return true;
            }

            var target = OwnedLiteralRun.ForAppend(ref run, state);
            if (state.Pattern.IsUtf8) target.AppendUtf8(state.Pattern.Utf8.Slice(start, length));
            else target.AppendText(state.Pattern.Text.AsSpan(start, length));
            state.Position = end;
            return true;
        }

        static bool TryCompleteTerminalArm(ref OwnedParseContext context, Utf8ConstructionBudget budget)
        {
            ref var state = ref context.State;
            if ((state.Options & RegexOptions.IgnoreCase) != 0) return false;
            var start = state.Position;
            var pattern = state.Pattern;
            var limit = Math.Min(AsciiLiteralRunLength, state.PatternLength - start);
            var length = 0;
            while (length < limit && char.IsAsciiLetterOrDigit(pattern[start + length])) length++;
            if (length < 2)
                return length == 0 && limit >= 4 && pattern[start] == '\\' &&
                    TryCompleteQuantifiedShorthandArm(ref context, budget);
            var end = start + length;
            if (end == state.PatternLength || pattern[end] is not ('|' or ')')) return false;

            // A plain arm is already the concatenation's sole terminal. Keep
            // its depth admission and let the existing parser consume its delimiter.
            budget.EnterDepth();
            try
            {
                budget.Checkpoint();
                context.Complete(CreateAsciiLiteral(ref state, start, length, budget));
                state.Position = end;
                budget.Checkpoint();
                return true;
            }
            finally { budget.LeaveDepth(); }
        }

        static bool TryCompleteQuantifiedShorthandArm(ref OwnedParseContext context, Utf8ConstructionBudget budget)
        {
            ref var state = ref context.State;
            if (budget.HasActiveCheckpoint || (state.Options & (RegexOptions.ECMAScript | RegexOptions.IgnorePatternWhitespace)) != 0)
                return false;
            var start = state.Position;
            var pattern = state.Pattern;
            var head = pattern[start + 1];
            if (head is not ('d' or 'D' or 's' or 'S' or 'w' or 'W') ||
                pattern[start + 2] is not ('+' or '*' or '?') || pattern[start + 3] != ')')
                return false;

            // This arm is a single node. Keep its lexical depth and leave the
            // closing parenthesis for the normal group and capture processing.
            budget.EnterDepth();
            try
            {
                var atom = TryTakeShorthandAtom(ref state, head)!;
                if (ParseQuantifier(ref state, ref atom, out _)) context.Complete(atom);
                else context.Fail();
                return true;
            }
            finally { budget.LeaveDepth(); }
        }

        static Utf8TreeNode CreateAsciiLiteral(ref ParserState state, int start, int length, Utf8ConstructionBudget budget)
        {
            if (!state.Pattern.IsUtf8)
                return Utf8TreeNode.CreateSourceAsciiLiteral(state.Options, state.Pattern.Text, start, length);

            var bytes = state.Storage.Allocate<byte>(length);
            budget.Checkpoint();
            state.Pattern.Utf8.Slice(start, length).CopyTo(bytes);
            return Utf8TreeNode.CreateUtf8Literal(state.Options, bytes);
        }

        static bool EndsAsciiRun(Utf8ConstructionPattern pattern, int end, out bool final)
        {
            var next = end == pattern.Length ? -1 : pattern[end];
            final = next is -1 or '|' or ')';
            if (final || next is '.' or '[' or '^' or '$') return true;
            if (pattern.Length - end < 2) return false;
            // An ordinary group and a complete escaped anchor or shorthand
            // flush any preceding literal. A comment or scoped option can
            // join later text to the run, so let the parser handle (? forms.
            var head = pattern[end + 1];
            return next == '(' ? head != '?' : next == '\\' &&
                (head is 'A' or 'b' or 'B' or 'G' or 'Z' or 'z' || Utf8ScalarClass.GetUnicodeShorthand(head) is not null);
        }

        static bool TryBorrowAsciiPair(ref ParserState state, ref OwnedParseFrame frame)
        {
            if (state.Pattern.IsUtf8 ||
                (state.Options & (RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)) != 0 ||
                state.PatternLength - state.Position < 2)
                return false;
            var start = state.Position;
            var second = state.Pattern[start + 1];
            if (!char.IsAscii(second) || !IsLiteralChar(second)) return false;
            var end = start + 2;
            if (!EndsAsciiRun(state.Pattern, end, out var final)) return false;
            state.Storage.Budget.Checkpoint();
            var literal = Utf8TreeNode.CreateSourceAsciiLiteral(state.Options, state.Pattern.Text, start, 2);
            AddConcatenationChild(state.Storage, ref frame, literal, final);
            state.Position = end;
            return true;
        }

        static void AppendLiteral(in ParserState state, ref OwnedParseFrame frame,
            ref OwnedLiteralRun run, char literal, int end)
        {
            // An isolated ASCII character in a text pattern would flush as
            // One. Publish that node without opening a text scratch buffer.
            if (!state.Pattern.IsUtf8 && run.Length == 0 && char.IsAscii(literal) &&
                EndsAsciiRun(state.Pattern, end, out var final))
            {
                state.Storage.Budget.Checkpoint();
                AddConcatenationChild(state.Storage, ref frame, One(state.Options, literal), final);
                return;
            }
            OwnedLiteralRun.ForAppend(ref run, state).Append(literal);
        }

        static bool HasWidePlainAsciiAlternation(Utf8ConstructionPattern source, Utf8ConstructionBudget budget)
        {
            // Guard the compact representation with the whole raw grammar.
            // Scoped options, escapes and quantifiable operands stay on the
            // original parser path.
            var armLength = 0;
            var hasLongArm = false;
            var hasAlternative = false;
            var length = source.Length;
            for (var offset = 0; offset < length;)
            {
                budget.Checkpoint();
                var end = offset + Math.Min(2048, length - offset);
                for (; offset < end; offset++)
                {
                    var value = source[offset];
                    if (value == '|')
                    {
                        if (armLength == 0) return false;
                        hasAlternative = true;
                        armLength = 0;
                    }
                    else if (!char.IsAsciiLetterOrDigit(value)) return false;
                    else if (++armLength == AsciiLiteralRunLength) hasLongArm = true;
                }
            }
            return hasLongArm && hasAlternative && armLength != 0;
        }

        static void FlushRun(in ParserState state, ref OwnedParseFrame frame, OwnedLiteralRun run,
            bool compactFoldedAlternation = false, bool final = false)
        {
            if (run.Length == 0)
            {
                return;
            }

            Utf8ConstructionScope.Checkpoint();
            // Only the final flush of a certified arm can have compacted
            // the invariant ASCII case classes into one native byte run.
            var literal = run.IsUtf8
                ? Utf8TreeNode.CreateUtf8Literal(state.Options, run.ToUtf8(state.Storage),
                    isCompactFoldedUtf8Run: compactFoldedAlternation && run.Length >= AsciiLiteralRunLength)
                : run.Length == 1 ? One(state.Options, run[0]) : Multi(state.Options, run.ToText());
            AddConcatenationChild(state.Storage, ref frame, literal, final);
            run.Clear();
        }

        static bool TryTakeLowSurrogate(ref ParserState state, out char value)
        {
            value = default;
            if (state.AtEnd) return false;
            var probe = state;
            if (probe.Pattern[probe.Position] == '\\')
            {
                if (!DecodeEscape(ref probe, out var escaped) || escaped > 0xffff) return false;
                value = (char)escaped;
            }
            else
            {
                var scalar = probe.Pattern.ReadScalar(ref probe.Position);
                if (scalar > 0xffff) return false;
                value = (char)scalar;
            }
            if (!char.IsLowSurrogate(value)) return false;
            state.Position = probe.Position;
            return true;
        }

        static bool DecodeEscape(ref ParserState state, out int value, bool inClass = false)
        {
            value = '\0';
            state.Position++;
            if (state.AtEnd)
            {
                return state.Fail(Utf8PatternError.InvalidEscape);
            }

            var escaped = state.Pattern[state.Position];
            var simple = DecodeSimpleEscape(escaped, inClass);
            if (simple >= 0)
            {
                value = simple;
                state.Position++;
                return true;
            }
            switch (escaped)
            {
                case 'c':
                    state.Position++;
                    if (state.AtEnd)
                    {
                        return state.Fail(Utf8PatternError.InvalidEscape);
                    }

                    var letter = state.Pattern[state.Position];
                    if (letter >= 'a' && letter <= 'z')
                    {
                        letter = (char)(letter - ('a' - 'A'));
                    }

                    if (letter < '@' || letter > '_')
                    {
                        return state.Fail(Utf8PatternError.InvalidEscape);
                    }

                    value = (char)(letter - '@');
                    state.Position++;
                    return true;
                case 'x':
                    state.Position++;
                    if (!TakeHex(ref state, 2, out var hex))
                    {
                        return state.Fail(Utf8PatternError.InvalidEscape);
                    }

                    value = (char)hex;
                    return true;
                case 'u':
                    state.Position++;
                    if (!TakeHex(ref state, 4, out var unicode))
                    {
                        return state.Fail(Utf8PatternError.InvalidEscape);
                    }

                    value = (char)unicode;
                    return true;
                case '0':
                    // Octal: backslash-zero plus up to two more octal digits.
                    // A non-octal follower stays literal.
                    var octal = 0;
                    var octalDigits = 0;
                    while (octalDigits < 2 &&
                        state.Position + 1 < state.PatternLength &&
                        state.Pattern[state.Position + 1] >= '0' &&
                        state.Pattern[state.Position + 1] <= '7')
                    {
                        Utf8ConstructionScope.Checkpoint();
                        state.Position++;
                        octal = octal * 8 + (state.Pattern[state.Position] - '0');
                        octalDigits++;
                    }

                    value = (char)octal;
                    state.Position++;
                    return true;
                default:
                    // Other characters spell themselves; a word character
                    // without an escape meaning declines exactly like the
                    // BCL oracle (UnrecognizedEscape).
                    var end = state.Position;
                    var scalar = state.Pattern.ReadScalar(ref end);
                    // Text surrogate halves are not word characters. A native
                    // supplementary scalar keeps that same spelling behavior.
                    if (scalar <= 0xffff && IsWordChar((char)scalar) && ((state.Options & RegexOptions.ECMAScript) == 0 ||
                        escaped is 'p' or 'P' ||
                        escaped == 'k' && (state.Position + 1 >= state.PatternLength || state.Pattern[state.Position + 1] is not ('<' or '\''))))
                    {
                        return state.Fail(Utf8PatternError.InvalidEscape);
                    }

                    value = scalar;
                    state.Position = end;
                    return true;
            }
        }

        static Utf8TreeNode? TryTakeEscapedAtom(ref ParserState state, char head)
        {
            Utf8TreeNodeKind kind;
            switch (head)
            {
                case 'b':
                    kind = (state.Options & RegexOptions.ECMAScript) != 0 ? Utf8TreeNodeKind.ECMABoundary : Utf8TreeNodeKind.Boundary;
                    break;
                case 'B':
                    kind = (state.Options & RegexOptions.ECMAScript) != 0 ? Utf8TreeNodeKind.NonECMABoundary : Utf8TreeNodeKind.NonBoundary;
                    break;
                case 'A':
                    kind = Utf8TreeNodeKind.Beginning;
                    break;
                case 'G':
                    kind = Utf8TreeNodeKind.Start;
                    break;
                case 'Z':
                    kind = Utf8TreeNodeKind.EndZ;
                    break;
                case 'z':
                    kind = Utf8TreeNodeKind.End;
                    break;
                case 'd' or 'D' or 's' or 'S' or 'w' or 'W' or 'p' or 'P':
                    return TryTakeShorthandAtom(ref state, head);
                default:
                    return null;
            }

            var anchor = Utf8TreeNode.Create(kind, state.Options);
            state.Position += 2;
            return anchor;
        }

        static bool ParseClass(ref ParserState state, ref (int Start, int Length, Utf8ScalarClass Class) previous,
            out Utf8TreeNode? node)
        {
            // Short ASCII ranges and one fixed Unicode shorthand can publish
            // their class data without mutable segment or category buffers.
            if ((state.Options & RegexOptions.IgnoreCase) == 0)
            {
                var start = state.Position + 1;
                var negated = start < state.PatternLength && state.Pattern[start] == '^';
                if (negated) start++;
                var end = start;
                if (TryReadPlainAsciiInterval(state.Pattern, start, out var firstLow, out var firstEnd))
                    end += 3;
                Utf8ScalarClass? definition;
                if (firstEnd != 0 && state.Pattern[end] == ']')
                {
                    definition = CreatePlainAsciiClass(negated, firstLow, firstEnd);
                }
                else if (previous.Length != 0 && (state.Options & RegexOptions.ECMAScript) == 0 &&
                    HasSameSpelling(state.Pattern, previous.Start, state.Position, previous.Length))
                {
                    definition = previous.Class;
                    end = state.Position + previous.Length - 1;
                }
                else
                {
                    definition = TryReadShortAsciiClass(state.Pattern, state.Options, firstLow, firstEnd, negated, ref end);
                    // This parser owns the spelling and the immutable payload.
                    // The general class grammar and checkpointed parsing retain
                    // their original allocation and interruption order.
                    if (definition is { Data: [_, > 0, > 0, ..] } mixed && !state.Storage.Budget.HasActiveCheckpoint)
                        previous = (state.Position, end + 1 - state.Position, mixed);
                }
                if (definition is { } parsed)
                {
                    node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, state.Options, parsed);
                    state.Position = end + 1;
                    return true;
                }
            }
            node = null;
            using var data = Utf8ConstructionBuffer<int>.Create(Utf8ConstructionScope.CurrentBudget);
            var remainingClosers = 0;
            // Subtraction is a single nested chain. Each segment is emitted
            // before its child, then all pending parent closers are consumed.
            // Class depth uses no recursive parser frames or group-depth cap.
            // .NET 10's recursive class scanner can overflow a worker stack
            // on these valid patterns; owned parsing retains their semantics.
            while (true)
            {
                Utf8ConstructionScope.Checkpoint();
                if (!ParseClassSegment(ref state, data, out var subtracted)) return false;
                if (!subtracted) break;
                remainingClosers++;
            }
            while (remainingClosers > 0)
            {
                Utf8ConstructionScope.Checkpoint();
                if (state.AtEnd || state.Pattern[state.Position] != ']')
                    return state.Fail(state.AtEnd ? Utf8PatternError.UnclosedClass : Utf8PatternError.InvalidSyntax);
                state.Position++;
                remainingClosers--;
            }

            // A negated complete scalar range is empty, including when followed
            // by subtraction. Keep parsing all segments before discarding them.
            if (data.Count >= 5 && data[0] == 1 && data[1] == 2 && data[2] == 0 &&
                data[3] == 0 && data[4] == 0x110000)
            {
                node = Utf8TreeNode.Create(Utf8TreeNodeKind.Nothing, state.Options & ~RegexOptions.IgnoreCase);
                return true;
            }
            node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, state.Options & ~RegexOptions.IgnoreCase, Utf8ScalarClass.Create(data));
            node.MatchCaseInsensitive = (state.Options & RegexOptions.IgnoreCase) != 0;
            return true;

            static bool HasSameSpelling(Utf8ConstructionPattern pattern, int prior, int current, int length) =>
                length <= pattern.Length - current && (pattern.IsUtf8
                    ? pattern.Utf8.Slice(prior, length).SequenceEqual(pattern.Utf8.Slice(current, length))
                    : pattern.Text.AsSpan(prior, length).SequenceEqual(pattern.Text.AsSpan(current, length)));

        }

        static bool ParseClassSegment(ref ParserState state, Utf8ConstructionBuffer<int> data, out bool subtracted)
        {
            subtracted = false;
            state.Position++;
            if (state.AtEnd)
            {
                return state.Fail(Utf8PatternError.UnclosedClass);
            }
            var negated = false;
            if (state.Pattern[state.Position] == '^')
            {
                negated = true;
                state.Position++;
                if (state.AtEnd)
                {
                    return state.Fail(Utf8PatternError.UnclosedClass);
                }
            }
            using var ranges = Utf8ConstructionBuffer<(int Low, int High)>.Create(Utf8ConstructionScope.CurrentBudget);
            using var categories = Utf8ConstructionBuffer<int>.Create(Utf8ConstructionScope.CurrentBudget);
            var pending = 0;
            var hasPending = false;
            var pendingCanStartRange = false;
            var pendingAdded = false;
            var first = true;
            while (true)
            {
                Utf8ConstructionScope.Checkpoint();
                if (state.AtEnd)
                {
                    return state.Fail(Utf8PatternError.UnclosedClass);
                }
                var character = state.Pattern[state.Position];
                if (character == ']' && !first)
                {
                    state.Position++;
                    break;
                }
                if (character == '-')
                {
                    if (hasPending &&
                        pendingCanStartRange &&
                        state.Position + 1 < state.PatternLength &&
                        state.Pattern[state.Position + 1] != ']' &&
                        state.Pattern[state.Position + 1] != '[')
                    {
                        if (ShorthandRangeEndAhead(ref state))
                        {
                            return false;
                        }


                        if (!TryTakeRangeEnd(ref state, pending, ranges))
                        {
                            return false;
                        }

                        hasPending = false;
                        pendingAdded = false;
                        first = false;
                        continue;
                    }

                    if (state.Position + 1 < state.PatternLength &&
                        state.Pattern[state.Position + 1] == '[' &&
                        (hasPending || categories.Count != 0 || ranges.Count != 0))
                    {
                        if (hasPending && !pendingAdded)
                            ranges.Add((pending, pending + 1));

                        AppendSegment(data, negated, ranges, categories, (state.Options & RegexOptions.IgnoreCase) != 0, state.CaseBehavior);
                        subtracted = true;
                        state.Position++;
                        return true;
                    }

                    if (!hasPending &&
                        state.Position + 1 < state.PatternLength &&
                        state.Pattern[state.Position + 1] == '-' &&
                        IsRangeEndAhead(state, 2))
                    {
                        pending = '-';
                        hasPending = true;
                        pendingCanStartRange = true;
                        pendingAdded = false;
                        state.Position++;
                        first = false;
                        continue;
                    }
                    if (hasPending && !pendingAdded)
                        ranges.Add((pending, pending + 1));

                    ranges.Add(('-', '-' + 1));
                    pending = '-';
                    hasPending = true;
                    pendingCanStartRange = true;
                    pendingAdded = true;
                    state.Position++;
                    first = false;
                    continue;
                }
                if (character == '\\' && TryTakeShorthandMembers(ref state, ranges, categories))
                {
                    hasPending = false;
                    pendingCanStartRange = false;
                    pendingAdded = false;
                    first = false;
                    continue;
                }
                if (!TryReadClassScalar(ref state, out var atom, out pendingCanStartRange)) return false;
                if (state.Position < state.PatternLength &&
                    state.Pattern[state.Position] == '-' &&
                    IsRangeEndAhead(state, 1))
                {
                    pending = atom;
                    hasPending = true;
                    pendingAdded = false;
                }
                else
                {
                    ranges.Add((atom, atom + 1));
                    pending = atom;
                    hasPending = true;
                    pendingAdded = true;
                }
                first = false;
            }
            AppendSegment(data, negated, ranges, categories, (state.Options & RegexOptions.IgnoreCase) != 0, state.CaseBehavior);
            return true;
        }

        static void AppendSegment(Utf8ConstructionBuffer<int> data, bool negated,
            Utf8ConstructionBuffer<(int Low, int High)> ranges, Utf8ConstructionBuffer<int> categories,
            bool fold, Utf8ScalarCaseBehavior behavior)
        {
            var owner = Utf8ConstructionScope.CurrentBudget;
            // These unions cover every scalar under any case fold. Recognize
            // them before enumerating folded ranges or allocating merge buffers.
            if ((categories.Count == 2 && categories[0] != 0 && categories[0] == -categories[1]) ||
                (ranges.Count == 1 && ranges[0] == (0, 0x110000)))
            {
                data.Add(negated ? 1 : 0); data.Add(2); data.Add(0);
                data.Add(0); data.Add(0x110000);
                return;
            }
            // Fold, sort and compact the same pairs collected by the parser.
            if (fold)
            {
                var count = ranges.Count;
                for (var index = 0; index < count; index++)
                {
                    Utf8ConstructionScope.Checkpoint();
                    var range = ranges[index];
                    for (var value = range.Low; value < range.High; value++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        if (value < 0x10000)
                        {
                            foreach (var equivalent in Utf8SliceCaseEquivalences.GetEquivalents((char)value, behavior))
                            {
                                Utf8ConstructionScope.Checkpoint();
                                if (equivalent < range.Low || equivalent >= range.High)
                                    ranges.Add((equivalent, equivalent + 1));
                            }
                        }
                        else
                        {
                            var lower = Utf8SupplementaryCase.Lower(value);
                            var upper = Utf8SupplementaryCase.Upper(value);
                            if (lower != value) ranges.Add((lower, lower + 1));
                            if (upper != value) ranges.Add((upper, upper + 1));
                        }
                    }
                }
            }
            ranges.Sort(static (left, right) => left.Low.CompareTo(right.Low));
            var mergedCount = 0;
            for (var index = 0; index < ranges.Count; index++)
            {
                owner.Checkpoint();
                var range = ranges[index];
                if (mergedCount != 0 && range.Low < ranges[mergedCount - 1].High)
                {
                    var previous = ranges[mergedCount - 1];
                    ranges[mergedCount - 1] = (previous.Low, Math.Max(previous.High, range.High));
                }
                else ranges[mergedCount++] = range;
            }

            var endpointCount = checked(mergedCount * 2);
            data.EnsureCapacity(checked(data.Count + 3 + endpointCount + categories.Count));
            data.Add(negated ? 1 : 0);
            data.Add(endpointCount);
            data.Add(categories.Count);
            AppendClassRangeEndpoints(data, ranges.Span[..mergedCount]);
            data.AddRange(categories.Span);
        }

        static bool ShorthandRangeEndAhead(ref ParserState state)
        {
            // state.Position is at '-'; true when a set or category escape
            // follows, which the provider rejects in upper-bound position.
            if (state.Position + 1 >= state.PatternLength || state.Pattern[state.Position + 1] != '\\')
            {
                return false;
            }

            var probe = state;
            probe.Position++;
            using var ranges = Utf8ConstructionBuffer<(int Low, int High)>.Create(Utf8ConstructionScope.CurrentBudget);
            using var categories = Utf8ConstructionBuffer<int>.Create(Utf8ConstructionScope.CurrentBudget);
            return TryTakeShorthandMembers(ref probe, ranges, categories);
        }


        static bool TryTakeRangeEnd(ref ParserState state, int start, Utf8ConstructionBuffer<(int Low, int High)> ranges)
        {
            if (!IsRangeEndAhead(state, 1)) return false;
            var probe = state;
            probe.Position++;
            if (!TryReadClassScalar(ref probe, out var end, out _)) return false;
            if (end < start)
            {
                return state.Fail(Utf8PatternError.ReversedRange, probe.Position);
            }
            ranges.Add((start, end + 1));
            state.Position = probe.Position;
            return true;
        }

        static bool IsRangeEndAhead(in ParserState state, int offset)
        {
            var index = state.Position + offset;
            if (index >= state.PatternLength || state.Pattern[index] is ']' or '[') return false;
            if (state.Pattern[index] != '\\') return true;
            // Only an escape needs a speculative decode. Keep its position
            // and any diagnostic separate from the active parser state.
            var probe = state;
            probe.Position = index;
            return TryReadClassScalar(ref probe, out _, out _);
        }

        static bool TryReadClassScalar(ref ParserState state, out int value, out bool canStartRange)
        {
            value = 0;
            canStartRange = true;
            if (state.AtEnd) return false;
            int first;
            if (state.Pattern[state.Position] == '\\')
            {
                if (!DecodeClassEscape(ref state, out first, out canStartRange)) return false;
            }
            else
            {
                first = state.Pattern.ReadScalar(ref state.Position);
                if (first == '[' && !state.AtEnd && state.Pattern[state.Position] is ':' or '.' or '=')
                    state.UsesLiteralClassBracketSyntax = true;
            }
            value = first;
            if (first is >= 0xd800 and <= 0xdbff && TryTakeLowSurrogate(ref state, out var second))
                value = char.ConvertToUtf32((char)first, second);
            return true;
        }

        static bool TryTakeClassOctal(ref ParserState state, out char value)
        {
            value = (char)0;
            if (state.Position + 1 >= state.PatternLength)
            {
                return false;
            }

            var head = state.Pattern[state.Position + 1];
            if (head < '1' || head > '9')
            {
                return false;
            }

            var length = 0;
            var number = 0;
            while (length < 3 &&
                ((state.Options & RegexOptions.ECMAScript) == 0 || number < 32) &&
                state.Position + 1 + length < state.PatternLength &&
                state.Pattern[state.Position + 1 + length] >= '0' &&
                state.Pattern[state.Position + 1 + length] <= '7')
            {
                Utf8ConstructionScope.Checkpoint();
                number = number * 8 + (state.Pattern[state.Position + 1 + length] - '0');
                length++;
            }

            if (length == 0)
            {
                return false;
            }

            value = (char)(number & 0xFF);
            state.Position += 1 + length;
            return true;
        }

        static bool DecodeClassEscape(ref ParserState state, out int value, out bool canStartRange)
        {
            canStartRange = false;
            // Octal decoding applies to both class members and range bounds.
            // Outside classes the same digits may resolve as capture references.
            if (TryTakeClassOctal(ref state, out var octal))
            {
                value = octal;
                canStartRange = true;
                return true;
            }
            // Escaped '-' stays literal. Other decoded scalars can start ranges.
            canStartRange = state.Position + 1 < state.PatternLength && state.Pattern[state.Position + 1] != '-';
            return DecodeEscape(ref state, out value, inClass: true);
        }

        static Utf8TreeNode CreateDotNode(RegexOptions options)
        {
            var definition = (options & RegexOptions.Singleline) != 0 ? Utf8ScalarClass.DotAll : Utf8ScalarClass.Dot;
            return Utf8TreeNode.Create(Utf8TreeNodeKind.Set, options & ~RegexOptions.IgnoreCase, definition);
        }

        static Utf8TreeNode? TryTakeShorthandAtom(ref ParserState state, char head)
        {
            var shorthand = Utf8ScalarClass.GetUnicodeShorthand(head);
            var ecmaShorthand = shorthand is not null && (state.Options & RegexOptions.ECMAScript) != 0;
            Utf8ScalarClass definition;
            if (shorthand is { } standard && !ecmaShorthand)
            {
                definition = standard;
                state.Position += 2;
            }
            else
            {
                var budget = Utf8ConstructionScope.CurrentBudget;
                using var ranges = Utf8ConstructionBuffer<(int Low, int High)>.Create(budget);
                using var categories = Utf8ConstructionBuffer<int>.Create(budget);
                if (!TryTakeShorthandMembers(ref state, ranges, categories)) return null;
                using var data = Utf8ConstructionBuffer<int>.Create(budget);
                var endpointCount = checked(ranges.Count * 2);
                data.EnsureCapacity(checked(3 + endpointCount + categories.Count));
                data.Add(0); data.Add(endpointCount); data.Add(categories.Count);
                budget.Checkpoint();
                AppendClassRangeEndpoints(data, ranges.Span);
                data.AddRange(categories.Span);
                definition = Utf8ScalarClass.Create(data);
            }
            var node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, state.Options & ~RegexOptions.IgnoreCase, definition);
            // Standalone ECMAScript shorthands keep their fixed scalar set;
            // bracketed unions receive lexical class expansion.
            node.MatchCaseInsensitive = !ecmaShorthand && (state.Options & RegexOptions.IgnoreCase) != 0;
            return node;
        }

        static bool TryTakeShorthandMembers(ref ParserState state,
            Utf8ConstructionBuffer<(int Low, int High)> ranges, Utf8ConstructionBuffer<int> categories)
        {
            // state.Position is at the backslash; nothing is consumed on failure.
            if (state.Position + 1 >= state.PatternLength)
            {
                return false;
            }

            var head = state.Pattern[state.Position + 1];
            if ((state.Options & RegexOptions.ECMAScript) != 0 && TryEcmaShorthand(head, ranges, categories))
            {
                state.Position += 2;
                return true;
            }

            if (Utf8ScalarClass.GetUnicodeShorthand(head) is { } shorthand)
            {
                // Bracket unions need only the predicate payload after the header.
                categories.AddRange(shorthand.Data[3..]);
                state.Position += 2;
                return true;
            }

            return head switch
            {
                'p' => TryTakeProperty(ref state, invert: false, ranges, categories),
                'P' => TryTakeProperty(ref state, invert: true, ranges, categories),
                _ => false,
            };
        }

        static bool TryEcmaShorthand(char head, Utf8ConstructionBuffer<(int Low, int High)> ranges,
            Utf8ConstructionBuffer<int> categories)
        {
            ReadOnlySpan<int> members = head switch
            {
                'd' or 'D' => ['0', ':'],
                's' or 'S' => ['\t', '\x0e', ' ', '!'],
                'w' or 'W' => ['0', ':', 'A', '[', '_', '`', 'a', '{', 0x0130, 0x0131],
                _ => [],
            };
            if (members.IsEmpty) return false;
            if (head is 'd' or 's' or 'w') AppendClassRangePairs(ranges, members);
            else AppendRangePredicate(categories, members, true);
            return true;
        }

        static void AppendRangePredicate(Utf8ConstructionBuffer<int> categories, ReadOnlySpan<int> ranges, bool negated)
        {
            categories.Add(Utf8ScalarClass.RangePredicateCode);
            categories.Add(negated ? 1 : 0);
            categories.Add(ranges.Length);
            categories.AddRange(ranges);
        }

        static void AppendClassRangePairs(Utf8ConstructionBuffer<(int Low, int High)> ranges, ReadOnlySpan<int> endpoints)
        {
            ranges.EnsureCapacity(checked(ranges.Count + endpoints.Length / 2));
            for (var index = 0; index < endpoints.Length; index += 2)
            {
                Utf8ConstructionScope.Checkpoint();
                ranges.Add((endpoints[index], endpoints[index + 1]));
            }
        }

        static void AppendClassRangeEndpoints(Utf8ConstructionBuffer<int> data, ReadOnlySpan<(int Low, int High)> ranges)
        {
            foreach (var range in ranges)
            {
                Utf8ConstructionScope.Checkpoint();
                data.Add(range.Low);
                data.Add(range.High);
            }
        }

        static bool TryTakeProperty(ref ParserState state, bool invert,
            Utf8ConstructionBuffer<(int Low, int High)> ranges, Utf8ConstructionBuffer<int> categories)
        {
            // state.Position is at the backslash of \p or \P.
            var open = state.Position + 2;
            if (open >= state.PatternLength || state.Pattern[open] != '{')
            {
                return state.Fail(Utf8PatternError.InvalidProperty);
            }

            // Charge only examined characters. Charging the remaining pattern
            // at every property made repeated short properties quadratic.
            var close = open + 1;
            while (close < state.PatternLength)
            {
                Utf8ConstructionScope.Checkpoint();
                if (state.Pattern[close] == '}') break;
                close++;
            }
            if (close == state.PatternLength)
            {
                return state.Fail(Utf8PatternError.InvalidProperty);
            }

            var name = state.Pattern.CopyText(open + 1, close - open - 1);
            if (!TryResolvePropertyMembers(name, invert, ranges, categories))
            {
                return state.Fail(Utf8PatternError.InvalidProperty);
            }

            state.Position = close + 1;
            return true;
        }

        static bool TryResolvePropertyMembers(string name, bool invert,
            Utf8ConstructionBuffer<(int Low, int High)> ranges, Utf8ConstructionBuffer<int> categories)
        {
            if (TryResolveSingleCategory(name, out var single))
            {
                var encoded = single + 1;
                categories.Add(invert ? -encoded : encoded);
                return true;
            }

            if (TryResolveCategoryGroup(name, out var members))
            {
                // Zero frames distinguish groups from a standalone -1 (not Lu).
                // Negative members inside the frame intersect their exclusions.
                categories.Add(0);
                foreach (var member in members)
                {
                    Utf8ConstructionScope.Checkpoint();
                    var encoded = member + 1;
                    categories.Add(invert ? -encoded : encoded);
                }

                categories.Add(0);
                return true;
            }

            if (Utf8SliceCategories.TryResolve(name, out _, out var blockRanges, out var isBlock) && isBlock)
            {
                if (invert) AppendRangePredicate(categories, blockRanges, true);
                else AppendClassRangePairs(ranges, blockRanges);
                return true;
            }

            return false;
        }

        static bool TryResolveSingleCategory(string name, out int category)
        {
            category = (int)(name switch
            {
                "Lu" => UnicodeCategory.UppercaseLetter,
                "Ll" => UnicodeCategory.LowercaseLetter,
                "Lt" => UnicodeCategory.TitlecaseLetter,
                "Lm" => UnicodeCategory.ModifierLetter,
                "Lo" => UnicodeCategory.OtherLetter,
                "Mn" => UnicodeCategory.NonSpacingMark,
                "Mc" => UnicodeCategory.SpacingCombiningMark,
                "Me" => UnicodeCategory.EnclosingMark,
                "Nd" => UnicodeCategory.DecimalDigitNumber,
                "Nl" => UnicodeCategory.LetterNumber,
                "No" => UnicodeCategory.OtherNumber,
                "Zs" => UnicodeCategory.SpaceSeparator,
                "Zl" => UnicodeCategory.LineSeparator,
                "Zp" => UnicodeCategory.ParagraphSeparator,
                "Cc" => UnicodeCategory.Control,
                "Cf" => UnicodeCategory.Format,
                "Cs" => UnicodeCategory.Surrogate,
                "Co" => UnicodeCategory.PrivateUse,
                "Cn" => UnicodeCategory.OtherNotAssigned,
                "Pc" => UnicodeCategory.ConnectorPunctuation,
                "Pd" => UnicodeCategory.DashPunctuation,
                "Ps" => UnicodeCategory.OpenPunctuation,
                "Pe" => UnicodeCategory.ClosePunctuation,
                "Pi" => UnicodeCategory.InitialQuotePunctuation,
                "Pf" => UnicodeCategory.FinalQuotePunctuation,
                "Po" => UnicodeCategory.OtherPunctuation,
                "Sm" => UnicodeCategory.MathSymbol,
                "Sc" => UnicodeCategory.CurrencySymbol,
                "Sk" => UnicodeCategory.ModifierSymbol,
                "So" => UnicodeCategory.OtherSymbol,
                _ => (UnicodeCategory)(-1),
            });
            return category >= 0;
        }

        static bool TryResolveCategoryGroup(string name, out ReadOnlySpan<int> members)
        {
            // Borrowed immutable category groups; integer predicates cover every scalar plane.
            switch (name)
            {
                case "L":
                    members = [(int)UnicodeCategory.LowercaseLetter, (int)UnicodeCategory.ModifierLetter, (int)UnicodeCategory.OtherLetter, (int)UnicodeCategory.TitlecaseLetter, (int)UnicodeCategory.UppercaseLetter];
                    return true;
                case "M":
                    members = [(int)UnicodeCategory.NonSpacingMark, (int)UnicodeCategory.SpacingCombiningMark, (int)UnicodeCategory.EnclosingMark];
                    return true;
                case "N":
                    members = [(int)UnicodeCategory.DecimalDigitNumber, (int)UnicodeCategory.LetterNumber, (int)UnicodeCategory.OtherNumber];
                    return true;
                case "Z":
                    members = [(int)UnicodeCategory.SpaceSeparator, (int)UnicodeCategory.LineSeparator, (int)UnicodeCategory.ParagraphSeparator];
                    return true;
                case "C":
                    members = [(int)UnicodeCategory.Control, (int)UnicodeCategory.Format, (int)UnicodeCategory.Surrogate, (int)UnicodeCategory.PrivateUse, (int)UnicodeCategory.OtherNotAssigned];
                    return true;
                case "P":
                    members = [(int)UnicodeCategory.ConnectorPunctuation, (int)UnicodeCategory.DashPunctuation, (int)UnicodeCategory.OpenPunctuation, (int)UnicodeCategory.ClosePunctuation, (int)UnicodeCategory.InitialQuotePunctuation, (int)UnicodeCategory.FinalQuotePunctuation, (int)UnicodeCategory.OtherPunctuation];
                    return true;
                case "S":
                    members = [(int)UnicodeCategory.MathSymbol, (int)UnicodeCategory.CurrencySymbol, (int)UnicodeCategory.ModifierSymbol, (int)UnicodeCategory.OtherSymbol];
                    return true;
                default:
                    members = [];
                    return false;
            }
        }

        static bool TryTakeNamedGroupHeader(ref ParserState state, ref OwnedParseFrame frame)
        {
            var openPosition = state.Position;
            var open = state.Pattern[state.Position];
            var close = open == '<' ? '>' : '\'';
            state.Position++;
            var contentStart = state.Position;
            while (!state.AtEnd && state.Pattern[state.Position] != close)
            {
                Utf8ConstructionScope.Checkpoint();
                state.Position++;
            }
            if (state.AtEnd) return false;
            var content = state.Pattern.CopyText(contentStart, state.Position - contentStart);
            state.Position++;
            var name = content;
            string? popName = null;
            Utf8ConstructionScope.Checkpoint();
            var separator = content.IndexOf('-');
            if (separator >= 0)
            {
                name = state.Storage.Budget.CopyText(content.AsSpan(0, separator));
                popName = state.Storage.Budget.CopyText(content.AsSpan(separator + 1));
                if (popName.Length == 0 || popName.Contains('-'))
                    return state.Fail(Utf8PatternError.InvalidCaptureName, contentStart);
            }
            else if (name.Length == 0)
                return state.Fail(Utf8PatternError.InvalidCaptureName, contentStart);

            frame.OpenPosition = openPosition;
            frame.Name = name;
            frame.GroupReference = popName;
            return true;
        }

        static bool FinishNamedGroup(ref ParserState state, in OwnedParseFrame frame, Utf8TreeNode group, string groupName)
        {
            if (frame.GroupReference is not null)
                state.AddBackrefFixup(new OwnedBackrefFixup(group, null, frame.OpenPosition, frame.GroupReference, true, false, null));

            if (groupName.Length == 0)
            {
                group.M = -1;
                group.N = -1;
                return true;
            }

            if (IsAllAsciiDigits(groupName) && TryParseGroupNumber(groupName, out var declared))
            {
                if (declared == 0) return state.Fail(Utf8PatternError.InvalidCaptureName, frame.OpenPosition + 1);

                group.Str = groupName;
                group.M = declared;
                group.N = -1;
                // A zero-padded spelling refers to a slot declared elsewhere.
                if (groupName.Length > 1 && groupName[0] == '0')
                    state.RequireSlot(declared);
                else
                    state.AddGroupDefinition(new OwnedGroupDefinition(node: group, name: groupName, declared: declared, isAuto: false, openPosition: frame.OpenPosition));
                return true;
            }

            // ASCII digit-start names must use the numeric form above.
            if (IsAsciiDigit(groupName[0]) || !IsValidGroupName(groupName))
                return state.Fail(Utf8PatternError.InvalidCaptureName, frame.OpenPosition + 1);

            group.Str = groupName;
            group.M = -1;
            group.N = -1;
            state.AddGroupDefinition(new OwnedGroupDefinition(node: group, name: groupName, declared: -1, isAuto: true, openPosition: frame.OpenPosition));
            return true;
        }

        static bool IsAllAsciiDigits(string value)
        {
            if (value.Length == 0)
            {
                return false;
            }

            foreach (var character in value)
            {
                Utf8ConstructionScope.Checkpoint();
                if (character < '0' || character > '9')
                {
                    return false;
                }
            }

            return true;
        }

        static bool IsAsciiDigit(char value)
        {
            return value >= '0' && value <= '9';
        }

        static bool IsValidGroupName(string value)
        {
            // Machine-probed BCL capture-name rule: every character is a
            // Unicode word character. ASCII-digit starts are canonical or
            // rejected above, so digits here only admit non-ASCII numerals
            // as name text.
            if (value.Length == 0)
            {
                return false;
            }

            foreach (var character in value)
            {
                Utf8ConstructionScope.Checkpoint();
                if (!IsWordChar(character))
                {
                    return false;
                }
            }

            return true;
        }

        static bool IsWordChar(char value)
        {
            // Machine-probed BCL word-character rule shared by capture names
            // and bare escapes: all letter kinds, decimal digits, connector
            // punctuation, nonspacing marks, and zero-width joiners.
            if (value == (char)0x200C || value == (char)0x200D)
            {
                return true;
            }

            switch (char.GetUnicodeCategory(value))
            {
                case UnicodeCategory.UppercaseLetter:
                case UnicodeCategory.LowercaseLetter:
                case UnicodeCategory.TitlecaseLetter:
                case UnicodeCategory.ModifierLetter:
                case UnicodeCategory.OtherLetter:
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.DecimalDigitNumber:
                case UnicodeCategory.ConnectorPunctuation:
                    return true;
                default:
                    return false;
            }
        }

        static bool TryParseGroupNumber(string value, out int number)
        {
            number = 0;
            if (value.Length == 0)
            {
                return false;
            }

            var total = 0L;
            foreach (var character in value)
            {
                Utf8ConstructionScope.Checkpoint();
                if (character < '0' || character > '9')
                {
                    return false;
                }

                total = total * 10 + (character - '0');
                if (total > int.MaxValue)
                {
                    return false;
                }
            }

            number = (int)total;
            return true;
        }

        static string? ScanBackrefDigits(ref ParserState state, char first, out int knownSlot)
        {
            knownSlot = 0;
            var end = state.Position + 2;
            while (end < state.PatternLength && state.Pattern[end] >= '0' && state.Pattern[end] <= '9')
            {
                Utf8ConstructionScope.Checkpoint();
                end++;
            }

            // Unnamed slots already seen cannot disappear when the catalog
            // assigns named and explicit groups. ECMAScript still needs the
            // complete spelling and relative declaration positions.
            if (end == state.Position + 2 && first - '0' <= state.Groups &&
                (state.Options & RegexOptions.ECMAScript) == 0)
            {
                knownSlot = first - '0';
                state.Position = end;
                return null;
            }

            var digits = state.Pattern.CopyText(state.Position + 1, end - state.Position - 1);
            state.Position = end;
            return digits;
        }

        static string? TryScanNamedBackref(ref ParserState state)
        {
            if (state.Position + 2 >= state.PatternLength)
            {
                return null;
            }

            var open = state.Pattern[state.Position + 2];
            if (open != '<' && open != '\'')
            {
                return null;
            }
            var close = open == '<' ? '>' : '\'';
            Utf8ConstructionScope.Checkpoint();
            var end = state.Pattern.IndexOf(close, state.Position + 3);
            if (end < 0)
            {
                return null;
            }

            var name = state.Pattern.CopyText(state.Position + 3, end - state.Position - 3);
            // ECMAScript treats an invalid delimited reference spelling as
            // escaped 'k' followed by ordinary pattern text. Valid but
            // undefined references still fail during capture resolution.
            if (!IsValidGroupName(name) || IsAsciiDigit(name[0]) && !IsAllAsciiDigits(name)) return null;
            state.Position = end + 1;
            return name;
        }

        static bool IsNamedGroupAhead(in ParserState state)
        {
            // The position follows "(?". Angle and quote openers start
            // named, pop, or balance shapes, except lookbehind markers.
            if (state.AtEnd)
            {
                return false;
            }

            var opener = state.Pattern[state.Position];
            if (opener == '\'')
            {
                return true;
            }

            return opener == '<' && (state.Position + 1 >= state.PatternLength || (state.Pattern[state.Position + 1] != '=' && state.Pattern[state.Position + 1] != '!'));
        }

        static bool FinishNumbering(ref ParserState state, ref Utf8TreeNode root, out Utf8CaptureCatalog catalog)
        {
            var budget = Utf8ConstructionScope.CurrentBudget;
            var storage = state.Storage;
            var groupDefinitions = state.GroupDefinitions;
            var definitionCount = groupDefinitions?.Count ?? 0;
            var definitions = definitionCount == 0 ? [] : budget.AllocateArray<Utf8CaptureDefinition>(definitionCount, false);
            int[] definitionNumbers;
            try
            {
                if (groupDefinitions is not null)
                    for (var index = 0; index < definitionCount; index++)
                    {
                        budget.Checkpoint();
                        var definition = groupDefinitions[index];
                        definitions[index] = new Utf8CaptureDefinition(definition.Name, definition.Declared, definition.IsAuto, definition.OpenPosition);
                    }
                // Opening positions are used only by ECMAScript numeric references.
                if (definitionCount != 0 && (state.Options & RegexOptions.ECMAScript) != 0)
                    state.CapturePositions ??= Utf8ConstructionMap<int, int>.Create(budget, EqualityComparer<int>.Default);
                catalog = Utf8CaptureCatalog.Create(state.Groups, definitions, state.RequiredSlots is { Count: > 0 },
                    out definitionNumbers);
            }
            finally { if (definitionCount != 0) budget.ReleaseArray(definitions, false); }
            if (groupDefinitions is not null)
            {
                try
                {
                    for (var index = 0; index < definitionCount; index++)
                    {
                        budget.Checkpoint();
                        var definition = groupDefinitions[index];
                        var slot = definitionNumbers[index];
                        if (definition.IsAuto) definition.Node.M = slot;
                        state.RecordCapturePosition(slot, definition.OpenPosition);
                    }
                }
                finally { budget.ReleaseArray(definitionNumbers, false); }
            }
            if (state.RequiredSlots is { } requiredSlots)
                foreach (var required in requiredSlots.Span)
                {
                    budget.Checkpoint();
                    if (catalog.OrdinalFromNumber(required) < 0)
                        return state.Fail(Utf8PatternError.UndefinedCapture);
                }
            if (state.BackrefFixups is { } fixups)
                foreach (var fixup in fixups.Span)
                {
                    budget.Checkpoint();
                    if (!ResolveFixup(storage, fixup, catalog, state.CapturePositions, ref root, state.CaseBehavior, state.Pattern.IsUtf8))
                        return state.Fail(Utf8PatternError.UndefinedCapture, fixup.ReferencePosition);
                    if (fixup.Digits is not null && !fixup.IsConditional)
                    {
                        fixup.Node.ClearFixupParent();
                        fixup.Wrapper?.ClearFixupParent();
                    }
                }

            return true;
        }

        static bool ResolveFixup(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, Utf8CaptureCatalog catalog,
            Utf8ConstructionMap<int, int>? capturePositions, ref Utf8TreeNode root, Utf8ScalarCaseBehavior behavior, bool native)
        {
            if (fixup.Digits is not null && !fixup.IsConditional && !fixup.IsPop &&
                (fixup.Node.Options & RegexOptions.ECMAScript) != 0)
                return ResolveEcmaNumeric(storage, fixup, fixup.Digits, capturePositions,
                    catalog.GroupNumbers[^1] == int.MaxValue ? int.MaxValue : catalog.GroupNumbers[^1] + 1, ref root);
            if (fixup.Node.Kind == Utf8TreeNodeKind.Empty && (fixup.Digits is not null || fixup.Name is not null))
            {
                return ResolveEmptyFixup(storage, fixup, catalog, ref root, behavior);
            }

            if (fixup.IsPop)
            {
                var popName = fixup.Name;
                if (popName is null)
                {
                    return false;
                }

                if (IsAllAsciiDigits(popName))
                {
                    if (!TryParseGroupNumber(popName, out var popNumber) || catalog.OrdinalFromNumber(popNumber) < 0)
                    {
                        return false;
                    }

                    fixup.Node.N = popNumber;
                    return true;
                }

                var popSlot = catalog.GroupNumberFromName(popName);
                if (popSlot < 0)
                {
                    return false;
                }

                fixup.Node.N = popSlot;
                return true;
            }

            if (fixup.Name is not null)
            {
                var lookupName = fixup.Name;
                if (IsAllAsciiDigits(lookupName))
                {
                    if (!TryParseGroupNumber(lookupName, out var numericName) || catalog.OrdinalFromNumber(numericName) < 0) return false;
                    fixup.Node.M = numericName;
                    return true;
                }

                // Numeric reference syntax is handled separately above.
                var namedSlot = catalog.GroupNumberFromName(lookupName);
                if (namedSlot < 0)
                {
                    // Undefined conditional names are expression tests. Their
                    // implicit assertion follows the enclosing direction;
                    // explicit lookahead and lookbehind set their own direction.
                    if (!fixup.IsConditional)
                    {
                        return false;
                    }

                    var testOptions = fixup.Node.Options;
                    var literal = lookupName.Length == 1
                        ? Utf8TreeNode.Create(Utf8TreeNodeKind.One, testOptions, lookupName[0])
                        : native
                        ? Utf8TreeNode.CreateUtf8Literal(testOptions, storage.Budget.EncodeUtf8(lookupName.AsSpan()))
                        : Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, testOptions, lookupName);
                    var assertion = Utf8TreeNode.Create(Utf8TreeNodeKind.PositiveLookaround, testOptions);
                    assertion.Children = literal;
                    var branches = storage.Buffer<Utf8TreeNode>();
                    branches.Add(assertion);
                    for (var branch = 0; branch < fixup.Node.ChildCount; branch++) {
                        Utf8ConstructionScope.Checkpoint();
                        branches.Add(fixup.Node.Child(branch));
                    }
                    fixup.Node.Kind = Utf8TreeNodeKind.ExpressionConditional;
                    fixup.Node.Children = branches;

                    return true;
                }

                fixup.Node.M = namedSlot;
                return true;
            }

            if (fixup.Digits is not null &&
                int.TryParse(fixup.Digits, out var backref) &&
                backref >= 1 &&
                catalog.OrdinalFromNumber(backref) >= 0)
            {
                fixup.Node.M = backref;
                return true;
            }

            if (fixup.IsConditional)
            {
                // BCL serves (?(0)...)/(?(00)...) as never-matching tests while
                // undefined nonzero numbers fail construction.
                if (fixup.Digits is not null &&
                    int.TryParse(fixup.Digits, out var conditionalNumber) &&
                    conditionalNumber == 0)
                {
                    return true;
                }

                return false;
            }

            return ResolveOctalFallback(storage, fixup, ref root, behavior);
        }

        static bool ResolveEmptyFixup(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, Utf8CaptureCatalog catalog, ref Utf8TreeNode root, Utf8ScalarCaseBehavior behavior)
        {
            if (fixup.Name is not null)
            {
                // Pruned ({0}) references still fail construction when unbound,
                // exactly like the BCL oracle; conditional fixups never reach
                // this path (their nodes are BackreferenceConditional).
                var lookupName = fixup.Name;
                if (IsAllAsciiDigits(lookupName))
                {
                    if (!TryParseGroupNumber(lookupName, out var numericName) || catalog.OrdinalFromNumber(numericName) < 0) return false;
                    fixup.Node.M = numericName;
                    return true;
                }

                if (catalog.GroupNumberFromName(lookupName) < 0)
                {
                    return false;
                }

                return true;
            }

            if (fixup.Digits is not null &&
                int.TryParse(fixup.Digits, out var backref) &&
                backref >= 1 &&
                catalog.OrdinalFromNumber(backref) >= 0)
            {
                return true;
            }

            // Single non-zero digits never spell octal: an unbound one fails
            // construction exactly like the BCL oracle, even under {0}.
            // "0" alone is NUL and flows to the octal path below.
            if (fixup.Digits is not null && fixup.Digits.Length == 1 && fixup.Digits[0] >= '1' && fixup.Digits[0] <= '9')
            {
                return false;
            }

            if (fixup.Digits is null || fixup.Digits.Length < 2)
            {
                return true;
            }

            if (!Utf8NumericEscape.TryReadBareOctal(fixup.Digits, out var value, out var length))
            {
                return false;
            }

            if (length == fixup.Digits.Length)
            {
                StripEmptyOptions(ref root, fixup.Node);
                return true;
            }

            return ResolveOctalRest(storage, fixup, ref root, length, value, behavior);
        }

        static void StripEmptyOptions(ref Utf8TreeNode root, Utf8TreeNode node)
        {
            if ((node.Options & RegexOptions.IgnoreCase) != 0)
            {
                var stripped = Utf8TreeNode.Create(Utf8TreeNodeKind.Empty, node.Options & ~RegexOptions.IgnoreCase);
                ReplaceNodeInParent(ref root, node, stripped);
            }
        }

        static bool ResolveEcmaNumeric(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, string digits, Utf8ConstructionMap<int, int>? capturePositions, int captureScanLimit,
            ref Utf8TreeNode root)
        {
            var reference = -1;
            var consumed = 0;
            var number = 0;
            // Only preceding declarations bind, but .NET's ECMAScript grammar
            // consumes every candidate prefix through the capture-number ceiling,
            // even when it keeps an earlier binding. Its numeric scan also wraps
            // on overflow; preserve this interpreted lexical compatibility quirk.
            for (var index = 0; index < digits.Length; index++)
            {
                Utf8ConstructionScope.Checkpoint();
                number = unchecked(number * 10 + digits[index] - '0');
                if (number > captureScanLimit) break;
                consumed = index + 1;
                if (capturePositions is not null && capturePositions.TryGetValue(number, out var position) && position < fixup.ReferencePosition)
                {
                    reference = number;
                }
            }
            Utf8TreeNode prefix;
            if (reference >= 0)
            {
                prefix = Utf8TreeNode.Create(Utf8TreeNodeKind.Backreference, fixup.Node.Options);
                prefix.M = reference;
                prefix.N = -1;
            }
            else
            {
                consumed = 0;
                var value = 0;
                while (consumed < digits.Length && consumed < 3 && value < 32 && digits[consumed] is >= '0' and <= '7')
                {
                    Utf8ConstructionScope.Checkpoint();
                    value = value * 8 + digits[consumed] - '0';
                    consumed++;
                }
                if (consumed == 0) { consumed = 1; value = digits[0]; }
                prefix = Utf8TreeNode.Create(Utf8TreeNodeKind.One, fixup.Node.Options & ~RegexOptions.IgnoreCase, (char)value);
                prefix.MatchCaseInsensitive = fixup.Node.MatchCaseInsensitive;
            }
            if (consumed < digits.Length)
                return ResolveNumericRest(storage, fixup, ref root, consumed, prefix);
            if (fixup.Node.Kind == Utf8TreeNodeKind.Empty) return true;
            ReplaceNodeInParent(ref root, fixup.Node, prefix);
            return true;
        }

        static bool ResolveOctalFallback(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, ref Utf8TreeNode root, Utf8ScalarCaseBehavior behavior)
        {
            // Single non-zero digits never spell octal; longer runs without a
            // matching slot fall back to up to three octal digits with no rest.
            if (fixup.Digits is null || fixup.Digits.Length < 2)
            {
                return false;
            }

            if (!Utf8NumericEscape.TryReadBareOctal(fixup.Digits, out var value, out var length))
            {
                return false;
            }

            if (length != fixup.Digits.Length)
            {
                return ResolveOctalRest(storage, fixup, ref root, length, value, behavior);
            }

            if (fixup.Wrapper is null)
            {
                if (FoldedSet(fixup.Node.Options, (char)value, behavior) is { } octal)
                {
                    ReplaceNodeInParent(ref root, fixup.Node, octal);
                    return true;
                }

                if ((fixup.Node.Options & RegexOptions.IgnoreCase) != 0)
                {
                    var stripped = Utf8TreeNode.Create(Utf8TreeNodeKind.One, fixup.Node.Options & ~RegexOptions.IgnoreCase, (char)value);
                    stripped.MatchCaseInsensitive = true;
                    stripped.M = 0;
                    stripped.N = 0;
                    ReplaceNodeInParent(ref root, fixup.Node, stripped);
                    return true;
                }

                fixup.Node.Kind = Utf8TreeNodeKind.One;
                fixup.Node.Ch = (char)value;
                fixup.Node.M = 0;
                fixup.Node.N = 0;
                return true;
            }

            var wrapper = fixup.Wrapper;
            if (wrapper.ChildCount != 1 || !ReferenceEquals(wrapper.Child(0), fixup.Node))
            {
                return false;
            }

            if (FoldedSet(wrapper.Options, (char)value, behavior) is { } foldedLoop)
            {
                foldedLoop.Kind = wrapper.Kind == Utf8TreeNodeKind.Lazyloop
                    ? Utf8TreeNodeKind.Setlazy
                    : Utf8TreeNodeKind.Setloop;
                foldedLoop.M = wrapper.M;
                foldedLoop.N = wrapper.N;
                foldedLoop.IsUnboundedRepeat = wrapper.IsUnboundedRepeat;
                ReplaceNodeInParent(ref root, wrapper, foldedLoop);
                return true;
            }

            if ((wrapper.Options & RegexOptions.IgnoreCase) != 0)
            {
                var strippedWrapper = Utf8TreeNode.Create(wrapper.Kind == Utf8TreeNodeKind.Lazyloop
                        ? Utf8TreeNodeKind.Onelazy
                        : Utf8TreeNodeKind.Oneloop, wrapper.Options & ~RegexOptions.IgnoreCase, (char)value);
                strippedWrapper.MatchCaseInsensitive = true;
                strippedWrapper.M = wrapper.M;
                strippedWrapper.N = wrapper.N;
                strippedWrapper.IsUnboundedRepeat = wrapper.IsUnboundedRepeat;
                ReplaceNodeInParent(ref root, wrapper, strippedWrapper);
                return true;
            }

            wrapper.Kind = wrapper.Kind == Utf8TreeNodeKind.Lazyloop
                ? Utf8TreeNodeKind.Onelazy
                : Utf8TreeNodeKind.Oneloop;
            wrapper.Ch = (char)value;
            wrapper.Children = null;
            return true;
        }

        static bool ResolveOctalRest(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, ref Utf8TreeNode root, int prefixLength, int value, Utf8ScalarCaseBehavior behavior)
        {
            Utf8TreeNode morphedLeaf;
            if (FoldedSet(fixup.Node.Options, (char)value, behavior) is { } folded)
            {
                morphedLeaf = folded;
            }
            else
            {
                morphedLeaf = Utf8TreeNode.Create(Utf8TreeNodeKind.One, fixup.Node.Options & ~RegexOptions.IgnoreCase, (char)value);
                morphedLeaf.MatchCaseInsensitive = fixup.Node.MatchCaseInsensitive;
                morphedLeaf.M = 0;
                morphedLeaf.N = 0;
            }

            return ResolveNumericRest(storage, fixup, ref root, prefixLength, morphedLeaf);
        }

        static bool ResolveNumericRest(Utf8ConstructionSession storage, OwnedBackrefFixup fixup, ref Utf8TreeNode root,
            int prefixLength, Utf8TreeNode prefix)
        {
            var restText = fixup.Digits.AsSpan(prefixLength);
            var beforeAnchor = storage.Buffer<Utf8TreeNode>();
            beforeAnchor.Add(prefix);
            for (var i = 0; i + 1 < restText.Length; i++)
            {
                Utf8ConstructionScope.Checkpoint();
                beforeAnchor.Add(Utf8TreeNode.Create(Utf8TreeNodeKind.One, fixup.Node.Options & ~RegexOptions.IgnoreCase, restText[i]));
            }

            if (fixup.Wrapper is null)
            {
                // A discarded {0} removes only the final replayed digit,
                // retaining the octal prefix and every preceding literal digit.
                if (fixup.Node.Kind != Utf8TreeNodeKind.Empty)
                    beforeAnchor.Add(Utf8TreeNode.Create(Utf8TreeNodeKind.One, fixup.Node.Options & ~RegexOptions.IgnoreCase, restText[restText.Length - 1]));
                ReplaceNodeWithMany(storage, ref root, fixup.Node, beforeAnchor, null);
                return true;
            }

            var restWrapper = fixup.Wrapper;
            if (restWrapper.ChildCount != 1 || !ReferenceEquals(restWrapper.Child(0), fixup.Node))
            {
                return false;
            }

            var loopChar = restText[restText.Length - 1];
            var loopKind = restWrapper.Kind == Utf8TreeNodeKind.Lazyloop
                ? Utf8TreeNodeKind.Onelazy
                : Utf8TreeNodeKind.Oneloop;
            var loopOptions = (restWrapper.Options & RegexOptions.IgnoreCase) != 0
                ? restWrapper.Options & ~RegexOptions.IgnoreCase
                : restWrapper.Options;
            var loopBody = Utf8TreeNode.Create(loopKind, loopOptions, loopChar);
            loopBody.M = restWrapper.M;
            loopBody.N = restWrapper.N;
            loopBody.IsUnboundedRepeat = restWrapper.IsUnboundedRepeat;
            ReplaceNodeWithMany(storage, ref root, restWrapper, beforeAnchor, loopBody);
            return true;
        }

        static void ReplaceNodeWithMany(Utf8ConstructionSession storage, ref Utf8TreeNode root, Utf8TreeNode oldNode, Utf8ConstructionBuffer<Utf8TreeNode> fresh, Utf8TreeNode? trailing)
        {
            var parent = oldNode.FixupParent;
            var sequence = storage.Buffer<Utf8TreeNode>();
            sequence.AddRange(fresh.Span);
            if (trailing is not null)
            {
                sequence.Add(trailing);
            }

            if (parent is not null && parent.Kind != Utf8TreeNodeKind.Concatenate)
            {
                // A capture, alternation arm or loop owns one expression at this
                // position. Keep replayed digits together instead of inserting
                // them as extra children of that enclosing operation.
                var expression = sequence.Count == 1 ? sequence[0]
                    : Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, oldNode.Options);
                if (sequence.Count > 1)
                {
                    expression.Children = sequence;
                }
                ReplaceNodeInParent(ref root, oldNode, expression);
                return;
            }

            if (parent is null)
            {
                if (sequence.Count == 1)
                {
                    root = sequence[0];
                    return;
                }

                var top = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, oldNode.Options);
                top.Children = sequence;
                root = top;
                return;
            }

            if (parent.Children is Utf8ConstructionBuffer<Utf8TreeNode> siblings)
            {
                for (var i = 0; i < siblings.Count; i++)
                {
                    Utf8ConstructionScope.Checkpoint();
                    if (ReferenceEquals(siblings[i], oldNode))
                    {
                        siblings.RemoveAt(i);
                        siblings.InsertRange(i, sequence.Span);
                        return;
                    }
                }

                return;
            }

            var copied = storage.Buffer<Utf8TreeNode>();
            copied.AddRange(sequence.Span);
            parent.Children = copied;
        }

        static (Utf8TreeNode Root, Utf8RegexFeatures Features, (bool, bool) LiteralEligibility)
            FinalizeTree(Utf8ConstructionSession storage, Utf8TreeNode node, bool native,
            ref FinalizationFrames frames)
        {
            var budget = storage.Budget;
            var hasAbsoluteStart = false;
            var hasCaptureNodes = false;
            var hasUnboundedRepeat = false;
            var hasImpossibleAtom = false;
            var supportsFiniteLiteral = true;
            while (frames.Count > 0)
            {
                budget.Checkpoint();
                ref var frame = ref FinalizationFrames.Peek(ref frames);
                var current = frame.Node;
                // Published sequences can still contain subtrees that need
                // finalization. Only skip the traversal for terminal leaves.
                var settled = current is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8TreeNode[] terms } &&
                    terms is [{ Children: null }, { Children: null }] or
                        [{ Children: null }, { Children: null }, { Children: null }] or
                        [{ Children: null }, { Children: null }, { Children: null }, { Children: null }];
                if (!settled && frame.NextChild == 0 &&
                    (current is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8ConstructionBuffer<Utf8TreeNode> children } &&
                        IsSettledConcatenation(children.Span) ||
                    current.Kind == Utf8TreeNodeKind.Alternate && !budget.HasActiveCheckpoint &&
                        IsSettledLiteralAlternation(current.Children)))
                {
                    // Enter terminal depth before Observe can freeze the
                    // vector, keeping depth admission ahead of allocation.
                    budget.EnterDepth();
                    budget.LeaveDepth();
                    settled = true;
                }
                if (!settled && !IsDiscardedLoop(current) && frame.NextChild < current.ChildCount)
                {
                    var childIndex = frame.NextChild++;
                    var child = current.Child(childIndex);
                    if (child.Children is not null)
                    {
                        if (child is
                            {
                                Kind: Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround,
                                Children: Utf8TreeNode { Children: null } atom,
                            } &&
                            !budget.HasActiveCheckpoint && !IsDiscardedLoop(atom))
                        {
                            // This wrapper and its terminal need no rewrite.
                            // Observe each node at its original live depth.
                            budget.EnterDepth();
                            try
                            {
                                Observe(child);
                                budget.EnterDepth();
                                try { Observe(atom); }
                                finally { budget.LeaveDepth(); }
                            }
                            finally { budget.LeaveDepth(); }
                        }
                        else frames.Push(child);
                        continue;
                    }

                    // Visit and admit a terminal at its original depth, then
                    // release that depth before rewriting it.
                    budget.EnterDepth();
                    try { budget.Checkpoint(); }
                    finally { budget.LeaveDepth(); }
                    ReplaceMergedChild(current, childIndex, child, MergeNode(storage, child, native));
                    continue;
                }
                var merged = settled ? current : MergeNode(storage, current, native);
                var finalizedChildCount = merged.ChildCount;
                if (ReferenceEquals(merged, current) && finalizedChildCount != 0)
                {
                    budget.Checkpoint();
                    Observe(merged);
                    for (var index = 0; index < finalizedChildCount; index++)
                    {
                        budget.Checkpoint();
                        var child = merged.Child(index);
                        if (child.ChildCount != 0) continue;
                        // The parent can merge or discard its direct terminals.
                        // Observe only the surviving ones after its last rewrite.
                        budget.EnterDepth();
                        try { Observe(child); }
                        finally { budget.LeaveDepth(); }
                    }
                }
                else if (frames.Count == 1 && finalizedChildCount == 0)
                {
                    budget.Checkpoint();
                    Observe(merged);
                }
                frames.Pop();
                if (frames.Count == 0) node = merged;
                else
                {
                    ref var parent = ref FinalizationFrames.Peek(ref frames);
                    ReplaceMergedChild(parent.Node, parent.NextChild - 1, current, merged);
                }
            }
            return (node, new(hasAbsoluteStart, hasCaptureNodes, hasUnboundedRepeat),
                hasUnboundedRepeat ? default : (hasImpossibleAtom, supportsFiniteLiteral && !hasImpossibleAtom));

            void Observe(Utf8TreeNode final)
            {
                hasAbsoluteStart |= final.Kind is Utf8TreeNodeKind.Bol or Utf8TreeNodeKind.Beginning;
                hasCaptureNodes |= final.Kind == Utf8TreeNodeKind.Capture && final.M > 0;
                if (!hasUnboundedRepeat)
                {
                    hasUnboundedRepeat = final.IsUnboundedRepeat &&
                        final.Kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop or
                            Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy or
                            Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy;
                    // The native classifier rejects unbounded repeats. Scalar
                    // lowering still validates and emits each surviving atom.
                    if (!hasUnboundedRepeat && !hasImpossibleAtom)
                    {
                        hasImpossibleAtom = IsImpossibleLiteralAtom(final, budget, ref supportsFiniteLiteral);
                        if (supportsFiniteLiteral)
                            supportsFiniteLiteral = SupportsFiniteLiteralNode(final);
                    }
                }
                if (final.Children is Utf8ConstructionBuffer<Utf8TreeNode> children)
                    final.Children = storage.Take(children);
            }

            static void ReplaceMergedChild(Utf8TreeNode parent, int index, Utf8TreeNode child, Utf8TreeNode merged)
            {
                if (ReferenceEquals(child, merged)) return;
                SetChild(parent, index, merged);
            }

            static bool IsSettledConcatenation(ReadOnlySpan<Utf8TreeNode> children)
            {
                if (children.Length is < 4 or > 8) return false;
                var afterLiteral = false;
                foreach (var child in children)
                {
                    if (child.Children is not null || child.Kind == Utf8TreeNodeKind.Empty || IsDiscardedLoop(child))
                        return false;
                    var literal = IsMergeableLiteral(child);
                    if (afterLiteral && literal) return false;
                    afterLiteral = literal;
                }
                return true;
            }

            static bool IsSettledLiteralAlternation(object? children)
            {
                ReadOnlySpan<Utf8TreeNode> arms = children switch
                {
                    Utf8TreeNode[] published => published,
                    Utf8ConstructionBuffer<Utf8TreeNode> builder => builder.Span,
                    _ => default,
                };
                if (arms.Length is < 2 or > 8) return false;
                foreach (var arm in arms)
                    if (arm.Children is not null || arm.Kind is not (Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi))
                        return false;
                return true;
            }
        }

        static bool IsDiscardedLoop(Utf8TreeNode node) => node.M == 0 && node.N == 0 && node.Kind is
            Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop or Utf8TreeNodeKind.Oneloop or
            Utf8TreeNodeKind.Onelazy or Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy;

        static Utf8TreeNode MergeNode(Utf8ConstructionSession storage, Utf8TreeNode node, bool native)
        {
            if (IsDiscardedLoop(node))
            {
                return Utf8TreeNode.Create(Utf8TreeNodeKind.Empty, node.Options);
            }

            if (node.Kind == Utf8TreeNodeKind.Alternate) return node;

            if (node.Children is Utf8ConstructionBuffer<Utf8TreeNode> children)
            {
                if (node.Kind == Utf8TreeNodeKind.Concatenate && children.Count > 0)
                {
                    // Keep surviving children in order and clear the unused
                    // suffix once, even when the run contains many empties.
                    var kept = 0;
                    for (var read = 0; read < children.Count; read++)
                    {
                        Utf8ConstructionScope.Checkpoint();
                        var child = children[read];
                        if (child.Kind == Utf8TreeNodeKind.Empty) continue;
                        if (kept != read) children[kept] = child;
                        kept++;
                    }

                    if (kept != children.Count)
                    {
                        children.Truncate(kept);
                        if (kept == 0)
                        {
                            return Utf8TreeNode.Create(Utf8TreeNodeKind.Empty, node.Options);
                        }

                        if (kept == 1)
                        {
                            return children[0];
                        }
                    }
                }

                // Conditional branches stay unfused: the provider keeps yes/no as
                // parsed, so fusing them would invent Multi nodes it never builds.
                if (node.Kind is Utf8TreeNodeKind.BackreferenceConditional or Utf8TreeNodeKind.ExpressionConditional)
                {
                    return node;
                }

                // The parser owns these children exclusively. Compact into
                // their existing extent, copying only when a run shortens it.
                var write = 0;
                var start = 0;
                for (var read = 0; read < children.Count; read++)
                {
                    Utf8ConstructionScope.Checkpoint();
                    var child = children[read];
                    if (IsMergeableLiteral(child) && (start == read ||
                        child.Options == children[start].Options &&
                        child.MatchCaseInsensitive == children[start].MatchCaseInsensitive))
                        continue;

                    write = FlushMergePending(storage, children, start, read, write, native);
                    if (write != read) children[write] = child;
                    write++;
                    start = read + 1;
                }

                write = FlushMergePending(storage, children, start, children.Count, write, native);
                if (write == children.Count)
                {
                    return node;
                }

                children.Truncate(write);
                if (node.Kind != Utf8TreeNodeKind.Concatenate)
                {
                    return node;
                }

                return children.Count == 1 ? children[0] : node;
            }

            return node;
        }

        static bool IsMergeableLiteral(Utf8TreeNode node) => node.Kind == Utf8TreeNodeKind.One && node.Str is null ||
            node.Kind == Utf8TreeNodeKind.Multi && (node.HasLiteralText || node.LiteralUtf8 is not null);

        static int FlushMergePending(Utf8ConstructionSession storage, Utf8ConstructionBuffer<Utf8TreeNode> children,
            int start, int end, int write, bool native)
        {
            if (start == end)
            {
                return write;
            }

            if (end - start == 1)
            {
                if (write != start) children[write] = children[start];
                return write + 1;
            }

            using var run = new OwnedLiteralRun(storage.Budget, native);
            foreach (var literal in children.Span[start..end])
            {
                Utf8ConstructionScope.Checkpoint();
                if (literal.Kind == Utf8TreeNodeKind.One)
                {
                    run.Append(literal.Ch);
                }
                else
                {
                    if (literal.LiteralUtf8 is { } bytes) run.AppendUtf8(bytes);
                    else
                    {
                        Utf8ConstructionScope.Checkpoint();
                        if (native) run.Append(literal.Str!);
                        else run.AppendText(literal.LiteralText.Span);
                    }
                }
            }

            Utf8ConstructionScope.Checkpoint();
            var first = children[start];
            var merged = native ? Utf8TreeNode.CreateUtf8Literal(first.Options, run.ToUtf8(storage))
                : Utf8TreeNode.Create(Utf8TreeNodeKind.Multi, first.Options, run.ToText());
            merged.MatchCaseInsensitive = first.MatchCaseInsensitive;
            children[write] = merged;
            return write + 1;
        }
        static bool TryTakeLookaroundKind(in ParserState state, out Utf8TreeNodeKind kind, out bool isLookbehind)
        {
            kind = Utf8TreeNodeKind.Concatenate;
            isLookbehind = false;
            if (state.AtEnd)
            {
                return false;
            }

            var marker = state.Pattern[state.Position];
            if (marker == '=')
            {
                kind = Utf8TreeNodeKind.PositiveLookaround;
                return true;
            }

            if (marker == '!')
            {
                kind = Utf8TreeNodeKind.NegativeLookaround;
                return true;
            }

            if (marker == '>')
            {
                kind = Utf8TreeNodeKind.Atomic;
                return true;
            }

            if (marker == '<' && state.Position + 1 < state.PatternLength)
            {
                var direction = state.Pattern[state.Position + 1];
                if (direction == '=')
                {
                    kind = Utf8TreeNodeKind.PositiveLookaround;
                    isLookbehind = true;
                    return true;
                }

                if (direction == '!')
                {
                    kind = Utf8TreeNodeKind.NegativeLookaround;
                    isLookbehind = true;
                    return true;
                }
            }

            return false;
        }

        // A group or toggle is visited after any pending literal has been
        // flushed. The root option prelude ends at the first atom or arm.
        static bool IsLeadingRootPosition(in ParserState state, in OwnedParseFrame frame) =>
            frame.Depth == 0 && !state.HasPreviousRootArm && frame.FirstNode is null && frame.Nodes is null;

        static bool TryTakeToggle(ref ParserState state, bool isLeadingRootPosition)
        {
            var start = state.Position;
            state.Position += 2;
            ParseOptionCluster(ref state, out var on, out var off, out var nativeSpelling);

            if (state.AtEnd || state.Pattern[state.Position] != ')')
            {
                return false;
            }

            state.Position++;
            state.Options = (state.Options | on) & ~off;
            if (isLeadingRootPosition)
            {
                state.TreeSeen = (state.TreeSeen | on) & ~off;
                // Native analysis consumes adjacent lowercase option groups.
                // All valid spellings still update the parser's lexical options.
                if (start == state.LeadingGlobalOptions.Offset && nativeSpelling && (on | off) != RegexOptions.None)
                    state.LeadingGlobalOptions = (state.Position, state.Options);
            }

            return true;
        }

        static bool TryTakeOptionScope(ref ParserState state, out RegexOptions scoped, out RegexOptions scopeOn, out RegexOptions scopeOff)
        {
            scoped = state.Options;
            scopeOn = RegexOptions.None;
            scopeOff = RegexOptions.None;
            ParseOptionCluster(ref state, out scopeOn, out scopeOff, out _);
            if (state.AtEnd || state.Pattern[state.Position] != ':')
            {
                return false;
            }
            state.Position++;
            scoped = (state.Options | scopeOn) & ~scopeOff;

            return true;
        }
        static void ParseOptionCluster(ref ParserState state, out RegexOptions on, out RegexOptions off,
            out bool nativeSpelling)
        {
            on = RegexOptions.None;
            off = RegexOptions.None;
            nativeSpelling = true;
            var negate = false;
            while (!state.AtEnd)
            {
                Utf8ConstructionScope.Checkpoint();
                var character = state.Pattern[state.Position];
                if (character is '-' or '+') negate = character == '-';
                else if (IsScopeFlag(character))
                {
                    var flag = ScopeFlag(character);
                    if (negate) { off |= flag; on &= ~flag; }
                    else { on |= flag; off &= ~flag; }
                }
                else break;
                nativeSpelling &= character is '-' or >= 'a' and <= 'z';
                state.Position++;
            }
        }
        static bool IsIgnoredWhitespace(char character)
        {
            // .NET pattern whitespace is narrower than Unicode whitespace.
            // Vertical tab, NBSP and Unicode separators remain literal atoms.
            return character is ' ' or '\t' or '\n' or '\f' or '\r';
        }

        static void SkipPatternWhitespace(ref ParserState state)
        {
            if ((state.Options & RegexOptions.IgnorePatternWhitespace) == 0) return;
            while (!state.AtEnd)
            {
                Utf8ConstructionScope.Checkpoint();
                if (IsIgnoredWhitespace(state.Pattern[state.Position])) state.Position++;
                else if (state.Pattern[state.Position] == '#')
                {
                    while (!state.AtEnd && state.Pattern[state.Position] != '\n') {
                        Utf8ConstructionScope.Checkpoint();
                        state.Position++;
                    }
                }
                else break;
            }
        }

        static bool IsScopeFlag(char character) => character is 'i' or 'I' or 'm' or 'M' or 'n' or 'N' or 's' or 'S' or 'x' or 'X';

        static RegexOptions ScopeFlag(char character) => character switch
        {
            'i' or 'I' => RegexOptions.IgnoreCase,
            'm' or 'M' => RegexOptions.Multiline,
            'n' or 'N' => RegexOptions.ExplicitCapture,
            's' or 'S' => RegexOptions.Singleline,
            'x' or 'X' => RegexOptions.IgnorePatternWhitespace,
            _ => RegexOptions.None,
        };
        static bool IsCommentAhead(in ParserState state)
        {
            return state.Position + 2 < state.PatternLength &&
                state.Pattern[state.Position + 1] == '?' &&
                state.Pattern[state.Position + 2] == '#';
        }
        static bool SkipComment(ref ParserState state)
        {
            Utf8ConstructionScope.Checkpoint();
            var end = state.Pattern.IndexOf(')', state.Position + 3);
            if (end < 0)
            {
                return false;
            }
            state.Position = end + 1;
            return true;
        }
        static bool TakeHex(ref ParserState state, int count, out int value)
        {
            value = 0;
            for (var i = 0; i < count; i++)
            {
                Utf8ConstructionScope.Checkpoint();
                if (state.AtEnd)
                {
                    return false;
                }

                var digit = state.Pattern[state.Position];
                int nibble;
                if (digit >= '0' && digit <= '9')
                {
                    nibble = digit - '0';
                }
                else if (digit >= 'a' && digit <= 'f')
                {
                    nibble = digit - 'a' + 10;
                }
                else if (digit >= 'A' && digit <= 'F')
                {
                    nibble = digit - 'A' + 10;
                }
                else
                {
                    return false;
                }

                value = value * 16 + nibble;
                state.Position++;
            }

            return true;
        }

        static bool IsQuantifierStart(char character)
        {
            return character == '*' || character == '+' || character == '?' || character == '{';
        }

        static Utf8TreeNode One(RegexOptions options, char character)
        {
            return Utf8TreeNode.Create(kind: Utf8TreeNodeKind.One, options: options & ~RegexOptions.IgnoreCase,
                ch: character, str: null, m: 0, n: 0,
                children: null, matchCaseInsensitive: (options & RegexOptions.IgnoreCase) != 0);
        }

        static Utf8TreeNode Multi(RegexOptions options, string text)
        {
            return Utf8TreeNode.Create(kind: Utf8TreeNodeKind.Multi, options: options & ~RegexOptions.IgnoreCase,
                ch: '\0', str: text, m: 0, n: 0,
                children: null, matchCaseInsensitive: (options & RegexOptions.IgnoreCase) != 0);
        }

        static Utf8TreeNode? FoldedSet(RegexOptions options, char value, Utf8ScalarCaseBehavior behavior)
        {
            if ((options & RegexOptions.IgnoreCase) == 0 || Utf8ScalarClass.GetFoldedLiteral(value, behavior) is not { } scalarClass)
                return null;

            var node = Utf8TreeNode.Create(Utf8TreeNodeKind.Set, options & ~RegexOptions.IgnoreCase, scalarClass);
            node.MatchCaseInsensitive = true;
            return node;
        }

        static void ReplaceNodeInParent(ref Utf8TreeNode root, Utf8TreeNode oldNode, Utf8TreeNode fresh)
        {
            var parent = oldNode.FixupParent;
            if (parent is null)
            {
                root = fresh;
                return;
            }

            if (parent.Children is Utf8ConstructionBuffer<Utf8TreeNode> or Utf8TreeNode[])
            {
                for (var i = 0; i < parent.ChildCount; i++)
                {
                    Utf8ConstructionScope.Checkpoint();
                    if (ReferenceEquals(parent.Child(i), oldNode))
                    {
                        SetChild(parent, i, fresh);
                        return;
                    }
                }

                return;
            }

            parent.Children = fresh;
        }

        static void SetChild(Utf8TreeNode parent, int index, Utf8TreeNode child)
        {
            if (parent.Children is Utf8ConstructionBuffer<Utf8TreeNode> buffer) buffer[index] = child;
            else if (parent.Children is Utf8TreeNode[] children) children[index] = child;
            else parent.Children = child;
        }

        static Utf8TreeNode CreateComposite(Utf8TreeNodeKind kind, RegexOptions options,
            object children, ref ParserState state)
        {
            var node = Utf8TreeNode.Create(kind, options);
            node.Children = children;
            if (state.HasNumericFixups) AttachFixupParents(node, state.Storage.Budget);
            return node;
        }

        static void AttachFixupParents(Utf8TreeNode parent, Utf8ConstructionBudget budget)
        {
            for (var index = 0; index < parent.ChildCount; index++)
            {
                budget.Checkpoint();
                parent.Child(index).SetFixupParent(parent);
            }
        }

        static bool TryTakeConditional(ref OwnedParseContext context, ref OwnedParseFrame frame, out OwnedParseFrame child)
        {
            child = default;
            ref var state = ref context.State;
            var depth = frame.Depth;
            if (frame.Stage == 0)
            {
                frame.EntryOptions = state.Options;
                frame.SavedExpressionDepth = state.ExpressionBranchDepth;
                var testParen = state.Position++;
                if (!state.AtEnd && IsAsciiDigit(state.Pattern[state.Position]))
                {
                    var start = state.Position;
                    while (!state.AtEnd && IsAsciiDigit(state.Pattern[state.Position]))
                    {
                        Utf8ConstructionScope.Checkpoint();
                        state.Position++;
                    }
                    frame.GroupReference = state.Pattern.CopyText(start, state.Position - start);
                    if (!TryParseGroupNumber(frame.GroupReference, out _) || state.AtEnd || state.Pattern[state.Position] != ')')
                    {
                        state.Fail(Utf8PatternError.InvalidConditional);
                        context.Fail();
                        return false;
                    }
                    state.Position++;
                }
                else
                {
                    var start = state.Position;
                    if (!state.AtEnd && IsAsciiConditionNameStart(state.Pattern[state.Position]))
                        while (!state.AtEnd && IsAsciiConditionNameChar(state.Pattern[state.Position]))
                        {
                            Utf8ConstructionScope.Checkpoint();
                            state.Position++;
                        }
                    if (state.Position > start && !state.AtEnd && state.Pattern[state.Position] == ')')
                    {
                        frame.Name = state.Pattern.CopyText(start, state.Position - start);
                        state.Position++;
                    }
                    else
                    {
                        state.Position = start;
                        if (!state.AtEnd && state.Pattern[state.Position] == '?')
                        {
                            if (state.Position + 1 >= state.PatternLength)
                            {
                                state.Fail(Utf8PatternError.InvalidConditional);
                                context.Fail();
                                return false;
                            }
                            var marker = state.Pattern[state.Position + 1];
                            if (marker is '#' or '\'' || IsScopeFlag(marker) || marker is '-' or '+' ||
                                marker == '<' && state.Position + 2 < state.PatternLength && state.Pattern[state.Position + 2] is not '=' and not '!')
                            {
                                state.Fail(Utf8PatternError.InvalidConditional);
                                context.Fail();
                                return false;
                            }
                            state.Position = testParen;
                            frame.Stage = 1;
                            child = new(OwnedParseProduction.Group, depth + 1);
                        }
                        else
                        {
                            frame.Stage = 2;
                            child = new(OwnedParseProduction.Alternation, depth + 1);
                        }
                        return true;
                    }
                }
                frame.Stage = 3;
            }
            if (frame.Stage is 1 or 2)
            {
                var expression = context.Node;
                if (expression is null || frame.Stage == 2 && (state.AtEnd || state.Pattern[state.Position] != ')'))
                {
                    state.Fail(Utf8PatternError.InvalidConditional);
                    context.Fail();
                    return false;
                }
                if (frame.Stage == 2) state.Position++;
                if (frame.Stage == 2 || expression.Kind is not Utf8TreeNodeKind.PositiveLookaround and not Utf8TreeNodeKind.NegativeLookaround)
                {
                    var assertion = Utf8TreeNode.Create(Utf8TreeNodeKind.PositiveLookaround, frame.EntryOptions);
                    assertion.Children = expression;
                    if (state.HasNumericFixups) expression.SetFixupParent(assertion);
                    expression = assertion;
                }
                if (frame.Stage == 1) state.IgnoreNextUnnamedGroup = true;
                frame.FirstNode = expression;
                state.Options = frame.EntryOptions;
                state.ExpressionBranchDepth = depth + 1;
                frame.Stage = 3;
            }
            if (frame.Stage == 3)
            {
                frame.YesIsEmpty = !state.AtEnd && state.Pattern[state.Position] is '|' or ')';
                if (frame.YesIsEmpty)
                    frame.SecondNode = Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, frame.EntryOptions);
                else
                {
                    frame.Stage = 4;
                    child = new(OwnedParseProduction.Concatenation, depth + 1);
                    return true;
                }
                frame.Stage = 5;
            }
            if (frame.Stage == 4)
            {
                frame.SecondNode = context.Node;
                if (frame.SecondNode is null) { context.Fail(); return false; }
                frame.Stage = 5;
            }
            var yesBranch = frame.SecondNode;
            if (yesBranch is null) { context.Fail(); return false; }
            if (frame.Stage == 5)
            {
                if (!state.AtEnd && state.Pattern[state.Position] == '|')
                {
                    state.Position++;
                    if (!state.AtEnd && state.Pattern[state.Position] == ')')
                    {
                        frame.Nodes = state.Storage.Buffer<Utf8TreeNode>();
                        frame.Nodes.Add(yesBranch);
                        frame.Nodes.Add(Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, frame.EntryOptions));
                    }
                    else
                    {
                        frame.Stage = 6;
                        child = new(OwnedParseProduction.Concatenation, depth + 1);
                        return true;
                    }
                }
                else if (!state.AtEnd && state.Pattern[state.Position] == ')')
                {
                    frame.Nodes = state.Storage.Buffer<Utf8TreeNode>();
                    frame.Nodes.Add(yesBranch);
                    if (!frame.YesIsEmpty)
                        frame.Nodes.Add(Utf8TreeNode.Create(Utf8TreeNodeKind.Concatenate, frame.EntryOptions));
                }
                else
                {
                    state.Fail(Utf8PatternError.InvalidConditional);
                    context.Fail();
                    return false;
                }
            }
            if (frame.Stage == 6)
            {
                var no = context.Node;
                if (no is null) { context.Fail(); return false; }
                frame.Nodes = state.Storage.Buffer<Utf8TreeNode>();
                frame.Nodes.Add(yesBranch); frame.Nodes.Add(no);
            }
            if (state.AtEnd || state.Pattern[state.Position] != ')')
            {
                state.Fail(Utf8PatternError.InvalidConditional);
                context.Fail();
                return false;
            }
            state.Position++;
            state.Options = frame.EntryOptions;
            state.ExpressionBranchDepth = frame.SavedExpressionDepth;
            var branches = frame.Nodes ?? throw new InvalidOperationException("Missing conditional branches.");
            var condition = frame.FirstNode;
            if (condition is not null) branches.Insert(0, condition);
            var conditional = Utf8TreeNode.Create(condition is null
                ? Utf8TreeNodeKind.BackreferenceConditional : Utf8TreeNodeKind.ExpressionConditional, frame.EntryOptions);
            if (frame.Name is not null) { conditional.Str = frame.Name; conditional.N = 0; }
            else conditional.N = -1;
            conditional.M = -1;
            conditional.Children = branches;
            if (state.HasNumericFixups) AttachFixupParents(conditional, state.Storage.Budget);
            if (condition is null)
                state.AddBackrefFixup(new OwnedBackrefFixup(conditional, frame.GroupReference, 0, frame.Name, false, true, null));
            context.Complete(conditional);
            return false;
        }

        static bool IsAsciiConditionNameStart(char character)
        {
            return (character >= 'a' && character <= 'z') ||
                (character >= 'A' && character <= 'Z') ||
                character == '_';
        }

        static bool IsAsciiConditionNameChar(char character)
        {
            return IsAsciiConditionNameStart(character) || (character >= '0' && character <= '9');
        }

        static bool ParseGroup(ref OwnedParseContext context, ref OwnedParseFrame frame, out OwnedParseFrame child)
        {
            child = default;
            ref var state = ref context.State;
            var depth = frame.Depth;
            var openPosition = state.Position++;
            frame.Kind = Utf8TreeNodeKind.Capture;
            frame.SavedOptions = state.Options;
            if (!state.AtEnd && state.Pattern[state.Position] == '?')
            {
                state.Position++;
                if (IsNamedGroupAhead(state))
                {
                    if (!TryTakeNamedGroupHeader(ref state, ref frame))
                    {
                        context.Fail();
                        return false;
                    }
                }
                else if (TryTakeLookaroundKind(state, out var kind, out var behind))
                {
                    state.Position += behind ? 2 : 1;
                    frame.Kind = kind;
                    if (kind != Utf8TreeNodeKind.Atomic)
                        state.Options = behind ? state.Options | RegexOptions.RightToLeft : state.Options & ~RegexOptions.RightToLeft;
                }
                else if (!state.AtEnd && state.Pattern[state.Position] == '(')
                {
                    frame = new(OwnedParseProduction.Conditional, depth);
                    return TryTakeConditional(ref context, ref frame, out child);
                }
                else
                {
                    if (state.ExpressionBranchDepth == depth && !state.AtEnd &&
                        (IsScopeFlag(state.Pattern[state.Position]) || state.Pattern[state.Position] is '-' or '+'))
                    {
                        context.Fail();
                        return false;
                    }
                    if (!TryTakeOptionScope(ref state, out var scopedOptions, out var scopeOn, out var scopeOff))
                    {
                        context.Fail();
                        return false;
                    }
                    if (frame.IsLeadingRootGroup)
                    {
                        frame.Contribution = scopeOn & ~scopeOff;
                        state.TreeSeen = (state.TreeSeen | scopeOn) & ~scopeOff;
                        state.LeadingContribution = frame.Contribution;
                    }
                    state.Options = scopedOptions;
                    frame.Kind = Utf8TreeNodeKind.Group;
                }
            }
            else
            {
                if ((state.Options & RegexOptions.ExplicitCapture) != 0)
                {
                    state.IgnoreNextUnnamedGroup = false;
                    frame.Kind = Utf8TreeNodeKind.Group;
                }
                else
                {
                    state.Groups++;
                    state.RecordCapturePosition(state.Groups, openPosition);
                    if (state.IgnoreNextUnnamedGroup)
                    {
                        frame.Kind = Utf8TreeNodeKind.Group;
                        state.IgnoreNextUnnamedGroup = false;
                    }
                    else frame.Slot = ++state.ExecutionGroups;
                }
            }
            // The group metadata and the body's branch state fit in one
            // frame. Lexical depth still reflects the open group.
            frame.Production = OwnedParseProduction.Alternation;
            frame.Depth = depth + 1;
            frame.ClosesGroup = true;
            return ParseAlternation(ref context, ref frame, out child);
        }

        static void CompleteGroup(ref OwnedParseContext context, ref OwnedParseFrame frame, Utf8TreeNode? body)
        {
            ref var state = ref context.State;
            if (body is null || state.AtEnd || state.Pattern[state.Position] != ')')
            {
                if (state.AtEnd) state.Fail(Utf8PatternError.UnclosedGroup);
                context.Fail();
                return;
            }
            state.Position++;
            state.Options = frame.SavedOptions;
            var group = Utf8TreeNode.Create(frame.Kind, frame.EntryOptions);
            group.Children = body;
            if (state.HasNumericFixups) body.SetFixupParent(group);
            if (frame.Name is { } name)
            {
                if (!FinishNamedGroup(ref state, frame, group, name))
                {
                    context.Fail();
                    return;
                }
            }
            else if (frame.Kind == Utf8TreeNodeKind.Capture) { group.M = frame.Slot; group.N = -1; }
            if (frame.Contribution != RegexOptions.None) state.LeadingGroup = group;
            context.Complete(group);
        }

        static bool ParseQuantifier(ref ParserState state, ref Utf8TreeNode atom, out bool decayedBrace)
        {
            decayedBrace = false;
            SkipPatternWhitespace(ref state);
            if (state.AtEnd)
            {
                return true;
            }

            var character = state.Pattern[state.Position];
            int minimum;
            int maximum;
            var maximumInfinite = false;
            if (character == '*')
            {
                minimum = 0;
                maximum = Infinite;
                maximumInfinite = true;
                state.Position++;
            }
            else if (character == '+')
            {
                minimum = 1;
                maximum = Infinite;
                maximumInfinite = true;
                state.Position++;
            }
            else if (character == '?')
            {
                minimum = 0;
                maximum = 1;
                state.Position++;
            }
            else if (character == '{')
            {
                if (!ParseBrace(ref state, out minimum, out maximum, out maximumInfinite, out var braceDecayed))
                {
                    if (braceDecayed)
                    {
                        decayedBrace = true;
                        return true;
                    }

                    return false;
                }
            }
            else
            {
                return true;
            }

            SkipPatternWhitespace(ref state);
            var lazy = false;
            if (!state.AtEnd && state.Pattern[state.Position] == '?')
            {
                lazy = true;
                state.Position++;
            }

            atom = Quantify(atom, state.Options, minimum, maximum, lazy);
            if (minimum != 1 || maximum != 1)
                atom.IsUnboundedRepeat = maximumInfinite;
            return true;
        }

        // Parses a '{m}', '{m,}' or '{m,n}' quantifier tail with the position on '{'.
        // Returns true with minimum/maximum set and the position past '}' for a complete
        // valid shape. A brace that cannot complete (non-digit opener, unclosed digits,
        // closed garbage) decays to a literal: the position rewinds past '{' and
        // decayToLiteral is set, exactly like BCL. Only a complete invalid shape
        // (reversed bounds, numeric overflow) rejects.
        static bool ParseBrace(ref ParserState state, out int minimum, out int maximum, out bool maximumInfinite, out bool decayToLiteral)
        {
            var complete = ReadBrace(state.Pattern, ref state.Position, out minimum, out maximum, out maximumInfinite,
                out var invalid);
            decayToLiteral = !complete && !invalid;
            return invalid ? state.Fail(Utf8PatternError.InvalidQuantifier) : complete;
        }

        static Utf8TreeNode Quantify(Utf8TreeNode atom, RegexOptions siteOptions, int minimum, int maximum, bool lazy)
        {
            if (minimum == 1 && maximum == 1)
            {
                return atom;
            }

            if (maximum == 0)
            {
                return Utf8TreeNode.Create(Utf8TreeNodeKind.Empty, atom.Options);
            }

            if (atom.Kind is Utf8TreeNodeKind.One or Utf8TreeNodeKind.Set)
            {
                Utf8ConstructionScope.Checkpoint();
                // One and Set are still unpublished, with normalized site
                // options and their original scalar or class payload.
                System.Diagnostics.Debug.Assert(atom.Children is null &&
                    atom.Options == (siteOptions & ~RegexOptions.IgnoreCase));
                atom.Kind = atom.Kind == Utf8TreeNodeKind.One
                    ? (lazy ? Utf8TreeNodeKind.Onelazy : Utf8TreeNodeKind.Oneloop)
                    : (lazy ? Utf8TreeNodeKind.Setlazy : Utf8TreeNodeKind.Setloop);
                atom.M = minimum;
                atom.N = maximum;
                return atom;
            }

            // Loop wrappers carry the atom options, not the site options: a directly
            // wrapped scope marks the loop with its scoped options in the provider shape.
            // All other atoms carry entry options identical to the site options.
            var loop = Utf8TreeNode.Create(lazy ? Utf8TreeNodeKind.Lazyloop : Utf8TreeNodeKind.Loop, atom.Options, minimum, maximum);
            loop.Children = atom;
            return loop;
        }
    }

    private static bool IsImpossibleLiteralAtom(Utf8TreeNode node, Utf8ConstructionBudget budget, ref bool supportsFiniteLiteral)
    {
        if (node.Kind == Utf8TreeNodeKind.Nothing) return true;
        if (node.Kind is Utf8TreeNodeKind.One or Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy)
        {
            if (!char.IsAscii(node.Ch)) supportsFiniteLiteral = false;
            return char.IsSurrogate(node.Ch);
        }
        if (node.Kind != Utf8TreeNodeKind.Multi) return false;
        if (node.IsSourceAsciiLiteral) return false;
        if (!node.HasLiteralText)
        {
            if (supportsFiniteLiteral && node.LiteralUtf8 is { } bytes)
            {
                for (var index = 0; index < bytes.Length;)
                {
                    budget.Checkpoint();
                    var length = Math.Min(2048, bytes.Length - index);
                    if (!Ascii.IsValid(bytes.AsSpan(index, length)))
                    {
                        supportsFiniteLiteral = false;
                        break;
                    }
                    index += length;
                }
            }
            return false;
        }

        // ASCII needs no scalar decoding. After the first non-ASCII unit,
        // validate the remaining UTF-16 without repeating the prefix scan.
        var text = node.LiteralText.Span;
        for (var offset = 0; offset < text.Length;)
        {
            budget.Checkpoint();
            var chunk = text.Slice(offset, Math.Min(2048, text.Length - offset));
            if (Ascii.IsValid(chunk))
            {
                offset += chunk.Length;
                continue;
            }

            supportsFiniteLiteral = false;
            var first = chunk.IndexOfAnyInRange('\u0080', '\uffff');
            for (offset += first; offset < text.Length;)
            {
                if (Rune.DecodeFromUtf16(text[offset..], out _, out var width) != OperationStatus.Done)
                    return true;
                offset += width;
                budget.Checkpoint();
            }
        }
        return false;
    }

    private static bool SupportsFiniteLiteralNode(Utf8TreeNode node) => node.Kind switch
    {
        Utf8TreeNodeKind.Capture => node.N == -1 && node.ChildCount == 1,
        Utf8TreeNodeKind.Group => node.ChildCount == 1,
        Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate or
        Utf8TreeNodeKind.One or Utf8TreeNodeKind.Multi or Utf8TreeNodeKind.Empty => true,
        Utf8TreeNodeKind.Set => node.ScalarClass is { } scalarClass && scalarClass.Data.Length >= 3 &&
            scalarClass.Data.Length == 3L + scalarClass.Data[1] + scalarClass.Data[2],
        Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Setloop => node.M >= 0 && node.N >= node.M && node.N < int.MaxValue
            && (node.Kind == Utf8TreeNodeKind.Oneloop || Utf8FiniteLiteralLowerer.MayExpandSetLoop(node)),
        Utf8TreeNodeKind.Loop => node.ChildCount == 1 && node.M >= 0 && node.N >= node.M && node.N < int.MaxValue,
        _ => false,
    };

    // Finalization keeps the ordinary root and two nested compounds local.
    // Depth is admitted even when a frame needs no heap storage.
    private struct FinalizationFrames(Utf8ConstructionBudget budget)
    {
        private const int LocalCount = 3;
        private (Utf8TreeNode Node, int NextChild) _root;
        private (Utf8TreeNode Node, int NextChild) _body;
        private (Utf8TreeNode Node, int NextChild) _nested;
        private Utf8ConstructionFrames<(Utf8TreeNode Node, int NextChild)>? _spill;

        internal int Count { get; private set; }

        internal static ref (Utf8TreeNode Node, int NextChild) Peek(ref FinalizationFrames frames)
        {
            if (frames.Count == 1) return ref frames._root;
            if (frames.Count == 2) return ref frames._body;
            if (frames.Count == LocalCount) return ref frames._nested;
            return ref frames._spill.GetValueOrDefault().Peek();
        }

        internal void Push(Utf8TreeNode node)
        {
            if (Count < LocalCount)
            {
                budget.EnterDepth();
                if (Count == 0) _root = (node, 0);
                else if (Count == 1) _body = (node, 0);
                else _nested = (node, 0);
            }
            else if (_spill is { } spill)
            {
                // Retain the doubling boundaries of the total extent.
                var capacity = spill.Count == spill.Capacity
                    ? (int)Math.Min(2L * spill.Capacity + LocalCount, budget.AvailableArrayCapacity<(Utf8TreeNode, int)>())
                    : 0;
                spill.Push((node, 0), capacity);
            }
            else
                _spill = Utf8ConstructionFrames<(Utf8TreeNode Node, int NextChild)>.Create(budget, (node, 0), initialCapacity: 1);
            Count++;
        }

        internal void Pop()
        {
            if (Count > LocalCount) _spill.GetValueOrDefault().Pop();
            else
            {
                if (Count == 1) _root = default;
                else if (Count == 2) _body = default;
                else _nested = default;
                budget.LeaveDepth();
            }
            Count--;
        }

        internal void Dispose()
        {
            while (Count != 0) Pop();
            _spill?.Dispose();
        }
    }

    private enum OwnedParseProduction : byte { Alternation, Concatenation, Group, Conditional }

    // Each suspended production occupies admitted value-array capacity. Payload
    // references borrow separately admitted parser nodes/text/scratch buffers.
    // Owns mutable scratch. Materialized literals own their text or bytes.
    private readonly struct OwnedLiteralRun : IDisposable
    {
        private readonly Utf8ConstructionText _text;
        private readonly Utf8ConstructionBuffer<byte>? _utf8;

        internal OwnedLiteralRun(Utf8ConstructionBudget budget, bool native)
        {
            _text = native ? default : Utf8ConstructionText.Create();
            _utf8 = native ? Utf8ConstructionBuffer<byte>.Create(budget) : null;
        }
        internal bool IsUtf8 => _utf8 is not null;
        // The default run is empty and needs no scratch until it receives text.
        internal static OwnedLiteralRun ForAppend(ref OwnedLiteralRun run, in ParserState state)
        {
            if (!run._text.HasBuffer && run._utf8 is null)
                run = new(state.Storage.Budget, state.Pattern.IsUtf8);
            return run;
        }

        internal int Length => _utf8?.Count ?? _text.Length;
        internal char this[int index] => _text[index];
        internal void Clear() { if (_utf8 is not null) _utf8.Clear(); else _text.Clear(); }
        internal void Truncate(int length) => _text.Truncate(length);
        internal string ToText() => _text.ToText();
        internal string ToText(int start, int length) => _text.ToText(start, length);
        internal byte[] ToUtf8(Utf8ConstructionSession storage) => storage.Copy(_utf8!);
        internal void Append(char character)
        {
            if (_utf8 is null) _text.Append(character);
            else AppendScalar(character);
        }
        internal void AppendScalar(int scalar)
        {
            if (_utf8 is null) { _text.AppendScalar(scalar); return; }
            Span<byte> bytes = stackalloc byte[4];
            var count = new Rune(scalar).EncodeToUtf8(bytes);
            _utf8.AddRange(bytes[..count]);
        }
        internal void Append(string text)
        {
            if (_utf8 is null) { _text.Append(text); return; }
            for (var position = 0; position < text.Length;)
            {
                Utf8ConstructionScope.Checkpoint();
                if (Rune.DecodeFromUtf16(text.AsSpan(position), out var scalar, out var consumed) != OperationStatus.Done)
                    throw new InvalidOperationException("A resolved literal cannot contain unpaired surrogates.");
                AppendScalar(scalar.Value); position += consumed;
            }
        }
        internal void AppendText(ReadOnlySpan<char> text) => _text.Append(text);
        internal void AppendUtf8(ReadOnlySpan<byte> bytes) => _utf8!.AddRange(bytes);
        internal int TakeLastScalar()
        {
            if (Rune.DecodeLastFromUtf8(_utf8!.Span, out var scalar, out var consumed) != OperationStatus.Done)
                throw new InvalidOperationException("A resolved native literal must contain complete UTF-8 scalars.");
            _utf8.Truncate(_utf8.Count - consumed);
            return scalar.Value;
        }

        public void Dispose()
        {
            _text.Dispose();
            _utf8?.Dispose();
        }
    }

    private struct OwnedParseFrame(OwnedParseProduction production, int depth)
    {
        internal int Depth = depth;
        internal int OpenPosition, Slot, SavedExpressionDepth;
        internal RegexOptions EntryOptions, SavedOptions, Contribution;
        internal OwnedParseProduction Production = production;
        internal byte Stage;
        internal Utf8TreeNodeKind Kind;
        internal bool YesIsEmpty, ClosesGroup, IsLeadingRootGroup;
        // A frame has one production. Group names and the last two inline
        // concatenation children use the same slots to keep stack usage fixed.
        private object? _nameOrFifth, _referenceOrSixth;
        internal string? Name { readonly get => (string?)_nameOrFifth; set => _nameOrFifth = value; }
        internal string? GroupReference { readonly get => (string?)_referenceOrSixth; set => _referenceOrSixth = value; }
        internal Utf8TreeNode? FifthNode { readonly get => (Utf8TreeNode?)_nameOrFifth; set => _nameOrFifth = value; }
        internal Utf8TreeNode? SixthNode { readonly get => (Utf8TreeNode?)_referenceOrSixth; set => _referenceOrSixth = value; }
        // A concatenation holds six children before spilling to Nodes.
        // A conditional keeps its expression and yes branch in the first two slots.
        internal Utf8TreeNode? FirstNode, SecondNode, ThirdNode, FourthNode;
        internal Utf8ConstructionBuffer<Utf8TreeNode>? Nodes;
        internal readonly int ConcatenationCount => _referenceOrSixth is not null ? 6 : _nameOrFifth is not null ? 5 :
            FourthNode is not null ? 4 : ThirdNode is not null ? 3 :
            SecondNode is not null ? 2 : FirstNode is not null ? 1 : 0;
    }

    private ref struct OwnedParseContext
    {
        internal ParserState State;
        internal OwnedLiteralRun Run;
        internal (int Start, int Length, Utf8ScalarClass Class) PreviousShortClass;
        internal Utf8TreeNode? Node;
        internal bool Failed;
        internal bool CompactFoldedAlternation;

        internal void Complete(Utf8TreeNode? node) => Node = node;

        internal void Fail()
        {
            State.Fail(Utf8PatternError.InvalidSyntax);
            Node = null;
            Failed = true;
        }
    }

    private ref struct ParserState
    {
        private Utf8ConstructionSession _storage;
        public readonly Utf8ConstructionSession Storage => _storage;
        public Utf8ConstructionPattern Pattern;
        public int PatternLength { readonly get; private set; }
        public RegexOptions Options;
        public Utf8ScalarCaseBehavior CaseBehavior;
        public int Position;
        public int Groups;
        public int ExecutionGroups;
        public Utf8ConstructionMap<int, int>? CapturePositions;
        public bool IgnoreNextUnnamedGroup;
        public RegexOptions TreeSeen;
        public (int Offset, RegexOptions Options) LeadingGlobalOptions;
        public bool HasPreviousRootArm;
        public RegexOptions LeadingContribution;
        public Utf8TreeNode? LeadingGroup;
        public int ExpressionBranchDepth;
        public Utf8ConstructionBuffer<OwnedGroupDefinition>? GroupDefinitions;
        public Utf8ConstructionBuffer<OwnedBackrefFixup>? BackrefFixups;
        public bool HasNumericFixups;
        public Utf8ConstructionBuffer<int>? RequiredSlots;
        public bool UsesLiteralClassBracketSyntax;
        public bool UsesIgnoreCase;
        public Utf8PatternDiagnostic Failure;

        public bool Fail(Utf8PatternError error) => Fail(error, Position);

        public bool Fail(Utf8PatternError error, int offset)
        {
            if (Failure.Error == Utf8PatternError.None) Failure = new(error, offset);
            return false;
        }

        public void Initialize(Utf8ConstructionPattern pattern, RegexOptions options, Utf8ConstructionSession storage)
        {
            _storage = storage;
            Pattern = pattern;
            // Keep the source extent in the same units as Position. The grammar
            // checks it repeatedly regardless of the borrowed storage kind.
            PatternLength = pattern.Length;
            Options = options;
            CaseBehavior = (options & RegexOptions.CultureInvariant) != 0
                ? Utf8ScalarCaseBehavior.Invariant
                : Utf8SliceCaseEquivalences.GetBehavior(CultureInfo.CurrentCulture);
            LeadingGlobalOptions = (0, options);
            ExpressionBranchDepth = -1;
        }

        public void AddGroupDefinition(OwnedGroupDefinition definition) =>
            (GroupDefinitions ??= Utf8ConstructionBuffer<OwnedGroupDefinition>.Create(Utf8ConstructionScope.CurrentBudget)).Add(definition);

        public void AddBackrefFixup(OwnedBackrefFixup fixup)
        {
            if (fixup.Digits is not null && !fixup.IsConditional)
            {
                HasNumericFixups = true;
                fixup.Node.ExpectFixupParent();
                if (fixup.Wrapper is { } wrapper)
                {
                    wrapper.ExpectFixupParent();
                    fixup.Node.SetFixupParent(wrapper);
                }
            }
            (BackrefFixups ??= Utf8ConstructionBuffer<OwnedBackrefFixup>.Create(Storage.Budget)).Add(fixup);
        }

        public void RequireSlot(int slot) =>
            (RequiredSlots ??= Utf8ConstructionBuffer<int>.Create(Utf8ConstructionScope.CurrentBudget)).Add(slot);

        public void RecordCapturePosition(int slot, int position)
        {
            if ((Options & RegexOptions.ECMAScript) == 0) return;
            var positions = CapturePositions ??= Utf8ConstructionMap<int, int>.Create(
                Utf8ConstructionScope.CurrentBudget, EqualityComparer<int>.Default);
            if (!positions.TryGetValue(slot, out var previous) || position < previous)
                positions[slot] = position;
        }

        public readonly bool AtEnd => Position >= PatternLength;
    }

    // Transient declaration/fixup fields live in admitted value-array storage.
    // Nodes/text borrow the parser's separately admitted acquisitions.
    private readonly struct OwnedGroupDefinition(Utf8TreeNode node, string name, int declared, bool isAuto, int openPosition)
    {
        public readonly Utf8TreeNode Node = node;
        public readonly string Name = name;
        public readonly int Declared = declared;
        public readonly bool IsAuto = isAuto;
        public readonly int OpenPosition = openPosition;
    }

    private readonly struct OwnedBackrefFixup(Utf8TreeNode node, string? digits, int referencePosition,
        string? name, bool isPop, bool isConditional, Utf8TreeNode? wrapper)
    {
        public readonly Utf8TreeNode Node = node;
        public readonly string? Digits = digits;
        public readonly int ReferencePosition = referencePosition;
        public readonly string? Name = name;
        public readonly bool IsPop = isPop;
        public readonly bool IsConditional = isConditional;
        public readonly Utf8TreeNode? Wrapper = wrapper;
    }
}
