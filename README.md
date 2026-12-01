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
| `literal/sherlock-zh` | 14.057 us | 18.745 us | 2,196.524 us | 0.75x |
| `literal/sherlock-ru` | 70.452 us | 97.095 us | 5,309.229 us | 0.73x |
| `literal-alternate/sherlock-zh` | 42.779 us | 69.260 us | 2,253.112 us | 0.62x |
| `ruff-noqa/tweaked` | 3,984.758 us | 7,531.691 us | 41,249.300 us | 0.53x |
| `literal/sherlock-casei-en` | 79.213 us | 184.344 us | 659.759 us | 0.43x |
| `literal/sherlock-casei-ru` | 150.448 us | 385.684 us | 5,483.923 us | 0.39x |
| `bounded-repeat/letters-en` | 1,048.242 us | 2,798.143 us | 2,967.015 us | 0.37x |
| `literal/sherlock-en` | 31.422 us | 86.322 us | 504.630 us | 0.36x |
| `bounded-repeat/letters-ru` | 1,944.977 us | 5,776.692 us | 6,675.008 us | 0.34x |
| `dictionary/single` | 8,131.750 us | 25,508.000 us | 25,425.300 us | 0.32x |
| `literal-alternate/sherlock-ru` | 1,407.947 us | 4,777.756 us | 9,972.725 us | 0.29x |
| `literal-alternate/sherlock-en-mixed` | 176.021 us | 598.522 us | 1,038.231 us | 0.29x |
| `bounded-repeat/capitals` | 11,641.800 us | 45,593.800 us | 48,451.900 us | 0.26x |
| `literal-alternate/sherlock-en` | 342.388 us | 1,465.222 us | 2,011.350 us | 0.23x |
| `literal-alternate/sherlock-en-nomatch` | 125.421 us | 638.332 us | 1,087.933 us | 0.20x |
| `aws-keys/quick` | 1,859.780 us | 9,601.222 us | 43,214.750 us | 0.19x |
| `aws-keys/full` | 8,533.033 us | 86,765.900 us | 119,912.100 us | 0.10x |
| `bounded-repeat/context` | 8,621.233 us | 146,736.300 us | 150,689.300 us | 0.06x |
| `ruff-noqa/real` | 3,472.927 us | 69,664.350 us | 84,408.000 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 850.331 us | 23,062.000 us | 28,320.300 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 105.202 us | 11,533.614 us | 12,373.714 us | 0.0091x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.082 us | 0.107 us | 0.144 us | 0.77x |
| `common/date-match` | `IsMatch` | 0.071 us | 0.108 us | 0.137 us | 0.65x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.053 us | 0.083 us | 0.099 us | 0.64x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.048 us | 0.076 us | 0.091 us | 0.63x |
| `industry/mariomka-uri-count` | `Count` | 1,157.986 us | 1,840.000 us | 10,242.600 us | 0.63x |
| `common/ip-match` | `IsMatch` | 0.101 us | 0.171 us | 0.193 us | 0.59x |
| `industry/mariomka-email-count` | `Count` | 272.079 us | 499.672 us | 8,888.400 us | 0.54x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.043 us | 0.081 us | 0.096 us | 0.54x |
| `common/email-match` | `IsMatch` | 0.138 us | 0.271 us | 0.296 us | 0.51x |
| `industry/leipzig-twain-count` | `Count` | 652.707 us | 1,369.333 us | 8,518.800 us | 0.48x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.080 us | 0.169 us | 0.185 us | 0.47x |
| `common/uri-miss` | `IsMatch` | 0.088 us | 0.199 us | 0.218 us | 0.44x |
| `common/match-word` | `Match` | 0.051 us | 0.130 us | 1.160 us | 0.39x |
| `common/uri-match` | `IsMatch` | 0.087 us | 0.227 us | 0.262 us | 0.38x |
| `common/ip-miss` | `IsMatch` | 0.262 us | 0.708 us | 0.724 us | 0.37x |
| `industry/mariomka-ip-count` | `Count` | 3,131.832 us | 8,516.500 us | 17,252.567 us | 0.37x |
| `common/matches-set` | `Count` | 60.096 us | 191.553 us | 193.125 us | 0.31x |
| `common/matches-word` | `Count` | 1.251 us | 4.215 us | 5.969 us | 0.30x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 74.201 us | 254.361 us | 504.459 us | 0.29x |
| `common/replace-words` | `Replace` | 20.781 us | 79.710 us | 80.682 us | 0.26x |
| `common/date-miss` | `IsMatch` | 0.106 us | 0.551 us | 0.596 us | 0.19x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 166.108 us | 957.943 us | 1,231.069 us | 0.17x |
| `common/split-words` | `Split` | 13.461 us | 79.605 us | 81.360 us | 0.17x |
| `common/matches-boundary` | `Count` | 26.800 us | 168.186 us | 169.372 us | 0.16x |
| `common/matches-words` | `Count` | 9.154 us | 68.469 us | 70.227 us | 0.13x |
| `industry/leipzig-name-family-count` | `Count` | 971.404 us | 9,711.850 us | 16,773.200 us | 0.10x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,887.160 us | 19,347.925 us | 19,858.950 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.032 us | 0.603 us | 0.635 us | 0.05x |
| `industry/leipzig-river-window-count` | `Count` | 1,441.269 us | 31,812.700 us | 45,249.700 us | 0.05x |
| `industry/leipzig-symbol-count` | `Count` | 1,016.892 us | 22,606.925 us | 30,276.500 us | 0.04x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.341 us | 0.365 us | 0.04x |
| `common/backtracking` | `IsMatch` | 0.027 us | 0.828 us | 0.869 us | 0.03x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 228.899 us | 8,061.310 us | 8,601.433 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 283.545 us | 11,636.300 us | 12,175.883 us | 0.02x |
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
| `literal-alternate/sherlock-zh` | 43.255 us | 36.136 us | 2,242.573 us | 1.20x |
| `literal/sherlock-casei-en` | 78.823 us | 77.073 us | 454.116 us | 1.02x |
| `literal-alternate/sherlock-en` | 343.272 us | 337.475 us | 793.903 us | 1.02x |
| `literal-alternate/sherlock-en-mixed` | 176.080 us | 178.715 us | 625.842 us | 0.99x |
| `bounded-repeat/letters-ru` | 1,946.136 us | 2,033.392 us | 2,878.550 us | 0.96x |
| `ruff-noqa/tweaked` | 3,968.490 us | 4,517.671 us | 35,773.550 us | 0.88x |
| `bounded-repeat/capitals` | 11,574.686 us | 13,442.600 us | 16,230.600 us | 0.86x |
| `literal/sherlock-ru` | 70.731 us | 88.955 us | 5,193.140 us | 0.80x |
| `literal-alternate/sherlock-casei-en` | 105.263 us | 144.431 us | 623.897 us | 0.73x |
| `literal/sherlock-casei-ru` | 152.654 us | 222.501 us | 5,325.686 us | 0.69x |
| `literal-alternate/sherlock-en-nomatch` | 125.417 us | 200.305 us | 709.490 us | 0.63x |
| `literal-alternate/sherlock-ru` | 1,407.993 us | 2,326.112 us | 7,487.000 us | 0.61x |
| `literal/sherlock-zh` | 14.074 us | 23.845 us | 2,162.909 us | 0.59x |
| `bounded-repeat/letters-en` | 1,048.060 us | 1,826.100 us | 1,957.828 us | 0.57x |
| `aws-keys/quick` | 1,858.298 us | 3,607.405 us | 35,137.350 us | 0.52x |
| `aws-keys/full` | 8,569.478 us | 18,600.800 us | 53,413.000 us | 0.46x |
| `literal-alternate/sherlock-casei-ru` | 855.025 us | 1,942.703 us | 7,267.475 us | 0.44x |
| `literal/sherlock-en` | 31.235 us | 75.483 us | 448.652 us | 0.41x |
| `dictionary/single` | 8,126.770 us | 45,471.250 us | 45,172.650 us | 0.18x |
| `ruff-noqa/real` | 3,479.345 us | 20,343.700 us | 33,715.700 us | 0.17x |
| `bounded-repeat/context` | 8,636.833 us | 68,765.700 us | 72,030.950 us | 0.13x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `common/ip-match` | `IsMatch` | 0.098 us | 0.047 us | 0.068 us | 2.07x |
| `common/date-match` | `IsMatch` | 0.071 us | 0.043 us | 0.072 us | 1.66x |
| `common/ip-miss` | `IsMatch` | 0.253 us | 0.177 us | 0.200 us | 1.43x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.046 us | 0.032 us | 0.050 us | 1.42x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.077 us | 0.055 us | 0.077 us | 1.38x |
| `common/uri-miss` | `IsMatch` | 0.088 us | 0.065 us | 0.084 us | 1.36x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.045 us | 0.035 us | 0.052 us | 1.29x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 74.388 us | 58.951 us | 276.596 us | 1.26x |
| `common/replace-words` | `Replace` | 20.676 us | 17.453 us | 18.697 us | 1.18x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.038 us | 0.032 us | 0.048 us | 1.17x |
| `industry/mariomka-uri-count` | `Count` | 1,165.342 us | 1,086.000 us | 8,346.850 us | 1.07x |
| `common/match-word` | `Match` | 0.051 us | 0.047 us | 0.945 us | 1.07x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.050 us | 0.049 us | 0.085 us | 1.03x |
| `common/uri-match` | `IsMatch` | 0.089 us | 0.088 us | 0.119 us | 1.01x |
| `industry/leipzig-river-window-count` | `Count` | 1,445.158 us | 1,564.020 us | 10,115.200 us | 0.92x |
| `industry/mariomka-ip-count` | `Count` | 3,133.254 us | 3,426.045 us | 10,931.000 us | 0.91x |
| `common/email-match` | `IsMatch` | 0.072 us | 0.079 us | 0.106 us | 0.91x |
| `common/matches-words` | `Count` | 9.169 us | 10.802 us | 13.863 us | 0.85x |
| `industry/leipzig-symbol-count` | `Count` | 1,023.489 us | 1,240.505 us | 7,194.740 us | 0.83x |
| `common/split-words` | `Split` | 13.436 us | 20.320 us | 22.411 us | 0.66x |
| `common/backtracking` | `IsMatch` | 0.027 us | 0.044 us | 0.075 us | 0.61x |
| `industry/mariomka-email-count` | `Count` | 272.651 us | 464.964 us | 7,610.875 us | 0.59x |
| `common/matches-set` | `Count` | 61.065 us | 105.953 us | 106.479 us | 0.58x |
| `common/date-miss` | `IsMatch` | 0.106 us | 0.196 us | 0.232 us | 0.54x |
| `common/matches-word` | `Count` | 1.242 us | 2.322 us | 3.426 us | 0.53x |
| `industry/leipzig-twain-count` | `Count` | 656.684 us | 1,333.740 us | 7,608.710 us | 0.49x |
| `common/one-node-backtracking` | `IsMatch` | 0.033 us | 0.088 us | 0.127 us | 0.38x |
| `industry/leipzig-name-family-count` | `Count` | 967.244 us | 3,010.496 us | 8,177.575 us | 0.32x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 163.127 us | 593.256 us | 855.538 us | 0.27x |
| `common/matches-boundary` | `Count` | 26.685 us | 104.331 us | 106.502 us | 0.26x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,886.605 us | 8,807.089 us | 9,310.950 us | 0.21x |
| `common/email-miss` | `IsMatch` | 0.015 us | 0.088 us | 0.117 us | 0.17x |
| `industry/rust-sherlock-ing-count` | `Count` | 284.036 us | 4,719.331 us | 5,169.336 us | 0.06x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 229.301 us | 3,935.935 us | 4,331.489 us | 0.06x |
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
| `lokad/imports/module-imports` | 5.796 us | 6.261 us | 32.235 us | 0.93x |
| `fallback/lookahead` | 5.219 us | 6.020 us | 20.253 us | 0.87x |
| `lokad/lexer/identifier` | 8.776 us | 13.613 us | 16.617 us | 0.64x |
| `structural/ordered-keyword-window` | 11.391 us | 17.670 us | 31.935 us | 0.64x |
| `lokad/langserv/identifier-validator` | 4.673 us | 7.434 us | 9.003 us | 0.63x |
| `structural/method-family-generic-call` | 4.109 us | 6.599 us | 21.825 us | 0.62x |
| `lokad/langserv/color-short-hex` | 0.510 us | 0.820 us | 0.996 us | 0.62x |
| `structural/method-family-call` | 4.935 us | 8.248 us | 22.667 us | 0.60x |
| `structural/ordered-modifier-pair` | 10.110 us | 17.507 us | 32.097 us | 0.58x |
| `lokad/lexer/doc-line` | 1.060 us | 1.891 us | 2.620 us | 0.56x |
| `structural/keyword-to-generic-type` | 2.262 us | 4.075 us | 18.851 us | 0.56x |
| `literal/identifier-token` | 2.245 us | 4.326 us | 18.471 us | 0.52x |
| `lokad/docs/inline-doc-prefix` | 1.936 us | 3.760 us | 4.187 us | 0.51x |
| `lokad/langserv/helper-identifier` | 2.353 us | 4.758 us | 5.642 us | 0.49x |
| `lokad/lexer/operator-run` | 1.103 us | 2.312 us | 2.752 us | 0.48x |
| `structural/ordered-keyword-pair` | 2.471 us | 5.240 us | 19.697 us | 0.47x |
| `lokad/style/cell-ref` | 0.824 us | 1.871 us | 2.083 us | 0.44x |
| `literal/call-token` | 1.845 us | 4.284 us | 18.476 us | 0.43x |
| `lokad/style/hex-color` | 0.223 us | 0.524 us | 0.603 us | 0.43x |
| `lokad/style/range-ref` | 0.766 us | 1.816 us | 1.978 us | 0.42x |
| `lokad/lexer/string` | 31.335 us | 80.494 us | 84.825 us | 0.39x |
| `literal-family/type-token-family` | 9.105 us | 23.415 us | 38.924 us | 0.39x |
| `lokad/langserv/color-rgb-hex` | 0.640 us | 1.804 us | 2.045 us | 0.35x |
| `lokad/langserv/url-dashboard` | 8.241 us | 23.429 us | 23.848 us | 0.35x |
| `structural/ordered-identifier-window` | 8.303 us | 29.018 us | 44.004 us | 0.29x |
| `literal-family/method-token-family` | 2.612 us | 9.371 us | 23.055 us | 0.28x |
| `lokad/lexer/number` | 2.938 us | 10.897 us | 11.732 us | 0.27x |
| `literal/identifier-token-casei` | 3.891 us | 15.696 us | 29.427 us | 0.25x |
| `structural/modifier-family-to-type-window` | 59.017 us | 253.105 us | 269.561 us | 0.23x |
| `lokad/langserv/url-download` | 10.461 us | 51.938 us | 52.041 us | 0.20x |
| `lokad/folding/region-marker` | 5.396 us | 35.576 us | 64.452 us | 0.15x |
| `structural/keyword-family-to-capitalized-identifier` | 8.777 us | 215.986 us | 234.082 us | 0.04x |
| `structural/modifier-family-to-type-pair` | 2.926 us | 134.053 us | 150.063 us | 0.02x |
| `balancing/begin-end-blocks` | 45.978 us | 4,088.426 us | 4,082.647 us | 0.01x |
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
| `structural/ordered-keyword-window` | 11.356 us | 8.491 us | 22.506 us | 1.34x |
| `lokad/docs/inline-doc-prefix` | 1.928 us | 1.449 us | 2.189 us | 1.33x |
| `lokad/imports/module-imports` | 5.763 us | 4.378 us | 29.694 us | 1.32x |
| `lokad/langserv/url-dashboard` | 8.274 us | 6.316 us | 6.795 us | 1.31x |
| `fallback/lookahead` | 5.166 us | 4.188 us | 17.895 us | 1.23x |
| `lokad/lexer/operator-run` | 1.074 us | 0.911 us | 1.389 us | 1.18x |
| `structural/ordered-modifier-pair` | 10.086 us | 8.659 us | 23.062 us | 1.16x |
| `structural/keyword-family-to-capitalized-identifier` | 8.783 us | 7.782 us | 22.306 us | 1.13x |
| `lokad/lexer/identifier` | 8.887 us | 7.944 us | 10.738 us | 1.12x |
| `lokad/langserv/identifier-validator` | 4.698 us | 4.305 us | 5.782 us | 1.09x |
| `structural/modifier-family-to-type-window` | 59.522 us | 55.069 us | 71.166 us | 1.08x |
| `lokad/style/range-ref` | 0.773 us | 0.733 us | 0.864 us | 1.05x |
| `lokad/lexer/string` | 31.700 us | 30.260 us | 33.118 us | 1.05x |
| `lokad/style/cell-ref` | 0.830 us | 0.834 us | 1.044 us | 1.00x |
| `lokad/langserv/color-short-hex` | 0.475 us | 0.478 us | 0.667 us | 0.99x |
| `structural/method-family-call` | 4.976 us | 5.017 us | 18.963 us | 0.99x |
| `lokad/lexer/doc-line` | 1.056 us | 1.070 us | 1.855 us | 0.99x |
| `structural/method-family-generic-call` | 4.178 us | 4.587 us | 18.932 us | 0.91x |
| `lokad/style/hex-color` | 0.205 us | 0.236 us | 0.314 us | 0.87x |
| `lokad/langserv/url-download` | 10.465 us | 12.068 us | 12.777 us | 0.87x |
| `lokad/langserv/helper-identifier` | 2.342 us | 2.744 us | 3.623 us | 0.85x |
| `literal-family/type-token-family` | 9.086 us | 11.293 us | 26.163 us | 0.80x |
| `lokad/lexer/number` | 2.975 us | 3.781 us | 4.866 us | 0.79x |
| `structural/ordered-identifier-window` | 8.348 us | 10.715 us | 25.841 us | 0.78x |
| `lokad/langserv/color-rgb-hex` | 0.607 us | 0.849 us | 1.105 us | 0.71x |
| `literal/identifier-token-casei` | 3.919 us | 5.875 us | 20.501 us | 0.67x |
| `structural/keyword-to-generic-type` | 2.253 us | 3.426 us | 17.448 us | 0.66x |
| `structural/ordered-keyword-pair` | 2.476 us | 4.079 us | 17.864 us | 0.61x |
| `literal/identifier-token` | 2.245 us | 4.265 us | 18.029 us | 0.53x |
| `literal-family/method-token-family` | 2.622 us | 5.088 us | 18.964 us | 0.52x |
| `literal/call-token` | 1.850 us | 3.953 us | 17.404 us | 0.47x |
| `structural/modifier-family-to-type-pair` | 2.915 us | 10.642 us | 25.377 us | 0.27x |
| `lokad/folding/region-marker` | 5.371 us | 34.971 us | 63.354 us | 0.15x |
| `balancing/begin-end-blocks` | 46.551 us | 466.266 us | 496.005 us | 0.10x |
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
