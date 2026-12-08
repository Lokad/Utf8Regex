using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Lokad.Utf8Regex.Internal;
using Lokad.Utf8Regex.Internal.FrontEnd;
using Lokad.Utf8Regex.Internal.Search;
using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Input;

namespace Lokad.Utf8Regex.Pcre2;

[Flags]
internal enum Pcre2CharacterOptions : byte
{
    None = 0,
    Caseless = 1,
    Multiline = 2,
    DotAll = 4,
    Extended = 8,
    ExtendedMore = 16,
    RestrictCaseless = 32,
}

internal static class Pcre2CharacterOptionsFactory
{
    // Apply one directive as a whole: one x clears inherited xx, two consecutive
    // x enable xx, and -x clears both. Previous directives never supply the
    // second x of a new directive.
    internal static Pcre2CharacterOptions ApplyExtendedOptions(Pcre2CharacterOptions options,
        bool enabledX, bool enabledMore, bool disabledX)
    {
        if (!enabledX && !disabledX) return options;
        options &= ~(Pcre2CharacterOptions.Extended | Pcre2CharacterOptions.ExtendedMore);
        if (!disabledX) options |= Pcre2CharacterOptions.Extended | (enabledMore ? Pcre2CharacterOptions.ExtendedMore : 0);
        return options;
    }

    internal static Pcre2CharacterOptions FromCompileOptions(Pcre2CompileOptions options)
    {
        var result = Pcre2CharacterOptions.None;
        result |= (options & Pcre2CompileOptions.Caseless) != 0 ? Pcre2CharacterOptions.Caseless : 0;
        result |= (options & Pcre2CompileOptions.Multiline) != 0 ? Pcre2CharacterOptions.Multiline : 0;
        result |= (options & Pcre2CompileOptions.DotAll) != 0 ? Pcre2CharacterOptions.DotAll : 0;
        result |= (options & Pcre2CompileOptions.Extended) != 0 ? Pcre2CharacterOptions.Extended : 0;
        result |= (options & Pcre2CompileOptions.ExtendedMore) != 0 ? Pcre2CharacterOptions.ExtendedMore : 0;
        return result;
    }
}

internal enum Pcre2CharacterTokenKind : byte
{
    Literal = 0,
    CharacterClass = 1,
    Any = 2,
    AnyNotNewline = 3,
    NewlineSequence = 4,
    BeginningOfLine = 5,
    EndOfLine = 6,
    BeginningOfSubject = 7,
    EndOfSubjectOrFinalNewline = 8,
    EndOfSubject = 9,
    FirstMatchingPosition = 10,
    WordBoundary = 11,
    NonWordBoundary = 12,
    ExtendedGraphemeCluster = 13,
    CodeUnit = 14,
}

internal readonly struct Pcre2CharacterToken
{
    internal Pcre2CharacterToken(
        Pcre2CharacterTokenKind kind,
        Rune literal,
        Pcre2CharacterClass characterClass,
        Pcre2CharacterOptions options)
    {
        Kind = kind;
        Literal = literal;
        CharacterClass = characterClass;
        Options = options;
    }

    internal Pcre2CharacterTokenKind Kind { get; }

    internal Rune Literal { get; }

    internal Pcre2CharacterClass CharacterClass { get; }

    internal Pcre2CharacterOptions Options { get; }

    internal static Pcre2CharacterToken Create(
        Pcre2CharacterTokenKind kind,
        Pcre2CharacterOptions options) =>
        new(kind, default, Pcre2CharacterClass.Empty, options);

    internal static Pcre2CharacterToken CreateLiteral(
        Rune literal,
        Pcre2CharacterOptions options) =>
        new(Pcre2CharacterTokenKind.Literal, literal, Pcre2CharacterClass.Empty, options);

    internal static Pcre2CharacterToken CreateClass(
        Pcre2CharacterClass characterClass,
        Pcre2CharacterOptions options) =>
        new(Pcre2CharacterTokenKind.CharacterClass, default, characterClass, options);
}

internal enum Pcre2CharacterClassTermKind : byte
{
    Range = 0,
    Digit = 1,
    Space = 2,
    Word = 3,
    HorizontalSpace = 4,
    VerticalSpace = 5,
    Property = 6,
    Posix = 7,
}

internal readonly record struct Pcre2ScalarRange(int Low, int High)
{
    internal bool Contains(int value) => value >= Low && value <= High;
}

internal readonly record struct Pcre2CharacterClassTerm(
    Pcre2CharacterClassTermKind Kind,
    Pcre2ScalarRange Range,
    string Name,
    bool Negated)
{
    internal static Pcre2CharacterClassTerm CreateRange(int low, int high) =>
        new(Pcre2CharacterClassTermKind.Range, new Pcre2ScalarRange(low, high), string.Empty, false);

    internal static Pcre2CharacterClassTerm CreatePredicate(Pcre2CharacterClassTermKind kind, bool negated) =>
        new(kind, default, string.Empty, negated);

    internal static Pcre2CharacterClassTerm CreateNamed(Pcre2CharacterClassTermKind kind, string name, bool negated) =>
        new(kind, default, name, negated);
}

internal sealed class Pcre2CharacterClass
{
    private PreparedByteSet? _asciiByteSet;

    internal static Pcre2CharacterClass Empty { get; } = new([], false, AsciiCharClass.Empty);

    internal Pcre2CharacterClass(
        Pcre2CharacterClassTerm[] terms,
        bool negated,
        AsciiCharClass asciiSet)
    {
        Terms = terms;
        Negated = negated;
        AsciiSet = asciiSet;
    }

    internal Pcre2CharacterClassTerm[] Terms { get; }

    internal bool Negated { get; }

    internal AsciiCharClass AsciiSet { get; }

    // ASCII membership comes from AsciiSet. Every other scalar in an eligible
    // class is classified solely by its general category.
    internal bool TryGetGeneralCategories(out uint categories)
    {
        categories = 0;
        if (Terms.Length > 16) return false;
        var hasProperty = false;
        foreach (var term in Terms)
        {
            uint termCategories;
            if (term.Kind == Pcre2CharacterClassTermKind.Property)
            {
                termCategories = Pcre2CharacterSemantics.GeneralCategoryMask(term.Name, caseless: false);
                if (termCategories == 0) return false;
                hasProperty = true;
            }
            else if (term.Kind == Pcre2CharacterClassTermKind.Range && term.Range.High < 128)
                termCategories = 0;
            else return false;

            categories |= term.Negated ? ~termCategories : termCategories;
        }

        categories = (Negated ? ~categories : categories) & Pcre2CharacterSemantics.AllGeneralCategories;
        return hasProperty;
    }

    internal PreparedByteSet? AsciiByteSet => _asciiByteSet;

    internal void PrepareAsciiByteSet()
    {
        if (_asciiByteSet is null && !AsciiSet.IsEmpty)
        {
            _asciiByteSet = PreparedByteSet.CreateOwned(AsciiSet.ActualLowMask, AsciiSet.ActualHighMask, 0, 0);
        }
    }

    internal bool Matches(Rune scalar, bool ucp, Pcre2CharacterOptions options)
    {
        if (scalar.IsAscii && (options & Pcre2CharacterOptions.Caseless) == 0)
        {
            return AsciiSet.Contains((byte)scalar.Value);
        }

        return MatchesSemantic(scalar, ucp, options);
    }

    internal bool MatchesSemantic(Rune scalar, bool ucp, Pcre2CharacterOptions options)
    {
        var matched = MatchesPositive(scalar, ucp, options);
        return Negated ? !matched : matched;
    }

