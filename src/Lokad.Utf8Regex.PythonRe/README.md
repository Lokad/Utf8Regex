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

Snapshot SHA-256: `80488DA9B5838488295DC8B3F814E01F397683A1B8D96B4FBD1FFA2C7DF1DC95`. Catalog SHA-256: `F6BD468373285EBCF911F7BC6EC28FEC18721E9397A5B4C544F3DDCA579BF38F`.

Public Status: `64` managed faster, `0` equivalent, `2` CPython faster, `7` inconclusive, `3` unqualified.

Measured source `d2a5eedf60c4`: .NET 11.0.0; CPython 3.13.2. Selective refreshes retain each row's recorded identity.

### Direct matching

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `multiline/search-miss` | `Search` | 0.239 us | 0.291 us | Managed faster | 0.82x |
| `common/date-miss` | `IsMatch` | 0.659 us | 0.857 us | Managed faster | 0.77x |
| `verbose/fullmatch-hit` | `FullMatch` | 0.326 us | 0.427 us | Managed faster | 0.77x |
| `reluctant/search-hit` | `Search` | 0.316 us | 0.466 us | Managed faster | 0.68x |
| `atomic/search-hit` | `Search` | 0.274 us | 0.439 us | Managed faster | 0.63x |
| `backreference/fullmatch-hit` | `FullMatch` | 0.223 us | 0.376 us | Managed faster | 0.59x |
| `lookahead/search-miss` | `Search` | 0.128 us | 0.223 us | Managed faster | 0.58x |
| `possessive/search-hit` | `Search` | 0.250 us | 0.434 us | Managed faster | 0.58x |
| `common/ip-match` | `IsMatch` | 0.185 us | 0.325 us | Managed faster | 0.57x |
| `scoped-inline/search-hit` | `Search` | 0.235 us | 0.424 us | Managed faster | 0.55x |
| `dotall/fullmatch-hit` | `FullMatch` | 0.234 us | 0.439 us | Managed faster | 0.54x |
| `prefix/match` | `Match` | 0.194 us | 0.395 us | Managed faster | 0.49x |
| `unicode-category/search-miss` | `Search` | 0.116 us | 0.242 us | Managed faster | 0.48x |
| `multiline/search-hit` | `Search` | 0.213 us | 0.447 us | Managed faster | 0.48x |
| `ignorecase/search-hit` | `Search` | 0.221 us | 0.469 us | Managed faster | 0.47x |
| `leading-inline/search-hit` | `Search` | 0.219 us | 0.467 us | Managed faster | 0.47x |
| `lookbehind/search-hit` | `Search` | 0.211 us | 0.458 us | Managed faster | 0.46x |
| `alternation/search-miss` | `Search` | 0.111 us | 0.265 us | Managed faster | 0.42x |
| `ignorecase/search-miss` | `Search` | 0.131 us | 0.318 us | Managed faster | 0.41x |
| `greedy/search-miss` | `Search` | 0.088 us | 0.246 us | Managed faster | 0.36x |
| `search-offset/literal-hit` | `SearchFromOffset` | 0.112 us | 0.319 us | Managed faster | 0.35x |
| `unicode-option/search-hit` | `Search` | 0.220 us | 0.654 us | Managed faster | 0.34x |
| `possessive/search-miss` | `Search` | 0.076 us | 0.237 us | Managed faster | 0.32x |
| `ascii-option/search-hit` | `Search` | 0.136 us | 0.426 us | Managed faster | 0.32x |
| `atomic/search-miss` | `Search` | 0.088 us | 0.290 us | Managed faster | 0.30x |
| `lookahead/search-hit` | `Search` | 0.120 us | 0.414 us | Managed faster | 0.29x |
| `unicode-literal/search-miss` | `Search` | 0.080 us | 0.317 us | Managed faster | 0.25x |
| `literal/search-early` | `Search` | 0.079 us | 0.318 us | Managed faster | 0.25x |
| `literal/fullmatch` | `FullMatch` | 0.068 us | 0.470 us | Managed faster | 0.15x |
| `unicode/fullmatch` | `FullMatch` | 3.356 us | 26.637 us | Managed faster | 0.13x |
| `unicode-literal/search-hit` | `Search` | 0.075 us | 0.643 us | Managed faster | 0.12x |
| `supplementary/fullmatch-hit` | `FullMatch` | 0.064 us | 0.612 us | Managed faster | 0.11x |
| `literal/search` | `Search` | 1.101 us | 22.665 us | Managed faster | 0.05x |
| `literal/ismatch` | `IsMatch` | 1.072 us | 22.179 us | Managed faster | 0.05x |
| `literal/search-miss` | `Search` | 1.063 us | 22.191 us | Managed faster | 0.05x |
| `anchor/fullmatch-miss` | `FullMatch` | 0.200 us | 0.210 us | Unqualified | — |
| `backreference/named-fullmatch-miss` | `FullMatch` | 0.220 us | 0.227 us | Unqualified | — |
| `lookbehind/search-miss` | `Search` | 0.221 us | 0.249 us | Unqualified | — |

