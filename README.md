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
| `literal/sherlock-zh` | 14.105 us | 19.040 us | 2,183.554 us | 0.74x |
| `literal/sherlock-ru` | 71.239 us | 96.996 us | 5,330.100 us | 0.73x |
| `ruff-noqa/tweaked` | 3,922.400 us | 7,635.691 us | 44,695.800 us | 0.51x |
| `literal/sherlock-casei-ru` | 148.307 us | 365.490 us | 5,589.793 us | 0.41x |
| `literal/sherlock-casei-en` | 77.863 us | 193.073 us | 609.376 us | 0.40x |
| `bounded-repeat/letters-en` | 1,103.678 us | 2,838.270 us | 2,974.096 us | 0.39x |
| `literal-alternate/sherlock-zh` | 27.074 us | 70.081 us | 2,187.083 us | 0.39x |
| `literal/sherlock-en` | 31.627 us | 86.494 us | 469.756 us | 0.37x |
| `bounded-repeat/letters-ru` | 1,930.064 us | 5,869.723 us | 6,779.883 us | 0.33x |
| `dictionary/single` | 8,315.040 us | 26,281.800 us | 26,166.833 us | 0.32x |
| `literal-alternate/sherlock-ru` | 1,422.802 us | 4,795.950 us | 10,204.550 us | 0.30x |
| `literal-alternate/sherlock-en-mixed` | 158.530 us | 599.652 us | 1,036.362 us | 0.26x |
| `bounded-repeat/capitals` | 11,633.757 us | 46,154.200 us | 49,876.550 us | 0.25x |
| `literal-alternate/sherlock-en` | 355.553 us | 1,522.696 us | 2,046.531 us | 0.23x |
| `aws-keys/quick` | 1,903.190 us | 9,692.756 us | 48,289.150 us | 0.20x |
| `literal-alternate/sherlock-en-nomatch` | 128.884 us | 662.804 us | 1,110.601 us | 0.19x |
| `aws-keys/full` | 8,682.544 us | 87,745.600 us | 118,046.000 us | 0.10x |
| `bounded-repeat/context` | 8,721.622 us | 148,173.300 us | 153,162.400 us | 0.06x |
| `ruff-noqa/real` | 3,491.086 us | 75,314.100 us | 91,844.500 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 855.159 us | 23,163.250 us | 28,500.250 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 121.323 us | 11,351.843 us | 12,196.000 us | 0.01x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-float-match` | `IsMatch` | 0.050 us | 0.076 us | 0.090 us | 0.65x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.053 us | 0.085 us | 0.102 us | 0.63x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.068 us | 0.111 us | 0.150 us | 0.61x |
| `industry/mariomka-uri-count` | `Count` | 1,098.697 us | 1,942.215 us | 10,601.533 us | 0.57x |
| `common/ip-match` | `IsMatch` | 0.098 us | 0.174 us | 0.194 us | 0.56x |
| `industry/mariomka-email-count` | `Count` | 273.721 us | 499.391 us | 9,016.650 us | 0.55x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.045 us | 0.082 us | 0.098 us | 0.55x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.083 us | 0.168 us | 0.186 us | 0.49x |
| `industry/leipzig-twain-count` | `Count` | 656.034 us | 1,381.730 us | 8,798.675 us | 0.47x |
| `common/email-match` | `IsMatch` | 0.124 us | 0.264 us | 0.290 us | 0.47x |
| `common/email-miss` | `IsMatch` | 0.136 us | 0.345 us | 0.370 us | 0.39x |
| `industry/mariomka-ip-count` | `Count` | 3,161.896 us | 8,471.067 us | 30,704.800 us | 0.37x |
| `common/date-match` | `IsMatch` | 0.040 us | 0.110 us | 0.140 us | 0.37x |
| `common/ip-miss` | `IsMatch` | 0.259 us | 0.741 us | 0.763 us | 0.35x |
| `common/uri-match` | `IsMatch` | 0.080 us | 0.231 us | 0.267 us | 0.35x |
| `common/uri-miss` | `IsMatch` | 0.061 us | 0.200 us | 0.219 us | 0.31x |
| `common/matches-set` | `Count` | 59.401 us | 199.091 us | 202.306 us | 0.30x |
| `common/matches-word` | `Count` | 1.251 us | 4.240 us | 6.042 us | 0.30x |
| `common/match-word` | `Match` | 0.032 us | 0.129 us | 1.175 us | 0.25x |
| `common/replace-words` | `Replace` | 16.648 us | 80.480 us | 82.360 us | 0.21x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 47.625 us | 259.854 us | 508.192 us | 0.18x |
| `common/matches-boundary` | `Count` | 30.141 us | 167.148 us | 168.898 us | 0.18x |
| `common/split-words` | `Split` | 13.730 us | 79.624 us | 81.129 us | 0.17x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 167.491 us | 980.188 us | 1,299.654 us | 0.17x |
| `common/date-miss` | `IsMatch` | 0.080 us | 0.555 us | 0.596 us | 0.14x |
| `common/matches-words` | `Count` | 9.238 us | 70.427 us | 72.541 us | 0.13x |
| `industry/leipzig-name-family-count` | `Count` | 1,011.524 us | 9,927.650 us | 17,230.000 us | 0.10x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,979.333 us | 19,662.150 us | 20,147.800 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.035 us | 0.624 us | 0.663 us | 0.06x |
| `industry/leipzig-river-window-count` | `Count` | 1,462.567 us | 31,779.367 us | 46,704.050 us | 0.05x |
| `common/backtracking` | `IsMatch` | 0.036 us | 0.834 us | 0.874 us | 0.04x |
| `industry/leipzig-symbol-count` | `Count` | 1,013.091 us | 23,993.475 us | 32,854.700 us | 0.04x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 244.839 us | 8,241.200 us | 8,764.022 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 287.246 us | 11,842.986 us | 12,538.214 us | 0.02x |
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
| `literal/sherlock-casei-en` | 78.054 us | 79.589 us | 513.413 us | 0.98x |
| `literal-alternate/sherlock-en` | 355.037 us | 373.362 us | 834.723 us | 0.95x |
| `bounded-repeat/letters-ru` | 1,929.272 us | 2,061.549 us | 2,916.585 us | 0.94x |
| `literal-alternate/sherlock-en-mixed` | 157.955 us | 176.924 us | 630.831 us | 0.89x |
| `bounded-repeat/capitals` | 11,681.671 us | 13,514.950 us | 16,487.925 us | 0.86x |
| `ruff-noqa/tweaked` | 3,933.525 us | 4,559.565 us | 39,328.550 us | 0.86x |
| `literal-alternate/sherlock-casei-en` | 120.713 us | 148.605 us | 677.464 us | 0.81x |
| `literal/sherlock-ru` | 71.515 us | 89.189 us | 5,243.793 us | 0.80x |
| `literal/sherlock-casei-ru` | 151.905 us | 197.172 us | 5,439.760 us | 0.77x |
| `literal-alternate/sherlock-zh` | 27.101 us | 36.269 us | 2,152.568 us | 0.75x |
| `literal-alternate/sherlock-en-nomatch` | 128.994 us | 203.287 us | 601.831 us | 0.63x |
| `literal-alternate/sherlock-ru` | 1,422.651 us | 2,343.619 us | 7,496.000 us | 0.61x |
| `bounded-repeat/letters-en` | 1,104.885 us | 1,838.880 us | 1,971.208 us | 0.60x |
| `literal/sherlock-zh` | 14.148 us | 24.109 us | 2,164.256 us | 0.59x |
| `aws-keys/quick` | 1,900.467 us | 3,630.733 us | 40,546.500 us | 0.52x |
| `aws-keys/full` | 8,651.144 us | 18,819.740 us | 51,247.267 us | 0.46x |
| `literal-alternate/sherlock-casei-ru` | 859.220 us | 1,980.189 us | 7,225.125 us | 0.43x |
| `literal/sherlock-en` | 31.501 us | 75.124 us | 426.139 us | 0.42x |
| `dictionary/single` | 8,292.510 us | 45,862.000 us | 45,765.950 us | 0.18x |
| `ruff-noqa/real` | 3,503.005 us | 21,314.950 us | 51,492.633 us | 0.16x |
| `bounded-repeat/context` | 8,744.189 us | 69,158.550 us | 72,463.000 us | 0.13x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/mariomka-uri-count` | `Count` | 1,093.220 us | 1,107.957 us | 8,550.200 us | 0.99x |
| `industry/leipzig-river-window-count` | `Count` | 1,461.975 us | 1,524.218 us | 17,345.875 us | 0.96x |
| `common/replace-words` | `Replace` | 16.706 us | 17.750 us | 19.113 us | 0.94x |
| `common/date-match` | `IsMatch` | 0.040 us | 0.043 us | 0.075 us | 0.93x |
| `industry/mariomka-ip-count` | `Count` | 3,171.221 us | 3,455.809 us | 11,076.033 us | 0.92x |
| `common/uri-miss` | `IsMatch` | 0.061 us | 0.067 us | 0.087 us | 0.90x |
| `common/uri-match` | `IsMatch` | 0.078 us | 0.089 us | 0.121 us | 0.89x |
| `common/matches-words` | `Count` | 9.207 us | 10.882 us | 13.926 us | 0.85x |
| `industry/leipzig-symbol-count` | `Count` | 1,012.376 us | 1,226.563 us | 7,637.000 us | 0.83x |
| `common/backtracking` | `IsMatch` | 0.036 us | 0.044 us | 0.075 us | 0.82x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 48.008 us | 60.126 us | 278.689 us | 0.80x |
| `common/match-word` | `Match` | 0.033 us | 0.048 us | 0.964 us | 0.68x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.022 us | 0.032 us | 0.051 us | 0.67x |
| `common/split-words` | `Split` | 13.749 us | 21.163 us | 23.056 us | 0.65x |
| `common/email-match` | `IsMatch` | 0.052 us | 0.081 us | 0.108 us | 0.65x |
| `common/ip-match` | `IsMatch` | 0.031 us | 0.048 us | 0.068 us | 0.64x |
| `common/email-miss` | `IsMatch` | 0.055 us | 0.089 us | 0.117 us | 0.62x |
| `industry/mariomka-email-count` | `Count` | 274.197 us | 466.372 us | 7,861.900 us | 0.59x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.020 us | 0.036 us | 0.052 us | 0.57x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.028 us | 0.049 us | 0.091 us | 0.57x |
| `common/matches-set` | `Count` | 59.631 us | 106.430 us | 108.663 us | 0.56x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.030 us | 0.056 us | 0.077 us | 0.53x |
| `common/matches-word` | `Count` | 1.249 us | 2.381 us | 3.627 us | 0.52x |
| `industry/leipzig-twain-count` | `Count` | 657.686 us | 1,340.707 us | 7,654.256 us | 0.49x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.013 us | 0.033 us | 0.048 us | 0.40x |
| `common/date-miss` | `IsMatch` | 0.079 us | 0.198 us | 0.235 us | 0.40x |
| `common/one-node-backtracking` | `IsMatch` | 0.035 us | 0.090 us | 0.130 us | 0.39x |
| `common/ip-miss` | `IsMatch` | 0.071 us | 0.180 us | 0.204 us | 0.39x |
| `industry/leipzig-name-family-count` | `Count` | 1,022.051 us | 3,096.056 us | 8,170.775 us | 0.33x |
| `common/matches-boundary` | `Count` | 30.257 us | 104.927 us | 106.217 us | 0.29x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 167.702 us | 598.566 us | 828.610 us | 0.28x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,986.234 us | 8,777.322 us | 9,379.163 us | 0.23x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 247.694 us | 3,960.515 us | 4,359.594 us | 0.06x |
| `industry/rust-sherlock-ing-count` | `Count` | 285.769 us | 4,770.894 us | 5,207.707 us | 0.06x |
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
| `lokad/lexer/operator-run` | 1.618 us | 2.340 us | 2.812 us | 0.69x |
| `lokad/imports/module-imports` | 4.320 us | 6.468 us | 32.898 us | 0.67x |
| `structural/keyword-to-generic-type` | 2.240 us | 4.082 us | 18.629 us | 0.55x |
| `literal/identifier-token` | 2.262 us | 4.380 us | 18.274 us | 0.52x |
| `fallback/lookahead` | 3.010 us | 6.032 us | 20.122 us | 0.50x |
| `structural/ordered-keyword-pair` | 2.472 us | 5.435 us | 20.352 us | 0.45x |
| `literal/call-token` | 1.860 us | 4.333 us | 18.330 us | 0.43x |
| `structural/method-family-call` | 3.262 us | 8.162 us | 22.200 us | 0.40x |
| `structural/method-family-generic-call` | 2.653 us | 6.800 us | 21.312 us | 0.39x |
| `structural/ordered-keyword-window` | 6.888 us | 17.735 us | 32.169 us | 0.39x |
| `literal-family/type-token-family` | 9.277 us | 24.043 us | 39.454 us | 0.39x |
| `lokad/lexer/number` | 4.092 us | 10.868 us | 11.880 us | 0.38x |
| `lokad/lexer/string` | 29.960 us | 81.948 us | 86.490 us | 0.37x |
| `lokad/style/range-ref` | 0.658 us | 1.886 us | 2.017 us | 0.35x |
| `lokad/langserv/color-short-hex` | 0.284 us | 0.828 us | 1.012 us | 0.34x |
| `lokad/docs/inline-doc-prefix` | 1.163 us | 3.483 us | 4.263 us | 0.33x |
| `lokad/style/cell-ref` | 0.605 us | 1.926 us | 2.196 us | 0.31x |
| `lokad/langserv/identifier-validator` | 2.362 us | 7.563 us | 9.185 us | 0.31x |
| `lokad/lexer/identifier` | 4.222 us | 13.813 us | 16.824 us | 0.31x |
| `lokad/lexer/doc-line` | 0.558 us | 1.895 us | 2.643 us | 0.29x |
| `literal-family/method-token-family` | 2.648 us | 9.453 us | 23.425 us | 0.28x |
| `structural/ordered-identifier-window` | 7.955 us | 28.701 us | 42.839 us | 0.28x |
| `lokad/langserv/helper-identifier` | 1.249 us | 4.761 us | 5.695 us | 0.26x |
| `lokad/style/hex-color` | 0.127 us | 0.500 us | 0.574 us | 0.25x |
| `lokad/langserv/url-dashboard` | 5.877 us | 23.670 us | 24.066 us | 0.25x |
| `literal/identifier-token-casei` | 3.376 us | 15.503 us | 30.131 us | 0.22x |
| `lokad/langserv/color-rgb-hex` | 0.367 us | 1.822 us | 2.047 us | 0.20x |
| `lokad/langserv/url-download` | 8.646 us | 51.615 us | 52.094 us | 0.17x |
| `lokad/folding/region-marker` | 5.393 us | 36.323 us | 64.875 us | 0.15x |
| `structural/modifier-family-to-type-window` | 36.611 us | 257.312 us | 274.242 us | 0.14x |
| `structural/ordered-modifier-pair` | 2.225 us | 17.192 us | 31.089 us | 0.13x |
| `structural/keyword-family-to-capitalized-identifier` | 7.278 us | 225.306 us | 240.980 us | 0.03x |
| `structural/modifier-family-to-type-pair` | 2.944 us | 129.706 us | 144.155 us | 0.02x |
| `balancing/begin-end-blocks` | 42.870 us | 4,370.244 us | 4,362.733 us | 0.0098x |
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
| `lokad/lexer/string` | 29.883 us | 30.610 us | 34.625 us | 0.98x |
| `lokad/imports/module-imports` | 4.369 us | 4.476 us | 29.914 us | 0.98x |
| `lokad/langserv/url-dashboard` | 5.847 us | 6.360 us | 6.865 us | 0.92x |
| `structural/keyword-family-to-capitalized-identifier` | 7.280 us | 7.975 us | 22.305 us | 0.91x |
| `lokad/style/range-ref` | 0.651 us | 0.738 us | 0.868 us | 0.88x |
| `lokad/lexer/operator-run` | 0.794 us | 0.953 us | 1.434 us | 0.83x |
| `literal-family/type-token-family` | 9.295 us | 11.524 us | 25.813 us | 0.81x |
| `structural/ordered-keyword-window` | 6.928 us | 8.629 us | 22.550 us | 0.80x |
| `lokad/docs/inline-doc-prefix` | 1.161 us | 1.467 us | 2.214 us | 0.79x |
| `structural/ordered-identifier-window` | 7.939 us | 10.691 us | 25.042 us | 0.74x |
| `lokad/style/cell-ref` | 0.603 us | 0.840 us | 1.061 us | 0.72x |
| `fallback/lookahead` | 3.006 us | 4.240 us | 18.025 us | 0.71x |
| `lokad/langserv/url-download` | 8.633 us | 12.282 us | 12.774 us | 0.70x |
| `structural/keyword-to-generic-type` | 2.250 us | 3.464 us | 17.533 us | 0.65x |
| `structural/modifier-family-to-type-window` | 36.553 us | 56.736 us | 72.217 us | 0.64x |
| `structural/method-family-call` | 3.265 us | 5.070 us | 18.747 us | 0.64x |
| `structural/method-family-generic-call` | 2.673 us | 4.486 us | 18.274 us | 0.60x |
| `structural/ordered-keyword-pair` | 2.478 us | 4.168 us | 18.289 us | 0.59x |
| `lokad/langserv/color-short-hex` | 0.285 us | 0.483 us | 0.676 us | 0.59x |
| `literal/identifier-token-casei` | 3.389 us | 5.965 us | 20.430 us | 0.57x |
| `lokad/langserv/identifier-validator` | 2.361 us | 4.247 us | 5.809 us | 0.56x |
| `lokad/style/hex-color` | 0.130 us | 0.235 us | 0.316 us | 0.56x |
| `lokad/lexer/doc-line` | 0.558 us | 1.060 us | 1.866 us | 0.53x |
| `lokad/lexer/identifier` | 4.228 us | 8.104 us | 10.705 us | 0.52x |
| `literal-family/method-token-family` | 2.651 us | 5.155 us | 19.329 us | 0.51x |
| `literal/identifier-token` | 2.259 us | 4.727 us | 17.661 us | 0.48x |
| `literal/call-token` | 1.856 us | 3.988 us | 17.383 us | 0.47x |
| `lokad/langserv/helper-identifier` | 1.243 us | 2.808 us | 3.681 us | 0.44x |
| `lokad/langserv/color-rgb-hex` | 0.365 us | 0.862 us | 1.111 us | 0.42x |
| `lokad/lexer/number` | 1.439 us | 3.858 us | 4.974 us | 0.37x |
| `structural/modifier-family-to-type-pair` | 2.943 us | 10.637 us | 24.885 us | 0.28x |
| `structural/ordered-modifier-pair` | 2.225 us | 8.632 us | 22.388 us | 0.26x |
| `lokad/folding/region-marker` | 5.461 us | 36.323 us | 64.336 us | 0.15x |
| `balancing/begin-end-blocks` | 42.728 us | 471.422 us | 499.640 us | 0.09x |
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
