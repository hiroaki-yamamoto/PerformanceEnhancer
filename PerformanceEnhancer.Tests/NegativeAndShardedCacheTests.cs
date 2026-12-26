using System.Threading.Tasks;
using PerformanceEnhancer.Core.Caches;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class NegativeAndShardedCacheTests {
  [Fact]
  public void NegativeCacheRespectsVersionAndTtl() {
    var cache = new VersionedNegativeCache(64);
    int v1 = cache.CurrentVersion;
    cache.MarkInvalid(10, 1, v1, 100);

    Assert.True(cache.IsMarkedInvalid(10, 1, 150, 100));
    Assert.False(cache.IsMarkedInvalid(10, 2, 150, 100));
    Assert.False(cache.IsMarkedInvalid(10, 1, 201, 100));

    cache.MarkInvalid(11, -1, v1, 100);
    Assert.True(cache.IsMarkedInvalid(11, -1, 100, 100));
    cache.InvalidateAll();
    Assert.False(cache.IsMarkedInvalid(11, -1, 100, 100));
  }

  [Fact]
  public void ShardedVersionedCacheSupportsSingleProbeConcurrency() {
    var cache = new ShardedVersionedCache<TargetKey, float>(16, 256);

    Parallel.For(0, 6, worker => {
      for (int i = 0; i < 400; i++) {
        TargetKey key = TargetKey.ForThing((worker * 31 + i) % 100);
        float expected = key.RawId * 1.5f;
        cache.Set(key, expected, 1, i);
        if (cache.TryGet(key, 1, i, 50, out float actual)) {
          Assert.Equal(expected, actual);
        }
        Assert.False(cache.TryGet(key, 2, i, 50, out _));
      }
    });

    cache.Clear();
    Assert.False(cache.TryGet(TargetKey.ForThing(1), 1, 1, 50, out _));
  }
}
