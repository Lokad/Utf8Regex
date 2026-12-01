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

Snapshot SHA-256: `B41172D7CA859F56DFD87A437ED49F5561897009845CE64CDE15118DF8D01DB2`.

Comparator Status: `79` managed faster, `0` equivalent, `5` native faster, `1` inconclusive, `0` unqualified, `23` excluded.

Measured source `0c364d11ec19`: .NET 11.0.0. Selective updates retain each row's identity.

### Compatible IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/ip-miss` | 1.601 us | 1.178 us | Native faster | 1.36x |
| `common/ip-match` | 0.480 us | 0.417 us | Native faster | 1.15x |
| `industry/boostdocs-postcode-match` | 0.253 us | 0.247 us | Native faster | 1.02x |
| `common/date-miss` | 0.642 us | 0.682 us | Managed faster | 0.94x |
| `common/uri-match` | 0.284 us | 0.307 us | Managed faster | 0.92x |
| `common/email-match` | 0.382 us | 0.434 us | Managed faster | 0.88x |
| `simple/httpclient-caseless` | 0.185 us | 0.238 us | Managed faster | 0.77x |
| `common/date-match` | 0.204 us | 0.273 us | Managed faster | 0.75x |
| `backtracking/capture-backreference` | 0.168 us | 0.235 us | Managed faster | 0.72x |
| `industry/boostdocs-credit-card-match` | 0.201 us | 0.285 us | Managed faster | 0.71x |
| `industry/boostdocs-float-match` | 0.170 us | 0.246 us | Managed faster | 0.69x |
| `industry/boostdocs-date-match` | 0.159 us | 0.245 us | Managed faster | 0.65x |
| `industry/boostdocs-ftp-line-match` | 0.235 us | 0.370 us | Managed faster | 0.64x |
| `common/uri-miss` | 0.458 us | 0.725 us | Managed faster | 0.63x |
| `simple/ab-plus` | 0.138 us | 0.232 us | Managed faster | 0.60x |
| `simple/loglevel-multiline` | 0.173 us | 0.302 us | Managed faster | 0.57x |
| `literal/missing` | 0.076 us | 0.220 us | Managed faster | 0.34x |
| `literal/late` | 0.081 us | 0.261 us | Managed faster | 0.31x |
| `backtracking/assertion-capture` | 0.082 us | 0.306 us | Managed faster | 0.27x |
| `common/one-node-backtracking` | 0.044 us | 0.187 us | Managed faster | 0.24x |
| `simple/foo-dense` | 0.044 us | 0.221 us | Managed faster | 0.20x |
| `literal/early` | 0.042 us | 0.228 us | Managed faster | 0.18x |
| `literal/absolute-anchored` | 0.035 us | 0.224 us | Managed faster | 0.16x |
| `common/backtracking` | 0.183 us | 1.309 us | Managed faster | 0.14x |
| `common/email-miss` | 0.039 us | 0.473 us | Managed faster | 0.08x |
| `simple/foo-optional-bar` | 0.018 us | 0.245 us | Managed faster | 0.07x |

