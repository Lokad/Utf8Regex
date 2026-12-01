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

Snapshot SHA-256: `502CB62DDB16FB931689A1FD71D8BD9548F654E191917E254C575AF280F91E83`. Catalog SHA-256: `F6BD468373285EBCF911F7BC6EC28FEC18721E9397A5B4C544F3DDCA579BF38F`.

Public Status: `66` managed faster, `0` equivalent, `0` CPython faster, `7` inconclusive, `3` unqualified.

Measured source `0c364d11ec19`: .NET 11.0.0; CPython 3.13.2. Selective refreshes retain each row's recorded identity.

### Direct matching

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `multiline/search-miss` | `Search` | 0.234 us | 0.287 us | Managed faster | 0.81x |
| `verbose/fullmatch-hit` | `FullMatch` | 0.338 us | 0.418 us | Managed faster | 0.81x |
| `common/date-miss` | `IsMatch` | 0.661 us | 0.850 us | Managed faster | 0.78x |
| `reluctant/search-hit` | `Search` | 0.313 us | 0.476 us | Managed faster | 0.65x |
| `backreference/fullmatch-hit` | `FullMatch` | 0.223 us | 0.369 us | Managed faster | 0.61x |
| `atomic/search-hit` | `Search` | 0.256 us | 0.431 us | Managed faster | 0.59x |
| `lookahead/search-miss` | `Search` | 0.127 us | 0.223 us | Managed faster | 0.57x |
| `common/ip-match` | `IsMatch` | 0.173 us | 0.318 us | Managed faster | 0.55x |
| `dotall/fullmatch-hit` | `FullMatch` | 0.228 us | 0.418 us | Managed faster | 0.54x |
| `scoped-inline/search-hit` | `Search` | 0.222 us | 0.412 us | Managed faster | 0.54x |
| `possessive/search-hit` | `Search` | 0.228 us | 0.431 us | Managed faster | 0.53x |
| `prefix/match` | `Match` | 0.184 us | 0.373 us | Managed faster | 0.49x |
| `unicode-category/search-miss` | `Search` | 0.111 us | 0.236 us | Managed faster | 0.47x |
| `multiline/search-hit` | `Search` | 0.206 us | 0.441 us | Managed faster | 0.47x |
| `lookbehind/search-hit` | `Search` | 0.206 us | 0.450 us | Managed faster | 0.46x |
| `leading-inline/search-hit` | `Search` | 0.209 us | 0.462 us | Managed faster | 0.46x |
| `ignorecase/search-hit` | `Search` | 0.215 us | 0.478 us | Managed faster | 0.45x |
| `alternation/search-miss` | `Search` | 0.111 us | 0.260 us | Managed faster | 0.42x |
| `ignorecase/search-miss` | `Search` | 0.125 us | 0.312 us | Managed faster | 0.40x |
| `search-offset/literal-hit` | `SearchFromOffset` | 0.110 us | 0.319 us | Managed faster | 0.34x |
| `greedy/search-miss` | `Search` | 0.082 us | 0.245 us | Managed faster | 0.33x |
| `unicode-option/search-hit` | `Search` | 0.210 us | 0.640 us | Managed faster | 0.33x |
| `possessive/search-miss` | `Search` | 0.072 us | 0.234 us | Managed faster | 0.31x |
| `ascii-option/search-hit` | `Search` | 0.130 us | 0.424 us | Managed faster | 0.31x |
| `lookahead/search-hit` | `Search` | 0.117 us | 0.409 us | Managed faster | 0.29x |
| `atomic/search-miss` | `Search` | 0.082 us | 0.288 us | Managed faster | 0.28x |
| `unicode-literal/search-miss` | `Search` | 0.080 us | 0.314 us | Managed faster | 0.26x |
| `literal/search-early` | `Search` | 0.075 us | 0.329 us | Managed faster | 0.23x |
| `literal/fullmatch` | `FullMatch` | 0.062 us | 0.451 us | Managed faster | 0.14x |
| `unicode/fullmatch` | `FullMatch` | 3.346 us | 26.066 us | Managed faster | 0.13x |
| `unicode-literal/search-hit` | `Search` | 0.078 us | 0.643 us | Managed faster | 0.12x |
| `supplementary/fullmatch-hit` | `FullMatch` | 0.063 us | 0.599 us | Managed faster | 0.11x |
| `literal/search-miss` | `Search` | 1.062 us | 22.055 us | Managed faster | 0.05x |
| `literal/search` | `Search` | 1.068 us | 22.323 us | Managed faster | 0.05x |
| `literal/ismatch` | `IsMatch` | 1.056 us | 22.182 us | Managed faster | 0.05x |
| `anchor/fullmatch-miss` | `FullMatch` | 0.195 us | 0.208 us | Unqualified | — |
| `backreference/named-fullmatch-miss` | `FullMatch` | 0.220 us | 0.224 us | Unqualified | — |
| `lookbehind/search-miss` | `Search` | 0.208 us | 0.242 us | Unqualified | — |