### Detailed and scalar projections

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `capture/search-detailed` | `SearchDetailed` | 0.618 us | 1.661 us | Managed faster | 0.37x |

### Count, FindAll, and FindIter

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `count/from-offset` | `CountFromOffset` | 21.429 us | 49.376 us | Managed faster | 0.43x |
| `findall/structural-many` | `FindAllStructural` | 86.925 us | 222.147 us | Managed faster | 0.39x |
| `zero-width/count` | `Count` | 369.079 us | 1,085.475 us | Managed faster | 0.34x |
| `count/empty-progression` | `Count` | 103.347 us | 366.551 us | Managed faster | 0.28x |
| `family/count` | `Count` | 565.017 us | 2,507.405 us | Managed faster | 0.23x |
| `iteration/finditer-detailed` | `FindIterDetailed` | 115.031 us | 639.147 us | Managed faster | 0.18x |
| `unicode/count` | `Count` | 48.109 us | 427.939 us | Managed faster | 0.11x |
| `count/one` | `Count` | 0.191 us | 1.969 us | Managed faster | 0.10x |
| `class-run/count` | `Count` | 247.990 us | 2,661.310 us | Managed faster | 0.09x |
| `count/zero` | `Count` | 0.251 us | 90.507 us | Managed faster | 0.00x |
| `finditer/zero-detailed` | `FindIterDetailed` | 0.242 us | 141.526 us | Managed faster | 0.00x |

### Replace and Subn

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `replacement/limited-string` | `ReplaceStringLimited` | 0.973 us | 0.475 us | Inconclusive | 2.05x |
| `replacement/empty-progression-string` | `ReplaceString` | 21.232 us | 23.270 us | Managed faster | 0.91x |
| `replacement/unmatched-template-string` | `ReplaceString` | 39.804 us | 47.505 us | Managed faster | 0.84x |
| `replacement/fixed-string` | `ReplaceString` | 142.795 us | 177.336 us | Managed faster | 0.81x |
| `replacement/named-template-string` | `ReplaceString` | 0.739 us | 0.933 us | Inconclusive | 0.79x |
| `replacement/subn-string` | `SubnString` | 71.463 us | 91.370 us | Managed faster | 0.78x |
| `replacement/evaluator-replace-string` | `ReplaceEvaluatorString` | 49.006 us | 63.507 us | Managed faster | 0.77x |
| `replacement/fixed-utf8` | `ReplaceUtf8` | 133.550 us | 176.272 us | Managed faster | 0.76x |
| `replacement/subn-utf8` | `SubnUtf8` | 66.731 us | 89.536 us | Managed faster | 0.75x |
| `replacement/evaluator-string` | `SubnEvaluatorString` | 193.684 us | 274.359 us | Managed faster | 0.70x |
| `replacement/evaluator-utf8` | `SubnEvaluatorUtf8` | 189.100 us | 274.261 us | Managed faster | 0.70x |
| `replacement/no-match-string` | `ReplaceString` | 1.635 us | 2.391 us | Inconclusive | 0.69x |
| `replacement/one-template-string` | `ReplaceString` | 1.753 us | 16,280.768 us | Inconclusive | 0.00x |