### Compatible Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `backtracking/alternation-repeat` | 140.464 us | 151.726 us | Managed faster | 0.93x |
| `industry/rust-sherlock-ing-count` | 8,862.825 us | 12,802.867 us | Managed faster | 0.69x |
| `simple/loglevel-multiline` | 0.197 us | 0.366 us | Managed faster | 0.54x |
| `industry/rust-sherlock-nonnewline-count` | 1,250.263 us | 2,616.856 us | Managed faster | 0.48x |
| `simple/ab-plus` | 0.153 us | 0.350 us | Managed faster | 0.44x |
| `simple/foo-dense` | 0.069 us | 0.229 us | Managed faster | 0.30x |
| `simple/foo-optional-bar` | 0.130 us | 0.431 us | Managed faster | 0.30x |
| `industry/leipzig-twain-count` | 660.179 us | 2,285.371 us | Managed faster | 0.29x |
| `simple/httpclient-caseless` | 0.083 us | 0.380 us | Managed faster | 0.22x |
| `industry/mariomka-ip-count` | 3,212.325 us | 15,162.933 us | Managed faster | 0.21x |
| `industry/rust-sherlock-holmes-window-count` | 138.098 us | 656.340 us | Managed faster | 0.21x |
| `common/matches-words` | 9.179 us | 75.368 us | Managed faster | 0.12x |
| `common/matches-word` | 1.214 us | 18.543 us | Managed faster | 0.07x |
| `industry/leipzig-name-family-count` | 1,031.295 us | 18,460.250 us | Managed faster | 0.06x |
| `industry/rust-sherlock-letter-count` | 1,981.660 us | 36,423.800 us | Managed faster | 0.05x |
| `industry/leipzig-river-window-count` | 1,847.673 us | 44,257.400 us | Managed faster | 0.04x |
| `common/matches-set` | 6.737 us | 196.731 us | Managed faster | 0.03x |
| `common/matches-boundary` | 6.735 us | 201.468 us | Managed faster | 0.03x |
| `character/unicode-class-dense` | 9.143 us | 277.797 us | Managed faster | 0.03x |
| `industry/mariomka-uri-count` | 1,878.039 us | 127,055.800 us | Managed faster | 0.01x |
| `industry/rust-sherlock-word-holmes-count` | 270.549 us | 19,631.000 us | Managed faster | 0.01x |
| `industry/mariomka-email-count` | 420.791 us | 136,995.400 us | Managed faster | 0.00x |
| `industry/leipzig-symbol-count` | 1,070.897 us | 465,330.000 us | Inconclusive | 0.00x |

### Compatible EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `simple/loglevel-multiline` | 0.605 us | 0.800 us | Managed faster | 0.76x |
| `simple/ab-plus` | 0.714 us | 1.076 us | Managed faster | 0.66x |
| `simple/foo-dense` | 0.488 us | 0.818 us | Managed faster | 0.60x |
| `simple/httpclient-caseless` | 0.526 us | 1.086 us | Managed faster | 0.48x |
| `simple/foo-optional-bar` | 0.462 us | 1.163 us | Managed faster | 0.40x |

### Compatible Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `common/replace-words` | 44.997 us | — | Excluded | — |
| `simple/ab-plus` | 1.575 us | — | Excluded | — |
| `simple/foo-dense` | 0.778 us | — | Excluded | — |
| `simple/foo-optional-bar` | 0.807 us | — | Excluded | — |
| `simple/httpclient-caseless` | 0.884 us | — | Excluded | — |
| `simple/loglevel-multiline` | 2.039 us | — | Excluded | — |

