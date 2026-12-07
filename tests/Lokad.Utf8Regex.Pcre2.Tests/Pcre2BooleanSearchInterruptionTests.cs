using System.Text;
using Lokad.Utf8Regex.Internal.Execution;

namespace Lokad.Utf8Regex.Pcre2.Tests;

public sealed class Pcre2BooleanSearchInterruptionTests
{
    [Fact]
    public void CaselessBranchPrefixesLeaveUnicodeAndBranchSelectionToTheMatcher()
    {
        const Pcre2CompileOptions options = Pcre2CompileOptions.Caseless | Pcre2CompileOptions.Ucp;
        using var regex = new Utf8Pcre2Regex("branch|orchard|harvest", options);
        Assert.False(regex.IsMatch("harveX grape"u8));
        Assert.True(regex.IsMatch("😀 xx OrCHaRd"u8, startOffsetInBytes: 4));
        Assert.False(regex.IsMatch("😀 xx OrCHaRd"u8, startOffsetInBytes: 4, matchOptions: Pcre2MatchOptions.Anchored));
        var match = regex.Match("😀 xx HARVEſT"u8, startOffsetInBytes: 4);
        Assert.Equal("HARVEſT", Encoding.UTF8.GetString(match.GetValueBytes()));
        Assert.Equal(2, regex.Count("harveX ORCHARD HARVEſT"u8));

        using var timed = new Utf8Pcre2Regex("branch|orchard|harvest", options, compileSettings: default,
            policy: new Utf8RegexPolicy { MatchTimeout = TimeSpan.FromSeconds(10) });
        var boundarySubject = Encoding.UTF8.GetBytes(new string('x', 2045) + "HARVEſT");
        Assert.True(timed.IsMatch(boundarySubject));

        using var wideHead = new Utf8Pcre2Regex("soup|orchard", options);
        Assert.True(wideHead.IsMatch("xx ſoup"u8));

        using var ordered = new Utf8Pcre2Regex("harvest|harve", options);
        Assert.Equal("HARVEſT", Encoding.UTF8.GetString(ordered.Match("xx HARVEſT"u8).GetValueBytes()));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void SearchKeepsOriginalAuthorityAndRetainedCaptures(int kind, bool expire)
    {
        var pattern = kind switch
        {
            0 => @"^((.)(?1)\2|.?)$",
            1 => @".*(ss)",
            3 => "branch|orchard|harvest",
            _ => @"[\w]+://[^/\s?#]+[^\s?#]+(?:\?[^\s#]*)?(?:#[^\s]*)?",
        };
        var shortText = kind switch { 0 => "abba", 1 => "glass", 3 => "HARVEſT", _ => "x://ab" };
        var input = Encoding.UTF8.GetBytes(kind switch
        {
            0 => new string('a', 256) + "b" + new string('a', 256),
            1 => new string('a', 65536) + "ss",
            3 => new string('a', 65536),
            _ => new string('a', 8192) + "://ab",
        });
        using var source = new CancellationTokenSource();
        var reads = 0;
        var entered = false;
        var armed = false;
        using var clock = Utf8ExecutionDeadline.UseClockForDiagnostics(() =>
        {
            // One invocation start, its entry check, then a later work check.
            // PCRE2 backtracking does not use the scalar VM's diagnostic hook.
            if (!armed || ++reads < (kind == 3 ? 8 : 3)) return 0;
            entered = true;
            if (expire) return 50;
            source.Cancel();
            return 0;
        });
        var options = kind == 3 ? Pcre2CompileOptions.Caseless | Pcre2CompileOptions.Ucp : Pcre2CompileOptions.None;
        var regex = new Utf8Pcre2Regex(pattern, options: options, compileSettings: default, policy: new Utf8RegexPolicy
        {
            ResourcePolicy = new Utf8ResourcePolicy
            {
                MaxDepth = 8192,
                MaxWorkingBytes = 16 << 20,
                MaxResultBytes = 16 << 20
            },
            MatchTimeout = TimeSpan.FromMilliseconds(20)
        });
        var retained = regex.Match(Encoding.UTF8.GetBytes(shortText));
        armed = true;
        Exception? failure = null;
        try { _ = regex.IsMatch(input, 0, Pcre2MatchOptions.None, source.Token); }
        catch (Exception error) { failure = error; }
        finally { armed = false; }
        Assert.True(entered);
        if (expire) Assert.Equal(Pcre2ErrorKind.Timeout, Assert.IsType<Pcre2MatchException>(failure).ErrorKind);
        else Assert.Equal(source.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
        Assert.Equal(shortText, System.Text.Encoding.UTF8.GetString(retained.GetValueBytes()));
        Assert.True(regex.IsMatch(Encoding.UTF8.GetBytes(shortText)));
    }
}