### Split

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `split/limited` | `SplitStringsLimited` | 0.676 us | 0.568 us | Inconclusive | 1.22x |
| `split/unicode` | `SplitStrings` | 42.618 us | 39.083 us | CPython faster | 1.09x |
| `split/captures` | `SplitStrings` | 277.477 us | 266.928 us | CPython faster | 1.05x |
| `split/zero-width` | `SplitStrings` | 66.794 us | 76.857 us | Managed faster | 0.87x |
| `split/optional-capture` | `SplitStrings` | 52.554 us | 82.069 us | Managed faster | 0.64x |
| `split/detailed` | `SplitDetailed` | 60.414 us | 134.630 us | Managed faster | 0.45x |
| `split/no-captures` | `SplitStrings` | 101.864 us | 229.430 us | Managed faster | 0.44x |
| `split/one-separator` | `SplitStrings` | 0.614 us | 11.995 us | Inconclusive | 0.05x |
| `split/no-separator` | `SplitStrings` | 0.804 us | 24.562 us | Inconclusive | 0.03x |

### Real-corpus workloads

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `corpus/sherlock-ru` | `Count` | 69.772 us | 398.373 us | Managed faster | 0.18x |
| `corpus/code-declarations` | `Count` | 75.463 us | 619.515 us | Managed faster | 0.12x |
| `corpus/code-log-methods` | `Count` | 53.774 us | 580.786 us | Managed faster | 0.09x |
| `corpus/mail-email-count` | `Count` | 973.573 us | 355,108.135 us | Managed faster | 0.00x |

<details>
<summary>Qualification, allocations and lifecycle evidence</summary>

The full snapshot retains per-row confidence intervals, exclusion reasons, exact input/source/binary identities, allocation probes, CPython operation owners and managed routes. Finite limits and retained-output costs are separate from these ordinary rows.

- `anchor/fullmatch-miss`: Removable harness floors are 0.21 %/16.12 % of the lanes.
- `backreference/named-fullmatch-miss`: Removable harness floors are 0.18 %/14.92 % of the lanes.
- `lookbehind/search-miss`: Removable harness floors are 0.18 %/13.58 % of the lanes.

### Construction and first call

Contextual uncached-construction throughput, separate from warm Status. Values include managed-thread allocations where measured; CPython uses its compiler directly to bypass the compile cache.
These recorded construction-only rows include former metadata-array copies and PythonRe's duplicate name table. Current lifecycle consumers read capture counts and use canonical scalar names; historical figures do not qualify that revised work.

| Family | PythonRe construction | CPython compile | PythonRe first search | CPython first search |
| --- | ---: | ---: | ---: | ---: |
| `captured` | 92.353 us / 32,153 B | 62.110 us | 92.431 us / 32,185 B | 62.506 us |
| `fallback` | 117.172 us / 33,313 B | 42.366 us | 109.494 us / 33,313 B | 42.951 us |
| `literal` | 54.731 us / 11,353 B | 24.683 us | 54.056 us / 11,353 B | 25.539 us |
| `unicode` | 49.494 us / 14,025 B | 36.712 us | 33.809 us / 14,025 B | 36.787 us |

### Scaling evidence

Bounded families vary one dimension with equivalent results. Fit gates describe local trends, not implementation winners; full paired samples, allocations and uncertainty remain in the snapshot.

| Family | Dimension | Points | Fit gate |
| --- | --- | ---: | --- |
| `candidate-position` | candidate byte position | 4 | Pass |
| `capture-count` | capture group count | 4 | Reject |
| `input-length` | UTF-8 input bytes | 4 | Reject |
| `match-count` | discovered match count | 4 | Pass |
| `output-growth` | replacement output UTF-8 bytes | 4 | Reject |
| `unicode-coordinate-density` | UTF-8 bytes per scalar | 4 | Reject |
| `zero-width-progression` | zero-width-aware result count | 4 | Reject |

Regenerate these tables with `--rewrite-pythonre-benchmark-markdown`; validate with `--verify-pythonre-benchmark-markdown`. Use `--verify-pythonre-scaling` for full scaling evidence and `--emit-pythonre-priority-report` for gap details through the repository benchmark script.

</details>
<!-- END GENERATED PYTHONRE BENCHMARKS -->
