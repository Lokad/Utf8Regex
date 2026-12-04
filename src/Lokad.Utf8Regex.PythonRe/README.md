# Lokad.Utf8Regex.PythonRe

A managed implementation of selected CPython 3.13.2 `re` semantics over
`str` for .NET 10 and 11. The adapter requires the exact matching Core
package and uses pinned Unicode 15.1 data.

## Subject text contract

Pass valid UTF-8 and keep borrowed bytes unchanged during use. Validate
external bytes as they become text. Patterns, templates and capture names
have their own checks. Match starts, ends and captures use byte offsets.
[Input and byte bounds](../../docs/SPEC-PYTHONRE.md#subject-text-contract)

## Supported scope

Use `Match` for one anchored result by default. Pass
`Utf8PythonMatchMode.Search` to seek from the start offset, or
`Utf8PythonMatchMode.FullMatch` to require the selected range. For repeated
matches use `Count` or `CreateMatchCursor`. Capture numbers follow opening
order, and `LastIndex` reports the last participating capture to close.
[Operations and result shape](../../docs/SPEC-PYTHONRE.md#operations-and-result-shape)

`Replace` and `Subn` accept byte templates, with the substitution count
available from `Subn`. `SplitRanges` returns segment and captured-separator
ranges. Decode or copy selected bytes in the host for text output. The
profile excludes bytes patterns, LOCALE and `\N{...}` Unicode-name lookup.
[Grammar and parsing](../../docs/SPEC-PYTHONRE.md#grammar-and-parsing)

## Controls and lifetimes

`Utf8RegexPolicy` sets match timeouts and optional depth, working-byte
and result-byte limits. Construction has separate limits and a deadline.
`Compile` also accepts a construction token. Calls and cursor advances
observe cancellation and the original match deadline. A cursor's advance
token applies to that move. [Construction and execution controls](../../docs/SPEC-PYTHONRE.md#construction-and-execution-controls)

Dispose a funded regex when finished. Admitted calls and memory cursors can
finish after close. Cursor aliases share progress and disposal. Dispose an
abandoned cursor and keep the borrowed subject alive and unchanged while
reading published matches. [Cursor and result lifetime](../../docs/SPEC-PYTHONRE.md#cursor-and-result-lifetime)

## Public API

```csharp
using System;
using Lokad.Utf8Regex;
using Lokad.Utf8Regex.PythonRe;

var regex = new Utf8PythonRegex(
    pattern: @"(?P<word>foo)-(?P=word)",
    options: PythonReCompileOptions.None,
    policy: new Utf8RegexPolicy
    {
        MatchTimeout = TimeSpan.FromSeconds(1),
        ResourcePolicy = new()
        {
            MaxDepth = 1024,
            MaxWorkingBytes = 16 * 1024 * 1024,
            MaxResultBytes = 16 * 1024 * 1024
        }
    });

bool isMatch = regex.IsMatch("foo-foo"u8);
var first = regex.Match("xx foo-foo yy"u8, mode: Utf8PythonMatchMode.Search);
int count = regex.Count("foo-foo x foo-foo"u8);
byte[] replaced = regex.Replace("foo-foo x foo-foo"u8, "<\\g<word>>"u8);
using var matches = regex.CreateMatchCursor("foo-foo xx foo-foo"u8.ToArray());
while (matches.MoveNext(out var match))
{
    Console.WriteLine($"{match.Value.StartOffsetInBytes}:{match.Value.EndOffsetInBytes}");
}
Utf8PythonCaptureRange[] parts = regex.SplitRanges("foo-foo xx foo-foo"u8);
```

Use `Match` with caller-owned capture slots for one result. Use the range
cursor for immutable capture snapshots across calls. The caller owns any
collection or decoding of those results.

```csharp
ReadOnlyMemory<byte> subject = System.Text.Encoding.UTF8.GetBytes("é😀");
using var cursor = new Utf8PythonRegex("(?P<scalar>.)").CreateMatchCursor(subject);
while (cursor.MoveNext(out var match))
{
    // The supplementary scalar occupies four bytes and is one match.
    Console.WriteLine(System.Text.Encoding.UTF8.GetString(match.GetValueMemory().Span));
}
```

[Profile specification](../../docs/SPEC-PYTHONRE.md) · [Release notes](../../CHANGELOG.md)

Use `--measure-pythonre-paired-case iteration/finditer-detailed 9` for a focused
paired comparison over already-valid text. Timing includes equivalent requested
output. The benchmark host collects and decodes byte ranges for detailed, structural
and string split results. It composes constant callback replacement over the range
cursor and decodes byte-template replacement when string output is requested.
CPython includes the corresponding coordinate and output conversion. Capture replay
and digest verification run outside those measurements.

<!-- BEGIN GENERATED PYTHONRE BENCHMARKS -->
## Benchmarks

Public PythonRe operations over caller-valid UTF-8, compared with official CPython `re` over an already-decoded `str`. Times are microseconds per operation. The paired pass includes required result materialization and measures after startup and pattern compilation. CPython uses a long-lived worker. Use `--measure-pythonre-case` for focused decode-inclusive and .NET controls.

Tables rank the paired `PythonRe / CPython re` ratio from highest to lowest within each operation group; lower is better. Both displayed times come from the same paired evidence when available. Status retains the paired 95% interval and harness-floor qualification: a point ratio alone does not establish a winner. Unqualified observations appear last without a qualified ratio.

FindAllStrings, FindAllUtf8 and FindAllStringsFromOffset rows are historical measurements of the removed FindAllToUtf8 API. They are no longer refreshed and do not qualify current cursor materialization. Structural rows compose the retained cursor in benchmark host code.

Snapshot SHA-256: `5CDBBE4B9D2C65FC41D50DAD0BA8012A340377617C879E06AA80A15C1765F522`. Catalog SHA-256: `F6BD468373285EBCF911F7BC6EC28FEC18721E9397A5B4C544F3DDCA579BF38F`.

Public Status: `64` managed faster, `0` equivalent, `0` CPython faster, `9` inconclusive, `3` unqualified.

Measured source `9d58b1404fe9`: .NET 11.0.0; CPython 3.13.2. Selective refreshes retain each row's recorded identity.

### Direct matching

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `multiline/search-miss` | `Search` | 0.235 us | 0.288 us | Managed faster | 0.81x |
| `common/date-miss` | `IsMatch` | 0.670 us | 0.842 us | Managed faster | 0.80x |
| `verbose/fullmatch-hit` | `FullMatch` | 0.328 us | 0.415 us | Managed faster | 0.79x |
| `reluctant/search-hit` | `Search` | 0.309 us | 0.471 us | Managed faster | 0.65x |
| `atomic/search-hit` | `Search` | 0.271 us | 0.433 us | Managed faster | 0.63x |
| `backreference/fullmatch-hit` | `FullMatch` | 0.219 us | 0.365 us | Managed faster | 0.60x |
| `common/ip-match` | `IsMatch` | 0.180 us | 0.317 us | Managed faster | 0.57x |
| `lookahead/search-miss` | `Search` | 0.125 us | 0.223 us | Managed faster | 0.56x |
| `possessive/search-hit` | `Search` | 0.242 us | 0.431 us | Managed faster | 0.56x |
| `scoped-inline/search-hit` | `Search` | 0.232 us | 0.419 us | Managed faster | 0.55x |
| `dotall/fullmatch-hit` | `FullMatch` | 0.225 us | 0.413 us | Managed faster | 0.55x |
| `prefix/match` | `Match` | 0.191 us | 0.370 us | Managed faster | 0.52x |
| `lookbehind/search-hit` | `Search` | 0.220 us | 0.443 us | Managed faster | 0.50x |
| `leading-inline/search-hit` | `Search` | 0.219 us | 0.444 us | Managed faster | 0.49x |
| `unicode-category/search-miss` | `Search` | 0.113 us | 0.238 us | Managed faster | 0.48x |
| `ignorecase/search-hit` | `Search` | 0.211 us | 0.464 us | Managed faster | 0.46x |
| `multiline/search-hit` | `Search` | 0.203 us | 0.446 us | Managed faster | 0.45x |
| `alternation/search-miss` | `Search` | 0.114 us | 0.261 us | Managed faster | 0.44x |
| `ignorecase/search-miss` | `Search` | 0.122 us | 0.311 us | Managed faster | 0.39x |
| `greedy/search-miss` | `Search` | 0.083 us | 0.246 us | Managed faster | 0.34x |
| `search-offset/literal-hit` | `SearchFromOffset` | 0.109 us | 0.322 us | Managed faster | 0.34x |
| `unicode-option/search-hit` | `Search` | 0.207 us | 0.640 us | Managed faster | 0.32x |
| `ascii-option/search-hit` | `Search` | 0.130 us | 0.410 us | Managed faster | 0.32x |
| `possessive/search-miss` | `Search` | 0.074 us | 0.234 us | Managed faster | 0.32x |
| `atomic/search-miss` | `Search` | 0.083 us | 0.284 us | Managed faster | 0.29x |
| `lookahead/search-hit` | `Search` | 0.116 us | 0.407 us | Managed faster | 0.28x |
| `unicode-literal/search-miss` | `Search` | 0.082 us | 0.313 us | Managed faster | 0.26x |
| `literal/search-early` | `Search` | 0.078 us | 0.318 us | Managed faster | 0.25x |
| `unicode/fullmatch` | `FullMatch` | 3.747 us | 24.618 us | Managed faster | 0.15x |
| `literal/fullmatch` | `FullMatch` | 0.065 us | 0.463 us | Managed faster | 0.14x |
| `unicode-literal/search-hit` | `Search` | 0.077 us | 0.637 us | Managed faster | 0.12x |
| `supplementary/fullmatch-hit` | `FullMatch` | 0.067 us | 0.602 us | Managed faster | 0.11x |
| `literal/search` | `Search` | 1.080 us | 22.214 us | Managed faster | 0.05x |
| `literal/search-miss` | `Search` | 1.057 us | 21.867 us | Managed faster | 0.05x |
| `literal/ismatch` | `IsMatch` | 1.053 us | 22.070 us | Managed faster | 0.05x |
| `anchor/fullmatch-miss` | `FullMatch` | 0.192 us | 0.206 us | Unqualified | — |
| `backreference/named-fullmatch-miss` | `FullMatch` | 0.221 us | 0.225 us | Unqualified | — |
| `lookbehind/search-miss` | `Search` | 0.224 us | 0.244 us | Unqualified | — |

### Detailed and scalar projections

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `capture/search-detailed` | `SearchDetailed` | 0.614 us | 1.677 us | Inconclusive | 0.36x |

### Count, FindAll, and FindIter

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `count/from-offset` | `CountFromOffset` | 20.657 us | 48.559 us | Managed faster | 0.43x |
| `findall/structural-many` | `FindAllStructural` | 87.467 us | 217.341 us | Managed faster | 0.40x |
| `zero-width/count` | `Count` | 352.547 us | 1,061.783 us | Managed faster | 0.33x |
| `count/empty-progression` | `Count` | 101.568 us | 360.478 us | Managed faster | 0.28x |
| `family/count` | `Count` | 507.321 us | 2,464.776 us | Managed faster | 0.21x |
| `iteration/finditer-detailed` | `FindIterDetailed` | 116.306 us | 639.509 us | Managed faster | 0.18x |
| `unicode/count` | `Count` | 47.922 us | 423.763 us | Managed faster | 0.11x |
| `class-run/count` | `Count` | 257.717 us | 2,692.437 us | Managed faster | 0.10x |
| `count/one` | `Count` | 0.175 us | 1.960 us | Managed faster | 0.09x |
| `count/zero` | `Count` | 0.226 us | 88.445 us | Managed faster | 0.00x |
| `finditer/zero-detailed` | `FindIterDetailed` | 0.243 us | 141.156 us | Managed faster | 0.00x |

### Replace and Subn

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `replacement/limited-string` | `ReplaceStringLimited` | 0.924 us | 0.445 us | Inconclusive | 2.11x |
| `replacement/empty-progression-string` | `ReplaceString` | 20.293 us | 23.263 us | Managed faster | 0.87x |
| `replacement/named-template-string` | `ReplaceString` | 0.728 us | 0.894 us | Managed faster | 0.81x |
| `replacement/unmatched-template-string` | `ReplaceString` | 38.138 us | 46.992 us | Managed faster | 0.81x |
| `replacement/fixed-string` | `ReplaceString` | 140.321 us | 173.624 us | Managed faster | 0.81x |
| `replacement/subn-string` | `SubnString` | 70.721 us | 88.736 us | Managed faster | 0.79x |
| `replacement/fixed-utf8` | `ReplaceUtf8` | 131.796 us | 174.420 us | Managed faster | 0.75x |
| `replacement/subn-utf8` | `SubnUtf8` | 65.726 us | 89.358 us | Managed faster | 0.74x |
| `replacement/evaluator-string` | `SubnEvaluatorString` | 184.475 us | 266.707 us | Managed faster | 0.69x |
| `replacement/evaluator-utf8` | `SubnEvaluatorUtf8` | 180.776 us | 267.228 us | Managed faster | 0.68x |
| `replacement/evaluator-replace-string` | `ReplaceEvaluatorString` | 46.564 us | 69.370 us | Managed faster | 0.67x |
| `replacement/no-match-string` | `ReplaceString` | 1.575 us | 2.369 us | Inconclusive | 0.66x |
| `replacement/one-template-string` | `ReplaceString` | 1.715 us | 16,041.449 us | Inconclusive | 0.00x |

### Split

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `split/limited` | `SplitStringsLimited` | 0.655 us | 0.519 us | Inconclusive | 1.26x |
| `split/captures` | `SplitStrings` | 257.884 us | 261.190 us | Inconclusive | 0.99x |
| `split/zero-width` | `SplitStrings` | 64.996 us | 66.031 us | Inconclusive | 0.99x |
| `split/unicode` | `SplitStrings` | 36.710 us | 44.485 us | Managed faster | 0.82x |
| `split/optional-capture` | `SplitStrings` | 54.274 us | 81.180 us | Managed faster | 0.67x |
| `split/no-captures` | `SplitStrings` | 104.693 us | 222.100 us | Managed faster | 0.47x |
| `split/detailed` | `SplitDetailed` | 59.898 us | 133.496 us | Managed faster | 0.45x |
| `split/one-separator` | `SplitStrings` | 0.581 us | 11.708 us | Inconclusive | 0.05x |
| `split/no-separator` | `SplitStrings` | 0.799 us | 24.705 us | Inconclusive | 0.03x |

### Real-corpus workloads

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `corpus/sherlock-ru` | `Count` | 70.622 us | 391.243 us | Managed faster | 0.18x |
| `corpus/code-declarations` | `Count` | 74.492 us | 617.006 us | Managed faster | 0.12x |
| `corpus/code-log-methods` | `Count` | 33.902 us | 576.985 us | Managed faster | 0.06x |
| `corpus/mail-email-count` | `Count` | 937.133 us | 352,497.956 us | Managed faster | 0.00x |

<details>
<summary>Qualification, allocations and lifecycle evidence</summary>

The full snapshot retains per-row confidence intervals, exclusion reasons, exact input/source/binary identities, allocation probes, CPython operation owners and managed routes. Finite limits and retained-output costs are separate from these ordinary rows.

- `anchor/fullmatch-miss`: Removable harness floors are 0.22 %/16.33 % of the lanes.
- `backreference/named-fullmatch-miss`: Removable harness floors are 0.19 %/15.01 % of the lanes.
- `lookbehind/search-miss`: Removable harness floors are 0.22 %/13.85 % of the lanes.

### Construction and first call

Contextual uncached-construction throughput, separate from warm Status. Values include managed-thread allocations where measured; CPython uses its compiler directly to bypass the compile cache.
These recorded construction-only rows include former metadata-array copies and PythonRe's duplicate name table. Current lifecycle consumers read capture counts and use canonical scalar names; historical figures do not qualify that revised work.

| Family | PythonRe construction | CPython compile | PythonRe first search | CPython first search |
| --- | ---: | ---: | ---: | ---: |
| `captured` | 73.819 us / 16,881 B | 60.427 us | 74.966 us / 16,913 B | 60.582 us |
| `fallback` | 161.144 us / 21,297 B | 42.270 us | 100.078 us / 21,297 B | 42.178 us |
| `literal` | 36.794 us / 7,553 B | 23.979 us | 32.681 us / 7,553 B | 24.610 us |
| `unicode` | 15.628 us / 9,929 B | 36.637 us | 14.438 us / 9,929 B | 36.719 us |

### Scaling evidence

Bounded families vary one dimension with equivalent results. Fit gates describe local trends, not implementation winners; full paired samples, allocations and uncertainty remain in the snapshot.

| Family | Dimension | Points | Fit gate |
| --- | --- | ---: | --- |
| `candidate-position` | candidate byte position | 4 | Reject |
| `capture-count` | capture group count | 4 | Reject |
| `input-length` | UTF-8 input bytes | 4 | Reject |
| `match-count` | discovered match count | 4 | Reject |
| `output-growth` | replacement output UTF-8 bytes | 4 | Reject |
| `unicode-coordinate-density` | UTF-8 bytes per scalar | 4 | Reject |
| `zero-width-progression` | zero-width-aware result count | 4 | Reject |

Regenerate these tables with `--rewrite-pythonre-benchmark-markdown`; validate with `--verify-pythonre-benchmark-markdown`. Use `--verify-pythonre-scaling` for full scaling evidence and `--emit-pythonre-priority-report` for gap details through the repository benchmark script.

</details>
<!-- END GENERATED PYTHONRE BENCHMARKS -->
