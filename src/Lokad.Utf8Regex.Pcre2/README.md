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

Snapshot SHA-256: `13886E015EE9EC9AC8DF5F800AFEE18786493CBB46C63A882D79B8683161E803`.

Comparator Status: `78` managed faster, `0` equivalent, `4` native faster, `3` inconclusive, `0` unqualified, `23` excluded.

Measured source `d2a5eedf60c4`: .NET 11.0.0. Selective updates retain each row's identity.

### Compatible IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/ip-miss` | 1.367 us | 1.200 us | Native faster | 1.14x |
| `common/ip-match` | 0.447 us | 0.437 us | Native faster | 1.03x |
| `industry/boostdocs-postcode-match` | 0.248 us | 0.257 us | Managed faster | 0.97x |
| `common/uri-match` | 0.287 us | 0.325 us | Inconclusive | 0.89x |
| `common/date-miss` | 0.594 us | 0.695 us | Managed faster | 0.85x |
| `common/email-match` | 0.359 us | 0.425 us | Managed faster | 0.85x |
| `simple/httpclient-caseless` | 0.192 us | 0.241 us | Managed faster | 0.79x |
| `backtracking/capture-backreference` | 0.172 us | 0.241 us | Managed faster | 0.71x |
| `industry/boostdocs-credit-card-match` | 0.201 us | 0.293 us | Managed faster | 0.69x |
| `industry/boostdocs-float-match` | 0.168 us | 0.254 us | Managed faster | 0.66x |
| `common/date-match` | 0.177 us | 0.278 us | Managed faster | 0.64x |
| `common/uri-miss` | 0.458 us | 0.739 us | Managed faster | 0.62x |
| `industry/boostdocs-date-match` | 0.159 us | 0.256 us | Managed faster | 0.62x |
| `industry/boostdocs-ftp-line-match` | 0.232 us | 0.387 us | Managed faster | 0.60x |
| `simple/ab-plus` | 0.136 us | 0.231 us | Managed faster | 0.59x |
| `simple/loglevel-multiline` | 0.172 us | 0.310 us | Managed faster | 0.55x |
| `literal/missing` | 0.077 us | 0.226 us | Inconclusive | 0.34x |
| `literal/late` | 0.082 us | 0.267 us | Managed faster | 0.31x |
| `backtracking/assertion-capture` | 0.084 us | 0.307 us | Managed faster | 0.27x |
| `common/one-node-backtracking` | 0.046 us | 0.193 us | Managed faster | 0.24x |
| `simple/foo-dense` | 0.042 us | 0.223 us | Managed faster | 0.19x |
| `literal/early` | 0.042 us | 0.233 us | Managed faster | 0.18x |
| `literal/absolute-anchored` | 0.036 us | 0.230 us | Managed faster | 0.16x |
| `common/backtracking` | 0.180 us | 1.333 us | Managed faster | 0.14x |
| `common/email-miss` | 0.040 us | 0.482 us | Managed faster | 0.08x |
| `simple/foo-optional-bar` | 0.015 us | 0.241 us | Managed faster | 0.06x |

### Compatible Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `backtracking/alternation-repeat` | 143.122 us | 156.346 us | Managed faster | 0.91x |
| `industry/rust-sherlock-ing-count` | 9,448.025 us | 12,760.200 us | Managed faster | 0.74x |
| `simple/loglevel-multiline` | 0.215 us | 0.377 us | Managed faster | 0.57x |
| `industry/rust-sherlock-nonnewline-count` | 1,242.818 us | 2,426.641 us | Managed faster | 0.51x |
| `simple/ab-plus` | 0.161 us | 0.356 us | Managed faster | 0.45x |
| `simple/foo-optional-bar` | 0.134 us | 0.436 us | Managed faster | 0.31x |
| `simple/foo-dense` | 0.071 us | 0.238 us | Managed faster | 0.30x |
| `industry/leipzig-twain-count` | 636.463 us | 2,287.935 us | Managed faster | 0.28x |
| `industry/mariomka-ip-count` | 3,240.408 us | 15,004.800 us | Managed faster | 0.22x |
| `simple/httpclient-caseless` | 0.080 us | 0.391 us | Managed faster | 0.21x |
| `industry/rust-sherlock-holmes-window-count` | 127.946 us | 648.762 us | Managed faster | 0.20x |
| `common/matches-words` | 9.332 us | 77.125 us | Managed faster | 0.12x |
| `common/matches-word` | 1.213 us | 18.966 us | Managed faster | 0.06x |
| `industry/leipzig-name-family-count` | 1,054.157 us | 18,769.750 us | Managed faster | 0.06x |
| `industry/rust-sherlock-letter-count` | 1,989.165 us | 36,642.100 us | Managed faster | 0.05x |
| `industry/leipzig-river-window-count` | 1,850.405 us | 45,086.800 us | Managed faster | 0.04x |
| `common/matches-set` | 7.414 us | 200.911 us | Managed faster | 0.04x |
| `common/matches-boundary` | 7.438 us | 205.558 us | Managed faster | 0.04x |
| `character/unicode-class-dense` | 9.433 us | 275.592 us | Managed faster | 0.03x |
| `industry/rust-sherlock-word-holmes-count` | 280.075 us | 19,493.800 us | Managed faster | 0.01x |
| `industry/mariomka-uri-count` | 1,736.074 us | 124,711.400 us | Managed faster | 0.01x |
| `industry/mariomka-email-count` | 418.972 us | 136,621.300 us | Managed faster | 0.00x |
| `industry/leipzig-symbol-count` | 1,047.870 us | 467,440.400 us | Inconclusive | 0.00x |