    private bool MatchesPositive(Rune scalar, bool ucp, Pcre2CharacterOptions options)
    {
        var caseless = (options & Pcre2CharacterOptions.Caseless) != 0;
        foreach (var term in Terms)
        {
            var matched = term.Kind switch
            {
                Pcre2CharacterClassTermKind.Range => MatchesRange(term.Range, scalar, options),
                Pcre2CharacterClassTermKind.Digit => Pcre2CharacterSemantics.IsDigit(scalar, ucp),
                Pcre2CharacterClassTermKind.Space => Pcre2CharacterSemantics.IsSpace(scalar, ucp),
                Pcre2CharacterClassTermKind.Word => Pcre2CharacterSemantics.IsWord(scalar, ucp),
                Pcre2CharacterClassTermKind.HorizontalSpace => Pcre2CharacterSemantics.IsHorizontalSpace(scalar),
                Pcre2CharacterClassTermKind.VerticalSpace => Pcre2CharacterSemantics.IsVerticalSpace(scalar),
                Pcre2CharacterClassTermKind.Property => Pcre2CharacterSemantics.MatchesProperty(scalar, term.Name, caseless),
                Pcre2CharacterClassTermKind.Posix => Pcre2CharacterSemantics.MatchesPosix(scalar, term.Name, ucp, caseless),
                _ => false,
            };
            if (term.Negated ? !matched : matched)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRange(Pcre2ScalarRange range, Rune scalar, Pcre2CharacterOptions options)
    {
        if (range.Contains(scalar.Value))
        {
            return true;
        }

        if ((options & Pcre2CharacterOptions.Caseless) == 0)
        {
            return false;
        }

        if (scalar.IsBmp)
        {
            foreach (var equivalent in Pcre2CharacterSemantics.GetBmpCaseEquivalents((char)scalar.Value))
                if (((options & Pcre2CharacterOptions.RestrictCaseless) == 0 ||
                    (equivalent < 128) == scalar.IsAscii) && range.Contains(equivalent)) return true;
            return false;
        }

        return range.Contains(Utf8SupplementaryCase.Lower(scalar.Value)) ||
            range.Contains(Utf8SupplementaryCase.Upper(scalar.Value));
    }
}

internal static class Pcre2CharacterCompiler
{

    internal static bool TryCompileSingleToken(
        Pcre2CompileRequest request,
        int patternOffset,
        Pcre2CharacterOptions options,
        out Pcre2CharacterToken token,
        out int patternLength)
    {
        using var construction = Utf8ConstructionScope.Enter();
        construction.Budget.Checkpoint();
        using var parser = new Pcre2CharacterParser(request, patternOffset, options);
        if (!parser.TryParseOne(out token, out patternLength)) return false;
        construction.Complete();
        return true;
    }

    // Preserve the syntax fact even for zero repeats and unused definitions.
    // Native PCRE2 lowers a negated singleton to NOT rather than a class; it
    // does not set HASCRORLF there. Predicates such as \s do not set it either.
    internal static bool HasExplicitCrOrLf(Pcre2CharacterToken token)
    {
        Utf8ConstructionScope.Checkpoint();
        if (token.Kind == Pcre2CharacterTokenKind.Literal) return token.Literal.Value is '\r' or '\n';
        if (token.Kind != Pcre2CharacterTokenKind.CharacterClass || IsNegatedSingleton(token.CharacterClass)) return false;
        foreach (var term in token.CharacterClass.Terms)
        {
            Utf8ConstructionScope.Checkpoint();
            if (term.Kind == Pcre2CharacterClassTermKind.Range &&
                (term.Range.Low is '\r' or '\n' || term.Range.High is '\r' or '\n')) return true;
        }
        return false;
    }

    // A native leading-class bitmap can discover LF without ever attempting CR.
    // This is a progression fact, not a second managed candidate-search engine.
    internal static bool LeadingFilterRejectsCr(Pcre2CharacterToken token) => token.Kind switch
    {
        Pcre2CharacterTokenKind.Literal => token.Literal.Value != '\r',
        Pcre2CharacterTokenKind.CharacterClass => !IsNegatedSingleton(token.CharacterClass) &&
            !token.CharacterClass.AsciiSet.Contains((byte)'\r'),
        _ => false,
    };

    private static bool IsNegatedSingleton(Pcre2CharacterClass characterClass) =>
        characterClass.Negated && characterClass.Terms is
            [{ Kind: Pcre2CharacterClassTermKind.Range, Range: { Low: var low, High: var high } }] && low == high;
}

internal sealed class Pcre2CharacterParser : IDisposable
{
    private readonly Pcre2CompileRequest _request;
    private Utf8ConstructionPattern _pattern => _request.ConstructionPattern;
    private readonly Utf8ConstructionBudget _budget;
    private readonly Utf8ConstructionBuffer<Pcre2CharacterToken> _tokens;
    private int _nextCheckpoint;
    private int _offset;
    private Pcre2CharacterOptions _options;

    internal Pcre2CharacterParser(
        Pcre2CompileRequest request,
        int patternOffset,
        Pcre2CharacterOptions options)
    {
        _request = request;
        _budget = Utf8ConstructionScope.CurrentBudget;
        _tokens = new Utf8ConstructionBuffer<Pcre2CharacterToken>(_budget, instructions: true);
        _offset = patternOffset;
        _options = options;
    }

    internal bool TryParseOne(out Pcre2CharacterToken token, out int patternLength)
    {
        var start = _offset;
        if (_offset >= _pattern.Length)
        {
            token = default;
            patternLength = 0;
            return false;
        }

        var ch = _pattern[_offset];
        if (ch == '[')
        {
            if (!TryParseClass(out var characterClass))
            {
                token = default;
                patternLength = 0;
                return false;
            }

            token = Pcre2CharacterToken.CreateClass(characterClass, _options);
        }
        else if (ch == '\\')
        {
            if (!TryParseEscape(start) || _tokens.Count != 1)
            {
                token = default;
                patternLength = 0;
                return false;
            }

            token = _tokens[0];
        }
        else
        {
            _offset++;
            token = ch switch
            {
                '.' => Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.Any, _options),
                '^' => Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.BeginningOfLine, _options),
                '$' => Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.EndOfLine, _options),
                _ => CreateLiteralToken(start),
            };
        }

        patternLength = _offset - start;
        return true;

