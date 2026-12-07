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
| `literal/sherlock-zh` | 14.294 us | 19.204 us | 2,178.806 us | 0.74x |
| `literal/sherlock-ru` | 67.877 us | 99.707 us | 5,334.957 us | 0.68x |
| `literal-alternate/sherlock-zh` | 43.337 us | 69.226 us | 2,234.838 us | 0.63x |
| `ruff-noqa/tweaked` | 3,996.774 us | 7,769.509 us | 45,800.500 us | 0.51x |
| `literal/sherlock-casei-ru` | 153.382 us | 365.141 us | 5,524.454 us | 0.42x |
| `literal/sherlock-casei-en` | 80.967 us | 203.297 us | 680.482 us | 0.40x |
| `bounded-repeat/letters-en` | 1,113.160 us | 2,838.319 us | 3,000.284 us | 0.39x |
| `literal/sherlock-en` | 31.405 us | 86.262 us | 480.552 us | 0.36x |
| `bounded-repeat/letters-ru` | 1,937.913 us | 5,845.254 us | 6,725.825 us | 0.33x |
| `literal-alternate/sherlock-ru` | 1,413.967 us | 4,721.256 us | 9,957.525 us | 0.30x |
| `dictionary/single` | 7,655.080 us | 26,487.367 us | 26,526.300 us | 0.29x |
| `literal-alternate/sherlock-en-mixed` | 166.307 us | 619.132 us | 1,066.662 us | 0.27x |
| `bounded-repeat/capitals` | 11,675.529 us | 46,736.400 us | 50,394.150 us | 0.25x |
| `literal-alternate/sherlock-en` | 369.081 us | 1,504.714 us | 2,056.795 us | 0.25x |
| `aws-keys/quick` | 1,939.113 us | 9,447.800 us | 46,559.700 us | 0.21x |
| `literal-alternate/sherlock-en-nomatch` | 128.581 us | 650.586 us | 1,102.762 us | 0.20x |
| `aws-keys/full` | 8,830.133 us | 86,513.100 us | 120,182.100 us | 0.10x |
| `bounded-repeat/context` | 8,629.000 us | 148,254.400 us | 153,159.000 us | 0.06x |
| `ruff-noqa/real` | 3,498.855 us | 71,144.100 us | 86,760.700 us | 0.05x |
| `literal-alternate/sherlock-casei-ru` | 877.583 us | 22,965.475 us | 28,229.400 us | 0.04x |
| `literal-alternate/sherlock-casei-en` | 108.308 us | 11,133.043 us | 12,045.900 us | 0.0097x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex elapsed | .NET predecoded elapsed | .NET + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.087 us | 0.111 us | 0.148 us | 0.79x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.051 us | 0.078 us | 0.091 us | 0.65x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.053 us | 0.084 us | 0.101 us | 0.64x |
| `industry/mariomka-uri-count` | `Count` | 1,194.159 us | 1,912.707 us | 10,157.475 us | 0.62x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.049 us | 0.083 us | 0.099 us | 0.59x |
| `industry/mariomka-email-count` | `Count` | 273.136 us | 495.931 us | 8,939.825 us | 0.55x |
| `common/email-match` | `IsMatch` | 0.148 us | 0.271 us | 0.302 us | 0.54x |
| `common/ip-match` | `IsMatch` | 0.091 us | 0.180 us | 0.203 us | 0.51x |
| `industry/leipzig-twain-count` | `Count` | 655.796 us | 1,374.026 us | 8,783.567 us | 0.48x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.081 us | 0.171 us | 0.185 us | 0.48x |
| `common/match-word` | `Match` | 0.058 us | 0.128 us | 1.191 us | 0.45x |
| `common/date-match` | `IsMatch` | 0.049 us | 0.109 us | 0.138 us | 0.45x |
| `common/uri-miss` | `IsMatch` | 0.077 us | 0.188 us | 0.207 us | 0.41x |
| `industry/mariomka-ip-count` | `Count` | 3,152.292 us | 8,290.310 us | 30,309.100 us | 0.38x |
| `common/ip-miss` | `IsMatch` | 0.231 us | 0.720 us | 0.739 us | 0.32x |
| `common/uri-match` | `IsMatch` | 0.076 us | 0.237 us | 0.275 us | 0.32x |
| `common/matches-set` | `Count` | 61.360 us | 196.557 us | 197.904 us | 0.31x |
| `common/matches-word` | `Count` | 1.259 us | 4.221 us | 5.965 us | 0.30x |
| `common/replace-words` | `Replace` | 21.238 us | 78.373 us | 78.620 us | 0.27x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 62.096 us | 261.582 us | 528.913 us | 0.24x |
| `common/matches-boundary` | `Count` | 29.863 us | 164.039 us | 166.048 us | 0.18x |
| `common/split-words` | `Split` | 13.644 us | 78.158 us | 79.351 us | 0.17x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 166.989 us | 973.994 us | 1,273.025 us | 0.17x |
| `common/date-miss` | `IsMatch` | 0.090 us | 0.569 us | 0.600 us | 0.16x |
| `common/matches-words` | `Count` | 9.209 us | 71.395 us | 72.331 us | 0.13x |
| `industry/leipzig-name-family-count` | `Count` | 1,019.923 us | 9,887.663 us | 17,020.400 us | 0.10x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,941.236 us | 19,629.825 us | 20,228.350 us | 0.10x |
| `common/one-node-backtracking` | `IsMatch` | 0.030 us | 0.611 us | 0.639 us | 0.05x |
| `common/email-miss` | `IsMatch` | 0.016 us | 0.350 us | 0.374 us | 0.05x |
| `industry/leipzig-river-window-count` | `Count` | 1,466.490 us | 32,061.533 us | 39,721.450 us | 0.05x |
| `industry/leipzig-symbol-count` | `Count` | 1,028.036 us | 22,726.475 us | 30,570.400 us | 0.05x |
| `common/backtracking` | `IsMatch` | 0.028 us | 0.836 us | 0.876 us | 0.03x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 240.396 us | 8,332.370 us | 8,772.667 us | 0.03x |
| `industry/rust-sherlock-ing-count` | `Count` | 279.366 us | 11,804.757 us | 12,298.250 us | 0.02x |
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
| `literal-alternate/sherlock-zh` | 43.328 us | 36.010 us | 2,156.183 us | 1.20x |
| `literal/sherlock-casei-en` | 80.793 us | 78.861 us | 471.010 us | 1.02x |
| `literal-alternate/sherlock-en` | 368.620 us | 369.386 us | 812.897 us | 1.00x |
| `bounded-repeat/letters-ru` | 1,937.385 us | 2,052.922 us | 2,898.854 us | 0.94x |
| `literal-alternate/sherlock-en-mixed` | 166.045 us | 182.779 us | 606.566 us | 0.91x |
| `ruff-noqa/tweaked` | 4,037.416 us | 4,624.153 us | 41,365.200 us | 0.87x |
| `bounded-repeat/capitals` | 11,733.014 us | 13,621.417 us | 16,627.125 us | 0.86x |
| `literal/sherlock-casei-ru` | 155.057 us | 196.049 us | 5,415.407 us | 0.79x |
| `literal-alternate/sherlock-casei-en` | 108.960 us | 146.306 us | 740.384 us | 0.74x |
| `literal/sherlock-ru` | 67.958 us | 91.321 us | 5,275.660 us | 0.74x |
| `literal-alternate/sherlock-en-nomatch` | 128.236 us | 208.877 us | 608.024 us | 0.61x |
| `bounded-repeat/letters-en` | 1,112.199 us | 1,846.724 us | 1,974.047 us | 0.60x |
| `literal-alternate/sherlock-ru` | 1,413.789 us | 2,361.719 us | 7,446.425 us | 0.60x |
| `literal/sherlock-zh` | 14.310 us | 24.132 us | 2,187.018 us | 0.59x |
| `aws-keys/quick` | 1,952.623 us | 3,628.667 us | 37,989.100 us | 0.54x |
| `aws-keys/full` | 9,527.133 us | 18,811.560 us | 54,390.533 us | 0.51x |
| `literal-alternate/sherlock-casei-ru` | 876.994 us | 1,976.966 us | 7,160.350 us | 0.44x |
| `literal/sherlock-en` | 31.338 us | 74.984 us | 427.245 us | 0.42x |
| `ruff-noqa/real` | 3,566.657 us | 21,331.800 us | 35,668.650 us | 0.17x |
| `dictionary/single` | 7,587.960 us | 45,855.850 us | 46,039.400 us | 0.17x |
| `bounded-repeat/context` | 8,645.767 us | 69,642.500 us | 72,908.450 us | 0.12x |

