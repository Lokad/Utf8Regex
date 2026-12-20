# POSIX profile contract

`Lokad.Utf8Regex.Posix` implements an invariant POSIX ERE subset and optional
GNU basic and extended syntax. It uses Unicode scalars for matching and owns
leftmost-longest selection and capture priority.
[API snapshot](../tests/Lokad.Utf8Regex.Posix.Tests/PublicApi.Shipped.txt)

## Subject text contract

Supply valid UTF-8 and keep borrowed bytes unchanged during matching and cursor
use. Validate external bytes where they become text. Regex operations trust
that guarantee. Pattern validation is independent.

A matching character is one scalar, including supplementary characters and
U+0000. Start offsets must be scalar boundaries between zero and the subject
length. They preserve the original byte coordinates and anchor context.

## Input and syntax

Patterns are well-formed Unicode strings.

| Admitted ERE | Meaning |
| --- | --- |
| Literals, concatenation, `\|`, `(expression)` | Scalar matching. Parentheses capture in opening order. |
| `.`, `[abc]`, `[^abc]`, `[a-z]` | One scalar. Ranges follow scalar value order. |
| `*`, `+`, `?`, `{m}`, `{m,}`, `{m,n}` | Repetition. Interval bounds range from 0 to 255 in ascending order. |
| `^`, `$` | Absolute subject edges by default. Special outside brackets. |
| `[[:name:]]` | One of the twelve fixed ASCII classes below. |
| Empty expression, branch or `()` | Participating empty match. |
| Backslash before ERE punctuation | Literal `.^$[]()\|*+?{}\\` outside brackets. |

Inside brackets, `]` is literal first after optional `^`, and backslash is
ordinary. A first or last `-` can stand alone or serve as a range endpoint,
as in `[--@]` or `[%--]`. Escape braces outside valid
intervals. Descending ranges, malformed intervals, adjacent quantifiers and
repetition of anchors are errors.

The default ERE uses fixed C-locale classes `alnum`, `alpha`, `blank`, `cntrl`, `digit`,
`graph`, `lower`, `print`, `punct`, `space`, `upper` and `xdigit`.
`space` includes HT/LF/VT/FF/CR/space. `blank` includes HT and space.
`cntrl` includes DEL. `graph` covers U+0021–U+007E and `print`
U+0020–U+007E. Negation can match other scalars.

`IgnoreCase` uses invariant Unicode 16 simple-lowercase equivalence.
`I`/`i` and `Σ`/`σ` pair. Dotted and dotless I, final sigma and long S
remain separate from those ordinary pairs. Folding applies to literals and
class members before negation. `[k]` accepts `K` and `[[:upper:]]` accepts
`a` and `K` with this option. Folding compares one scalar at a time, with
no normalization or expansions such as `ß` to `ss`. Byte ranges retain
the original widths. `(k|kk)` on `KK` takes all four bytes.

`Newline` allows `^` after LF and `$` before LF, in addition to absolute
edges. It excludes LF from dot and negated brackets. With default options
dot and negated brackets can include LF and `$` means true end. CR has no
special meaning.

Collating or equivalence elements, property escapes, extended groups and lazy
or possessive repetition suffixes are outside the supported syntax. Default
ERE also excludes shorthand escapes, assertions other than `^` and `$`, BRE
operators and backreferences.

The constructor and `Compile` throw `PosixUnsupportedSyntaxException`
when the parser encounters an extended group such as `a(?=b)`, a collating
or equivalence element, an escape outside ERE punctuation, or a lazy or
possessive repetition suffix. A malformed ERE such as `(a` throws
`ArgumentException` directly. Both carry `ParamName = "pattern"` and
the UTF-16 pattern offset in the diagnostic. Classification uses the
first parser error in the POSIX grammar.

### GNU syntax

Choose `PosixCompileOptions.GnuExtended` for ERE with `\1` through `\9`, or
`PosixCompileOptions.GnuBasic` for the same references with BRE spelling.
The two options are mutually exclusive and compose with `IgnoreCase` and
`Newline`. GNU BRE uses escaped grouping, alternation, `+`, `?` and interval
delimiters. `^`, `$` and an initial `*` follow their BRE context rules.