        Pcre2CharacterToken CreateLiteralToken(int literalStart)
        {
            _offset = literalStart;
            if (!TryReadPatternRune(out var literal, out var length))
            {
                return default;
            }

            return Pcre2CharacterToken.CreateLiteral(literal, _options);
        }
    }

    private bool TryParseEscape(int start)
    {
        _offset++;
        if (_offset >= _pattern.Length)
        {
            return false;
        }

        var escape = _pattern[_offset++];
        switch (escape)
        {
            case 'A':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.BeginningOfSubject, _options));
                return true;
            case 'Z':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.EndOfSubjectOrFinalNewline, _options));
                return true;
            case 'z':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.EndOfSubject, _options));
                return true;
            case 'G':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.FirstMatchingPosition, _options));
                return true;
            case 'b':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.WordBoundary, _options));
                return true;
            case 'B':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.NonWordBoundary, _options));
                return true;
            case 'R':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.NewlineSequence, _options));
                return true;
            case 'X':
                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.ExtendedGraphemeCluster, _options));
                return true;
            case 'C':
                if (_request.Settings.BackslashC != Pcre2BackslashCPolicy.Allow)
                {
                    return false;
                }

                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.CodeUnit, _options));
                return true;
            case 'N':
                if (_offset < _pattern.Length && _pattern[_offset] == '{')
                {
                    return TryParseNamedCodePoint();
                }

                Add(Pcre2CharacterToken.Create(Pcre2CharacterTokenKind.AnyNotNewline, _options));
                return true;
            case 'd':
            case 'D':
                AddClass(Pcre2CharacterClassTermKind.Digit, escape == 'D');
                return true;
            case 's':
            case 'S':
                AddClass(Pcre2CharacterClassTermKind.Space, escape == 'S');
                return true;
            case 'w':
            case 'W':
                AddClass(Pcre2CharacterClassTermKind.Word, escape == 'W');
                return true;
            case 'h':
            case 'H':
                AddClass(Pcre2CharacterClassTermKind.HorizontalSpace, escape == 'H');
                return true;
            case 'v':
            case 'V':
                AddClass(Pcre2CharacterClassTermKind.VerticalSpace, escape == 'V');
                return true;
            case 'p':
            case 'P':
                if (!TryReadPropertyName(out var property, out var propertyNegated))
                {
                    return false;
                }

                AddClass(Pcre2CharacterClassTerm.CreateNamed(
                    Pcre2CharacterClassTermKind.Property,
                    property,
                    (escape == 'P') != propertyNegated));
                return true;
            case 'Q':
                return TryParseQuotedLiterals(start);
            case 'a':
                AddLiteral(new Rune('\a'));
                return true;
            case 'e':
                AddLiteral(new Rune(0x1B));
                return true;
            case 'f':
                AddLiteral(new Rune('\f'));
                return true;
            case 'n':
                AddLiteral(new Rune('\n'));
                return true;
            case 'r':
                AddLiteral(new Rune('\r'));
                return true;
            case 't':
                AddLiteral(new Rune('\t'));
                return true;
            case 'c':
                if (_offset >= _pattern.Length)
                {
                    return false;
                }

                var control = _pattern[_offset++];
                if (control is < (char)32 or > (char)126)
                {
                    return false;
                }

                control = control is >= 'a' and <= 'z' ? (char)(control - 0x20) : control;
                AddLiteral(new Rune(control ^ 0x40));
                return true;
            case 'x':
                return TryParseHexEscape();
            case 'o':
                return TryParseBracedNumber(8);
            case '0':
                return TryParseZeroOctal();
            case 'E':
                return true;
            case '\\':
            case '.':
            case '^':
            case '$':
            case '[':
            case ']':
            case '(':
            case ')':
            case '{':
            case '}':
            case '*':
            case '+':
            case '?':
            case '|':
            case '-':
            case '#':
                AddLiteral(new Rune(escape));
                return true;
            default:
                // PCRE2 quotes non-alphanumeric scalars with a backslash. The
                // profile parser must establish that meaning before Core reuse.
                if (char.IsAsciiLetterOrDigit(escape)) return false;
                _offset--;
                if (!TryReadPatternRune(out var quoted, out _)) return false;
                AddLiteral(quoted);
                return true;
        }
    }

    private bool TryParseClass(out Pcre2CharacterClass characterClass)
    {
        _offset++;
        var quoted = false;
        SkipClassTrivia(ref _offset, ref quoted);
        var negated = !quoted && _offset < _pattern.Length && _pattern[_offset] == '^';
        if (negated)
        {
            _offset++;
        }

        using var terms = new Utf8ConstructionBuffer<Pcre2CharacterClassTerm>(_budget);
        var first = true;
        while (_offset < _pattern.Length)
        {
            Checkpoint(_offset);
            SkipClassTrivia(ref _offset, ref quoted);
            if (_offset == _pattern.Length) break;

            if (!quoted && _pattern[_offset] == ']' && !first)
            {
                _offset++;
                characterClass = CreateClass(terms, negated);
                return true;
            }

            first = false;
            if (!TryParseClassTerm(quoted, out var term, out var scalar))
            {
                characterClass = Pcre2CharacterClass.Empty;
                return false;
            }

            SkipClassTrivia(ref _offset, ref quoted);

            var rangeEndOffset = _offset + 1;
            var rangeEndQuoted = false;
            if (!quoted && _offset < _pattern.Length && _pattern[_offset] == '-')
                SkipClassTrivia(ref rangeEndOffset, ref rangeEndQuoted);

            if (!quoted && _offset < _pattern.Length - 1 &&
                _pattern[_offset] == '-' && rangeEndOffset < _pattern.Length &&
                (rangeEndQuoted || _pattern[rangeEndOffset] != ']'))
            {
                _offset = rangeEndOffset;
                quoted = rangeEndQuoted;
                if (!TryParseClassTerm(quoted, out _, out var high))
                {
                    characterClass = Pcre2CharacterClass.Empty;
                    return false;
                }

                if (scalar is not { } low || high is null)
                {
                    throw new Pcre2CompileException("Invalid range in character class.", Pcre2ErrorKind.ClassRangeOrder);
                }
                if (high.Value.Value < low.Value)
                {
                    throw new Pcre2CompileException("Range out of order in character class.", Pcre2ErrorKind.ClassRangeOrder);
                }

                terms.Add(Pcre2CharacterClassTerm.CreateRange(low.Value, high.Value.Value));
            }
            else
            {
                terms.Add(term);
            }
        }

        characterClass = Pcre2CharacterClass.Empty;
        return false;
    }

    private void SkipClassTrivia(ref int offset, ref bool quoted)
    {
        // Quote markers are zero-width, including an isolated E. Keep quote
        // state when peeking across a range delimiter; its endpoint is a Rune.
        while (offset < _pattern.Length)
        {
            Checkpoint(offset);
            if (offset + 1 < _pattern.Length && _pattern[offset] == '\\' &&
                (_pattern[offset + 1] == 'E' || !quoted && _pattern[offset + 1] == 'Q'))
            {
                quoted = _pattern[offset + 1] == 'Q';
                offset += 2;
            }
            else if (!quoted && (_options & Pcre2CharacterOptions.ExtendedMore) != 0 &&
                _pattern[offset] is ' ' or '\t') offset++;
            else break;
        }
    }

    private bool TryParseClassTerm(bool quoted, out Pcre2CharacterClassTerm term, out Rune? scalar)
    {
        scalar = null;
        if (!quoted && TryParsePosixTerm(out term)) return true;
        if (quoted || _pattern[_offset] != '\\')
        {
            if (!TryReadPatternRune(out var literal, out _))
            {
                term = default;
                return false;
            }

            scalar = literal;
            term = Pcre2CharacterClassTerm.CreateRange(literal.Value, literal.Value);
            return true;
        }

        _offset++;
        if (_offset >= _pattern.Length)
        {
            term = default;
            return false;
        }

        var escape = _pattern[_offset++];
        var kind = escape switch
        {
            'd' or 'D' => Pcre2CharacterClassTermKind.Digit,
            's' or 'S' => Pcre2CharacterClassTermKind.Space,
            'w' or 'W' => Pcre2CharacterClassTermKind.Word,
            'h' or 'H' => Pcre2CharacterClassTermKind.HorizontalSpace,
            'v' or 'V' => Pcre2CharacterClassTermKind.VerticalSpace,
            _ => Pcre2CharacterClassTermKind.Range,
        };
        if (kind != Pcre2CharacterClassTermKind.Range)
        {
            term = Pcre2CharacterClassTerm.CreatePredicate(kind, char.IsUpper(escape));
            return true;
        }

        if (escape is 'p' or 'P')
        {
            if (!TryReadPropertyName(out var property, out var propertyNegated))
            {
                term = default;
                return false;
            }

            term = Pcre2CharacterClassTerm.CreateNamed(
                Pcre2CharacterClassTermKind.Property,
                property,
                (escape == 'P') != propertyNegated);
            return true;
        }

        if (escape == 'x')
        {
            if (!TryReadHexScalar(out var hexadecimal))
            {
                term = default;
                return false;
            }

            scalar = hexadecimal;
            term = Pcre2CharacterClassTerm.CreateRange(hexadecimal.Value, hexadecimal.Value);
            return true;
        }

        if (escape == 'o')
        {
            if (!TryReadBracedScalar(8, out var octal))
            {
                term = default;
                return false;
            }

            scalar = octal;
            term = Pcre2CharacterClassTerm.CreateRange(octal.Value, octal.Value);
            return true;
        }

        if (escape == '0')
        {
            var begin = _offset - 1;
            var end = begin;
            while (end < _pattern.Length && end - begin < 3 && _pattern[end] is >= '0' and <= '7')
            {
                end++;
            }

            if (!TryParseScalarNumber(begin, end - begin, 8, out var zeroOctal))
            {
                term = default;
                return false;
            }

            _offset = end;
            scalar = zeroOctal;
            term = Pcre2CharacterClassTerm.CreateRange(zeroOctal.Value, zeroOctal.Value);
            return true;
        }

        if (escape == 'c')
        {
            if (_offset >= _pattern.Length || _pattern[_offset] is < (char)32 or > (char)126)
            {
                term = default;
                return false;
            }

            var control = _pattern[_offset++];
            control = control is >= 'a' and <= 'z' ? (char)(control - 0x20) : control;
            var controlScalar = new Rune(control ^ 0x40);
            scalar = controlScalar;
            term = Pcre2CharacterClassTerm.CreateRange(controlScalar.Value, controlScalar.Value);
            return true;
        }

        if (escape == 'N' && _offset < _pattern.Length && _pattern[_offset] == '{')
        {
            if (!TryReadNamedCodePoint(out var namedScalar))
            {
                term = default;
                return false;
            }

            scalar = namedScalar;
            term = Pcre2CharacterClassTerm.CreateRange(namedScalar.Value, namedScalar.Value);
            return true;
        }

        var simpleValue = escape switch
        {
            'b' => new Rune('\b'),
            'n' => new Rune('\n'),
            'r' => new Rune('\r'),
            't' => new Rune('\t'),
            'f' => new Rune('\f'),
            'a' => new Rune('\a'),
            'e' => new Rune(0x1B),
            _ => (Rune?)null,
        };
        if (simpleValue is { } simpleScalar)
        {
            scalar = simpleScalar;
            term = Pcre2CharacterClassTerm.CreateRange(simpleScalar.Value, simpleScalar.Value);
            return true;
        }

        if (escape is 'B' or 'R' or 'X' or 'N' or 'Q' or 'E' || char.IsAsciiLetterOrDigit(escape))
        {
            term = default;
            return false;
        }

        _offset--;
        if (!TryReadPatternRune(out var value, out _)) { term = default; return false; }
        scalar = value;
        term = Pcre2CharacterClassTerm.CreateRange(value.Value, value.Value);
        return true;
    }

    private bool TryParsePosixTerm(out Pcre2CharacterClassTerm term)
    {
        term = default;
        if (_offset + 3 >= _pattern.Length || _pattern[_offset] != '[' || _pattern[_offset + 1] != ':')
        {
            return false;
        }

        var end = FindPatternDelimiter(":]", _offset + 2);
        if (end < 0)
        {
            return false;
        }

        var nameStart = _offset + 2;
        var negated = nameStart < end && _pattern[nameStart] == '^';
        if (negated)
        {
            nameStart++;
        }

        var name = NormalizePropertyName(nameStart, end - nameStart);
        if (!Pcre2CharacterSemantics.IsKnownPosixName(name))
        {
            return false;
        }

        _offset = end + 2;
        term = Pcre2CharacterClassTerm.CreateNamed(Pcre2CharacterClassTermKind.Posix, name, negated);
        return true;
    }

    private Pcre2CharacterClass CreateClass(Utf8ConstructionBuffer<Pcre2CharacterClassTerm> terms, bool negated)
    {
        var positiveTerms = terms.Take();
        _budget.Checkpoint();
        var ucp = (_request.Options & Pcre2CompileOptions.Ucp) != 0;
        var semanticClass = new Pcre2CharacterClass(positiveTerms, negated, AsciiCharClass.Empty);
        var ascii = AsciiCharClass.FromPredicate(
            value =>
            {
                _budget.Checkpoint();
                return semanticClass.MatchesSemantic(new Rune(value), ucp, Pcre2CharacterOptions.None);
            });
        return new Pcre2CharacterClass(positiveTerms, negated, ascii);
    }

    private void AddClass(Pcre2CharacterClassTermKind kind, bool negated) =>
        AddClass(Pcre2CharacterClassTerm.CreatePredicate(kind, negated));

    private void AddClass(Pcre2CharacterClassTerm term)
    {
        using var terms = new Utf8ConstructionBuffer<Pcre2CharacterClassTerm>(_budget);
        terms.Add(term);
        var characterClass = CreateClass(terms, negated: false);
        Add(Pcre2CharacterToken.CreateClass(characterClass, _options));
    }

    private string NormalizePropertyName(int start, int length)
        => Pcre2CharacterSemantics.NormalizePropertyName(_pattern.IsUtf8
            ? _pattern.CopyText(start, length).AsSpan() : _pattern.Text.AsSpan(start, length));

    private bool TryReadPropertyName(out string property, out bool negated)
    {
        property = string.Empty;
        negated = false;
        if (_offset < _pattern.Length && _pattern[_offset] != '{')
        {
            var shorthand = _pattern[_offset];
            var normalizedShorthand = Pcre2CharacterSemantics.NormalizePropertyName(shorthand.ToString());
            if (!char.IsAsciiLetter(shorthand) || !Pcre2CharacterSemantics.IsKnownProperty(normalizedShorthand))
            {
                return false;
            }

            property = normalizedShorthand;
            _offset++;
            return true;
        }

        if (_offset >= _pattern.Length)
        {
            return false;
        }

        var end = FindPatternDelimiter("}", _offset + 1);
        if (end < 0)
        {
            return false;
        }

        var propertyStart = _offset + 1;
        if (propertyStart < end && _pattern[propertyStart] == '^')
        {
            negated = true;
            propertyStart++;
        }

        property = NormalizePropertyName(propertyStart, end - propertyStart);
        if (!Pcre2CharacterSemantics.IsKnownProperty(property))
        {
            return false;
        }

        _offset = end + 1;
        return true;
    }

    private bool TryParseQuotedLiterals(int start)
    {
        while (_offset < _pattern.Length)
        {
            Checkpoint(_offset);
            if (_offset + 1 < _pattern.Length && _pattern[_offset] == '\\' && _pattern[_offset + 1] == 'E')
            {
                _offset += 2;
                return true;
            }

            var literalStart = _offset;
            if (!TryReadPatternRune(out var literal, out var length))
            {
                return false;
            }

            Add(Pcre2CharacterToken.CreateLiteral(literal, _options));
        }

        return _offset > start + 2;
    }

    private bool TryParseHexEscape()
    {
        if (!TryReadHexScalar(out var scalar))
        {
            return false;
        }

        AddLiteral(scalar);
        return true;
    }

    private bool TryParseNamedCodePoint()
    {
        if (!TryReadNamedCodePoint(out var scalar))
        {
            return false;
        }

        AddLiteral(scalar);
        return true;
    }

    private bool TryReadNamedCodePoint(out Rune scalar)
    {
        var end = FindPatternDelimiter("}", _offset + 1);
        const string Prefix = "U+";
        if (end < 0 ||
            end - _offset - 1 < Prefix.Length || !_pattern.StartsWithAscii(_offset + 1, Prefix, ignoreCase: true) ||
            !TryParseScalarNumber(_offset + 3, end - _offset - 3, 16, out scalar))
        {
            scalar = default;
            return false;
        }

        _offset = end + 1;
        return true;
    }

    private bool TryReadHexScalar(out Rune scalar)
    {
        if (_offset < _pattern.Length && _pattern[_offset] == '{')
        {
            return TryReadBracedScalar(16, out scalar);
        }

        var begin = _offset;
        var end = begin;
        while (end < _pattern.Length && end - begin < 2 && IsDigitForRadix(_pattern[end], 16))
        {
            end++;
        }

        if (end == begin || !TryParseScalarNumber(begin, end - begin, 16, out scalar))
        {
            scalar = default;
            return false;
        }

        _offset = end;
        return true;
    }

    private bool TryReadBracedScalar(int radix, out Rune scalar)
    {
        if (_offset >= _pattern.Length || _pattern[_offset] != '{')
        {
            scalar = default;
            return false;
        }

        var end = FindPatternDelimiter("}", _offset + 1);
        if (end < 0 || !TryParseScalarNumber(_offset + 1, end - _offset - 1, radix, out scalar))
        {
            scalar = default;
            return false;
        }

        _offset = end + 1;
        return true;
    }

    private bool TryParseBracedNumber(int radix)
    {
        if (!TryReadBracedScalar(radix, out var scalar))
        {
            return false;
        }

        AddLiteral(scalar);
        return true;
    }

    private bool TryParseZeroOctal()
    {
        var begin = _offset - 1;
        var end = begin;
        while (end < _pattern.Length && end - begin < 3 && _pattern[end] is >= '0' and <= '7')
        {
            end++;
        }

        if (!TryParseScalarNumber(begin, end - begin, 8, out var scalar))
        {
            return false;
        }

        _offset = end;
        AddLiteral(scalar);
        return true;
    }

    private bool TryParseScalarNumber(int start, int length, int radix, out Rune scalar)
    {
        scalar = default;
        if (length == 0)
        {
            return false;
        }

        var value = 0;
        for (var index = 0; index < length; index++)
        {
            if ((index & 2047) == 0) Utf8ConstructionScope.Checkpoint();
            var ch = _pattern[start + index];
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'f' => ch - 'a' + 10,
                >= 'A' and <= 'F' => ch - 'A' + 10,
                _ => -1,
            };
            if (digit < 0 || digit >= radix)
            {
                return false;
            }

            if (value > (0x10FFFF - digit) / radix) return false;
            value = value * radix + digit;
        }

        if (!Rune.IsValid(value))
        {
            return false;
        }

        scalar = new Rune(value);
        return true;
    }

    private static bool IsDigitForRadix(char value, int radix)
    {
        var digit = value switch
        {
            >= '0' and <= '9' => value - '0',
            >= 'a' and <= 'f' => value - 'a' + 10,
            >= 'A' and <= 'F' => value - 'A' + 10,
            _ => -1,
        };
        return digit >= 0 && digit < radix;
    }

    public void Dispose() => _tokens.Dispose();

    private void Checkpoint(int position)
    {
        if (position < _nextCheckpoint) return;
        _budget.Checkpoint();
        _nextCheckpoint = position + 2048;
    }

    private int FindPatternDelimiter(ReadOnlySpan<char> delimiter, int offset)
    {
        for (var cursor = offset; cursor < _pattern.Length;)
        {
            var count = Math.Min(2048, _pattern.Length - cursor);
            var available = Math.Min(_pattern.Length - cursor, count + delimiter.Length - 1);
            _budget.Checkpoint();
            var limit = cursor + available - delimiter.Length;
            for (var candidate = cursor; candidate <= limit; candidate++)
            {
                candidate = _pattern.IndexOf(delimiter[0], candidate, limit - candidate + 1);
                if (candidate < 0) break;
                if (_pattern.StartsWithAscii(candidate, delimiter)) return candidate;
            }
            cursor += count;
        }
        return -1;
    }

    private bool TryReadPatternRune(out Rune rune, out int length)
    {
        var status = _pattern.DecodeScalar(_offset, out rune, out length);
        if (status != OperationStatus.Done)
        {
            return false;
        }

        _offset += length;
        return true;
    }

    private void AddLiteral(Rune literal) =>
        Add(Pcre2CharacterToken.CreateLiteral(literal, _options));

    private void Add(Pcre2CharacterToken token)
    {
        _tokens.Add(token);
    }

}

