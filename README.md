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

See the [release notes](CHANGELOG.md) for published versions and 0.5.0 upgrades.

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
| `literal/sherlock-zh` | 14.229 us | 18.746 us | 2,184.463 us | 0.76x |
| `literal/sherlock-ru` | 68.275 us | 98.283 us | 5,322.986 us | 0.69x |
| `literal-alternate/sherlock-zh` | 43.433 us | 69.081 us | 2,199.079 us | 0.63x |
| `ruff-noqa/tweaked` | 4,115.820 us | 7,613.836 us | 41,559.600 us | 0.54x |
| `literal/sherlock-casei-en` | 78.801 us | 184.886 us | 705.627 us | 0.43x |
| `literal/sherlock-casei-ru` | 150.102 us | 362.871 us | 5,555.371 us | 0.41x |
| `bounded-repeat/letters-en` | 1,060.167 us | 2,788.246 us | 2,962.996 us | 0.38x |
| `literal/sherlock-en` | 31.516 us | 88.649 us | 506.232 us | 0.36x |
| `bounded-repeat/letters-ru` | 1,990.326 us | 5,787.346 us | 6,703.883 us | 0.34x |
| `dictionary/single` | 8,307.700 us | 26,494.467 us | 26,551.100 us | 0.31x |
| `literal-alternate/sherlock-ru` | 1,406.470 us | 4,718.900 us | 9,926.200 us | 0.30x |
| `literal-alternate/sherlock-en-mixed` | 174.221 us | 597.437 us | 1,240.343 us | 0.29x |
| `bounded-repeat/capitals` | 11,651.071 us | 45,887.900 us | 52,846.750 us | 0.25x |
| `literal-alternate/sherlock-en` | 350.153 us | 1,491.614 us | 2,045.110 us | 0.23x |
| `aws-keys/quick` | 1,842.360 us | 9,281.425 us | 47,377.950 us | 0.20x |
| `literal-alternate/sherlock-en-nomatch` | 127.502 us | 661.616 us | 1,142.902 us | 0.19x |
| `aws-keys/full` | 8,439.433 us | 86,271.100 us | 120,569.300 us | 0.10x |
| `bounded-repeat/context` | 8,675.789 us | 147,335.900 us | 151,185.800 us | 0.06x |
| `ruff-noqa/real` | 3,433.982 us | 69,782.600 us | 99,114.900 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 860.264 us | 23,376.825 us | 28,647.500 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 103.875 us | 11,503.400 us | 12,437.643 us | 0.009x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.081 us | 0.109 us | 0.146 us | 0.75x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.049 us | 0.075 us | 0.090 us | 0.65x |
| `common/date-match` | `IsMatch` | 0.070 us | 0.108 us | 0.138 us | 0.65x |
| `industry/mariomka-uri-count` | `Count` | 1,175.305 us | 1,867.624 us | 10,461.625 us | 0.63x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.052 us | 0.084 us | 0.101 us | 0.62x |
| `common/ip-match` | `IsMatch` | 0.101 us | 0.179 us | 0.200 us | 0.56x |
| `industry/mariomka-email-count` | `Count` | 269.984 us | 493.636 us | 8,835.275 us | 0.55x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.044 us | 0.081 us | 0.096 us | 0.54x |
| `common/email-match` | `IsMatch` | 0.141 us | 0.266 us | 0.293 us | 0.53x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.080 us | 0.167 us | 0.184 us | 0.48x |
| `industry/leipzig-twain-count` | `Count` | 652.020 us | 1,367.489 us | 8,541.460 us | 0.48x |
| `common/uri-miss` | `IsMatch` | 0.087 us | 0.183 us | 0.202 us | 0.48x |
| `common/match-word` | `Match` | 0.050 us | 0.127 us | 1.176 us | 0.40x |
| `common/ip-miss` | `IsMatch` | 0.277 us | 0.720 us | 0.744 us | 0.39x |
| `industry/mariomka-ip-count` | `Count` | 3,105.724 us | 8,285.240 us | 27,702.167 us | 0.37x |
| `common/uri-match` | `IsMatch` | 0.087 us | 0.239 us | 0.273 us | 0.36x |
| `common/matches-set` | `Count` | 59.916 us | 194.624 us | 196.838 us | 0.31x |
| `common/matches-word` | `Count` | 1.230 us | 4.253 us | 5.971 us | 0.29x |
| `common/replace-words` | `Replace` | 19.960 us | 76.344 us | 77.762 us | 0.26x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 61.430 us | 256.355 us | 505.551 us | 0.24x |
| `common/matches-boundary` | `Count` | 31.226 us | 165.313 us | 166.579 us | 0.19x |
| `common/date-miss` | `IsMatch` | 0.106 us | 0.563 us | 0.599 us | 0.19x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 167.970 us | 978.391 us | 1,279.177 us | 0.17x |
| `common/split-words` | `Split` | 13.010 us | 77.653 us | 79.278 us | 0.17x |
| `common/matches-words` | `Count` | 9.072 us | 68.658 us | 70.387 us | 0.13x |
| `industry/leipzig-name-family-count` | `Count` | 1,007.675 us | 9,782.575 us | 16,910.300 us | 0.10x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,946.585 us | 19,773.500 us | 20,318.025 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.031 us | 0.611 us | 0.642 us | 0.05x |
| `industry/leipzig-river-window-count` | `Count` | 1,442.913 us | 31,717.000 us | 39,119.300 us | 0.05x |
| `industry/leipzig-symbol-count` | `Count` | 999.107 us | 22,343.550 us | 30,147.050 us | 0.04x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.349 us | 0.369 us | 0.04x |
| `common/backtracking` | `IsMatch` | 0.028 us | 0.830 us | 0.869 us | 0.03x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 250.416 us | 8,536.000 us | 8,916.756 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 284.024 us | 12,168.957 us | 12,716.100 us | 0.02x |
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
| `literal-alternate/sherlock-zh` | 43.751 us | 36.012 us | 2,173.686 us | 1.21x |
| `literal-alternate/sherlock-en-mixed` | 175.020 us | 176.480 us | 678.937 us | 0.99x |
| `literal/sherlock-casei-en` | 78.861 us | 79.876 us | 457.729 us | 0.99x |
| `bounded-repeat/letters-ru` | 1,999.216 us | 2,048.266 us | 2,907.885 us | 0.98x |
| `literal-alternate/sherlock-en` | 348.795 us | 366.190 us | 888.084 us | 0.95x |
| `ruff-noqa/tweaked` | 4,050.250 us | 4,611.659 us | 36,445.150 us | 0.88x |
| `bounded-repeat/capitals` | 11,617.386 us | 13,484.167 us | 20,745.800 us | 0.86x |
| `literal/sherlock-casei-ru` | 153.379 us | 196.037 us | 5,350.200 us | 0.78x |
| `literal/sherlock-ru` | 68.414 us | 89.265 us | 5,280.993 us | 0.77x |
| `literal-alternate/sherlock-casei-en` | 103.791 us | 149.057 us | 769.045 us | 0.70x |
| `literal-alternate/sherlock-en-nomatch` | 127.931 us | 204.497 us | 601.542 us | 0.63x |
| `literal-alternate/sherlock-ru` | 1,410.109 us | 2,347.016 us | 7,434.725 us | 0.60x |
| `literal/sherlock-zh` | 14.201 us | 23.850 us | 2,225.729 us | 0.60x |
| `bounded-repeat/letters-en` | 1,059.369 us | 1,814.281 us | 1,944.015 us | 0.58x |
| `aws-keys/quick` | 1,856.032 us | 3,588.810 us | 39,244.700 us | 0.52x |
| `aws-keys/full` | 8,449.189 us | 18,392.020 us | 54,781.133 us | 0.46x |
| `literal-alternate/sherlock-casei-ru` | 862.513 us | 1,970.692 us | 7,140.050 us | 0.44x |
| `literal/sherlock-en` | 31.366 us | 77.177 us | 468.764 us | 0.41x |
| `dictionary/single` | 8,295.740 us | 45,798.050 us | 45,915.650 us | 0.18x |
| `ruff-noqa/real` | 3,438.032 us | 20,889.125 us | 52,538.467 us | 0.16x |
| `bounded-repeat/context` | 8,691.611 us | 68,763.850 us | 71,962.600 us | 0.13x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `common/ip-match` | `IsMatch` | 0.096 us | 0.047 us | 0.068 us | 2.04x |
| `common/date-match` | `IsMatch` | 0.070 us | 0.044 us | 0.073 us | 1.61x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.047 us | 0.032 us | 0.049 us | 1.47x |
| `common/ip-miss` | `IsMatch` | 0.263 us | 0.179 us | 0.202 us | 1.47x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.079 us | 0.055 us | 0.077 us | 1.44x |
| `common/uri-miss` | `IsMatch` | 0.087 us | 0.068 us | 0.087 us | 1.28x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.044 us | 0.035 us | 0.052 us | 1.24x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.038 us | 0.032 us | 0.049 us | 1.20x |
| `common/replace-words` | `Replace` | 19.915 us | 17.656 us | 20.904 us | 1.13x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.052 us | 0.048 us | 0.086 us | 1.08x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 62.070 us | 57.844 us | 268.779 us | 1.07x |
| `industry/mariomka-uri-count` | `Count` | 1,173.694 us | 1,111.110 us | 8,436.450 us | 1.06x |
| `common/match-word` | `Match` | 0.050 us | 0.051 us | 0.950 us | 0.99x |
| `industry/leipzig-river-window-count` | `Count` | 1,445.225 us | 1,512.100 us | 8,031.560 us | 0.96x |
| `common/uri-match` | `IsMatch` | 0.084 us | 0.089 us | 0.121 us | 0.95x |
| `industry/mariomka-ip-count` | `Count` | 3,119.252 us | 3,434.182 us | 11,037.600 us | 0.91x |
| `common/email-match` | `IsMatch` | 0.072 us | 0.084 us | 0.110 us | 0.86x |
| `common/matches-words` | `Count` | 9.091 us | 10.724 us | 13.907 us | 0.85x |
| `industry/leipzig-symbol-count` | `Count` | 1,003.747 us | 1,233.053 us | 6,915.725 us | 0.81x |
| `common/split-words` | `Split` | 13.038 us | 20.029 us | 22.070 us | 0.65x |
| `common/backtracking` | `IsMatch` | 0.027 us | 0.044 us | 0.074 us | 0.62x |
| `industry/mariomka-email-count` | `Count` | 270.128 us | 459.653 us | 7,645.100 us | 0.59x |
| `common/matches-set` | `Count` | 60.349 us | 105.396 us | 107.172 us | 0.57x |
| `common/date-miss` | `IsMatch` | 0.107 us | 0.197 us | 0.235 us | 0.54x |
| `common/matches-word` | `Count` | 1.233 us | 2.335 us | 3.455 us | 0.53x |
| `industry/leipzig-twain-count` | `Count` | 655.617 us | 1,334.102 us | 7,595.833 us | 0.49x |
| `common/one-node-backtracking` | `IsMatch` | 0.031 us | 0.088 us | 0.126 us | 0.36x |
| `industry/leipzig-name-family-count` | `Count` | 1,011.200 us | 3,006.562 us | 8,201.900 us | 0.34x |
| `common/matches-boundary` | `Count` | 31.268 us | 104.257 us | 105.920 us | 0.30x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 168.418 us | 602.006 us | 868.701 us | 0.28x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,946.946 us | 8,807.444 us | 9,430.538 us | 0.22x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.089 us | 0.116 us | 0.17x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 249.305 us | 3,927.960 us | 4,328.967 us | 0.06x |
| `industry/rust-sherlock-ing-count` | `Count` | 284.957 us | 4,782.125 us | 5,203.954 us | 0.06x |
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
| `lokad/imports/module-imports` | 5.848 us | 6.279 us | 32.391 us | 0.93x |
| `fallback/lookahead` | 5.159 us | 5.955 us | 20.071 us | 0.87x |
| `structural/method-family-generic-call` | 4.128 us | 6.377 us | 21.256 us | 0.65x |
| `structural/ordered-keyword-window` | 11.377 us | 17.706 us | 32.137 us | 0.64x |
| `lokad/langserv/identifier-validator` | 4.705 us | 7.376 us | 9.040 us | 0.64x |
| `lokad/langserv/color-short-hex` | 0.517 us | 0.818 us | 0.988 us | 0.63x |
| `structural/method-family-call` | 4.957 us | 7.891 us | 22.267 us | 0.63x |
| `structural/ordered-modifier-pair` | 10.849 us | 17.541 us | 31.501 us | 0.62x |
| `lokad/lexer/identifier` | 8.405 us | 13.650 us | 16.737 us | 0.62x |
| `lokad/lexer/doc-line` | 1.061 us | 1.887 us | 2.620 us | 0.56x |
| `lokad/docs/inline-doc-prefix` | 1.918 us | 3.440 us | 4.196 us | 0.56x |
| `structural/keyword-to-generic-type` | 2.285 us | 4.104 us | 19.546 us | 0.56x |
| `literal/identifier-token` | 2.328 us | 4.415 us | 18.338 us | 0.53x |
| `lokad/langserv/helper-identifier` | 2.327 us | 4.747 us | 5.640 us | 0.49x |
| `lokad/lexer/operator-run` | 1.127 us | 2.343 us | 2.769 us | 0.48x |
| `structural/ordered-keyword-pair` | 2.509 us | 5.339 us | 20.129 us | 0.47x |
| `lokad/style/cell-ref` | 0.835 us | 1.853 us | 2.088 us | 0.45x |
| `lokad/style/hex-color` | 0.220 us | 0.506 us | 0.595 us | 0.44x |
| `literal/call-token` | 1.814 us | 4.276 us | 18.089 us | 0.42x |
| `lokad/style/range-ref` | 0.766 us | 1.814 us | 1.995 us | 0.42x |
| `literal-family/type-token-family` | 9.214 us | 23.869 us | 39.508 us | 0.39x |
| `lokad/lexer/string` | 31.196 us | 85.117 us | 88.232 us | 0.37x |
| `lokad/langserv/color-rgb-hex` | 0.647 us | 1.803 us | 2.053 us | 0.36x |
| `lokad/langserv/url-dashboard` | 8.144 us | 23.473 us | 24.052 us | 0.35x |
| `lokad/lexer/number` | 3.057 us | 10.655 us | 11.754 us | 0.29x |
| `literal-family/method-token-family` | 2.615 us | 9.215 us | 23.277 us | 0.28x |
| `structural/ordered-identifier-window` | 8.131 us | 28.710 us | 43.740 us | 0.28x |
| `literal/identifier-token-casei` | 3.897 us | 15.117 us | 29.203 us | 0.26x |
| `structural/modifier-family-to-type-window` | 56.237 us | 251.686 us | 269.776 us | 0.22x |
| `lokad/langserv/url-download` | 10.551 us | 51.722 us | 52.425 us | 0.20x |
| `lokad/folding/region-marker` | 5.436 us | 35.443 us | 63.209 us | 0.15x |
| `structural/keyword-family-to-capitalized-identifier` | 8.787 us | 216.224 us | 233.879 us | 0.04x |
| `structural/modifier-family-to-type-pair` | 2.892 us | 129.240 us | 144.902 us | 0.02x |
| `balancing/begin-end-blocks` | 46.109 us | 4,308.856 us | 4,343.939 us | 0.01x |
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
| `lokad/docs/inline-doc-prefix` | 1.917 us | 1.428 us | 2.168 us | 1.34x |
| `structural/ordered-keyword-window` | 11.350 us | 8.518 us | 22.576 us | 1.33x |
| `lokad/imports/module-imports` | 5.865 us | 4.404 us | 29.841 us | 1.33x |
| `lokad/langserv/url-dashboard` | 8.230 us | 6.285 us | 6.878 us | 1.31x |
| `structural/ordered-modifier-pair` | 10.846 us | 8.551 us | 22.499 us | 1.27x |
| `fallback/lookahead` | 5.154 us | 4.148 us | 17.885 us | 1.24x |
| `lokad/lexer/operator-run` | 1.092 us | 0.932 us | 1.400 us | 1.17x |
| `structural/keyword-family-to-capitalized-identifier` | 8.762 us | 7.777 us | 22.613 us | 1.13x |
| `lokad/langserv/identifier-validator` | 4.743 us | 4.273 us | 5.825 us | 1.11x |
| `lokad/lexer/identifier` | 8.458 us | 8.045 us | 10.685 us | 1.05x |
| `lokad/style/range-ref` | 0.761 us | 0.727 us | 0.870 us | 1.05x |
| `lokad/lexer/string` | 31.505 us | 30.135 us | 33.299 us | 1.05x |
| `lokad/langserv/color-short-hex` | 0.478 us | 0.469 us | 0.669 us | 1.02x |
| `structural/modifier-family-to-type-window` | 56.038 us | 55.196 us | 71.851 us | 1.02x |
| `lokad/style/cell-ref` | 0.831 us | 0.829 us | 1.049 us | 1.00x |
| `lokad/lexer/doc-line` | 1.059 us | 1.057 us | 1.853 us | 1.00x |
| `structural/method-family-call` | 4.963 us | 5.031 us | 18.948 us | 0.99x |
| `structural/method-family-generic-call` | 4.130 us | 4.552 us | 18.401 us | 0.91x |
| `lokad/style/hex-color` | 0.201 us | 0.228 us | 0.311 us | 0.88x |
| `lokad/langserv/url-download` | 10.518 us | 12.160 us | 12.758 us | 0.86x |
| `lokad/langserv/helper-identifier` | 2.332 us | 2.714 us | 3.659 us | 0.86x |
| `literal-family/type-token-family` | 9.228 us | 11.533 us | 26.244 us | 0.80x |
| `lokad/lexer/number` | 3.013 us | 3.818 us | 4.930 us | 0.79x |
| `structural/ordered-identifier-window` | 8.139 us | 10.523 us | 25.370 us | 0.77x |
| `lokad/langserv/color-rgb-hex` | 0.604 us | 0.829 us | 1.097 us | 0.73x |
| `literal/identifier-token-casei` | 3.910 us | 5.533 us | 20.057 us | 0.71x |
| `structural/keyword-to-generic-type` | 2.274 us | 3.450 us | 18.272 us | 0.66x |
| `structural/ordered-keyword-pair` | 2.516 us | 4.115 us | 18.198 us | 0.61x |
| `literal-family/method-token-family` | 2.623 us | 5.260 us | 19.109 us | 0.50x |
| `literal/identifier-token` | 2.306 us | 4.713 us | 18.037 us | 0.49x |
| `literal/call-token` | 1.829 us | 3.905 us | 17.347 us | 0.47x |
| `structural/modifier-family-to-type-pair` | 2.884 us | 10.598 us | 25.185 us | 0.27x |
| `lokad/folding/region-marker` | 5.452 us | 35.739 us | 62.914 us | 0.15x |
| `balancing/begin-end-blocks` | 46.481 us | 466.191 us | 496.144 us | 0.10x |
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
