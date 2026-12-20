# Lokad.Utf8Regex.Posix

A managed implementation of selected POSIX regular expressions for .NET 10
and 11. It uses leftmost-longest selection and hierarchical
capture priority. The adapter requires the exact matching Core package.

## Subject text contract

Pass valid UTF-8 and keep borrowed bytes unchanged during use. Validate
external bytes as they become text. Matches consume Unicode scalars, and
start offsets and capture ranges use byte coordinates.
[Subject and start offsets](../../docs/SPEC-POSIX.md#subject-text-contract)

## Supported scope

`IgnoreCase` uses invariant Unicode 16 simple-lowercase equivalence.
`Newline` enables LF line anchors and excludes LF from dot and negated
brackets. The profile excludes locale collation and lookaround.
The default ERE subset is suitable for callers that reject backreferences.
Select `GnuBasic` for BRE spelling or `GnuExtended` for ERE. Both enable
single-digit backreferences and [GNU escapes](../../docs/SPEC-POSIX.md#gnu-escapes)
for words, whitespace, boundaries and absolute anchors. In these modes
`[:alnum:]` and `[:space:]` use fixed Unicode 16 data.
[Grammar and options](../../docs/SPEC-POSIX.md#input-and-syntax) ·
[GNU reference rules and limitations](../../docs/SPEC-POSIX.md#gnu-backreference-syntax)

## Example

```csharp
using Lokad.Utf8Regex;
using Lokad.Utf8Regex.Posix;

var regex = new Utf8PosixRegex("(a|aa)(a*)");
Span<Utf8CaptureRange> groups = stackalloc Utf8CaptureRange[3];
var match = regex.Match("aaa"u8, captures: groups);
// Whole match: [0,3); group 1: [0,2); group 2: [2,3), all byte ranges.

var repeated = new Utf8PosixRegex(@"(a|aa)\1", PosixCompileOptions.GnuExtended);
var longest = repeated.Match("aaaa"u8); // [0,4)

var words = new Utf8PosixRegex(@"\b\w+\b", PosixCompileOptions.GnuExtended);
var first = words.Match("!café!"u8); // [1,6)
```

`Match` writes as many slots as fit, starting with slot zero for the whole
match. Use `IsMatch` for existence and `Count` or `CreateMatchCursor` for
nonoverlapping matches. Copied ranges remain valid after advancing or
disposing the cursor. [Selection and captures](../../docs/SPEC-POSIX.md#selection-and-captures)

## Controls and lifetimes

`Utf8RegexPolicy` sets execution limits and timeouts. `Compile` also accepts
a construction token. Matching and cursor advances observe the original
token and deadline. Result limits govern producer-owned storage. Capture
slots supplied by the caller remain caller-owned.
[Interruption and admission](../../docs/SPEC-POSIX.md#interruption-and-admission)

Cursor aliases share progress and disposal. Dispose an abandoned cursor to
release its workspace. Dispose a funded regex when finished. Admitted calls
and cursors can finish after it closes.
[Public surface and lifetimes](../../docs/SPEC-POSIX.md#public-surface-and-lifetimes)

[Benchmark procedure](../../docs/BENCHMARKS.md)

<!-- BEGIN GENERATED POSIX BENCHMARKS -->
## Benchmarks

Warm .NET 11 public operations over prepared UTF-8; compilation and input preparation are excluded. These rows cover POSIX longest selection, captures and nested/nullable histories, including Unicode floors, invariant folding and LF rewind. Core's generic search, dense counting and scalar progression are not repeated here. Both lanes require valid unchanged UTF-8. Native PCRE2 NFA uses UTF+NO_UTF_CHECK, matching case/newline options, a reusable match buffer and equivalent requested capture output. Newline rows use positive classes: native negated brackets do not implement POSIX's LF exclusion. Ratios cover verified equal-result inputs only, not general POSIX selection or folding equivalence. Native allocations cover CLR traffic, excluding native workspace.

| Case | Operation | Utf8Regex (µs) | Native NFA (µs) | Managed B/op | Status | Ratio (lower is better) |
|---|---|---:|---:|---:|---|---:|
| `capture/ignorecase-disjoint` | Captures | 0.14 | 0.13 | 0 | Inconclusive | 1.02 |
| `capture/newline-rewind` | Captures | 0.14 | 0.15 | 0 | Managed faster | 0.93 |
| `capture/empty` | Captures | 0.11 | 0.13 | 0 | Managed faster | 0.83 |
| `projection/short-1` | Captures | 0.08 | 0.10 | 0 | Managed faster | 0.82 |
| `capture/nullable` | Captures | 0.15 | 0.18 | 0 | Managed faster | 0.82 |
| `projection/unicode-prefix-1` | Captures | 0.08 | 0.10 | 0 | Managed faster | 0.82 |
| `capture/absent` | Captures | 0.10 | 0.13 | 0 | Managed faster | 0.81 |
| `projection/unicode-prefix-4` | Captures | 0.12 | 0.17 | 0 | Managed faster | 0.72 |
| `projection/short-4` | Captures | 0.12 | 0.17 | 0 | Managed faster | 0.72 |
| `capture/ambiguous` | Captures | 0.85 | — | 680 | Excluded | — |
| `capture/nested` | Captures | 1.13 | — | 680 | Excluded | — |
| `capture/unicode-longest` | Captures | 0.85 | — | 680 | Excluded | — |
| `count/ambiguous` | Count | 0.38 | — | 0 | Excluded | — |
| `cursor/ambiguous` | Cursor | 1.47 | — | 1056 | Excluded | — |

The ratio is the median paired managed/native time; raw samples retain 95% bootstrap intervals and lane-order observations. Excluded rows have different native ranges/captures and no ratio. All rows retain ordinary costs, even when no equivalent native result exists.

### Bounded history growth

The same `(a|aa)*` capture operation at three lengths exposes ambiguity cost. Earlier iterations prefer `aa`; ordered native captures differ, so no native ratio is reported. Working peak is observed in untimed funded preflight with a finite policy; it is a conservative admission charge, not exact heap size.

| Case | Input bytes | Utf8Regex (µs) | Managed B/op | Peak working B |
|---|---:|---:|---:|---:|
| `history/length-4` | 4 | 0.91 | 680 | 2320 |
| `history/length-8` | 8 | 1.41 | 680 | 2320 |
| `history/length-12` | 12 | 2.15 | 1920 | 5904 |

### Historical adapter control

SKU is an unambiguous consumer control, not a POSIX selection claim. One timed batch performs 4,096 independent Match calls with reused caller capture storage; the table divides time and allocations by 4,096. Every record's captures and checksum are checked outside timing.

| Case | Utf8Regex / call (µs) | Native NFA / call (µs) | Managed B/call | Ratio (lower is better) |
|---|---:|---:|---:|---:|
| `capture/sku007` | 0.12 | 0.13 | 0 | 0.98 |

### Representative policy costs

| Case | Finite + live token | Funded finite + live token | Finite + deadline + live token | Funded / unlimited |
|---|---:|---:|---:|---:|
| `capture/empty` | 0.11 µs | 0.15 µs | 0.18 µs | 1.39 |
| `capture/sku007` | 528.28 µs | 685.72 µs | 808.38 µs | 1.36 |
| `capture/ignorecase-disjoint` | 0.16 µs | 0.18 µs | 0.22 µs | 1.35 |
| `cursor/ambiguous` | 1.63 µs | 1.84 µs | 1.92 µs | 1.26 |

Each row was measured under all three listed policies. SKU times are per 4,096-call batch. Finite lanes enforce depth, working-byte and result-byte limits with a live token. The funded lane adds a 16 MiB host allowance. The deadline lane adds a 30-second invocation timeout. Value matches and caller-owned capture destinations create no producer result payload. These are managed policy costs. The native PCRE2 comparator has no corresponding host policy.

[Compact summary](../../bench/Snapshots/Posix.json). Snapshot SHA-256: `BFD599F63B543E6119BA5B609A1E04DDD956F1DDFE7B7E2B031C63A495B00274`.
<!-- END GENERATED POSIX BENCHMARKS -->