internal readonly record struct Pcre2CharacterMatch(
    bool Success,
    int StartOffsetInBytes,
    int EndOffsetInBytes,
    int ConsumedStartOffsetInBytes,
    int ConsumedEndOffsetInBytes,
    bool MatchBoundaryWasReset)
{
    internal static Pcre2CharacterMatch NoMatch => default;

    internal static Pcre2CharacterMatch Create(int start, int end) => new(true, start, end, start, end, false);
}

internal static class Pcre2CharacterRunner
{

    internal static bool TryMatchToken(
        in Pcre2CharacterToken token,
        in Pcre2CompileRequest request,
        ReadOnlySpan<byte> input,
        int index,
        int firstMatchingPosition,
        Pcre2MatchOptions matchOptions,
        ref Pcre2ResourceBudget budget,
        out int nextIndex,
        Pcre2FragmentBounds fragment = default)
    {
        nextIndex = index;
        switch (token.Kind)
        {
            case Pcre2CharacterTokenKind.Literal:
                if (!Pcre2CharacterSemantics.TryDecodeScalar(input, index, out var literalSubject, out var literalWidth) ||
                    !Pcre2CharacterSemantics.Equals(token.Literal, literalSubject, token.Options))
                {
                    return false;
                }

                nextIndex += literalWidth;
                return true;

            case Pcre2CharacterTokenKind.CharacterClass:
                if (!Pcre2CharacterSemantics.TryDecodeScalar(input, index, out var classSubject, out var classWidth) ||
                    !token.CharacterClass.Matches(
                        classSubject,
                        (request.Options & Pcre2CompileOptions.Ucp) != 0,
                        token.Options))
                {
                    return false;
                }

                nextIndex += classWidth;
                return true;

            case Pcre2CharacterTokenKind.Any:
            case Pcre2CharacterTokenKind.AnyNotNewline:
                if ((uint)index >= (uint)input.Length)
                    return false;

                var ignoreNewline = token.Kind == Pcre2CharacterTokenKind.Any &&
                    (token.Options & Pcre2CharacterOptions.DotAll) != 0;
                var newline = request.Settings.Newline;
                if (input[index] is < 128 and var ascii &&
                    (ignoreNewline || newline is Pcre2NewlineConvention.Default or Pcre2NewlineConvention.Lf))
                {
                    if (!ignoreNewline && ascii == '\n') return false;
                    nextIndex++;
                    return true;
                }

                if (!Pcre2CharacterSemantics.TryDecodeScalar(input, index, out var scalar, out var width) ||
                    !ignoreNewline && Pcre2CharacterSemantics.GetNewlineWidth(input, index, newline, scalar, width) != 0)
                {
                    return false;
                }

                nextIndex += width;
                return true;

            case Pcre2CharacterTokenKind.NewlineSequence:
                if (!Pcre2CharacterSemantics.TryGetBsrWidth(input, index, request.Settings.Bsr, out var newlineWidth))
                {
                    return false;
                }

                nextIndex += newlineWidth;
                return true;

            case Pcre2CharacterTokenKind.ExtendedGraphemeCluster:
                if (!Pcre2GraphemeClusterSemantics.TryGetWidth(input, index, ref budget, out var graphemeWidth,
                        fragment.ReadFloor))
                {
                    return false;
                }

                nextIndex += graphemeWidth;
                return true;

            case Pcre2CharacterTokenKind.CodeUnit:
                if (index >= input.Length)
                {
                    return false;
                }

                nextIndex++;
                return true;

            case Pcre2CharacterTokenKind.BeginningOfLine:
                return Pcre2CharacterSemantics.IsBeginningOfLine(input, index, token.Options, matchOptions, request.Settings.Newline);

            case Pcre2CharacterTokenKind.EndOfLine:
                return Pcre2CharacterSemantics.IsEndOfLine(input, index, token.Options, matchOptions, request.Options, request.Settings.Newline);

            case Pcre2CharacterTokenKind.BeginningOfSubject:
                return index == 0;

            case Pcre2CharacterTokenKind.EndOfSubjectOrFinalNewline:
                return !fragment.EndsAtBarrier &&
                    Pcre2CharacterSemantics.IsEndOrBeforeFinalNewline(input, index, request.Settings.Newline);

            case Pcre2CharacterTokenKind.EndOfSubject:
                return !fragment.EndsAtBarrier && index == input.Length;

            case Pcre2CharacterTokenKind.FirstMatchingPosition:
                return index == firstMatchingPosition;

            case Pcre2CharacterTokenKind.WordBoundary:
            case Pcre2CharacterTokenKind.NonWordBoundary:
                var ucp = (request.Options & Pcre2CompileOptions.Ucp) != 0;
                var boundary = fragment.IsFragment
                    ? Pcre2CharacterSemantics.IsFragmentWordBoundary(input[fragment.ReadFloor..], index - fragment.ReadFloor, ucp)
                    : Pcre2CharacterSemantics.IsWordBoundary(input, index, ucp);
                return boundary == (token.Kind == Pcre2CharacterTokenKind.WordBoundary);

            default:
                return false;
        }
    }

