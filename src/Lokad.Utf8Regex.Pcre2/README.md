# Lokad.Utf8Regex.Pcre2

A managed implementation of selected PCRE2 10.47 standard-matcher semantics
for .NET 10 and 11. The adapter requires the exact matching Core package. It
ships without native binaries or interop.

## Subject input contract

Pass valid UTF-8 by default and keep borrowed bytes unchanged during use. Validate
external bytes as they become text. Patterns and UTF-8 templates have their
own validation rules. Starts and reported endpoints use byte offsets.
Select `Pcre2CompileOptions.MatchInvalidUtf8` when a subject can contain malformed
bytes. Matches stay inside valid fragments and retain their original offsets.
[Input and range rules](../../docs/SPEC-PCRE2.md#subject-input-contract)

## Supported scope and limitations

The adapter supports captures, backreferences, assertions, branch reset,
duplicate names, recursion, conditionals, atomic groups and backtracking
verbs. Use `Probe` for ordinary MARK results and supported soft or hard
partial decisions. Numbered callouts such as `(?C1)` match without invoking
a callback. The scope excludes string callouts, DFA matching, RTL, split and
full capture history.
[Grammar and probe coverage](../../docs/SPEC-PCRE2.md)

Opted-in `\C` can return byte fragments. Check `IsUtf8SliceWellFormed`
before decoding them. Opted-in lookaround `\K` can report endpoints that
cannot be sliced. Check `HasContiguousByteRange` on a match before extracting
its bytes. [Reported ranges and global progress](../../docs/SPEC-PCRE2.md#reported-ranges-and-global-progress)

## Example

To copy captures into reusable storage, pass a span to `Match`.

```csharp
using Lokad.Utf8Regex.Pcre2;

Span<Utf8Pcre2CaptureRange> captures = stackalloc Utf8Pcre2CaptureRange[3];
var regex = new Utf8Pcre2Regex("(?<word>[a-z]+)-(?<number>[0-9]+)");
var match = regex.Match("abc-123"u8, captures: captures);
// Slot zero: [0,7); word: [0,3); number: [4,7), all byte coordinates.
```

Slot zero holds the whole match. A short destination receives the slots that
fit, and additional entries stay untouched. `CopyNumbersForUtf8Name` maps
a name to its numbered slots. `Match` and `Probe` can also report MARK.
[Capture slots and metadata](../../docs/SPEC-PCRE2.md#operations-and-results)

Use `EnumerateMatches` to stream ranges, or `CreateMatchCursor` for
last-capture snapshots across calls. `Replace` returns owned bytes.
`TryReplace` writes a caller buffer. Custom substitutions can use cursor
ranges and host-owned output. Extended case conversion uses managed scalar
casing and can differ from native PCRE2. [Substitution rules](../../docs/SPEC-PCRE2.md#substitution)

```csharp
using System.Text;
using Lokad.Utf8Regex.Pcre2;

var regex = new Utf8Pcre2Regex(
    @"(?<scheme>https?)://(?<host>[A-Za-z0-9.-]+)",
    Pcre2CompileOptions.None);

ReadOnlySpan<byte> input = Encoding.UTF8.GetBytes(
    "Visit https://example.com and http://localhost today.");

var matches = regex.EnumerateMatches(input);
while (matches.MoveNext())
{
    var match = matches.Current;
    if (match.Success && match.IsUtf8SliceWellFormed)
    {
        Console.WriteLine(
            Encoding.UTF8.GetString(input.Slice(match.StartOffsetInBytes, match.EndOffsetInBytes - match.StartOffsetInBytes)));
    }
}

byte[] redacted = regex.Replace(input, "<$host>"u8);
```

## Resource controls and ownership

`Utf8RegexPolicy` sets match timeouts and optional depth, working-byte
and result-byte limits. Construction has separate limits and a deadline.
`Compile` also accepts a construction token. Operations check the original
cancellation token. Match timeouts and numeric denials throw
`Pcre2MatchException` with a specific error kind. The limits cover modeled
engine depth and storage capacities.
[Interruption and resource controls](../../docs/SPEC-PCRE2.md#interruption-and-resource-controls)

Dispose a funded regex when finished. Admitted calls and memory cursors
can finish after close. Copies of a span enumerator have independent
positions and each advance needs an open funded regex. Memory cursor aliases
share progress and disposal. Dispose an abandoned cursor and keep its
borrowed input alive while using published ranges.
[Cursor and result lifetimes](../../docs/SPEC-PCRE2.md#cursor-and-result-lifetimes)

[Benchmark procedure](../../docs/BENCHMARKS.md) · [Release notes](../../CHANGELOG.md)

<!-- BEGIN GENERATED PCRE2 BENCHMARKS -->
## Benchmarks

Public managed PCRE2 operations over UTF-8, compared with the native PCRE2 NFA through the benchmark-only PCRE.NET reusable UTF-8 buffer. Both lanes include equivalent requested work; pattern compilation is excluded. Native substitution is excluded where the wrapper cannot provide equivalent UTF-8 output. No native dependency ships in this library.

Times are elapsed microseconds per operation from paired measurements when available. Tables rank `Utf8Pcre2 / PCRE2 NFA` from highest to lowest; lower is better. Status retains paired 95% uncertainty, lane stability and result compatibility. A point ratio is not a winner. Excluded/unqualified rows appear last without a qualified ratio; independently measured discovery values remain observations only.

Snapshot SHA-256: `B42B1CB6869580F6E33CDFD4FFE0E3C0B6C51B2BF1FEA42AE72BD20F4EEBB5C6`.

Comparator Status: `76` managed faster, `0` equivalent, `4` native faster, `5` inconclusive, `0` unqualified, `23` excluded.

Measured source `44376dbb5b33`: .NET 11.0.0. Selective updates retain each row's identity.

### Compatible IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/ip-miss` | 1.324 us | 1.199 us | Native faster | 1.11x |
| `common/ip-match` | 0.437 us | 0.421 us | Native faster | 1.03x |
| `industry/boostdocs-postcode-match` | 0.239 us | 0.249 us | Managed faster | 0.96x |
| `common/date-miss` | 0.613 us | 0.694 us | Managed faster | 0.88x |
| `common/uri-match` | 0.267 us | 0.311 us | Managed faster | 0.86x |
| `common/email-match` | 0.357 us | 0.421 us | Managed faster | 0.85x |
| `simple/httpclient-caseless` | 0.190 us | 0.240 us | Managed faster | 0.79x |
| `backtracking/capture-backreference` | 0.168 us | 0.238 us | Managed faster | 0.71x |
| `industry/boostdocs-credit-card-match` | 0.200 us | 0.288 us | Managed faster | 0.70x |
| `industry/boostdocs-float-match` | 0.168 us | 0.248 us | Managed faster | 0.68x |
| `common/date-match` | 0.180 us | 0.281 us | Managed faster | 0.64x |
| `industry/boostdocs-date-match` | 0.160 us | 0.251 us | Managed faster | 0.64x |
| `common/uri-miss` | 0.440 us | 0.728 us | Managed faster | 0.60x |
| `simple/ab-plus` | 0.140 us | 0.236 us | Managed faster | 0.60x |
| `industry/boostdocs-ftp-line-match` | 0.224 us | 0.376 us | Managed faster | 0.59x |
| `simple/loglevel-multiline` | 0.171 us | 0.311 us | Managed faster | 0.55x |
| `literal/missing` | 0.078 us | 0.223 us | Managed faster | 0.35x |
| `literal/late` | 0.082 us | 0.268 us | Managed faster | 0.31x |
| `backtracking/assertion-capture` | 0.081 us | 0.305 us | Managed faster | 0.26x |
| `common/one-node-backtracking` | 0.045 us | 0.187 us | Managed faster | 0.24x |
| `simple/foo-dense` | 0.043 us | 0.222 us | Managed faster | 0.19x |
| `literal/early` | 0.042 us | 0.231 us | Managed faster | 0.18x |
| `literal/absolute-anchored` | 0.036 us | 0.226 us | Managed faster | 0.16x |
| `common/backtracking` | 0.179 us | 1.322 us | Managed faster | 0.13x |
| `common/email-miss` | 0.040 us | 0.480 us | Managed faster | 0.08x |
| `simple/foo-optional-bar` | 0.015 us | 0.242 us | Managed faster | 0.06x |

### Compatible Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `backtracking/alternation-repeat` | 141.415 us | 154.748 us | Managed faster | 0.91x |
| `industry/rust-sherlock-ing-count` | 8,682.240 us | 12,788.300 us | Managed faster | 0.68x |
| `simple/loglevel-multiline` | 0.203 us | 0.371 us | Managed faster | 0.55x |
| `industry/rust-sherlock-nonnewline-count` | 1,261.222 us | 2,437.306 us | Managed faster | 0.52x |
| `simple/ab-plus` | 0.157 us | 0.355 us | Managed faster | 0.44x |
| `simple/foo-dense` | 0.073 us | 0.232 us | Managed faster | 0.31x |
| `simple/foo-optional-bar` | 0.136 us | 0.440 us | Managed faster | 0.31x |
| `industry/leipzig-twain-count` | 634.243 us | 2,284.400 us | Managed faster | 0.28x |
| `industry/mariomka-ip-count` | 3,162.125 us | 14,924.267 us | Managed faster | 0.21x |
| `simple/httpclient-caseless` | 0.082 us | 0.387 us | Managed faster | 0.21x |
| `industry/rust-sherlock-holmes-window-count` | 134.891 us | 651.944 us | Managed faster | 0.21x |
| `common/matches-words` | 9.284 us | 76.249 us | Managed faster | 0.12x |
| `common/matches-word` | 1.210 us | 18.184 us | Managed faster | 0.07x |
| `industry/leipzig-name-family-count` | 1,011.266 us | 18,504.950 us | Managed faster | 0.05x |
| `industry/rust-sherlock-letter-count` | 1,998.895 us | 36,374.800 us | Managed faster | 0.05x |
| `industry/leipzig-river-window-count` | 1,848.905 us | 45,170.700 us | Managed faster | 0.04x |
| `common/matches-boundary` | 7.221 us | 200.455 us | Managed faster | 0.04x |
| `character/unicode-class-dense` | 9.817 us | 275.242 us | Managed faster | 0.04x |
| `common/matches-set` | 7.221 us | 204.658 us | Managed faster | 0.04x |
| `industry/rust-sherlock-word-holmes-count` | 270.420 us | 19,500.450 us | Managed faster | 0.01x |
| `industry/mariomka-uri-count` | 1,666.765 us | 124,737.600 us | Managed faster | 0.01x |
| `industry/mariomka-email-count` | 418.312 us | 136,444.400 us | Managed faster | 0.00x |
| `industry/leipzig-symbol-count` | 1,058.428 us | 452,453.600 us | Inconclusive | 0.00x |

### Compatible EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `simple/loglevel-multiline` | 0.716 us | 0.801 us | Managed faster | 0.90x |
| `simple/ab-plus` | 0.826 us | 1.080 us | Managed faster | 0.77x |
| `simple/foo-dense` | 0.579 us | 0.811 us | Managed faster | 0.71x |
| `simple/httpclient-caseless` | 0.612 us | 1.085 us | Managed faster | 0.56x |
| `simple/foo-optional-bar` | 0.576 us | 1.168 us | Managed faster | 0.49x |

### Compatible Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/replace-words` | 44.427 us | — | Excluded | — |
| `simple/ab-plus` | 1.595 us | — | Excluded | — |
| `simple/foo-dense` | 0.825 us | — | Excluded | — |
| `simple/foo-optional-bar` | 0.872 us | — | Excluded | — |
| `simple/httpclient-caseless` | 0.913 us | — | Excluded | — |
| `simple/loglevel-multiline` | 2.068 us | — | Excluded | — |

### PCRE2-only IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/recursive-palindrome` | 0.907 us | 0.653 us | Native faster | 1.39x |
| `pcre2/recursive-optional` | 0.918 us | 0.771 us | Native faster | 1.19x |
| `pcre2/subroutine-prefix-digits` | 0.224 us | 0.246 us | Managed faster | 0.91x |
| `pcre2/conditional-accept-negative-lookahead` | 0.175 us | 0.243 us | Managed faster | 0.72x |
| `pcre2/conditional-negative-lookahead` | 0.176 us | 0.245 us | Managed faster | 0.72x |
| `pcre2/conditional-lookahead` | 0.175 us | 0.261 us | Managed faster | 0.67x |
| `pcre2/backslash-c-literal` | 0.139 us | 0.228 us | Managed faster | 0.61x |
| `pcre2/grapheme-cluster` | 0.112 us | 0.219 us | Inconclusive | 0.51x |
| `pcre2/branch-reset-backref` | 0.013 us | 0.250 us | Inconclusive | 0.05x |

### PCRE2-only Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 8.463 us | 10.200 us | Managed faster | 0.83x |
| `pcre2/same-start-global` | 0.394 us | 0.653 us | Managed faster | 0.60x |
| `pcre2/grapheme-cluster` | 1.628 us | 2.848 us | Managed faster | 0.57x |
| `pcre2/kreset-atomic-alt` | 0.120 us | 0.299 us | Managed faster | 0.40x |
| `pcre2/kreset-global` | 0.104 us | 0.267 us | Managed faster | 0.39x |
| `pcre2/duplicate-names` | 0.131 us | 0.365 us | Inconclusive | 0.36x |
| `pcre2/branch-reset-basic` | 0.149 us | 0.441 us | Managed faster | 0.34x |
| `pcre2/kreset-bar-or-baz` | 0.126 us | 0.371 us | Managed faster | 0.34x |
| `pcre2/branch-reset-followup` | 0.136 us | 0.445 us | Inconclusive | 0.30x |
| `pcre2/branch-reset-backref` | 0.130 us | 0.460 us | Managed faster | 0.29x |
| `pcre2/branch-reset-nested` | 0.132 us | 0.561 us | Managed faster | 0.24x |
| `pcre2/kreset-captured-repeat` | 2.505 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 2.341 us | — | Excluded | — |

### PCRE2-only EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/kreset-atomic-alt` | 0.560 us | 0.869 us | Managed faster | 0.64x |
| `pcre2/kreset-global` | 0.521 us | 0.835 us | Managed faster | 0.63x |
| `pcre2/kreset-bar-or-baz` | 0.563 us | 0.937 us | Managed faster | 0.60x |
| `pcre2/duplicate-names` | 0.527 us | 0.935 us | Managed faster | 0.57x |
| `pcre2/grapheme-cluster` | 4.508 us | 8.425 us | Managed faster | 0.53x |
| `pcre2/branch-reset-backref` | 0.538 us | 1.034 us | Managed faster | 0.52x |
| `pcre2/branch-reset-followup` | 0.527 us | 1.015 us | Managed faster | 0.52x |
| `pcre2/branch-reset-nested` | 0.572 us | 1.131 us | Managed faster | 0.51x |
| `pcre2/branch-reset-basic` | 0.552 us | 1.172 us | Managed faster | 0.47x |
| `pcre2/same-start-global` | 0.569 us | 1.232 us | Managed faster | 0.46x |
| `literal/empty-unicode` | 8.427 us | 28.235 us | Managed faster | 0.30x |
| `pcre2/kreset-captured-repeat` | 3.068 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 3.051 us | — | Excluded | — |

### PCRE2-only Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 14.333 us | — | Excluded | — |
| `pcre2/branch-reset-backref` | 0.762 us | — | Excluded | — |
| `pcre2/branch-reset-basic` | 0.825 us | — | Excluded | — |
| `pcre2/branch-reset-followup` | 0.751 us | — | Excluded | — |
| `pcre2/branch-reset-nested` | 0.788 us | — | Excluded | — |
| `pcre2/duplicate-names` | 0.775 us | — | Excluded | — |
| `pcre2/grapheme-cluster` | 5.830 us | — | Excluded | — |
| `pcre2/kreset-atomic-alt` | 0.822 us | — | Excluded | — |
| `pcre2/kreset-bar-or-baz` | 0.817 us | — | Excluded | — |
| `pcre2/kreset-captured-repeat` | 11.586 us | — | Excluded | — |
| `pcre2/kreset-global` | 0.774 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 9.590 us | — | Excluded | — |
| `pcre2/same-start-global` | 2.072 us | — | Excluded | — |

<details>
<summary>Qualification, allocations and scaling evidence</summary>

The [summary and raw-evidence reference](../../bench/Snapshots/Pcre2.json) retains per-row confidence intervals, exclusion reasons, input/source/binary identities, allocation probes, native build/plan fingerprints and managed/comparator workspace contracts. Managed-thread allocation probes do not measure retained native memory. Reusable match buffers are neither thread-safe nor reentrant; finite/token/deadline costs remain separate from these ordinary rows.

Benchmark comparator: [PCRE.NET 1.5.0](https://www.nuget.org/packages/PCRE.NET/1.5.0), native PCRE2 `10.47 2025-10-21`, license `BSD-3-Clause WITH PCRE2-exception`. This private benchmark dependency is absent from shipped projects.

- `pcre2-managed-compatible-replace/common/replace-words`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-managed-compatible-replace/simple/ab-plus`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-managed-compatible-replace/simple/foo-dense`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-managed-compatible-replace/simple/foo-optional-bar`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-managed-compatible-replace/simple/httpclient-caseless`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-managed-compatible-replace/simple/loglevel-multiline`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-count/pcre2/kreset-captured-repeat`: Structured checksum mismatch: managed=10D75503432F5794, comparator=9EB15884DB649A19.
- `pcre2-special-count/pcre2/kreset-repeat`: Structured checksum mismatch: managed=10D75503432F5794, comparator=9EB15884DB649A19.
- `pcre2-special-enumerate/pcre2/kreset-captured-repeat`: Structured checksum mismatch: managed=D112C845A4F1BD78, comparator=027ACCB0FF65E9DB.
- `pcre2-special-enumerate/pcre2/kreset-repeat`: Structured checksum mismatch: managed=D112C845A4F1BD78, comparator=027ACCB0FF65E9DB.
- `pcre2-special-replace/literal/empty-unicode`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/branch-reset-backref`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/branch-reset-basic`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/branch-reset-followup`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/branch-reset-nested`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/duplicate-names`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/grapheme-cluster`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/kreset-atomic-alt`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/kreset-bar-or-baz`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/kreset-captured-repeat`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/kreset-global`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/kreset-repeat`: PCRE.NET does not expose equivalent UTF-8 span replacement output.
- `pcre2-special-replace/pcre2/same-start-global`: PCRE.NET does not expose equivalent UTF-8 span replacement output.

### Scaling evidence

Contextual bounded families retain construction, first-call, warm and allocation observations in the snapshot; their point timings do not set paired Status.

| Family | Operation | Points |
| --- | --- | ---: |
| `branch-repeat-linear` | IsMatch | 4 |
| `branch-reset-coordinate-projection` | EnumerateMatches | 4 |
| `candidate-heavy-misses` | IsMatch | 4 |
| `capture-rollback` | Count | 4 |
| `cartesian-literal-families` | IsMatch | 4 |
| `character-class-dense` | Count | 4 |
| `dense-non-ascii-coordinates` | Count | 4 |
| `dense-plus-sparse-candidate-portfolios` | Count | 6 |
| `excluded-ascii-repeat-count` | Count | 4 |
| `leading-word-boundary-run-candidates` | Count | 4 |
| `literal-family-global-cursor` | Replace | 4 |
| `long-flat-patterns` | IsMatch | 4 |
| `replacement-growth` | Replace | 4 |
| `required-literal-all-a-miss` | Count | 4 |
| `single-token-repeat-vm` | IsMatch | 4 |
| `zero-width-iteration` | Count | 4 |

Regenerate with `--rewrite-pcre2-benchmark-markdown`; validate with `--verify-pcre2-benchmark-markdown`. Use `--verify-pcre2-qualification-consistency` and `--emit-pcre2-priority-report` for the full evidence through the repository benchmark script.

</details>
<!-- END GENERATED PCRE2 BENCHMARKS -->