### Compatible EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `simple/loglevel-multiline` | 0.707 us | 0.815 us | Managed faster | 0.87x |
| `simple/ab-plus` | 0.826 us | 1.080 us | Managed faster | 0.76x |
| `simple/foo-dense` | 0.584 us | 0.812 us | Managed faster | 0.72x |
| `simple/httpclient-caseless` | 0.633 us | 1.098 us | Managed faster | 0.58x |
| `simple/foo-optional-bar` | 0.584 us | 1.169 us | Managed faster | 0.50x |

### Compatible Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/replace-words` | 34.841 us | — | Excluded | — |
| `simple/ab-plus` | 1.573 us | — | Excluded | — |
| `simple/foo-dense` | 0.842 us | — | Excluded | — |
| `simple/foo-optional-bar` | 0.883 us | — | Excluded | — |
| `simple/httpclient-caseless` | 0.925 us | — | Excluded | — |
| `simple/loglevel-multiline` | 2.020 us | — | Excluded | — |

### PCRE2-only IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/recursive-palindrome` | 0.903 us | 0.672 us | Native faster | 1.34x |
| `pcre2/recursive-optional` | 0.915 us | 0.806 us | Native faster | 1.13x |
| `pcre2/subroutine-prefix-digits` | 0.224 us | 0.243 us | Managed faster | 0.92x |
| `pcre2/conditional-accept-negative-lookahead` | 0.172 us | 0.252 us | Managed faster | 0.69x |
| `pcre2/conditional-negative-lookahead` | 0.173 us | 0.253 us | Managed faster | 0.68x |
| `pcre2/conditional-lookahead` | 0.176 us | 0.268 us | Managed faster | 0.66x |
| `pcre2/grapheme-cluster` | 0.111 us | 0.225 us | Managed faster | 0.49x |
| `pcre2/backslash-c-literal` | 0.101 us | 0.232 us | Managed faster | 0.44x |
| `pcre2/branch-reset-backref` | 0.013 us | 0.251 us | Managed faster | 0.05x |

### PCRE2-only Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 8.689 us | 10.445 us | Managed faster | 0.83x |
| `pcre2/same-start-global` | 0.403 us | 0.663 us | Managed faster | 0.61x |
| `pcre2/grapheme-cluster` | 1.658 us | 2.909 us | Managed faster | 0.57x |
| `pcre2/kreset-atomic-alt` | 0.120 us | 0.302 us | Managed faster | 0.40x |
| `pcre2/kreset-global` | 0.103 us | 0.271 us | Managed faster | 0.38x |
| `pcre2/kreset-bar-or-baz` | 0.136 us | 0.379 us | Managed faster | 0.36x |
| `pcre2/duplicate-names` | 0.131 us | 0.368 us | Managed faster | 0.36x |
| `pcre2/branch-reset-basic` | 0.148 us | 0.462 us | Managed faster | 0.32x |
| `pcre2/branch-reset-followup` | 0.137 us | 0.448 us | Managed faster | 0.31x |
| `pcre2/branch-reset-backref` | 0.131 us | 0.472 us | Managed faster | 0.28x |
| `pcre2/branch-reset-nested` | 0.133 us | 0.568 us | Managed faster | 0.23x |
| `pcre2/kreset-captured-repeat` | 2.355 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 2.292 us | — | Excluded | — |

### PCRE2-only EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/kreset-atomic-alt` | 0.564 us | 0.878 us | Managed faster | 0.64x |
| `pcre2/kreset-global` | 0.524 us | 0.844 us | Managed faster | 0.62x |
| `pcre2/kreset-bar-or-baz` | 0.565 us | 0.941 us | Managed faster | 0.60x |
| `pcre2/grapheme-cluster` | 4.804 us | 8.476 us | Managed faster | 0.57x |
| `pcre2/duplicate-names` | 0.528 us | 0.938 us | Managed faster | 0.57x |
| `pcre2/branch-reset-followup` | 0.535 us | 1.023 us | Managed faster | 0.53x |
| `pcre2/branch-reset-nested` | 0.585 us | 1.158 us | Managed faster | 0.51x |
| `pcre2/branch-reset-backref` | 0.544 us | 1.123 us | Managed faster | 0.49x |
| `pcre2/branch-reset-basic` | 0.560 us | 1.170 us | Managed faster | 0.48x |
| `pcre2/same-start-global` | 0.589 us | 1.245 us | Managed faster | 0.47x |
| `literal/empty-unicode` | 8.258 us | 28.567 us | Managed faster | 0.29x |
| `pcre2/kreset-captured-repeat` | 3.122 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 3.156 us | — | Excluded | — |

### PCRE2-only Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 14.538 us | — | Excluded | — |
| `pcre2/branch-reset-backref` | 0.794 us | — | Excluded | — |
| `pcre2/branch-reset-basic` | 0.877 us | — | Excluded | — |
| `pcre2/branch-reset-followup` | 0.778 us | — | Excluded | — |
| `pcre2/branch-reset-nested` | 0.809 us | — | Excluded | — |
| `pcre2/duplicate-names` | 0.775 us | — | Excluded | — |
| `pcre2/grapheme-cluster` | 5.978 us | — | Excluded | — |
| `pcre2/kreset-atomic-alt` | 0.824 us | — | Excluded | — |
| `pcre2/kreset-bar-or-baz` | 0.827 us | — | Excluded | — |
| `pcre2/kreset-captured-repeat` | 13.085 us | — | Excluded | — |
| `pcre2/kreset-global` | 0.782 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 9.768 us | — | Excluded | — |
| `pcre2/same-start-global` | 2.066 us | — | Excluded | — |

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