    internal static bool TryAdvanceCandidate(
        Pcre2CompileRequest request,
        byte? leadingAsciiByte,
        ReadOnlySpan<byte> input,
        int candidate,
        ref Pcre2ResourceBudget budget,
        out int next)
    {
        if ((request.Options & Pcre2CompileOptions.FirstLine) != 0 &&
            Pcre2CharacterSemantics.TryGetNewlineWidth(input, candidate, request.Settings.Newline, out _))
        {
            next = 0;
            return false;
        }

        if ((request.Options & Pcre2CompileOptions.FirstLine) == 0 &&
            leadingAsciiByte is { } leading &&
            candidate < input.Length && !budget.HasDeadline)
        {
            var start = candidate + 1;
            var blockLength = input.Length - start;
            // Preserve byte search for token-only calls. Poll between bounded
            // blocks without switching to a scalar VM attempt at every byte.
            if (blockLength > 2048 && !budget.IsUnmetered) blockLength = 2048;
            while (start < input.Length)
            {
                var count = Math.Min(blockLength, input.Length - start);
                var relative = input.Slice(start, count).IndexOf(leading);
                if (relative >= 0)
                {
                    next = start + relative;
                    return true;
                }
                start += count;
                if (start < input.Length) budget.CheckWorkspace();
            }

            next = 0;
            return false;
        }

        var candidatePosition = new Utf8BytePosition(candidate);
        if (!candidatePosition.IsScalarBoundary(input))
        {
            next = candidate + 1;
            return next <= input.Length;
        }

        if (!candidatePosition.TryAdvanceScalar(input, out var nextPosition))
        {
            next = 0;
            return false;
        }

        next = nextPosition.Value;
        if (Pcre2CharacterSemantics.IsSkippedCrLfCandidate(request.SkipsCrLfContinuation, input, next, candidate)) next++;
        return true;
    }
}

internal static class Pcre2GraphemeClusterSemantics
{
    private const ushort Extenders = (1 << (int)Pcre2GraphemeBreak.Extend) |
        (1 << (int)Pcre2GraphemeBreak.SpacingMark) | (1 << (int)Pcre2GraphemeBreak.ZWJ);
    private const ushort Regional = 1 << (int)Pcre2GraphemeBreak.RegionalIndicator;
    private const ushort L = 1 << (int)Pcre2GraphemeBreak.L;
    private const ushort V = 1 << (int)Pcre2GraphemeBreak.V;
    private const ushort T = 1 << (int)Pcre2GraphemeBreak.T;
    private const ushort LV = 1 << (int)Pcre2GraphemeBreak.LV;
    private const ushort LVT = 1 << (int)Pcre2GraphemeBreak.LVT;

    // PCRE2 10.47, src/pcre2_tables.c and src/pcre2_extuni.c. Indexed by
    // Pcre2GraphemeBreak. ZWJ and regional-indicator pairs also require context.
    private static ReadOnlySpan<ushort> JoiningKinds =>
    [
        Extenders,                                     // Other
        0,                                             // Control
        1 << (int)Pcre2GraphemeBreak.LF,                 // CR
        0,                                             // LF
        Extenders,                                     // Extend
        Extenders | (1 << (int)Pcre2GraphemeBreak.ExtendedPictographic), // ZWJ
        Regional,                                      // RegionalIndicator
        Extenders | Regional | L | V | T | LV | LVT |
            (1 << (int)Pcre2GraphemeBreak.Other) | (1 << (int)Pcre2GraphemeBreak.Prepend), // Prepend
        Extenders,                                     // SpacingMark
        Extenders | L | V | LV | LVT,                   // L
        Extenders | V | T,                              // V
        Extenders | T,                                  // T
        Extenders | V | T,                              // LV
        Extenders | T,                                  // LVT
        Extenders,                                     // ExtendedPictographic
    ];

