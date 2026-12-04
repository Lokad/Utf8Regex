# Lokad.Utf8Regex

Fully managed regular expressions over UTF-8 spans for **.NET 10 and .NET 11**.
Match, count, enumerate and replace without decoding the subject to a string.

## Quick start

```csharp
using Lokad.Utf8Regex;
using System.Text.RegularExpressions;

var regex = new Utf8Regex(@"[A-Z]{2}\d{4}", RegexOptions.CultureInvariant);
ReadOnlySpan<byte> input = "Order AB1234 is ready."u8;

bool found = regex.IsMatch(input);              // true
int count = regex.Count(input);                 // 1
Utf8CaptureRange first = regex.Match(input, 0, []); // bytes [6, 12)
byte[] redacted = regex.Replace(input, "[order]"u8);
```

Use `EnumerateMatches` to visit whole matches and `CreateMatchCursor` over
`ReadOnlyMemory<byte>` for groups and capture history. Use match ranges directly
with UTF-8 slices. `EnumerateMatches(input, startOffsetInBytes, cancellationToken)` searches
from a scalar-aligned byte position while retaining full context for assertions.
The byte-start `Match` can fill caller-owned `Utf8CaptureRange` slots; slot zero
is the whole match and `GroupNumberFromCaptureSlot` resolves sparse group numbers.
Copy a slot's name into caller storage with `TryCopyGroupNameUtf8`; metadata
collections and text decoding belong to the host.

## Choose a profile

| Package | Matching profile |
| --- | --- |
| [Lokad.Utf8Regex](docs/SPEC.md) | .NET-style grammar, captures/history, backreferences, lookarounds, RTL and a NonBacktracking subset |
| [Lokad.Utf8Regex.PythonRe](src/Lokad.Utf8Regex.PythonRe/README.md) | Python re-style grammar, capture numbering and result shaping |
| [Lokad.Utf8Regex.Pcre2](src/Lokad.Utf8Regex.Pcre2/README.md) | Managed PCRE2-style grammar, capture slots, substitution and partial probing |
| [Lokad.Utf8Regex.Posix](src/Lokad.Utf8Regex.Posix/README.md) | POSIX ERE subset with leftmost-longest selection, hierarchical capture priority and opt-in GNU backreferences |

Adapters require the matching Core package version. Their specifications
define the supported grammar and operation boundaries.

## Subject input contract

Matching uses **Unicode scalars**. For example,
`new Utf8Regex(".").Count("A😀"u8)` returns 2. The emoji occupies four bytes.
Match and capture ranges use byte coordinates.

