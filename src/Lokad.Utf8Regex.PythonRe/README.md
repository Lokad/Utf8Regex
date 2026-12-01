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

Snapshot SHA-256: `A96EEF7A68D209B3554A9F9BA41534115AEC4588E9F47CC9D187D36D84460F13`. Catalog SHA-256: `F6BD468373285EBCF911F7BC6EC28FEC18721E9397A5B4C544F3DDCA579BF38F`.

Public Status: `63` managed faster, `0` equivalent, `1` CPython faster, `8` inconclusive, `4` unqualified.

Measured source `44376dbb5b33`: .NET 11.0.0; CPython 3.13.2. Selective refreshes retain each row's recorded identity.

### Direct matching

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `common/date-miss` | `IsMatch` | 0.727 us | 0.855 us | Managed faster | 0.85x |
| `verbose/fullmatch-hit` | `FullMatch` | 0.342 us | 0.417 us | Managed faster | 0.82x |
| `reluctant/search-hit` | `Search` | 0.325 us | 0.475 us | Managed faster | 0.68x |
| `common/ip-match` | `IsMatch` | 0.209 us | 0.323 us | Managed faster | 0.65x |
| `atomic/search-hit` | `Search` | 0.270 us | 0.449 us | Managed faster | 0.60x |
| `backreference/fullmatch-hit` | `FullMatch` | 0.224 us | 0.371 us | Managed faster | 0.60x |
| `possessive/search-hit` | `Search` | 0.250 us | 0.436 us | Managed faster | 0.57x |
| `lookahead/search-miss` | `Search` | 0.127 us | 0.227 us | Managed faster | 0.56x |
| `scoped-inline/search-hit` | `Search` | 0.235 us | 0.417 us | Managed faster | 0.56x |
| `dotall/fullmatch-hit` | `FullMatch` | 0.230 us | 0.419 us | Managed faster | 0.55x |
| `prefix/match` | `Match` | 0.192 us | 0.367 us | Managed faster | 0.52x |
| `unicode-category/search-miss` | `Search` | 0.115 us | 0.238 us | Managed faster | 0.48x |
| `multiline/search-hit` | `Search` | 0.214 us | 0.454 us | Managed faster | 0.47x |
| `leading-inline/search-hit` | `Search` | 0.214 us | 0.456 us | Managed faster | 0.47x |
| `lookbehind/search-hit` | `Search` | 0.214 us | 0.469 us | Managed faster | 0.46x |
| `ignorecase/search-hit` | `Search` | 0.217 us | 0.493 us | Managed faster | 0.44x |
| `alternation/search-miss` | `Search` | 0.109 us | 0.259 us | Managed faster | 0.42x |
| `ignorecase/search-miss` | `Search` | 0.126 us | 0.316 us | Managed faster | 0.40x |
| `greedy/search-miss` | `Search` | 0.085 us | 0.245 us | Managed faster | 0.35x |
| `search-offset/literal-hit` | `SearchFromOffset` | 0.110 us | 0.319 us | Managed faster | 0.35x |
| `unicode-option/search-hit` | `Search` | 0.216 us | 0.647 us | Managed faster | 0.34x |
| `ascii-option/search-hit` | `Search` | 0.138 us | 0.418 us | Managed faster | 0.33x |
| `possessive/search-miss` | `Search` | 0.077 us | 0.244 us | Managed faster | 0.31x |
| `atomic/search-miss` | `Search` | 0.086 us | 0.288 us | Managed faster | 0.30x |
| `lookahead/search-hit` | `Search` | 0.118 us | 0.422 us | Managed faster | 0.28x |
| `unicode-literal/search-miss` | `Search` | 0.082 us | 0.314 us | Managed faster | 0.26x |
| `literal/search-early` | `Search` | 0.081 us | 0.329 us | Managed faster | 0.25x |
| `literal/fullmatch` | `FullMatch` | 0.066 us | 0.453 us | Managed faster | 0.15x |
| `unicode/fullmatch` | `FullMatch` | 3.585 us | 26.298 us | Managed faster | 0.14x |
| `unicode-literal/search-hit` | `Search` | 0.079 us | 0.636 us | Managed faster | 0.12x |
| `supplementary/fullmatch-hit` | `FullMatch` | 0.067 us | 0.604 us | Managed faster | 0.11x |
| `literal/search` | `Search` | 1.096 us | 22.630 us | Managed faster | 0.05x |
| `literal/search-miss` | `Search` | 1.058 us | 21.998 us | Managed faster | 0.05x |
| `literal/ismatch` | `IsMatch` | 1.062 us | 22.144 us | Managed faster | 0.05x |
| `anchor/fullmatch-miss` | `FullMatch` | 0.199 us | 0.206 us | Unqualified | — |
| `backreference/named-fullmatch-miss` | `FullMatch` | 0.228 us | 0.226 us | Unqualified | — |
| `lookbehind/search-miss` | `Search` | 0.232 us | 0.247 us | Unqualified | — |
| `multiline/search-miss` | `Search` | 0.254 us | 0.289 us | Unqualified | — |

