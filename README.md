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
| `literal/sherlock-zh` | 13.958 us | 18.487 us | 2,186.562 us | 0.75x |
| `literal/sherlock-ru` | 67.894 us | 97.607 us | 5,194.273 us | 0.70x |
| `literal-alternate/sherlock-zh` | 42.895 us | 67.844 us | 2,188.803 us | 0.63x |
| `ruff-noqa/tweaked` | 3,939.884 us | 7,594.236 us | 41,403.700 us | 0.52x |
| `literal/sherlock-casei-en` | 77.764 us | 184.588 us | 680.047 us | 0.42x |
| `literal/sherlock-casei-ru` | 145.372 us | 360.606 us | 5,503.208 us | 0.40x |
| `bounded-repeat/letters-en` | 1,051.117 us | 2,787.393 us | 2,956.485 us | 0.38x |
| `literal/sherlock-en` | 31.090 us | 85.521 us | 481.304 us | 0.36x |
| `bounded-repeat/letters-ru` | 1,908.237 us | 5,772.171 us | 6,630.908 us | 0.33x |
| `dictionary/single` | 8,050.660 us | 25,499.800 us | 25,630.433 us | 0.32x |
| `literal-alternate/sherlock-en-mixed` | 174.253 us | 581.949 us | 1,051.192 us | 0.30x |
| `literal-alternate/sherlock-ru` | 1,402.377 us | 4,725.000 us | 10,055.900 us | 0.30x |
| `bounded-repeat/capitals` | 11,479.900 us | 45,843.150 us | 53,137.550 us | 0.25x |
| `literal-alternate/sherlock-en` | 344.364 us | 1,476.906 us | 1,991.550 us | 0.23x |
| `aws-keys/quick` | 1,870.990 us | 9,385.150 us | 40,105.800 us | 0.20x |
| `literal-alternate/sherlock-en-nomatch` | 125.585 us | 643.344 us | 1,109.269 us | 0.20x |
| `aws-keys/full` | 9,209.889 us | 84,416.400 us | 114,629.200 us | 0.11x |
| `bounded-repeat/context` | 8,507.967 us | 147,708.600 us | 152,152.700 us | 0.06x |
| `ruff-noqa/real` | 3,395.278 us | 69,797.500 us | 100,852.400 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 844.951 us | 22,492.575 us | 27,629.600 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 101.318 us | 11,583.371 us | 12,444.943 us | 0.0087x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.084 us | 0.108 us | 0.142 us | 0.77x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.049 us | 0.075 us | 0.088 us | 0.65x |
| `industry/mariomka-uri-count` | `Count` | 1,155.885 us | 1,887.008 us | 21,596.567 us | 0.61x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.050 us | 0.082 us | 0.100 us | 0.61x |
| `industry/mariomka-email-count` | `Count` | 272.588 us | 496.370 us | 8,701.575 us | 0.55x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.043 us | 0.082 us | 0.097 us | 0.53x |
| `common/email-match` | `IsMatch` | 0.139 us | 0.263 us | 0.290 us | 0.53x |
| `common/ip-match` | `IsMatch` | 0.090 us | 0.177 us | 0.196 us | 0.51x |
| `common/uri-miss` | `IsMatch` | 0.094 us | 0.186 us | 0.205 us | 0.51x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.082 us | 0.168 us | 0.184 us | 0.49x |
| `industry/leipzig-twain-count` | `Count` | 624.492 us | 1,298.280 us | 8,478.089 us | 0.48x |
| `common/date-match` | `IsMatch` | 0.050 us | 0.108 us | 0.137 us | 0.47x |
| `common/uri-match` | `IsMatch` | 0.097 us | 0.226 us | 0.262 us | 0.43x |
| `common/match-word` | `Match` | 0.051 us | 0.126 us | 1.177 us | 0.40x |
| `industry/mariomka-ip-count` | `Count` | 3,108.648 us | 8,261.256 us | 30,616.900 us | 0.38x |
| `common/ip-miss` | `IsMatch` | 0.260 us | 0.719 us | 0.734 us | 0.36x |
| `common/matches-set` | `Count` | 58.686 us | 191.606 us | 192.723 us | 0.31x |
| `common/matches-word` | `Count` | 1.234 us | 4.096 us | 5.856 us | 0.30x |
| `common/replace-words` | `Replace` | 20.733 us | 76.612 us | 77.916 us | 0.27x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 62.327 us | 258.121 us | 518.999 us | 0.24x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 165.226 us | 954.345 us | 1,271.498 us | 0.17x |
| `common/split-words` | `Split` | 13.379 us | 79.125 us | 80.702 us | 0.17x |
| `common/date-miss` | `IsMatch` | 0.088 us | 0.556 us | 0.582 us | 0.16x |
| `common/matches-boundary` | `Count` | 24.846 us | 169.471 us | 173.309 us | 0.15x |
| `common/matches-words` | `Count` | 8.961 us | 69.813 us | 70.602 us | 0.13x |
| `industry/leipzig-name-family-count` | `Count` | 1,002.409 us | 9,738.100 us | 17,017.867 us | 0.10x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,907.918 us | 19,571.050 us | 20,134.150 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.030 us | 0.605 us | 0.637 us | 0.05x |
| `industry/leipzig-river-window-count` | `Count` | 1,432.708 us | 31,606.867 us | 39,046.550 us | 0.05x |
| `industry/leipzig-symbol-count` | `Count` | 1,001.693 us | 22,708.275 us | 29,667.100 us | 0.04x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.336 us | 0.364 us | 0.04x |
| `common/backtracking` | `IsMatch` | 0.033 us | 0.822 us | 0.866 us | 0.04x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 250.514 us | 8,087.820 us | 8,622.733 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 284.947 us | 11,662.614 us | 12,293.571 us | 0.02x |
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
| `literal-alternate/sherlock-zh` | 43.412 us | 36.052 us | 2,113.237 us | 1.20x |
| `literal/sherlock-casei-en` | 77.919 us | 75.910 us | 436.790 us | 1.03x |
| `literal-alternate/sherlock-en` | 343.618 us | 339.950 us | 751.664 us | 1.01x |
| `literal-alternate/sherlock-en-mixed` | 174.679 us | 174.424 us | 630.926 us | 1.00x |
| `bounded-repeat/letters-ru` | 1,905.515 us | 2,038.627 us | 2,901.273 us | 0.93x |
| `ruff-noqa/tweaked` | 3,996.595 us | 4,535.247 us | 35,819.450 us | 0.88x |
| `bounded-repeat/capitals` | 11,531.917 us | 13,222.967 us | 20,185.550 us | 0.87x |
| `literal-alternate/sherlock-casei-en` | 100.527 us | 130.780 us | 700.914 us | 0.77x |
| `literal/sherlock-ru` | 68.058 us | 92.238 us | 5,181.807 us | 0.74x |
| `literal/sherlock-casei-ru` | 142.399 us | 220.492 us | 5,273.686 us | 0.65x |
| `literal-alternate/sherlock-en-nomatch` | 124.438 us | 198.430 us | 603.933 us | 0.63x |
| `literal-alternate/sherlock-ru` | 1,406.051 us | 2,313.309 us | 7,524.825 us | 0.61x |
| `literal/sherlock-zh` | 13.976 us | 23.622 us | 2,144.389 us | 0.59x |
| `bounded-repeat/letters-en` | 1,052.604 us | 1,808.133 us | 1,920.000 us | 0.58x |
| `aws-keys/quick` | 1,890.022 us | 3,535.657 us | 34,821.267 us | 0.53x |
| `aws-keys/full` | 9,594.856 us | 18,128.480 us | 49,202.900 us | 0.53x |
| `literal-alternate/sherlock-casei-ru` | 845.990 us | 1,928.887 us | 6,917.525 us | 0.44x |
| `literal/sherlock-en` | 31.166 us | 74.982 us | 440.854 us | 0.42x |
| `dictionary/single` | 8,080.520 us | 44,967.750 us | 44,885.800 us | 0.18x |
| `ruff-noqa/real` | 3,444.617 us | 20,365.225 us | 55,109.000 us | 0.17x |
| `bounded-repeat/context` | 8,478.567 us | 68,202.750 us | 71,164.650 us | 0.12x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-date-match` | `IsMatch` | 0.049 us | 0.032 us | 0.049 us | 1.56x |
| `common/uri-miss` | `IsMatch` | 0.094 us | 0.064 us | 0.084 us | 1.46x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.078 us | 0.054 us | 0.076 us | 1.43x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.039 us | 0.030 us | 0.046 us | 1.29x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.045 us | 0.035 us | 0.051 us | 1.29x |
| `common/ip-miss` | `IsMatch` | 0.229 us | 0.180 us | 0.203 us | 1.28x |
| `common/replace-words` | `Replace` | 20.684 us | 17.647 us | 18.828 us | 1.17x |
| `common/date-match` | `IsMatch` | 0.049 us | 0.044 us | 0.073 us | 1.12x |
| `common/uri-match` | `IsMatch` | 0.096 us | 0.088 us | 0.120 us | 1.09x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 62.454 us | 57.292 us | 280.001 us | 1.09x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.052 us | 0.048 us | 0.085 us | 1.08x |
| `industry/mariomka-uri-count` | `Count` | 1,164.308 us | 1,102.472 us | 12,166.200 us | 1.06x |
| `common/match-word` | `Match` | 0.050 us | 0.050 us | 0.960 us | 1.00x |
| `common/email-match` | `IsMatch` | 0.075 us | 0.080 us | 0.108 us | 0.95x |
| `industry/leipzig-river-window-count` | `Count` | 1,441.858 us | 1,530.908 us | 8,074.720 us | 0.94x |
| `industry/mariomka-ip-count` | `Count` | 3,126.662 us | 3,409.400 us | 15,786.100 us | 0.92x |
| `common/matches-words` | `Count` | 8.954 us | 10.762 us | 13.911 us | 0.83x |
| `industry/leipzig-symbol-count` | `Count` | 999.916 us | 1,218.771 us | 6,998.500 us | 0.82x |
| `common/backtracking` | `IsMatch` | 0.032 us | 0.044 us | 0.072 us | 0.73x |
| `common/split-words` | `Split` | 13.212 us | 19.509 us | 21.548 us | 0.68x |
| `industry/mariomka-email-count` | `Count` | 273.000 us | 467.183 us | 7,572.250 us | 0.58x |
| `common/matches-set` | `Count` | 58.512 us | 103.378 us | 105.428 us | 0.57x |
| `common/matches-word` | `Count` | 1.228 us | 2.297 us | 3.519 us | 0.53x |
| `common/ip-match` | `IsMatch` | 0.025 us | 0.047 us | 0.067 us | 0.53x |
| `industry/leipzig-twain-count` | `Count` | 622.910 us | 1,291.024 us | 7,447.140 us | 0.48x |
| `common/date-miss` | `IsMatch` | 0.087 us | 0.195 us | 0.237 us | 0.45x |
| `common/one-node-backtracking` | `IsMatch` | 0.031 us | 0.090 us | 0.127 us | 0.34x |
| `industry/leipzig-name-family-count` | `Count` | 994.557 us | 3,030.952 us | 8,225.925 us | 0.33x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 164.655 us | 585.837 us | 848.769 us | 0.28x |
| `common/matches-boundary` | `Count` | 25.052 us | 104.362 us | 106.907 us | 0.24x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,915.051 us | 8,736.344 us | 9,868.800 us | 0.22x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.087 us | 0.116 us | 0.18x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 250.625 us | 3,933.458 us | 4,297.989 us | 0.06x |
| `industry/rust-sherlock-ing-count` | `Count` | 285.333 us | 4,728.794 us | 5,159.440 us | 0.06x |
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
| `lokad/imports/module-imports` | 5.741 us | 6.306 us | 31.799 us | 0.91x |
| `fallback/lookahead` | 5.203 us | 6.052 us | 20.242 us | 0.86x |
| `lokad/langserv/color-short-hex` | 0.533 us | 0.812 us | 0.989 us | 0.66x |
| `lokad/langserv/identifier-validator` | 4.737 us | 7.317 us | 8.831 us | 0.65x |
| `structural/ordered-keyword-window` | 11.317 us | 17.720 us | 31.962 us | 0.64x |
| `structural/method-family-generic-call` | 4.131 us | 6.495 us | 21.354 us | 0.64x |
| `lokad/lexer/identifier` | 8.764 us | 13.799 us | 16.736 us | 0.64x |
| `structural/ordered-modifier-pair` | 10.072 us | 16.749 us | 30.692 us | 0.60x |
| `structural/method-family-call` | 4.909 us | 8.203 us | 22.326 us | 0.60x |
| `lokad/lexer/doc-line` | 1.084 us | 1.849 us | 2.573 us | 0.59x |
| `lokad/docs/inline-doc-prefix` | 1.951 us | 3.425 us | 4.219 us | 0.57x |
| `structural/keyword-to-generic-type` | 2.220 us | 4.025 us | 18.536 us | 0.55x |
| `lokad/langserv/helper-identifier` | 2.481 us | 4.708 us | 5.585 us | 0.53x |
| `literal/identifier-token` | 2.199 us | 4.235 us | 17.882 us | 0.52x |
| `lokad/lexer/operator-run` | 1.129 us | 2.333 us | 2.765 us | 0.48x |
| `structural/ordered-keyword-pair` | 2.498 us | 5.394 us | 19.976 us | 0.46x |
| `lokad/style/cell-ref` | 0.826 us | 1.898 us | 2.133 us | 0.44x |
| `literal/call-token` | 1.811 us | 4.210 us | 18.169 us | 0.43x |
| `lokad/style/hex-color` | 0.218 us | 0.517 us | 0.601 us | 0.42x |
| `lokad/style/range-ref` | 0.758 us | 1.805 us | 1.927 us | 0.42x |
| `literal-family/type-token-family` | 9.107 us | 23.668 us | 37.979 us | 0.38x |
| `lokad/lexer/string` | 31.495 us | 82.938 us | 87.163 us | 0.38x |
| `lokad/langserv/color-rgb-hex` | 0.650 us | 1.790 us | 2.030 us | 0.36x |
| `lokad/langserv/url-dashboard` | 8.294 us | 23.318 us | 23.477 us | 0.36x |
| `structural/ordered-identifier-window` | 8.156 us | 28.430 us | 42.475 us | 0.29x |
| `literal-family/method-token-family` | 2.607 us | 9.184 us | 23.589 us | 0.28x |
| `lokad/lexer/number` | 3.018 us | 10.705 us | 12.002 us | 0.28x |
| `literal/identifier-token-casei` | 3.879 us | 15.147 us | 29.786 us | 0.26x |
| `structural/modifier-family-to-type-window` | 57.159 us | 251.569 us | 266.476 us | 0.23x |
| `lokad/langserv/url-download` | 10.515 us | 49.880 us | 51.058 us | 0.21x |
| `lokad/folding/region-marker` | 5.480 us | 34.873 us | 62.591 us | 0.16x |
| `structural/keyword-family-to-capitalized-identifier` | 8.812 us | 222.021 us | 238.177 us | 0.04x |
| `structural/modifier-family-to-type-pair` | 2.874 us | 136.123 us | 150.759 us | 0.02x |
| `balancing/begin-end-blocks` | 45.695 us | 4,250.763 us | 4,232.617 us | 0.01x |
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
| `lokad/docs/inline-doc-prefix` | 1.976 us | 1.424 us | 2.206 us | 1.39x |
| `structural/ordered-keyword-window` | 11.386 us | 8.436 us | 22.580 us | 1.35x |
| `lokad/langserv/url-dashboard` | 8.341 us | 6.273 us | 6.721 us | 1.33x |
| `lokad/imports/module-imports` | 5.732 us | 4.389 us | 29.524 us | 1.31x |
| `fallback/lookahead` | 5.239 us | 4.142 us | 17.789 us | 1.26x |
| `structural/ordered-modifier-pair` | 10.102 us | 8.520 us | 22.199 us | 1.19x |
| `lokad/lexer/operator-run` | 1.089 us | 0.933 us | 1.405 us | 1.17x |
| `structural/keyword-family-to-capitalized-identifier` | 8.872 us | 7.651 us | 22.226 us | 1.16x |
| `lokad/lexer/identifier` | 8.780 us | 7.813 us | 10.833 us | 1.12x |
| `lokad/langserv/identifier-validator` | 4.728 us | 4.235 us | 5.699 us | 1.12x |
| `lokad/lexer/doc-line` | 1.099 us | 1.047 us | 1.820 us | 1.05x |
| `lokad/style/range-ref` | 0.756 us | 0.726 us | 0.864 us | 1.04x |
| `structural/modifier-family-to-type-window` | 57.113 us | 55.034 us | 70.590 us | 1.04x |
| `lokad/lexer/string` | 31.297 us | 30.187 us | 33.322 us | 1.04x |
| `lokad/style/cell-ref` | 0.830 us | 0.821 us | 1.043 us | 1.01x |
| `lokad/langserv/color-short-hex` | 0.468 us | 0.475 us | 0.664 us | 0.99x |
| `structural/method-family-call` | 4.905 us | 5.044 us | 18.786 us | 0.97x |
| `lokad/langserv/helper-identifier` | 2.534 us | 2.689 us | 3.575 us | 0.94x |
| `structural/method-family-generic-call` | 4.118 us | 4.553 us | 18.501 us | 0.90x |
| `lokad/style/hex-color` | 0.201 us | 0.233 us | 0.318 us | 0.86x |
| `lokad/langserv/url-download` | 10.557 us | 12.325 us | 12.892 us | 0.86x |
| `literal-family/type-token-family` | 9.075 us | 11.241 us | 25.421 us | 0.81x |
| `lokad/lexer/number` | 2.962 us | 3.780 us | 4.865 us | 0.78x |
| `structural/ordered-identifier-window` | 8.123 us | 10.593 us | 24.647 us | 0.77x |
| `lokad/langserv/color-rgb-hex` | 0.590 us | 0.836 us | 1.083 us | 0.71x |
| `literal/identifier-token-casei` | 3.886 us | 5.890 us | 20.052 us | 0.66x |
| `structural/keyword-to-generic-type` | 2.212 us | 3.384 us | 17.317 us | 0.65x |
| `structural/ordered-keyword-pair` | 2.504 us | 4.088 us | 17.799 us | 0.61x |
| `literal-family/method-token-family` | 2.614 us | 5.018 us | 19.387 us | 0.52x |
| `literal/identifier-token` | 2.183 us | 4.209 us | 17.611 us | 0.52x |
| `literal/call-token` | 1.804 us | 3.858 us | 17.129 us | 0.47x |
| `structural/modifier-family-to-type-pair` | 2.868 us | 10.509 us | 24.597 us | 0.27x |
| `lokad/folding/region-marker` | 5.488 us | 34.955 us | 62.497 us | 0.16x |
| `balancing/begin-end-blocks` | 45.650 us | 459.040 us | 489.593 us | 0.10x |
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