All profiles require valid UTF-8 by default. Use `System.Text.Unicode.Utf8.IsValid` where
external bytes become text. Regex operations trust that guarantee. Pattern,
replacement-template and assembled-output checks follow their own rules.
Keep borrowed input unchanged and its owner alive during use. Owned snapshots
remain valid after cursor advance or disposal.
[Input contract](docs/SPEC.md#subject-input-contract)

PCRE2 offers `Pcre2CompileOptions.MatchInvalidUtf8` for searching valid
fragments of a malformed subject with original byte offsets.
[PCRE2 input contract](docs/SPEC-PCRE2.md#subject-input-contract)

## Cancellation and limits

Instances accept cancellation tokens, timeouts and optional limits on depth,
working capacity and result capacity.

```csharp
var bounded = new Utf8Regex(
    @"(?<word>\w+)", RegexOptions.CultureInvariant,
    policy: new Utf8RegexPolicy
    {
        MatchTimeout = TimeSpan.FromSeconds(1),
        ResourcePolicy = new Utf8ResourcePolicy
        {
            MaxDepth = 256,
            MaxWorkingBytes = 1_048_576, MaxResultBytes = 1_048_576
        }
    });

using var cancellation = new CancellationTokenSource();
int count = bounded.Count("café tea"u8, cancellation.Token); // 2
```

Core operations have optional cancellation parameters. IsMatch/Count also accept
`workingMemoryAllowance:` for shared temporary-storage admission. Omitting it or
passing null keeps numeric limits and inherits program funding when selected;
a refused non-null account fails
without retry. For span enumeration, name the token `cancellationToken:`.

These caps are examples. Defaults have unlimited invocation
budgets. Byte limits cover modeled engine/result capacities, not total process
memory. Constructors and `Compile` accept immutable `Utf8RegexPolicy` construction
controls and optional program funding. Dispose funded expressions. Span enumerators
borrow an open regex; persistent cursors can retain admission after it closes.
See the [resource contract](docs/SPEC.md#cancellation-deadlines-and-resource-limits)
for failure, deadline and ownership details.

See the release notes for upgrade instructions and published versions.
[Upgrading from 0.5.0](CHANGELOG.md#upgrading-from-050) · [Release history](CHANGELOG.md)

## Runtime support

The packages target `net10.0` and `net11.0`. CI tests both on Windows and Linux.
Benchmarks use .NET 11. [Pinned SDK](global.json)

## Benchmarks

The measured operations start with valid, unchanged UTF-8 and include the required
result materialization. The Core summary records the measured sources, runtimes,
qualification and snapshot identity. The benchmark guide covers ordinary patterns
and calls with finite limits, deadlines and cancellation.
[Core summary](bench/Snapshots/Core.json) · [Benchmark guide](docs/BENCHMARKS.md)

Ordinary and compiled rows use matching .NET compilation flags. All tables rank
`Utf8Regex / .NET predecoded` ratios from highest to lowest; lower is better.
The `common/match-word` and Lokad prefix-loop rows compare the first
whole-match range on both sides.

Profile comparisons are in the
[PythonRe](src/Lokad.Utf8Regex.PythonRe/README.md#benchmarks),
[PCRE2](src/Lokad.Utf8Regex.Pcre2/README.md#benchmarks) and
[POSIX](src/Lokad.Utf8Regex.Posix/README.md#benchmarks) README sections.

<!-- BEGIN GENERATED DOTNET_PERFORMANCE BENCHMARKS -->
## DotNetPerformance Benchmarks

These numbers are stored in [the Core summary](bench/Snapshots/Core.json) and refreshed incrementally from the `DotNetPerformanceReplica` suite in `Release`. They compare:
- `Utf8Regex`: direct UTF-8 input
- `.NET predecoded`: `.NET Regex` on an already-decoded `string`
- `.NET + decode`: `Encoding.UTF8.GetString(...)` on each operation, then `.NET Regex`

Predecoded .NET is the primary comparator for execution time. `.NET + decode` is a secondary end-to-end indicator. `Ratio` is Utf8Regex / .NET predecoded using the matching ordinary or compiled lanes; lower is better. Tables sort by decreasing ratio.
Ratios describe recorded medians. [The compact summary](bench/Snapshots/Core.json) retains qualification verdicts and recorded snapshot hashes; the full parity report is generated from the local raw snapshot.

All stress rows below are for `Count(...)`.
Ignore-case `sherlock-casei-*` rows use `RegexOptions.IgnoreCase | RegexOptions.CultureInvariant`.

### Stress Count Workloads

| Case | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---:|---:|---:|---:|
| `literal/sherlock-zh` | 13.791 us | 18.492 us | 2,193.911 us | 0.75x |
| `literal/sherlock-ru` | 70.438 us | 97.838 us | 5,235.847 us | 0.72x |
| `literal-alternate/sherlock-zh` | 41.866 us | 68.318 us | 2,183.447 us | 0.61x |
| `ruff-noqa/tweaked` | 3,929.460 us | 7,525.536 us | 41,410.250 us | 0.52x |
| `literal/sherlock-casei-ru` | 151.721 us | 359.956 us | 5,648.462 us | 0.42x |
| `literal/sherlock-casei-en` | 79.131 us | 190.927 us | 687.107 us | 0.41x |
| `bounded-repeat/letters-en` | 1,103.378 us | 2,789.700 us | 2,961.619 us | 0.40x |
| `literal/sherlock-en` | 31.358 us | 79.837 us | 511.632 us | 0.39x |
| `bounded-repeat/letters-ru` | 1,937.217 us | 5,797.514 us | 6,596.700 us | 0.33x |
| `dictionary/single` | 8,149.470 us | 26,122.133 us | 26,414.567 us | 0.31x |
| `literal-alternate/sherlock-ru` | 1,403.578 us | 4,650.306 us | 9,799.575 us | 0.30x |
| `literal-alternate/sherlock-en-mixed` | 164.961 us | 580.552 us | 1,024.235 us | 0.28x |
| `bounded-repeat/capitals` | 11,541.486 us | 45,992.900 us | 49,965.300 us | 0.25x |
| `literal-alternate/sherlock-en` | 371.151 us | 1,521.188 us | 2,130.331 us | 0.24x |
| `aws-keys/quick` | 1,929.469 us | 9,433.438 us | 40,713.750 us | 0.20x |
| `literal-alternate/sherlock-en-nomatch` | 126.340 us | 648.683 us | 1,089.539 us | 0.19x |
| `aws-keys/full` | 8,496.462 us | 85,471.000 us | 118,245.300 us | 0.10x |
| `bounded-repeat/context` | 8,594.922 us | 146,034.400 us | 151,292.700 us | 0.06x |
| `ruff-noqa/real` | 3,406.414 us | 67,940.600 us | 102,143.000 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 847.911 us | 23,266.475 us | 28,228.050 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 107.575 us | 10,970.757 us | 11,871.214 us | 0.0098x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.082 us | 0.109 us | 0.146 us | 0.75x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.052 us | 0.076 us | 0.089 us | 0.69x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.054 us | 0.081 us | 0.099 us | 0.66x |
| `industry/mariomka-uri-count` | `Count` | 1,164.215 us | 1,862.073 us | 10,279.450 us | 0.63x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.047 us | 0.082 us | 0.098 us | 0.57x |
| `industry/mariomka-email-count` | `Count` | 262.562 us | 478.291 us | 8,844.075 us | 0.55x |
| `common/ip-match` | `IsMatch` | 0.091 us | 0.171 us | 0.189 us | 0.53x |
| `common/email-match` | `IsMatch` | 0.138 us | 0.266 us | 0.290 us | 0.52x |
| `common/match-word` | `Match` | 0.064 us | 0.127 us | 1.146 us | 0.50x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.081 us | 0.166 us | 0.186 us | 0.49x |
| `industry/leipzig-twain-count` | `Count` | 622.897 us | 1,303.378 us | 8,520.520 us | 0.48x |
| `common/date-match` | `IsMatch` | 0.051 us | 0.107 us | 0.134 us | 0.48x |
| `common/uri-miss` | `IsMatch` | 0.074 us | 0.188 us | 0.205 us | 0.39x |
| `industry/mariomka-ip-count` | `Count` | 3,123.440 us | 8,446.740 us | 16,688.267 us | 0.37x |
| `common/ip-miss` | `IsMatch` | 0.238 us | 0.701 us | 0.721 us | 0.34x |
| `common/uri-match` | `IsMatch` | 0.075 us | 0.225 us | 0.258 us | 0.34x |
| `common/matches-set` | `Count` | 57.784 us | 194.626 us | 194.736 us | 0.30x |
| `common/matches-word` | `Count` | 1.230 us | 4.213 us | 5.925 us | 0.29x |
| `common/replace-words` | `Replace` | 20.627 us | 74.632 us | 76.607 us | 0.28x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 66.930 us | 254.128 us | 507.810 us | 0.26x |
| `common/split-words` | `Split` | 13.421 us | 76.389 us | 78.281 us | 0.18x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 163.642 us | 965.004 us | 1,269.510 us | 0.17x |
| `common/date-miss` | `IsMatch` | 0.090 us | 0.552 us | 0.592 us | 0.16x |
| `common/matches-boundary` | `Count` | 25.940 us | 168.995 us | 170.731 us | 0.15x |
| `common/matches-words` | `Count` | 9.169 us | 68.954 us | 71.798 us | 0.13x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,968.958 us | 19,065.850 us | 19,700.275 us | 0.10x |
| `industry/leipzig-name-family-count` | `Count` | 977.296 us | 9,484.944 us | 16,727.367 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.029 us | 0.600 us | 0.637 us | 0.05x |
| `common/email-miss` | `IsMatch` | 0.016 us | 0.342 us | 0.366 us | 0.05x |
| `industry/leipzig-river-window-count` | `Count` | 1,434.026 us | 31,739.567 us | 39,105.600 us | 0.05x |
| `industry/leipzig-symbol-count` | `Count` | 1,004.504 us | 22,380.950 us | 29,698.050 us | 0.04x |
| `common/backtracking` | `IsMatch` | 0.027 us | 0.819 us | 0.861 us | 0.03x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 226.996 us | 8,073.720 us | 8,607.244 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 284.583 us | 11,675.214 us | 12,215.471 us | 0.02x |
<!-- END GENERATED DOTNET_PERFORMANCE BENCHMARKS -->

<!-- BEGIN GENERATED DOTNET_PERFORMANCE_COMPILED BENCHMARKS -->
## DotNetPerformance Benchmarks (Compiled)

These numbers are stored in [the Core summary](bench/Snapshots/Core.json) and refreshed incrementally from the `DotNetPerformanceReplica` suite in `Release`. They compare:
- `Utf8Regex Compiled`: direct UTF-8 input using `Utf8Regex(..., options | RegexOptions.Compiled)`
- `.NET compiled predecoded`: compiled `.NET Regex` on an already-decoded `string`
- `.NET compiled + decode`: `Encoding.UTF8.GetString(...)` on each operation, then compiled `.NET Regex`

Predecoded .NET is the primary comparator for execution time. `.NET + decode` is a secondary end-to-end indicator. `Ratio` is Utf8Regex / .NET predecoded using the matching ordinary or compiled lanes; lower is better. Tables sort by decreasing ratio.
Ratios describe recorded medians. [The compact summary](bench/Snapshots/Core.json) retains qualification verdicts and recorded snapshot hashes; the full parity report is generated from the local raw snapshot.

All stress rows below are for `Count(...)`.
Ignore-case `sherlock-casei-*` rows use `RegexOptions.IgnoreCase | RegexOptions.CultureInvariant`.

### Stress Count Workloads

| Case | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---:|---:|---:|---:|
| `literal-alternate/sherlock-zh` | 41.812 us | 35.831 us | 2,100.819 us | 1.17x |
| `literal-alternate/sherlock-en` | 370.397 us | 336.280 us | 839.647 us | 1.10x |
| `literal/sherlock-casei-en` | 79.579 us | 77.972 us | 465.808 us | 1.02x |
| `bounded-repeat/letters-ru` | 1,944.180 us | 2,040.579 us | 2,872.065 us | 0.95x |
| `literal-alternate/sherlock-en-mixed` | 164.360 us | 173.118 us | 589.949 us | 0.95x |
| `bounded-repeat/capitals` | 11,632.957 us | 13,407.767 us | 16,319.450 us | 0.87x |
| `ruff-noqa/tweaked` | 3,941.689 us | 4,551.929 us | 36,151.100 us | 0.87x |
| `literal/sherlock-ru` | 70.397 us | 89.013 us | 5,129.420 us | 0.79x |
| `literal/sherlock-casei-ru` | 152.267 us | 194.711 us | 5,435.200 us | 0.78x |
| `literal-alternate/sherlock-casei-en` | 107.295 us | 148.281 us | 814.804 us | 0.72x |
| `literal-alternate/sherlock-en-nomatch` | 125.827 us | 203.045 us | 607.554 us | 0.62x |
| `bounded-repeat/letters-en` | 1,100.097 us | 1,816.017 us | 1,946.382 us | 0.61x |
| `literal-alternate/sherlock-ru` | 1,399.028 us | 2,312.391 us | 7,331.767 us | 0.61x |
| `literal/sherlock-zh` | 13.849 us | 23.525 us | 2,170.097 us | 0.59x |
| `aws-keys/quick` | 1,942.383 us | 3,557.845 us | 35,006.633 us | 0.55x |
| `aws-keys/full` | 8,595.500 us | 18,080.880 us | 52,946.700 us | 0.48x |
| `literal/sherlock-en` | 31.290 us | 71.074 us | 433.224 us | 0.44x |
| `literal-alternate/sherlock-casei-ru` | 849.120 us | 1,948.021 us | 7,098.525 us | 0.44x |
| `dictionary/single` | 8,195.690 us | 45,321.050 us | 45,506.500 us | 0.18x |
| `ruff-noqa/real` | 3,429.291 us | 20,511.500 us | 54,534.233 us | 0.17x |
| `bounded-repeat/context` | 8,633.578 us | 68,324.700 us | 71,560.300 us | 0.13x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.079 us | 0.055 us | 0.076 us | 1.43x |
| `common/match-word` | `Match` | 0.064 us | 0.049 us | 0.933 us | 1.30x |
| `common/ip-miss` | `IsMatch` | 0.217 us | 0.174 us | 0.200 us | 1.25x |
| `common/date-match` | `IsMatch` | 0.051 us | 0.041 us | 0.071 us | 1.24x |
| `common/replace-words` | `Replace` | 20.555 us | 17.389 us | 20.018 us | 1.18x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 67.008 us | 57.755 us | 271.911 us | 1.16x |
| `common/uri-miss` | `IsMatch` | 0.072 us | 0.066 us | 0.085 us | 1.08x |
| `industry/mariomka-uri-count` | `Count` | 1,170.914 us | 1,099.215 us | 8,367.675 us | 1.07x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.050 us | 0.048 us | 0.086 us | 1.04x |
| `common/email-match` | `IsMatch` | 0.076 us | 0.080 us | 0.105 us | 0.96x |
| `industry/leipzig-river-window-count` | `Count` | 1,454.390 us | 1,548.506 us | 7,648.000 us | 0.94x |
| `industry/mariomka-ip-count` | `Count` | 3,134.942 us | 3,440.470 us | 10,619.267 us | 0.91x |
| `common/uri-match` | `IsMatch` | 0.075 us | 0.088 us | 0.119 us | 0.85x |
| `common/matches-words` | `Count` | 9.150 us | 10.929 us | 15.675 us | 0.84x |
| `industry/leipzig-symbol-count` | `Count` | 1,004.324 us | 1,221.073 us | 6,871.600 us | 0.82x |
| `common/split-words` | `Split` | 13.776 us | 20.631 us | 22.408 us | 0.67x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.022 us | 0.033 us | 0.050 us | 0.67x |
| `common/backtracking` | `IsMatch` | 0.027 us | 0.043 us | 0.074 us | 0.63x |
| `industry/mariomka-email-count` | `Count` | 265.103 us | 445.640 us | 7,545.575 us | 0.59x |
| `common/ip-match` | `IsMatch` | 0.027 us | 0.047 us | 0.067 us | 0.58x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.020 us | 0.035 us | 0.052 us | 0.57x |
| `common/matches-set` | `Count` | 57.945 us | 104.293 us | 106.345 us | 0.56x |
| `common/matches-word` | `Count` | 1.240 us | 2.329 us | 3.498 us | 0.53x |
| `industry/leipzig-twain-count` | `Count` | 627.650 us | 1,285.453 us | 7,154.278 us | 0.49x |
| `common/date-miss` | `IsMatch` | 0.090 us | 0.201 us | 0.235 us | 0.45x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.013 us | 0.032 us | 0.048 us | 0.40x |
| `industry/leipzig-name-family-count` | `Count` | 992.150 us | 2,920.746 us | 8,948.950 us | 0.34x |
| `common/one-node-backtracking` | `IsMatch` | 0.029 us | 0.097 us | 0.127 us | 0.30x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 162.781 us | 595.537 us | 861.603 us | 0.27x |
| `common/matches-boundary` | `Count` | 26.139 us | 103.419 us | 105.910 us | 0.25x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,970.133 us | 8,658.756 us | 9,157.775 us | 0.23x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.087 us | 0.115 us | 0.17x |
| `industry/rust-sherlock-ing-count` | `Count` | 286.695 us | 4,758.975 us | 5,177.220 us | 0.06x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 228.732 us | 3,925.355 us | 4,308.467 us | 0.06x |
<!-- END GENERATED DOTNET_PERFORMANCE_COMPILED BENCHMARKS -->

<!-- BEGIN GENERATED LOKAD BENCHMARKS -->
## Lokad Benchmarks

These numbers are stored in [the Core summary](bench/Snapshots/Core.json) and refreshed incrementally from the combined `LokadReplica` suite in `Release`. They compare:
- `Utf8Regex`: direct UTF-8 input
- `.NET predecoded`: `.NET Regex` on an already-decoded `string`
- `.NET + decode`: `Encoding.UTF8.GetString(...)` on each operation, then `.NET Regex`

Predecoded .NET is the primary comparator for execution time. `.NET + decode` is a secondary end-to-end indicator. `Ratio` is Utf8Regex / .NET predecoded using the matching ordinary or compiled lanes; lower is better. Tables sort by decreasing ratio.
Ratios describe recorded medians. [The compact summary](bench/Snapshots/Core.json) retains qualification verdicts and recorded snapshot hashes; the full parity report is generated from the local raw snapshot.

This combined suite covers Lokad production-style workloads, mixing coding-agent-style codebase probes over a plausible C# corpus with Lokad script whole-document counts and anchored per-sample prefix-match loops.

| Case | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---:|---:|---:|---:|
| `lokad/imports/module-imports` | 5.772 us | 6.332 us | 32.048 us | 0.91x |
| `fallback/lookahead` | 5.162 us | 5.927 us | 19.674 us | 0.87x |
| `lokad/langserv/color-short-hex` | 0.564 us | 0.803 us | 0.991 us | 0.70x |
| `lokad/lexer/identifier` | 9.152 us | 13.279 us | 16.901 us | 0.69x |
| `lokad/langserv/identifier-validator` | 4.996 us | 7.493 us | 9.038 us | 0.67x |
| `structural/ordered-keyword-window` | 11.399 us | 17.545 us | 31.676 us | 0.65x |
| `structural/method-family-call` | 5.109 us | 7.978 us | 22.195 us | 0.64x |
| `structural/method-family-generic-call` | 4.135 us | 6.561 us | 20.706 us | 0.63x |
| `lokad/lexer/doc-line` | 1.197 us | 1.906 us | 2.595 us | 0.63x |
| `lokad/docs/inline-doc-prefix` | 2.108 us | 3.462 us | 4.304 us | 0.61x |
| `structural/ordered-modifier-pair` | 10.098 us | 16.652 us | 30.161 us | 0.61x |
| `lokad/langserv/helper-identifier` | 2.642 us | 4.649 us | 5.585 us | 0.57x |
| `lokad/lexer/operator-run` | 1.286 us | 2.300 us | 2.769 us | 0.56x |
| `structural/keyword-to-generic-type` | 2.249 us | 4.058 us | 18.360 us | 0.55x |
| `literal/identifier-token` | 2.227 us | 4.359 us | 18.207 us | 0.51x |
| `lokad/style/hex-color` | 0.262 us | 0.520 us | 0.602 us | 0.50x |
| `lokad/style/cell-ref` | 0.892 us | 1.877 us | 2.039 us | 0.48x |
| `structural/ordered-keyword-pair` | 2.453 us | 5.352 us | 19.812 us | 0.46x |
| `lokad/style/range-ref` | 0.806 us | 1.806 us | 1.940 us | 0.45x |
| `literal/call-token` | 1.829 us | 4.252 us | 18.698 us | 0.43x |
| `lokad/langserv/color-rgb-hex` | 0.709 us | 1.790 us | 2.030 us | 0.40x |
| `lokad/lexer/string` | 31.339 us | 80.563 us | 83.978 us | 0.39x |
| `literal-family/type-token-family` | 9.171 us | 23.822 us | 39.304 us | 0.38x |
| `lokad/langserv/url-dashboard` | 8.287 us | 23.021 us | 23.552 us | 0.36x |
| `lokad/lexer/number` | 3.259 us | 10.678 us | 11.478 us | 0.31x |
| `structural/ordered-identifier-window` | 8.107 us | 28.375 us | 41.887 us | 0.29x |
| `literal-family/method-token-family` | 2.584 us | 9.043 us | 23.274 us | 0.29x |
| `structural/modifier-family-to-type-window` | 55.451 us | 255.680 us | 267.441 us | 0.22x |
| `literal/identifier-token-casei` | 3.419 us | 15.831 us | 29.565 us | 0.22x |
| `lokad/langserv/url-download` | 10.514 us | 50.830 us | 51.144 us | 0.21x |
| `lokad/folding/region-marker` | 5.302 us | 34.939 us | 61.546 us | 0.15x |
| `structural/keyword-family-to-capitalized-identifier` | 9.811 us | 212.412 us | 230.556 us | 0.05x |
| `structural/modifier-family-to-type-pair` | 2.861 us | 131.986 us | 146.193 us | 0.02x |
| `balancing/begin-end-blocks` | 45.590 us | 4,225.978 us | 4,228.133 us | 0.01x |
<!-- END GENERATED LOKAD BENCHMARKS -->

<!-- BEGIN GENERATED LOKAD_COMPILED BENCHMARKS -->
## Lokad Benchmarks (Compiled)

These numbers are stored in [the Core summary](bench/Snapshots/Core.json) and refreshed incrementally from the combined `LokadReplica` suite in `Release`. They compare:
- `Utf8Regex Compiled`: direct UTF-8 input using `Utf8Regex(..., options | RegexOptions.Compiled)`
- `.NET compiled predecoded`: compiled `.NET Regex` on an already-decoded `string`
- `.NET compiled + decode`: `Encoding.UTF8.GetString(...)` on each operation, then compiled `.NET Regex`

Predecoded .NET is the primary comparator for execution time. `.NET + decode` is a secondary end-to-end indicator. `Ratio` is Utf8Regex / .NET predecoded using the matching ordinary or compiled lanes; lower is better. Tables sort by decreasing ratio.
Ratios describe recorded medians. [The compact summary](bench/Snapshots/Core.json) retains qualification verdicts and recorded snapshot hashes; the full parity report is generated from the local raw snapshot.

This combined suite covers Lokad production-style workloads, mixing coding-agent-style codebase probes over a plausible C# corpus with Lokad script whole-document counts and anchored per-sample prefix-match loops.

| Case | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---:|---:|---:|---:|
| `lokad/docs/inline-doc-prefix` | 2.107 us | 1.435 us | 2.219 us | 1.47x |
| `structural/ordered-keyword-window` | 11.362 us | 8.395 us | 22.266 us | 1.35x |
| `lokad/imports/module-imports` | 5.783 us | 4.346 us | 29.047 us | 1.33x |
| `lokad/langserv/url-dashboard` | 8.235 us | 6.274 us | 6.778 us | 1.31x |
| `structural/keyword-family-to-capitalized-identifier` | 9.778 us | 7.573 us | 21.982 us | 1.29x |
| `lokad/lexer/operator-run` | 1.219 us | 0.961 us | 1.437 us | 1.27x |
| `fallback/lookahead` | 5.103 us | 4.131 us | 17.399 us | 1.24x |
| `lokad/lexer/identifier` | 9.454 us | 7.819 us | 10.696 us | 1.21x |
| `structural/ordered-modifier-pair` | 10.130 us | 8.443 us | 21.768 us | 1.20x |
| `lokad/langserv/identifier-validator` | 4.991 us | 4.284 us | 5.826 us | 1.17x |
| `lokad/lexer/doc-line` | 1.200 us | 1.038 us | 1.813 us | 1.16x |
| `lokad/langserv/color-short-hex` | 0.529 us | 0.471 us | 0.675 us | 1.12x |
| `lokad/style/range-ref` | 0.804 us | 0.730 us | 0.866 us | 1.10x |
| `lokad/style/cell-ref` | 0.889 us | 0.833 us | 1.013 us | 1.07x |
| `lokad/lexer/string` | 31.434 us | 29.967 us | 32.936 us | 1.05x |
| `structural/modifier-family-to-type-window` | 55.631 us | 54.674 us | 70.815 us | 1.02x |
| `structural/method-family-call` | 5.092 us | 5.017 us | 18.780 us | 1.02x |
| `lokad/langserv/helper-identifier` | 2.651 us | 2.695 us | 3.531 us | 0.98x |
| `lokad/style/hex-color` | 0.212 us | 0.227 us | 0.306 us | 0.93x |
| `structural/method-family-generic-call` | 4.178 us | 4.532 us | 17.805 us | 0.92x |
| `lokad/lexer/number` | 3.245 us | 3.829 us | 4.807 us | 0.85x |
| `lokad/langserv/url-download` | 10.435 us | 12.792 us | 12.661 us | 0.82x |
| `literal-family/type-token-family` | 9.184 us | 11.434 us | 25.932 us | 0.80x |
| `lokad/langserv/color-rgb-hex` | 0.672 us | 0.850 us | 1.089 us | 0.79x |
| `structural/ordered-identifier-window` | 8.066 us | 10.232 us | 24.016 us | 0.79x |
| `structural/keyword-to-generic-type` | 2.236 us | 3.466 us | 17.179 us | 0.65x |
| `literal/identifier-token-casei` | 3.413 us | 5.367 us | 19.800 us | 0.64x |
| `structural/ordered-keyword-pair` | 2.476 us | 4.083 us | 17.910 us | 0.61x |
| `literal-family/method-token-family` | 2.594 us | 5.079 us | 19.159 us | 0.51x |
| `literal/identifier-token` | 2.248 us | 4.668 us | 17.909 us | 0.48x |
| `literal/call-token` | 1.834 us | 3.914 us | 17.548 us | 0.47x |
| `structural/modifier-family-to-type-pair` | 2.854 us | 10.480 us | 24.565 us | 0.27x |
| `lokad/folding/region-marker` | 5.283 us | 35.024 us | 62.201 us | 0.15x |
| `balancing/begin-end-blocks` | 45.636 us | 458.609 us | 497.360 us | 0.10x |
<!-- END GENERATED LOKAD_COMPILED BENCHMARKS -->

<details>
<summary>Regenerating benchmark tables</summary>

The compact summaries in `bench/Snapshots/` regenerate the README tables offline
through the existing `--rewrite-*-benchmark-markdown` commands. Ordinary tests need
no raw measurements or downloads. Regeneration preserves recorded observations;
it does not qualify the current engine or create a new benchmark run.

Refreshes and full evidence checks use local raw snapshots under
`artifacts/benchmark-refresh/current/`. `--export-benchmark-summaries` updates the
compact summaries from those files; `--rewrite-readme-parity-report` generates the
expanded Core report there on demand. Use `tools/bench.ps1`, build once and reuse
matching binaries with `-SkipBuild`. Keep or share raw outputs when useful; there
is no required archive service or upload step.

</details>