### PCRE2-only IsMatch

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/recursive-palindrome` | 0.845 us | 0.642 us | Native faster | 1.32x |
| `pcre2/recursive-optional` | 0.864 us | 0.765 us | Native faster | 1.12x |
| `pcre2/subroutine-prefix-digits` | 0.224 us | 0.242 us | Managed faster | 0.92x |
| `pcre2/conditional-accept-negative-lookahead` | 0.175 us | 0.249 us | Managed faster | 0.71x |
| `pcre2/conditional-negative-lookahead` | 0.174 us | 0.247 us | Managed faster | 0.70x |
| `pcre2/conditional-lookahead` | 0.176 us | 0.264 us | Managed faster | 0.67x |
| `pcre2/grapheme-cluster` | 0.112 us | 0.220 us | Managed faster | 0.51x |
| `pcre2/backslash-c-literal` | 0.100 us | 0.226 us | Managed faster | 0.45x |
| `pcre2/branch-reset-backref` | 0.013 us | 0.245 us | Managed faster | 0.05x |

### PCRE2-only Count

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 8.061 us | 10.084 us | Managed faster | 0.81x |
| `pcre2/grapheme-cluster` | 1.624 us | 2.812 us | Managed faster | 0.58x |
| `pcre2/same-start-global` | 0.350 us | 0.651 us | Managed faster | 0.54x |
| `pcre2/kreset-atomic-alt` | 0.111 us | 0.290 us | Managed faster | 0.38x |
| `pcre2/kreset-global` | 0.094 us | 0.258 us | Managed faster | 0.36x |
| `pcre2/duplicate-names` | 0.115 us | 0.343 us | Managed faster | 0.34x |
| `pcre2/branch-reset-basic` | 0.146 us | 0.441 us | Managed faster | 0.33x |
| `pcre2/kreset-bar-or-baz` | 0.115 us | 0.367 us | Managed faster | 0.31x |
| `pcre2/branch-reset-followup` | 0.121 us | 0.426 us | Managed faster | 0.28x |
| `pcre2/branch-reset-backref` | 0.116 us | 0.448 us | Managed faster | 0.26x |
| `pcre2/branch-reset-nested` | 0.120 us | 0.558 us | Managed faster | 0.22x |
| `pcre2/kreset-captured-repeat` | 2.260 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 2.203 us | — | Excluded | — |

### PCRE2-only EnumerateMatches

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `pcre2/grapheme-cluster` | 4.492 us | 8.477 us | Managed faster | 0.53x |
| `pcre2/kreset-atomic-alt` | 0.438 us | 0.858 us | Managed faster | 0.51x |
| `pcre2/kreset-global` | 0.395 us | 0.834 us | Managed faster | 0.47x |
| `pcre2/kreset-bar-or-baz` | 0.444 us | 0.944 us | Managed faster | 0.47x |
| `pcre2/duplicate-names` | 0.419 us | 0.924 us | Managed faster | 0.45x |
| `pcre2/branch-reset-backref` | 0.431 us | 1.020 us | Managed faster | 0.42x |
| `pcre2/branch-reset-followup` | 0.415 us | 0.992 us | Managed faster | 0.42x |
| `pcre2/branch-reset-nested` | 0.458 us | 1.151 us | Managed faster | 0.40x |
| `pcre2/branch-reset-basic` | 0.441 us | 1.155 us | Managed faster | 0.38x |
| `pcre2/same-start-global` | 0.475 us | 1.250 us | Managed faster | 0.38x |
| `literal/empty-unicode` | 7.519 us | 28.253 us | Managed faster | 0.27x |
| `pcre2/kreset-captured-repeat` | 3.094 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 3.058 us | — | Excluded | — |

### PCRE2-only Replace

| Case | Utf8Pcre2 elapsed | PCRE2 NFA elapsed | Status | Ratio (lower is better) |
| --- | ---: | ---: | --- | ---: |
| `literal/empty-unicode` | 13.611 us | — | Excluded | — |
| `pcre2/branch-reset-backref` | 0.690 us | — | Excluded | — |
| `pcre2/branch-reset-basic` | 0.766 us | — | Excluded | — |
| `pcre2/branch-reset-followup` | 0.678 us | — | Excluded | — |
| `pcre2/branch-reset-nested` | 0.714 us | — | Excluded | — |
| `pcre2/duplicate-names` | 0.674 us | — | Excluded | — |
| `pcre2/grapheme-cluster` | 5.939 us | — | Excluded | — |
| `pcre2/kreset-atomic-alt` | 0.732 us | — | Excluded | — |
| `pcre2/kreset-bar-or-baz` | 0.732 us | — | Excluded | — |
| `pcre2/kreset-captured-repeat` | 11.762 us | — | Excluded | — |
| `pcre2/kreset-global` | 0.702 us | — | Excluded | — |
| `pcre2/kreset-repeat` | 9.820 us | — | Excluded | — |
| `pcre2/same-start-global` | 2.096 us | — | Excluded | — |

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