    internal static bool TryGetWidth(ReadOnlySpan<byte> input, int offset, ref Pcre2ResourceBudget budget, out int width,
        int readFloor = 0)
    {
        var controlled = !budget.IsUnmetered;
        if (controlled) budget.CheckWorkspace();
        if (!Pcre2CharacterSemantics.TryDecodeScalar(input, offset, out var previous, out var previousWidth))
        {
            width = 0;
            return false;
        }

        var end = offset + previousWidth;
        var previousBreak = Pcre2GraphemeData.GetBreak(previous.Value);
        var joiningKinds = JoiningKinds;
        var joinedRegionalPair = false;
        var zwjFollowsExtendedPictographic = false;

        // Poll during the scan because one cluster can span arbitrarily many scalars.
        var remaining = 256;
        while (Pcre2CharacterSemantics.TryDecodeScalar(input, end, out var next, out var nextWidth))
        {
            if (controlled && --remaining == 0)
            {
                budget.CheckWorkspace();
                remaining = 256;
            }
            var nextBreak = Pcre2GraphemeData.GetBreak(next.Value);
            if ((joiningKinds[(int)previousBreak] & (1 << (int)nextBreak)) == 0 ||
                previousBreak == Pcre2GraphemeBreak.ZWJ && nextBreak == Pcre2GraphemeBreak.ExtendedPictographic &&
                !zwjFollowsExtendedPictographic ||
                previousBreak == Pcre2GraphemeBreak.RegionalIndicator &&
                (joinedRegionalPair || HasOddRegionalPrefix(input, end - 4, readFloor, ref budget)))
                break;

            end += nextWidth;
            joinedRegionalPair = previousBreak == Pcre2GraphemeBreak.RegionalIndicator;
            zwjFollowsExtendedPictographic = previousBreak == Pcre2GraphemeBreak.ExtendedPictographic &&
                nextBreak == Pcre2GraphemeBreak.ZWJ;
            // Keep the pictographic class through intervening Extend scalars.
            if (previousBreak != Pcre2GraphemeBreak.ExtendedPictographic || nextBreak != Pcre2GraphemeBreak.Extend)
                previousBreak = nextBreak;
        }

        width = end - offset;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasOddRegionalPrefix(ReadOnlySpan<byte> input, int position, int readFloor,
        ref Pcre2ResourceBudget budget)
    {
        // Only called after decoding two adjacent indicators. Each occupies
        // exactly four bytes. The extent belongs to this unchanged subject.
        var knownStart = budget.RegionalRunStart;
        var knownEnd = budget.RegionalRunEnd;
        var sameFloor = budget.RegionalRunReadFloor == readFloor;
        var canReuse = sameFloor && knownEnd > knownStart &&
            position >= knownStart && ((position - knownStart) & 3) == 0;
        var start = position;
        if (canReuse && position <= knownEnd) start = knownStart;
        else
        {
            while (start - readFloor >= 4)
            {
                if (canReuse && start == knownEnd)
                {
                    start = knownStart;
                    break;
                }
                // U+1F1E6 through U+1F1FF have contiguous UTF-8 encodings.
                var previous = BinaryPrimitives.ReadUInt32BigEndian(input[(start - 4)..start]);
                if (previous is < 0xF09F87A6u or > 0xF09F87BFu) break;
                start -= 4;
                if (((position - start) & 1023) == 0) budget.CheckWorkspace();
            }
        }
        budget.RegionalRunReadFloor = readFloor;
        budget.RegionalRunStart = start;
        budget.RegionalRunEnd = sameFloor && start == knownStart ? Math.Max(knownEnd, position + 8) : position + 8;
        return ((position - start) & 4) != 0;
    }
}

internal static class Pcre2CharacterSemantics
{
    internal static bool TryGetDotRunMode(in Pcre2CharacterToken token, Pcre2NewlineConvention newline,
        out bool stopsAtLineFeed)
    {
        stopsAtLineFeed = token.Kind != Pcre2CharacterTokenKind.Any ||
            (token.Options & Pcre2CharacterOptions.DotAll) == 0;
        return token.Kind is (Pcre2CharacterTokenKind.Any or Pcre2CharacterTokenKind.AnyNotNewline) &&
            (!stopsAtLineFeed || newline is Pcre2NewlineConvention.Default or Pcre2NewlineConvention.Lf);
    }

    internal static bool IsSkippedCrLfCandidate(bool skipsCrLfContinuation, ReadOnlySpan<byte> input,
        int candidate, int searchStart) => skipsCrLfContinuation &&
        candidate > searchStart && candidate > 0 && candidate < input.Length &&
        input[candidate - 1] == (byte)'\r' && input[candidate] == (byte)'\n';

    // PCRE2-INTEGRATION-POINT: reuse Core's pinned Unicode16 BMP lower fibers,
    // then include the additional default simple-fold partners from PCRE2's
    // Unicode16 CaseFolding C/S data. No culture policy or pattern expansion.
    internal static ReadOnlySpan<char> GetBmpCaseEquivalents(char value) => value switch
    {
        '\u0053' or '\u0073' or '\u017F' => "\u0053\u0073\u017F",
        '\u00B5' or '\u039C' or '\u03BC' => "\u00B5\u039C\u03BC",
        '\u0345' or '\u0399' or '\u03B9' or '\u1FBE' => "\u0345\u0399\u03B9\u1FBE",
        '\u0390' or '\u1FD3' => "\u0390\u1FD3",
        '\u0392' or '\u03B2' or '\u03D0' => "\u0392\u03B2\u03D0",
        '\u0395' or '\u03B5' or '\u03F5' => "\u0395\u03B5\u03F5",
        '\u0398' or '\u03B8' or '\u03D1' or '\u03F4' => "\u0398\u03B8\u03D1\u03F4",
        '\u039A' or '\u03BA' or '\u03F0' => "\u039A\u03BA\u03F0",
        '\u03A0' or '\u03C0' or '\u03D6' => "\u03A0\u03C0\u03D6",
        '\u03A1' or '\u03C1' or '\u03F1' => "\u03A1\u03C1\u03F1",
        '\u03A3' or '\u03C2' or '\u03C3' => "\u03A3\u03C2\u03C3",
        '\u03A6' or '\u03C6' or '\u03D5' => "\u03A6\u03C6\u03D5",
        '\u03B0' or '\u1FE3' => "\u03B0\u1FE3",
        '\u0412' or '\u0432' or '\u1C80' => "\u0412\u0432\u1C80",
        '\u0414' or '\u0434' or '\u1C81' => "\u0414\u0434\u1C81",
        '\u041E' or '\u043E' or '\u1C82' => "\u041E\u043E\u1C82",
        '\u0421' or '\u0441' or '\u1C83' => "\u0421\u0441\u1C83",
        '\u0422' or '\u0442' or '\u1C84' or '\u1C85' => "\u0422\u0442\u1C84\u1C85",
        '\u042A' or '\u044A' or '\u1C86' => "\u042A\u044A\u1C86",
        '\u0462' or '\u0463' or '\u1C87' => "\u0462\u0463\u1C87",
        '\u1C88' or '\uA64A' or '\uA64B' => "\u1C88\uA64A\uA64B",
        '\u1E60' or '\u1E61' or '\u1E9B' => "\u1E60\u1E61\u1E9B",
        '\uFB05' or '\uFB06' => "\uFB05\uFB06",
        _ => Utf8SliceCaseEquivalences.GetEquivalents(value, Utf8ScalarCaseBehavior.Invariant),
    };

    internal static bool Equals(Rune left, Rune right, Pcre2CharacterOptions options)
    {
        if (left == right)
        {
            return true;
        }

        if ((options & Pcre2CharacterOptions.Caseless) == 0 ||
            (options & Pcre2CharacterOptions.RestrictCaseless) != 0 && left.IsAscii != right.IsAscii)
            return false;
        if (left.IsBmp && right.IsBmp)
            return GetBmpCaseEquivalents((char)left.Value).Contains((char)right.Value);
        // Pinned supplementary pairs are one-to-one and never cross the BMP boundary.
        return left.IsBmp == right.IsBmp &&
            Utf8SupplementaryCase.Lower(left.Value) == Utf8SupplementaryCase.Lower(right.Value);
    }

    internal static bool IsDigit(Rune scalar, bool ucp) =>
        scalar.IsAscii
            ? Utf8AsciiBytePredicates.IsDigit((byte)scalar.Value)
            : ucp && Rune.GetUnicodeCategory(scalar) == UnicodeCategory.DecimalDigitNumber;

    internal static bool IsSpace(Rune scalar, bool ucp)
    {
        if (scalar.IsAscii)
        {
            return Utf8AsciiBytePredicates.IsSixByteWhitespace((byte)scalar.Value);
        }

        return ucp && IsUnicodeSpace(scalar, Rune.GetUnicodeCategory(scalar));
    }

    private static bool IsUnicodeSpace(Rune scalar, UnicodeCategory category) =>
        IsSeparator(category) || IsHorizontalSpace(scalar) || IsVerticalSpace(scalar);

    internal static bool IsWord(Rune scalar, bool ucp)
    {
        if (scalar.IsAscii)
        {
            return Utf8AsciiBytePredicates.IsWord((byte)scalar.Value);
        }

        if (!ucp)
        {
            return false;
        }

        return Rune.GetUnicodeCategory(scalar) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or
            UnicodeCategory.OtherNumber or
            UnicodeCategory.ConnectorPunctuation;
    }

