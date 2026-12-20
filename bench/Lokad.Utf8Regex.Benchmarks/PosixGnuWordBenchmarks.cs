using System.Text;
using BenchmarkDotNet.Attributes;
using Lokad.Utf8Regex.Posix;

namespace Lokad.Utf8Regex.Benchmarks;

[MemoryDiagnoser]
public class PosixGnuWordBenchmarks
{
    private readonly Utf8PosixRegex _run = new(@"\w+", PosixCompileOptions.GnuExtended);
    private readonly Utf8PosixRegex _bounded = new(@"\b\w+\b", PosixCompileOptions.GnuExtended);
    private byte[] _input = [];

    [Params("Ascii", "Mixed", "Miss")]
    public string Subject { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        _input = Encoding.UTF8.GetBytes(Subject switch
        {
            "Ascii" => new string('a', 8192),
            "Mixed" => string.Concat(Enumerable.Repeat("aéⅠ١_!", 819)),
            "Miss" => new string('!', 8192),
            _ => throw new ArgumentOutOfRangeException(nameof(Subject))
        });
        // Maximal runs found from byte zero already have both word edges.
        using var run = _run.CreateMatchCursor(_input);
        using var bounded = _bounded.CreateMatchCursor(_input);
        var count = 0;
        while (run.MoveNext(out var expected))
        {
            if (!bounded.MoveNext(out var actual) || !actual.Equals(expected))
                throw new InvalidOperationException("GNU word ranges differ.");
            count++;
        }
        if (bounded.MoveNext(out _) || count != (Subject == "Ascii" ? 1 : Subject == "Mixed" ? 819 : 0) ||
            CountRuns() != count || CountWholeWords() != count)
            throw new InvalidOperationException("Unexpected GNU word count.");
    }

    [Benchmark(Baseline = true)]
    public int CountRuns() => _run.Count(_input);

    [Benchmark]
    public int CountWholeWords() => _bounded.Count(_input);
}
