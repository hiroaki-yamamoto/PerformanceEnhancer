using PerformanceEnhancer.Core.Caches;
using Xunit;

namespace PerformanceEnhancer.Tests;

public sealed class NegativeAndShardedCacheTests {
  [Fact]
  public void NegativeCacheRespectsVersionTtlAndCapacity() {
    Assert.Throws<ArgumentOutOfRangeException>(
      () => new VersionedNegativeCache(8));
    Assert.Throws<ArgumentOutOfRangeException>(
      () => new ShardedVersionedCache<int, int>(4, 2));

    var cache = new VersionedNegativeCache(32);
    int v1 = cache.CurrentVersion;
    cache.MarkInvalid(10, 1, v1, 100);

    Assert.True(cache.IsMarkedInvalid(10, 1, 150, 100));
    Assert.False(cache.IsMarkedInvalid(10, 2, 150, 100));
    Assert.False(cache.IsMarkedInvalid(10, 1, 201, 100));

    cache.MarkInvalid(11, -1, v1, 100);
    Assert.True(cache.IsMarkedInvalid(11, -1, 100, 100));
    cache.InvalidateAll();
    Assert.False(cache.IsMarkedInvalid(11, -1, 100, 100));

    // Capacity rollover per shard stays bounded and functional.
    int v2 = cache.CurrentVersion;
    for (int i = 0; i < 64; i++) {
      cache.MarkInvalid(i * 16, 1, v2, 300);
    }
    Assert.True(cache.IsMarkedInvalid(63 * 16, 1, 300, 100));
    Assert.False(cache.IsMarkedInvalid(63 * 16, 1, 300, -1));
  }

  [Fact]
  public void NegativeCacheIsThreadSafeUnderConcurrentMutations() {
    var cache = new VersionedNegativeCache(64);

    Parallel.For(0, 6, worker => {
      for (int i = 0; i < 400; i++) {
        int ver = cache.CurrentVersion;
        int itemId = (worker * 29 + i) % 80;
        cache.MarkInvalid(itemId, worker & 3, ver, i);
        _ = cache.IsMarkedInvalid(itemId, worker & 3, i, 50);
        if ((i & 63) == 0) {
          cache.InvalidateAll();
        }
      }
    });

    cache.Clear();
    Assert.False(cache.IsMarkedInvalid(0, 0, 0, 100));
  }

  [Fact]
  public void ShardedVersionedCacheLongVersionsAndNegativeTtl() {
    var cache = new ShardedVersionedCache<int, float>(4, 16);
    long v1 = (1L << 32) | 5U;
    long v2 = (2L << 32) | 5U;

    cache.Set(42, 12.5f, v1, 100);
    Assert.True(cache.TryGet(42, v1, 100, 10, out float hit));
    Assert.Equal(12.5f, hit);
    Assert.False(cache.TryGet(42, v2, 100, 10, out _));
    Assert.False(cache.TryGet(42, v1, 100, -1, out _));
  }

  [Fact]
  public void ShardedVersionedCacheRespectsCustomComparerAndCapacityUpdate() {
    var cache = new ShardedVersionedCache<string, int>(
      shardCount: 4,
      totalCapacity: 4,
      comparer: StringComparer.OrdinalIgnoreCase);

    cache.Set("Alpha", 1, version: 1, currentTick: 10);
    Assert.True(cache.TryGet("ALPHA", 1, 10, 50, out int val));
    Assert.Equal(1, val);

    // Updating an existing key at shard capacity updates in place.
    cache.Set("alpha", 2, version: 1, currentTick: 12);
    Assert.True(cache.TryGet("Alpha", 1, 12, 50, out val));
    Assert.Equal(2, val);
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
