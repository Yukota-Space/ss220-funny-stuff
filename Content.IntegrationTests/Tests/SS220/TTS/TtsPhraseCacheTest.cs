using System.Linq;
using Content.Server.SS220.TTS;

namespace Content.IntegrationTests.Tests.SS220.TTS;

[TestFixture]
public sealed class TtsPhraseCacheTest
{
    [TestCase(0)]
    [TestCase(2)]
    public async Task ConcurrentWaitersKeepTheirBuffersAcrossEviction(int limit)
    {
        var cache = new TtsSystem.TtsCache { Limit = limit };
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var generated = 0;
        var key = TtsSystem.TtsCache.Key("voice", "phrase");

        async Task<bool> Generate(TtsSystem.TtsResponse response)
        {
            ++generated;
            await gate.Task;
            TtsSystem.TtsResponseManager.AllocBuffer(response, 1);
            response.Value.Buffer[0] = 45;
            return true;
        }

        var tasks = Enumerable.Range(0, 24).Select(_ => cache.GetOrGenerate(key, Generate, () => { })).ToArray();
        gate.SetResult(true);
        var results = await Task.WhenAll(tasks);
        using var replay = await cache.GetOrGenerate(key, Generate, () => { });
        cache.Clear();
        try
        {
            Assert.That(generated, Is.EqualTo(limit == 0 ? 2 : 1));
            foreach (var result in results)
            {
                Assert.That(result.TryGetValue(out var value), Is.True);
                Assert.That(value.Buffer[0], Is.EqualTo(45));
            }
        }
        finally
        {
            foreach (var result in results)
                result?.Dispose();
        }
    }

    [Test]
    public async Task FailedGenerationIsNotCached()
    {
        var cache = new TtsSystem.TtsCache { Limit = 4 };
        var key = TtsSystem.TtsCache.Key("voice", "phrase");
        Assert.That(await cache.GetOrGenerate(key, _ => Task.FromResult(false), () => { }), Is.Null);
        using var retry = await cache.GetOrGenerate(key, response =>
        {
            TtsSystem.TtsResponseManager.AllocBuffer(response, 1);
            response.Value.Buffer[0] = 7;
            return Task.FromResult(true);
        }, () => { });
        Assert.That(retry.TryGetValue(out var data), Is.True);
        Assert.That(data.Buffer[0], Is.EqualTo(7));
        Assert.That(TtsSystem.TtsCache.Key("a/b", "c").Key, Is.Not.EqualTo(TtsSystem.TtsCache.Key("a", "b/c").Key));
        cache.Clear();
    }
}