### Detailed and scalar projections

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `capture/search-detailed` | `SearchDetailed` | 0.600 us | 1.651 us | Managed faster | 0.36x |

### Count, FindAll, and FindIter

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `count/from-offset` | `CountFromOffset` | 21.211 us | 49.278 us | Managed faster | 0.43x |
| `findall/structural-many` | `FindAllStructural` | 88.313 us | 220.508 us | Managed faster | 0.40x |
| `zero-width/count` | `Count` | 396.920 us | 1,099.683 us | Managed faster | 0.36x |
| `count/empty-progression` | `Count` | 105.054 us | 362.822 us | Managed faster | 0.29x |
| `family/count` | `Count` | 466.332 us | 2,460.994 us | Managed faster | 0.19x |
| `iteration/finditer-detailed` | `FindIterDetailed` | 116.467 us | 636.726 us | Managed faster | 0.18x |
| `unicode/count` | `Count` | 47.225 us | 418.519 us | Managed faster | 0.11x |
| `class-run/count` | `Count` | 265.466 us | 2,579.929 us | Managed faster | 0.10x |
| `count/one` | `Count` | 0.191 us | 1.971 us | Managed faster | 0.10x |
| `count/zero` | `Count` | 0.249 us | 90.756 us | Managed faster | 0.00x |
| `finditer/zero-detailed` | `FindIterDetailed` | 0.235 us | 141.713 us | Managed faster | 0.00x |

### Replace and Subn

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `replacement/limited-string` | `ReplaceStringLimited` | 0.991 us | 0.475 us | Inconclusive | 2.10x |
| `replacement/empty-progression-string` | `ReplaceString` | 20.421 us | 23.211 us | Managed faster | 0.88x |
| `replacement/unmatched-template-string` | `ReplaceString` | 39.229 us | 47.498 us | Managed faster | 0.83x |
| `replacement/fixed-string` | `ReplaceString` | 142.651 us | 173.469 us | Managed faster | 0.82x |
| `replacement/subn-string` | `SubnString` | 71.640 us | 90.638 us | Managed faster | 0.79x |
| `replacement/named-template-string` | `ReplaceString` | 0.730 us | 0.929 us | Managed faster | 0.78x |
| `replacement/fixed-utf8` | `ReplaceUtf8` | 132.337 us | 176.739 us | Managed faster | 0.75x |
| `replacement/evaluator-string` | `SubnEvaluatorString` | 186.026 us | 249.463 us | Managed faster | 0.74x |
| `replacement/subn-utf8` | `SubnUtf8` | 65.925 us | 89.522 us | Managed faster | 0.74x |
| `replacement/evaluator-replace-string` | `ReplaceEvaluatorString` | 47.536 us | 64.225 us | Managed faster | 0.74x |
| `replacement/no-match-string` | `ReplaceString` | 1.663 us | 2.398 us | Inconclusive | 0.69x |
| `replacement/evaluator-utf8` | `SubnEvaluatorUtf8` | 185.025 us | 282.249 us | Managed faster | 0.65x |
| `replacement/one-template-string` | `ReplaceString` | 1.626 us | 16,255.209 us | Inconclusive | 0.00x |