### Detailed and scalar projections

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `capture/search-detailed` | `SearchDetailed` | 0.605 us | 1.703 us | Managed faster | 0.36x |

### Count, FindAll, and FindIter

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `count/from-offset` | `CountFromOffset` | 20.685 us | 49.701 us | Managed faster | 0.41x |
| `findall/structural-many` | `FindAllStructural` | 87.125 us | 218.173 us | Managed faster | 0.40x |
| `zero-width/count` | `Count` | 389.221 us | 1,088.674 us | Managed faster | 0.36x |
| `count/empty-progression` | `Count` | 102.100 us | 363.862 us | Managed faster | 0.28x |
| `family/count` | `Count` | 469.551 us | 2,478.711 us | Managed faster | 0.19x |
| `iteration/finditer-detailed` | `FindIterDetailed` | 114.976 us | 630.111 us | Managed faster | 0.18x |
| `unicode/count` | `Count` | 47.650 us | 427.028 us | Managed faster | 0.11x |
| `class-run/count` | `Count` | 259.834 us | 2,539.282 us | Managed faster | 0.10x |
| `count/one` | `Count` | 0.188 us | 1.942 us | Managed faster | 0.10x |
| `count/zero` | `Count` | 0.207 us | 89.427 us | Managed faster | 0.00x |
| `finditer/zero-detailed` | `FindIterDetailed` | 0.242 us | 141.989 us | Managed faster | 0.00x |

### Replace and Subn

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `replacement/limited-string` | `ReplaceStringLimited` | 0.940 us | 0.464 us | Inconclusive | 2.01x |
| `replacement/empty-progression-string` | `ReplaceString` | 20.411 us | 23.303 us | Managed faster | 0.88x |
| `replacement/fixed-string` | `ReplaceString` | 140.820 us | 173.327 us | Managed faster | 0.81x |
| `replacement/unmatched-template-string` | `ReplaceString` | 37.578 us | 46.412 us | Managed faster | 0.81x |
| `replacement/subn-string` | `SubnString` | 71.177 us | 89.448 us | Managed faster | 0.79x |
| `replacement/evaluator-replace-string` | `ReplaceEvaluatorString` | 48.145 us | 62.249 us | Managed faster | 0.77x |
| `replacement/named-template-string` | `ReplaceString` | 0.725 us | 0.941 us | Managed faster | 0.77x |
| `replacement/fixed-utf8` | `ReplaceUtf8` | 132.067 us | 174.263 us | Managed faster | 0.76x |
| `replacement/subn-utf8` | `SubnUtf8` | 65.328 us | 88.486 us | Managed faster | 0.74x |
| `replacement/evaluator-string` | `SubnEvaluatorString` | 190.322 us | 272.317 us | Managed faster | 0.70x |
| `replacement/evaluator-utf8` | `SubnEvaluatorUtf8` | 189.630 us | 274.008 us | Managed faster | 0.69x |
| `replacement/no-match-string` | `ReplaceString` | 1.614 us | 2.356 us | Inconclusive | 0.68x |
| `replacement/one-template-string` | `ReplaceString` | 1.654 us | 16,023.384 us | Inconclusive | 0.00x |

