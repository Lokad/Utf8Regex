namespace Lokad.Utf8Regex.Tests;

public sealed class ReplacementCachePayloadTests
{
    [Fact]
    public async Task ConcurrentFirstUseRetainsEntriesInOneCache()
    {
        using var regex = new Utf8Regex("(a+)");
        Assert.Equal(0, regex.Inspection.DebugReplacementCacheEntryCount);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacements = Enumerable.Range(0, 8).Select(async index =>
        {
            await start.Task;
            var template = System.Text.Encoding.UTF8.GetBytes($"$1-{index}");
            var result = regex.Replace("aaa"u8, template);
            Assert.Equal($"aaa-{index}", System.Text.Encoding.UTF8.GetString(result));
        }).ToArray();

        start.SetResult();
        await Task.WhenAll(replacements);
        Assert.Equal(replacements.Length, regex.Inspection.DebugReplacementCacheEntryCount);
    }

    [Fact]
    public void LargeTemplatesRemainUsableWithoutBeingRetained()
    {
        var regex = new Utf8Regex("x");
        var template = new string('a', 2 * 1024 * 1024);
        var result = regex.Replace("x"u8, System.Text.Encoding.UTF8.GetBytes(template));
        Assert.Equal(template.Length, result.Length);
        Assert.All(result, value => Assert.Equal((byte)'a', value));
        Assert.Equal(0, regex.Inspection.DebugReplacementCacheEntryCount);
    }
}