    internal static bool IsHorizontalSpace(Rune scalar) => scalar.Value is
        0x0009 or 0x0020 or 0x00A0 or 0x1680 or 0x180E or
        (>= 0x2000 and <= 0x200A) or 0x202F or 0x205F or 0x3000;

    internal static bool IsVerticalSpace(Rune scalar) => scalar.Value is
        0x000A or 0x000B or 0x000C or 0x000D or 0x0085 or 0x2028 or 0x2029;

    internal const uint AllGeneralCategories = (1u << ((int)UnicodeCategory.OtherNotAssigned + 1)) - 1u;
    private const uint CasedLetters = (1u << (int)UnicodeCategory.UppercaseLetter) |
        (1u << (int)UnicodeCategory.LowercaseLetter) | (1u << (int)UnicodeCategory.TitlecaseLetter);
    private const uint Letters = CasedLetters |
        (1u << (int)UnicodeCategory.ModifierLetter) | (1u << (int)UnicodeCategory.OtherLetter);
    private const uint Marks = (1u << (int)UnicodeCategory.NonSpacingMark) |
        (1u << (int)UnicodeCategory.SpacingCombiningMark) | (1u << (int)UnicodeCategory.EnclosingMark);
    private const uint Numbers = (1u << (int)UnicodeCategory.DecimalDigitNumber) |
        (1u << (int)UnicodeCategory.LetterNumber) | (1u << (int)UnicodeCategory.OtherNumber);
    private const uint Punctuation = (1u << (int)UnicodeCategory.ConnectorPunctuation) |
        (1u << (int)UnicodeCategory.DashPunctuation) | (1u << (int)UnicodeCategory.OpenPunctuation) |
        (1u << (int)UnicodeCategory.ClosePunctuation) | (1u << (int)UnicodeCategory.InitialQuotePunctuation) |
        (1u << (int)UnicodeCategory.FinalQuotePunctuation) | (1u << (int)UnicodeCategory.OtherPunctuation);
    private const uint Symbols = (1u << (int)UnicodeCategory.MathSymbol) |
        (1u << (int)UnicodeCategory.CurrencySymbol) | (1u << (int)UnicodeCategory.ModifierSymbol) |
        (1u << (int)UnicodeCategory.OtherSymbol);
    private const uint Separators = (1u << (int)UnicodeCategory.SpaceSeparator) |
        (1u << (int)UnicodeCategory.LineSeparator) | (1u << (int)UnicodeCategory.ParagraphSeparator);
    private const uint Other = (1u << (int)UnicodeCategory.Control) |
        (1u << (int)UnicodeCategory.Format) | (1u << (int)UnicodeCategory.Surrogate) |
        (1u << (int)UnicodeCategory.PrivateUse) | (1u << (int)UnicodeCategory.OtherNotAssigned);

    private static uint CategoryBit(UnicodeCategory category) => 1u << (int)category;

    internal static bool IsKnownProperty(string normalizedName) =>
        GeneralCategoryMask(normalizedName, caseless: false) != 0 ||
        normalizedName is "XPS" or "XSP" or "XUC" or "XWD";

    // Zero denotes a property that cannot be resolved from the category alone.
    internal static uint GeneralCategoryMask(string normalizedName, bool caseless) => normalizedName switch
    {
        "ANY" => AllGeneralCategories,
        "C" => Other,
        "CC" => CategoryBit(UnicodeCategory.Control),
        "CF" => CategoryBit(UnicodeCategory.Format),
        "CN" => CategoryBit(UnicodeCategory.OtherNotAssigned),
        "CO" => CategoryBit(UnicodeCategory.PrivateUse),
        "CS" => CategoryBit(UnicodeCategory.Surrogate),
        "L" => Letters,
        "LC" or "L&" => CasedLetters,
        "LU" => caseless ? CasedLetters : CategoryBit(UnicodeCategory.UppercaseLetter),
        "LL" => caseless ? CasedLetters : CategoryBit(UnicodeCategory.LowercaseLetter),
        "LT" => caseless ? CasedLetters : CategoryBit(UnicodeCategory.TitlecaseLetter),
        "LM" => CategoryBit(UnicodeCategory.ModifierLetter),
        "LO" => CategoryBit(UnicodeCategory.OtherLetter),
        "M" => Marks,
        "MC" => CategoryBit(UnicodeCategory.SpacingCombiningMark),
        "ME" => CategoryBit(UnicodeCategory.EnclosingMark),
        "MN" => CategoryBit(UnicodeCategory.NonSpacingMark),
        "N" => Numbers,
        "ND" => CategoryBit(UnicodeCategory.DecimalDigitNumber),
        "NL" => CategoryBit(UnicodeCategory.LetterNumber),
        "NO" => CategoryBit(UnicodeCategory.OtherNumber),
        "P" => Punctuation,
        "PC" => CategoryBit(UnicodeCategory.ConnectorPunctuation),
        "PD" => CategoryBit(UnicodeCategory.DashPunctuation),
        "PE" => CategoryBit(UnicodeCategory.ClosePunctuation),
        "PF" => CategoryBit(UnicodeCategory.FinalQuotePunctuation),
        "PI" => CategoryBit(UnicodeCategory.InitialQuotePunctuation),
        "PO" => CategoryBit(UnicodeCategory.OtherPunctuation),
        "PS" => CategoryBit(UnicodeCategory.OpenPunctuation),
        "S" => Symbols,
        "SC" => CategoryBit(UnicodeCategory.CurrencySymbol),
        "SK" => CategoryBit(UnicodeCategory.ModifierSymbol),
        "SM" => CategoryBit(UnicodeCategory.MathSymbol),
        "SO" => CategoryBit(UnicodeCategory.OtherSymbol),
        "Z" => Separators,
        "ZS" => CategoryBit(UnicodeCategory.SpaceSeparator),
        "ZL" => CategoryBit(UnicodeCategory.LineSeparator),
        "ZP" => CategoryBit(UnicodeCategory.ParagraphSeparator),
        "XAN" => Letters | Numbers,
        _ => 0,
    };

    internal static bool MatchesProperty(Rune scalar, string normalizedName, bool caseless)
    {
        var category = Rune.GetUnicodeCategory(scalar);
        var mask = GeneralCategoryMask(normalizedName, caseless);
        if (mask != 0) return (mask & CategoryBit(category)) != 0;
        return normalizedName switch
        {
            "XPS" or "XSP" => IsUnicodeSpace(scalar, category),
            // PT_UCNC: a Rune is already outside the surrogate range.
            "XUC" => scalar.Value >= 0xA0 || scalar.Value is '$' or '@' or '`',
            "XWD" => IsWord(scalar, ucp: true),
            _ => false,
        };
    }

    internal static bool IsKnownPosixName(string normalizedName) => normalizedName is
        "ALNUM" or "ALPHA" or "ASCII" or "BLANK" or "CNTRL" or "DIGIT" or
        "GRAPH" or "LOWER" or "PRINT" or "PUNCT" or "SPACE" or "UPPER" or
        "WORD" or "XDIGIT";

    internal static bool MatchesPosix(Rune scalar, string normalizedName, bool ucp, bool caseless)
    {
        if (!ucp && !scalar.IsAscii)
        {
            return false;
        }

        var value = scalar.Value;
        var category = Rune.GetUnicodeCategory(scalar);
        return normalizedName switch
        {
            "ALNUM" => ucp ? IsLetterCategory(category) || IsNumber(category) : Utf8AsciiBytePredicates.IsLetterOrDigit((byte)value),
            "ALPHA" => ucp ? IsLetterCategory(category) : Utf8AsciiBytePredicates.IsLetter((byte)value),
            "ASCII" => scalar.IsAscii,
            "BLANK" => ucp ? IsHorizontalSpace(scalar) : value is 0x09 or 0x20,
            "CNTRL" => category == UnicodeCategory.Control,
            "DIGIT" => IsDigit(scalar, ucp),
            "GRAPH" => ucp ? IsPosixGraph(scalar, category) : value is >= 0x21 and <= 0x7E,
            "LOWER" => ucp
                ? MatchesProperty(scalar, "LL", caseless: false)
                : Utf8AsciiBytePredicates.IsLetter((byte)value) && (caseless || value is >= 'a' and <= 'z'),
            "PRINT" => ucp ? IsPosixGraph(scalar, category) || category == UnicodeCategory.SpaceSeparator : value is >= 0x20 and <= 0x7E,
            "PUNCT" => ucp ? IsPunctuation(category) || value < 256 && IsSymbol(category) : value is >= 0x21 and <= 0x7E && !Utf8AsciiBytePredicates.IsLetterOrDigit((byte)value),
            "SPACE" => ucp ? MatchesProperty(scalar, "XPS", caseless: false) : IsSpace(scalar, ucp: false),
            "UPPER" => ucp
                ? MatchesProperty(scalar, "LU", caseless: false)
                : Utf8AsciiBytePredicates.IsLetter((byte)value) && (caseless || value is >= 'A' and <= 'Z'),
            "WORD" => IsWord(scalar, ucp),
            "XDIGIT" => scalar.IsAscii && Utf8AsciiBytePredicates.IsHexDigit((byte)value) ||
                ucp && value is (>= 0xFF10 and <= 0xFF19) or (>= 0xFF21 and <= 0xFF26) or (>= 0xFF41 and <= 0xFF46),
            _ => false,
        };
    }