### Public/Common and Industry Workloads

These rows mix `Count(...)`, `IsMatch(...)`, `Match(...)`, `Replace(...)`, and `Split(...)` depending on the case.

| Case | Operation | Utf8Regex Compiled elapsed | .NET compiled predecoded elapsed | .NET compiled + decode elapsed | Ratio (lower is better) |
|---|---|---:|---:|---:|---:|
| `common/match-word` | `Match` | 0.059 us | 0.048 us | 0.948 us | 1.23x |
| `common/replace-words` | `Replace` | 21.232 us | 17.785 us | 20.727 us | 1.19x |
| `common/date-match` | `IsMatch` | 0.048 us | 0.042 us | 0.073 us | 1.16x |
| `common/uri-miss` | `IsMatch` | 0.075 us | 0.066 us | 0.086 us | 1.15x |
| `common/ip-miss` | `IsMatch` | 0.205 us | 0.179 us | 0.203 us | 1.14x |
| `industry/mariomka-uri-count` | `Count` | 1,196.384 us | 1,109.134 us | 8,356.250 us | 1.08x |
| `industry/rust-sherlock-holmes-window-count` | `Count` | 62.447 us | 58.018 us | 269.145 us | 1.08x |
| `industry/boostdocs-ftp-line-match` | `IsMatch` | 0.050 us | 0.050 us | 0.090 us | 1.01x |
| `industry/leipzig-river-window-count` | `Count` | 1,463.917 us | 1,578.624 us | 8,017.950 us | 0.93x |
| `industry/mariomka-ip-count` | `Count` | 3,155.279 us | 3,486.341 us | 16,032.200 us | 0.91x |
| `common/email-match` | `IsMatch` | 0.073 us | 0.081 us | 0.109 us | 0.90x |
| `common/uri-match` | `IsMatch` | 0.076 us | 0.091 us | 0.121 us | 0.84x |
| `common/matches-words` | `Count` | 9.206 us | 11.188 us | 15.741 us | 0.82x |
| `industry/leipzig-symbol-count` | `Count` | 1,029.609 us | 1,255.248 us | 7,493.780 us | 0.82x |
| `industry/boostdocs-credit-card-match` | `IsMatch` | 0.038 us | 0.056 us | 0.077 us | 0.68x |
| `industry/boostdocs-date-match` | `IsMatch` | 0.021 us | 0.032 us | 0.051 us | 0.65x |
| `common/split-words` | `Split` | 13.642 us | 21.163 us | 22.965 us | 0.64x |
| `common/backtracking` | `IsMatch` | 0.028 us | 0.044 us | 0.074 us | 0.63x |
| `industry/mariomka-email-count` | `Count` | 273.574 us | 462.686 us | 7,805.725 us | 0.59x |
| `common/matches-set` | `Count` | 61.114 us | 106.049 us | 107.603 us | 0.58x |
| `common/ip-match` | `IsMatch` | 0.027 us | 0.048 us | 0.068 us | 0.57x |
| `industry/boostdocs-float-match` | `IsMatch` | 0.020 us | 0.035 us | 0.052 us | 0.56x |
| `common/matches-word` | `Count` | 1.256 us | 2.370 us | 3.700 us | 0.53x |
| `industry/leipzig-twain-count` | `Count` | 657.933 us | 1,339.216 us | 7,116.150 us | 0.49x |
| `common/date-miss` | `IsMatch` | 0.089 us | 0.202 us | 0.239 us | 0.44x |
| `industry/boostdocs-postcode-match` | `IsMatch` | 0.013 us | 0.032 us | 0.050 us | 0.41x |
| `industry/leipzig-name-family-count` | `Count` | 1,028.329 us | 3,042.028 us | 8,476.700 us | 0.34x |
| `common/one-node-backtracking` | `IsMatch` | 0.030 us | 0.088 us | 0.127 us | 0.34x |
| `industry/rust-sherlock-nonnewline-count` | `Count` | 168.006 us | 596.407 us | 878.662 us | 0.28x |
| `common/matches-boundary` | `Count` | 29.453 us | 105.290 us | 106.792 us | 0.28x |
| `industry/rust-sherlock-letter-count` | `Count` | 1,939.560 us | 8,689.133 us | 9,338.737 us | 0.22x |
| `common/email-miss` | `IsMatch` | 0.016 us | 0.090 us | 0.115 us | 0.18x |
| `industry/rust-sherlock-word-holmes-count` | `Count` | 241.576 us | 3,979.905 us | 4,373.433 us | 0.06x |
| `industry/rust-sherlock-ing-count` | `Count` | 282.310 us | 4,831.369 us | 5,216.757 us | 0.06x |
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
| `fallback/lookahead` | 5.329 us | 6.064 us | 20.137 us | 0.88x |
| `lokad/langserv/color-short-hex` | 0.605 us | 0.821 us | 1.009 us | 0.74x |
| `lokad/lexer/identifier` | 9.853 us | 13.961 us | 16.891 us | 0.71x |
| `lokad/lexer/doc-line` | 1.296 us | 1.877 us | 2.596 us | 0.69x |
| `lokad/imports/module-imports` | 4.451 us | 6.532 us | 33.409 us | 0.68x |
| `lokad/langserv/identifier-validator` | 4.988 us | 7.509 us | 9.115 us | 0.66x |
| `structural/method-family-call` | 5.239 us | 8.150 us | 22.297 us | 0.64x |
| `structural/method-family-generic-call` | 4.201 us | 6.595 us | 21.415 us | 0.64x |
| `structural/ordered-modifier-pair` | 10.649 us | 17.113 us | 31.011 us | 0.62x |
| `lokad/lexer/operator-run` | 1.468 us | 2.360 us | 2.848 us | 0.62x |
| `lokad/langserv/helper-identifier` | 2.726 us | 4.772 us | 5.626 us | 0.57x |
| `structural/keyword-to-generic-type` | 2.271 us | 4.169 us | 18.729 us | 0.54x |
| `lokad/style/hex-color` | 0.278 us | 0.527 us | 0.605 us | 0.53x |
| `literal/identifier-token` | 2.263 us | 4.360 us | 18.807 us | 0.52x |
| `lokad/docs/inline-doc-prefix` | 1.785 us | 3.499 us | 4.206 us | 0.51x |
| `lokad/style/cell-ref` | 0.912 us | 1.919 us | 2.107 us | 0.48x |
| `structural/ordered-keyword-pair` | 2.503 us | 5.342 us | 19.803 us | 0.47x |
| `lokad/style/range-ref` | 0.838 us | 1.809 us | 2.018 us | 0.46x |
| `literal/call-token` | 1.862 us | 4.311 us | 18.382 us | 0.43x |
| `lokad/langserv/color-rgb-hex` | 0.723 us | 1.801 us | 2.025 us | 0.40x |
| `structural/ordered-keyword-window` | 7.109 us | 17.975 us | 32.143 us | 0.40x |
| `lokad/lexer/string` | 32.658 us | 82.682 us | 86.157 us | 0.39x |
| `literal-family/type-token-family` | 9.291 us | 24.652 us | 39.713 us | 0.38x |
| `lokad/lexer/number` | 3.745 us | 10.873 us | 11.824 us | 0.34x |
| `lokad/langserv/url-dashboard` | 7.911 us | 23.261 us | 23.807 us | 0.34x |
| `literal-family/method-token-family` | 2.638 us | 9.391 us | 23.376 us | 0.28x |
| `structural/ordered-identifier-window` | 8.062 us | 29.109 us | 43.041 us | 0.28x |
| `literal/identifier-token-casei` | 3.949 us | 15.165 us | 29.765 us | 0.26x |
| `structural/modifier-family-to-type-window` | 57.756 us | 254.225 us | 268.867 us | 0.23x |
| `lokad/langserv/url-download` | 10.472 us | 52.705 us | 52.320 us | 0.20x |
| `lokad/folding/region-marker` | 5.411 us | 35.777 us | 64.498 us | 0.15x |
| `structural/keyword-family-to-capitalized-identifier` | 9.910 us | 220.096 us | 237.314 us | 0.05x |
| `structural/modifier-family-to-type-pair` | 2.965 us | 133.490 us | 148.365 us | 0.02x |
| `balancing/begin-end-blocks` | 46.704 us | 4,293.906 us | 4,309.022 us | 0.01x |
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
| `fallback/lookahead` | 5.324 us | 4.260 us | 17.911 us | 1.25x |
| `lokad/langserv/url-dashboard` | 7.883 us | 6.346 us | 6.892 us | 1.24x |
| `lokad/lexer/doc-line` | 1.296 us | 1.045 us | 1.826 us | 1.24x |
| `structural/ordered-modifier-pair` | 10.637 us | 8.589 us | 22.255 us | 1.24x |
| `lokad/docs/inline-doc-prefix` | 1.791 us | 1.453 us | 2.196 us | 1.23x |
| `structural/keyword-family-to-capitalized-identifier` | 9.815 us | 7.976 us | 22.269 us | 1.23x |
| `lokad/lexer/identifier` | 9.864 us | 8.125 us | 10.769 us | 1.21x |
| `lokad/langserv/identifier-validator` | 5.045 us | 4.311 us | 5.861 us | 1.17x |
| `lokad/style/range-ref` | 0.838 us | 0.734 us | 0.871 us | 1.14x |
| `lokad/style/cell-ref` | 0.915 us | 0.829 us | 1.044 us | 1.10x |
| `lokad/lexer/string` | 32.653 us | 30.723 us | 33.686 us | 1.06x |
| `lokad/langserv/color-short-hex` | 0.516 us | 0.491 us | 0.679 us | 1.05x |
| `structural/method-family-call` | 5.221 us | 5.075 us | 18.786 us | 1.03x |
| `structural/modifier-family-to-type-window` | 57.607 us | 56.395 us | 71.870 us | 1.02x |
| `lokad/imports/module-imports` | 4.487 us | 4.458 us | 30.231 us | 1.01x |
| `lokad/langserv/helper-identifier` | 2.714 us | 2.717 us | 3.618 us | 1.00x |
| `lokad/style/hex-color` | 0.221 us | 0.231 us | 0.313 us | 0.96x |
| `structural/method-family-generic-call` | 4.193 us | 4.626 us | 18.413 us | 0.91x |
| `lokad/langserv/url-download` | 10.479 us | 12.239 us | 12.791 us | 0.86x |
| `structural/ordered-keyword-window` | 7.134 us | 8.623 us | 22.581 us | 0.83x |
| `lokad/lexer/operator-run` | 0.755 us | 0.926 us | 1.427 us | 0.82x |
| `literal-family/type-token-family` | 9.306 us | 11.496 us | 25.946 us | 0.81x |
| `lokad/langserv/color-rgb-hex` | 0.686 us | 0.852 us | 1.099 us | 0.81x |
| `structural/ordered-identifier-window` | 8.064 us | 10.556 us | 24.789 us | 0.76x |
| `literal/identifier-token-casei` | 3.952 us | 5.931 us | 20.370 us | 0.67x |
| `structural/keyword-to-generic-type` | 2.257 us | 3.501 us | 17.528 us | 0.64x |
| `structural/ordered-keyword-pair` | 2.518 us | 4.157 us | 17.868 us | 0.61x |
| `literal-family/method-token-family` | 2.649 us | 5.125 us | 19.225 us | 0.52x |
| `literal/identifier-token` | 2.269 us | 4.718 us | 18.243 us | 0.48x |
| `literal/call-token` | 1.864 us | 3.954 us | 17.388 us | 0.47x |
| `lokad/lexer/number` | 1.377 us | 3.832 us | 4.912 us | 0.36x |
| `structural/modifier-family-to-type-pair` | 2.974 us | 10.817 us | 25.266 us | 0.27x |
| `lokad/folding/region-marker` | 5.407 us | 36.170 us | 63.800 us | 0.15x |
| `balancing/begin-end-blocks` | 46.449 us | 468.204 us | 501.710 us | 0.10x |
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
