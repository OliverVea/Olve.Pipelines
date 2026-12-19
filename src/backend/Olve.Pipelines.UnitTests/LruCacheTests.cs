using Olve.Pipelines.Shared;

namespace Olve.Pipelines.UnitTests;

public class LruCacheTests
{
    // Catches: evicting the entry just used, exceeding the weight budget, or keeping an entry larger than the budget.
    [Test]
    public async Task Evicts_the_least_recently_used_until_the_weight_fits()
    {
        var cache = new LruCache<string, string>(10, v => v.Length);
        cache.Set("a", "aaaa");
        cache.Set("b", "bbbb");
        cache.TryGet("a", out _);
        cache.Set("c", "cccc");
        cache.Set("huge", new string('h', 11));

        await Assert.That(cache.TryGet("a", out _)).IsTrue();
        await Assert.That(cache.TryGet("b", out _)).IsFalse();
        await Assert.That(cache.TryGet("c", out _)).IsTrue();
        await Assert.That(cache.TryGet("huge", out _)).IsFalse();
        await Assert.That(cache.Weight).IsEqualTo(8);
    }
}