### Split

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `split/limited` | `SplitStringsLimited` | 0.645 us | 0.569 us | Inconclusive | 1.16x |
| `split/zero-width` | `SplitStrings` | 68.916 us | 66.196 us | CPython faster | 1.04x |
| `split/captures` | `SplitStrings` | 270.292 us | 261.946 us | Inconclusive | 1.03x |
| `split/unicode` | `SplitStrings` | 37.583 us | 39.263 us | Managed faster | 0.95x |
| `split/optional-capture` | `SplitStrings` | 54.941 us | 81.716 us | Managed faster | 0.67x |
| `split/no-captures` | `SplitStrings` | 104.963 us | 229.964 us | Inconclusive | 0.46x |
| `split/detailed` | `SplitDetailed` | 60.260 us | 134.590 us | Managed faster | 0.45x |
| `split/one-separator` | `SplitStrings` | 0.569 us | 11.864 us | Inconclusive | 0.05x |
| `split/no-separator` | `SplitStrings` | 0.786 us | 24.400 us | Inconclusive | 0.03x |

### Real-corpus workloads

| Case | Operation | PythonRe elapsed | CPython re elapsed | Status | Ratio (lower is better) |
| --- | --- | ---: | ---: | --- | ---: |
| `corpus/sherlock-ru` | `Count` | 70.982 us | 393.520 us | Managed faster | 0.18x |
| `corpus/code-declarations` | `Count` | 74.034 us | 617.515 us | Managed faster | 0.12x |
| `corpus/code-log-methods` | `Count` | 33.134 us | 572.439 us | Managed faster | 0.06x |
| `corpus/mail-email-count` | `Count` | 957.680 us | 356,033.606 us | Managed faster | 0.00x |

<details>
<summary>Qualification, allocations and lifecycle evidence</summary>

The full snapshot retains per-row confidence intervals, exclusion reasons, exact input/source/binary identities, allocation probes, CPython operation owners and managed routes. Finite limits and retained-output costs are separate from these ordinary rows.

- `anchor/fullmatch-miss`: Removable harness floors are 0.22 %/15.87 % of the lanes.
- `backreference/named-fullmatch-miss`: Removable harness floors are 0.18 %/15.08 % of the lanes.
- `lookbehind/search-miss`: Removable harness floors are 0.18 %/13.76 % of the lanes.
- `multiline/search-miss`: Removable harness floors are 0.17 %/11.55 % of the lanes.

### Construction and first call

Contextual uncached-construction throughput, separate from warm Status. Values include managed-thread allocations where measured; CPython uses its compiler directly to bypass the compile cache.
These recorded construction-only rows include former metadata-array copies and PythonRe's duplicate name table. Current lifecycle consumers read capture counts and use canonical scalar names; historical figures do not qualify that revised work.

| Family | PythonRe construction | CPython compile | PythonRe first search | CPython first search |
| --- | ---: | ---: | ---: | ---: |
| `captured` | 75.394 us / 28,233 B | 59.783 us | 78.081 us / 28,265 B | 60.075 us |
| `fallback` | 101.984 us / 29,761 B | 41.458 us | 94.516 us / 29,761 B | 41.025 us |
| `literal` | 49.491 us / 10,161 B | 24.817 us | 47.459 us / 10,161 B | 24.497 us |
| `unicode` | 24.353 us / 12,593 B | 35.998 us | 19.319 us / 12,593 B | 36.012 us |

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