### Split

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `split/limited` | `SplitStringsLimited` | 0.618 us | 0.557 us | Inconclusive | 1.11x |
| `split/captures` | `SplitStrings` | 256.591 us | 259.528 us | Inconclusive | 0.98x |
| `split/unicode` | `SplitStrings` | 37.426 us | 38.924 us | Managed faster | 0.96x |
| `split/zero-width` | `SplitStrings` | 66.823 us | 75.644 us | Managed faster | 0.89x |
| `split/optional-capture` | `SplitStrings` | 52.165 us | 82.463 us | Managed faster | 0.63x |
| `split/detailed` | `SplitDetailed` | 60.305 us | 133.050 us | Managed faster | 0.45x |
| `split/no-captures` | `SplitStrings` | 104.027 us | 229.772 us | Managed faster | 0.45x |
| `split/one-separator` | `SplitStrings` | 0.605 us | 11.794 us | Inconclusive | 0.05x |
| `split/no-separator` | `SplitStrings` | 0.786 us | 24.474 us | Inconclusive | 0.03x |

### Real-corpus workloads

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `corpus/sherlock-ru` | `Count` | 68.210 us | 391.227 us | Managed faster | 0.17x |
| `corpus/code-declarations` | `Count` | 77.327 us | 616.274 us | Managed faster | 0.13x |
| `corpus/code-log-methods` | `Count` | 33.124 us | 570.769 us | Managed faster | 0.06x |
| `corpus/mail-email-count` | `Count` | 951.213 us | 348,448.773 us | Managed faster | 0.00x |

<details>
<summary>Qualification, allocations and lifecycle evidence</summary>

The full snapshot retains per-row confidence intervals, exclusion reasons, exact input/source/binary identities, allocation probes, CPython operation owners and managed routes. Finite limits and retained-output costs are separate from these ordinary rows.

- `anchor/fullmatch-miss`: Removable harness floors are 0.22 %/16.40 % of the lanes.
- `backreference/named-fullmatch-miss`: Removable harness floors are 0.18 %/15.14 % of the lanes.
- `lookbehind/search-miss`: Removable harness floors are 0.21 %/13.51 % of the lanes.

### Construction and first call

Contextual uncached-construction throughput, separate from warm Status. Values include managed-thread allocations where measured; CPython uses its compiler directly to bypass the compile cache.
These recorded construction-only rows include former metadata-array copies and PythonRe's duplicate name table. Current lifecycle consumers read capture counts and use canonical scalar names; historical figures do not qualify that revised work.

| Family | PythonRe construction | CPython compile | PythonRe first search | CPython first search |
| --- | ---: | ---: | ---: | ---: |
| `captured` | 74.091 us / 18,961 B | 58.958 us | 76.047 us / 18,993 B | 57.053 us |
| `fallback` | 99.994 us / 24,617 B | 40.775 us | 99.347 us / 24,617 B | 41.026 us |
| `literal` | 43.978 us / 7,921 B | 24.440 us | 40.903 us / 7,921 B | 24.359 us |
| `unicode` | 32.572 us / 10,505 B | 35.079 us | 16.722 us / 10,505 B | 36.089 us |

### Scaling evidence

Bounded families vary one dimension with equivalent results. Fit gates describe local trends, not implementation winners; full paired samples, allocations and uncertainty remain in the snapshot.

| Family | Dimension | Points | Fit gate |
| --- | --- | ---: | --- |
| `candidate-position` | candidate byte position | 4 | Pass |
| `capture-count` | capture group count | 4 | Reject |
| `input-length` | UTF-8 input bytes | 4 | Reject |
| `match-count` | discovered match count | 4 | Pass |
| `output-growth` | replacement output UTF-8 bytes | 4 | Pass |
| `unicode-coordinate-density` | UTF-8 bytes per scalar | 4 | Pass |
| `zero-width-progression` | zero-width-aware result count | 4 | Reject |

Regenerate these tables with `--rewrite-pythonre-benchmark-markdown`; validate with `--verify-pythonre-benchmark-markdown`. Use `--verify-pythonre-scaling` for full scaling evidence and `--emit-pythonre-priority-report` for gap details through the repository benchmark script.

</details>
<!-- END GENERATED PYTHONRE BENCHMARKS -->