    internal static string NormalizePropertyName(ReadOnlySpan<char> value)
    {
        using var construction = Utf8ConstructionScope.Enter();
        var budget = construction.Budget;
        budget.Checkpoint();
        var storage = value.Length <= 128 ? null : budget.AllocateArray<char>(value.Length, false);
        try
        {
            Span<char> normalized = storage is null ? stackalloc char[128] : storage;
            var length = 0;
            for (var index = 0; index < value.Length; index++)
            {
                if ((index & 2047) == 0) budget.Checkpoint();
                var character = value[index];
                if (character is '_' or '-' or ' ' or '\t' or '\n' or '\v' or '\f' or '\r') continue;
                normalized[length++] = char.ToUpperInvariant(character);
            }
            var result = budget.CopyText(normalized[..length]);
            construction.Complete();
            return result;
        }
        finally { if (storage is not null) budget.ReleaseArray(storage, false); }
    }

    internal static bool IsWordBoundary(ReadOnlySpan<byte> input, int offset, bool ucp)
    {
        if (Utf8ScalarWordBoundary.TryGetAsciiBoundary(input, offset, out var boundary))
            return boundary;

        var previousIsWord = Utf8ScalarNeighbors.TryGetPrevious(input, offset, out var previous) && IsWord(previous, ucp);
        var nextIsWord = Utf8ScalarNeighbors.TryGetNext(input, offset, out var next) && IsWord(next, ucp);
        return previousIsWord != nextIsWord;
    }

    internal static bool IsFragmentWordBoundary(ReadOnlySpan<byte> input, int offset, bool ucp)
    {
        if (Utf8ScalarWordBoundary.TryGetAsciiBoundary(input, offset, out var boundary))
            return boundary;

        // At an explicitly aligned start, the preceding bytes have not been
        // scanned. A malformed predecessor is a nonword boundary neighbor.
        var previousIsWord = Rune.DecodeLastFromUtf8(input[..offset], out var previous, out _) == OperationStatus.Done &&
            IsWord(previous, ucp);
        var nextIsWord = TryDecodeScalar(input, offset, out var next, out _) && IsWord(next, ucp);
        return previousIsWord != nextIsWord;
    }

    internal static bool IsBeginningOfLine(
        ReadOnlySpan<byte> input,
        int offset,
        Pcre2CharacterOptions options,
        Pcre2MatchOptions matchOptions,
        Pcre2NewlineConvention newline)
    {
        if (offset == 0)
        {
            return (matchOptions & Pcre2MatchOptions.NotBol) == 0;
        }

        if (offset == input.Length)
        {
            return false;
        }

        return (options & Pcre2CharacterOptions.Multiline) != 0 && IsImmediatelyAfterNewline(input, offset, newline);
    }

    internal static bool IsEndOfLine(
        ReadOnlySpan<byte> input,
        int offset,
        Pcre2CharacterOptions options,
        Pcre2MatchOptions matchOptions,
        Pcre2CompileOptions compileOptions,
        Pcre2NewlineConvention newline)
    {
        if (offset == input.Length)
        {
            return (matchOptions & Pcre2MatchOptions.NotEol) == 0;
        }

        if ((options & Pcre2CharacterOptions.Multiline) != 0)
            return TryGetNewlineWidth(input, offset, newline, out _);

        return (matchOptions & Pcre2MatchOptions.NotEol) == 0 &&
            (compileOptions & Pcre2CompileOptions.DollarEndOnly) == 0 &&
            IsEndOrBeforeFinalNewline(input, offset, newline);
    }

    internal static bool IsEndOrBeforeFinalNewline(ReadOnlySpan<byte> input, int offset, Pcre2NewlineConvention newline)
    {
        if (offset == input.Length)
        {
            return true;
        }

        return TryGetNewlineWidth(input, offset, newline, out var width) && offset + width == input.Length;
    }

    internal static int GetFirstFinalNewlineOrEnd(ReadOnlySpan<byte> input, int minimumStart,
        Pcre2NewlineConvention newline)
    {
        // One UTF-8 scalar uses at most four bytes; CRLF uses two. Check the
        // longest permitted suffix first so its CR is preferred to its LF,
        // without moving before the caller's original scalar-aligned start.
        for (var width = Math.Min(4, input.Length - minimumStart); width > 0; width--)
        {
            var start = input.Length - width;
            if (TryGetNewlineWidth(input, start, newline, out var actualWidth) && actualWidth == width)
                return start;
        }
        return input.Length;
    }

    internal static bool TryGetNewlineWidth(
        ReadOnlySpan<byte> input,
        int offset,
        Pcre2NewlineConvention convention,
        out int width)
    {
        if (!TryDecodeScalar(input, offset, out var scalar, out var scalarWidth))
        {
            width = 0;
            return false;
        }

        width = GetNewlineWidth(input, offset, convention, scalar, scalarWidth);
        return width != 0;
    }

    // At a decoded scalar, only CR may need its successor to determine the newline width.
    internal static int GetNewlineWidth(ReadOnlySpan<byte> input, int offset, Pcre2NewlineConvention convention,
        Rune scalar, int scalarWidth)
    {
        if (scalar.Value == '\r' &&
            convention is Pcre2NewlineConvention.Crlf or Pcre2NewlineConvention.Any or Pcre2NewlineConvention.AnyCrlf &&
            offset + 1 < input.Length && input[offset + 1] == (byte)'\n')
        {
            return 2;
        }

        var matches = convention switch
        {
            Pcre2NewlineConvention.Cr => scalar.Value == '\r',
            Pcre2NewlineConvention.Default or Pcre2NewlineConvention.Lf => scalar.Value == '\n',
            Pcre2NewlineConvention.AnyCrlf => scalar.Value is '\r' or '\n',
            Pcre2NewlineConvention.Any => IsVerticalSpace(scalar),
            Pcre2NewlineConvention.Nul => scalar.Value == 0,
            _ => false,
        };
        return matches ? scalarWidth : 0;
    }

    internal static bool TryGetBsrWidth(ReadOnlySpan<byte> input, int offset, Pcre2BsrConvention convention, out int width)
    {
        convention = convention == Pcre2BsrConvention.Default ? Pcre2BsrConvention.Unicode : convention;
        if (offset < input.Length - 1 && input[offset] == (byte)'\r' && input[offset + 1] == (byte)'\n')
        {
            width = 2;
            return true;
        }

        if (!TryDecodeScalar(input, offset, out var scalar, out width))
        {
            width = 0;
            return false;
        }

        var matched = convention == Pcre2BsrConvention.AnyCrlf
            ? scalar.Value is '\r' or '\n'
            : IsVerticalSpace(scalar);
        if (!matched)
        {
            width = 0;
        }

        return matched;
    }

    private static bool IsImmediatelyAfterNewline(ReadOnlySpan<byte> input, int offset, Pcre2NewlineConvention newline)
    {
        var maxWidth = Math.Min(4, offset);
        for (var width = 1; width <= maxWidth; width++)
        {
            var start = offset - width;
            if (TryGetNewlineWidth(input, start, newline, out var actualWidth) && actualWidth == width)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryDecodeScalar(ReadOnlySpan<byte> input, int offset, out Rune scalar, out int width)
    {
        if ((uint)offset < (uint)input.Length)
        {
            return Rune.DecodeFromUtf8(input[offset..], out scalar, out width) == OperationStatus.Done;
        }

        scalar = default;
        width = 0;
        return false;
    }

    private static bool IsLetterCategory(UnicodeCategory category) => (Letters & CategoryBit(category)) != 0;

    private static bool IsNumber(UnicodeCategory category) => (Numbers & CategoryBit(category)) != 0;

    private static bool IsPunctuation(UnicodeCategory category) => (Punctuation & CategoryBit(category)) != 0;

    private static bool IsSymbol(UnicodeCategory category) => (Symbols & CategoryBit(category)) != 0;

    private static bool IsSeparator(UnicodeCategory category) => (Separators & CategoryBit(category)) != 0;

    private static bool IsPosixGraph(Rune scalar, UnicodeCategory category) =>
        ((Letters | Marks | Numbers | Punctuation | Symbols | CategoryBit(UnicodeCategory.Format)) &
            CategoryBit(category)) != 0 &&
        scalar.Value is not (0x061C or 0x180E or >= 0x2066 and <= 0x2069);
}
