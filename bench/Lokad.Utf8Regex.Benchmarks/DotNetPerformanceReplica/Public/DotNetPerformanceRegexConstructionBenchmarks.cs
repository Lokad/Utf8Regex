using System.Text;
using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;

namespace Lokad.Utf8Regex.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("LokadReplica", "PublicCommon", "Construction")]
public class DotNetPerformanceRegexConstructionBenchmarks
{
    private string _pattern = string.Empty;
    private string _input = string.Empty;
    private byte[] _inputBytes = [];

    [Params("warning", "email", "uri")]
    public string CaseId { get; set; } = string.Empty;

    [Params(RegexOptions.None, RegexOptions.Compiled)]
    public RegexOptions Options { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        (_pattern, _input) = CaseId switch
        {
            "warning" => (@"(^(.*)(\(([0-9]+),([0-9]+)\)): )(error|warning) ([A-Z]+[0-9]+) ?: (.*)", "(17,42): warning RX0001 : synthetic parser warning"),
            "email" => (@"^([a-zA-Z0-9_\-\.]+)@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.)|(([a-zA-Z0-9\-]+\.)+))([a-zA-Z]{2,12}|[0-9]{1,3})(\]?)$", "ops.dispatch@northwind-control.net"),
            "uri" => (@"[\w]+://[^/\s?#]+[^\s?#]+(?:\?[^\s#]*)?(?:#[^\s]*)?", "https://atlas.example.org/reports/export?id=42"),
            _ => throw new ArgumentOutOfRangeException(nameof(CaseId)),
        };

        _inputBytes = Encoding.UTF8.GetBytes(_input);
    }

    [Benchmark(Baseline = true)]
    public Utf8Regex Utf8RegexCtor() => new(_pattern, options: Options);

    [Benchmark]
    public Regex DotNetCtor() => new(_pattern, Options, Regex.InfiniteMatchTimeout);

    [Benchmark]
    public int Utf8RegexCtorInvoke()
    {
        var regex = new Utf8Regex(_pattern, options: Options);
        return regex.IsMatch(_inputBytes) ? 1 : 0;
    }

    [Benchmark]
    public int DotNetCtorInvoke()
    {
        var regex = new Regex(_pattern, Options, Regex.InfiniteMatchTimeout);
        return regex.IsMatch(_input) ? 1 : 0;
    }
}