#### GNU escapes

Both GNU dialects recognize the following escapes outside brackets.

| Expression | Meaning |
| --- | --- |
| `\w`, `\W` | One word scalar or its complement. Equivalent positive bracket `[[:alnum:]_]`. |
| `\s`, `\S` | One whitespace scalar or its complement. Equivalent positive bracket `[[:space:]]`. |
| `\b`, `\B` | Exactly one adjacent scalar is a word character, or the complement of that test. |
| `\<`, `\>` | Start or end of a word. |
| `` \` ``, `\'` | Absolute subject start or end, even with `Newline`. |

Classification is fixed to [Unicode 16.0](https://www.unicode.org/Public/16.0.0/ucd/)
and checked against GNU grep 3.12 with glibc 2.42 under `LC_ALL=C.UTF-8`.
The host locale has no effect. Other versions of the reference can use
different Unicode data. Only `alnum` and `space` gain non-ASCII members in GNU
mode. Other named classes, including `alpha` and `digit`, keep the profile's
ASCII definitions. This is a subset of GNU locale support.

- `alnum` includes the Unicode Alphabetic property and decimal digits (Nd).
  Underscore also belongs to `\w`. Thus `é`, `Ⅰ`, `١` and U+0345 are word
  characters. `²`, U+0301 and U+203F are outside the set.
- `space` adds U+1680, U+2000–U+2006, U+2008–U+200A, U+2028, U+2029,
  U+205F and U+3000. It excludes U+0085, U+00A0, U+2007 and U+202F.
  `IgnoreCase` leaves both classifications unchanged.
- `Newline` keeps `\W` and `\S` exact complements. LF matches `\W` and
  `\s`. A negated bracket still excludes LF.

Assertions consume no bytes. Missing neighbors count as non-word, so `\B`
matches the empty subject. Starting at byte 2 of `écat`, `\Bcat` matches
`[2,5)` because `é` is still the preceding scalar. The subject can span
multiple lines, unlike grep's default line-oriented input.

Backslash remains ordinary inside brackets. `[\w]` accepts backslash or
`w`, and `\\s` matches a literal backslash followed by `s`. After an escaped
assertion GNU BRE reads `*`, `\+` and `\?` as literal characters. GNU ERE
accepts `*`, `+` and `?` there and still requires the assertion. Thus
`cat\b*` on `cat*` selects all four bytes in BRE and three in ERE.
An interval directly on an assertion remains outside this subset.

#### GNU backreference syntax

A reference requires a group that has already closed in the current branch
scope. Groups inside a completed enclosing expression can be referenced
after it, including groups declared in one of its alternatives. `\10` means
reference one followed by literal `0`. Unset references fail. A completed
empty capture is available, and a repeated group can supply a capture from
an earlier iteration. `IgnoreCase` compares the referenced scalars using the
profile's invariant relation and preserves the original byte widths.

The managed repeat rules govern nullable subexpressions. Finite repetitions
can establish different empty captures in successive iterations. Unbounded
repetitions retain the POSIX progress guard. Some nullable repeated patterns
therefore select different extents from glibc. For example, `(a*)+\1` can
match all of `aaa` with two one-byte captures and a final one-byte reference.

## Selection and captures

Choose the earliest start and then the greatest end at that start. For
ties, compare the hierarchy outer before inner and left before right,
including unparenthesized parts. Concatenation associates to the right in
this hierarchy. Parentheses preserve their own scope.

Compare occurrences in iteration order, preferring participation over
absence, then earlier starts and later ends. Compare descendant occurrences
within their enclosing occurrence. A shorter history wins over redundant
empty iterations when otherwise equal. Independent comparisons pin the
chosen interpretation. [Tagged-history rules, pp. 10–12](https://re2c.org/2017_trofimovich_tagged_deterministic_finite_automata_with_lookahead.pdf) ·
[WG15 interpretation 135](https://www.open-std.org/JTC1/SC22/WG15/docs/rr/9945-2/9945-2-135.html) ·
[Selection fixtures](../tests/Lokad.Utf8Regex.Posix.Tests/Corpus/selection.json)

Return the last capture from the winning history. A group absent in the
final iteration of its enclosing group is absent. `GroupCount` excludes
slot zero, which holds the whole match. An absent capture is the default
unsuccessful value. A participating empty capture retains its byte position
and `Success = true`.

GNU reference execution uses the last completed capture in the current
path. Public capture slots keep the hierarchical selection rule above. A
reference can therefore use an earlier capture that does not appear in the
final enclosing iteration. GNU grep and glibc serve as comparators for
reference matching and whole ranges. Ambiguous public capture slots can
differ from glibc's branch ordering.

## Public surface and lifetimes

`IsMatch` returns existence. `Match` returns `Utf8CaptureRange` and can
fill a caller span from slot zero. Short destinations preserve selection
and excess slots remain untouched. A miss or later failure clears the
requested prefix. Entry cancellation preserves it. Ranges own byte
coordinates and remain usable after later calls or disposal.

`Count` and `CreateMatchCursor` discover nonoverlapping matches. After a
nonempty match, resume at its end. After an empty match, advance one scalar.
An empty match at subject end is emitted once. Cursor aliases share position
and disposal. Use one caller at a time, keep the borrowed memory alive and
dispose a cursor on abandonment. Completion, failure and disposal refund
workspace synchronously. The caller can supply capture slots on each advance.

Replacement, splitting, RTL, capture history and a separate NonBacktracking
mode are outside this subset.

## Interruption and admission

`Utf8RegexPolicy` separates construction limits and timeout from invocation
limits and timeout. Null timeouts mean infinite. `Compile` checks its
construction token before pattern or policy work. Default constructors can
borrow an active construction scope. Major buffers and instructions need
admission before allocation. [Shared construction rules](SPEC.md#construction-preparation-and-caches)

One original token and deadline cover each operation and all cursor advances
and waits. Cooperative cancellation reports the original token. Expiry
throws `RegexMatchTimeoutException` with empty `Input`. Refusal ends the
operation without partial output. Discovery, matching, capture selection and
publication check for interruption. Synchronous calls check again after
refunding workspace and any closed program storage. Proved ASCII runs that
need neither case folding nor line-end rewind check cancellation and the
deadline before each block of at most 64 bytes. This includes brackets
containing only ASCII digits or punctuation under `IgnoreCase`. Discovery can
use the same bounded scan to skip rejected ASCII starts when the first
required atom proves their exclusion.
GNU word and space runs, including their complements and whole words such
as `\b\w+\b`, can use the same bounded ASCII scans. Wider scalars use
fixed predicates. Eligible runs use workspace independent of subject length.
A single terminal word assertion can select an earlier scalar boundary
without storing a retry for every scalar. Ambiguous repetitions and
backreferences retain general execution and its resource limits.
Depth covers live alternatives and capture
dependencies. General capture workspace can grow quadratically in subject
boundaries. It requires working admission, including growth overlap.
Proved direct runs reserve capture workspace for public groups only.

Eligible finite ASCII literal branches can use a bounded compiled proof
for `IsMatch` on longer subjects. Match ranges, Count and capture ranking
use POSIX longest selection. Tokens, deadlines, limits and shared working
admission keep `IsMatch` on its metered path.

POSIX publishes fixed ranges or writes caller-owned slots. Any positive
`MaxResultBytes` admits those outputs. Cursor creation can admit capture
slots for later advances. Caller arrays, decoded text and borrowed subject
bytes fall outside execution-byte limits. Numerical requirements can change
with the pattern and version. [Shared resource rules](SPEC.md#cancellation-deadlines-and-resource-limits)

`ProgramMemoryAllowance` funds covered program storage. An optional working
allowance overrides program funding for workspace only. Funded close rejects
new calls and refunds after admitted calls and cursors finish. Unfunded disposal
is a no-op. Pattern metadata and copied ranges survive close.

[Profile examples and benchmarks](../src/Lokad.Utf8Regex.Posix/README.md)
